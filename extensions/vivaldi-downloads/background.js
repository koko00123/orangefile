// Orange Island — browser downloads.
// Publishes the browser's downloads as a "panel" (a tab) in Orange's dynamic island, through Orange's local
// Island API (docs/island/API.md), and runs the buttons pressed there (pause, resume, cancel, open, folder).
// Works in any Chromium browser (made for Vivaldi). Without Orange running nothing happens: sends just fail.

const PORT = 47815; // Orange's IslandPort (settings.json). TODO(verify): make it configurable if it is ever changed.
const BASE = `http://127.0.0.1:${PORT}/island/v1/apps/vivaldi`;
const PANEL = 'downloads';
const HEADERS = { 'X-Orange-Island': '1', 'Content-Type': 'application/json' };
const RECENT_MS = 60 * 60 * 1000; // finished downloads stay listed for an hour
const t = (key, sub) => chrome.i18n.getMessage(key, sub) || key;

let lastSent = '';
let ticking = null;
const samples = new Map(); // id -> { bytes, at } for the speed
let clearedAt = 0; // "Clear list": finished downloads before this are left out (kept in storage.session)
const loaded = chrome.storage.session.get('clearedAt').then((v) => (clearedAt = v.clearedAt || 0)).catch(() => {});

const name = (d) => (d.filename || d.finalUrl || d.url || '').split(/[\\/]/).pop() || '…';
const mb = (b) => (b >= 1e9 ? (b / 1e9).toFixed(2) + ' GB' : b >= 1e6 ? (b / 1e6).toFixed(1) + ' MB' : Math.max(1, Math.round(b / 1e3)) + ' KB');
const dur = (s) => (s >= 3600 ? `${Math.floor(s / 3600)} h ${Math.round((s % 3600) / 60)} min` : s >= 60 ? `${Math.round(s / 60)} min` : `${Math.max(1, Math.round(s))} s`);

function speedOf(d) {
  const now = Date.now();
  const prev = samples.get(d.id);
  samples.set(d.id, { bytes: d.bytesReceived, at: now, speed: prev?.speed || 0 });
  if (!prev || now - prev.at < 500) return prev?.speed || 0;
  // Smoothed, so the numbers don't jump every second.
  const s = Math.max(0, ((d.bytesReceived - prev.bytes) * 1000) / (now - prev.at));
  const smooth = prev.speed ? prev.speed * 0.6 + s * 0.4 : s;
  samples.get(d.id).speed = smooth;
  return smooth;
}

function row(d) {
  const active = d.state === 'in_progress';
  const total = d.totalBytes > 0 ? d.totalBytes : d.fileSize > 0 ? d.fileSize : 0;
  const r = { id: String(d.id), title: name(d) };
  if (active) {
    const parts = [total ? `${mb(d.bytesReceived)} / ${mb(total)}` : mb(d.bytesReceived)];
    if (d.paused) parts.push(t('paused'));
    else {
      const sp = speedOf(d);
      if (sp > 0) parts.push(mb(sp) + '/s');
      if (sp > 0 && total) parts.push(t('left', dur((total - d.bytesReceived) / sp)));
    }
    r.subtitle = parts.join(' · ');
    if (total) r.progress = Math.min(1, d.bytesReceived / total);
    r.actions = [d.paused ? { id: 'resume', label: t('resume'), style: 'primary' } : { id: 'pause', label: t('pause') }, { id: 'cancel', label: '✕', confirm: true }];
  } else if (d.state === 'complete') {
    r.subtitle = `${t('done')} · ${mb(total || d.bytesReceived)}`;
    r.accent = '#6FCF8F';
    // Orange opens the file itself ("run"): the browser only opens downloads after a click inside it.
    r.actions = d.exists === false ? [] : [
      { id: 'open', label: t('open'), style: 'primary', run: 'open', path: d.filename },
      { id: 'show', label: t('folder'), run: 'reveal', path: d.filename },
    ];
  } else {
    r.subtitle = d.error === 'USER_CANCELED' ? t('canceled') : t('failed');
    r.accent = '#FF6B6B';
  }
  return r;
}

