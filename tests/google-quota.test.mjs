import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

async function load(relative) {
  const source = readFileSync(new URL(relative, import.meta.url), 'utf8');
  return import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
}

const {
  DEFAULT_FEED,
  compactSummary,
  createBadge,
  describeFeed,
  extractPlanBadge,
  formatFreshness,
  formatResetCountdown,
  metricDisplay,
  metricFillClass,
  metricPercent,
  normalizeFeedId,
  normalizeMetrics,
  rowClassForStatus,
  validateWebhookUrl
} = await load('../widgets/google-quota/model.js');

// feedId 归一化与非法值回退
assert.equal(normalizeFeedId(' Google-Pro-2 '), 'google-pro-2');
assert.equal(normalizeFeedId('codex_pool'), 'codex_pool');
assert.equal(normalizeFeedId(''), DEFAULT_FEED);
assert.equal(normalizeFeedId('../escape'), DEFAULT_FEED);
assert.equal(normalizeFeedId('a'.repeat(49)), DEFAULT_FEED);

// Schema v2 与 Schema v1 指标兼容
assert.deepEqual(
  normalizeMetrics({ metrics: [{ label: '5h', used: 30, limit: 100 }, { label: '7d', used: 80, limit: 100 }] }),
  [{ label: '5h', used: 30, limit: 100 }, { label: '7d', used: 80, limit: 100 }]
);
assert.deepEqual(
  normalizeMetrics({ used: 42, limit: 100, unit: 'req' }),
  [{ label: '', used: 42, limit: 100, unit: 'req' }]
);
assert.deepEqual(normalizeMetrics({ limit: 0 }), []);
assert.deepEqual(normalizeMetrics(null), []);

// 百分比计算与边界裁剪
assert.equal(metricPercent({ used: 25, limit: 100 }), 25);
assert.equal(metricPercent({ used: 150, limit: 100 }), 100);
assert.equal(metricPercent({ used: -10, limit: 100 }), 0);
assert.equal(metricPercent({ used: 10, limit: 0 }), 0);
assert.equal(metricPercent({ used: Number.NaN, limit: 100 }), 0);

// 进度条与行状态样式
assert.equal(metricFillClass('ok', 50), 'fill');
assert.equal(metricFillClass('ok', 85), 'fill high');
assert.equal(metricFillClass('ok', 100), 'fill limited');
assert.equal(metricFillClass('rate_limited', 10), 'fill limited');

assert.equal(rowClassForStatus('ok'), 'row');
assert.equal(rowClassForStatus('warning'), 'row warn');
assert.equal(rowClassForStatus('login_required'), 'row warn');
assert.equal(rowClassForStatus('rate_limited'), 'row limited');
assert.equal(rowClassForStatus('error'), 'row error');

assert.equal(createBadge('ok'), null);
assert.deepEqual(createBadge('rate_limited'), { text: '限流', cls: 'limited' });
assert.deepEqual(createBadge('login_required'), { text: '需登录', cls: 'warn' });
assert.deepEqual(createBadge('warning'), { text: '紧张', cls: 'warn' });
assert.deepEqual(createBadge('error'), { text: '异常', cls: 'error' });

// Webhook URL 校验
assert.equal(validateWebhookUrl(''), '');
assert.equal(validateWebhookUrl('   '), '');
assert.equal(validateWebhookUrl('https://example.com/hook/grok'), 'https://example.com/hook/grok');
assert.equal(validateWebhookUrl('http://127.0.0.1:8080/trigger'), 'http://127.0.0.1:8080/trigger');
assert.throws(() => validateWebhookUrl('ftp://example.com/hook'));
assert.throws(() => validateWebhookUrl('not-a-url'));

// 多账号与渠道主题映射
assert.deepEqual(describeFeed('google-pro-1'), { feedId: 'google-pro-1', title: 'Google Pro #1', provider: 'google' });
assert.deepEqual(describeFeed('google-pro-2'), { feedId: 'google-pro-2', title: 'Google Pro #2', provider: 'google' });
assert.deepEqual(describeFeed('codex-pool'), { feedId: 'codex-pool', title: 'Codex · Grok 汇报', provider: 'codex' });
assert.deepEqual(describeFeed('grok-team'), { feedId: 'grok-team', title: 'grok-team', provider: 'codex' });
assert.deepEqual(describeFeed('antigravity'), { feedId: 'antigravity', title: 'Antigravity', provider: 'antigravity' });
assert.deepEqual(describeFeed('custom-api'), { feedId: 'custom-api', title: 'custom-api', provider: 'custom' });

// 方案标签识别（显式 plan/tier 字段与兜底识别）
assert.deepEqual(extractPlanBadge({ name: 'Jessica', plan: 'Pro' }), { text: 'PRO', cls: 'plan-pro' });
assert.deepEqual(extractPlanBadge({ name: 'Esser', tier: 'Plus' }), { text: 'PLUS', cls: 'plan-plus' });
assert.deepEqual(extractPlanBadge({ name: 'AI Studio', summary: '免费层级 · 1次' }), { text: 'FREE', cls: 'plan-free' });
assert.equal(extractPlanBadge({ name: 'Jessica', summary: '周剩 92%' }), null);

// 动态倒计时与陈旧度感知
const baseNow = Date.parse('2026-12-04T04:00:00Z');
assert.equal(formatResetCountdown('2026-12-04T05:12:00Z', baseNow), '1h12m后重置');
assert.equal(formatResetCountdown('2026-12-04T04:25:00Z', baseNow), '25m后重置');
assert.equal(formatResetCountdown('2026-12-06T06:00:00Z', baseNow), '2d2h后重置');
assert.equal(formatFreshness('2026-12-04T03:15:00Z', baseNow).stale, true);
assert.equal(formatFreshness('2026-12-04T03:50:00Z', baseNow).stale, false);

// 精简摘要与悬浮详情拆分
assert.deepEqual(
  compactSummary('周剩 87% · 重置卡 2 张；共享盘 access 约 12-05 18:23 到期', true),
  { shortText: '重置卡 2 张', detailText: '周剩 87% · 重置卡 2 张；共享盘 access 约 12-05 18:23 到期', hasMore: true }
);
assert.deepEqual(
  compactSummary('已登录 · Google AI Pro', false),
  { shortText: '已登录 · Google AI Pro', detailText: '已登录 · Google AI Pro', hasMore: false }
);

// 剩余 / 已用模式切换
assert.deepEqual(
  metricDisplay({ used: 13, limit: 100 }, 'warning', 'remaining'),
  { usedPct: 13, remainingPct: 87, fillPct: 87, pctText: '剩 87%', fillClass: 'fill' }
);
assert.deepEqual(
  metricDisplay({ used: 90, limit: 100 }, 'ok', 'used'),
  { usedPct: 90, remainingPct: 10, fillPct: 90, pctText: '用 90%', fillClass: 'fill high' }
);

console.log('PASS: google-quota feedId normalization, feed metadata, compact summaries, remaining/used modes, webhook validation, Schema v1/v2 metrics, bounds, status rows and badges');
