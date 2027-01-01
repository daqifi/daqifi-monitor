'use strict';
// The pictures of a recording, for the page of the monitor and for a shared recording.

const length = s => s >= 172800 ? `${Math.round(s / 86400)} days` : s >= 7200 ? `${Math.round(s / 3600)} hours`
  : s >= 120 ? `${Math.round(s / 60)} minutes` : `${Math.max(1, Math.round(s))} seconds`;

function make(tag, text, attributes = {}) {
  const element = document.createElement(tag);
  if (text != null) element.textContent = text;
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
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
  const unit = series.unit ?? preview.unit;
  const range = `${number(min)} to ${number(max)}${unit ? ` ${unit}` : ''}`;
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
    if (!scale) return; // The picture is hidden.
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
    reading.textContent = `${moment(slot / Math.max(1, low.length - 1) * preview.seconds, preview)}: ${number((low[slot] + high[slot]) / 2)}${unit ? ` ${unit}` : ''}`;
  });
  picture.addEventListener('pointerleave', () => {
    cursor.setAttribute('visibility', 'hidden');
    reading.textContent = range;
  });
  box.append(title, ...(series.note ? [make('p', series.note, { class: 'quiet note' })] : []), picture);
  return box;
}

const number = v => Math.abs(v) >= 1000 ? v.toFixed(0) : Math.abs(v) >= 100 ? v.toFixed(1) : v.toFixed(Math.abs(v) >= 10 ? 1 : 3);
const moment = (seconds, preview) => preview.startedAt
  ? new Date(Date.parse(preview.startedAt) + seconds * 1000).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit', second: preview.seconds < 600 ? '2-digit' : undefined })
  : `${seconds.toFixed(0)} s`;

// All pictures of a recording, with its length in front.
const charts = (preview, width) => [
  make('p', `${preview.rows.toLocaleString()} samples in ${length(preview.seconds)}.`, { class: 'quiet' }),
  ...preview.series.map(s => chart(s, preview, width)),
];