async function update() {
  clearTimeout(ticking);
  ticking = null;
  await loaded;
  let items = [];
  try {
    items = await chrome.downloads.search({ orderBy: ['-startTime'], limit: 30 });
  } catch {}
  const now = Date.now();
  const active = items.filter((d) => d.state === 'in_progress');
  const recent = items
    .filter((d) => d.state !== 'in_progress')
    .filter((d) => {
      const end = Date.parse(d.endTime || d.startTime) || 0;
      return now - end < RECENT_MS && end > clearedAt;
    })
    .slice(0, 8);

  for (const id of [...samples.keys()]) if (!active.some((d) => d.id === id)) samples.delete(id);

  if (!active.length && !recent.length) {
    if (lastSent !== 'none') {
      lastSent = 'none';
      send('DELETE');
    }
    return;
  }

  const first = active.find((d) => !d.paused) || active[0];
  const firstTotal = first && (first.totalBytes > 0 ? first.totalBytes : 0);
  const panel = {
    title: t('tab'),
    icon: 'download',
    accent: '#4A8FE7',
    badge: active.length || undefined,
    live: first ? { text: name(first), progress: firstTotal ? Math.min(1, first.bytesReceived / firstTotal) : undefined } : undefined,
    sections: [
      { title: t('inProgress'), rows: active.map(row) },
      { title: t('recent'), rows: recent.map(row) },
    ],
    empty: t('empty'),
    actions: recent.length ? [{ id: 'clear', label: t('clear') }] : [],
    ttl: 3600,
  };
  const body = JSON.stringify(panel);
  if (body !== lastSent) {
    lastSent = body;
    send('PUT', body);
  }
  // Byte counts don't raise events: while something downloads, look again every second.
  if (active.some((d) => !d.paused)) ticking = setTimeout(update, 1000);
  ensureEvents();
}

async function send(method, body) {
  try {
    await fetch(`${BASE}/panels/${PANEL}`, { method, headers: HEADERS, body });
  } catch {
    lastSent = ''; // Orange is not running: send again next time
  }
}

// Clicks in the island come back through a long-poll. One loop at a time.
let polling = false;
async function ensureEvents() {
  if (polling) return;
  polling = true;
  let seq = 0;
  try {
    // TODO(verify): the service worker may be stopped while idle; the next download event starts this again.
    while (lastSent && lastSent !== 'none') {
      let r;
      try {
        r = await (await fetch(`${BASE}/events?after=${seq}`, { headers: HEADERS })).json();
      } catch {
        await new Promise((ok) => setTimeout(ok, 5000));
        continue;
      }
      seq = typeof r.seq === 'number' ? r.seq : seq; // after an Orange restart its counter starts over
      // A pending fetch doesn't keep an MV3 worker alive, an extension API call does: without this it is
      // stopped ~30 s after the last download event and the island's buttons reach no one.
      chrome.runtime.getPlatformInfo().catch(() => {});
      for (const e of r.events || []) if (e.activity === PANEL) await run(e);
    }
  } finally {
    polling = false;
  }
}

async function run(e) {
  const id = Number(e.item);
  try {
    if (e.action === 'clear') {
      clearedAt = Date.now();
      chrome.storage.session.set({ clearedAt }).catch(() => {});
    }
    else if (e.action === 'pause') await chrome.downloads.pause(id);
    else if (e.action === 'resume') await chrome.downloads.resume(id);
    else if (e.action === 'cancel') await chrome.downloads.cancel(id);
    // 'open' and 'show' are done by Orange itself (the button's "run"), so nothing opens twice.
  } catch {}
  update();
}

chrome.downloads.onCreated.addListener(update);
chrome.downloads.onChanged.addListener(update);
chrome.downloads.onErased.addListener(update);
chrome.runtime.onStartup.addListener(update);
chrome.runtime.onInstalled.addListener(update);
update();
