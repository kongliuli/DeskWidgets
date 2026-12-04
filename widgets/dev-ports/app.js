import { mountHost, send, setupSettings } from 'https://assets.widgets.local/runtime.js';

const widget = document.querySelector('.widget');
const listEl = document.getElementById('list');
const countEl = document.getElementById('portCount');
const statusEl = document.getElementById('statusBar');
const refreshBtn = document.getElementById('refreshBtn');

let locked = false;
let confirmPid = null;
let confirmTimer = 0;

mountHost(widget);
setupSettings(widget, { background: { type: 'none' } });

function render(ports) {
  countEl.textContent = String(ports.length);
  listEl.replaceChildren();
  if (!ports.length) {
    const empty = document.createElement('div');
    empty.className = 'empty';
    empty.textContent = '当前未检测到活跃开发监听端口';
    listEl.appendChild(empty);
    return;
  }
  for (const item of ports) {
    const row = document.createElement('div');
    row.className = 'row';

    const left = document.createElement('div');
    left.className = 'left';
    const port = document.createElement('span');
    port.className = 'port';
    port.textContent = `:${item.port}`;
    const proc = document.createElement('span');
    proc.className = 'proc';
    proc.textContent = item.process;
    const pid = document.createElement('span');
    pid.className = 'pid';
    pid.textContent = `#${item.pid}`;
    left.append(port, proc, pid);

    const actions = document.createElement('div');
    actions.className = 'row-actions functional-controls';
    const openBtn = document.createElement('button');
    openBtn.type = 'button';
    openBtn.className = 'act';
    openBtn.textContent = '打开';
    openBtn.disabled = locked;
    openBtn.addEventListener('click', () => send('openDevPort', { port: item.port }));

    const killBtn = document.createElement('button');
    killBtn.type = 'button';
    killBtn.className = `act kill${confirmPid === item.pid ? ' confirm' : ''}`;
    killBtn.textContent = confirmPid === item.pid ? '确认?' : '停止';
    killBtn.disabled = locked;
    killBtn.addEventListener('click', () => {
      if (confirmPid !== item.pid) {
        confirmPid = item.pid;
        clearTimeout(confirmTimer);
        confirmTimer = setTimeout(() => { confirmPid = null; send('refreshDevPorts'); }, 3500);
        killBtn.classList.add('confirm');
        killBtn.textContent = '确认?';
        return;
      }
      confirmPid = null;
      send('killDevPort', { pid: item.pid });
    });

    actions.append(openBtn, killBtn);
    row.append(left, actions);
    listEl.appendChild(row);
  }
}

refreshBtn.addEventListener('click', () => { if (!locked) send('refreshDevPorts'); });

window.chrome?.webview?.addEventListener('message', (e) => {
  const msg = e.data;
  if (msg?.type === 'hostState') {
    locked = Boolean(msg.locked);
    refreshBtn.disabled = locked;
  }
  if (msg?.type === 'devPortsState' && Array.isArray(msg.ports)) {
    render(msg.ports);
  }
  if (msg?.type === 'devPortsStatus') {
    statusEl.textContent = msg.message ?? '';
  }
});

window.addEventListener('pagehide', () => send('subscribeDevPorts', { enabled: false }));
widget.dataset.ready = 'true';
send('subscribeDevPorts', { enabled: true });
