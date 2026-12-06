// Full-screen Touch & Sign sheet: Touchpad (with pinch-to-zoom & 2s heartbeat),
// UIA focus-aware Remote Keyboard, PC Clipboard History, and 1600x600 Signature Pad.
import { API, PANEL_HEADERS, bridge, toast } from './main.js';

const $ = (id) => document.getElementById(id);

let ws = null;
let pingTimer = null;
let dragLocked = false;
let speed = 1.4;
let focusTarget = null;
let mode = 'touchpad'; // 'touchpad' | 'signature'

// Touchpad gesture state
const pointers = new Map();
let tapStart = null;
let moved = false;
let pinchAnchor = null;
let pendingDx = 0, pendingDy = 0, pendingScrollX = 0, pendingScrollY = 0;
let rafScheduled = false;

// Signature state
let sigColor = 'black';
let strokes = [];
let activeStroke = null;

function sendFrame(obj) {
  if (bridge) {
    if (obj.type === 'text' || obj.type === 'key' || obj.type === 'paste') {
      if (typeof bridge.sendInputJson === 'function') bridge.sendInputJson(JSON.stringify(obj));
      return;
    }
    if (typeof bridge.trackpad === 'function' && obj.type !== 'focus-subscribe') {
      bridge.trackpad(obj.type, obj.dx || 0, obj.dy || 0, obj.steps ?? obj.delta ?? 0);
      return;
    }
    return;
  }
  if (ws && ws.readyState === WebSocket.OPEN) {
    ws.send(JSON.stringify(obj));
    return;
  }
  // Fallback HTTP POST for browsers when WS isn't open
  fetch(`${API}/trackpad`, {
    method: 'POST',
    headers: { ...PANEL_HEADERS, 'Content-Type': 'application/json' },
    body: JSON.stringify(obj),
  }).catch(() => {});
}

function connectWs() {
  if (bridge) return; // Android WebView uses native AgentLink bridge instead of virtual-host WebSocket
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  try {
    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
    const url = `${proto}//${location.host}${API}/trackpad`;
    ws = new WebSocket(url);
    ws.onopen = () => {
      sendFrame({ type: 'focus-subscribe' });
      clearInterval(pingTimer);
      pingTimer = setInterval(() => sendFrame({ type: 'ping' }), 500);
    };
    ws.onmessage = (ev) => {
      try { handleServerEvent(JSON.parse(ev.data)); } catch (_) {}
    };
    ws.onclose = () => { clearInterval(pingTimer); ws = null; };
  } catch (_) {}
}

function disconnectWs() {
  clearInterval(pingTimer);
  pingTimer = null;
  if (dragLocked) {
    dragLocked = false;
    $('qiDrag')?.classList.remove('active');
    sendFrame({ type: 'release' });
  }
  if (ws) { try { ws.close(); } catch (_) {} ws = null; }
}

function handleServerEvent(ev) {
  if (!ev || !ev.type) return;
  if (ev.type === 'focus') {
    focusTarget = ev.target || null;
    if (ev.editable && $('quickInput') && !$('quickInput').hidden && mode === 'touchpad' && $('qiClipPanel')?.hidden) {
      if (bridge && typeof bridge.showRemoteKeyboard === 'function') {
        bridge.showRemoteKeyboard(!!ev.password);
      } else {
        openInlineKeyboard(!!ev.password);
      }
    }
  } else if (ev.type === 'paste-result') {
    toast(ev.ok ? 'Pasted to PC' : (ev.error || 'Could not paste to PC'));
  } else if (ev.type === 'input-error') {
    toast(ev.error || 'PC focus changed');
  }
}

window.onTrackpadEvent = (jsonStr) => {
  try { handleServerEvent(JSON.parse(jsonStr)); } catch (_) {}
};
window.onRemoteKeyboardCommit = (text) => {
  if (text) sendFrame({ type: 'text', text, target: focusTarget });
};
window.onRemoteKeyboardKey = (key) => {
  if (key) sendFrame({ type: 'key', key });
};

