// Swipe-down Quick Controls Sliding Bar, PC Apps sheet, Capture/Recording sheet,
// Power sheet, Files transfer sheet, PC Switcher strip, and Performance Mode.
import { API, PANEL_HEADERS, bridge, toast } from './main.js';
import { initQuickInput, openQuickInput, closeQuickInput } from './quick-input.js';

const $ = (id) => document.getElementById(id);

let quickCfg = {
  enabled: true,
  allowInput: true,
  allowCapture: true,
  allowApps: true,
  allowFiles: true,
  allowClipboardHistory: true,
  performanceMode: 'auto',
  allowPower: false,
};
let recordingSince = null;
let recTickTimer = null;
let appsPollTimer = null;
let allApps = [];
let runningMap = new Map();
let primaryMonitorId = null;
let hdrWarned = false;
let brightnessBusy = false;
let pendingBrightness = null;
let volumeBusy = false;
let pendingVolume = null;
let lastMedia = null;

function formatElapsed(ms) {
  const sec = Math.max(0, Math.floor(ms / 1000));
  const m = String(Math.floor(sec / 60)).padStart(2, '0');
  const s = String(sec % 60).padStart(2, '0');
  return `${m}:${s}`;
}

function updateRecordingUi(status) {
  const rec = !!(status && status.recording);
  recordingSince = rec ? (status.startedAt || Date.now()) : null;
  const pill = $('recPill');
  const disc = $('qcDiscCapture');
  const recBtn = $('qcRecordBtn');
  if (pill) pill.hidden = !rec;
  if (disc) disc.classList.toggle('active', rec);
  if (recBtn) {
    recBtn.classList.toggle('recording', rec);
    recBtn.querySelector('b').textContent = rec ? 'Stop Recording' : 'Start Recording';
    recBtn.querySelector('small').textContent = rec ? 'Finalizes MP4 in Videos/PhoneBox' : 'Silent H.264 MP4 (≤1080p, 15fps)';
  }
  clearInterval(recTickTimer);
  if (rec) {
    const tick = () => {
      if (!recordingSince) return;
      const t = formatElapsed(Date.now() - recordingSince);
      if ($('recPillTime')) $('recPillTime').textContent = t;
    };
    tick();
    recTickTimer = setInterval(tick, 1000);
  }
}

export async function refreshCaptureStatus() {
  try {
    const res = await fetch(`${API}/capture/status`, { headers: PANEL_HEADERS });
    if (res.ok) updateRecordingUi(await res.json());
  } catch (_) {}
}

export function applyQuickBarConfig(cfg) {
  if (cfg && cfg.quickBar) {
    quickCfg = { ...quickCfg, ...cfg.quickBar };
  }
  const pill = $('qcPill');
  if (pill) pill.hidden = !quickCfg.enabled;
  if ($('qcDiscInput')) $('qcDiscInput').hidden = !quickCfg.allowInput;
  if ($('qcDiscCapture')) $('qcDiscCapture').hidden = !quickCfg.allowCapture;
  if ($('qcDiscApps')) $('qcDiscApps').hidden = !quickCfg.allowApps;
  if ($('qcDiscFiles')) $('qcDiscFiles').hidden = !quickCfg.allowFiles;

  // Performance mode: auto | on | off
  const mode = (quickCfg.performanceMode || 'auto').toLowerCase();
  const lowRam = bridge && typeof bridge.isLowRam === 'function' ? !!bridge.isLowRam() : false;
  const perfOn = mode === 'on' || (mode === 'auto' && lowRam);
  document.body.classList.toggle('perf-mode', perfOn);
}

