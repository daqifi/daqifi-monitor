// The web version in a browser. A monitor with the simulated board sends to it. Build the monitor first.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { cp, mkdtemp } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, afterEach, before, beforeEach, test } from 'node:test';
import { chromium } from 'playwright-core';

const program = join(import.meta.dirname, '../../src/Daqifi.Monitor/bin/Debug/net10.0/Daqifi.Monitor.dll');
const password = 'a long password';
const running = [];
let browser, page, address, monitor;

// Answers the questions of the program, and waits for its end or for a text that it prints.
const run = (args, input, until) => new Promise((resolve, reject) => {
  const child = spawn('dotnet', [program, ...args]);
  running.push(child);
  let output = '';
  child.stdout.on('data', part => {
    output += part;
    const found = until && output.match(until);
    if (found) resolve({ child, text: found[0] });
  });
  child.on('exit', code => until || code ? reject(new Error(`Ended with ${code}: ${output}`)) : resolve({ child, text: output }));
  child.stdin.end(input ?? '');
});

// A recording of three seconds, made by a monitor that is gone then.
async function record(target) {
  const folder = await mkdtemp(join(tmpdir(), 'monitor-source-'));
  const source = await run(['--demo', '--port', '0', '--data', folder], null, /http:\/\/localhost:\d+/);
  const ask = (path, body) => fetch(`${source.text}/api/${path}`, {
    method: 'POST', headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body),
  }).then(answer => assert.ok(answer.ok, path));
  await ask('start', { channels: [0, 5], rateHz: 100, label: 'Greenhouse' });
  await new Promise(resolve => setTimeout(resolve, 3000));
  await ask('stop');
  // The copy comes after the answer, and the check for gaps after the copy.
  for (let i = 0; ; i++) {
    const { recordings } = await (await fetch(`${source.text}/api/state`)).json();
    if (recordings[0]?.health) break;
    assert.ok(i < 100, 'the recording did not arrive');
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  source.child.kill();
  await cp(join(folder, 'recordings'), target, { recursive: true });
}

before(async () => {
  const web = await mkdtemp(join(tmpdir(), 'monitor-web-'));
  const beside = await mkdtemp(join(tmpdir(), 'monitor-beside-'));
  await record(join(web, 'recordings'));
  const setup = await run(['--web-setup', '--data', web], `${password}\n\n`);
  const key = setup.text.match(/[0-9a-f]{64}/)[0];
  address = (await run(['--web', '--port', '0', '--data', web], null, /http:\/\/localhost:\d+/)).text;
  await run(['--link', address, '--data', beside], `${key}\n`);
  monitor = await run(['--demo', '--port', '0', '--data', beside], null, /http:\/\/localhost:\d+/);
  browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : { channel: 'chrome' });
});

after(async () => {
  await browser?.close();
  for (const child of running) child.kill();
});

beforeEach(async () => {
  page = await browser.newPage({ viewport: { width: 390, height: 800 } });
});
afterEach(() => page.close());

async function logIn(secret) {
  await page.getByLabel('Password', { exact: true }).fill(secret);
  await page.getByRole('button', { name: 'Log in' }).click();
}

test('INV-054, INV-057, INV-058: after the login, the page shows the board and offers no control', async () => {
  await page.goto(address);
  await logIn('not the password');
  await page.getByText('This is not the password.').waitFor();
  assert.equal(await page.locator('main').isVisible(), false);

  await logIn(password);
  await page.getByText('Board online').waitFor();
  assert.match(await page.locator('#reported').textContent(), /^Last report Today, /);
  for (const id of ['#start-form', '#collect', '#stop', '#card-section', '#address-section']) {
    assert.equal(await page.locator(id).isVisible(), false, id);
  }

  await page.getByRole('button', { name: 'Log out' }).click();
  await page.getByLabel('Password', { exact: true }).waitFor();
  assert.equal(await page.locator('main').isVisible(), false);
});

