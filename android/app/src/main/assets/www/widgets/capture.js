// Dashboard widget for Screen Capture & MP4 Screen Recording
import { W } from '../registry.js';
import { API, PANEL_HEADERS, toast } from '../main.js';

W.capture = {
  needs: ['state', 'tick'],
  create(box) {
    box.innerHTML = `
      <div class="w-head"><span>Screen Capture</span><small class="cap-timer" hidden></small></div>
      <div class="cap-row" style="display:flex;gap:8px;flex:1;align-items:stretch">
        <button type="button" class="qc-big-btn cap-shot" style="flex:1;padding:10px 8px">
          <b>Screenshot</b><small>PNG</small>
        </button>
        <button type="button" class="qc-big-btn cap-rec" style="flex:1;padding:10px 8px">
          <b>Record</b><small>MP4 15fps</small>
        </button>
      </div>`;

    const timerEl = box.querySelector('.cap-timer');
    const shotBtn = box.querySelector('.cap-shot');
    const recBtn = box.querySelector('.cap-rec');
    let recording = false;
    let startedAt = null;
    let lastPoll = 0;

    function render() {
      recBtn.classList.toggle('recording', recording);
      recBtn.querySelector('b').textContent = recording ? 'Stop' : 'Record';
      timerEl.hidden = !recording;
      if (recording && startedAt) {
        const s = Math.max(0, Math.floor((Date.now() - startedAt) / 1000));
        timerEl.textContent = `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
      }
    }

    async function poll() {
      try {
        const r = await fetch(`${API}/capture/status`, { headers: PANEL_HEADERS });
        if (!r.ok) return;
        const d = await r.json();
        recording = !!d.recording;
        startedAt = d.startedAt || null;
        render();
      } catch (_) {}
    }

    shotBtn.onclick = async () => {
      try {
        const r = await fetch(`${API}/capture/screenshot`, { method: 'POST', headers: PANEL_HEADERS });
        const d = await r.json();
        toast(r.ok && d.ok ? `Saved ${d.saved.name}` : (d.error || 'Screenshot failed'));
      } catch (_) { toast('Could not reach PC'); }
    };

    recBtn.onclick = async () => {
      const stop = recording;
      try {
        const r = await fetch(`${API}/capture/record/${stop ? 'stop' : 'start'}`, { method: 'POST', headers: PANEL_HEADERS });
        const d = await r.json();
        if (!r.ok || !d.ok) { toast(d.error || 'Recording failed'); return; }
        recording = !stop;
        startedAt = stop ? null : (d.status?.startedAt || Date.now());
        render();
        toast(stop ? `Saved ${d.saved.name}` : 'Recording started');
      } catch (_) { toast('Could not reach PC'); }
    };

    poll();
    return {
      update(kind) {
        if (kind === 'tick') {
          if (recording) render();
          if (Date.now() - lastPoll > 4000) { lastPoll = Date.now(); poll(); }
        }
      },
      destroy() {},
    };
  },
};
