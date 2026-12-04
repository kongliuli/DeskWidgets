import { mountHost, setupSettings } from 'https://assets.widgets.local/runtime.js';

const STORAGE_KEY = 'google-quota.feedId';
const DEFAULT_FEED = 'google-pro-1';

const widget = document.querySelector('.widget');
const titleEl = document.getElementById('cardTitle');
const feedSelect = document.getElementById('feedSelect');
const listEl = document.getElementById('list');
const updatedEl = document.getElementById('updatedAt');
const statusEl = document.getElementById('statusBar');
const refreshBtn = document.getElementById('refreshBtn');

let locked = false;
let activeFeedId = loadFeedId();

mountHost(widget);
setupSettings(widget, { background: { type: 'none' } });

const post = (payload) => window.chrome?.webview?.postMessage(payload);

function loadFeedId() {
  try {
    const saved = localStorage.getItem(STORAGE_KEY);
    if (saved && /^[a-z0-9_-]{1,48}$/.test(saved)) return saved;
  } catch {}
  return DEFAULT_FEED;
}

function saveFeedId(feedId) {
  try { localStorage.setItem(STORAGE_KEY, feedId); } catch {}
}

function normalizeMetrics(item) {
  if (Array.isArray(item.metrics) && item.metrics.length > 0) return item.metrics;
  if (typeof item.limit === 'number' && item.limit > 0) {
    return [{ label: '', used: Number(item.used ?? 0), limit: item.limit, unit: item.unit ?? '' }];
  }
  return [];
}

function createBadge(status) {
  if (status === 'rate_limited') return { text: '限流', cls: 'limited' };
  if (status === 'login_required') return { text: '需登录', cls: 'warn' };
  if (status === 'warning') return { text: '紧张', cls: 'warn' };
  if (status === 'error') return { text: '异常', cls: 'error' };
  return null;
}

function render(snapshot) {
  statusEl.textContent = '';
  if (snapshot.title) titleEl.textContent = snapshot.title;
  updatedEl.textContent = snapshot.updatedAt
    ? new Date(snapshot.updatedAt).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' })
    : '--:--';

  listEl.replaceChildren();
  for (const item of snapshot.items ?? []) {
    const status = item.status ?? 'ok';
    const row = document.createElement('div');
    row.className = status === 'rate_limited'
      ? 'row limited'
      : (status === 'login_required' || status === 'warning')
        ? 'row warn'
        : status === 'error'
          ? 'row error'
          : 'row';

    const top = document.createElement('div');
    top.className = 'row-top';

    const nameWrap = document.createElement('div');
    nameWrap.className = 'name-wrap';

    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = item.name ?? item.id ?? 'Unknown';
    nameWrap.appendChild(name);

    const badgeInfo = createBadge(status);
    if (badgeInfo) {
      const badge = document.createElement('span');
      badge.className = `badge ${badgeInfo.cls}`;
      badge.textContent = badgeInfo.text;
      nameWrap.appendChild(badge);
    }

    const summary = document.createElement('span');
    summary.className = 'summary';
    summary.textContent = item.summary ?? item.rawText ?? '';

    top.append(nameWrap, summary);
    row.appendChild(top);

    if (status === 'login_required') {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'login-btn';
      btn.textContent = '重新登录';
      btn.disabled = locked;
      btn.dataset.id = item.id ?? '';
      if (item.loginUrl) btn.dataset.url = item.loginUrl;
      row.appendChild(btn);
    } else {
      const metrics = normalizeMetrics(item);
      if (metrics.length > 0) {
        const metricsWrap = document.createElement('div');
        metricsWrap.className = 'metrics';
        for (const m of metrics) {
          const pct = m.limit > 0 ? Math.min(100, Math.max(0, Math.round((Number(m.used ?? 0) / m.limit) * 100))) : 0;
          const mRow = document.createElement('div');
          mRow.className = 'metric-row';

          if (m.label) {
            const label = document.createElement('span');
            label.className = 'metric-label';
            label.textContent = m.label;
            mRow.appendChild(label);
          }

          const bar = document.createElement('div');
          bar.className = 'bar';
          const fill = document.createElement('div');
          fill.className = status === 'rate_limited' || pct >= 100
            ? 'fill limited'
            : pct >= 85
              ? 'fill high'
              : 'fill';
          fill.style.width = `${pct}%`;
          bar.appendChild(fill);
          mRow.appendChild(bar);

          if (metrics.length > 1 || m.label) {
            const pctEl = document.createElement('span');
            pctEl.className = 'metric-pct';
            pctEl.textContent = `${pct}%`;
            mRow.appendChild(pctEl);
          }
          metricsWrap.appendChild(mRow);
        }
        row.appendChild(metricsWrap);
      }
    }
    listEl.appendChild(row);
  }
}

function subscribeFeed(feedId) {
  activeFeedId = feedId;
  saveFeedId(feedId);
  if ([...feedSelect.options].some((opt) => opt.value === feedId)) {
    feedSelect.value = feedId;
  }
  statusEl.textContent = `正在加载 ${feedId}…`;
  post({ type: 'subscribeGoogleQuota', feedId, enabled: true });
}

feedSelect.addEventListener('change', () => {
  if (locked) return;
  subscribeFeed(feedSelect.value);
});

listEl.addEventListener('click', (e) => {
  if (locked) return;
  const btn = e.target.closest('.login-btn');
  if (!btn?.dataset.id) return;
  statusEl.textContent = '已请求采集器打开登录窗口…';
  post({ type: 'openGoogleQuotaLogin', feedId: activeFeedId, id: btn.dataset.id, url: btn.dataset.url ?? '' });
});

refreshBtn.addEventListener('click', () => {
  if (locked) return;
  statusEl.textContent = `已发送 ${activeFeedId} 刷新请求…`;
  post({ type: 'refreshGoogleQuota', feedId: activeFeedId });
});

window.chrome?.webview?.addEventListener('message', (e) => {
  const msg = e.data;
  if (msg?.type === 'hostState') {
    locked = Boolean(msg.locked);
    refreshBtn.disabled = locked;
    feedSelect.disabled = locked;
    listEl.querySelectorAll('.login-btn').forEach((btn) => { btn.disabled = locked; });
  }
  if (msg?.type === 'googleQuotaState' && msg.feedId === activeFeedId && msg.snapshot) {
    render(msg.snapshot);
  }
  if (msg?.type === 'googleQuotaError' && (!msg.feedId || msg.feedId === activeFeedId)) {
    statusEl.textContent = msg.message ?? '读取失败';
  }
});

subscribeFeed(activeFeedId);