test('INV-057: a silent monitor is shown as silent, and not with its old state', async () => {
  await page.route('**/api/state', async route => {
    const answer = await route.fetch();
    if (!answer.ok()) return route.fulfill({ response: answer });
    const state = await answer.json();
    state.web = { isSilent: true, reportedAt: new Date(new Date().setHours(0, 0, 0, 0) - 9 * 3600e3).toISOString() };
    await route.fulfill({ json: state });
  });
  await page.goto(address);
  await logIn(password);
  await page.getByText('Monitor silent').waitFor();
  assert.match(await page.locator('#problem').textContent(), /^Its last report came Yesterday, /);
  assert.equal(await page.locator('#facts').textContent(), '');
});

for (const [isLive, words] of [
  [false, /recording to its SD card, and it goes on without the computer\.$/],
  [true, /recording straight to that computer\. Without the computer, it records nothing\.$/],
]) {
  test(`INV-178: a silent monitor and a recording ${isLive ? 'straight to the computer' : 'on the SD card'}`, async () => {
    await page.route('**/api/state', async route => {
      const answer = await route.fetch();
      if (!answer.ok()) return route.fulfill({ response: answer });
      const state = await answer.json();
      state.web = { isSilent: true, reportedAt: new Date().toISOString() };
      state.monitor.plan = { channels: [0], rateHz: 100, collectEveryMinutes: 15 };
      state.monitor.current = { name: 'a.bin', startedAt: new Date().toISOString(), isLive };
      await route.fulfill({ json: state });
    });
    await page.goto(address);
    await logIn(password);
    await page.getByText('Monitor silent').waitFor();
    assert.match(await page.locator('#problem').textContent(), words);
  });
}

test('INV-081, INV-082: a link shows the recording to a visitor, until the owner ends it', async () => {
  await page.goto(address);
  await logIn(password);
  await page.getByRole('button', { name: /^Share the recording/ }).click();
  await page.getByRole('button', { name: 'Make a link' }).click();
  const link = await page.getByLabel('Link', { exact: true }).inputValue();

  const visitor = await (await browser.newContext()).newPage();
  await visitor.goto(link);
  await visitor.getByText('Greenhouse').waitFor();
  assert.equal(await visitor.locator('.chart').count(), 2);
  assert.ok(await visitor.getByText('Save all samples as CSV').isVisible());

  await page.getByRole('button', { name: /^End the link/ }).click();
  await page.locator('#shares-section').waitFor({ state: 'hidden' });
  await visitor.reload();
  await visitor.getByText('The link has ended').waitFor();
  await visitor.context().close();
});

test('INV-172: the web version makes the report too, and only for the owner', async () => {
  const refused = await (await browser.newContext()).request.get(`${address}/at/1/api/report`);
  assert.equal(refused.status(), 401);
  await page.goto(address);
  await logIn(password);
  await page.getByRole('button', { name: /^Report of the recording/ }).click();
  await page.getByRole('button', { name: 'Make the report' }).click();
  await page.getByText('Save the report (PDF)').waitFor();
});

test('INV-084: a saved page opens from the disk, without a server', async () => {
  await page.goto(address);
  await logIn(password);
  await page.getByRole('button', { name: /^Share the recording/ }).click();
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByText('Save as a page').click()]);
  const file = join(await mkdtemp(join(tmpdir(), 'monitor-saved-')), download.suggestedFilename());
  await download.saveAs(file);

  const reader = await browser.newPage({ viewport: { width: 390, height: 800 } });
  await reader.goto(`file://${file}`);
  await reader.getByText('Greenhouse').waitFor();
  assert.equal(await reader.locator('.chart').count(), 2);
  assert.ok(await reader.getByText('does not hold every sample').isVisible());
  assert.equal(await reader.getByText('Save all samples as CSV').isVisible(), false);
  if (process.env.PICTURES) await reader.screenshot({ path: join(process.env.PICTURES, 'saved.png'), fullPage: true });
  await reader.close();
});