export function updateQuickBarMedia(state) {
  const m = state && state.media;
  lastMedia = m;
  const pill = $('qcPill');
  const titleEl = $('qcPillTitle');
  const playing = m && m.title && (m.playing || m.status === 'Playing');
  if (pill && titleEl) {
    pill.classList.toggle('has-media', !!playing);
    if (playing) titleEl.textContent = m.title;
  }
  if ($('qcMediaTitle')) $('qcMediaTitle').textContent = (m && m.title) || 'Nothing playing';
  if ($('qcMediaArtist')) $('qcMediaArtist').textContent = (m && m.artist) || 'Media controls';
  if ($('qcMediaPlay')) $('qcMediaPlay').textContent = playing ? '⏸' : '▶';
  const art = $('qcMediaArt');
  if (art) {
    if (m && m.artRev) {
      art.src = `${API}/art?r=${encodeURIComponent(m.artRev)}`;
      art.hidden = false;
    } else {
      art.hidden = true;
    }
  }
  if (state && typeof state.volume === 'number' && $('qcVolSlider') && document.activeElement !== $('qcVolSlider')) {
    $('qcVolSlider').value = String(Math.round(state.volume));
    $('qcVolVal').textContent = `${Math.round(state.volume)}%`;
  }
  if (state && typeof state.muted === 'boolean' && $('qcMuteBtn')) {
    $('qcMuteBtn').classList.toggle('muted', state.muted);
  }
}

async function loadDrawerLevels() {
  hdrWarned = false;
  try {
    const [ctrlRes, hdrRes] = await Promise.all([
      fetch(`${API}/controls/state`, { headers: PANEL_HEADERS }),
      fetch(`${API}/controls/hdr`, { headers: PANEL_HEADERS }).catch(() => null),
    ]);
    if (ctrlRes.ok) {
      const data = await ctrlRes.json();
      const mon = (data.monitors || []).find((x) => x.brightness !== null && x.brightness !== undefined) || (data.monitors || [])[0];
      if (mon) {
        primaryMonitorId = mon.id;
        if (typeof mon.brightness === 'number') {
          $('qcBrightSlider').value = String(mon.brightness);
          $('qcBrightVal').textContent = `${mon.brightness}%`;
        }
      }
      if (typeof data.volume === 'number') {
        $('qcVolSlider').value = String(Math.round(data.volume));
        $('qcVolVal').textContent = `${Math.round(data.volume)}%`;
      }
      if (typeof data.muted === 'boolean') $('qcMuteBtn').classList.toggle('muted', data.muted);
    }
    if (hdrRes && hdrRes.ok) {
      const h = await hdrRes.json();
      if ($('qcHdrBadge')) $('qcHdrBadge').hidden = !h.hdrActive;
    }
  } catch (_) {}
}

async function sendBrightness(val) {
  pendingBrightness = val;
  if (brightnessBusy || !primaryMonitorId) return;
  brightnessBusy = true;
  while (pendingBrightness !== null) {
    const v = pendingBrightness;
    pendingBrightness = null;
    try {
      await fetch(`${API}/controls/command/brightness?id=${encodeURIComponent(primaryMonitorId)}&value=${v}`, {
        method: 'POST',
        headers: PANEL_HEADERS,
      });
      if ($('qcHdrBadge') && !$('qcHdrBadge').hidden && !hdrWarned) {
        hdrWarned = true;
        toast('HDR is active — Windows may override monitor brightness');
      }
    } catch (_) {}
  }
  brightnessBusy = false;
}

async function sendVolume(val) {
  pendingVolume = val;
  if (volumeBusy) return;
  volumeBusy = true;
  while (pendingVolume !== null) {
    const v = pendingVolume;
    pendingVolume = null;
    try {
      await fetch(`${API}/volume?level=${v}`, { method: 'POST', headers: PANEL_HEADERS });
    } catch (_) {}
  }
  volumeBusy = false;
}

function renderPcSwitcher() {
  const list = $('qcPcList');
  if (!list) return;
  list.innerHTML = '';
  let pcs = [];
  try {
    if (bridge && typeof bridge.pcs === 'function') pcs = JSON.parse(bridge.pcs() || '[]');
  } catch (_) {}

  const transport = bridge && typeof bridge.transport === 'function' ? bridge.transport() : 'browser';
  if (!pcs.length) {
    const badge = document.createElement('span');
    badge.className = 'qc-chip active';
    badge.textContent = transport === 'usb' ? 'USB Connected PC' : 'This PC';
    list.appendChild(badge);
    return;
  }
  for (const pc of pcs) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'qc-chip' + (pc.active ? ' active' : '');
    btn.textContent = pc.name || pc.id;
    btn.onclick = () => {
      if (pc.active) return;
      toast(`Switching to ${pc.name || 'PC'}…`);
      closeQuickDrawer();
      setTimeout(() => bridge?.selectPc?.(pc.id), 250);
    };
    list.appendChild(btn);
  }
}

