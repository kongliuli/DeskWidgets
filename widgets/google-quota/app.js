import { mountHost, setupSettings } from 'https://assets.widgets.local/runtime.js';

const widget = document.querySelector('.widget');
const listEl = document.getElementById('list');
const updatedEl = document.getElementById('updatedAt');
const statusEl = document.getElementById('statusBar');
const refreshBtn = document.getElementById('refreshBtn');

let locked = false;

mountHost(widget);
setupSettings(widget, { background: { type: 'none' } });

const post = (payload) => window.chrome?.webview?.postMessage(payload);

function render(snapshot) {
  statusEl.textContent = '';
  updatedEl.textContent = snapshot.updatedAt
    ? new Date(snapshot.updatedAt).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' })
    : '--:--';
  listEl.replaceChildren();
  for (const item of snapshot.items ?? []) {
    const row = document.createElement('div');
    const needLogin = item.status === 'login_required';
    row.className = needLogin ? 'row warn' : 'row';

    const top = document.createElement('div');
    top.className = 'row-top';

    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = item.name ?? item.id ?? 'Unknown';

    const summary = document.createElement('span');
    summary.className = 'summary';
    summary.textContent = item.summary ?? '';

    top.append(name, summary);
    row.appendChild(top);

    if (needLogin) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'login-btn';
      btn.textContent = '重新登录';
      btn.disabled = locked;
      if (item.loginUrl) btn.dataset.url = item.loginUrl;
      row.appendChild(btn);
    } else {
      const pct = item.limit > 0 ? Math.min(100, Math.round((item.used / item.limit) * 100)) : 0;
      const bar = document.createElement('div');
      bar.className = 'bar';
      const fill = document.createElement('div');
      fill.className = pct >= 85 ? 'fill high' : 'fill';
      fill.style.width = `${pct}%`;
      bar.appendChild(fill);
      row.appendChild(bar);
    }
    listEl.appendChild(row);
  }
}

listEl.addEventListener('click', (e) => {
  if (locked) return;
  const btn = e.target.closest('.login-btn');
  if (btn?.dataset.url) post({ type: 'openGoogleQuotaLogin', url: btn.dataset.url });
});

refreshBtn.addEventListener('click', () => {
  if (locked) return;
  statusEl.textContent = '已发送刷新请求…';
  post({ type: 'refreshGoogleQuota' });
});

window.chrome?.webview?.addEventListener('message', (e) => {
  const msg = e.data;
  if (msg?.type === 'hostState') {
    locked = Boolean(msg.locked);
    refreshBtn.disabled = locked;
    listEl.querySelectorAll('.login-btn').forEach((btn) => { btn.disabled = locked; });
  }
  if (msg?.type === 'googleQuotaState' && msg.snapshot) render(msg.snapshot);
  if (msg?.type === 'googleQuotaError') statusEl.textContent = msg.message ?? '读取失败';
});

post({ type: 'subscribeGoogleQuota', enabled: true });