function flushMotion() {
  rafScheduled = false;
  const dx = Math.round(pendingDx);
  const dy = Math.round(pendingDy);
  pendingDx -= dx;
  pendingDy -= dy;
  if (dx || dy) sendFrame({ type: 'move', dx, dy });

  const sx = Math.round(pendingScrollX);
  const sy = Math.round(pendingScrollY);
  pendingScrollX -= sx;
  pendingScrollY -= sy;
  if (sy) sendFrame({ type: 'scroll', delta: sy });
  if (sx) sendFrame({ type: 'hscroll', delta: sx });
}

function scheduleFlush() {
  if (!rafScheduled) {
    rafScheduled = true;
    requestAnimationFrame(flushMotion);
  }
}

function openInlineKeyboard(password = false) {
  const bar = $('qiKbdBar');
  const inp = $('qiKbdInput');
  if (!bar || !inp) return;
  bar.hidden = false;
  inp.type = password ? 'password' : 'text';
  inp.focus();
}

function setMode(next) {
  mode = next;
  const isSig = mode === 'signature';
  $('qiSurface').hidden = isSig;
  $('qiSigWrap').hidden = !isSig;
  $('qiModeTouch').classList.toggle('active', !isSig);
  $('qiModeSig').classList.toggle('active', isSig);
  $('qiTouchControls').hidden = isSig;
  $('qiSigControls').hidden = !isSig;
  if (isSig) {
    $('qiClipPanel').hidden = true;
    $('qiKbdBar').hidden = true;
    resizeSigCanvas();
  }
}

// --- Signature Canvas ---
function resizeSigCanvas() {
  const canvas = $('qiSigCanvas');
  if (!canvas) return;
  canvas.width = 1600;
  canvas.height = 600;
  redrawSignature();
}

function redrawSignature() {
  const canvas = $('qiSigCanvas');
  if (!canvas) return;
  const ctx = canvas.getContext('2d');
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  ctx.strokeStyle = sigColor === 'blue' ? '#143ea8' : '#121418';
  ctx.fillStyle = ctx.strokeStyle;
  ctx.lineWidth = 6;
  ctx.lineCap = 'round';
  ctx.lineJoin = 'round';
  for (const s of strokes) {
    if (!s.length) continue;
    if (s.length === 1) {
      ctx.beginPath();
      ctx.arc(s[0][0] * canvas.width, s[0][1] * canvas.height, 3, 0, Math.PI * 2);
      ctx.fill();
      continue;
    }
    ctx.beginPath();
    ctx.moveTo(s[0][0] * canvas.width, s[0][1] * canvas.height);
    for (let i = 1; i < s.length; i++) {
      ctx.lineTo(s[i][0] * canvas.width, s[i][1] * canvas.height);
    }
    ctx.stroke();
  }
}

async function submitSignature(insert) {
  if (!strokes.length) { toast('Draw a signature first'); return; }
  const payload = JSON.stringify({ color: sigColor, strokes });
  try {
    let data;
    if (bridge && typeof bridge.submitSignature === 'function') {
      data = JSON.parse(bridge.submitSignature(!!insert, payload));
    } else {
      const res = await fetch(`${API}/signature/${insert ? 'insert' : 'save'}`, {
        method: 'POST',
        headers: { ...PANEL_HEADERS, 'Content-Type': 'application/json' },
        body: payload,
      });
      data = await res.json();
      if (!res.ok) data.ok = false;
    }
    if (!data || !data.ok) {
      toast((data && data.error) || 'Could not save signature');
      return;
    }
    toast(insert
      ? (data.pasteRequested ? `Inserted ${data.name}` : `Copied ${data.name} to clipboard`)
      : `Saved ${data.name}`);
  } catch (_) {
    toast('Could not reach PC');
  }
}

