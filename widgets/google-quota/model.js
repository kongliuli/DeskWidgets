export const DEFAULT_FEED = 'google-pro-1';
const FEED_ID_PATTERN = /^[a-z0-9_-]{1,48}$/;

export function normalizeFeedId(raw) {
  const candidate = typeof raw === 'string' ? raw.trim().toLowerCase() : '';
  return FEED_ID_PATTERN.test(candidate) ? candidate : DEFAULT_FEED;
}

export function describeFeed(feedId) {
  const normalized = normalizeFeedId(feedId);
  if (normalized === 'antigravity') return { feedId: normalized, title: 'Antigravity', provider: 'antigravity' };
  if (normalized === 'google-pro-1') return { feedId: normalized, title: 'Google Pro #1', provider: 'google' };
  if (normalized === 'google-pro-2') return { feedId: normalized, title: 'Google Pro #2', provider: 'google' };
  if (normalized === 'codex-pool' || normalized.includes('codex') || normalized.includes('grok')) {
    return { feedId: normalized, title: normalized === 'codex-pool' ? 'Codex · Grok 汇报' : normalized, provider: 'codex' };
  }
  if (normalized.startsWith('google')) return { feedId: normalized, title: normalized, provider: 'google' };
  return { feedId: normalized, title: normalized, provider: 'custom' };
}

export function validateWebhookUrl(raw) {
  const value = typeof raw === 'string' ? raw.trim() : '';
  if (!value) return '';
  let parsed;
  try {
    parsed = new URL(value);
  } catch {
    throw new Error('Webhook URL 格式不正确，请填写 http:// 或 https:// 地址');
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    throw new Error('Webhook URL 仅支持 http:// 或 https:// 协议');
  }
  return parsed.href;
}

export function normalizeMetrics(item) {
  if (!item || typeof item !== 'object') return [];
  if (Array.isArray(item.metrics) && item.metrics.length > 0) return item.metrics;
  if (typeof item.limit === 'number' && item.limit > 0) {
    return [{ label: '', used: Number(item.used ?? 0), limit: item.limit, unit: item.unit ?? '' }];
  }
  return [];
}

export function metricPercent(metric) {
  const limit = Number(metric?.limit ?? 0);
  if (!Number.isFinite(limit) || limit <= 0) return 0;
  const used = Number(metric?.used ?? 0);
  if (!Number.isFinite(used)) return 0;
  return Math.min(100, Math.max(0, Math.round((used / limit) * 100)));
}

export function metricFillClass(status, pct) {
  if (status === 'rate_limited' || pct >= 100) return 'fill limited';
  if (pct >= 85) return 'fill high';
  return 'fill';
}

export function metricDisplay(metric, status, mode = 'remaining') {
  const usedPct = metricPercent(metric);
  const remainingPct = Math.max(0, 100 - usedPct);
  const isRemaining = mode !== 'used';
  return {
    usedPct,
    remainingPct,
    fillPct: isRemaining ? remainingPct : usedPct,
    pctText: isRemaining ? `剩 ${remainingPct}%` : `用 ${usedPct}%`,
    fillClass: metricFillClass(status, usedPct)
  };
}

export function compactSummary(rawSummary, hasMetrics = false) {
  const full = typeof rawSummary === 'string' ? rawSummary.trim() : '';
  if (!full) return { shortText: '', detailText: '', hasMore: false };

  const parts = full.split(/[；;]+/).map((s) => s.trim()).filter(Boolean);
  let primary = parts[0] ?? full;
  let hasMore = parts.length > 1;

  if (hasMetrics) {
    const stripped = primary.replace(/^(?:周剩|剩余|已用|5h\s*剩|5h\s*已用)\s*\d+%\s*[·•,，]?\s*/i, '').trim();
    if (stripped && stripped !== primary) {
      primary = stripped;
      hasMore = true;
    }
  }

  return { shortText: primary, detailText: full, hasMore };
}

export function rowClassForStatus(status) {
  if (status === 'rate_limited') return 'row limited';
  if (status === 'login_required' || status === 'warning') return 'row warn';
  if (status === 'error') return 'row error';
  return 'row';
}

export function createBadge(status) {
  if (status === 'rate_limited') return { text: '限流', cls: 'limited' };
  if (status === 'login_required') return { text: '需登录', cls: 'warn' };
  if (status === 'warning') return { text: '紧张', cls: 'warn' };
  if (status === 'error') return { text: '异常', cls: 'error' };
  return null;
}

export function extractPlanBadge(item) {
  if (!item || typeof item !== 'object') return null;
  const raw = typeof item.plan === 'string' && item.plan.trim()
    ? item.plan.trim()
    : typeof item.tier === 'string' && item.tier.trim()
      ? item.tier.trim()
      : '';
  const source = raw || `${item.name ?? ''} ${item.summary ?? ''}`;
  if (!source) return null;

  if (/\bultra\b/i.test(source)) return { text: 'ULTRA', cls: 'plan-ultra' };
  if (/\bpro\b/i.test(source)) return { text: 'PRO', cls: 'plan-pro' };
  if (/\bplus\b/i.test(source)) return { text: 'PLUS', cls: 'plan-plus' };
  if (/\bteam\b/i.test(source)) return { text: 'TEAM', cls: 'plan-team' };
  if (/\bfree\b|免费层级/i.test(source)) return { text: 'FREE', cls: 'plan-free' };
  if (raw) return { text: raw.toUpperCase().slice(0, 8), cls: 'plan-pro' };
  return null;
}

export function formatResetCountdown(resetAt, nowMs = Date.now()) {
  if (!resetAt) return '';
  const target = Date.parse(resetAt);
  if (!Number.isFinite(target) || target <= 0) return '';
  const diffMin = Math.ceil((target - nowMs) / 60000);
  if (diffMin <= 0) return '即将重置';
  if (diffMin < 60) return `${diffMin}m后重置`;
  const hours = Math.floor(diffMin / 60);
  const mins = diffMin % 60;
  if (hours < 24) return mins > 0 ? `${hours}h${mins}m后重置` : `${hours}h后重置`;
  const days = Math.floor(hours / 24);
  const remH = hours % 24;
  return remH > 0 ? `${days}d${remH}h后重置` : `${days}d后重置`;
}

export function formatFreshness(updatedAt, nowMs = Date.now()) {
  if (!updatedAt) return { text: '--:--', stale: false };
  const ts = Date.parse(updatedAt);
  if (!Number.isFinite(ts)) return { text: '--:--', stale: false };
  const ageMin = Math.floor((nowMs - ts) / 60000);
  if (ageMin >= 30) {
    const label = ageMin < 60 ? `${ageMin}m前` : `${Math.floor(ageMin / 60)}h前`;
    return { text: label, stale: true };
  }
  const timeText = new Date(ts).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' });
  return { text: timeText, stale: false };
}
