'use strict';

const $ = id => document.getElementById(id);
const opened = new Map(); // The recordings with an open picture, by name.
let state = null;
let showAll = false;
let busy = 0;

const bytes = n => n >= 1e9 ? `${(n / 1e9).toFixed(1)} GB` : n >= 1e6 ? `${(n / 1e6).toFixed(1)} MB` : n >= 1e3 ? `${(n / 1e3).toFixed(0)} KB` : `${n} bytes`;
const time = at => new Date(at).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
const day = at => {
  const date = new Date(at);
  const today = new Date();
  const yesterday = new Date(today.getFullYear(), today.getMonth(), today.getDate() - 1);
  return date.toDateString() === today.toDateString() ? 'Today'
    : date.toDateString() === yesterday.toDateString() ? 'Yesterday'
      : date.toLocaleDateString([], { month: 'short', day: 'numeric' });
};
const when = at => `${day(at)}, ${time(at)}`;
const length = s => s >= 172800 ? `${Math.round(s / 86400)} days` : s >= 7200 ? `${Math.round(s / 3600)} hours`
  : s >= 120 ? `${Math.round(s / 60)} minutes` : `${Math.max(1, Math.round(s))} seconds`;

function make(tag, text, attributes = {}) {
  const element = document.createElement(tag);
  if (text != null) element.textContent = text;
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
}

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
  if (!answer.ok) throw new Error((await answer.json().catch(() => ({}))).message ?? 'The monitor could not do that.');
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
    const answer = await fetch('api/state');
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
    state = await answer.json();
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
  if (!m.host) $('address-section').open = true;
  renderBoard(m);
  $('start-form').hidden = !m.host || !m.board || !!m.plan || m.board.recording || m.board.streamsElsewhere;
  if (m.board?.analogChannels) renderInputs(m.board.analogChannels);
  renderEstimate();
  renderRecordings();
  renderCard(m);
  renderEvents(m.events);
  $('address-now').textContent = m.host ?? '';
  for (const button of document.querySelectorAll('.actions button, #start, #find, #address-form button, #card-section button')) {
    button.disabled = busy > 0 || lost || !!m.activity;
  }
}

// On a server: the same page, but it only shows. The monitor beside the board sends the state once a minute.
function renderWeb() {
  const { reportedAt, isSilent } = state.web;
  const m = state.monitor;
  const lost = !$('lost').hidden;
  const old = isSilent && !!m;
  const link = $('link');
  link.textContent = lost ? 'No connection' : !m ? 'No monitor' : isSilent ? 'Monitor silent' : !m.host ? 'No board' : m.online ? 'Board online' : 'Board offline';
  link.className = 'chip' + (lost || old || m?.problem ? ' problem' : m?.online ? ' good' : '');
  $('no-report').hidden = !!m;
  $('board-section').hidden = !m?.host;
  if (m) {
    renderBoard(m);
    renderEvents(m.events);
  }
  if (old) {
    $('headline').textContent = 'The monitor is silent';
    $('activity').hidden = true;
    $('facts').replaceChildren();
    say('problem', `Its last report came ${when(reportedAt)}. Has its computer power and internet?${m.plan && m.current ? ' At that time the board was recording, and it goes on without the computer.' : ''}`);
  }
  $('collect').hidden = $('stop').hidden = $('stop-anyway').hidden = true;
  $('start-form').hidden = $('card-section').hidden = $('address-section').hidden = true;
  $('web-end').hidden = false;
  $('reported').textContent = reportedAt ? `Last report ${when(reportedAt)}` : '';
  renderRecordings();
}

function renderBoard(m) {
  const b = m.board;
  const recording = !!(b?.recording || (m.plan && m.current && !m.current.isInDoubt));
  const live = !!m.current?.isLive;
  const doubt = !!m.current?.isInDoubt;
  $('headline').textContent = doubt ? 'In use, perhaps by another program' : m.plan && live ? `Recording straight to the computer, over ${m.isUsb ? 'USB' : 'WiFi'}` : m.plan && m.current ? 'Recording' : b?.recording ? 'Recording, started by another program'
    : b?.streamsElsewhere ? 'In use by another program' : m.plan ? 'Between two files' : m.activity ? 'Working' : b ? 'Ready' : 'No contact yet';
  const plan = m.plan;
  $('subline').textContent = plan
    ? [plan.label, `${plan.channels.map(c => `AI${c}`).join(', ')}${plan.digital ? ' and digital' : ''} at ${plan.rateHz} Hz`].filter(Boolean).join(' · ')
    : b ? b.firmware ? `${b.model} with firmware ${b.firmware}` : b.model : '';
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

  $('activity').hidden = !m.activity;
  if (m.activity) {
    const { text, done, total } = m.activity;
    $('activity-text').textContent = total ? `${text}, ${bytes(done)} of ${bytes(total)}` : `${text}…`;
    if (total) $('activity-bar').value = done / total;
    else $('activity-bar').removeAttribute('value');
  }

  const facts = [];
  if (plan && m.current) facts.push(['This file since', when(m.current.startedAt)]);
  if (live && m.liveRows != null) facts.push(['Samples in this file', m.liveRows.toLocaleString()]);
  if (plan) facts.push([live ? 'Next file' : 'Next collection', m.nextCollectionAt ? when(m.nextCollectionAt) : 'when you ask']);
  if (m.lastCollectedAt) facts.push(['Last collection', when(m.lastCollectedAt)]);
  if (b && !b.isOld) facts.push(['Battery', `${b.batteryPercent} %`]);
  if (m.space && !live) {
    const left = plan ? m.space.free / (rowSize(plan.channels.length, plan.digital) * plan.rateHz) : null;
    facts.push(['Free on the card', bytes(m.space.free) + (left && left < 30 * 86400 ? `, about ${length(left)}` : '')]);
  }
  $('facts').replaceChildren(...facts.map(([name, value]) => {
    const pair = make('div');
    pair.append(make('dt', name), make('dd', value));
    return pair;
  }));
  $('collect').hidden = !plan;
  $('stop').hidden = !recording && !plan;
}

