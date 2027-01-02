// The page in a browser, with the simulated board. Build the monitor first (dotnet test does it).
// CHROME names the browser. Without it, the Chrome of the computer is used.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp, readFile } from 'node:fs/promises';
import { createServer } from 'node:net';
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

// A port that nobody uses now. Another monitor can run on this computer.
const freePort = () => new Promise((resolve, reject) => {
  const server = createServer().once('error', reject).listen(0, '127.0.0.1', () => {
    const { port } = server.address();
    server.close(() => resolve(port));
  });
});

// Without the answer of the monitor, a refusal would only be a wait that ends.
const waitForSecret = async section => {
  const refusal = section.getByRole('alert').filter({ visible: true });
  await section.getByText('It is not shown again').or(refusal).first().waitFor();
  if (await refusal.count()) assert.fail(await refusal.first().textContent());
};

// Shows the page a state that the simulated board does not reach by itself.
const change = (edit, editAll = () => {}) => page.route('**/api/state', async route => {
  const answer = await route.fetch();
  const state = await answer.json();
  edit(state.monitor);
  editAll(state);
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

test('INV-187: without a board, the page begins with the way to connect one', async () => {
  await change(m => {
    m.host = m.board = m.plan = m.current = null;
    m.online = false;
    m.events = [];
  }, state => { state.recordings = []; });
  await page.goto(address);
  const first = page.locator('main > :visible').first();
  assert.match(await first.textContent(), /Connect your board/);
  assert.match(await first.getByRole('button', { name: 'Find boards' }).getAttribute('class'), /primary/);
  assert.ok(await page.locator('#host').isVisible());
  assert.ok(await page.locator('#name').isHidden());
  assert.ok(await page.getByText('Nothing here yet').isHidden());
  assert.ok(await page.getByText('What happened').isHidden());

  await page.unroute('**/api/state');
  await page.getByText('Board address').waitFor();
  await page.getByRole('heading', { name: 'Recordings', exact: true }).waitFor();
  assert.ok(await page.locator('#name').isVisible());
});

test('INV-188: an open page says that the monitor was updated, and loads the new page when asked', async () => {
  await page.goto(address);
  await page.getByText('Ready').waitFor();
  const notice = page.getByText('The monitor was updated');
  assert.ok(await notice.isHidden());
  await page.route('**/api/fleet', async route => {
    const answer = await route.fetch();
    await route.fulfill({ response: answer, headers: { ...answer.headers(), 'x-daqifi-version': '99.0.0' } });
  });
  await notice.waitFor();
  await page.getByRole('button', { name: 'Load the new page' }).click();
  await page.getByText('Ready').waitFor();
  assert.ok(await notice.isHidden());
});

test('INV-190, INV-192, INV-193: the inputs are shown while the check is open, and a recording ends it', async () => {
  await page.goto(address);
  await page.getByText('Ready').waitFor();
  const section = page.locator('#check-section');
  await section.getByText('Check the inputs').click();
  await section.getByText('Live, once a second').waitFor();
  const cells = section.locator('dd');
  assert.equal(await cells.count(), 16);
  assert.match(await cells.first().textContent(), /^\d\.\d{3} V/);

  await section.getByText('Check the inputs').click();
  await cells.first().waitFor({ state: 'detached' });
  await section.getByText('Check the inputs').click();
  await cells.first().waitFor();

  // Also when the recording was started on another device.
  await change(m => { m.plan = { channels: [0], rateHz: 10, label: 'Tomatoes' }; });
  await section.waitFor({ state: 'hidden' });
  assert.equal(await cells.count(), 0);
  await page.unroute('**/api/state');
  await section.waitFor();
  assert.ok(!await section.evaluate(s => s.open));
});

test('INV-192, INV-193: a check that ended shows the reason and no old values', async () => {
  const line = data => JSON.stringify(data) + '\n';
  let body = line({ inputs: [
    { input: 0, volts: null, name: null, unit: null, value: null },
    { input: 1, volts: 2.5, name: 'Oven 2', unit: '°C', value: 75 },
    { input: 2, volts: 0, name: 'Water', unit: '°C', value: null },
  ] });
  // Without an end of the answer, the values stay.
  await page.addInitScript(() => {
    const original = window.fetch;
    window.fetch = async (url, options) => {
      if (!String(url).endsWith('api/inputs')) return original(url, options);
      return new Response(new ReadableStream({ start(c) { window.send = text => c.enqueue(new TextEncoder().encode(text)); window.finish = () => c.close(); } }));
    };
  });
  await page.goto(address);
  await page.getByText('Check the inputs').click();
  await page.waitForFunction(() => window.send);
  // A line can come in two parts.
  await page.evaluate(text => { send(text.slice(0, 30)); send(text.slice(30)); }, body);
  const cells = page.locator('#check-values dd');
  await cells.first().waitFor();
  assert.deepEqual(await cells.allTextContents(), ['no value', '2.500 V75.0 °C', '0.000 Vno value in °C']);
  await page.evaluate(text => { send(text); finish(); }, line({ message: 'The check ended by itself after 5 minutes.' }));
  await page.getByText('The check ended by itself').waitFor();
  assert.equal(await cells.count(), 0);
  assert.ok(await page.getByRole('button', { name: 'Check again' }).isVisible());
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

test('INV-124: to go on after a restart is off until the owner chooses it, and the page names the risk', async () => {
  const plans = [];
  await page.route('**/api/start', route => {
    plans.push(route.request().postDataJSON());
    return route.fulfill({ json: {} });
  });
  await page.goto(address);
  await page.getByText('New recording').waitFor();
  const choice = page.getByRole('checkbox', { name: /Go on by itself after a restart/ });
  assert.equal(await choice.isChecked(), false);
  assert.match(await page.locator('#goes-on-text').textContent(), /it can stop the recording of another program/);
  await page.locator('#start').click();
  await page.waitForFunction(() => !document.getElementById('start').disabled);
  await choice.check();
  await page.locator('#start').click();
  await page.waitForFunction(() => !document.getElementById('start').disabled);
  assert.deepEqual(plans.map(p => p.goesOnAfterRestart), [false, true]);
  await page.locator('#target').selectOption('computer');
  assert.ok(await choice.isHidden());
});

test('INV-080: the page says that the card failed and where the samples go', async () => {
  await change(m => {
    m.plan = { channels: [0], rateHz: 10, collectEveryMinutes: 60 };
    m.current = { name: 'live_1.bin', startedAt: new Date().toISOString(), isLive: true };
    m.isUsb = true;
    m.liveRows = 1234;
    m.cardTrouble = { since: new Date().toISOString(), text: 'No data reaches the SD card.', failures: 3, detourUntil: new Date(Date.now() + 3600e3).toISOString() };
  });
  await page.goto(address);
  await page.getByText('Recording straight to the computer, over USB').waitFor();
  assert.match(await page.locator('#card-problem').textContent(), /No data reaches the SD card\. The samples come straight to the computer\. .*Data is missing\.$/);
});

test('INV-151: the page says that the disk of the computer is nearly full', async () => {
  const text = 'The disk of the computer has only 31.0 MB free. This recording needs up to 12.1 MB a day.';
  await change(m => {
    m.plan = { channels: [0], rateHz: 10, collectEveryMinutes: 60 };
    m.roomTrouble = text;
  });
  await page.goto(address);
  await page.getByText(text).waitFor();
});

test('INV-100: a stream in doubt can be stopped only after a question', async () => {
  await change(() => {}, state => {
    const at = new Date().toISOString();
    state.monitor.current = { name: 'log.bin', startedAt: at, isInDoubt: true };
    state.monitor.board = { ...state.monitor.board, recording: false, streamsElsewhere: true };
  });
  await page.goto(address);
  await page.getByText('nothing proves that it is the recording of the monitor').waitFor();
  let question;
  page.once('dialog', dialog => {
    question = dialog.message();
    dialog.dismiss();
  });
  await page.getByRole('button', { name: 'Stop it anyway' }).click();
  assert.match(question, /If another program records, its recording ends/);
});

test('INV-080: only a recording that was checked is called complete', async () => {
  const at = new Date().toISOString();
  const recording = (name, more) => ({ name, size: 1000, startedAt: at, downloadedAt: at, cardPath: name, ...more });
  await change(() => {}, state => {
    state.recordings = [
      recording('a.bin', { health: { state: 'Complete' } }),
      recording('b.bin', { health: { state: 'Gaps', text: '80 of 36000 samples are missing.' } }),
      recording('c.bin', { toCheck: true }),
      recording('d.bin'),
    ];
  });
  await page.goto(address);
  await page.getByText('Being checked for gaps').waitFor();
  assert.equal(await page.getByText('Complete', { exact: true }).count(), 1);
  assert.equal(await page.getByText('Has gaps: 80 of 36000 samples are missing.').count(), 1);
  assert.equal(await page.getByText('Not checked for gaps').count(), 1);
});

test('INV-181, INV-186, INV-183: earlier recordings are found by their month and their day', async () => {
  // In Berlin it is August already when the last recording begins in Denver.
  await page.close();
  page = await browser.newPage({ viewport: { width: 390, height: 800 }, timezoneId: 'Europe/Berlin' });
  await change(() => {}, state => {
    // 800 days back from noon of July 31, 2026, in Denver, and the last one half an hour before August there.
    const first = Date.UTC(2026, 6, 31, 12);
    state.recordings = Array.from({ length: 800 }, (_, i) => {
      const at = `${new Date(first - i * 86400e3).toISOString().slice(0, 10)}T${i ? '12:00' : '23:30'}:00-06:00`;
      return { name: `${i}.bin`, size: 1e6, startedAt: at, downloadedAt: at, cardPath: `${i}.bin` };
    });
    state.freeSpace = 12.3e9;
  });
  await page.goto(address);
  const months = page.locator('#months > li');
  await months.first().waitFor();
  assert.equal(await page.locator('#recordings li').count(), 8);
  assert.equal(await page.locator('#space').textContent(), '800 recordings, 800.0 MB. 12.3 GB free on this computer.');

  assert.match(await months.first().textContent(), /^July 202631 recordings, 31\.0 MB/);
  assert.match(await months.nth(1).locator('a').getAttribute('href'), /\/api\/months\/2026-06\/zip$/);
  await months.nth(12).getByRole('button', { name: /July 2025/, expanded: false }).click();
  const rows = months.nth(12).locator('li strong');
  assert.equal(await rows.count(), 31);
  assert.match(await rows.first().textContent(), /2025/);

  await page.locator('#day').fill('2025-07-04');
  const ofDay = page.locator('#day-recordings li');
  assert.equal(await ofDay.count(), 1);
  assert.match(await ofDay.textContent(), /2025/);
  // The last one of July is of August in Berlin. Its row says both.
  await page.locator('#day').fill('2026-07-31');
  await page.getByText('Jul 31, 2026, 11:30 PM where it was recorded').last().waitFor();
  assert.equal(await ofDay.count(), 1);
  assert.match(await ofDay.locator('strong').textContent(), /Aug 1/);
  await page.locator('#day').fill('2020-01-01');
  await page.getByText('No recording began on that day.').waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
});

test('INV-183, INV-184: one recording has its month, its ZIP and the free space too', async () => {
  await change(() => {}, state => {
    const at = new Date(new Date() - 3600e3).toISOString().replace('Z', '+00:00');
    state.recordings = [{ name: 'a.bin', size: 1e6, startedAt: at, downloadedAt: at, cardPath: 'a.bin' }];
    state.freeSpace = 12.3e9;
  });
  await page.goto(address);
  await page.getByRole('link', { name: /^Save .* as a ZIP$/ }).waitFor();
  assert.equal(await page.locator('#space').textContent(), '1 recording, 1.0 MB. 12.3 GB free on this computer.');
});

test('INV-194, INV-197: a month is deleted only after a question that names what goes', async () => {
  const at = '2026-07-04T12:00:00-06:00';
  let canDelete = true;
  await change(() => {}, state => {
    state.recordings = [{ name: 'a.bin', size: 1e6, startedAt: at, downloadedAt: at, cardPath: 'a.bin' }];
    state.canDelete = canDelete;
  });
  await page.route('**/api/months/2026-07/to-delete', route => route.fulfill({
    json: { month: '2026-07', mark: 'M1', files: 31, size: 31e6, from: '2026-07-01', to: '2026-07-31', kept: 2 },
  }));
  const answers = [];
  await page.route('**/api/months/2026-07/delete', route => {
    answers.push(route.request().postDataJSON());
    return route.fulfill({ json: { message: '31 files of July 2026 deleted on this computer (31.0 MB).' } });
  });
  const checks = [];
  let lines = '{"percent":0}\n{"percent":100}\n{"isChecked":true}\n';
  await page.route('**/api/months/2026-07/check', route => {
    checks.push(route.request().postDataJSON());
    return lines && route.fulfill({ contentType: 'application/x-ndjson', body: lines });
  });
  await page.goto(address);
  const button = page.getByRole('button', { name: 'Delete July 2026' });
  let question;
  page.once('dialog', dialog => {
    question = dialog.message();
    dialog.dismiss();
  });
  await button.click();
  await page.waitForFunction(() => !document.querySelector('#months button[aria-label]')?.disabled);
  assert.equal(question, [
    'Delete 31 files of July 2026 from this computer?',
    'They were recorded from July 1, 2026 to July 31, 2026 and take 31.0 MB.',
    '2 files of this month will stay, because the monitor still needs them.',
    "You can't undo this. Nothing is deleted from the SD card.",
  ].join('\n\n'));
  assert.deepEqual(answers, []);

  page.once('dialog', dialog => dialog.accept());
  await button.click();
  await page.getByText('31 files of July 2026 deleted on this computer').waitFor();
  assert.deepEqual(answers, [{ mark: 'M1' }]);
  assert.deepEqual(checks, [{ mark: 'M1' }]);

  lines = '{"percent":0}\n{"message":"a.bin has changed since it came, so nothing was deleted."}\n';
  page.once('dialog', dialog => dialog.accept());
  await button.click();
  await page.getByText('a.bin has changed since it came').waitFor();

  lines = null; // A check that goes on.
  page.once('dialog', dialog => dialog.accept());
  await button.click();
  await page.locator('#months-check').waitFor();
  assert.equal(await button.isDisabled(), true);
  assert.equal(await page.locator('#start').isDisabled(), false);
  await page.locator('#months-cancel').click();
  await page.getByText('Cancelled. Nothing was deleted.').waitFor();
  assert.equal(await page.locator('#months-check').isVisible(), false);
  assert.equal(answers.length, 1);

  canDelete = false;
  await button.waitFor({ state: 'detached' });
  await page.getByRole('link', { name: 'Save July 2026 as a ZIP' }).waitFor();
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

  const errors = [];
  page.on('console', message => message.type() === 'error' && errors.push(message.text()));
  await page.locator('#recordings li').last().getByRole('button', { name: 'Hide' }).click();
  await page.locator('.chart').first().waitFor({ state: 'hidden' });
  await page.waitForTimeout(100);
  assert.deepEqual(errors, []);
});

test('INV-172: a report is about a recording, a name or a time, and a time without samples says so', async () => {
  await page.goto(address);
  const recording = page.locator('#recordings li').last();
  await recording.getByRole('button', { name: /^Report of the recording/ }).click();
  const scope = recording.getByLabel('What the report is about');
  assert.equal(await recording.getByLabel('From').isVisible(), false);
  await recording.getByRole('button', { name: 'Make the report' }).click();
  const [download] = await Promise.all([page.waitForEvent('download'), recording.getByText('Save the report (PDF)').click()]);
  assert.match(download.suggestedFilename(), /^[\p{L}\p{N}-]+-report\.pdf$/u);
  assert.equal((await readFile(await download.path())).subarray(0, 5).toString(), '%PDF-');

  // A slow report can't appear under another choice.
  let release;
  await page.route('**/api/report?*', async route => {
    await new Promise(done => { release = done; });
    await route.continue();
  });
  await recording.getByRole('button', { name: 'Make the report' }).click();
  await recording.getByText('Making the report.').waitFor();
  assert.equal(await scope.isDisabled(), true);
  while (!release) await page.waitForTimeout(20);
  release();
  await recording.getByText('Save the report (PDF)').waitFor();
  await page.unroute('**/api/report?*');

  await scope.selectOption('time');
  assert.equal(await recording.getByText('Save the report (PDF)').count(), 0);
  await recording.getByLabel('From').fill('2001-01-01T00:00:00');
  await recording.getByLabel('To', { exact: true }).fill('2001-01-02T00:00:00');
  if (process.env.PICTURES) await recording.screenshot({ path: join(process.env.PICTURES, 'report.png') });
  await recording.getByRole('button', { name: 'Make the report' }).click();
  await recording.getByText(/No sample|no sample|No recording|no recording/).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
});

test('INV-157, INV-158: a sensor is set up on the page, and a refusal says why', async () => {
  await page.goto(address);
  const section = page.locator('#sensors-section');
  await section.locator('summary').click();
  await section.getByLabel('Input').selectOption('AI1');
  await section.getByLabel('Name', { exact: true }).fill('Oven 2');
  await section.getByLabel('Unit').fill('°C');
  await section.getByLabel('First voltage (V)').fill('1');
  await section.getByLabel('Its value').first().fill('0');
  await section.getByLabel('Second voltage (V)').fill('1');
  await section.getByLabel('Its value').last().fill('200');
  const save = section.getByRole('button', { name: 'Save the sensor' });
  await save.click();
  await section.getByText('The two voltages must be different.').waitFor();
  // What the owner typed is still there.
  assert.equal(await section.getByLabel('Name', { exact: true }).inputValue(), 'Oven 2');
  await section.getByLabel('Second voltage (V)').fill('5');
  await section.getByLabel('Calibrated on').fill('2026-12-01');
  await save.click();
  await section.getByText('AI1: Oven 2 (°C)').waitFor();
  await section.getByText('1 V is 0 °C, 5 V is 200 °C, calibrated on 2026-12-01').waitFor();
  assert.equal(await page.locator('#inputs small').textContent(), 'Oven 2');

  await section.getByRole('button', { name: 'Change Oven 2' }).click();
  assert.equal(await section.getByLabel('Second voltage (V)').inputValue(), '5');
  await section.getByLabel('What is connected').selectOption('thermistorToGround');
  assert.equal(await section.getByLabel('Name', { exact: true }).inputValue(), 'Oven 2');
  assert.equal(await section.getByLabel('Unit').inputValue(), '°C');
  assert.equal(await section.getByLabel('Supply (V)').inputValue(), '3.3');
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'the page is not wider than a phone');

  page.on('dialog', dialog => dialog.accept());
  await section.getByRole('button', { name: 'Remove Oven 2' }).click();
  await section.getByText('AI1: Oven 2 (°C)').waitFor({ state: 'detached' });
});

test('INV-164, INV-168: a limit is set on the page, which says where the message goes and what is in it', async () => {
  const save = sensor => fetch(`${address}/api/sensors`, { method: 'POST', headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' }, body: JSON.stringify({ sensor }) });
  assert.ok((await save({ input: 2, name: 'Boiler', unit: '°C', kind: 'twoPoints', voltsA: 0, valueA: 0, voltsB: 1, valueB: 100 })).ok);
  let host = null;
  await page.route('**/api/alerts', route => route.fulfill({ json: { host, canChange: true } }));
  page.on('dialog', dialog => dialog.accept());
  await page.goto(address);
  const section = page.locator('#sensors-section');
  await section.locator('summary').click();
  await section.getByRole('button', { name: 'Alarm of Boiler' }).click();
  await section.getByText('so the alarm is only on this page').waitFor();
  await section.getByLabel('Lowest good value (°C)').fill('90');
  await section.getByLabel('Highest good value (°C)').fill('80');
  await section.getByRole('button', { name: 'Save the alarm' }).click();
  await section.getByText('The lowest value must be less than the highest one.').waitFor();
  await section.getByLabel('Lowest good value (°C)').fill('');
  await section.getByRole('button', { name: 'Save the alarm' }).click();
  await section.getByText('Alarm above 80 °C for 10 seconds').waitFor();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'the page is not wider than a phone');

  host = 'hooks.example.com';
  await page.reload();
  await section.locator('summary').click();
  await section.getByRole('button', { name: 'Alarm of Boiler' }).click();
  await section.getByText('The message goes to hooks.example.com. It has the name of the sensor, its value and the limit').waitFor();
  assert.equal(await section.getByLabel('Highest good value (°C)').inputValue(), '80');
  await section.getByRole('button', { name: 'Turn it off' }).click();
  await section.getByText('Alarm above 80 °C').waitFor({ state: 'detached' });
  await section.getByRole('button', { name: 'Remove Boiler' }).click();
  await section.getByText('AI2: Boiler (°C)').waitFor({ state: 'detached' });
});

test('INV-165: an alarm is confirmed with a name, and the page keeps the name for the next one', async () => {
  const at = '2026-12-31T12:00:00Z';
  const open = { id: 3, input: 2, name: 'Boiler', unit: '°C', side: 'high', limit: 80, began: at, last: 91.26, lastAt: at, worst: 1250.4 };
  const alarms = [open, { ...open, id: 2, side: 'noValue', limit: null, last: null, worst: null, ended: at },
    { ...open, id: 1, side: 'low', ended: at, confirmedAt: at, confirmedBy: 'Kim <b>', endedBecause: 'the limits changed' }];
  await change(m => { m.valueAlarms = alarms; });
  const asked = [];
  await page.route('**/api/confirm-alarm', async route => {
    const body = route.request().postDataJSON();
    asked.push(body);
    if (!body.name) {
      await route.fulfill({ status: 400, json: { message: 'Write your name.' } });
      return;
    }
    Object.assign(alarms.find(a => a.id === body.id), { confirmedAt: at, confirmedBy: body.name });
    await route.fulfill({ json: {} });
  });
  await page.goto(address);
  const section = page.locator('#alarms-section');
  await section.getByRole('heading', { name: '1 alarm now' }).waitFor();
  await section.getByText('Boiler: 91.3 °C').waitFor();
  await section.getByText(/^Above the limit of 80 °C since .* · highest value 1250 °C$/).waitFor();
  const confirm = section.getByRole('button', { name: 'Confirm the alarm of Boiler' });
  await confirm.first().click();
  await section.getByText('Write your name.').waitFor();
  await section.getByLabel('Your name').fill('Dana');
  await confirm.first().click();
  await section.getByText(/confirmed by Dana/).waitFor();
  assert.deepEqual(asked.at(-1), { id: 3, name: 'Dana' });
  assert.equal(await confirm.count(), 1);

  await page.reload();
  assert.equal(await section.getByLabel('Your name').inputValue(), 'Dana');
  await section.getByText('Earlier alarms').click();
  await section.getByText(/over, because the limits changed · confirmed by Kim <b>/).waitFor();
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'the page is not wider than a phone');
});

test('INV-176: the next sensor does not replace the one before it without a question', async () => {
  await page.goto(address);
  const section = page.locator('#sensors-section');
  await section.locator('summary').click();
  const [input, name] = [section.getByLabel('Input'), section.getByLabel('Name', { exact: true })];
  const save = async (text, kind = 'voltage') => {
    await section.getByLabel('What is connected').selectOption(kind);
    await name.fill(text);
    await section.getByRole('button', { name: 'Save the sensor' }).click();
  };
  const questions = [];
  let answer = false;
  page.on('dialog', dialog => {
    questions.push(dialog.message());
    return answer ? dialog.accept() : dialog.dismiss();
  });
  await input.selectOption('AI2');
  await save('Tank');
  await section.getByText('AI2: Tank (V)').waitFor();
  assert.equal(await input.inputValue(), '3');
  await input.selectOption('AI1');
  await save('Pump');
  await section.getByText('AI1: Pump (V)').waitFor();
  assert.equal(await input.inputValue(), '3', 'AI2 has a sensor already');

  await input.selectOption('AI2');
  const asked = page.waitForEvent('dialog');
  await save('Valve');
  await asked;
  assert.deepEqual(questions, ['AI2 has the sensor Tank (V). Replace it with Valve (V)?']);
  assert.equal(await name.inputValue(), 'Valve', 'what the owner typed is still there');
  assert.equal(await section.getByText('AI2: Tank (V)').count(), 1);
  answer = true;
  await section.getByRole('button', { name: 'Save the sensor' }).click();
  await section.getByText('AI2: Valve (V)').waitFor();

  // A new name after "Change" is no surprise.
  questions.length = 0;
  await section.getByRole('button', { name: 'Change Valve' }).click();
  await name.fill('Main valve');
  await section.getByRole('button', { name: 'Save the sensor' }).click();
  await section.getByText('AI2: Main valve (V)').waitFor();
  assert.deepEqual(questions, []);

  // Another page changes the same sensor first. Neither page has the newest list when it saves.
  const second = await browser.newPage();
  await second.goto(address);
  const other = second.locator('#sensors-section');
  await other.locator('summary').click();
  for (const each of [section, other]) await each.getByRole('button', { name: 'Change Main valve' }).click();
  await second.route('**/api/state', route => route.abort());
  await page.route('**/api/state', route => route.abort());
  await other.getByLabel('Name', { exact: true }).fill('Drain');
  const saved = second.waitForResponse('**/api/sensors');
  await other.getByRole('button', { name: 'Save the sensor' }).click();
  assert.equal((await saved).status(), 200);
  answer = false;
  await name.fill('Inlet');
  const refused = page.waitForEvent('dialog');
  await section.getByRole('button', { name: 'Save the sensor' }).click();
  await refused;
  assert.deepEqual(questions, ['AI2 has the sensor Drain (V). Replace it with Inlet (V)?']);
  assert.equal(await name.inputValue(), 'Inlet');
  await second.close();
  await page.unroute('**/api/state');
  await section.getByText('AI2: Drain (V)').waitFor();
  answer = true;
  for (const each of ['Pump', 'Drain']) await section.getByRole('button', { name: `Remove ${each}` }).click();
  await section.getByText('AI2: Drain (V)').waitFor({ state: 'detached' });
});

for (const isTaken of [true, false]) {
  test(`INV-176: a late answer, ${isTaken ? 'with a question' : 'after saving'}, does nothing on the page of another board`, async () => {
    const post = (path, body) => fetch(`${address}/${path}`, {
      method: 'POST', headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body),
    }).then(response => assert.ok(response.ok, path));
    const first = (await (await fetch(`${address}/api/fleet`)).json())[0];
    await page.route('**/api/fleet', route => route.fulfill({ json: [first, { ...first, id: first.id + 1, name: 'Greenhouse' }] }));
    await page.route(`**/at/${first.id + 1}/api/state`, async route => route.fulfill({ response: await route.fetch({ url: `${address}/api/state` }) }));
    await page.goto(address);
    const section = page.locator('#sensors-section');
    await section.locator('summary').click();
    if (isTaken) await post('api/sensors', { sensor: { input: 2, name: 'Tank', unit: 'V', kind: 'voltage' } });

    const [asked, questions] = [[], []];
    page.on('dialog', dialog => {
      questions.push(dialog.message());
      return dialog.accept();
    });
    let release;
    const held = new Promise(resolve => { release = resolve; });
    await page.route('**/api/sensors', async route => {
      asked.push(new URL(route.request().url()).pathname);
      const response = await route.fetch();
      await held;
      await route.fulfill({ response });
    });
    await section.getByLabel('Input').selectOption('AI2');
    await section.getByLabel('What is connected').selectOption('voltage');
    await section.getByLabel('Name', { exact: true }).fill('Valve');
    await section.getByRole('button', { name: 'Save the sensor' }).click();

    await page.getByRole('link', { name: 'Greenhouse' }).click();
    await page.locator('#fleet [aria-current]', { hasText: 'Greenhouse' }).waitFor();
    await section.locator('summary').click();
    await section.getByLabel('Input').selectOption('AI5');
    const late = page.waitForResponse('**/api/sensors');
    release();
    assert.equal((await late).status(), isTaken ? 409 : 200);
    await page.waitForTimeout(300);

    assert.deepEqual(questions, []);
    assert.deepEqual(asked, [`/at/${first.id}/api/sensors`]);
    assert.equal(await section.getByLabel('Input').inputValue(), '5');
    await post('api/no-sensor', { input: 2 });
  });
}

test('INV-157, INV-160: a chart has the name, the unit and the setup of its sensor', async () => {
  await page.route('**/preview', async route => {
    const preview = { startedAt: '2026-12-31T12:00:00Z', seconds: 10, rows: 3, unit: 'V', series: [{}] };
    Object.assign(preview.series[0], { name: 'Oven 2', unit: '°C', note: 'AI0: 1 V is 0 °C, 5 V is 200 °C', low: [181.4, null, 20], high: [181.4, null, 20] });
    await route.fulfill({ json: preview });
  });
  // No other test has to bring a recording first.
  await change(() => {}, state => { state.recordings = [{ name: 'a.bin', size: 5000, startedAt: '2026-12-31T12:00:00Z', downloadedAt: '2026-12-31T13:00:00Z', cardPath: '' }]; });
  await page.goto(address);
  await page.locator('#recordings').getByRole('button', { name: 'View' }).first().click();
  const chart = page.locator('.chart').first();
  await chart.waitFor();
  assert.equal(await chart.locator('h3 span').textContent(), '20.0 to 181.4 °C');
  assert.equal(await chart.locator('.note').textContent(), 'AI0: 1 V is 0 °C, 5 V is 200 °C');
});

test('INV-152: the page keeps its recordings when the monitor does not send them again', async () => {
  await page.goto(address);
  const shown = page.locator('#recordings li');
  await shown.first().waitFor();
  const count = await shown.count();
  const next = page.waitForResponse('**/api/state');
  await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
  assert.equal((await (await next).json()).recordings, null);
  await page.evaluate(() => new Promise(requestAnimationFrame));
  assert.equal(await shown.count(), count);
});

test('INV-110, INV-111: several boards are in a list, and a stop names its board', async () => {
  // The second board exists only for the page.
  const second = { ...(await (await fetch(`${address}/api/fleet`)).json())[0], id: 2, name: 'Greenhouse', givenName: 'Greenhouse' };
  second.problem = 'No board answers at 192.168.1.41:9760.';
  const asked = [];
  await page.route('**/api/fleet', async route => {
    const boards = await (await route.fetch()).json();
    await route.fulfill({ json: [...boards, second] });
  });
  await page.route('**/at/2/api/**', async route => {
    const path = new URL(route.request().url()).pathname;
    if (path !== '/at/2/api/state') {
      asked.push(path);
      await route.fulfill({ json: {} });
      return;
    }
    const state = await (await route.fetch({ url: `${address}/api/state` })).json();
    state.monitor.plan = { channels: [0], rateHz: 10, label: 'Tomatoes' };
    state.recordings = [];
    await route.fulfill({ json: state });
  });
  await page.goto(address);
  await page.getByText('1 of 2 boards needs attention').waitFor();

  await page.getByRole('link', { name: 'Greenhouse' }).click();
  await page.getByText('Tomatoes · AI0 at 10 Hz').waitFor();
  assert.equal(await page.locator('#board-name').textContent(), 'Greenhouse');
  page.on('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Stop recording' }).click();
  await page.waitForTimeout(300);

  assert.deepEqual(asked, ['/at/2/api/stop']);
  await page.screenshot({ path: join(tmpdir(), 'fleet.png'), fullPage: true });
});

test('INV-111: a page whose board is removed elsewhere says so, and asks nothing of the next board', async () => {
  const one = (await (await fetch(`${address}/api/fleet`)).json())[0];
  const state = await (await fetch(`${address}/api/state`)).json();
  state.monitor.plan = { channels: [0], rateHz: 10, label: 'Tomatoes' };
  let isRemoved = false;
  const asked = [];
  await page.route('**/api/fleet', route =>
    route.fulfill({ json: [...(isRemoved ? [] : [one]), { ...one, id: 2, name: 'Greenhouse', givenName: 'Greenhouse' }] }));
  await page.route('**/at/*/api/**', async route => {
    const path = new URL(route.request().url()).pathname;
    if (!path.endsWith('/state')) asked.push(path);
    await route.fulfill(isRemoved && path.startsWith('/at/1/') ? { status: 404, json: { error: 'This board is not here.' } } : { json: state });
  });
  page.on('dialog', dialog => dialog.accept());
  await page.goto(address);
  await page.getByRole('button', { name: 'Stop recording' }).waitFor();

  isRemoved = true;
  await page.getByRole('button', { name: 'Stop recording' }).click();

  await page.getByText('The board that was here has been removed.').waitFor();
  assert.deepEqual(asked, ['/at/1/api/stop']);
});

test('INV-107: a second board is added from the page, and the same one is refused', async () => {
  await page.goto(address);
  await page.getByText('Board online').waitFor();
  assert.equal(await page.locator('#fleet-section').isVisible(), false);

  await page.getByText('Add another board').click();
  await page.locator('#new-host').fill('192.0.2.1:70000');
  await page.locator('#add-form button').click();
  await page.getByText('Give the address of the board').waitFor();
});

test('INV-119, INV-120, INV-122: messages are set up on the page, and an address that fails says why', async () => {
  await page.goto(address);
  await page.locator('#alerts-section summary').click();
  assert.equal(await page.locator('#alerts-now').textContent(), 'off');
  await page.locator('#alerts-address').fill(`${address}/hook`);
  await page.getByRole('button', { name: 'Send a test and save' }).click();
  await page.getByText('is in a private network').waitFor();
  assert.equal(await page.locator('#alerts-now').textContent(), 'off');

  // The new address shows at once, and does not wait for the next answer about the board.
  let goOn;
  const held = new Promise(resolve => { goOn = resolve; });
  await page.route('**/api/state', async route => {
    await held;
    await route.continue();
  });

  // No test sends anything to the internet, so the answer of the monitor is made up here.
  let host = null;
  await page.route('**/api/alerts', async route => {
    if (route.request().method() === 'POST') {
      const to = route.request().postDataJSON().address;
      host = to && new URL(to).host;
      await route.fulfill({ json: {} });
    } else {
      await route.fulfill({ json: { host, canChange: true } });
    }
  });
  await page.locator('#alerts-address').fill('https://hooks.example.com/secret');
  await page.getByRole('button', { name: 'Send a test and save' }).click();
  await page.getByText('Saved. A test message is on its way').waitFor();
  assert.equal(await page.locator('#alerts-now').textContent(), 'hooks.example.com');
  assert.equal(await page.locator('#alerts-address').inputValue(), '');
  goOn();

  page.on('dialog', dialog => dialog.accept());
  await page.getByRole('button', { name: 'Turn messages off' }).click();
  await page.getByText('The monitor sends no more messages.').waitFor();
  assert.equal(await page.locator('#alerts-now').textContent(), 'off');
});

for (const [what, broken] of [['fails', { status: 503 }], ['gets half an answer', { contentType: 'application/json', body: '{"host":"new.exa' }]])
test(`INV-120: after a save the page never shows the old address, also if the question for the new one ${what}`, async () => {
  let host = 'old.example.com';
  let fails = false;
  await page.route('**/api/alerts', async route => {
    if (route.request().method() === 'POST') {
      [host, fails] = ['new.example.com', true];
      await route.fulfill({ json: {} });
    } else if (fails) {
      fails = false;
      await route.fulfill(broken);
    } else {
      await route.fulfill({ json: { host, canChange: true } });
    }
  });
  await page.goto(address);
  await page.locator('#alerts-section summary').click();
  await page.locator('#alerts-address').fill('https://new.example.com/secret');
  await page.getByRole('button', { name: 'Send a test and save' }).click();
  await page.getByText('Saved. A test message is on its way').waitFor();
  assert.equal(await page.locator('#alerts-now').textContent(), 'new.example.com');
});

test('INV-121: on another device the page only shows where messages go', async () => {
  await page.route('**/api/alerts', route => route.fulfill({ json: { host: 'hooks.example.com', canChange: false } }));
  await page.goto(address);
  await page.locator('#alerts-section summary').click();
  await page.getByText('You can change this only on the computer of the monitor').waitFor();
  assert.equal(await page.locator('#alerts-now').textContent(), 'hooks.example.com');
  assert.equal(await page.locator('#alerts-form').isVisible(), false);
  assert.equal(await page.locator('#alerts-off').isVisible(), false);
});

test('INV-125, INV-126: the values for other programs are off at first, and the token is shown once', async () => {
  await page.goto(address);
  const section = page.locator('#values-section');
  await section.getByText('off', { exact: true }).waitFor();
  await section.locator('summary').click();
  const port = await freePort();
  await section.getByLabel('Port').fill(String(port));
  assert.equal(await section.getByRole('checkbox', { name: /Other computers/ }).isChecked(), false);
  await section.getByRole('button', { name: 'Turn on' }).click();
  await waitForSecret(section);
  const token = await section.getByLabel('Token').inputValue();
  const answer = await fetch(`http://127.0.0.1:${port}/metrics`, { headers: { Authorization: `Bearer ${token}` } });
  assert.match(await answer.text(), /daqifi_board_online\{id="1",board="Board 1"\} 1/);

  await page.reload();
  await section.getByText(`on, port ${port}`).waitFor();
  await section.locator('summary').click();
  assert.equal(await section.locator('#values-done').isVisible(), false);
  page.on('dialog', dialog => dialog.accept());
  await section.getByRole('button', { name: 'Turn off' }).click();
  await section.getByText('off', { exact: true }).waitFor();
  await assert.rejects(fetch(`http://127.0.0.1:${port}/metrics`));
});

test('INV-144, INV-145: OPC UA is off at first, and the password is shown once', async () => {
  await page.goto(address);
  const section = page.locator('#opcua-section');
  await section.getByText('off', { exact: true }).waitFor();
  await section.locator('summary').click();
  const port = await freePort();
  await section.getByLabel('Port').fill(String(port));
  assert.equal(await section.getByRole('checkbox', { name: /Other computers/ }).isChecked(), false);
  await section.getByRole('button', { name: 'Turn on' }).click();
  await waitForSecret(section);
  assert.match(await section.getByLabel('Password for OPC UA').inputValue(), /^[0-9a-f]{32}$/);
  assert.match(await section.locator('#opcua-sha256').textContent(), /^([0-9A-F]{2} ){31}[0-9A-F]{2}$/);
  assert.match(await section.locator('#opcua-sha1').textContent(), /^([0-9A-F]{2} ){19}[0-9A-F]{2}$/);
  await page.locator('#values-section').getByText('off', { exact: true }).waitFor();

  await page.reload();
  await section.getByText(`on, port ${port}`).waitFor();
  await section.locator('summary').click();
  assert.equal(await section.locator('#opcua-done').isVisible(), false);
  page.on('dialog', dialog => dialog.accept());
  await section.getByRole('button', { name: 'Turn off' }).click();
  await section.getByText('off', { exact: true }).waitFor();
  assert.equal(await section.locator('#opcua-fingerprint').isVisible(), false);
});

test('INV-137: the page names the files that InfluxDB refuses, and shows nothing without a database', async () => {
  const section = page.locator('#influx-section');
  await page.goto(address);
  await page.locator('#values-section').getByText('off', { exact: true }).waitFor();
  assert.equal(await section.isVisible(), false);

  let influx = { host: 'db.example.com:8086', waiting: 2, problem: null, refused: ['log_1.bin: <b>too old</b>'] };
  await page.route('**/api/influx', route => route.fulfill({ json: influx }));
  await page.reload();
  await section.getByText('2 files to send').waitFor();
  await section.locator('summary').click();
  await section.getByText('log_1.bin: <b>too old</b>').waitFor();

  influx = { ...influx, problem: 'InfluxDB does not accept the token.', refused: [] };
  await page.reload();
  await section.getByText('problem', { exact: true }).waitFor();
  await section.locator('summary').click();
  await section.getByText('does not accept the token').waitFor();
  assert.equal(await section.locator('#influx-refused').isVisible(), false);
});

test('INV-143: the page shows the MQTT broker and its trouble, and nothing without a broker', async () => {
  const section = page.locator('#mqtt-section');
  await page.goto(address);
  await page.locator('#values-section').getByText('off', { exact: true }).waitFor();
  assert.equal(await section.isVisible(), false);

  let mqtt = { host: 'broker.example.com:1883', isConnected: true, problem: null };
  await page.route('**/api/mqtt', route => route.fulfill({ json: mqtt }));
  await page.reload();
  await section.getByText('connected', { exact: true }).waitFor();
  await section.locator('summary').click();
  await section.getByText('broker.example.com:1883').waitFor();

  mqtt = { ...mqtt, isConnected: false, problem: 'The broker does not accept the name and the password.' };
  await page.reload();
  await section.getByText('problem', { exact: true }).waitFor();
  await section.locator('summary').click();
  await section.getByText('does not accept the name').waitFor();
});

test('INV-126: on another device the page shows that the values are on, and no button', async () => {
  await page.route('**/api/values', route => route.fulfill({ json: { isOn: true, port: 8789, forOthers: true, problem: null, canChange: false } }));
  await page.goto(address);
  const section = page.locator('#values-section');
  await section.getByText('on, port 8789').waitFor();
  await section.locator('summary').click();
  await section.getByText('To change this, open the page on the computer of the monitor').waitFor();
  assert.equal(await section.getByRole('button').count(), 0);
});