export function openQuickDrawer() {
  const d = $('qcDrawer');
  if (!d) return;
  d.hidden = false;
  requestAnimationFrame(() => d.classList.add('open'));
  renderPcSwitcher();
  loadDrawerLevels();
  refreshCaptureStatus();
}

export function closeQuickDrawer() {
  const d = $('qcDrawer');
  if (!d || d.hidden) return false;
  d.classList.remove('open');
  setTimeout(() => { if (!d.classList.contains('open')) d.hidden = true; }, 190);
  return true;
}

// --- PC Apps Sheet ---
async function loadPcApps() {
  const grid = $('qcAppsGrid');
  if (!grid) return;
  try {
    const [appsRes, runRes] = await Promise.all([
      fetch(`${API}/apps`, { headers: PANEL_HEADERS }),
      fetch(`${API}/apps/running`, { headers: PANEL_HEADERS }),
    ]);
    if (appsRes.ok) {
      const data = await appsRes.json();
      allApps = data.apps || [];
    }
    if (runRes.ok) {
      const rdata = await runRes.json();
      runningMap = new Map();
      for (const r of (rdata.running || [])) runningMap.set(r.id, r);
    }
    renderPcApps();
  } catch (_) {
    grid.innerHTML = '<div style="opacity:.7;font-size:12.5px">Could not load PC apps.</div>';
  }
}

function renderPcApps() {
  const grid = $('qcAppsGrid');
  if (!grid) return;
  const q = ($('qcAppsSearch')?.value || '').trim().toLowerCase();
  const filtered = allApps
    .filter((a) => !q || a.name.toLowerCase().includes(q))
    .sort((a, b) => {
      const ra = runningMap.has(a.id) ? 0 : 1;
      const rb = runningMap.has(b.id) ? 0 : 1;
      return ra - rb || a.name.localeCompare(b.name);
    });

  grid.innerHTML = '';
  if (!filtered.length) {
    grid.innerHTML = '<div style="opacity:.65;font-size:12.5px">No matching apps found.</div>';
    return;
  }

  for (const app of filtered) {
    const run = runningMap.get(app.id);
    const tile = document.createElement('button');
    tile.type = 'button';
    tile.className = 'qc-app-tile';
    tile.innerHTML = `${run ? '<span class="qc-app-dot" title="Running"></span>' : ''}<img loading="lazy" src="${API}/apps/icon?id=${encodeURIComponent(app.id)}" alt=""><span></span>`;
    tile.querySelector('span:last-child').textContent = app.name;

    let holdTimer = null;
    let longPressed = false;
    tile.addEventListener('pointerdown', () => {
      longPressed = false;
      if (!run) return;
      holdTimer = setTimeout(async () => {
        longPressed = true;
        const r = await fetch(`${API}/apps/action?op=close&id=${encodeURIComponent(app.id)}&pid=${run.pid}`, { method: 'POST', headers: PANEL_HEADERS });
        toast(r.ok ? `Closing ${app.name}` : `Could not close ${app.name}`);
        setTimeout(loadPcApps, 700);
      }, 650);
    });
    const cancelHold = () => clearTimeout(holdTimer);
    tile.addEventListener('pointerup', cancelHold);
    tile.addEventListener('pointercancel', cancelHold);
    tile.addEventListener('pointermove', cancelHold);

    tile.onclick = async () => {
      if (longPressed) return;
      const op = run ? 'focus' : 'launch';
      const url = `${API}/apps/action?op=${op}&id=${encodeURIComponent(app.id)}${run ? `&pid=${run.pid}` : ''}`;
      const r = await fetch(url, { method: 'POST', headers: PANEL_HEADERS });
      toast(r.ok ? (run ? `Focused ${app.name}` : `Opening ${app.name}`) : `Could not open ${app.name}`);
      setTimeout(loadPcApps, 900);
    };
    grid.appendChild(tile);
  }
}

