'use strict';

const $ = id => document.getElementById(id);
const opened = new Map(); // The recordings with an open picture, by their list and name.
let state = null;
const openMonths = new Set();
let months = { of: null, all: [] }; // The recordings of each month, made again only for another list.
let busy = 0;
let fleet = [];

let alerts = null; // The server that gets the messages, and whether this device can change it.
let mqtt = null; // How the connection to the MQTT broker is.
let influx = null; // How the sending to InfluxDB goes.
let shown = null; // The number of the board on the page.
let version = null; // The version of the monitor that this page came from.
let visit = 0; // Goes up when the page goes to another board.

// The number of the board in the address of the page. Null: the first one at the time when the page opened.
const chosenBoard = () => location.hash.match(/^#board=(\d+)$/)?.[1] ?? null;
// Each request names the board on the page, so that nothing happens at another one.
const at = path => `at/${shown}/${path}`;

const bytes = n => n >= 1e9 ? `${(n / 1e9).toFixed(1)} GB` : n >= 1e6 ? `${(n / 1e6).toFixed(1)} MB` : n >= 1e3 ? `${(n / 1e3).toFixed(0)} KB` : `${n} bytes`;
// Made once: with a year of recordings, a new one for each date takes seconds.
const clock = new Intl.DateTimeFormat([], { hour: 'numeric', minute: '2-digit' });
const thisYear = new Intl.DateTimeFormat([], { month: 'short', day: 'numeric' });
const anyYear = new Intl.DateTimeFormat([], { year: 'numeric', month: 'short', day: 'numeric' });
const time = at => clock.format(new Date(at));
const day = at => {
  const date = new Date(at);
  const today = new Date();
  const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1);
  return date.toDateString() === today.toDateString() ? 'Today'
    : date.toDateString() === yesterday.toDateString() ? 'Yesterday'
      : (date.getFullYear() === today.getFullYear() ? thisYear : anyYear).format(date);
};
const when = at => `${day(at)}, ${time(at)}`;
function say(id, text) {
  $(id).hidden = !text;
  $(id).textContent = text ?? '';
}

