import { $, send } from 'https://assets.widgets.local/utility.js';

function subscribe() {
  send('subscribeEgressIp', { enabled: !document.hidden });
}

function showScore(prefix, score) {
  const available = Number.isInteger(score) && score >= 0 && score <= 100;
  $(prefix + '-score').textContent = available ? String(score) : '暂无评分';
  $(prefix + '-label').hidden = !available;
  $(prefix + '-unit').hidden = !available;
}

function showClassification(prefix, result) {
  $(prefix + '-type').textContent = result?.networkType || '—';
  $(prefix + '-signals').textContent = result?.signals || '';
  $(prefix + '-status').textContent = result?.status || '';
}

window.chrome?.webview?.addEventListener('message', ({ data }) => {
  if (data.type !== 'egressIp' || !data.sample) return;
  const { ip, network, riskScore, status, ipQuery, proxyCheck, cloudflare, radar } = data.sample;
  $('public-ip').textContent = ip || '—';
  $('public-ip').classList.toggle('ipv6', Boolean(ip?.includes(':')));
  $('network').textContent = network || '—';
  showClassification('ipquery', ipQuery);
  showClassification('proxycheck', proxyCheck);
  showScore('risk', ipQuery ? ipQuery.riskScore : riskScore);
  showScore('proxycheck', proxyCheck?.riskScore);

  $('cf-ip').textContent = cloudflare?.ip || '—';
  $('cf-route').textContent = ip && cloudflare?.ip && cloudflare.ip !== ip ? '与 IPQuery 看到的出口不同' : '';
  $('cf-connection').textContent = [
    cloudflare?.country && '国家/地区 ' + cloudflare.country,
    cloudflare?.colo && '接入点 ' + cloudflare.colo,
    cloudflare?.warp && 'WARP ' + cloudflare.warp
  ].filter(Boolean).join(' · ');
  $('cf-status').textContent = cloudflare?.status || '';
  $('radar-asn').textContent = radar?.asn || '';
  const digits = /^(?:AS)?([0-9]{1,10})$/i.exec(radar?.asn || '')?.[1];
  $('radar-open').hidden = !(Number(digits) > 0 && Number(digits) <= 0xffffffff);
  $('radar-category').textContent = radar?.category || '—';
  $('radar-status').textContent = radar?.status || '';
  if ($('status').textContent !== status) $('status').textContent = status;
});

$('radar-open').addEventListener('click', () => send('openEgressRadar'));

// Leave the title available for moving the widget while its results need scrolling.
const content = $('card-content');
content.addEventListener('pointerdown', event => {
  if (content.scrollHeight > content.clientHeight) event.stopPropagation();
});

document.addEventListener('visibilitychange', subscribe);
window.addEventListener('pagehide', () => send('subscribeEgressIp', { enabled: false }));
subscribe();
