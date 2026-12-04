import { mountHost, send, setupSettings } from 'https://assets.widgets.local/runtime.js';
import {
  DEFAULT_FEED,
  compactSummary,
  createBadge,
  describeFeed,
  extractPlanBadge,
  formatFreshness,
  formatResetCountdown,
  metricDisplay,
  normalizeFeedId,
  normalizeMetrics,
  rowClassForStatus,
  validateWebhookUrl
} from './model.js';

const STORAGE_KEY = 'google-quota.feedId';
const MODE_STORAGE_KEY = 'google-quota.metricMode';

const widget = document.querySelector('.widget');
const providerDotEl = document.getElementById('providerDot');
const titleEl = document.getElementById('cardTitle');
const feedBadgeEl = document.getElementById('feedBadge');
const feedTabsEl = document.getElementById('feedTabs');
const listEl = document.getElementById('list');
const updatedEl = document.getElementById('updatedAt');
const statusEl = document.getElementById('statusBar');
const refreshBtn = document.getElementById('refreshBtn');
const modeBtn = document.getElementById('modeBtn');
const hoverTip = document.getElementById('hoverTip');

const MERGE_FEEDS = [
  { id: 'antigravity', label: 'Antigravity' },
  { id: 'google-pro-1', label: 'Google #1' },
  { id: 'codex-pool', label: 'Codex' }
];

let locked = false;
let activeFeedId = loadFeedId();
let metricMode = loadMetricMode();
let latestSnapshot = null;

mountHost(widget);
let settings = setupSettings(
  widget,
  { background: { type: 'none' }, feedId: activeFeedId, autoRefreshMinutes: 0, showMergeTabs: false, webhookUrl: '', webhookToken: '' },
  `<label>绑定数据源 Feed ID<input name="feedId" data-setting placeholder="如 antigravity / google-pro-1 / codex-pool" maxlength="48"></label>
   <label>自动刷新策略（防风控）<select name="autoRefreshMinutes" data-setting><option value="0">仅手动刷新（推荐，零风控）</option><option value="60">每 60 分钟低频刷新</option><option value="120">每 120 分钟超低频刷新</option></select></label>
   <label><input type="checkbox" name="showMergeTabs" data-setting>显示顶部多源切换 Tab（单卡看全源）</label>
   <label>刷新触发 Webhook URL（可选）<input type="url" name="webhookUrl" data-setting placeholder="留空则使用本机默认配置" maxlength="500"></label>
   <label>Webhook Bearer Token（可选）<input type="password" name="webhookToken" data-setting placeholder="留空则使用本机默认配置" maxlength="500"></label>`,
  (saved) => {
    settings = saved;
    renderMergeTabs();
    const nextFeed = normalizeFeedId(saved.feedId);
    subscribeFeed(nextFeed);
  },
  (formData) => ({
    feedId: normalizeFeedId(formData.get('feedId')),
    autoRefreshMinutes: Number(formData.get('autoRefreshMinutes') ?? 0) || 0,
    showMergeTabs: formData.has('showMergeTabs'),
    webhookUrl: validateWebhookUrl(formData.get('webhookUrl')),
    webhookToken: String(formData.get('webhookToken') ?? '').trim()
  })
);

function loadFeedId() {
  try {
    return normalizeFeedId(localStorage.getItem(STORAGE_KEY));
  } catch {
    return DEFAULT_FEED;
  }
}

function saveFeedId(feedId) {
  try { localStorage.setItem(STORAGE_KEY, feedId); } catch {}
}

function loadMetricMode() {
  try {
    return localStorage.getItem(MODE_STORAGE_KEY) === 'used' ? 'used' : 'remaining';
  } catch {
    return 'remaining';
  }
}

function saveMetricMode(mode) {
  try { localStorage.setItem(MODE_STORAGE_KEY, mode); } catch {}
}

function syncModeButton() {
  const isRemaining = metricMode !== 'used';
  modeBtn.textContent = isRemaining ? '剩余' : '已用';
  modeBtn.dataset.mode = metricMode;
  modeBtn.title = isRemaining ? '当前显示剩余比例，点击切换为已用比例' : '当前显示已用比例，点击切换为剩余比例';
}

function setRefreshing(spinning) {
  refreshBtn.classList.toggle('spinning', Boolean(spinning));
}

function applyFeedHeader(feedId, customTitle = '') {
  const meta = describeFeed(feedId);
  widget.dataset.provider = meta.provider;
  titleEl.textContent = customTitle || meta.title;
  feedBadgeEl.textContent = meta.feedId;
}

function hideHoverTip() {
  hoverTip.hidden = true;
}