function renderInputs(count) {
  if ($('inputs').childElementCount === count) return;
  $('inputs').replaceChildren(...Array.from({ length: count }, (_, i) => {
    const label = make('label');
    const box = make('input', null, { type: 'checkbox', value: i });
    box.checked = i === 0;
    label.append(box, make('span', `AI${i}`));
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

function renderRecordings() {
  const all = state.recordings;
  $('no-recordings').hidden = all.length > 0;
  $('more').hidden = showAll || all.length <= 8;
  list('recordings', showAll ? all : all.slice(0, 8), r => [r.name, r.size, day(r.startedAt ?? r.downloadedAt), r.toCheck, r.health], r => {
    const item = make('li');
    const text = make('p');
    text.append(make('strong', r.startedAt ? when(r.startedAt) : r.name), make('br'), make('span', [r.label, bytes(r.size)].filter(Boolean).join(' · '), { class: 'quiet' }));
    const [mark, words] = health(r);
    const checked = make('span', mark, { class: `health ${r.health?.state.toLowerCase() ?? ''}` });
    text.append(make('br'), checked, words ? ` ${words}` : '');
    const path = `api/recordings/${encodeURIComponent(r.name)}`;
    const view = make('button', opened.has(r.name) ? 'Hide' : 'View', { type: 'button', 'aria-expanded': opened.has(r.name) });
    const picture = opened.get(r.name) ?? make('div', null, { class: 'picture' });
    view.addEventListener('click', async () => {
      if (opened.delete(r.name)) {
        picture.replaceChildren();
      } else {
        opened.set(r.name, picture);
        await showPicture(picture, path);
      }
      view.textContent = opened.has(r.name) ? 'Hide' : 'View';
      view.setAttribute('aria-expanded', opened.has(r.name));
    });
    const actions = make('div', null, { class: 'actions' });
    actions.append(view, make('a', 'CSV', { class: 'button', href: `${path}/csv`, download: '' }), make('a', 'Original', { class: 'button', href: path, download: '' }));
    item.append(text, actions, picture);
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
      copy.addEventListener('click', () => act('card-answer', () => ask('api/fetch', { path: f.path })));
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
    target.replaceChildren(
      make('p', `${preview.rows.toLocaleString()} rows in ${length(preview.seconds)}.`, { class: 'quiet' }),
      ...preview.series.map(s => chart(s, preview, width)));
  } catch {
    target.replaceChildren(make('p', 'This file can\'t be shown. The original is still good to download.', { class: 'notice problem' }));
  }
}

function svg(tag, attributes, text) {
  const element = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  if (text != null) element.textContent = text;
  return element;
}

// One small picture for each input: the band is the lowest to the highest value, the line is its middle.
function chart(series, preview, width) {
  const height = 110, left = 44, right = 6, top = 8, bottom = 20;
  const { low, high } = series;
  const known = [...low, ...high].filter(v => v != null);
  if (!known.length) return make('p', `${series.name}: no values`, { class: 'quiet' });
  let min = Math.min(...known), max = Math.max(...known);
  const range = `${number(min)} to ${number(max)}${preview.unit ? ` ${preview.unit}` : ''}`;
  if (max - min < 0.01) [min, max] = [min - 0.005, max + 0.005];
  const x = i => left + (low.length > 1 ? i / (low.length - 1) : 0.5) * (width - left - right);
  const y = v => top + (max - v) / (max - min) * (height - top - bottom);
  const slots = low.map((_, i) => i).filter(i => low[i] != null);
  const line = (value, order = slots) => order.map(i => `${x(i).toFixed(1)},${y(value(i)).toFixed(1)}`);

  const box = make('div', null, { class: 'chart' });
  const title = make('h3', series.name);
  const reading = make('span', range, { class: 'quiet' });
  title.append(reading);
  const picture = svg('svg', { viewBox: `0 0 ${width} ${height}`, preserveAspectRatio: 'none', role: 'img', 'aria-label': `${series.name}, ${range}` });
  const cursor = svg('line', { class: 'cursor', y1: top, y2: height - bottom, visibility: 'hidden' });
  for (const v of [min, max]) {
    picture.append(svg('line', { class: 'grid', x1: left, x2: width - right, y1: y(v), y2: y(v) }), svg('text', { x: left - 6, y: y(v) + 4, 'text-anchor': 'end' }, number(v)));
  }
  picture.append(
    svg('polygon', { class: 'band', points: [...line(i => high[i]), ...line(i => low[i], [...slots].reverse())].join(' ') }),
    svg('polyline', { class: 'middle', points: line(i => (low[i] + high[i]) / 2).join(' ') }),
    cursor,
    svg('text', { x: left, y: height - 5 }, moment(0, preview)),
    svg('text', { x: width - right, y: height - 5, 'text-anchor': 'end' }, moment(preview.seconds, preview)));

  // When the page gets another width, the picture is stretched, but the text in it keeps its shape.
  new ResizeObserver(([entry]) => {
    const scale = entry.contentRect.width / width;
    for (const text of picture.querySelectorAll('text')) text.setAttribute('transform', `translate(${text.getAttribute('x')} 0) scale(${1 / scale} 1) translate(${-text.getAttribute('x')} 0)`);
  }).observe(picture);

  picture.addEventListener('pointermove', e => {
    const at = picture.getBoundingClientRect();
    const share = ((e.clientX - at.left) / at.width * width - left) / (width - left - right);
    const slot = Math.round(Math.min(1, Math.max(0, share)) * (low.length - 1));
    if (low[slot] == null) return;
    cursor.setAttribute('x1', x(slot));
    cursor.setAttribute('x2', x(slot));
    cursor.setAttribute('visibility', 'visible');
    reading.textContent = `${moment(slot / Math.max(1, low.length - 1) * preview.seconds, preview)}: ${number((low[slot] + high[slot]) / 2)}${preview.unit ? ` ${preview.unit}` : ''}`;
  });
  picture.addEventListener('pointerleave', () => {
    cursor.setAttribute('visibility', 'hidden');
    reading.textContent = range;
  });
  box.append(title, picture);
  return box;
}

const number = v => Math.abs(v) >= 100 ? v.toFixed(0) : v.toFixed(Math.abs(v) >= 10 ? 1 : 3);
const moment = (seconds, preview) => preview.startedAt
  ? new Date(Date.parse(preview.startedAt) + seconds * 1000).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', second: preview.seconds < 600 ? '2-digit' : undefined })
  : `${seconds.toFixed(0)} s`;

$('collect').addEventListener('click', () => act('answer', () => ask('api/collect')));
$('stop').addEventListener('click', () => {
  if (window.confirm('Stop the recording? The files are copied after it.')) act('answer', () => ask('api/stop'));
});
$('stop-anyway').addEventListener('click', () => {
  if (window.confirm('Stop whatever the board does now? If another program records, its recording ends.')) act('answer', () => ask('api/stop-anyway'));
});
$('read-card').addEventListener('click', () => {
  if (window.confirm('Read the list now? With many files on the card, the WiFi of a board can stop until someone turns the board off and on. Do this only if someone is near it.')) {
    act('card-answer', () => ask('api/card'));
  }
});
$('start-form').addEventListener('input', renderEstimate);
$('start-form').addEventListener('submit', e => {
  e.preventDefault();
  act('start-answer', () => ask('api/start', {
    channels: chosen(),
    digital: $('digital').checked,
    withoutCard: $('target').value === 'computer',
    rateHz: Number($('rate').value),
    collectEveryMinutes: $('every').value ? Number($('every').value) : null,
    label: $('label').value.trim() || null,
  }));
});
$('more').addEventListener('click', () => {
  showAll = true;
  renderRecordings();
});
$('address-form').addEventListener('submit', e => {
  e.preventDefault();
  act('address-answer', () => ask('api/board', { host: $('host').value.trim() }));
});
$('find').addEventListener('click', () => act('address-answer', async () => {
  $('found').replaceChildren(make('li', 'Looking…', { class: 'quiet' }));
  const boards = await fetch('api/boards').then(r => r.ok ? r.json() : [], () => []);
  $('found').replaceChildren(...boards.map(b => {
    const item = make('li', null, { class: 'row' });
    const use = make('button', 'Connect', { type: 'button', 'aria-label': `Connect to ${b.name} at ${b.host}` });
    use.addEventListener('click', () => act('address-answer', () => ask('api/board', { host: b.host, port: b.port })));
    item.append(make('span', `${b.name}, ${b.host}`), use);
    return item;
  }));
  if (!boards.length) throw new Error('No board answered. Check that it is on and in this network, or type its address.');
}));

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
document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
keepFresh();