async function ask(path, body) {
  const answer = await fetch(path, {
    method: 'POST',
    headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const result = await answer.json().catch(() => ({}));
  if (!answer.ok) throw Object.assign(new Error(result.message ?? 'The monitor could not do that.'), { result });
  return result;
}

// Runs one request of the user. The buttons wait, and a refusal is shown where the user asked.
async function act(answerId, action) {
  busy++;
  say(answerId, null);
  render();
  try {
    await action();
  } catch (e) {
    say(answerId, e instanceof TypeError ? 'No connection to the monitor.' : e.message);
  } finally {
    busy--;
    await refresh();
  }
}

async function refresh() {
  try {
    const address = chosenBoard();
    let answer = await fetch('api/fleet');
    const boards = answer.ok ? await answer.json() : [];
    const running = answer.headers.get('X-DAQiFi-Version');
    version ??= running;
    $('updated').hidden = !running || running === version;
    const board = Number(address ?? shown ?? boards[0]?.id);
    const before = shown === board ? state : null;
    if (answer.ok) answer = await fetch(`at/${board}/api/state`, { headers: before?.recordingsMark ? { 'X-DAQiFi-Recordings': before.recordingsMark } : {} });
    if (answer.status === 404) {
      // Another page has removed this board. The next one must not take its place without a word.
      if (address !== chosenBoard()) return;
      if (address) history.replaceState(null, '', location.pathname);
      clearPage();
      say('removed', 'The board that was here has been removed.');
      await refresh();
      return;
    }
    if (answer.status === 401) {
      state = null;
      opened.clear();
      document.querySelector('main').hidden = true;
      $('login').hidden = false;
      $('link').textContent = '';
      $('link').className = '';
      $('lost').hidden = true;
      return;
    }
    if (!answer.ok) throw new Error();
    const news = await answer.json();
    // The monitor leaves out a list that the page has already.
    news.recordings ??= before.recordings;
    // The owner can have chosen another board since the question.
    if (address !== chosenBoard()) return;
    [state, fleet, shown] = [news, boards, board];
    if (!news.web && !alerts) await askForAlerts();
    if (!news.web) {
      for (const offer of offers) await offer.ask();
      [influx, mqtt] = await Promise.all(['api/influx', 'api/mqtt'].map(path => fetch(path).then(answer => answer.ok ? answer.json() : null).catch(() => null)));
    }
    $('lost').hidden = true;
  } catch {
    $('lost').hidden = false;
  }
  render();
}

function render() {
  if (!state) return;
  document.querySelector('main').hidden = false;
  $('login').hidden = true;
  if (state.web) {
    renderWeb();
    return;
  }
  const m = state.monitor;
  const lost = !$('lost').hidden;
  const link = $('link');
  link.textContent = lost ? 'No connection' : !m.host ? 'No board' : m.online ? 'Board online' : m.problem ? 'Board offline' : 'Connecting';
  link.className = 'chip' + (lost || m.problem ? ' problem' : m.online ? ' good' : '');

  $('board-section').hidden = !m.host;
  // Without a board there is one thing to do, and nothing empty stands before it.
  if (!m.host) $('address-section').open = true;
  $('address-title').textContent = m.host ? 'Board address' : 'Connect your board';
  $('name-form').hidden = !m.host;
  $('find').classList.toggle('primary', !m.host);
  $('recordings-section').hidden = !m.host && !state.recordings.length;
  $('events-section').hidden = !m.host && !m.events.length;
  renderFleet();
  renderBoard(m);
  $('start-form').hidden = !m.host || !m.board || !!m.plan || m.board.recording || m.board.streamsElsewhere;
  $('check-section').hidden = $('start-form').hidden;
  if ($('check-section').hidden) $('check-section').open = false;
  if (m.board?.analogChannels) renderInputs(m.board.analogChannels, m.sensors ?? []);
  renderAlarms(m);
  renderSensors(m);
  renderEstimate();
  renderRecordings();
  renderCard(m);
  renderEvents(m.events);
  $('address-now').textContent = m.host ?? '';
  for (const button of document.querySelectorAll('.actions button, #start, #address-section button, #card-section button')) {
    button.disabled = busy > 0 || lost || !!m.activity;
  }
  renderAlerts();
  for (const offer of offers) offer.render();
  renderInflux();
  renderMqtt();
  // A long file of one board is no reason to wait with another one.
  for (const button of document.querySelectorAll('#add-section button, #alerts-section button, #values-section button, #opcua-section button')) button.disabled = busy > 0 || lost;
  for (const button of document.querySelectorAll('#months .delete')) button.disabled = isDeleting || lost;
}

const needsHelp = b => !!(b.isSilent && b.plan || b.problem || b.isInDoubt || b.hasAlarm || (b.plan && (b.cardTrouble || b.roomTrouble)));
const doing = b => b.isSilent ? 'The monitor is silent' : b.problem ? `No contact${b.lastSeenAt ? ` since ${when(b.lastSeenAt).replace(/^[TY]/, c => c.toLowerCase())}` : ''}`
  : b.hasAlarm ? 'A sensor has an alarm'
  : b.isInDoubt ? 'In use, perhaps by another program'
    : b.plan && b.cardTrouble ? 'The SD card is in trouble'
    : b.plan && b.roomTrouble ? 'The disk of the computer is nearly full'
      : b.activity ? b.activity.text
        : b.plan ? ['Recording', b.plan.label].filter(Boolean).join(' · ')
          : b.isRecording ? 'Recording, started by another program' : b.streamsElsewhere ? 'In use by another program'
            : b.host ? 'Ready' : 'No board chosen';

function renderFleet() {
  const several = fleet.length > 1;
  const here = fleet.find(b => b.id === shown);
  $('fleet-section').hidden = $('remove').hidden = $('board-name').hidden = !several;
  $('add-section').hidden = !!state.web || !state.monitor.host;
  const troubled = fleet.filter(needsHelp).length;
  $('fleet-headline').textContent = troubled ? `${troubled} of ${fleet.length} boards ${troubled === 1 ? 'needs' : 'need'} attention` : `${fleet.length} boards, all well`;
  $('board-name').textContent = here?.name ?? '';
  if (document.activeElement !== $('name') && $('name').dataset.of !== `${here?.id} ${here?.givenName}`) {
    $('name').value = here?.givenName ?? '';
    $('name').placeholder = here?.name ?? '';
    $('name').dataset.of = `${here?.id} ${here?.givenName}`;
  }
  list('fleet', several ? fleet : [], b => [b.id, b.name, doing(b), needsHelp(b), b === here], b => {
    const item = make('li');
    const link = make('a', null, { href: `#board=${b.id}`, ...(b === here ? { 'aria-current': 'true' } : {}) });
    link.append(make('strong', b.name), make('span', (needsHelp(b) ? 'Problem: ' : '') + doing(b), { class: needsHelp(b) ? 'is-problem' : 'quiet' }));
    item.append(link);
    return item;
  });
}

// On a server: the same page, but it only shows. The monitor beside the board sends the state once a minute.
function renderWeb() {
  const { reportedAt, isSilent } = state.web;
  const m = state.monitor;
  const lost = !$('lost').hidden;
  const old = isSilent && !!m;
  const link = $('link');
  renderFleet();
  link.textContent = lost ? 'No connection' : !m ? 'No monitor' : isSilent ? 'Monitor silent' : !m.host ? 'No board' : m.online ? 'Board online' : 'Board offline';
  link.className = 'chip' + (lost || old || m?.problem ? ' problem' : m?.online ? ' good' : '');
  $('no-report').hidden = !!m;
  $('board-section').hidden = !m?.host;
  if (m) {
    renderBoard(m);
    renderAlarms(m);
    renderEvents(m.events);
  }
  if (old) {
    $('headline').textContent = 'The monitor is silent';
    $('activity').hidden = true;
    $('facts').replaceChildren();
    const then = !m.plan || !m.current ? ''
      : m.current.isLive ? ' At that time the board was recording straight to that computer. Without the computer, it records nothing.'
        : ' At that time the board was recording to its SD card, and it goes on without the computer.';
    say('problem', `Its last report came ${when(reportedAt)}. Has its computer power and internet?${then}`);
  }
  $('collect').hidden = $('stop').hidden = $('stop-anyway').hidden = true;
  $('start-form').hidden = $('check-section').hidden = $('card-section').hidden = $('address-section').hidden = true;
  $('web-end').hidden = false;
  $('reported').textContent = reportedAt ? `Last report ${when(reportedAt)}` : '';
  renderRecordings();
  renderShares();
}

// What the board does at this moment, in the order of what matters most.
function headline({ board, plan, current, activity, isUsb }) {
  if (current?.isInDoubt) return 'In use, perhaps by another program';
  if (plan && current?.isLive) return `Recording straight to the computer, over ${isUsb ? 'USB' : 'WiFi'}`;
  if (plan && current) return 'Recording';
  if (board?.recording) return 'Recording, started by another program';
  if (board?.streamsElsewhere) return 'In use by another program';
  if (plan) return 'Between two files';
  if (activity) return 'Working';
  return board ? 'Ready' : 'No contact yet';
}

function subline({ board, plan, current, sensors }) {
  if (plan) {
    // The names of the file that runs. Those of the next one can be others.
    const named = current?.sensors ?? sensors ?? [];
    const inputs = plan.channels.map(c => named.find(s => s.input === c)?.name ?? `AI${c}`).join(', ');
    return [plan.label, `${inputs}${plan.digital ? ' and digital' : ''} at ${plan.rateHz} Hz`].filter(Boolean).join(' · ');
  }
  if (!board) return '';
  return board.firmware ? `${board.model} with firmware ${board.firmware}` : board.model;
}

function boardFacts(m) {
  const { board, plan, current } = m;
  const live = !!current?.isLive;
  const facts = [];
  if (plan && current) facts.push(['This file since', when(current.startedAt)]);
  if (live && m.liveRows != null) facts.push(['Samples in this file', m.liveRows.toLocaleString()]);
  if (plan) facts.push([live ? 'Next file' : 'Next collection', m.nextCollectionAt ? when(m.nextCollectionAt) : 'when you ask']);
  if (m.lastCollectedAt) facts.push(['Last collection', when(m.lastCollectedAt)]);
  if (board && !board.isOld) facts.push(['Battery', `${board.batteryPercent} %`]);
  if (m.space && !live) {
    const left = plan ? m.space.free / (rowSize(plan.channels.length, plan.digital) * plan.rateHz) : null;
    facts.push(['Free on the card', bytes(m.space.free) + (left && left < 30 * 86400 ? `, about ${length(left)}` : '')]);
  }
  return facts;
}

function renderBoard(m) {
  const doubt = !!m.current?.isInDoubt;
  const live = !!m.current?.isLive;
  const recording = !!(m.board?.recording || (m.plan && m.current && !doubt));
  $('headline').textContent = headline(m);
  $('subline').textContent = subline(m);
  say('problem', m.problem
    ? `${m.problem}${m.lastSeenAt ? ` Last contact ${when(m.lastSeenAt)}.` : ''}${recording && !live ? ' The board goes on recording to its card without the monitor.' : ''}`
    : null);
  say('doubt', doubt
    ? 'The board streams, and nothing proves that it is the recording of the monitor. If no other program uses the board, stop it here.'
    : null);
  $('stop-anyway').hidden = !doubt;
  const trouble = m.plan && m.cardTrouble;
  say('card-problem', trouble
    ? `The SD card is in trouble since ${when(trouble.since)}. ${trouble.text} ${trouble.detourUntil
      ? `The samples come straight to the computer. The card gets its next try ${when(trouble.detourUntil)}.`
      : 'The monitor started a new file on the card.'} Data is missing.`
    : null);
  say('room-problem', m.plan && m.roomTrouble);

  renderActivity(m.activity);
  $('facts').replaceChildren(...boardFacts(m).map(([name, value]) => {
    const pair = make('div');
    pair.append(make('dt', name), make('dd', value));
    return pair;
  }));
  $('collect').hidden = !m.plan;
  $('stop').hidden = !recording && !m.plan;
}

function renderActivity(activity) {
  $('activity').hidden = !activity;
  if (!activity) return;
  const { text, done, total } = activity;
  $('activity-text').textContent = total ? `${text}, ${bytes(done)} of ${bytes(total)}` : `${text}…`;
  if (total) $('activity-bar').value = done / total;
  else $('activity-bar').removeAttribute('value');
}

function renderInputs(count, sensors) {
  const names = JSON.stringify([count, sensors.map(s => [s.input, s.name])]);
  if ($('inputs').dataset.shown === names) return;
  const before = $('inputs').childElementCount === count ? chosen() : [0];
  $('inputs').dataset.shown = names;
  $('inputs').replaceChildren(...Array.from({ length: count }, (_, i) => {
    const label = make('label');
    const box = make('input', null, { type: 'checkbox', value: i });
    box.checked = before.includes(i);
    const text = make('span', `AI${i}`);
    const sensor = sensors.find(s => s.input === i);
    if (sensor) text.append(make('small', sensor.name, { title: sensor.name }));
    label.append(box, text);
    return label;
  }));
}

// The numbers that each kind of sensor needs: their names, the words on the page, and what to begin with.
const supply = ['supply', 'Supply (V)', 3.3];
const thermistor = [['r25', 'R25 (Ω)', 10000], ['beta', 'Beta (K)', 3950], ['resistor', 'Fixed resistor (Ω)', 10000], supply];
const sensorKinds = {
  twoPoints: { numbers: [['voltsA', 'First voltage (V)'], ['valueA', 'Its value'], ['voltsB', 'Second voltage (V)'], ['valueB', 'Its value']],
    help: 'For a sensor with a straight line, such as a pressure sensor or a load cell with its amplifier. Take two voltages and what they mean from its data sheet, or measure them.' },
  currentLoop: { numbers: [['resistor', 'Resistor (Ω)', 250], ['valueAt4', 'Value at 4 mA', 0], ['valueAt20', 'Value at 20 mA', 100]],
    help: 'The resistor goes from the input to GND, and the current of the transmitter flows through it. With 250 Ω that is 1 to 5 V. A broken wire shows as a value below the one at 4 mA.' },
  thermistorToGround: { numbers: thermistor, unit: '°C', help: 'The thermistor goes from the input to GND, and the fixed resistor from the input to the supply. R25 and Beta are in its data sheet.' },
  thermistorToSupply: { numbers: thermistor, unit: '°C', help: 'The thermistor goes from the input to the supply, and the fixed resistor from the input to GND. R25 and Beta are in its data sheet.' },
  voltage: { numbers: [], unit: 'V', help: 'The input gets a name, and its value stays in volts.' },
};

function renderSensors(m) {
  const sensors = m.sensors ?? [];
  $('sensors-section').hidden = !m.host;
  $('sensors-now').textContent = sensors.length || '';
  const count = m.board?.analogChannels || 16;
  if ($('sensor-input').childElementCount !== count) $('sensor-input').replaceChildren(...Array.from({ length: count }, (_, i) => make('option', `AI${i}`, { value: i })));
  const limits = m.limits ?? [];
  const limitOf = s => limits.find(l => l.input === s.input);
  const isWatched = s => !m.plan || m.plan.channels.includes(s.input);
  renderLimitForm(sensors);
  list('sensors', sensors, s => [s, limitOf(s), isWatched(s)], s => {
    const item = make('li', null, { class: 'row' });
    const words = make('span');
    words.append(make('strong', `AI${s.input}: ${s.name} (${s.unit})`), make('br'), make('span', s.text, { class: 'quiet' }));
    if (limitOf(s)) {
      words.append(make('br'), make('span', `Alarm ${limitText(limitOf(s), s.unit)}`, { class: 'quiet' }));
      if (!isWatched(s)) words.append(make('br'), make('span', `AI${s.input} is not in this recording, so nothing watches it.`, { class: 'is-problem' }));
    }
    const alarm = make('button', 'Alarm', { type: 'button', 'aria-label': `Alarm of ${s.name}` });
    alarm.addEventListener('click', () => openLimit(s, limitOf(s)));
    const change = make('button', 'Change', { type: 'button', 'aria-label': `Change ${s.name}` });
    change.addEventListener('click', () => {
      fillSensor(s);
      changing = s;
      $('sensor-name').focus();
    });
    const remove = make('button', 'Remove', { type: 'button', 'aria-label': `Remove ${s.name}` });
    remove.addEventListener('click', () => {
      if (window.confirm(`Remove ${s.name}${limitOf(s) ? ' and its alarm' : ''}? The files that are here keep the sensor.`)) act('sensors-answer', () => ask(at('api/no-sensor'), { input: s.input }));
    });
    const buttons = make('div', null, { class: 'actions' });
    buttons.append(alarm, change, remove);
    item.append(words, buttons);
    return item;
  });
}

const limitText = ({ low, high, afterSeconds }, unit) =>
  [low != null && `below ${low} ${unit}`, high != null && `above ${high} ${unit}`].filter(Boolean).join(' or ') + (afterSeconds ? ` for ${afterSeconds} seconds` : '');

function openLimit(s, limit) {
  $('limit-form').dataset.input = s.input;
  $('limit-form').hidden = false;
  $('limit-headline').textContent = `Alarm of ${s.name}`;
  $('limit-low-name').textContent = `Lowest good value (${s.unit})`;
  $('limit-high-name').textContent = `Highest good value (${s.unit})`;
  $('limit-low').value = limit?.low ?? '';
  $('limit-high').value = limit?.high ?? '';
  $('limit-after').value = limit?.afterSeconds ?? 10;
  $('limit-off').hidden = !limit;
  $('limit-high').focus();
}

function renderLimitForm(sensors) {
  const form = $('limit-form');
  // Another page can have removed the sensor, or the owner chose another board.
  if (!sensors.some(s => s.input === Number(form.dataset.input))) form.hidden = true;
  $('limit-messages').textContent = alerts?.host
    ? `The message goes to ${alerts.host}. It has the name of the sensor, its value and the limit, and it comes again every 15 minutes until somebody confirms the alarm here.`
    : 'No address for messages is set up, so the alarm is only on this page. You can set one up below, under “Messages when something is wrong”.';
}

// As the monitor rounds them in its messages.
const rounded = v => v.toFixed(Math.abs(v) >= 1000 ? 0 : Math.abs(v) >= 10 ? 1 : 3);
const needsSomebody = a => !a.ended || !a.confirmedAt;

function alarmWords(a) {
  const words = make('span');
  const value = v => `${rounded(v)} ${a.unit}`;
  const what = a.side === 'high' ? `Above the limit of ${a.limit} ${a.unit}` : a.side === 'low' ? `Below the limit of ${a.limit} ${a.unit}` : 'No value, so look at the wire of the sensor';
  // In the middle of a sentence, "today" has no capital.
  const moment = time => when(time).replace(/^(Today|Yesterday)/, d => d.toLowerCase());
  const facts = [
    a.ended ? `${what}, ${moment(a.began)} to ${moment(a.ended)}` : `${what} since ${moment(a.began)}`,
    a.worst != null && `${a.side === 'high' ? 'highest' : 'lowest'} value ${value(a.worst)}`,
    a.endedBecause && `over, because ${a.endedBecause}`,
    a.confirmedAt && `confirmed by ${a.confirmedBy}, ${moment(a.confirmedAt)}`,
  ];
  words.append(make('strong', a.ended || a.last == null ? a.name : `${a.name}: ${value(a.last)}`), make('br'), make('span', facts.filter(Boolean).join(' · '), { class: a.ended ? 'quiet' : 'is-problem' }));
  return words;
}

// On a server, the page only shows them.
function renderAlarms(m) {
  const all = m.valueAlarms ?? [];
  const now = all.filter(needsSomebody);
  const open = now.filter(a => !a.ended).length;
  const old = all.filter(a => !needsSomebody(a));
  const canConfirm = !state.web && now.some(a => !a.confirmedAt);
  $('alarms-section').hidden = !all.length;
  $('alarms-headline').textContent = open ? `${open} ${open === 1 ? 'alarm' : 'alarms'} now` : now.length ? 'Alarms that nobody has confirmed' : 'No alarm now';
  $('alarms-who').hidden = !canConfirm;
  list('alarms', now, a => [a, canConfirm, day(a.began)], a => {
    const item = make('li', null, { class: 'row' });
    item.append(alarmWords(a));
    if (canConfirm && !a.confirmedAt) {
      const confirm = make('button', 'Confirm', { type: 'button', 'aria-label': `Confirm the alarm of ${a.name}` });
      confirm.addEventListener('click', () => {
        const name = $('alarms-name').value.trim();
        if (!name) $('alarms-name').focus();
        remember('name', name);
        act('alarms-answer', () => ask(at('api/confirm-alarm'), { id: a.id, name }));
      });
      item.append(confirm);
    }
    return item;
  });
  $('alarms-old-section').hidden = !old.length;
  $('alarms-csv').hidden = !!state.web;
  $('alarms-csv').href = at('api/alarms.csv');
  list('alarms-old', old, a => [a, day(a.began)], a => {
    const item = make('li');
    item.append(alarmWords(a));
    return item;
  });
}

// A browser can refuse to keep anything. Then the person writes the name each time.
function remember(key, value) {
  try {
    localStorage.setItem(key, value);
  } catch { /* As before. */ }
}
function remembered(key) {
  try {
    return localStorage.getItem(key) ?? '';
  } catch {
    return '';
  }
}

let check = null; // Ends the check of the inputs that runs.

function showReadings(inputs) {
  // The same cells stay, so that a screen reader and a selection keep their place.
  const box = $('check-values');
  if (box.childElementCount !== inputs.length) box.replaceChildren(...inputs.map(() => {
    const pair = make('div');
    pair.append(make('dt'), make('dd'));
    return pair;
  }));
  inputs.forEach(({ input, volts, name, unit, value }, i) => {
    const [label, text] = box.children[i].children;
    label.textContent = name ? `AI${input} · ${name}` : `AI${input}`;
    text.replaceChildren(make('span', volts == null ? 'no value' : `${volts.toFixed(3)} V`));
    // A sensor that is only a name gives the volts again.
    if (name && volts != null && !(unit === 'V' && value === volts)) text.append(make('small', value == null ? `no value in ${unit}` : `${number(value)} ${unit}`));
  });
}

// The lines of JSON that the monitor sends one after another.
async function* linesOf(answer) {
  const reader = answer.body.pipeThrough(new TextDecoderStream()).getReader();
  for (let rest = ''; ;) {
    const { value, done } = await reader.read();
    if (done) return;
    const lines = (rest + value).split('\n');
    rest = lines.pop();
    yield* lines.map(JSON.parse);
  }
}

// Runs until the page ends it, or the monitor does and says why.
async function startCheck() {
  endCheck();
  const mine = check = new AbortController();
  $('check-again').hidden = true;
  $('check-state').textContent = 'Asking the board. If it is in standby, this takes some seconds.';
  let end = null;
  try {
    const answer = await fetch(at('api/inputs'), { method: 'POST', headers: { 'X-DAQiFi-Monitor': '1' }, signal: mine.signal });
    if (!answer.ok) throw new Error();
    for await (const line of linesOf(answer)) {
      if (check !== mine) break;
      if (line.inputs) {
        showReadings(line.inputs);
        $('check-state').textContent = 'Live, once a second.';
      } else end = line.message;
    }
  } catch {
    // The page ended it, or the monitor is gone.
  }
  if (check !== mine) return;
  // Old values must not look like those of now.
  endCheck();
  $('check-state').textContent = end ?? 'No connection to the monitor.';
  $('check-again').hidden = false;
}

function endCheck() {
  check?.abort();
  check = null;
  $('check-values').replaceChildren();
}
$('check-section').addEventListener('toggle', () => $('check-section').open ? startCheck() : endCheck());
$('check-again').addEventListener('click', startCheck);

let changing = null; // The sensor that the owner has in the form, to change it.

// Writes a sensor into the form, or an empty one of its kind.
function fillSensor({ input, name = '', unit, kind, calibratedOn, ...numbers }) {
  const { numbers: wanted, help, unit: usual } = sensorKinds[kind] ?? sensorKinds.twoPoints;
  if (input != null) $('sensor-input').value = input;
  $('sensor-name').value = name;
  $('sensor-kind').value = kind in sensorKinds ? kind : 'twoPoints';
  $('sensor-unit').value = unit ?? usual ?? '';
  $('sensor-unit').readOnly = kind === 'voltage';
  $('sensor-date').value = calibratedOn ?? '';
  $('sensor-help').textContent = help;
  $('sensor-numbers').replaceChildren(...wanted.map(([key, words, first]) => {
    const label = make('label', words);
    const box = make('input', null, { type: 'number', step: 'any', required: '', 'data-key': key });
    box.value = numbers[key] ?? first ?? '';
    label.append(box);
    return label;
  }));
}

// Measured on files of a board: a row has about 10 bytes, and each input up to 2 more.
const rowSize = (inputs, digital) => 10 + 2 * inputs + (digital ? 4 : 0);
const chosen = () => [...document.querySelectorAll('#inputs input:checked')].map(i => Number(i.value));

function renderEstimate() {
  const inputs = chosen().length;
  if (!inputs) {
    $('estimate').textContent = 'Choose at least one input.';
    return;
  }
  const perSecond = rowSize(inputs, $('digital').checked) * Number($('rate').value);
  const every = Number($('every').value);
  // About 290 KB per second, measured by the firmware tests, and some seconds to stop and start.
  const withoutCard = $('target').value === 'computer';
  $('restart-choice').hidden = withoutCard;
  const pause = every ? 5 + perSecond * every * 60 / 290e3 : 0;
  $('estimate').textContent = `About ${bytes(perSecond * 86400)} per day.`
    + (withoutCard ? ' While the monitor or the connection is down, nothing is recorded.' : every ? ` The recording pauses for about ${length(pause)} at each collection, because the board can't record and send at the same time.` : '');
}

// A list is built again only if it changed, so that an open picture and the focus stay.
function list(id, items, key, build) {
  const parent = $(id);
  const now = JSON.stringify(items.map(key));
  if (parent.dataset.shown === now) return;
  parent.dataset.shown = now;
  parent.replaceChildren(...items.map(build));
}

// By the clock where it was recorded, which is in the text of the time. The browser can be in another zone.
const beganAt = r => r.startedAt ?? r.downloadedAt;
const monthName = new Intl.DateTimeFormat([], { year: 'numeric', month: 'long', timeZone: 'UTC' });
const calendarDay = new Intl.DateTimeFormat([], { year: 'numeric', month: 'long', day: 'numeric', timeZone: 'UTC' });
const wallClock = new Intl.DateTimeFormat([], { year: 'numeric', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', timeZone: 'UTC' });
// The time on that clock, if the one of the browser shows another.
const timeThere = at => {
  const there = new Date(`${at.slice(0, 19)}Z`);
  const here = new Date(at);
  return there.getTime() - Math.floor(here / 1000) * 1000 === -here.getTimezoneOffset() * 60000 ? null : `${wallClock.format(there)} where it was recorded`;
};
const sizeOf = recordings => recordings.reduce((sum, r) => sum + r.size, 0);
const count = recordings => `${recordings.length.toLocaleString()} ${recordings.length === 1 ? 'recording' : 'recordings'}`;

function renderRecordings() {
  const all = state.recordings;
  $('no-recordings').hidden = all.length > 0;
  listRecordings('recordings', all.slice(0, 8));
  $('earlier').hidden = all.length === 0;
  if (all.length === 0) return;

  $('space').textContent = `${count(all)}, ${bytes(sizeOf(all))}.${state.freeSpace == null ? '' : ` ${bytes(state.freeSpace)} free on ${state.web ? 'the server' : 'this computer'}.`}`;
  const chosen = $('day').value;
  const ofDay = chosen ? all.filter(r => beganAt(r).startsWith(chosen)) : [];
  $('no-day').hidden = !chosen || ofDay.length > 0;
  listRecordings('day-recordings', ofDay);

  if (months.of !== all) {
    const byMonth = new Map();
    for (const r of all) {
      const month = beganAt(r).slice(0, 7);
      if (!byMonth.has(month)) byMonth.set(month, []);
      byMonth.get(month).push(r);
    }
    months = { of: all, all: [...byMonth].sort(([a], [b]) => a < b ? 1 : -1) };
  }
  list('months', months.all, ([month, recordings]) => [at(month), recordings.length, sizeOf(recordings), state.canDelete], ([month, recordings]) => {
    const item = make('li');
    const row = make('div', null, { class: 'month' });
    const name = monthName.format(new Date(`${month}-01T00:00:00Z`));
    const toggle = make('button', null, { type: 'button', class: 'toggle', 'aria-expanded': openMonths.has(month) });
    toggle.append(name, make('span', `${count(recordings)}, ${bytes(sizeOf(recordings))}`, { class: 'quiet' }));
    toggle.addEventListener('click', () => {
      if (!openMonths.delete(month)) openMonths.add(month);
      toggle.setAttribute('aria-expanded', openMonths.has(month));
      renderRecordings();
    });
    row.append(toggle, make('a', 'Save as ZIP', { class: 'button', href: at(`api/months/${month}/zip`), download: '', 'aria-label': `Save ${name} as a ZIP` }));
    if (state.canDelete) {
      const remove = make('button', 'Delete', { type: 'button', class: 'delete', 'aria-label': `Delete ${name}` });
      remove.addEventListener('click', () => deleteMonth(month, name));
      row.append(remove);
    }
    item.append(row, make('ul', null, { id: `month-${month}`, class: 'recordings' }));
    return item;
  });
  for (const [month, recordings] of months.all) listRecordings(`month-${month}`, openMonths.has(month) ? recordings : []);
}

// The question names what the monitor would delete, and the answer goes back with the mark of exactly that.
let isDeleting = false;
async function deleteMonth(month, name) {
  isDeleting = true;
  say('months-answer', null);
  say('months-done', null);
  render();
  try {
    await askAndDelete(month, name);
  } catch (e) {
    say('months-answer', e instanceof TypeError ? 'No connection to the monitor.' : e.message);
  } finally {
    isDeleting = false;
    await refresh();
  }
}

// Not one request of act(), because the other buttons must not wait for a check of some minutes.
async function askAndDelete(month, name) {
  const path = at(`api/months/${month}`);
  const answer = await fetch(`${path}/to-delete`);
  const found = await answer.json().catch(() => ({}));
  if (!answer.ok) throw new Error(found.message ?? 'The monitor could not do that.');
  const files = n => `${n.toLocaleString()} ${n === 1 ? 'file' : 'files'}`;
  const day = text => calendarDay.format(new Date(`${text}T00:00:00Z`));
  const days = found.from === found.to ? `on ${day(found.from)}` : `from ${day(found.from)} to ${day(found.to)}`;
  const question = [
    `Delete ${files(found.files)} of ${name} from this computer?`,
    `They were recorded ${days} and take ${bytes(found.size)}.`,
    found.kept ? `${files(found.kept)} of this month will stay, because the monitor still needs ${found.kept === 1 ? 'it' : 'them'}.` : '',
    'You can\'t undo this. Nothing is deleted from the SD card.',
  ].filter(Boolean).join('\n\n');
  if (!window.confirm(question)) return;
  const isChecked = await checkMonth(path, found.mark);
  say('months-done', isChecked ? (await ask(`${path}/delete`, { mark: found.mark })).message : 'Cancelled. Nothing was deleted.');
}

// The monitor reads all files before it deletes one. That can take minutes, and nothing is deleted until it is done. False: the owner cancelled it.
async function checkMonth(path, mark) {
  const stop = new AbortController();
  const cancel = () => stop.abort();
  $('months-cancel').addEventListener('click', cancel);
  $('months-state').textContent = 'Checking the files.';
  $('months-check').hidden = false;
  try {
    const answer = await fetch(`${path}/check`, {
      method: 'POST',
      headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' },
      body: JSON.stringify({ mark }),
      signal: stop.signal,
    });
    let last = {};
    if (answer.ok) {
      for await (last of linesOf(answer)) {
        if (last.percent != null) $('months-state').textContent = `Checking the files: ${last.percent}%. Nothing is deleted yet.`;
      }
    }
    if (stop.signal.aborted) return false;
    if (!last.isChecked) throw new Error(last.message ?? 'The monitor could not check the files, so nothing was deleted.');
    return true;
  } catch (e) {
    if (stop.signal.aborted) return false;
    throw e;
  } finally {
    $('months-cancel').removeEventListener('click', cancel);
    $('months-check').hidden = true;
  }
}

// The same recording can be in several lists. Each one has a picture of its own.
function listRecordings(id, recordings) {
  list(id, recordings, r => [at(r.name), r.size, day(beganAt(r)), r.toCheck, r.health], r => {
    const place = `${id}/${r.name}`;
    const item = make('li');
    const text = make('p');
    text.append(make('strong', r.startedAt ? when(r.startedAt) : r.name), make('br'), make('span', [r.startedAt && timeThere(r.startedAt), r.label, bytes(r.size)].filter(Boolean).join(' · '), { class: 'quiet' }));
    const [mark, words] = health(r);
    const checked = make('span', mark, { class: `health ${r.health?.state.toLowerCase() ?? ''}` });
    text.append(make('br'), checked, words ? ` ${words}` : '');
    const path = at(`api/recordings/${encodeURIComponent(r.name)}`);
    const view = make('button', opened.has(place) ? 'Hide' : 'View', { type: 'button', 'aria-expanded': opened.has(place) });
    const picture = opened.get(place) ?? make('div', null, { class: 'picture' });
    view.addEventListener('click', async () => {
      if (opened.delete(place)) {
        picture.replaceChildren();
      } else {
        opened.set(place, picture);
        await showPicture(picture, path);
      }
      view.textContent = opened.has(place) ? 'Hide' : 'View';
      view.setAttribute('aria-expanded', opened.has(place));
    });
    const actions = make('div', null, { class: 'actions' });
    actions.append(view, make('a', 'CSV', { class: 'button', href: `${path}/csv`, download: '' }), make('a', 'Original', { class: 'button', href: path, download: '' }));
    const answer = make('p', null, { class: 'notice', role: 'status' });
    answer.hidden = true;
    const share = make('button', 'Share', { type: 'button', 'aria-label': `Share the recording of ${r.startedAt ? when(r.startedAt) : r.name}` });
    share.addEventListener('click', () => showSharing(answer, r, path));
    const report = make('button', 'Report', { type: 'button', 'aria-expanded': false, 'aria-label': `Report of the recording of ${r.startedAt ? when(r.startedAt) : r.name}` });
    const reporting = make('form', null, { class: 'notice' });
    reporting.hidden = true;
    report.addEventListener('click', () => {
      reporting.hidden = !reporting.hidden;
      report.setAttribute('aria-expanded', !reporting.hidden);
      if (!reporting.hidden) showReport(reporting, r);
    });
    actions.append(report, share);
    item.append(text, actions, answer, reporting, picture);
    return item;
  });
}

// A long recording is many files, one for each collection. So a report is about one file, a name or a time.
function showReport(form, r) {
  const same = r.label ? state.recordings.filter(o => o.label === r.label).length : 0;
  const scope = make('select', null, { 'aria-label': 'What the report is about' });
  scope.append(make('option', 'This recording', { value: 'name' }));
  if (same > 1) scope.append(make('option', `All ${same} recordings named “${r.label}”`, { value: 'label' }));
  scope.append(make('option', 'All recordings in a time', { value: 'time' }));
  const field = (words, at) => {
    const input = make('input', null, { type: 'datetime-local', step: 1 });
    input.value = localTime(at);
    const label = make('label', `${words} `);
    label.append(input);
    return [label, input];
  };
  const start = new Date(r.startedAt ?? r.downloadedAt);
  const [fromLabel, from] = field('From', start);
  const [toLabel, to] = field('To', new Date());
  const times = make('div', null, { class: 'times' });
  times.append(fromLabel, toLabel);
  times.hidden = true;
  from.disabled = to.disabled = true;
  scope.addEventListener('change', () => { times.hidden = from.disabled = to.disabled = scope.value !== 'time'; });
  // While a report is made, the choice stays as it is. Otherwise the report would appear under another one.
  const wait = isOn => {
    go.disabled = scope.disabled = isOn;
    from.disabled = to.disabled = isOn || scope.value !== 'time';
  };
  form.oninput = () => result.replaceChildren(); // A finished report is about the choice before.
  const go = make('button', 'Make the report', { type: 'submit' });
  const result = make('p', null, { role: 'status' });
  form.onsubmit = async event => {
    event.preventDefault();
    const choice = new URLSearchParams(scope.value === 'name' ? { name: r.name } : scope.value === 'label' ? { label: r.label } : {});
    if (scope.value === 'time') {
      if (from.value) choice.set('from', new Date(from.value).toISOString());
      if (to.value) choice.set('to', new Date(to.value).toISOString());
    }
    wait(true);
    result.textContent = 'Making the report. A long recording can take some minutes.';
    try {
      const answer = await fetch(at(`api/report?${choice}`));
      if (!answer.ok) throw new Error((await answer.json().catch(() => ({}))).message);
      if (form.dataset.file) URL.revokeObjectURL(form.dataset.file);
      form.dataset.file = URL.createObjectURL(await answer.blob());
      const name = `${(scope.value === 'name' ? r.name.replace(/\.[^.]*$/, '') : scope.value === 'label' ? r.label : 'recordings').replace(/[^\p{L}\p{N}]+/gu, '-')}-report.pdf`;
      result.replaceChildren(make('a', 'Save the report (PDF)', { class: 'button', href: form.dataset.file, download: name }));
    } catch (e) {
      result.textContent = (e instanceof TypeError ? '' : e.message) || 'The report could not be made.';
    } finally {
      wait(false);
    }
  };
  form.replaceChildren(
    make('p', 'A report is one PDF with the sensors, the lowest and highest values, the charts, what is missing and a checksum of each file.'),
    scope, times, go, result);
}

// The form wants the time of this computer without a zone.
const localTime = d => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 19);

// Two ways: a page as a file, and on a server also a link.
function showSharing(target, r, path) {
  target.hidden = !target.hidden;
  if (target.hidden) return;
  const file = make('a', 'Save as a page', { class: 'button', href: `${path}/page`, download: '' });
  const words = make('p', 'A page is one file with the pictures of this recording. It opens in any browser, and you can send it by email.');
  if (!state.web) {
    target.replaceChildren(words, file);
    return;
  }
  const days = make('select', null, { 'aria-label': 'How long the link works' });
  for (const [value, text] of [[7, 'for 7 days'], [30, 'for 30 days'], [365, 'for a year']]) days.append(make('option', text, { value }));
  const link = make('button', 'Make a link', { type: 'button' });
  const result = make('p', 'Who has the link sees this recording without a password, and nothing else.');
  link.addEventListener('click', async () => {
    link.disabled = true;
    try {
      const answer = await fetch(`${path}/share`, {
        method: 'POST',
        headers: { 'X-DAQiFi-Monitor': '1', 'Content-Type': 'application/json' },
        body: JSON.stringify({ days: Number(days.value) }),
      });
      if (!answer.ok) throw new Error();
      const address = new URL((await answer.json()).path, location.href).href;
      const field = make('input', null, { readonly: '', value: address, 'aria-label': 'Link' });
      field.addEventListener('focus', () => field.select());
      result.replaceChildren('This link is not shown again: ', field);
      field.focus();
      await refresh();
    } catch {
      result.textContent = 'The link could not be made.';
    } finally {
      link.disabled = false;
    }
  });
  target.replaceChildren(words, file, result, days, ' ', link);
}

function renderShares() {
  const shares = state.shares ?? [];
  $('shares-section').hidden = !shares.length;
  list('shares', shares, s => [s.id, day(s.until)], s => {
    const item = make('li', null, { class: 'row' });
    const end = make('button', 'End', { type: 'button', 'aria-label': `End the link to ${s.name}` });
    end.addEventListener('click', () => act('shares-answer', () => ask(at('api/unshare'), { id: s.id })));
    item.append(make('span', `${s.name}, until ${day(s.until)}`), end);
    return item;
  });
}

// Only a check that found nothing makes a recording complete.
const health = r => r.toCheck ? ['Being checked for gaps', ''] : !r.health ? ['Not checked for gaps', '']
  : r.health.state === 'Complete' ? ['Complete', ''] : [r.health.state === 'Gaps' ? 'Has gaps:' : 'Not known if complete:', r.health.text];

function renderCard(m) {
  // The monitor names a file without the folder of the recordings, and the list has it.
  const plain = path => path.replace(/^\/?DAQiFi\//i, '');
  const here = new Set(state.recordings.map(r => `${plain(r.cardPath)} ${r.size}`));
  const files = (m.cardFiles ?? []).filter(f => !here.has(`${plain(f.path)} ${f.size}`));
  const canCopy = !!m.board && !m.plan && !m.board.recording && !m.board.streamsElsewhere;
  $('card-section').hidden = !canCopy;
  $('card-count').textContent = m.cardFiles ? `(${files.length})` : '';
  list('card-files', files, f => [f.path, f.size, canCopy], f => {
    const item = make('li', null, { class: 'row' });
    item.append(make('span', `${f.name}, ${bytes(f.size)}`));
    if (canCopy) {
      const copy = make('button', 'Copy', { type: 'button', 'aria-label': `Copy ${f.name}` });
      copy.addEventListener('click', () => act('card-answer', () => ask(at('api/fetch'), { path: f.path })));
      item.append(copy);
    }
    return item;
  });
}

function renderEvents(events) {
  list('events', events, e => [e.at, e.text, day(e.at)], e => {
    const item = make('li');
    item.append(make('span', when(e.at), { class: 'quiet' }), make('br'), make('span', (e.isProblem ? 'Problem: ' : '') + e.text, e.isProblem ? { class: 'is-problem' } : {}));
    return item;
  });
}

async function showPicture(target, path) {
  target.replaceChildren(make('p', 'Reading the file…', { class: 'quiet' }));
  const width = target.clientWidth || 640;
  try {
    const answer = await fetch(`${path}/preview`);
    if (!answer.ok) throw new Error();
    const preview = await answer.json();
    target.replaceChildren(...charts(preview, width));
  } catch {
    target.replaceChildren(make('p', 'This file can\'t be shown. The original is still good to download.', { class: 'notice problem' }));
  }
}

$('collect').addEventListener('click', () => act('answer', () => ask(at('api/collect'))));
$('stop').addEventListener('click', () => {
  if (window.confirm('Stop the recording? The files are copied after it.')) act('answer', () => ask(at('api/stop')));
});
$('stop-anyway').addEventListener('click', () => {
  if (window.confirm('Stop whatever the board does now? If another program records, its recording ends.')) act('answer', () => ask(at('api/stop-anyway')));
});
$('read-card').addEventListener('click', () => {
  if (window.confirm('Read the list now? With many files on the card, the WiFi of a board can stop until someone turns the board off and on. Do this only if someone is near it.')) {
    act('card-answer', () => ask(at('api/card')));
  }
});
$('start-form').addEventListener('input', renderEstimate);
$('start-form').addEventListener('submit', e => {
  e.preventDefault();
  act('start-answer', () => ask(at('api/start'), {
    channels: chosen(),
    digital: $('digital').checked,
    withoutCard: $('target').value === 'computer',
    goesOnAfterRestart: $('goes-on').checked,
    rateHz: Number($('rate').value),
    collectEveryMinutes: $('every').value ? Number($('every').value) : null,
    label: $('label').value.trim() || null,
  }));
});
$('sensor-kind').addEventListener('change', () => {
  const [kind, unit] = [$('sensor-kind').value, $('sensor-unit').value];
  fillSensor({ name: $('sensor-name').value, kind, unit: sensorKinds[kind].unit ?? (unit === 'V' ? '' : unit), calibratedOn: $('sensor-date').value });
});
fillSensor({ kind: 'twoPoints' });
$('alarms-name').value = remembered('name');
const limitInput = () => Number($('limit-form').dataset.input);
const numberOrNone = id => $(id).value === '' ? null : Number($(id).value);
$('limit-form').addEventListener('submit', e => {
  e.preventDefault();
  act('sensors-answer', async () => {
    await ask(at('api/limit'), { input: limitInput(), low: numberOrNone('limit-low'), high: numberOrNone('limit-high'), afterSeconds: Number($('limit-after').value) });
    $('limit-form').hidden = true;
  });
});
$('limit-off').addEventListener('click', () => act('sensors-answer', async () => {
  await ask(at('api/no-limit'), { input: limitInput() });
  $('limit-form').hidden = true;
}));
$('limit-close').addEventListener('click', () => { $('limit-form').hidden = true; });

// The monitor saves it only if the input still has the sensor "before", or none. Another page may have set one up.
// The owner can go to another board before the answer comes. Then there is no question, and its page stays as it is.
async function saveSensor(sensor, before, url = at('api/sensors'), here = visit) {
  try {
    await ask(url, { sensor, before });
    return visit === here;
  } catch (e) {
    if (!e.result?.isSensorChanged) throw e;
    if (visit !== here) return false;
    const { now } = e.result;
    const question = now ? `AI${sensor.input} has the sensor ${now.name} (${now.unit}). Replace it with ${sensor.name} (${sensor.unit})?`
      : `AI${sensor.input} has no sensor any more. Set up ${sensor.name} (${sensor.unit})?`;
    return window.confirm(question) && saveSensor(sensor, now, url, here);
  }
}
$('sensor-form').addEventListener('submit', e => {
  e.preventDefault();
  const input = Number($('sensor-input').value);
  act('sensors-answer', async () => {
    const isSaved = await saveSensor({
      input,
      name: $('sensor-name').value.trim(),
      unit: $('sensor-unit').value.trim(),
      kind: $('sensor-kind').value,
      calibratedOn: $('sensor-date').value || null,
      ...Object.fromEntries([...document.querySelectorAll('#sensor-numbers input')].map(box => [box.dataset.key, Number(box.value)])),
    }, changing?.input === input ? changing : null);
    if (!isSaved) return;
    // Go on with the next input without a sensor.
    const used = [input, ...(state.monitor.sensors ?? []).map(s => s.input)];
    const count = $('sensor-input').childElementCount;
    const next = Array.from({ length: count }, (_, i) => (input + 1 + i) % count).find(i => !used.includes(i));
    fillSensor({ kind: 'twoPoints', input: next });
    changing = null;
  });
});
$('day').addEventListener('change', renderRecordings);
$('address-form').addEventListener('submit', e => {
  e.preventDefault();
  act('address-answer', () => ask(at('api/board'), { host: $('host').value.trim() }));
});
$('name-form').addEventListener('submit', e => {
  e.preventDefault();
  act('address-answer', () => ask(at('api/name'), { name: $('name').value }));
});
$('reload').addEventListener('click', () => location.reload());
$('remove').addEventListener('click', () => {
  if (window.confirm('Remove this board from the monitor? Its recordings stay on this computer and on its card.')) {
    act('address-answer', async () => {
      const { folder } = await ask(at('api/remove'));
      history.replaceState(null, '', location.pathname);
      clearPage();
      say('removed', `The board is removed. Its recordings are in ${folder}`);
    });
  }
});
$('add-form').addEventListener('submit', e => {
  e.preventDefault();
  act('add-answer', () => add({ host: $('new-host').value.trim() }));
});
async function add(board) {
  const { id } = await ask('api/fleet', board);
  $('new-host').value = '';
  $('found-new').replaceChildren();
  $('add-section').open = false;
  say('removed', null);
  location.hash = `board=${id}`;
}
const search = (listId, answerId, verb, use) => act(answerId, async () => {
  $(listId).replaceChildren(make('li', 'Looking…', { class: 'quiet' }));
  const boards = await fetch('api/boards').then(r => r.ok ? r.json() : [], () => []);
  $(listId).replaceChildren(...boards.map(b => {
    const item = make('li', null, { class: 'row' });
    item.append(make('span', `${b.name}, ${b.host}`));
    if (b.hereAs && fleet.length > 1 || b.hereAs && verb === 'Add') {
      item.append(make('span', `Here as ${b.hereAs}`, { class: 'quiet' }));
    } else {
      const button = make('button', verb, { type: 'button', 'aria-label': `${verb} ${b.name} at ${b.host}` });
      button.addEventListener('click', () => act(answerId, () => use({ host: b.host, port: b.port })));
      item.append(button);
    }
    return item;
  }));
  if (!boards.length) throw new Error('No board answered. Check that it is on, and on a USB cable of this computer or in the same network. You can also type its address.');
});
$('find').addEventListener('click', () => search('found', 'address-answer', 'Connect', board => ask(at('api/board'), board)));
$('find-new').addEventListener('click', () => search('found-new', 'add-answer', 'Add', add));

async function askForAlerts() {
  const answer = await fetch('api/alerts').catch(() => null);
  // Without a whole answer the section goes away, and the next refresh asks again.
  alerts = answer?.ok ? await answer.json().catch(() => null) : null;
}
function renderAlerts() {
  $('alerts-section').hidden = !alerts;
  $('alerts-now').textContent = alerts?.host ?? 'off';
  $('alerts-elsewhere').hidden = !!alerts?.canChange;
  $('alerts-form').hidden = !alerts?.canChange;
  $('alerts-off').hidden = !alerts?.canChange || !alerts.host;
}
const setAlerts = (address, done) => act('alerts-answer', async () => {
  say('alerts-done', null);
  await ask('api/alerts', { address });
  $('alerts-address').value = '';
  await askForAlerts();
  renderAlerts();
  say('alerts-done', done);
});
$('alerts-form').addEventListener('submit', e => {
  e.preventDefault();
  setAlerts($('alerts-address').value.trim(), 'Saved. A test message is on its way to you.');
});
$('alerts-off').addEventListener('click', () => {
  if (window.confirm('Send no more messages when something is wrong?')) setAlerts(null, 'The monitor sends no more messages.');
});

// A port for other programs: closed at first, and its secret is on the page only once.
// With spaces, so that a long fingerprint breaks on a phone and is easy to compare.
const inPairs = hex => hex?.match(/../g).join(' ') ?? '';
function makeOffer(id, { onceMore, askNew, askOff }) {
  const the = part => $(`${id}-${part}`);
  let offer = null; // Whether the port is open, and whether this device can change it.
  const self = {
    async ask() {
      const answer = await fetch(`api/${id}`).catch(() => null);
      offer = answer?.ok ? await answer.json().catch(() => null) : null;
      // Not while the owner fills in the form.
      if (!offer || the('section').open) return;
      the('port').value = offer.port;
      the('others').checked = offer.forOthers;
    },
    render() {
      the('section').hidden = !offer;
      the('now').textContent = offer?.problem ? 'problem' : offer?.isOn ? `on, port ${offer.port}` : 'off';
      say(`${id}-problem`, offer?.problem);
      the('elsewhere').hidden = !!offer?.canChange;
      the('form').hidden = !offer?.canChange;
      the('on').textContent = offer?.isOn ? onceMore : 'Turn on';
      the('off').hidden = !offer?.canChange || !offer.isOn;
      if (!the('fingerprint')) return;
      the('fingerprint').hidden = !offer?.fingerprint;
      the('sha256').textContent = inPairs(offer?.fingerprint?.sha256);
      the('sha1').textContent = inPairs(offer?.fingerprint?.sha1);
    },
  };
  const change = wanted => act(`${id}-answer`, async () => {
    the('done').hidden = true;
    const { token, password } = await ask(`api/${id}`, wanted);
    await self.ask();
    self.render();
    if (!wanted.isOn) return;
    the('done-port').textContent = wanted.port;
    the('secret').value = token ?? password;
    the('done').hidden = false;
    the('secret').select();
  });
  the('secret').addEventListener('focus', () => the('secret').select());
  the('form').addEventListener('submit', e => {
    e.preventDefault();
    if (!offer.isOn || window.confirm(askNew)) change({ isOn: true, port: Number(the('port').value), forOthers: the('others').checked });
  });
  the('off').addEventListener('click', () => {
    if (window.confirm(askOff)) change({ isOn: false });
  });
  return self;
}
const offers = [
  makeOffer('values', {
    onceMore: 'Save and make a new token',
    askNew: 'Make a new token? Prometheus can\'t read anything until it has the new one.',
    askOff: 'Turn it off? Prometheus then gets no more values.',
  }),
  makeOffer('opcua', {
    onceMore: 'Save and make a new password',
    askNew: 'Make a new password? No program can read anything until it has the new one.',
    askOff: 'Turn it off? No program can then read the boards with OPC UA.',
  }),
];
function renderMqtt() {
  $('mqtt-section').hidden = !mqtt?.host && !mqtt?.problem;
  if ($('mqtt-section').hidden) return;
  $('mqtt-now').textContent = mqtt.problem ? 'problem' : mqtt.isConnected ? 'connected' : 'connecting';
  $('mqtt-host').textContent = mqtt.host ?? 'the broker';
  say('mqtt-problem', mqtt.problem);
}
function renderInflux() {
  $('influx-section').hidden = !influx?.host && !influx?.problem;
  if ($('influx-section').hidden) return;
  const { host, waiting, problem, refused } = influx;
  $('influx-now').textContent = problem ? 'problem' : waiting === 1 ? '1 file to send' : waiting ? `${waiting} files to send` : 'nothing to send';
  $('influx-host').textContent = host ?? 'InfluxDB';
  say('influx-problem', problem);
  $('influx-refused').hidden = !refused.length;
  $('influx-files').replaceChildren(...refused.map(text => make('li', text)));
}
// Nothing of the board before may stay on the page.
function clearPage() {
  visit++;
  state = shown = null;
  opened.clear();
  openMonths.clear();
  $('day').value = '';
  document.querySelector('main').hidden = true;
  $('start-form').reset();
  $('found').replaceChildren();
  $('card-section').open = $('sensors-section').open = $('alarms-old-section').open = $('check-section').open = false;
  $('limit-form').hidden = true;
  fillSensor({ kind: 'twoPoints', input: 0 });
  for (const id of ['answer', 'start-answer', 'card-answer', 'sensors-answer', 'alarms-answer', 'address-answer']) say(id, null);
  changing = null;
}
window.addEventListener('hashchange', () => {
  clearPage();
  say('removed', null);
  refresh();
});

$('login').addEventListener('submit', e => {
  e.preventDefault();
  act('login-answer', async () => {
    await ask('api/login', { password: $('password').value });
    $('password').value = '';
  });
});
$('logout').addEventListener('click', () => act('answer', () => ask('api/logout')));

// Often while something happens, and not at all while nobody looks.
async function keepFresh() {
  if (!document.hidden) await refresh();
  setTimeout(keepFresh, state?.monitor?.activity || busy ? 1000 : 5000);
}
document.addEventListener('visibilitychange', () => {
  // Nobody looks at a hidden page, and a phone can keep it for days.
  if (document.hidden) endCheck();
  else {
    refresh();
    if ($('check-section').open && !check) startCheck();
  }
});
keepFresh();