function renderMergeTabs() {
  const show = Boolean(settings?.showMergeTabs);
  feedTabsEl.hidden = !show;
  if (!show) return;
  feedTabsEl.replaceChildren();
  for (const tab of MERGE_FEEDS) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `feed-tab${tab.id === activeFeedId ? ' active' : ''}`;
    btn.textContent = tab.label;
    btn.addEventListener('click', () => {
      if (tab.id !== activeFeedId) subscribeFeed(tab.id);
    });
    feedTabsEl.appendChild(btn);
  }
}

function updateFreshnessLabel() {
  const fresh = formatFreshness(latestSnapshot?.updatedAt);
  updatedEl.textContent = fresh.text;
  updatedEl.classList.toggle('stale', fresh.stale);
}

async function pollUpstreamStatus() {
  const url = activeFeedId.includes('codex')
    ? 'https://status.openai.com/api/v2/status.json'
    : activeFeedId === 'antigravity'
      ? 'https://status.anthropic.com/api/v2/status.json'
      : '';
  if (!url) {
    providerDotEl.classList.remove('incident');
    providerDotEl.title = '';
    return;
  }
  try {
    const res = await fetch(url, { cache: 'no-store' });
    if (!res.ok) return;
    const data = await res.json();
    const indicator = data?.status?.indicator ?? 'none';
    const desc = data?.status?.description ?? '';
    const degraded = indicator !== 'none';
    providerDotEl.classList.toggle('incident', degraded);
    providerDotEl.title = degraded ? `上游服务异常：${desc}` : `上游服务正常：${desc}`;
  } catch {}
}

function showHoverTip(rowEl, itemName, detailText, metrics) {
  const lines = [];
  if (detailText) lines.push(detailText);
  if (Array.isArray(metrics) && metrics.length > 0) {
    for (const m of metrics) {
      const disp = metricDisplay(m, 'ok', metricMode);
      const label = m.label ? `${m.label}：` : '';
      const cd = m.resetAt ? `（${formatResetCountdown(m.resetAt)}）` : '';
      lines.push(`${label}已用 ${disp.usedPct}% · 剩余 ${disp.remainingPct}%${cd}`);
    }
  }
  if (lines.length === 0) return;

  hoverTip.replaceChildren();
  const title = document.createElement('div');
  title.className = 'hover-tip-title';
  title.textContent = itemName;
  hoverTip.appendChild(title);

  for (const line of lines) {
    const p = document.createElement('div');
    p.className = 'hover-tip-line';
    p.textContent = line;
    hoverTip.appendChild(p);
  }

  hoverTip.hidden = false;
  const widgetRect = widget.getBoundingClientRect();
  const rowRect = rowEl.getBoundingClientRect();
  const tipHeight = hoverTip.offsetHeight || 64;
  const spaceAbove = rowRect.top - widgetRect.top;
  const top = spaceAbove > tipHeight + 10
    ? rowRect.top - widgetRect.top - tipHeight - 6
    : Math.min(widgetRect.height - tipHeight - 8, rowRect.bottom - widgetRect.top + 6);
  hoverTip.style.top = `${Math.max(8, Math.round(top))}px`;
}

function renderEmpty(title, hint, showLoginCta = false) {
  hideHoverTip();
  listEl.replaceChildren();
  const box = document.createElement('div');
  box.className = 'empty-state';
  const heading = document.createElement('div');
  heading.className = 'empty-title';
  heading.textContent = title;
  const text = document.createElement('div');
  text.className = 'empty-hint';
  text.textContent = hint;
  box.append(heading, text);
  if (showLoginCta && activeFeedId.startsWith('google')) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'login-btn empty-login-btn';
    btn.textContent = '登录并采集账号';
    btn.disabled = locked;
    btn.dataset.id = 'google_account';
    btn.dataset.url = 'https://one.google.com/storage';
    box.appendChild(btn);
  }
  listEl.appendChild(box);
}

