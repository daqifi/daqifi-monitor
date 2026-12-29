'use strict';
// A shared recording. A page that was saved as a file has its data in it. Behind a link, the server gives the data.

const id = name => document.getElementById(name);

function show({ label, health, preview }, isFile) {
  const start = preview.startedAt && new Date(preview.startedAt).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' });
  id('title').textContent = [label, start].filter(Boolean).join(', ') || 'Recording';
  id('health').hidden = false;
  id('health').textContent = health?.state === 'Complete' ? 'Complete' : health ? `${health.state === 'Gaps' ? 'Has gaps:' : 'Not known if complete:'} ${health.text}` : 'Not checked for gaps';
  id('health').className = `health ${health?.state.toLowerCase() ?? ''}`;
  id('picture').replaceChildren(...charts(preview, id('picture').clientWidth || 640));
  id('note').textContent = `Each picture shows the lowest and the highest value in ${preview.series[0]?.low.length ?? 0} parts of the recording.`
    + (isFile ? ' This file does not hold every sample.' : '');
  id('actions').hidden = isFile;
}

const saved = id('data');
if (saved) {
  show(JSON.parse(saved.textContent), true);
} else {
  fetch('data').then(answer => answer.ok ? answer.json() : Promise.reject(new Error())).then(data => show(data, false)).catch(() => {
    id('title').textContent = 'This recording can\'t be shown';
    id('note').textContent = 'The link has ended, or there is no connection.';
  });
}
