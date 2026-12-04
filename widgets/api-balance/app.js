import { mountHost, setupSettings } from 'https://assets.widgets.local/runtime.js';

const widget = document.querySelector('.widget');
const listEl = document.getElementById('list');
const updatedEl = document.getElementById('updatedAt');
const statusEl = document.getElementById('statusBar');
const refreshBtn = document.getElementById('refreshBtn');

mountHost(widget);
let settings = setupSettings(
  widget,
  { background: { type: 'none' }, deepseekKey: '', openrouterKey: '', siliconflowKey: '' },
  `<label>DeepSeek API Key（仅存本机）<input type="password" name="deepseekKey" data-setting placeholder="sk-..." autocomplete="off"></label>
   <label>OpenRouter API Key（仅存本机）<input type="password" name="openrouterKey" data-setting placeholder="sk-or-..." autocomplete="off"></label>
   <label>硅基流动 API Key（仅存本机）<input type="password" name="siliconflowKey" data-setting placeholder="sk-..." autocomplete="off"></label>`,
  (saved) => { settings = saved; refresh(); },
  (fd) => ({
    deepseekKey: String(fd.get('deepseekKey') ?? '').trim(),
    openrouterKey: String(fd.get('openrouterKey') ?? '').trim(),
    siliconflowKey: String(fd.get('siliconflowKey') ?? '').trim()
  })
);

async function queryDeepSeek(key) {
  const res = await fetch('https://api.deepseek.com/user/balance', {
    headers: { Authorization: `Bearer ${key}`, Accept: 'application/json' },
    cache: 'no-store'
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const data = await res.json();
  const info = Array.isArray(data.balance_infos) ? data.balance_infos[0] : null;
  if (!info) return { name: 'DeepSeek', amount: '无数据', detail: '未返回余额字段' };
  const sym = info.currency === 'USD' ? '$' : '¥';
  return {
    name: 'DeepSeek',
    amount: `${sym}${Number(info.total_balance ?? 0).toFixed(2)}`,
    detail: `充值 ${sym}${info.topped_up_balance ?? 0} · 赠金 ${sym}${info.granted_balance ?? 0}`
  };
}

async function queryOpenRouter(key) {
  const res = await fetch('https://openrouter.ai/api/v1/credits', {
    headers: { Authorization: `Bearer ${key}` },
    cache: 'no-store'
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const data = (await res.json())?.data ?? {};
  const total = Number(data.total_credits ?? 0);
  const used = Number(data.total_usage ?? 0);
  const rem = Math.max(0, total - used);
  return {
    name: 'OpenRouter',
    amount: `$${rem.toFixed(2)}`,
    detail: `已用 $${used.toFixed(2)} / 总额 $${total.toFixed(2)}`
  };
}

async function querySiliconFlow(key) {
  const res = await fetch('https://api.siliconflow.cn/v1/user/info', {
    headers: { Authorization: `Bearer ${key}` },
    cache: 'no-store'
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const info = (await res.json())?.data ?? {};
  return {
    name: '硅基流动',
    amount: `¥${Number(info.totalBalance ?? info.balance ?? 0).toFixed(2)}`,
    detail: `可用 ¥${info.balance ?? 0} · 赠金 ¥${info.chargeBalance ?? 0}`
  };
}

function render(rows) {
  listEl.replaceChildren();
  if (!rows.length) {
    const empty = document.createElement('div');
    empty.className = 'empty';
    empty.textContent = '点右上角设置图标填入 DeepSeek / OpenRouter / 硅基流动只读 Key，即可查官方实时余额（仅存本机）';
    listEl.appendChild(empty);
    return;
  }
  for (const r of rows) {
    const row = document.createElement('div');
    row.className = 'row';
    const meta = document.createElement('div');
    meta.className = 'meta';
    const p = document.createElement('span');
    p.className = 'provider';
    p.textContent = r.name;
    const d = document.createElement('span');
    d.className = 'detail';
    d.textContent = r.detail;
    meta.append(p, d);
    const a = document.createElement('span');
    a.className = `amount${r.error ? ' err' : ''}`;
    a.textContent = r.amount;
    row.append(meta, a);
    listEl.appendChild(row);
  }
}

async function refresh() {
  const tasks = [];
  if (settings.deepseekKey) tasks.push(['DeepSeek', () => queryDeepSeek(settings.deepseekKey)]);
  if (settings.openrouterKey) tasks.push(['OpenRouter', () => queryOpenRouter(settings.openrouterKey)]);
  if (settings.siliconflowKey) tasks.push(['硅基流动', () => querySiliconFlow(settings.siliconflowKey)]);
  if (!tasks.length) {
    render([]);
    statusEl.textContent = '';
    return;
  }
  statusEl.textContent = '正在查询官方余额 API…';
  const rows = await Promise.all(tasks.map(async ([name, fn]) => {
    try { return await fn(); }
    catch (err) { return { name, amount: '查询失败', detail: err.message, error: true }; }
  }));
  render(rows);
  updatedEl.textContent = new Date().toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' });
  statusEl.textContent = '';
}

refreshBtn.addEventListener('click', refresh);
widget.dataset.ready = 'true';
refresh();
