import { mountHost, send, setupSettings } from 'https://assets.widgets.local/runtime.js';

const widget = document.querySelector('.widget');
const tabsEl = document.getElementById('tabs');
const panelEl = document.getElementById('panel');
const statusEl = document.getElementById('statusBar');

let activeTab = 'time';
mountHost(widget);
setupSettings(widget, { background: { type: 'none' } });

async function copyText(text, label = '已复制') {
  try {
    await navigator.clipboard.writeText(text);
    statusEl.textContent = `${label}：${text.slice(0, 36)}`;
  } catch {
    statusEl.textContent = '复制失败，请手动选中复制';
  }
}

function bindInteractive(el) {
  el.addEventListener('focus', () => send('setInteractive', { enabled: true }));
  el.addEventListener('blur', () => send('setInteractive', { enabled: false }));
}

function renderTime() {
  const nowSec = Math.floor(Date.now() / 1000);
  panelEl.innerHTML = `
    <div class="kv"><span>当前秒级</span><code id="nowSec">${nowSec}</code><button class="btn sec" id="copyNow">复制</button></div>
    <input class="box-input" id="tsInput" placeholder="输入时间戳(秒/毫秒) 或 2026-12-04 12:00:00" />
    <div class="btn-row"><button class="btn" id="convBtn">转换</button><button class="btn sec" id="fillNow">填入当前</button></div>
    <div class="box-out" id="tsOut">输入任意时间戳或日期后点「转换」</div>`;
  const inp = panelEl.querySelector('#tsInput');
  const out = panelEl.querySelector('#tsOut');
  bindInteractive(inp);
  panelEl.querySelector('#copyNow').onclick = () => copyText(panelEl.querySelector('#nowSec').textContent, '已复制时间戳');
  panelEl.querySelector('#fillNow').onclick = () => { inp.value = String(Math.floor(Date.now() / 1000)); panelEl.querySelector('#convBtn').click(); };
  panelEl.querySelector('#convBtn').onclick = () => {
    const raw = inp.value.trim();
    if (!raw) return;
    if (/^\d{10,13}$/.test(raw)) {
      const ms = raw.length === 10 ? Number(raw) * 1000 : Number(raw);
      const d = new Date(ms);
      out.textContent = `本地：${d.toLocaleString('zh-CN', { hour12: false })}\nISO：${d.toISOString()}`;
    } else {
      const ms = Date.parse(raw.replace(' ', 'T'));
      if (!Number.isFinite(ms)) { out.textContent = '无法解析该日期格式'; return; }
      out.textContent = `秒级：${Math.floor(ms / 1000)}\n毫秒：${ms}`;
    }
  };
}

function renderUuid() {
  const gen = (compact) => {
    const id = crypto.randomUUID();
    return compact ? id.replaceAll('-', '') : id;
  };
  panelEl.innerHTML = `
    <div class="box-out" id="uuidOut">${gen(false)}</div>
    <div class="btn-row">
      <button class="btn" id="genStd">生成标准 UUID</button>
      <button class="btn sec" id="genCompact">无连字符</button>
      <button class="btn sec" id="copyUuid">复制</button>
    </div>`;
  const out = panelEl.querySelector('#uuidOut');
  panelEl.querySelector('#genStd').onclick = () => { out.textContent = gen(false); };
  panelEl.querySelector('#genCompact').onclick = () => { out.textContent = gen(true); };
  panelEl.querySelector('#copyUuid').onclick = () => copyText(out.textContent, '已复制 UUID');
}

function renderJson() {
  panelEl.innerHTML = `
    <textarea class="box-input" id="jsonIn" rows="3" placeholder="粘贴 JSON 字符串…"></textarea>
    <div class="btn-row">
      <button class="btn" id="fmtJson">格式化</button>
      <button class="btn sec" id="minJson">压缩</button>
      <button class="btn sec" id="copyJson">复制结果</button>
    </div>
    <div class="box-out" id="jsonOut">等待输入…</div>`;
  const inp = panelEl.querySelector('#jsonIn');
  const out = panelEl.querySelector('#jsonOut');
  bindInteractive(inp);
  panelEl.querySelector('#fmtJson').onclick = () => {
    try { out.textContent = JSON.stringify(JSON.parse(inp.value), null, 2); statusEl.textContent = 'JSON 校验通过'; }
    catch (e) { out.textContent = `语法错误：${e.message}`; statusEl.textContent = 'JSON 校验失败'; }
  };
  panelEl.querySelector('#minJson').onclick = () => {
    try { out.textContent = JSON.stringify(JSON.parse(inp.value)); statusEl.textContent = '已压缩'; }
    catch (e) { out.textContent = `语法错误：${e.message}`; }
  };
  panelEl.querySelector('#copyJson').onclick = () => copyText(out.textContent, '已复制 JSON');
}

function renderCodec() {
  panelEl.innerHTML = `
    <textarea class="box-input" id="codecIn" rows="2" placeholder="输入文本、URL 或 Base64…"></textarea>
    <div class="btn-row">
      <button class="btn" id="b64Enc">Base64 编码</button>
      <button class="btn sec" id="b64Dec">Base64 解码</button>
      <button class="btn sec" id="urlEnc">URL 编码</button>
      <button class="btn sec" id="urlDec">URL 解码</button>
    </div>
    <div class="box-out" id="codecOut"></div>`;
  const inp = panelEl.querySelector('#codecIn');
  const out = panelEl.querySelector('#codecOut');
  bindInteractive(inp);
  const toB64 = (s) => btoa(String.fromCharCode(...new TextEncoder().encode(s)));
  const fromB64 = (s) => new TextDecoder().decode(Uint8Array.from(atob(s.trim()), (c) => c.charCodeAt(0)));
  panelEl.querySelector('#b64Enc').onclick = () => { try { out.textContent = toB64(inp.value); } catch (e) { out.textContent = e.message; } };
  panelEl.querySelector('#b64Dec').onclick = () => { try { out.textContent = fromB64(inp.value); } catch (e) { out.textContent = 'Base64 无效'; } };
  panelEl.querySelector('#urlEnc').onclick = () => { out.textContent = encodeURIComponent(inp.value); };
  panelEl.querySelector('#urlDec').onclick = () => { try { out.textContent = decodeURIComponent(inp.value); } catch { out.textContent = 'URL 编码无效'; } };
  out.onclick = () => { if (out.textContent) copyText(out.textContent, '已复制结果'); };
}

function render() {
  if (activeTab === 'time') renderTime();
  else if (activeTab === 'uuid') renderUuid();
  else if (activeTab === 'json') renderJson();
  else renderCodec();
}

tabsEl.addEventListener('click', (e) => {
  const btn = e.target.closest('button[data-tab]');
  if (!btn) return;
  activeTab = btn.dataset.tab;
  for (const b of tabsEl.querySelectorAll('button')) b.classList.toggle('active', b === btn);
  render();
});

widget.dataset.ready = 'true';
render();