function render(snapshot) {
  latestSnapshot = snapshot;
  hideHoverTip();
  setRefreshing(false);
  statusEl.textContent = '';
  applyFeedHeader(activeFeedId, snapshot.title || '');
  updateFreshnessLabel();

  const items = Array.isArray(snapshot.items) ? snapshot.items : [];
  if (items.length === 0) {
    renderEmpty('暂无监控条目', `快照 ${activeFeedId}.json 中尚未包含 items 数据。`);
    return;
  }

  let anyMetrics = false;
  const compactItems = [];
  listEl.replaceChildren();
  for (const item of items) {
    if (item.compact) {
      compactItems.push(item);
      continue;
    }
    const status = item.status ?? 'ok';
    const metrics = status === 'login_required' ? [] : normalizeMetrics(item);
    if (metrics.length > 0) anyMetrics = true;

    const row = document.createElement('div');
    row.className = rowClassForStatus(status) + (metrics.length === 1 ? ' single-metric' : '');

    const top = document.createElement('div');
    top.className = 'row-top';

    const nameWrap = document.createElement('div');
    nameWrap.className = 'name-wrap';

    const itemName = item.name ?? item.id ?? 'Unknown';
    const name = document.createElement('span');
    name.className = 'name';
    name.textContent = itemName;
    nameWrap.appendChild(name);

    const planInfo = extractPlanBadge(item);
    if (planInfo) {
      const planBadge = document.createElement('span');
      planBadge.className = `plan-badge ${planInfo.cls}`;
      planBadge.textContent = planInfo.text;
      nameWrap.appendChild(planBadge);
    }

    const badgeInfo = createBadge(status);
    if (badgeInfo) {
      const badge = document.createElement('span');
      badge.className = `badge ${badgeInfo.cls}`;
      badge.textContent = badgeInfo.text;
      nameWrap.appendChild(badge);
    }

    const summaryWrap = document.createElement('div');
    summaryWrap.className = 'summary-wrap';

    const rawSummary = item.summary ?? item.rawText ?? '';
    const { shortText, detailText, hasMore } = compactSummary(rawSummary, metrics.length > 0);
    const soonestReset = metrics.map((m) => m.resetAt).filter(Boolean).sort()[0];
    const countdownText = soonestReset ? formatResetCountdown(soonestReset) : '';
    const summary = document.createElement('span');
    summary.className = 'summary';
    summary.textContent = countdownText || shortText;
    summaryWrap.appendChild(summary);

    if (hasMore) {
      const dot = document.createElement('span');
      dot.className = 'more-dot';
      dot.textContent = 'ⓘ';
      dot.setAttribute('aria-hidden', 'true');
      summaryWrap.appendChild(dot);
    }

    top.append(nameWrap, summaryWrap);
    row.appendChild(top);

    if (hasMore || detailText.length > 18 || metrics.length > 0) {
      row.addEventListener('mouseenter', () => showHoverTip(row, itemName, detailText, metrics));
      row.addEventListener('mouseleave', hideHoverTip);
    }

    if (status === 'login_required') {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'login-btn';
      btn.textContent = '重新登录';
      btn.disabled = locked;
      btn.dataset.id = item.id ?? '';
      if (item.loginUrl) btn.dataset.url = item.loginUrl;
      row.appendChild(btn);
    } else if (metrics.length > 0) {
      const metricsWrap = document.createElement('div');
      metricsWrap.className = 'metrics';
      for (const m of metrics) {
        const disp = metricDisplay(m, status, metricMode);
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
        fill.className = disp.fillClass;
        fill.style.width = `${disp.fillPct}%`;
        bar.appendChild(fill);
        mRow.appendChild(bar);

        const pctEl = document.createElement('span');
        pctEl.className = 'metric-pct';
        pctEl.textContent = disp.pctText;
        mRow.appendChild(pctEl);
        metricsWrap.appendChild(mRow);
      }
      row.appendChild(metricsWrap);
    }
    listEl.appendChild(row);
  }

  if (compactItems.length > 0) {
    const strip = document.createElement('div');
    strip.className = 'compact-strip';
    for (const item of compactItems) {
      const status = item.status ?? 'ok';
      const metrics = normalizeMetrics(item);
      const pill = document.createElement('div');
      pill.className = `compact-pill${status === 'login_required' || status === 'warning' ? ' warn' : status === 'rate_limited' ? ' limited' : ''}`;

      const itemName = item.name ?? item.id ?? '';
      const rawSummary = item.summary ?? '';
      const { shortText, detailText } = compactSummary(rawSummary, false);

      const labelEl = document.createElement('span');
      labelEl.className = 'compact-label';
      labelEl.textContent = itemName === 'AI Studio' ? 'Studio' : itemName;
      let compactVal = shortText || (status === 'login_required' ? '需登录' : '正常');
      if (item.id === 'ai_credits') compactVal = compactVal.replace(/^AI\s*点数(?:余额)?\s*/i, '').trim() || compactVal;
      if (item.id === 'ai_studio') {
        const tier = /免费层级|free/i.test(compactVal) ? '免费' : /tier\s*\d|付费/i.exec(compactVal)?.[0] ?? '';
        const req = /(?:28天请求|请求)\s*([\d,]+)/i.exec(compactVal)?.[1];
        if (tier || req) compactVal = [tier, req ? `${req}次` : ''].filter(Boolean).join('·');
      }
      const valEl = document.createElement('span');
      valEl.className = 'compact-val';
      valEl.textContent = compactVal;
      pill.append(labelEl, valEl);

      pill.addEventListener('mouseenter', () => showHoverTip(pill, itemName, detailText || shortText, metrics));
      pill.addEventListener('mouseleave', hideHoverTip);
      strip.appendChild(pill);
    }
    listEl.appendChild(strip);
  }
  modeBtn.hidden = !anyMetrics;
}

