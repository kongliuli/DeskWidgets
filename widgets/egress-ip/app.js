import { $, send } from 'https://assets.widgets.local/utility.js';

function subscribe() {
  send('subscribeEgressIp', { enabled: !document.hidden });
}

window.chrome?.webview?.addEventListener('message', ({ data }) => {
  if (data.type !== 'egressIp' || !data.sample) return;
  const { ip, network, riskScore, status } = data.sample;
  $('public-ip').textContent = ip || '—';
  $('public-ip').classList.toggle('ipv6', Boolean(ip?.includes(':')));
  $('network').textContent = network || '—';
  $('network').title = network || '';
  const hasScore = Number.isInteger(riskScore) && riskScore >= 0 && riskScore <= 100;
  $('risk-score').textContent = hasScore ? String(riskScore) : '暂无评分';
  $('risk-unit').hidden = !hasScore;
  if ($('status').textContent !== status) $('status').textContent = status;
});

document.addEventListener('visibilitychange', subscribe);
window.addEventListener('pagehide', () => send('subscribeEgressIp', { enabled: false }));
subscribe();