function openAppsSheet() {
  closeQuickDrawer();
  $('quickApps').hidden = false;
  loadPcApps();
  clearInterval(appsPollTimer);
  appsPollTimer = setInterval(loadPcApps, 3000);
}

function closeAppsSheet() {
  clearInterval(appsPollTimer);
  appsPollTimer = null;
  if ($('quickApps') && !$('quickApps').hidden) { $('quickApps').hidden = true; return true; }
  return false;
}

// --- Power Hold-to-Confirm ---
function bindPowerHold(btn, action) {
  if (!btn) return;
  let timer = null;
  const start = () => {
    btn.classList.add('active');
    timer = setTimeout(async () => {
      btn.classList.remove('active');
      try {
        const arm = await fetch(`${API}/controls/command/power-arm?id=${encodeURIComponent(action)}&op=begin`, { method: 'POST', headers: PANEL_HEADERS });
        const data = await arm.json();
        if (!arm.ok || !data.lease) { toast(data.error || 'Enable Power controls in Settings'); return; }
        const exec = await fetch(`${API}/controls/command/power?id=${encodeURIComponent(action)}&lease=${encodeURIComponent(data.lease)}`, { method: 'POST', headers: PANEL_HEADERS });
        toast(exec.ok ? `PC ${action} requested` : 'Power action refused');
        $('quickPower').hidden = true;
      } catch (_) { toast('Could not reach PC'); }
    }, 1500);
  };
  const cancel = () => { clearTimeout(timer); btn.classList.remove('active'); };
  btn.addEventListener('pointerdown', start);
  btn.addEventListener('pointerup', cancel);
  btn.addEventListener('pointerleave', cancel);
  btn.addEventListener('pointercancel', cancel);
}

// --- Files Upload (Native Android + Browser Fallback) ---
async function uploadBrowserFiles(fileList) {
  if (!fileList || !fileList.length) return;
  const status = $('qcFilesStatus');
  const batchId = Array.from(crypto.getRandomValues(new Uint8Array(12)), (b) => b.toString(16).padStart(2, '0')).join('');
  const specs = Array.from(fileList).map((f, idx) => ({
    id: `${batchId.slice(0, 16)}${String(idx).padStart(8, '0')}`,
    name: f.name,
    size: f.size,
    mime: f.type || 'application/octet-stream',
  }));
  status.textContent = `Starting transfer of ${specs.length} file(s)…`;
  const begin = await fetch(`${API}/transfers`, {
    method: 'POST',
    headers: { ...PANEL_HEADERS, 'Content-Type': 'application/json' },
    body: JSON.stringify({ id: batchId, files: specs }),
  });
  const bdata = await begin.json();
  if (!begin.ok || !bdata.ok) { status.textContent = bdata.error || 'Transfer rejected'; return; }

  for (let i = 0; i < fileList.length; i++) {
    const f = fileList[i];
    const spec = specs[i];
    status.textContent = `Uploading ${f.name} (${i + 1}/${fileList.length})…`;
    const up = await fetch(`${API}/transfers/${batchId}/${spec.id}/content`, {
      method: 'PUT',
      headers: PANEL_HEADERS,
      body: f,
    });
    const udata = await up.json();
    if (!up.ok || !udata.ok) { status.textContent = udata.error || `Failed on ${f.name}`; return; }
    const complete = await fetch(`${API}/transfers/${batchId}/${spec.id}/complete`, {
      method: 'POST',
      headers: { ...PANEL_HEADERS, 'Content-Type': 'application/json' },
      body: JSON.stringify({ bytes: udata.bytes, sha256: udata.sha256 }),
    });
    const result = await complete.json();
    if (!complete.ok || !result.ok) {
      status.textContent = result.error || `Could not finish sending ${f.name}`;
      return;
    }
  }
  status.textContent = `Sent ${fileList.length} file(s) to PC Downloads/PhoneBox`;
  toast(`Sent ${fileList.length} file(s) to PC`);
}

window.onFileTransferProgress = (msg) => {
  if ($('qcFilesStatus')) $('qcFilesStatus').textContent = String(msg || '');
};

