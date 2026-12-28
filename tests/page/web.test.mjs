// The web version in a browser. A monitor with the simulated board sends to it. Build the monitor first.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp } from 'node:fs/promises';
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

before(async () => {
  const web = await mkdtemp(join(tmpdir(), 'monitor-web-'));
  const beside = await mkdtemp(join(tmpdir(), 'monitor-beside-'));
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
  await page.getByLabel('Password').fill(secret);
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
  await page.getByLabel('Password').waitFor();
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