// --- PC Clipboard History ---
async function openClipboardPanel() {
  const panel = $('qiClipPanel');
  const list = $('qiClipList');
  if (!panel || !list) return;
  panel.hidden = false;
  $('qiClipEdit').hidden = true;
  list.innerHTML = '<div style="opacity:.65;font-size:12px">Loading PC clipboard history…</div>';
  try {
    const res = await fetch(`${API}/clipboard/history`, { headers: PANEL_HEADERS, cache: 'no-store' });
    const data = await res.json();
    if (data.status !== 'ready') {
      list.innerHTML = `<div style="opacity:.7;font-size:12px">Clipboard history is ${data.status || 'unavailable'} on this PC.</div>`;
      return;
    }
    if (!data.items || !data.items.length) {
      list.innerHTML = '<div style="opacity:.7;font-size:12px">No text items in PC clipboard history.</div>';
      return;
    }
    list.innerHTML = '';
    for (const item of data.items) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'qi-clip-item';
      btn.textContent = item.text.length > 140 ? item.text.slice(0, 140) + '…' : item.text;
      btn.onclick = () => {
        $('qiClipText').value = item.text;
        $('qiClipEdit').hidden = false;
      };
      list.appendChild(btn);
    }
  } catch (_) {
    list.innerHTML = '<div style="opacity:.7;font-size:12px">Could not read PC clipboard history.</div>';
  }
}