function subscribeFeed(feedId) {
  const normalized = normalizeFeedId(feedId);
  activeFeedId = normalized;
  latestSnapshot = null;
  saveFeedId(normalized);
  applyFeedHeader(normalized);
  updatedEl.textContent = '--:--';
  modeBtn.hidden = true;
  renderEmpty('等待快照数据', `监听 %LOCALAPPDATA%\\DeskWidgets\\quotas\\${normalized}.json`, true);
  statusEl.textContent = `正在加载 ${normalized}…`;
  send('widgetContext', { feedId: normalized });
  send('subscribeGoogleQuota', { feedId: normalized, enabled: true, autoRefreshMinutes: Number(settings?.autoRefreshMinutes ?? 0) || 0 });
  renderMergeTabs();
  pollUpstreamStatus();
}

modeBtn.addEventListener('click', () => {
  metricMode = metricMode === 'used' ? 'remaining' : 'used';
  saveMetricMode(metricMode);
  syncModeButton();
  if (latestSnapshot) render(latestSnapshot);
});

widget.addEventListener('mouseleave', hideHoverTip);
widget.addEventListener('pointerleave', hideHoverTip);
widget.addEventListener('pointerdown', hideHoverTip);
listEl.addEventListener('mouseleave', hideHoverTip);
listEl.addEventListener('scroll', hideHoverTip, { passive: true });
document.addEventListener('mouseleave', hideHoverTip);
window.addEventListener('blur', hideHoverTip);

listEl.addEventListener('click', (e) => {
  if (locked) return;
  const btn = e.target.closest('.login-btn');
  if (!btn?.dataset.id) return;
  statusEl.textContent = '已请求采集器打开登录窗口…';
  send('openGoogleQuotaLogin', { feedId: activeFeedId, id: btn.dataset.id, url: btn.dataset.url ?? '' });
});

refreshBtn.addEventListener('click', () => {
  if (locked) return;
  const webhookUrl = settings?.webhookUrl ?? '';
  const webhookToken = settings?.webhookToken ?? '';
  setRefreshing(true);
  statusEl.textContent = `已发送 ${activeFeedId} 刷新请求…`;
  send('refreshGoogleQuota', { feedId: activeFeedId, webhookUrl, webhookToken });
});

window.chrome?.webview?.addEventListener('message', (e) => {
  const msg = e.data;
  if (msg?.type === 'hostState') {
    locked = Boolean(msg.locked);
    refreshBtn.disabled = locked;
    listEl.querySelectorAll('.login-btn').forEach((btn) => { btn.disabled = locked; });
  }
  if (msg?.type === 'googleQuotaState' && msg.feedId === activeFeedId && msg.snapshot) {
    render(msg.snapshot);
  }
  if (msg?.type === 'googleQuotaStatus' && (!msg.feedId || msg.feedId === activeFeedId)) {
    const text = msg.message ?? '';
    statusEl.textContent = text;
    if (/正在|采集中|初始化/.test(text)) setRefreshing(true);
    else setRefreshing(false);
  }
  if (msg?.type === 'googleQuotaError' && (!msg.feedId || msg.feedId === activeFeedId)) {
    setRefreshing(false);
    const hint = activeFeedId.startsWith('google')
      ? '点击下方按钮登录 Google 账号并采集，或点击右上角 ↻ 刷新'
      : `可点击右上角 ↻ 触发更新，或写入 ${activeFeedId}.json`;
    renderEmpty('尚未找到快照', hint, true);
    updatedEl.textContent = '--:--';
    statusEl.textContent = msg.message ?? '读取失败';
  }
});

syncModeButton();
renderMergeTabs();
widget.dataset.ready = 'true';
subscribeFeed(activeFeedId);
setInterval(() => {
  if (!document.hidden && latestSnapshot) {
    updateFreshnessLabel();
    if (latestSnapshot.items?.some((it) => it.metrics?.some((m) => m.resetAt))) render(latestSnapshot);
  }
}, 30000);
setInterval(() => {
  if (!document.hidden) pollUpstreamStatus();
}, 15 * 60000);
