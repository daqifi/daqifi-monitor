// The page in a browser, with the simulated board. Build the monitor first (dotnet test does it).
// CHROME names the browser. Without it, the Chrome of the computer is used.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, afterEach, before, beforeEach, test } from 'node:test';
import { chromium } from 'playwright-core';

const program = join(import.meta.dirname, '../../src/Daqifi.Monitor/bin/Debug/net10.0/Daqifi.Monitor.dll');
let monitor, browser, page, address;

before(async () => {
  // The system clears its folder for temporary files.
  const folder = await mkdtemp(join(tmpdir(), 'monitor-page-'));
  monitor = spawn('dotnet', [program, '--demo', '--port', '0', '--data', folder]);
  address = await new Promise((resolve, reject) => {
    let output = '';
    monitor.stdout.on('data', part => {
      output += part;
      const found = output.match(/http:\/\/localhost:\d+/);
      if (found) resolve(found[0]);
    });
    monitor.on('exit', code => reject(new Error(`The monitor ended with ${code}: ${output}`)));
  });
  browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : { channel: 'chrome' });
});

after(async () => {
  await browser?.close();
  monitor?.kill();
});

beforeEach(async () => {
  page = await browser.newPage({ viewport: { width: 390, height: 800 } });
});
afterEach(() => page.close());

// Shows the page a state that the simulated board does not reach by itself.
const change = edit => page.route('**/api/state', async route => {
  const answer = await route.fetch();
  const state = await answer.json();
  edit(state.monitor);
  await route.fulfill({ json: state });
});

test('INV-008: a board that is out of reach is shown with the time of the last contact', async () => {
  await change(m => {
    m.online = false;
    m.problem = 'No board answers at 192.168.1.40:9760.';
    m.lastSeenAt = new Date(new Date().setHours(0, 0, 0, 0) - 9 * 3600e3).toISOString();
  });
  await page.goto(address);
  await page.getByText('Board offline').waitFor();
  assert.match(await page.locator('#problem').textContent(), /^No board answers .* Last contact Yesterday, /);
});

test('INV-008: a page without its monitor says so', async () => {
  await page.goto(address);
  await page.getByText('Board online').waitFor();
  await page.route('**/api/state', route => route.abort());
  await page.evaluate(() => refresh());
  await page.getByText('No connection', { exact: true }).waitFor();
  assert.ok(await page.locator('#lost').isVisible());
});

test('INV-018: the form says how much a day needs and how long a collection pauses the recording', async () => {
  await page.goto(address);
  const estimate = page.locator('#estimate');
  await page.getByText('New recording').waitFor();
  assert.match(await estimate.textContent(), /10\.4 MB per day.*pauses for about 6 seconds/);
  for (let i = 1; i < 16; i++) await page.locator(`#inputs input[value="${i}"]`).check({ force: true });
  await page.locator('#rate').selectOption('1000');
  assert.match(await estimate.textContent(), /3\.6 GB per day.*pauses for about 9 minutes/);
  await page.locator('#every').selectOption('');
  assert.doesNotMatch(await estimate.textContent(), /pauses/);
});

test('INV-040, INV-041: the list of the card comes after a warning, without the files that are here', async () => {
  await page.goto(address);
  await page.locator('#card-section summary').click();
  let warning;
  page.once('dialog', dialog => {
    warning = dialog.message();
    dialog.dismiss();
  });
  await page.locator('#read-card').click();
  assert.match(warning, /WiFi of a board can stop/);
  const state = await (await page.request.get(`${address}/api/state`)).json();
  assert.equal(state.monitor.cardFiles, null);

  page.once('dialog', dialog => dialog.accept());
  await page.locator('#read-card').click();
  const files = page.locator('#card-files li');
  await files.nth(1).waitFor();
  await files.first().getByRole('button').click();
  await page.locator('#recordings li').first().waitFor();
  assert.equal(await files.count(), 1);
});

test('INV-017: during a recording the page shows the next collection, and a recording opens as a chart', async () => {
  await page.goto(address);
  await page.getByRole('button', { name: 'Start recording' }).click();
  await page.getByRole('heading', { name: 'Recording', exact: true }).waitFor();
  assert.match(await page.locator('#facts').textContent(), /Next collection(Today|[A-Z][a-z]+ \d+), \d/);
  await page.locator('#recordings li').last().getByRole('button', { name: 'View' }).click();
  await page.locator('.chart').nth(2).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
});