export function initQuickInput() {
  const surface = $('qiSurface');
  const glow = $('qiGlow');
  if (!surface) return;

  surface.addEventListener('pointerdown', (e) => {
    e.preventDefault();
    surface.setPointerCapture(e.pointerId);
    pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
    if (glow) {
      glow.style.display = 'block';
      glow.style.left = `${e.clientX}px`;
      glow.style.top = `${e.clientY}px`;
    }
    if (pointers.size === 1) {
      tapStart = { t: Date.now(), x: e.clientX, y: e.clientY, count: 1 };
      moved = false;
      pinchAnchor = null;
    } else if (pointers.size === 2) {
      tapStart = { t: Date.now(), x: e.clientX, y: e.clientY, count: 2 };
      const pts = [...pointers.values()];
      pinchAnchor = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
    }
  });

  surface.addEventListener('pointermove', (e) => {
    const prev = pointers.get(e.pointerId);
    if (!prev) return;
    const dx = e.clientX - prev.x;
    const dy = e.clientY - prev.y;
    pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
    if (glow && pointers.size === 1) {
      glow.style.left = `${e.clientX}px`;
      glow.style.top = `${e.clientY}px`;
    }
    if (tapStart && Math.hypot(e.clientX - tapStart.x, e.clientY - tapStart.y) > 8) moved = true;

    if (pointers.size === 1) {
      pendingDx += dx * speed;
      pendingDy += dy * speed;
      scheduleFlush();
    } else if (pointers.size === 2) {
      const pts = [...pointers.values()];
      const span = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
      if (pinchAnchor && pinchAnchor > 20 && span > 20) {
        const steps = Math.round(Math.log(span / pinchAnchor) / Math.log(1.12));
        if (Math.abs(steps) >= 1) {
          pinchAnchor = span;
          sendFrame({ type: 'zoom', steps: Math.max(-8, Math.min(8, steps)) });
          moved = true;
          return;
        }
      }
      pendingScrollX += dx * 2;
      pendingScrollY += dy * 3;
      scheduleFlush();
    }
  });

  const endPointer = (e) => {
    pointers.delete(e.pointerId);
    if (pointers.size === 0) {
      if (glow) glow.style.display = 'none';
      if (tapStart && !moved && Date.now() - tapStart.t < 300) {
        sendFrame({ type: tapStart.count >= 2 ? 'rightclick' : 'click' });
      }
      tapStart = null;
      pinchAnchor = null;
    }
  };
  surface.addEventListener('pointerup', endPointer);
  surface.addEventListener('pointercancel', endPointer);

  // Toolbar controls
  $('qiBack').onclick = () => closeQuickInput();
  $('qiModeTouch').onclick = () => setMode('touchpad');
  $('qiModeSig').onclick = () => setMode('signature');
  $('qiLeftClick').onclick = () => sendFrame({ type: 'click' });
  $('qiRightClick').onclick = () => sendFrame({ type: 'rightclick' });
  $('qiDrag').onclick = () => {
    dragLocked = !dragLocked;
    $('qiDrag').classList.toggle('active', dragLocked);
    sendFrame({ type: dragLocked ? 'mousedown' : 'mouseup' });
  };
  $('qiSpeed').oninput = (e) => { speed = Number(e.target.value) || 1.4; };

  // Remote keyboard + PC keys
  $('qiKbdToggle').onclick = () => {
    if (bridge && typeof bridge.showRemoteKeyboard === 'function') {
      bridge.showRemoteKeyboard(false);
    } else {
      const bar = $('qiKbdBar');
      bar.hidden = !bar.hidden;
      if (!bar.hidden) $('qiKbdInput').focus();
    }
  };
  $('qiKeysToggle').onclick = () => { $('qiKeysBank').hidden = !$('qiKeysBank').hidden; };
  $('qiKbdSend').onclick = () => {
    const inp = $('qiKbdInput');
    if (inp.value) {
      sendFrame({ type: 'text', text: inp.value, target: focusTarget });
      inp.value = '';
    }
  };
  $('qiKbdInput').addEventListener('keydown', (e) => {
    if (e.key === 'Enter') {
      e.preventDefault();
      $('qiKbdSend').click();
    }
  });
  $('qiKeysBank').addEventListener('click', (e) => {
    const btn = e.target.closest('button[data-key]');
    if (btn) sendFrame({ type: 'key', key: btn.dataset.key });
  });

  // Clipboard history
  $('qiClipToggle').onclick = () => {
    const p = $('qiClipPanel');
    if (p.hidden) openClipboardPanel();
    else p.hidden = true;
  };
  $('qiClipClose').onclick = () => { $('qiClipPanel').hidden = true; };
  $('qiClipPaste').onclick = () => {
    const txt = $('qiClipText').value;
    if (!txt) return;
    sendFrame({ type: 'paste', text: txt, target: focusTarget });
    $('qiClipPanel').hidden = true;
  };

  // Signature canvas events
  const sigCanvas = $('qiSigCanvas');
  sigCanvas.addEventListener('pointerdown', (e) => {
    e.preventDefault();
    if (strokes.length >= 64) return;
    sigCanvas.setPointerCapture(e.pointerId);
    const r = sigCanvas.getBoundingClientRect();
    const x = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width));
    const y = Math.max(0, Math.min(1, (e.clientY - r.top) / r.height));
    activeStroke = [[x, y]];
    strokes.push(activeStroke);
    redrawSignature();
  });
  sigCanvas.addEventListener('pointermove', (e) => {
    if (!activeStroke) return;
    const totalPts = strokes.reduce((s, a) => s + a.length, 0);
    if (totalPts >= 2048) return;
    const r = sigCanvas.getBoundingClientRect();
    const x = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width));
    const y = Math.max(0, Math.min(1, (e.clientY - r.top) / r.height));
    activeStroke.push([x, y]);
    redrawSignature();
  });
  const endSig = () => { activeStroke = null; };
  sigCanvas.addEventListener('pointerup', endSig);
  sigCanvas.addEventListener('pointercancel', endSig);

  $('qiSigBlack').onclick = () => { sigColor = 'black'; $('qiSigBlack').classList.add('active'); $('qiSigBlue').classList.remove('active'); redrawSignature(); };
  $('qiSigBlue').onclick = () => { sigColor = 'blue'; $('qiSigBlue').classList.add('active'); $('qiSigBlack').classList.remove('active'); redrawSignature(); };
  $('qiSigUndo').onclick = () => { strokes.pop(); redrawSignature(); };
  $('qiSigClear').onclick = () => { strokes = []; redrawSignature(); };
  $('qiSigSave').onclick = () => submitSignature(false);
  $('qiSigInsert').onclick = () => submitSignature(true);
}

export function openQuickInput(initialMode = 'touchpad') {
  const el = $('quickInput');
  if (!el) return;
  el.hidden = false;
  setMode(initialMode);
  connectWs();
}

export function closeQuickInput() {
  const el = $('quickInput');
  if (!el || el.hidden) return false;
  el.hidden = true;
  $('qiClipPanel').hidden = true;
  $('qiKbdBar').hidden = true;
  if (bridge && typeof bridge.hideRemoteKeyboard === 'function') bridge.hideRemoteKeyboard();
  disconnectWs();
  return true;
}
