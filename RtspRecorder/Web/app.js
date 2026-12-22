'use strict';

// Ready RTSP Viewer/Recorder: the web page. Times from the PC are its clock time sent as if it were UTC, so they're
// shown in UTC here: a phone in another time zone still sees the times the recordings were made at.
(() => {
  const $ = (id) => document.getElementById(id);
  const MS = window.ManagedMediaSource || window.MediaSource;
  const LIVE_EDGE_MS = 4000;
  const CAT_COLOR = { person: '#2bb673', vehicle: '#3a96dd', animal: '#c239b3' };
  const CAT_NAME = { person: ['Person', 'people'], vehicle: ['Vehicle', 'vehicles'], animal: ['Animal', 'animals'] };
  const TICK_STEPS = [60e3, 120e3, 300e3, 600e3, 900e3, 1800e3, 3600e3, 7200e3, 10800e3, 21600e3, 43200e3, 86400e3];

  const video = $('video');
  const mjpeg = $('mjpeg');
  const freeze = $('freeze');
  const stage = $('stage');
  const timeline = $('timeline');

  const S = {
    signedIn: false,
    status: null,
    clockOffset: 0,           // the PC's clock (as UTC) minus this device's
    changes: null,
    period: localStorage.getItem('rrvr.period') || '1440',
    view: null,
    files: [],
    allMarks: [],             // everything found in the period
    marks: [],                // what the kinds filter shows
    hidden: new Set(JSON.parse(localStorage.getItem('rrvr.hidden') || '[]')), // kinds left out
    mode: 'live',             // 'live' or 'play'
    source: null,             // the stream being shown
    file: null,               // the recording being played
    seekTarget: null,         // where playback is about to start (page time)
    direct: false,            // playing the file itself (no Media Source Extensions)
    jpeg: false,              // live as JPEGs
    forceJpeg: false,
    liveRetry: 0,
    pausedLiveAt: null,
    liveStopped: false,
    userPaused: false,
    frame: 1 / 15,
    frameSamples: [],
    drag: null,
    hoverX: null,
    lastContinue: 0,
    recordingsTimer: 0,
    statusTimer: 0,
    clipStart: null,          // where the clip being marked starts (page time)
    clipBusy: false,
    hiddenTimer: 0,
    stoppedHidden: false,
    padOpen: localStorage.getItem('rrvr.pad') === '1', // the buttons that move the camera
    hold: null,               // the one held now: { id, move, timer, busy, button, keys }
    muted: localStorage.getItem('rrvr.muted') !== '0',
    volume: Number(localStorage.getItem('rrvr.volume') ?? 80),
    current: null,
  };

  // ------------------------------------------------------------------ small helpers

  const pad = (n) => String(n).padStart(2, '0');
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const now = () => Date.now() + S.clockOffset;
  const dayKey = (ms) => Math.floor(ms / 86400000);
  const tf = (o) => new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', ...o });
  const F = {
    time: tf({ hour: '2-digit', minute: '2-digit', second: '2-digit' }),
    hm: tf({ hour: '2-digit', minute: '2-digit' }),
    day: tf({ weekday: 'short', day: 'numeric', month: 'short' }),
    dayTime: tf({ weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', second: '2-digit' }),
  };
  const fmtWhen = (ms) => (dayKey(ms) === dayKey(now()) ? F.time.format(ms) : F.dayTime.format(ms));
  function fmtDur(sec) {
    sec = Math.max(0, Math.round(sec));
    const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    return h ? `${h}:${pad(m)}:${pad(s)}` : `${m}:${pad(s)}`;
  }
  function fmtBytes(b) {
    const u = ['B', 'KB', 'MB', 'GB', 'TB'];
    let i = 0;
    while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
    return `${b.toFixed(b >= 100 || i === 0 ? 0 : 1)} ${u[i]}`;
  }
  const isoDate = (ms) => new Date(ms).toISOString().slice(0, 10);
  const isoMinute = (ms) => new Date(ms).toISOString().slice(0, 16);

  function el(tag, cls, text) {
    const e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }
  function lines(l1, l2) {
    const g = el('span', 'grow');
    g.append(el('div', 'line1', l1));
    if (l2) g.append(el('div', 'line2', l2));
    return g;
  }
  const tag = (text, cls) => el('span', 'tag' + (cls ? ' ' + cls : ''), text);
  function button(text, onClick, title) {
    const b = el('button', null, text);
    b.type = 'button';
    if (title) b.title = title;
    b.addEventListener('click', onClick);
    return b;
  }

  let toastTimer = 0;
  function toast(text, bad = false) {
    const t = $('toast');
    t.textContent = text;
    t.classList.toggle('bad', bad);
    t.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { t.hidden = true; }, bad ? 7000 : 3500);
  }

  // ------------------------------------------------------------------ talking to the PC

  class ApiError extends Error {
    constructor(message, status) { super(message); this.status = status; }
  }

  async function api(path, body) {
    const init = { credentials: 'same-origin', cache: 'no-store', headers: {} };
    if (body !== undefined) {
      init.method = 'POST';
      init.headers['Content-Type'] = 'application/json';
      init.headers['X-Requested-With'] = 'rrvr';
      init.body = JSON.stringify(body);
    }
    let r;
    try {
      r = await fetch(path, init);
    } catch {
      throw new ApiError("Can't reach the PC.", 0);
    }
    let data = null;
    try { data = await r.json(); } catch { /* not JSON */ }
    if (r.status === 401 && path !== '/api/login') {
      signedOut();
      throw new ApiError('Please sign in.', 401);
    }
    if (!r.ok) throw new ApiError((data && data.error) || `${r.status} ${r.statusText}`, r.status);
    return data || {};
  }

  // ------------------------------------------------------------------ signing in

  async function boot() {
    try {
      const s = await api('/api/session');
      if (s.signedIn) startApp();
      else showLogin(s.hasPassword);
    } catch (e) {
      showLogin(true, e.message);
    }
  }

  function showLogin(hasPassword = true, error = '') {
    $('app').hidden = true;
    $('login').hidden = false;
    $('loginError').textContent = error;
    $('loginNote').textContent = hasPassword
      ? 'Type the web access password set on the PC.'
      : 'Set a web access password on the PC first (Settings, Web access).';
    $('password').focus();
  }

  function signedOut() {
    if (!S.signedIn) return;
    S.signedIn = false;
    stopStream(true);
    clearTimeout(S.statusTimer);
    clearTimeout(S.recordingsTimer);
    showLogin(true, 'Please sign in again.');
  }

  $('loginForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const b = $('loginButton');
    b.disabled = true;
    $('loginError').textContent = '';
    try {
      await api('/api/login', { password: $('password').value, remember: $('remember').checked });
      $('password').value = '';
      startApp();
    } catch (err) {
      $('loginError').textContent = err.message;
      $('password').select();
    } finally {
      b.disabled = false;
    }
  });

  $('signOutButton').addEventListener('click', async () => {
    try { await api('/api/logout', {}); } catch { /* signed out anyway */ }
    S.signedIn = false;
    stopStream(true);
    clearTimeout(S.statusTimer);
    clearTimeout(S.recordingsTimer);
    showLogin(true);
  });

  function startApp() {
    S.signedIn = true;
    S.status = null;
    S.changes = null;
    $('login').hidden = true;
    $('app').hidden = false;
    pollStatus();
    goLive();
  }

  // ------------------------------------------------------------------ status (every 2 seconds)

  async function pollStatus() {
    clearTimeout(S.statusTimer);
    if (!S.signedIn) return;
    try {
      const s = await api('/api/status');
      S.clockOffset = s.now - Date.now();
      applyStatus(s);
    } catch (e) {
      if (e.status === 401) return;
      $('cameraName').textContent = "Can't reach the PC";
    }
    if (S.signedIn) S.statusTimer = setTimeout(pollStatus, document.hidden ? 15000 : 2000);
  }

  function applyStatus(s) {
    const first = !S.status;
    S.status = s;
    $('cameraName').textContent = s.camera.configured ? s.camera.host : 'No camera set up on the PC';

    const r = s.recording;
    $('recPill').hidden = !r.active;
    $('recPill').classList.toggle('waiting', r.active && r.state !== 'recording');
    updateRecPill();
    const rb = $('recordButton');
    rb.classList.toggle('stop', r.active);
    $('recordLabel').textContent = r.active ? (r.stopping ? 'Stopping…' : 'Stop') : 'Record';
    rb.title = r.active ? 'Stop recording' : 'Start recording';
    rb.setAttribute('aria-label', rb.title);
    rb.disabled = r.stopping || S.recordBusy === true;

    renderStatus();
    showPad();
    applySettingsToForms(s);
    $('stopChecksButton').hidden = !s.detection.scanning;

    if (first || s.changes !== S.changes) {
      S.changes = s.changes;
      scheduleRecordings(first ? 0 : 500);
    }
  }

  function updateRecPill() {
    const r = S.status && S.status.recording;
    if (!r || !r.active) return;
    $('recPillText').textContent = r.state === 'recording' && r.since
      ? `REC ${fmtDur((now() - r.since) / 1000)}`
      : r.text.replace(/ —.*/, '');
  }

  function renderStatus() {
    const s = S.status;
    if (!s) return;
    const dl = $('statusList');
    dl.replaceChildren();
    const head = (t) => dl.append(el('div', 'head', t));
    const row = (k, v, cls) => {
      if (v == null || v === '') return;
      dl.append(el('dt', null, k));
      const dd = el('dd', cls);
      if (v instanceof Node) dd.append(v); else dd.textContent = v;
      dl.append(dd);
    };
    const r = s.recording;
    head('Recording');
    row('State', r.text);
    if (r.active && r.since) row('Since', `${fmtWhen(r.since)} (${fmtDur((now() - r.since) / 1000)})`);
    row('File', r.file);
    if (r.nextFileIn != null) {
      const box = el('div', null, fmtDur(r.nextFileIn));
      if (r.nextFileProgress != null) {
        const bar = el('div', 'progress');
        const fill = el('i');
        fill.style.width = `${(Math.min(1, Math.max(0, r.nextFileProgress)) * 100).toFixed(1)}%`;
        bar.append(fill);
        box.append(bar);
      }
      row('Next file in', box);
    }
    row('Bitrate', r.bitrate);
    row('Session', r.session);
    row('Problem', r.error, 'warn');

    head('Camera');
    row('Camera', s.camera.configured ? s.camera.host : 'Not set up (on the PC)', s.camera.configured ? null : 'warn');
    row('FFmpeg', s.camera.ffmpeg ? 'Found' : 'Not found on the PC', s.camera.ffmpeg ? null : 'warn');

    head('Storage');
    row('Free space', s.disk.free + (s.disk.low ? ' — running low' : ''), s.disk.low ? 'warn' : null);
    row('Folder', s.disk.folder);
    row('Old recordings', s.prune.enabled
      ? `Deleted automatically after ${s.prune.days} day${s.prune.days === 1 ? '' : 's'}`
      : 'Kept until deleted');

    head('Finding people and vehicles');
    row('Status', s.detection.status);
    row('Checking', s.detection.scanStatus);

    head('App');
    row('Version', `${s.app} ${s.version}`);
    row('Updates', s.update);
    const link = el('a', null, s.project.replace(/^https:\/\//, ''));
    link.href = s.project;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    row('Website', link);
  }

  // ------------------------------------------------------------------ recordings in the period shown

  function scheduleRecordings(delay) {
    clearTimeout(S.recordingsTimer);
    S.recordingsTimer = setTimeout(loadRecordings, delay);
  }

  function periodRange() {
    const p = S.period;
    if (p === 'session') return null;
    if (p === 'day') {
      const v = $('dayInput').value || isoDate(now());
      const from = Date.parse(`${v}T00:00:00Z`);
      return { from, to: from + 86400000 };
    }
    if (p === 'custom') {
      const a = Date.parse(`${$('fromInput').value}Z`), b = Date.parse(`${$('toInput').value}Z`);
      if (Number.isFinite(a) && Number.isFinite(b) && b > a) return { from: a, to: b };
      return { from: now() - 86400000, to: now() };
    }
    const span = Number(p) * 60000;
    const t = now();
    return { from: t - span, to: t, span };
  }

  /** The period on the timeline; "last …" periods move with the clock. */
  function currentView() {
    const v = S.view;
    const t = now();
    if (!v) return { from: t - 86400000, to: t };
    if (v.span) return { from: t - v.span, to: t };
    if (v.session && S.status && S.status.recording.active) return { from: v.from, to: Math.max(v.to, t) };
    return v;
  }

  async function loadRecordings() {
    clearTimeout(S.recordingsTimer);
    if (!S.signedIn) return;
    const range = periodRange();
    const query = range ? `from=${Math.floor(range.from)}&to=${Math.ceil(range.to)}` : 'session=1';
    try {
      const data = await api(`/api/recordings?${query}`);
      S.files = data.files;
      S.allMarks = [];
      for (const f of S.files) {
        for (const e of f.events) {
          S.allMarks.push({
            c: e.c, n: e.n, file: f, start: f.start + e.s * 1000, end: f.start + Math.max(e.e, e.s + 0.5) * 1000,
            t: e.t ?? e.s, b: e.b || null,
          });
        }
      }
      S.allMarks.sort((a, b) => a.start - b.start);
      S.marks = S.allMarks.filter((m) => !S.hidden.has(m.c));
      if (range) {
        S.view = range;
      } else {
        let { from, to } = data;
        if (!S.files.length) { to = now(); from = to - 15 * 60000; }
        if (to - from < 60000) from = to - 60000;
        S.view = { from, to, session: true };
      }
      if (S.file) S.file = S.files.find((f) => f.name === S.file.name) || S.file;
      renderActivity();
      renderRecordings();
      showPeriodSummary();
      drawTimeline();
    } catch (e) {
      if (e.status !== 401) toast(e.message, true);
    }
    if (!S.signedIn) return;
    // Moving periods: look again now and then (new files, new marks); changes on the PC also reload at once.
    if (!range || range.span) scheduleRecordings(15000);
  }

  function showPeriodSummary() {
    const marks = S.marks.length, hidden = S.allMarks.length - marks;
    $('periodSummary').textContent =
      `${S.files.length} recording${S.files.length === 1 ? '' : 's'} · ${marks} mark${marks === 1 ? '' : 's'}` +
      (hidden ? ` (${hidden} hidden)` : '');
  }

  /** The kinds filter (the People / Vehicles / Animals buttons over the Activity list); kept on this device. */
  function showKinds() {
    for (const b of document.querySelectorAll('.legend .kind')) b.setAttribute('aria-pressed', String(!S.hidden.has(b.dataset.kind)));
  }

  function toggleKind(kind) {
    if (S.hidden.has(kind)) S.hidden.delete(kind);
    else S.hidden.add(kind);
    localStorage.setItem('rrvr.hidden', JSON.stringify([...S.hidden]));
    showKinds();
    S.marks = S.allMarks.filter((m) => !S.hidden.has(m.c));
    renderActivity();
    highlightCurrent();
    showPeriodSummary();
    drawTimeline();
  }

  function markLabel(m) {
    const [one, many] = CAT_NAME[m.c] || ['Something', 'things'];
    return m.n > 1 ? `${m.n} ${many}` : one;
  }

  function renderActivity() {
    const list = $('activityList');
    list.replaceChildren();
    S.current = null;
    if (!S.marks.length) {
      const unchecked = S.files.some((f) => !f.active && f.check !== 'checked');
      const hidden = S.allMarks.length;
      list.append(el('div', 'empty', !S.files.length
        ? 'No recordings in this period.'
        : hidden
          ? `${hidden} mark${hidden === 1 ? ' is' : 's are'} hidden. Tap a kind above to show it again.`
          : unchecked
          ? "Nothing found yet. Some recordings in this period haven't been checked (Recordings tab)."
          : 'Nothing found in this period.'));
      return;
    }
    let day = null;
    const newest = S.marks.slice(-600).reverse();
    for (const m of newest) {
      const d = dayKey(m.start);
      if (d !== day) {
        day = d;
        list.append(el('div', 'day-head', F.day.format(m.start)));
      }
      const row = el('div', 'act-row');
      const b = el('button', 'item');
      b.type = 'button';
      const label = el('span', 'act-what');
      label.append(el('span', `ic ${m.c}`), el('span', 'line1', markLabel(m)));
      const text = el('span', 'grow');
      const sub = el('div', 'line2', `${fmtDur((m.end - m.start) / 1000)} long`);
      text.append(label, sub);
      b.append(thumb(m), text, el('span', 'time', F.time.format(m.start)));
      b.addEventListener('click', () => { jumpTo(m); revealStage(); });
      const clip = el('button', 'icon-button act-clip');
      clip.type = 'button';
      clip.title = 'Save it as a clip (with 5 seconds before and after)';
      clip.setAttribute('aria-label', 'Save it as a clip');
      clip.innerHTML = SCISSORS;
      clip.addEventListener('click', () => saveClip(m.start - 5000, m.end + 5000));
      row.append(b, clip);
      m.el = b;
      list.append(row);
    }
  }

  const SCISSORS = '<svg viewBox="0 0 24 24"><circle cx="6" cy="7" r="3"/><circle cx="6" cy="17" r="3"/><path d="M8.5 8.5 20 18M8.5 15.5 20 6"/></svg>';

  /** A small picture of what was found (made on the PC the first time it's shown, then kept). */
  function thumb(m) {
    const box = el('span', 'thumb');
    const img = document.createElement('img');
    img.alt = '';
    img.loading = 'lazy';
    img.decoding = 'async';
    let q = `file=${encodeURIComponent(m.file.name)}&t=${m.t}`;
    if (m.b) q += `&b=${m.b.join(',')}`;
    img.src = `/api/picture?${q}`;
    img.addEventListener('error', () => box.classList.add('none'));
    box.append(img);
    return box;
  }

  // ------------------------------------------------------------------ clips

  /** Clip button: the first press marks where the clip starts, the second where it ends. */
  function toggleClip() {
    const pos = position();
    if (S.clipStart == null) {
      if (pos == null) { toast('There is nothing to make a clip of yet.'); return; }
      S.clipStart = pos;
      $('clipButton').classList.add('on');
      $('clipButton').title = 'Press again (C) where the clip should end. Esc cancels it.';
      toast(`The clip starts at ${F.time.format(pos)}. Press the clip button (C) again where it should end.`);
      drawTimeline();
      return;
    }
    const start = S.clipStart;
    cancelClip(true);
    let from = Math.min(start, pos ?? start), to = Math.max(start, pos ?? start);
    if (to - from < 1000) to = from + 30000;
    saveClip(from, to);
  }

  function cancelClip(quiet) {
    if (S.clipStart == null) return;
    S.clipStart = null;
    $('clipButton').classList.remove('on');
    $('clipButton').title = 'Save a clip: press where it should start, then where it should end (C)';
    if (!quiet) toast('No clip.');
    drawTimeline();
  }

  /** Makes from..to into one MP4 on the PC, then downloads it. */
  async function saveClip(from, to) {
    if (S.clipBusy) { toast('A clip is already being made.'); return; }
    from = Math.floor(from);
    to = Math.ceil(Math.min(to, now()));
    if (to - from > 3600000) { toast('A clip can be up to 60 minutes long.', true); return; }
    if (to <= from) { toast('That part hasn\'t been recorded yet.', true); return; }
    S.clipBusy = true;
    toast(`Making the clip (${fmtDur((to - from) / 1000)})…`);
    try {
      const made = await api(`/api/clip?from=${from}&to=${to}&ready=1`);
      const a = document.createElement('a');
      a.href = made.url;
      a.download = made.name;
      document.body.append(a);
      a.click();
      a.remove();
      toast(`Clip saved: ${made.name}`);
    } catch (e) {
      if (e.status !== 401) toast(e.message, true);
    } finally {
      S.clipBusy = false;
    }
  }

  function checkTag(f) {
    switch (f.check) {
      case 'working': return tag('Checking…', 'working');
      case 'checked': return null;
      case 'outdated': return tag('Check again');
      default: return f.active ? null : tag('Not checked');
    }
  }

  function renderRecordings() {
    const list = $('recordingsList');
    list.replaceChildren();
    if (!S.files.length) {
      list.append(el('div', 'empty', 'No recordings in this period.'));
      return;
    }
    let day = null;
    for (const f of S.files.slice().reverse()) {
      const d = dayKey(f.start);
      if (d !== day) {
        day = d;
        list.append(el('div', 'day-head', F.day.format(f.start)));
      }
      const item = el('div', 'item rec-item');
      const top = el('div', 'top');
      const found = f.summary || (f.check === 'checked' ? 'nothing found' : '');
      top.append(lines(`${F.time.format(f.start)} – ${f.active ? 'now' : F.time.format(f.end)}`,
        [fmtDur((f.end - f.start) / 1000), fmtBytes(f.size), found].filter(Boolean).join(' · ')));
      if (f.active) top.append(tag('Recording', 'rec'));
      const ct = checkTag(f);
      if (ct) top.append(ct);

      const actions = el('div', 'actions');
      actions.append(button('Play', () => { playFile(f, 0, { paused: false }); revealStage(); }));
      const dl = el('a', 'button', 'Download');
      dl.href = `/api/download?file=${encodeURIComponent(f.name)}`;
      dl.download = f.name;
      dl.title = f.active ? 'Downloads what has been recorded so far' : f.name;
      actions.append(dl);
      if (!f.active && f.check !== 'checked' && f.check !== 'working') {
        actions.append(button('Check', () => checkRecordings([f.name]), 'Look for people and vehicles in it'));
      }
      item.append(top, actions);
      item.title = f.name;
      f.el = item;
      list.append(item);
    }
  }

  async function checkRecordings(names) {
    if (!names.length) {
      toast('Every recording shown has been checked.');
      return;
    }
    try {
      const r = await api('/api/detection/check', { files: names });
      $('checkMessage').textContent = r.message || '';
      toast(r.message || 'Checking…');
      pollStatus();
      scheduleRecordings(1000);
    } catch (e) {
      toast(e.message, true);
    }
  }

  $('checkAllButton').addEventListener('click', () =>
    checkRecordings(S.files.filter((f) => !f.active && f.check !== 'checked' && f.check !== 'working').map((f) => f.name)));
  $('stopChecksButton').addEventListener('click', async () => {
    try { await api('/api/detection/stop', {}); } catch (e) { toast(e.message, true); }
    pollStatus();
  });

  // ------------------------------------------------------------------ timeline

  function drawTimeline() {
    const c = timeline;
    const dpr = window.devicePixelRatio || 1;
    const w = c.clientWidth, h = c.clientHeight;
    if (!w || !h) return;
    if (c.width !== Math.round(w * dpr) || c.height !== Math.round(h * dpr)) {
      c.width = Math.round(w * dpr);
      c.height = Math.round(h * dpr);
    }
    const g = c.getContext('2d');
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, w, h);

    const { from, to } = currentView();
    const span = to - from;
    const X = (t) => ((t - from) / span) * w;
    const t0 = now();
    const top = 16;

    // Clock ticks, and midnight in gold.
    const step = TICK_STEPS.find((s) => w / (span / s) >= 64) || 86400e3;
    g.font = '11px system-ui, -apple-system, "Segoe UI", sans-serif';
    g.textBaseline = 'top';
    for (let t = Math.ceil(from / step) * step; t <= to; t += step) {
      const x = Math.round(X(t)) + 0.5;
      const midnight = t % 86400000 === 0;
      g.fillStyle = midnight ? 'rgba(232,179,58,.6)' : 'rgba(255,255,255,.08)';
      g.fillRect(x, midnight ? 0 : top - 2, 1, h);
      g.fillStyle = midnight ? '#e8b33a' : '#9aa3ad';
      if (x + 40 < w) g.fillText(midnight ? F.day.format(t) : F.hm.format(t), x + 3, 2);
    }

    // Recordings.
    const fy = top + 4, fh = 13;
    for (const f of S.files) {
      const end = f.active ? Math.max(f.end, t0) : f.end;
      const x0 = Math.max(0, X(f.start)), x1 = Math.min(w, X(end));
      if (x1 < 0 || x0 > w) continue;
      g.fillStyle = S.file && S.mode === 'play' && f.name === S.file.name ? '#8a6d24' : '#454b54';
      g.fillRect(x0, fy, Math.max(1.5, x1 - x0), fh);
    }

    // What was found (people drawn last, on top).
    const my = fy + fh + 4, mh = h - my - 4;
    for (const cat of ['animal', 'vehicle', 'person']) {
      g.fillStyle = CAT_COLOR[cat];
      for (const m of S.marks) {
        if (m.c !== cat) continue;
        const x0 = X(m.start), x1 = X(m.end);
        if (x1 < 0 || x0 > w) continue;
        g.fillRect(x0, my, Math.max(2, x1 - x0), mh);
      }
    }

    // The clip being marked.
    if (S.clipStart != null) {
      const p = S.drag ? S.drag.t : position() ?? S.clipStart;
      const x0 = X(Math.min(S.clipStart, p)), x1 = X(Math.max(S.clipStart, p));
      g.fillStyle = 'rgba(255,200,61,.28)';
      g.fillRect(x0, top - 2, Math.max(2, x1 - x0), h - top + 2);
      g.fillStyle = 'rgba(255,200,61,.95)';
      g.fillRect(X(S.clipStart) - 1, top - 2, 2, h - top + 2);
    }

    // Now.
    if (t0 >= from && t0 <= to + 1000) {
      g.fillStyle = 'rgba(232,17,35,.95)';
      g.fillRect(Math.min(w - 2, X(t0)) - 1, top - 2, 2, h - top + 2);
    }

    // Where the picture is (or where it's being dragged to).
    const pos = S.drag ? S.drag.t : position();
    if (pos != null && pos >= from && pos <= to + 1000) {
      const x = Math.min(w - 1, Math.max(1, X(pos)));
      g.fillStyle = '#fff';
      g.fillRect(x - 1, top - 2, 2, h - top + 2);
      g.beginPath();
      g.moveTo(x - 6, top - 4);
      g.lineTo(x + 6, top - 4);
      g.lineTo(x, top + 4);
      g.closePath();
      g.fill();
    }
    if (S.hoverX != null && !S.drag) {
      g.fillStyle = 'rgba(255,255,255,.35)';
      g.fillRect(S.hoverX, top - 2, 1, h - top + 2);
    }
  }

  function timeAt(clientX) {
    const r = timeline.getBoundingClientRect();
    const v = currentView();
    const x = Math.min(Math.max(0, clientX - r.left), r.width);
    return { t: v.from + (x / r.width) * (v.to - v.from), x, w: r.width };
  }

  function describeAt(t, w) {
    const v = currentView();
    const slack = (6 / w) * (v.to - v.from);
    const m = S.marks.find((x) => t >= x.start - slack && t <= x.end + slack);
    let text = fmtWhen(t);
    if (t >= now() - LIVE_EDGE_MS) text = 'Live';
    else if (m) text += ` · ${markLabel(m)}`;
    else if (!fileAt(t)) text += ' · nothing recorded';
    return text;
  }

  function showTip(x, t, w) {
    const tip = $('tip');
    tip.textContent = describeAt(t, w);
    tip.hidden = false;
    const half = tip.offsetWidth / 2;
    tip.style.left = `${Math.min(Math.max(x, half), w - half)}px`;
  }
  const hideTip = () => { $('tip').hidden = true; };

  timeline.addEventListener('pointerdown', (e) => {
    timeline.setPointerCapture(e.pointerId);
    const { t, x, w } = timeAt(e.clientX);
    S.drag = { t };
    showTip(x, t, w);
    drawTimeline();
  });
  timeline.addEventListener('pointermove', (e) => {
    const { t, x, w } = timeAt(e.clientX);
    if (S.drag) S.drag.t = t;
    if (e.pointerType === 'mouse' || S.drag) {
      S.hoverX = x;
      showTip(x, t, w);
      drawTimeline();
    }
  });
  timeline.addEventListener('pointerup', (e) => {
    if (!S.drag) return;
    const t = S.drag.t;
    S.drag = null;
    if (e.pointerType !== 'mouse') { S.hoverX = null; hideTip(); }
    seekWall(t);
    drawTimeline();
  });
  timeline.addEventListener('pointercancel', () => { S.drag = null; S.hoverX = null; hideTip(); drawTimeline(); });
  timeline.addEventListener('pointerleave', () => {
    if (S.drag) return;
    S.hoverX = null;
    hideTip();
    drawTimeline();
  });

  // ------------------------------------------------------------------ picture: shared parts

  /** The time (page time) of what's shown. */
  function position() {
    if (S.mode === 'live') return S.pausedLiveAt ?? now() - liveLag() * 1000;
    if (S.seekTarget != null) return S.seekTarget;
    if (!S.file) return null;
    return S.file.start + video.currentTime * 1000;
  }

  function liveLag() {
    if (S.jpeg || !S.source || !S.source.sb) return 0;
    const b = video.buffered;
    return b.length ? Math.max(0, b.end(b.length - 1) - video.currentTime) : 0;
  }

  function fileAt(t) {
    const t0 = now();
    return S.files.find((f) => t >= f.start && t < (f.active ? Math.max(f.end, t0) : f.end));
  }

  function inBuffered(t) {
    const b = video.buffered;
    for (let i = 0; i < b.length; i++) if (t >= b.start(i) && t <= b.end(i) - 0.1) return true;
    return false;
  }

  function spinner(on) { $('spinner').hidden = !on; }
  function message(text) {
    const m = $('stageMessage');
    m.textContent = text || '';
    m.hidden = !text;
  }

  /** Keeps the last picture on screen while the next one loads. */
  function freezeFrame() {
    const src = S.jpeg ? mjpeg : video;
    const w = S.jpeg ? mjpeg.naturalWidth : video.videoWidth;
    const h = S.jpeg ? mjpeg.naturalHeight : video.videoHeight;
    if (!w || !h || (!S.jpeg && video.readyState < 2)) return;
    try {
      freeze.width = w;
      freeze.height = h;
      freeze.getContext('2d').drawImage(src, 0, 0, w, h);
      freeze.hidden = false;
    } catch { /* nothing to keep */ }
  }
  const unfreeze = () => { freeze.hidden = true; };

  function newSource(kind) {
    stopStream(false);
    const src = { kind, ac: new AbortController(), stale: false };
    S.source = src;
    S.direct = false;
    return src;
  }

  function stopStream(clearVideo) {
    const old = S.source;
    if (old) {
      old.stale = true;
      old.ac.abort();
    }
    S.source = null;
    clearTimeout(S.liveRetryTimer);
    if (S.jpeg) {
      mjpeg.onload = mjpeg.onerror = null;
      mjpeg.removeAttribute('src');
      mjpeg.hidden = true;
      video.hidden = false;
      S.jpeg = false;
    }
    if (clearVideo) {
      video.removeAttribute('src');
      video.load();
    }
  }

  function failed(src, text) {
    if (src.stale || S.source !== src) return;
    spinner(false);
    message(text);
    setPlayingUi();
  }

  function playVideo() {
    const p = video.play();
    if (!p) return;
    p.then(() => { $('bigPlay').hidden = true; }).catch((e) => {
      if (e.name !== 'NotAllowedError') return;
      if (!video.muted) {
        // The browser won't play sound until the page is touched: play without it.
        S.muted = true;
        applyVolume();
        video.play().then(() => toast('Sound is off: tap the sound button to hear it.')).catch(() => { $('bigPlay').hidden = false; });
      } else {
        $('bigPlay').hidden = false;
      }
    });
  }

  // ------------------------------------------------------------------ feeding the video (Media Source Extensions)

  function sbDo(sb, action) {
    return new Promise((resolve, reject) => {
      const ok = () => { off(); resolve(); };
      const bad = () => { off(); reject(new Error("The browser couldn't decode the video.")); };
      const off = () => { sb.removeEventListener('updateend', ok); sb.removeEventListener('error', bad); };
      sb.addEventListener('updateend', ok);
      sb.addEventListener('error', bad);
      try { action(); } catch (e) { off(); reject(e); }
    });
  }

  async function trimBehind(src, keepSeconds) {
    const sb = src.sb;
    if (!sb || !sb.buffered.length) return;
    const cut = video.currentTime - keepSeconds;
    if (cut > sb.buffered.start(0) + 2) {
      try { await sbDo(sb, () => sb.remove(0, cut)); } catch { /* try later */ }
    }
  }

  async function append(src, data, live) {
    for (let attempt = 0; ; attempt++) {
      try {
        await sbDo(src.sb, () => src.sb.appendBuffer(data));
        break;
      } catch (e) {
        if (e.name !== 'QuotaExceededError' || attempt > 30 || src.stale) throw e;
        await trimBehind(src, live ? 4 : 8);
        await sleep(500);
      }
    }
    if (Date.now() - (src.lastTrim || 0) > 8000) {
      src.lastTrim = Date.now();
      await trimBehind(src, 30);
    }
  }

  /** Playing a recording: don't fetch too far ahead of what's shown (the server waits meanwhile). */
  async function roomToRead(src) {
    while (!src.stale && src.started) {
      const b = video.buffered;
      const ahead = b.length ? b.end(b.length - 1) - video.currentTime : 0;
      if (ahead < Math.min(120, Math.max(40, 25 * video.playbackRate))) return;
      await sleep(400);
    }
  }

  async function pump(src, response, mime, o) {
    const ms = new MS();
    const url = URL.createObjectURL(ms);
    video.disableRemotePlayback = true;
    video.src = url;
    await new Promise((resolve) => ms.addEventListener('sourceopen', resolve, { once: true }));
    URL.revokeObjectURL(url);
    if (src.stale) return;
    let sb;
    try {
      sb = ms.addSourceBuffer(mime);
    } catch {
      failed(src, "This browser can't play this camera's video.");
      return;
    }
    sb.mode = 'segments';
    if (o.start) sb.timestampOffset = o.start;
    src.ms = ms;
    src.sb = sb;

    const reader = response.body.getReader();
    src.ac.signal.addEventListener('abort', () => { reader.cancel().catch(() => {}); });
    try {
      while (!src.stale) {
        if (!o.live) await roomToRead(src);
        if (src.stale) break;
        const { value, done } = await reader.read();
        if (done || src.stale) break;
        await append(src, value, o.live);
        if (!src.started && sb.buffered.length) {
          src.started = true;
          firstPicture(src, o);
        }
      }
    } catch (e) {
      if (src.stale) return;
      if (o.live) { liveEnded(src); return; }
      failed(src, `Playback stopped: ${e.message}`);
      return;
    }
    if (src.stale) return;
    if (o.live) { liveEnded(src); return; }
    src.drained = true;
    // A file still being recorded carries on from where it got to (see tick); others end here.
    if (!(S.file && S.file.active)) {
      try { if (ms.readyState === 'open' && !sb.updating) ms.endOfStream(); } catch { /* ended anyway */ }
    }
  }

  function firstPicture(src, o) {
    spinner(false);
    message(null);
    const b = video.buffered;
    if (o.live) {
      S.liveRetry = 0;
      video.currentTime = b.start(0);
      playVideo();
    } else {
      S.seekTarget = null;
      video.defaultPlaybackRate = video.playbackRate = speed();
      video.currentTime = Math.max(o.seek, b.start(0));
      if (o.paused) {
        video.pause();
        setPlayingUi();
      } else {
        playVideo();
      }
    }
    setModeUi();
  }

  // ------------------------------------------------------------------ live

  async function goLive() {
    if (!S.signedIn) return;
    freezeFrame();
    const src = newSource('live');
    S.mode = 'live';
    S.file = null;
    S.seekTarget = null;
    S.pausedLiveAt = null;
    S.liveStopped = false;
    S.userPaused = false;
    setModeUi();
    message(null);
    spinner(true);
    video.defaultPlaybackRate = video.playbackRate = 1;
    if (!MS || S.forceJpeg) { startJpeg(src); return; }

    let r;
    try {
      r = await fetch('/api/live.mp4', { signal: src.ac.signal, credentials: 'same-origin', cache: 'no-store' });
    } catch {
      if (!src.stale) liveEnded(src, "Can't reach the PC.");
      return;
    }
    if (src.stale) return;
    if (r.status === 401) { signedOut(); return; }
    if (!r.ok) {
      let why = null;
      try { why = (await r.json()).error; } catch { /* no reason given */ }
      liveEnded(src, why || "The live picture isn't available.");
      return;
    }
    const mime = `video/mp4; codecs="${r.headers.get('X-Codecs') || ''}"`;
    if (!MS.isTypeSupported(mime)) {
      // E.g. H.265 in a browser without it: the PC sends JPEGs instead.
      src.ac.abort();
      S.forceJpeg = true;
      startJpeg(newSource('live'));
      return;
    }
    await pump(src, r, mime, { live: true });
  }

  function liveEnded(src, why) {
    if (src.stale || S.source !== src) return;
    S.liveRetry = Math.min(S.liveRetry + 1, 5);
    const seconds = Math.min(10, 1 + S.liveRetry * 2);
    message(why ? `${why} Trying again…` : 'Reconnecting…');
    spinner(!why);
    S.liveRetryTimer = setTimeout(() => { if (S.source === src) goLive(); }, seconds * 1000);
  }

  function startJpeg(src) {
    S.jpeg = true;
    video.pause();
    video.hidden = true;
    mjpeg.hidden = false;
    spinner(true);
    mjpeg.onload = () => {
      if (S.source !== src) return;
      spinner(false);
      message(null);
      unfreeze();
      S.liveRetry = 0;
    };
    mjpeg.onerror = () => { if (S.source === src) liveEnded(src, "The live picture isn't available."); };
    mjpeg.src = `/api/live.mjpg?${Date.now()}`;
    setPlayingUi();
    setModeUi();
  }

  function pauseLive() {
    S.pausedLiveAt = position();
    S.userPaused = true;
    if (S.jpeg) {
      freezeFrame();
      stopStream(false);
      S.liveStopped = true;
    } else {
      video.pause();
    }
    setPlayingUi();
    setModeUi();
  }

  function resumeLive() {
    const at = S.pausedLiveAt;
    S.userPaused = false;
    // Paused for a while: carry on from there in the recording, if there is one.
    if (at != null && now() - at > 8000 && fileAt(at)) { seekWall(at, { paused: false }); return; }
    if (S.liveStopped || !S.source) { goLive(); return; }
    S.pausedLiveAt = null;
    const b = video.buffered;
    if (b.length) video.currentTime = Math.max(b.start(b.length - 1), b.end(b.length - 1) - 0.4);
    playVideo();
    setModeUi();
  }

  // ------------------------------------------------------------------ recordings

  const speed = () => Number($('speed').value) || 1;

  /** Shows a recording from a point (seconds into the file). */
  function playFile(f, offset, opts = {}) {
    offset = Math.max(0, offset);
    if (S.mode === 'play' && S.file && S.file.name === f.name && S.source && !S.source.stale) {
      if (S.direct || inBuffered(offset)) {
        video.currentTime = offset;
        if (opts.paused === false) { S.userPaused = false; playVideo(); }
        drawTimeline();
        return;
      }
    }
    startPlayback(f, offset, opts);
  }

  async function startPlayback(f, offset, opts = {}) {
    const paused = opts.paused ?? (S.userPaused && !(S.mode === 'live'));
    freezeFrame();
    const src = newSource('play');
    S.mode = 'play';
    S.file = f;
    S.pausedLiveAt = null;
    S.userPaused = paused;
    S.seekTarget = f.start + offset * 1000;
    setModeUi();
    message(null);
    spinner(true);
    drawTimeline();
    if (!MS) { startDirect(src, f, offset, paused); return; }

    let r;
    try {
      r = await fetch(`/api/play.mp4?file=${encodeURIComponent(f.name)}&t=${offset.toFixed(3)}`,
        { signal: src.ac.signal, credentials: 'same-origin', cache: 'no-store' });
    } catch {
      if (!src.stale) failed(src, "Can't reach the PC.");
      return;
    }
    if (src.stale) return;
    if (r.status === 401) { signedOut(); return; }
    if (!r.ok) {
      let why = null;
      try { why = (await r.json()).error; } catch { /* no reason given */ }
      failed(src, why || "This recording couldn't be played.");
      return;
    }
    const mime = `video/mp4; codecs="${r.headers.get('X-Codecs') || ''}"`;
    const start = parseFloat(r.headers.get('X-Start') || '0') || 0;
    if (!MS.isTypeSupported(mime)) {
      src.ac.abort();
      startDirect(newSource('play'), f, offset, paused);
      return;
    }
    await pump(src, r, mime, { live: false, start, seek: offset, paused });
  }

  /** Without Media Source Extensions (older iPhones): the browser plays the file itself. */
  function startDirect(src, f, offset, paused) {
    S.direct = true;
    S.seekTarget = null;
    video.addEventListener('loadedmetadata', () => {
      if (S.source !== src) return;
      video.currentTime = offset;
      video.defaultPlaybackRate = video.playbackRate = speed();
      if (!paused) playVideo();
    }, { once: true });
    video.src = `/api/download?file=${encodeURIComponent(f.name)}&inline=1`;
  }

  /** Shows the given time (page time): from a recording, or live if it's now. */
  function seekWall(t, opts = {}) {
    const configured = S.status ? S.status.camera.configured : true;
    if (t >= now() - LIVE_EDGE_MS && configured) { goLive(); return; }
    let f = fileAt(t);
    let offset = 0;
    if (f) offset = (t - f.start) / 1000;
    else f = S.files.find((x) => x.start > t);
    if (!f) {
      if (configured) goLive();
      else toast('Nothing was recorded after that time.');
      return;
    }
    playFile(f, offset, opts);
  }

  function onEnded() {
    if (S.mode !== 'play' || !S.file) return;
    const cur = S.file;
    const next = S.files.find((f) => f.start > cur.start && f.name !== cur.name);
    if (next) { startPlayback(next, 0, { paused: false }); return; }
    if (!S.status || S.status.camera.configured) { goLive(); return; }
    setPlayingUi();
    toast('That was the last recording.');
  }

  /** Playing the file being recorded and reached what's there so far: fetch the rest, or go live. */
  function continueRecording() {
    if (Date.now() - S.lastContinue < 3000) return;
    S.lastContinue = Date.now();
    const pos = position();
    if (pos != null && now() - pos < LIVE_EDGE_MS + 3000) { goLive(); return; }
    startPlayback(S.file, video.currentTime, { paused: false });
  }

  // ------------------------------------------------------------------ controls

  function togglePlay() {
    if (S.mode === 'live') {
      if (S.pausedLiveAt != null) resumeLive(); else pauseLive();
      return;
    }
    if (video.paused) {
      S.userPaused = false;
      if (video.ended || (S.source && S.source.drained && !inBuffered(video.currentTime))) { seekWall(position(), { paused: false }); return; }
      playVideo();
    } else {
      S.userPaused = true;
      video.pause();
    }
  }

  function skip(seconds) {
    const pos = position();
    if (pos == null) return;
    const target = pos + seconds * 1000;
    if (S.mode === 'live' && S.pausedLiveAt == null && seconds > 0) return; // already live
    if (S.mode === 'play' && S.file && !S.direct) {
      const offset = (target - S.file.start) / 1000;
      if (offset >= 0 && inBuffered(offset)) { video.currentTime = offset; return; }
    }
    seekWall(target, { paused: S.userPaused });
  }

  function stepFrame(direction) {
    if (S.jpeg) return;
    if (S.mode === 'live' && S.pausedLiveAt == null) pauseLive();
    else if (!video.paused) { S.userPaused = true; video.pause(); }
    const t = video.currentTime + direction * S.frame;
    const b = video.buffered;
    if (b.length && t >= b.start(0) && t <= b.end(b.length - 1)) {
      video.currentTime = t;
    } else if (S.mode === 'play' && S.file) {
      startPlayback(S.file, Math.max(0, t), { paused: true });
    }
  }

  function jumpMark(next) {
    const pos = position();
    if (pos == null) return;
    const m = next
      ? S.marks.find((x) => x.start - 2000 > pos + 1000)
      : S.marks.slice().reverse().find((x) => x.start - 2000 < pos - 3000);
    if (!m) {
      toast(next ? 'No later activity in this period.' : 'No earlier activity in this period.');
      return;
    }
    jumpTo(m);
  }

  const jumpTo = (m) => seekWall(m.start - 2000, { paused: false });

  function goStart() {
    if (S.files.length) playFile(S.files[0], 0, { paused: false });
  }

  function revealStage() {
    const r = stage.getBoundingClientRect();
    if (r.top < 0 || r.bottom > window.innerHeight) stage.scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  function applyVolume() {
    video.muted = S.muted;
    video.volume = Math.min(1, Math.max(0, S.volume / 100));
    $('volume').value = String(S.volume);
    document.body.classList.toggle('muted-sound', S.muted || S.volume === 0);
    localStorage.setItem('rrvr.muted', S.muted ? '1' : '0');
    localStorage.setItem('rrvr.volume', String(S.volume));
  }
  function toggleMute() {
    S.muted = !S.muted;
    if (!S.muted && S.volume === 0) S.volume = 50;
    applyVolume();
  }
  function changeVolume(by) {
    S.volume = Math.min(100, Math.max(0, S.volume + by));
    S.muted = S.volume === 0;
    applyVolume();
  }

  function snapshot() {
    let src, w, h;
    if (!freeze.hidden) { src = freeze; w = freeze.width; h = freeze.height; }
    else if (S.jpeg) { src = mjpeg; w = mjpeg.naturalWidth; h = mjpeg.naturalHeight; }
    else { src = video; w = video.videoWidth; h = video.videoHeight; }
    if (!w || !h) { toast('There is no picture to save yet.'); return; }
    const c = document.createElement('canvas');
    c.width = w;
    c.height = h;
    c.getContext('2d').drawImage(src, 0, 0, w, h);
    const d = new Date(position() ?? now());
    const name = `snapshot_${d.getUTCFullYear()}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())}_` +
      `${pad(d.getUTCHours())}-${pad(d.getUTCMinutes())}-${pad(d.getUTCSeconds())}.png`;
    c.toBlob((blob) => {
      if (!blob) return;
      const a = document.createElement('a');
      a.href = URL.createObjectURL(blob);
      a.download = name;
      document.body.append(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(a.href), 10000);
      toast(`Picture saved: ${name}`);
    }, 'image/png');
  }

  // ------------------------------------------------------------------ moving the camera

  const cameraMoves = () => (S.status && S.status.camera.move) || null;
  const canMoveNow = () => !!cameraMoves() && S.mode === 'live' && S.pausedLiveAt == null;

  /** Shows what this camera can do (nothing, for most): the button by Clip, and its pad over the live picture. */
  function showPad() {
    const can = cameraMoves();
    $('moveButton').hidden = !can;
    $('moveButton').classList.toggle('on', S.padOpen);
    $('moveButton').setAttribute('aria-pressed', String(S.padOpen));
    const show = S.padOpen && canMoveNow();
    if (!show && S.hold) stopMoving();
    if (show) {
      $('padArrows').hidden = !can.panTilt;
      $('padZoom').hidden = !can.zoom;
      $('padHome').hidden = !can.home;
      const list = $('padPositions');
      const names = JSON.stringify(can.presets);
      if (list.dataset.names !== names) { // (left alone otherwise: it may be open)
        list.dataset.names = names;
        const first = new Option('Go to…', '');
        list.replaceChildren(first, ...can.presets.map((p) => new Option(p.name, p.token)));
        list.hidden = can.presets.length === 0;
      }
    }
    const pad = $('movePad');
    if (pad.hidden === show) {
      pad.hidden = !show;
      stage.classList.toggle('with-pad', show);
    }
    if (show) stage.style.setProperty('--pad-room', `${pad.offsetHeight + 18}px`);
  }

  function togglePad() {
    S.padOpen = !S.padOpen;
    localStorage.setItem('rrvr.pad', S.padOpen ? '1' : '0');
    if (S.padOpen && !canMoveNow()) toast('The buttons to move the camera show up while you watch live.');
    showPad();
  }

  /** Moves while it's held: the PC is told again and again, and stops the camera when it isn't any more. */
  function startMoving(direction, button, keys = false) {
    if (!canMoveNow()) return;
    const [pan, tilt, zoom] = direction.map((d) => d * Number($('padSpeed').value) / 100);
    if (S.hold) {
      S.hold.button?.classList.remove('held');
      Object.assign(S.hold, { move: { pan, tilt, zoom }, button, keys });
    } else {
      const id = Array.from(crypto.getRandomValues(new Uint8Array(12)), (b) => b.toString(16).padStart(2, '0')).join('');
      S.hold = { id, move: { pan, tilt, zoom }, button, keys, busy: 0, timer: setInterval(sayMoving, 500) };
    }
    button?.classList.add('held');
    sayMoving(true);
  }

  async function sayMoving(now = false) {
    const h = S.hold;
    if (!h || (h.busy > 0 && now !== true)) return; // (on a slow network the last word may still be on its way)
    h.busy++;
    try {
      await api('/api/camera/move', { ...h.move, hold: h.id });
    } catch (e) {
      if (S.hold === h) stopMoving();
      toast(e.message, true);
    } finally {
      h.busy--;
    }
  }

  function stopMoving() {
    const h = S.hold;
    if (!h) return;
    S.hold = null;
    clearInterval(h.timer);
    h.button?.classList.remove('held');
    // (keepalive: it still goes out when the page is being left)
    fetch('/api/camera/stop', {
      method: 'POST', credentials: 'same-origin', keepalive: true,
      headers: { 'Content-Type': 'application/json', 'X-Requested-With': 'rrvr' }, body: JSON.stringify({ hold: h.id }),
    }).catch(() => {}); // the PC stops the camera by itself when it hears no more
  }

  async function goToPosition(preset, name) {
    try {
      await api('/api/camera/goto', { preset });
      toast(`The camera goes to ${name}.`);
    } catch (e) {
      toast(e.message, true);
    }
  }

  const heldKeys = new Set();
  const MOVE_KEYS = { ArrowLeft: [-1, 0, 0], ArrowRight: [1, 0, 0], ArrowUp: [0, 1, 0], ArrowDown: [0, -1, 0],
    Equal: [0, 0, 1], NumpadAdd: [0, 0, 1], Minus: [0, 0, -1], NumpadSubtract: [0, 0, -1] };

  function moveWithKeys() {
    const d = [...heldKeys].reduce((sum, k) => sum.map((v, i) => Math.max(-1, Math.min(1, v + MOVE_KEYS[k][i]))), [0, 0, 0]);
    if (d.some((v) => v !== 0)) startMoving(d, null, true);
    else if (S.hold && S.hold.keys) stopMoving();
  }

  function releaseKeys() {
    heldKeys.clear();
    if (S.hold && S.hold.keys) stopMoving();
  }

  function toggleFullscreen() {
    const doc = document;
    if (doc.fullscreenElement || doc.webkitFullscreenElement) {
      (doc.exitFullscreen || doc.webkitExitFullscreen).call(doc);
    } else if (stage.requestFullscreen) {
      stage.requestFullscreen().catch(() => {});
    } else if (stage.webkitRequestFullscreen) {
      stage.webkitRequestFullscreen();
    } else if (video.webkitEnterFullscreen) {
      video.webkitEnterFullscreen(); // iPhone
    }
  }

  async function toggleRecording() {
    const r = S.status && S.status.recording;
    if (!r) return;
    if (r.active && !confirm('Stop recording on the PC?')) return;
    S.recordBusy = true;
    $('recordButton').disabled = true;
    try {
      if (r.active) {
        await api('/api/recording/stop', {});
        toast('Recording stopped.');
      } else {
        await api('/api/recording/start', {});
        toast('Recording started.');
      }
    } catch (e) {
      toast(e.message, true);
    } finally {
      S.recordBusy = false;
      pollStatus();
    }
  }

  function setPlayingUi() {
    const playing = S.mode === 'live' ? S.pausedLiveAt == null : !video.paused;
    document.body.classList.toggle('playing', playing);
    if (playing) $('bigPlay').hidden = true;
  }

  function setModeUi() {
    const badge = $('modeBadge');
    const live = S.mode === 'live';
    const paused = live ? S.pausedLiveAt != null : video.paused && S.seekTarget == null;
    badge.textContent = paused ? 'PAUSED' : live ? 'LIVE' : 'PLAYBACK';
    badge.className = `badge ${paused ? 'paused' : live ? 'live' : 'playback'}`;
    $('liveButton').classList.toggle('on', live && !paused);
    $('speed').disabled = live;
    $('frameBack').disabled = $('frameForward').disabled = S.jpeg;
    showPad();
    setPlayingUi();
  }

  function highlightCurrent() {
    const pos = position();
    let found = null;
    if (pos != null && S.mode === 'play') {
      found = S.marks.find((m) => pos >= m.start - 2500 && pos <= m.end + 500) || null;
    }
    const target = found ? found.el : null;
    if (target === S.current) return;
    if (S.current) S.current.classList.remove('current');
    if (target) target.classList.add('current');
    S.current = target;
  }

  // Four times a second: the clock, the timeline, keeping live close to live.
  function tick() {
    if (!S.signedIn) return;
    const pos = position();
    $('clock').textContent = pos == null ? '' : S.mode === 'live' && S.pausedLiveAt == null ? F.time.format(pos) : F.dayTime.format(pos);

    if (S.mode === 'live' && !S.jpeg && S.source && S.source.started && S.pausedLiveAt == null && !video.paused) {
      const b = video.buffered;
      if (b.length) {
        const end = b.end(b.length - 1);
        const lag = end - video.currentTime;
        if (lag > 3 || (video.readyState < 3 && lag > 0.8 && video.currentTime === S.lastTime)) {
          video.currentTime = Math.max(b.start(b.length - 1), end - 0.4);
        } else {
          video.playbackRate = lag > 1.2 ? 1.1 : 1;
        }
      }
    }
    // Paused live for a while: stop fetching it (resuming carries on from the recording).
    if (S.mode === 'live' && S.pausedLiveAt != null && !S.liveStopped && now() - S.pausedLiveAt > 20000) {
      freezeFrame();
      stopStream(false);
      S.liveStopped = true;
    }
    if (S.mode === 'play' && S.file && S.file.active && S.source && S.source.drained && !video.paused) {
      const b = video.buffered;
      const end = b.length ? b.end(b.length - 1) : 0;
      if (video.currentTime >= end - 0.6) continueRecording();
    }
    S.lastTime = video.currentTime;
    drawTimeline();
    highlightCurrent();
  }
  setInterval(tick, 250);
  setInterval(updateRecPill, 1000);

  // Estimating the time between pictures, for stepping one picture at a time.
  if ('requestVideoFrameCallback' in video) {
    let last = null;
    const onFrame = (_, meta) => {
      if (last != null && !video.paused && video.playbackRate === 1) {
        const d = meta.mediaTime - last;
        if (d > 0.004 && d < 0.5) {
          S.frameSamples.push(d);
          if (S.frameSamples.length > 40) S.frameSamples.shift();
          const sorted = S.frameSamples.slice().sort((a, b) => a - b);
          S.frame = sorted[Math.floor(sorted.length / 4)];
        }
      }
      last = meta.mediaTime;
      video.requestVideoFrameCallback(onFrame);
    };
    video.requestVideoFrameCallback(onFrame);
  }

  // ------------------------------------------------------------------ video events

  video.addEventListener('playing', () => { spinner(false); unfreeze(); setModeUi(); });
  video.addEventListener('seeked', () => { if (video.readyState >= 2) unfreeze(); });
  video.addEventListener('loadeddata', () => { if (S.mode === 'play' && video.paused) unfreeze(); });
  video.addEventListener('waiting', () => { if (S.source && S.source.started) spinner(true); });
  video.addEventListener('canplay', () => spinner(false));
  video.addEventListener('play', setModeUi);
  video.addEventListener('pause', setModeUi);
  video.addEventListener('ended', onEnded);
  video.addEventListener('error', () => {
    const src = S.source;
    if (!src || src.stale || S.jpeg || !video.error || video.error.code === 1) return;
    if (src.kind === 'live') {
      S.forceJpeg = true;
      startJpeg(newSource('live'));
    } else {
      failed(src, "This browser couldn't play this recording. Try downloading it (Recordings tab).");
    }
  });

  // ------------------------------------------------------------------ buttons and keys

  $('playPause').addEventListener('click', togglePlay);
  $('bigPlay').addEventListener('click', () => {
    $('bigPlay').hidden = true;
    if (S.mode === 'live' && S.pausedLiveAt != null) resumeLive();
    else { S.userPaused = false; playVideo(); }
  });
  const stepBack = () => (S.status ? S.status.viewer.back : 10);
  const stepForward = () => (S.status ? S.status.viewer.forward : 10);
  $('back').addEventListener('click', () => skip(-stepBack()));
  $('forward').addEventListener('click', () => skip(stepForward()));
  $('frameBack').addEventListener('click', () => stepFrame(-1));
  $('frameForward').addEventListener('click', () => stepFrame(1));
  $('prevMark').addEventListener('click', () => jumpMark(false));
  $('nextMark').addEventListener('click', () => jumpMark(true));
  $('liveButton').addEventListener('click', () => {
    if (S.mode === 'live' && S.pausedLiveAt != null) { S.pausedLiveAt = null; S.userPaused = false; goLive(); }
    else if (S.mode !== 'live') goLive();
  });
  $('speed').addEventListener('change', () => {
    localStorage.setItem('rrvr.speed', $('speed').value);
    if (S.mode === 'play') video.defaultPlaybackRate = video.playbackRate = speed();
  });
  $('muteButton').addEventListener('click', toggleMute);
  $('volume').addEventListener('input', () => {
    S.volume = Number($('volume').value);
    S.muted = S.volume === 0;
    applyVolume();
  });
  $('snapshotButton').addEventListener('click', snapshot);
  $('clipButton').addEventListener('click', toggleClip);
  $('fullscreenButton').addEventListener('click', toggleFullscreen);
  $('recordButton').addEventListener('click', toggleRecording);

  // Click the picture to pause or play; double-click for full screen.
  stage.addEventListener('click', (e) => {
    if (e.target.closest('button, .move-pad')) return;
    togglePlay();
  });
  stage.addEventListener('dblclick', (e) => {
    if (e.target.closest('button, .move-pad')) return;
    toggleFullscreen();
  });

  // Moving the camera: held with the mouse, a finger or the keyboard (Space or Enter on a button; Alt with the arrows)
  $('moveButton').addEventListener('click', togglePad);
  $('padHome').addEventListener('click', () => goToPosition(null, 'its home position'));
  $('padPositions').addEventListener('change', (e) => {
    const chosen = e.target.selectedOptions[0];
    if (chosen && chosen.value) goToPosition(chosen.value, chosen.text);
    e.target.value = ''; // (so the same one can be chosen again)
  });
  $('padSpeed').value = Number(localStorage.getItem('rrvr.padSpeed')) || 50;
  $('padSpeed').addEventListener('change', () => localStorage.setItem('rrvr.padSpeed', $('padSpeed').value));
  for (const b of document.querySelectorAll('[data-move]')) {
    const direction = b.dataset.move.split(',').map(Number);
    const letGo = () => { if (S.hold && S.hold.button === b) stopMoving(); };
    b.addEventListener('pointerdown', (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      b.setPointerCapture(e.pointerId);
      startMoving(direction, b);
    });
    for (const done of ['pointerup', 'pointercancel', 'lostpointercapture']) b.addEventListener(done, letGo);
    b.addEventListener('contextmenu', (e) => e.preventDefault()); // (a long press on a phone)
    b.addEventListener('keydown', (e) => {
      if (e.key !== ' ' && e.key !== 'Enter') return;
      e.preventDefault();
      e.stopPropagation();
      if (!e.repeat) startMoving(direction, b);
    });
    b.addEventListener('keyup', (e) => { if (e.key === ' ' || e.key === 'Enter') { e.preventDefault(); letGo(); } });
    b.addEventListener('blur', letGo);
    // A click without holding (a screen reader's) moves it a little
    b.addEventListener('click', (e) => { if (e.detail === 0 && !S.hold) { startMoving(direction, b); letGo(); } });
  }
  document.addEventListener('keydown', (e) => {
    if ($('app').hidden || !e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || !MOVE_KEYS[e.code] || !S.padOpen || !canMoveNow()) return;
    e.preventDefault(); // (Alt+Left goes back a page otherwise)
    if (heldKeys.has(e.code)) return;
    heldKeys.add(e.code);
    moveWithKeys();
  });
  document.addEventListener('keyup', (e) => {
    if (e.key === 'Alt') { if (heldKeys.size > 0) e.preventDefault(); releaseKeys(); } else if (heldKeys.delete(e.code)) moveWithKeys();
  });
  window.addEventListener('blur', () => { releaseKeys(); stopMoving(); });
  window.addEventListener('pagehide', stopMoving);
  document.addEventListener('visibilitychange', () => { if (document.hidden) { releaseKeys(); stopMoving(); } });
  window.addEventListener('resize', showPad);

  document.addEventListener('keydown', (e) => {
    if ($('app').hidden || e.altKey) return;
    const t = e.target;
    if (t.closest && t.closest('input:not([type=range]):not([type=checkbox]), select, textarea')) return;
    const ctrl = e.ctrlKey || e.metaKey, shift = e.shiftKey;
    let handled = true;
    switch (e.key) {
      case ' ':
        if (ctrl) { handled = false; break; }
        if (t.blur) t.blur();
        togglePlay();
        break;
      case 'ArrowLeft':
        if (ctrl) jumpMark(false); else skip(-(shift ? 60 : stepBack()));
        break;
      case 'ArrowRight':
        if (ctrl) jumpMark(true); else skip(shift ? 60 : stepForward());
        break;
      case ',': stepFrame(-1); break;
      case '.': stepFrame(1); break;
      case 'End': case 'l': case 'L':
        if (ctrl) { handled = false; break; }
        if (S.mode !== 'live' || S.pausedLiveAt != null) goLive();
        break;
      case 'Home': goStart(); break;
      case 's': case 'S':
        if (ctrl) { handled = false; break; }
        snapshot();
        break;
      case 'c': case 'C':
        if (ctrl) { handled = false; break; }
        toggleClip();
        break;
      case 'Escape':
        if (S.clipStart == null) { handled = false; break; }
        cancelClip();
        break;
      case 'm': case 'M':
        if (ctrl) { handled = false; break; }
        toggleMute();
        break;
      case 'ArrowUp': changeVolume(5); break;
      case 'ArrowDown': changeVolume(-5); break;
      case 'p': case 'P':
        if (ctrl || !cameraMoves()) { handled = false; break; }
        togglePad();
        break;
      case 'f': case 'F':
        if (ctrl) { handled = false; break; }
        toggleFullscreen();
        break;
      default: handled = false;
    }
    if (handled) e.preventDefault();
  });

  // ------------------------------------------------------------------ side panel

  for (const b of document.querySelectorAll('.legend .kind')) b.addEventListener('click', () => toggleKind(b.dataset.kind));
  showKinds();

  for (const b of document.querySelectorAll('.tab')) {
    b.addEventListener('click', () => {
      for (const x of document.querySelectorAll('.tab')) x.classList.toggle('active', x === b);
      for (const p of document.querySelectorAll('.panel')) p.hidden = p.id !== `tab-${b.dataset.tab}`;
      localStorage.setItem('rrvr.tab', b.dataset.tab);
    });
  }

  // Period.
  function periodChanged() {
    const p = S.period;
    $('dayInput').hidden = p !== 'day';
    $('customInputs').hidden = p !== 'custom';
    if (p === 'day' && !$('dayInput').value) $('dayInput').value = isoDate(now());
    if (p === 'custom' && !$('fromInput').value) {
      $('toInput').value = isoMinute(now());
      $('fromInput').value = isoMinute(now() - 86400000);
    }
  }
  $('periodSelect').addEventListener('change', () => {
    S.period = $('periodSelect').value;
    localStorage.setItem('rrvr.period', S.period);
    periodChanged();
    loadRecordings();
  });
  for (const id of ['dayInput', 'fromInput', 'toInput']) $(id).addEventListener('change', loadRecordings);

  // Settings.
  let recordingDirty = false;
  function updateSplitUi() {
    const editable = !S.status || S.status.settings.editable;
    const split = $('setSplit').checked;
    for (const id of ['setLength', 'setUnit', 'setAlign']) $(id).disabled = !editable || !split;
  }
  function applySettingsToForms(s) {
    const r = s.settings;
    $('recordingLocked').hidden = r.editable;
    for (const id of ['setFormat', 'setSplit', 'setAudio', 'setAutoStart', 'saveRecording']) $(id).disabled = !r.editable;
    if (!r.editable) recordingDirty = false;
    if (!recordingDirty) {
      $('setFormat').value = r.format;
      $('setSplit').checked = r.split;
      $('setLength').value = String(r.length);
      $('setUnit').value = r.unit;
      $('setAlign').checked = r.alignToClock;
      $('setAudio').checked = r.audio;
      $('setAutoStart').checked = r.autoStart;
    }
    updateSplitUi();

    const d = s.detection;
    if (!S.detectionBusy) {
      $('detEnabled').checked = d.enabled;
      $('detPeople').checked = d.people;
      $('detVehicles').checked = d.vehicles;
      $('detAnimals').checked = d.animals;
      $('detSensitivity').value = String(d.sensitivity);
      $('detGpu').value = d.gpu ? '1' : '0';
    }
  }

  $('recordingForm').addEventListener('input', () => {
    recordingDirty = true;
    $('recordingSaved').textContent = '';
    updateSplitUi();
  });
  $('recordingForm').addEventListener('submit', async (e) => {
    e.preventDefault();
    const length = parseFloat($('setLength').value);
    const update = {
      format: $('setFormat').value,
      split: $('setSplit').checked,
      unit: $('setUnit').value,
      alignToClock: $('setAlign').checked,
      audio: $('setAudio').checked,
      autoStart: $('setAutoStart').checked,
    };
    if (Number.isFinite(length)) update.length = length;
    try {
      await api('/api/settings', { recording: update });
      recordingDirty = false;
      $('recordingSaved').textContent = 'Saved.';
      pollStatus();
    } catch (err) {
      $('recordingSaved').textContent = err.message;
      toast(err.message, true);
    }
  });

  const detectionFields = {
    detEnabled: (v) => ({ enabled: v.checked }),
    detPeople: (v) => ({ people: v.checked }),
    detVehicles: (v) => ({ vehicles: v.checked }),
    detAnimals: (v) => ({ animals: v.checked }),
    detSensitivity: (v) => ({ sensitivity: Number(v.value) }),
    detGpu: (v) => ({ gpu: v.value === '1' }),
  };
  for (const [id, read] of Object.entries(detectionFields)) {
    $(id).addEventListener('change', async () => {
      S.detectionBusy = true;
      try {
        await api('/api/settings', { detection: read($(id)) });
        $('detectionSaved').textContent = 'Saved.';
        scheduleRecordings(300); // which kinds are shown may have changed
      } catch (err) {
        $('detectionSaved').textContent = err.message;
      } finally {
        S.detectionBusy = false;
        pollStatus();
      }
    });
  }
  $('detectionForm').addEventListener('submit', (e) => e.preventDefault());

  // ------------------------------------------------------------------ page life

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      // Not looking: after a while, stop fetching the live picture (it uses the network and the PC).
      S.hiddenTimer = setTimeout(() => {
        if (document.hidden && S.mode === 'live' && S.source) {
          stopStream(false);
          S.stoppedHidden = true;
        }
      }, 30000);
    } else {
      clearTimeout(S.hiddenTimer);
      if (S.stoppedHidden) {
        S.stoppedHidden = false;
        if (S.signedIn) goLive();
      }
      if (S.signedIn) pollStatus();
    }
  });
  window.addEventListener('resize', drawTimeline);
  document.addEventListener('fullscreenchange', drawTimeline);

  // Restore the last choices.
  $('periodSelect').value = S.period;
  if ($('periodSelect').value !== S.period) { S.period = '1440'; $('periodSelect').value = S.period; }
  periodChanged();
  const savedSpeed = localStorage.getItem('rrvr.speed');
  if (savedSpeed) $('speed').value = savedSpeed;
  if (!$('speed').value) $('speed').value = '1';
  applyVolume();
  const savedTab = localStorage.getItem('rrvr.tab');
  const tabButton = savedTab && document.querySelector(`.tab[data-tab="${savedTab}"]`);
  if (tabButton) tabButton.click();

  boot();
})();