export function closeAnyQuickOverlay() {
  if (closeQuickInput()) return true;
  if (closeAppsSheet()) return true;
  for (const id of ['quickCapture', 'quickPower', 'quickFiles']) {
    const el = $(id);
    if (el && !el.hidden) { el.hidden = true; return true; }
  }
  return closeQuickDrawer();
}

export function initQuickBar() {
  initQuickInput();

  const pill = $('qcPill');
  const drawer = $('qcDrawer');
  if (!pill || !drawer) return;

  // Tap or swipe down on top pill to open Quick Controls
  let pStartY = 0, pStartX = 0;
  pill.addEventListener('pointerdown', (e) => { pStartY = e.clientY; pStartX = e.clientX; });
  pill.addEventListener('pointerup', (e) => {
    const dy = e.clientY - pStartY;
    const dx = Math.abs(e.clientX - pStartX);
    if (dy > 20 || (Math.abs(dy) < 12 && dx < 12)) openQuickDrawer();
  });

  // Top-area swipe down anywhere below Android's status bar (top 90px)
  let edgeStart = null;
  window.addEventListener('touchstart', (e) => {
    if (!quickCfg.enabled || e.touches.length !== 1 || !drawer.hidden) return;
    const t = e.touches[0];
    if (t.clientY <= 90) edgeStart = { x: t.clientX, y: t.clientY };
    else edgeStart = null;
  }, { passive: true });
  window.addEventListener('touchend', (e) => {
    if (!edgeStart || !e.changedTouches.length) return;
    const t = e.changedTouches[0];
    const dy = t.clientY - edgeStart.y;
    const dx = Math.abs(t.clientX - edgeStart.x);
    edgeStart = null;
    if (dy > 38 && dy > dx * 1.3) openQuickDrawer();
  }, { passive: true });

  // Backdrop tap & handle swipe-up to close drawer
  drawer.addEventListener('click', (e) => { if (e.target === drawer) closeQuickDrawer(); });
  const handle = $('qcCloseHandle');
  if (handle) {
    let hStartY = 0;
    handle.addEventListener('pointerdown', (e) => { hStartY = e.clientY; });
    handle.addEventListener('pointerup', (e) => {
      if (hStartY - e.clientY > 18 || Math.abs(e.clientY - hStartY) < 12) closeQuickDrawer();
    });
  }

  // Top action discs
  $('qcDiscInput').onclick = () => { closeQuickDrawer(); openQuickInput('touchpad'); };
  $('qcDiscCapture').onclick = () => { closeQuickDrawer(); $('quickCapture').hidden = false; refreshCaptureStatus(); };
  $('qcDiscApps').onclick = () => openAppsSheet();
  $('qcDiscPower').onclick = () => { closeQuickDrawer(); $('quickPower').hidden = false; };
  $('qcDiscFiles').onclick = () => {
    closeQuickDrawer();
    if (bridge && typeof bridge.pickFilesForTransfer === 'function') {
      $('quickFiles').hidden = false;
      bridge.pickFilesForTransfer();
    } else {
      $('quickFiles').hidden = false;
    }
  };

  // Sliders & Media controls
  $('qcBrightSlider').oninput = (e) => {
    const v = Number(e.target.value);
    $('qcBrightVal').textContent = `${v}%`;
    sendBrightness(v);
  };
  $('qcVolSlider').oninput = (e) => {
    const v = Number(e.target.value);
    $('qcVolVal').textContent = `${v}%`;
    sendVolume(v);
  };
  $('qcMuteBtn').onclick = () => fetch(`${API}/volume?mute=toggle`, { method: 'POST', headers: PANEL_HEADERS }).catch(() => {});
  $('qcMediaPrev').onclick = () => fetch(`${API}/media?action=prev`, { method: 'POST', headers: PANEL_HEADERS }).catch(() => {});
  $('qcMediaPlay').onclick = () => fetch(`${API}/media?action=playpause`, { method: 'POST', headers: PANEL_HEADERS }).catch(() => {});
  $('qcMediaNext').onclick = () => fetch(`${API}/media?action=next`, { method: 'POST', headers: PANEL_HEADERS }).catch(() => {});

  // PC Switcher extras
  $('qcScanPcs').onclick = () => {
    if (bridge && typeof bridge.discoverPcs === 'function') {
      toast('Scanning local network for PhoneBox PCs…');
      bridge.discoverPcs();
    } else if (bridge && typeof bridge.connectionSettings === 'function') {
      closeQuickDrawer();
      bridge.connectionSettings();
    } else {
      toast('LAN PC scan is available in the Android app');
    }
  };
  $('qcAllPages').onclick = () => {
    closeQuickDrawer();
    document.querySelector('.page-all')?.click();
  };

  // Capture sheet + floating rec pill
  $('qcCaptureClose').onclick = () => { $('quickCapture').hidden = true; };
  $('quickCapture').addEventListener('click', (e) => { if (e.target === $('quickCapture')) $('quickCapture').hidden = true; });
  $('qcShotBtn').onclick = async () => {
    try {
      const r = await fetch(`${API}/capture/screenshot`, { method: 'POST', headers: PANEL_HEADERS });
      const d = await r.json();
      toast(r.ok && d.ok ? `Saved ${d.saved.name}` : (d.error || 'Screenshot failed'));
    } catch (_) { toast('Could not reach PC'); }
  };
  const toggleRecord = async () => {
    const stop = !!recordingSince;
    try {
      const r = await fetch(`${API}/capture/record/${stop ? 'stop' : 'start'}`, { method: 'POST', headers: PANEL_HEADERS });
      const d = await r.json();
      if (!r.ok || !d.ok) { toast(d.error || 'Recording action failed'); return; }
      if (stop) {
        updateRecordingUi({ recording: false });
        toast(`Saved ${d.saved.name}`);
      } else {
        updateRecordingUi(d.status);
        toast('Screen recording started');
      }
    } catch (_) { toast('Could not reach PC'); }
  };
  $('qcRecordBtn').onclick = toggleRecord;
  $('recPill').onclick = toggleRecord;

  // PC Apps sheet
  $('qcAppsClose').onclick = closeAppsSheet;
  $('quickApps').addEventListener('click', (e) => { if (e.target === $('quickApps')) closeAppsSheet(); });
  $('qcAppsSearch').oninput = renderPcApps;
  $('qcAppsRefresh').onclick = loadPcApps;

  // Power sheet
  $('qcPowerClose').onclick = () => { $('quickPower').hidden = true; };
  $('quickPower').addEventListener('click', (e) => { if (e.target === $('quickPower')) $('quickPower').hidden = true; });
  $('qcPwrLock').onclick = async () => {
    const r = await fetch(`${API}/controls/command/lock`, { method: 'POST', headers: PANEL_HEADERS });
    toast(r.ok ? 'PC locked' : 'Could not lock PC');
    $('quickPower').hidden = true;
  };
  $('qcPwrDisplay').onclick = async () => {
    const r = await fetch(`${API}/controls/command/monitor-off`, { method: 'POST', headers: PANEL_HEADERS });
    toast(r.ok ? 'Display turned off' : 'Could not turn off display');
    $('quickPower').hidden = true;
  };
  bindPowerHold($('qcPwrSleep'), 'sleep');
  bindPowerHold($('qcPwrRestart'), 'restart');
  bindPowerHold($('qcPwrShutdown'), 'shutdown');

  // Files sheet
  $('qcFilesClose').onclick = () => { $('quickFiles').hidden = true; };
  $('quickFiles').addEventListener('click', (e) => { if (e.target === $('quickFiles')) $('quickFiles').hidden = true; });
  $('qcFilesPick').onclick = () => {
    if (bridge && typeof bridge.pickFilesForTransfer === 'function') bridge.pickFilesForTransfer();
    else $('qcFilesInput').click();
  };
  $('qcFilesInput').onchange = async (e) => {
    const files = Array.from(e.target.files);
    e.target.value = '';
    try { await uploadBrowserFiles(files); }
    catch (_) { $('qcFilesStatus').textContent = 'Transfer interrupted. Choose files to retry.'; }
  }

  refreshCaptureStatus();
}
