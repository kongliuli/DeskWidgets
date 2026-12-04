import { mountHost, send, setupSettings } from 'https://assets.widgets.local/runtime.js';

const widget = document.querySelector('.widget');
const stateText = document.getElementById('stateText');
const subText = document.getElementById('subText');
const offBtn = document.getElementById('offBtn');
const keepScreen = document.getElementById('keepScreen');
let locked = false;
let currentActive = false;

mountHost(widget);
setupSettings(widget, { background: { type: 'none' } });

function fmtSec(sec) {
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = sec % 60;
  const pad = (n) => String(n).padStart(2, '0');
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

function render(state) {
  currentActive = Boolean(state.active);
  widget.dataset.active = String(currentActive);
  offBtn.hidden = !currentActive;
  keepScreen.checked = Boolean(state.keepScreenOn);
  if (!currentActive) {
    stateText.textContent = '已关闭';
    subText.textContent = '按系统默认电源计划休眠';
  } else if (state.indefinite) {
    stateText.textContent = '持续唤醒中';
    subText.textContent = state.keepScreenOn ? '已阻止系统睡眠与屏幕熄灭' : '已阻止系统睡眠（允许熄屏）';
  } else {
    stateText.textContent = fmtSec(state.remainingSeconds ?? 0);
    subText.textContent = state.keepScreenOn ? '倒计时结束后恢复自动熄屏/睡眠' : '倒计时结束后恢复系统睡眠';
  }
}

document.querySelector('.presets').addEventListener('click', (e) => {
  if (locked) return;
  const btn = e.target.closest('button[data-mins]');
  if (!btn) return;
  send('setAwake', { minutes: Number(btn.dataset.mins), keepScreenOn: keepScreen.checked });
});

offBtn.addEventListener('click', () => {
  if (!locked) send('setAwake', { minutes: 0, keepScreenOn: keepScreen.checked });
});

keepScreen.addEventListener('change', () => {
  if (!locked && currentActive) send('setAwake', { minutes: -1, keepScreenOn: keepScreen.checked });
});

window.chrome?.webview?.addEventListener('message', (e) => {
  const msg = e.data;
  if (msg?.type === 'hostState') {
    locked = Boolean(msg.locked);
    keepScreen.disabled = locked;
    offBtn.disabled = locked;
  }
  if (msg?.type === 'awakeState') render(msg);
});

window.addEventListener('pagehide', () => send('subscribeAwake', { enabled: false }));
widget.dataset.ready = 'true';
send('subscribeAwake', { enabled: true });
