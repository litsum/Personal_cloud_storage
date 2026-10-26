const byId = id => document.getElementById(id);
const deviceId = globalThis.crypto?.randomUUID?.() ?? `web-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
let digest = null;
let refreshTimer = null;
let activeTab = 'text';

function status(message) { byId('status').textContent = message; }
function secureContextReady() {
  return Boolean(window.isSecureContext && globalThis.crypto?.subtle);
}
// 浏览器剪贴板 API 只在安全上下文可用；不可用时回退到旧式选中复制，仍失败则提示手动复制。
async function copyText(text) {
  if (globalThis.navigator?.clipboard?.writeText) {
    try { await navigator.clipboard.writeText(text); return true; }
    catch { /* 权限被拒或 API 不可用时继续尝试回退方案 */ }
  }
  try {
    const area = document.createElement('textarea');
    area.value = text;
    area.setAttribute('readonly', '');
    area.style.position = 'fixed';
    area.style.top = '-1000px';
    document.body.append(area);
    area.select();
    const copied = document.execCommand('copy');
    area.remove();
    return copied;
  } catch { return false; }
}
function headers(extra = {}) {
  return { 'X-Transfer-Key': digest, 'X-Device-Id': deviceId, ...extra };
}
function errorMessage(statusCode) {
  if (statusCode === 400) return '请求参数无效 (400)';
  if (statusCode === 401) return '访问凭据无效 (401)，请重新输入密钥';
  if (statusCode === 404) return '记录不存在或已被服务端清理 (404)';
  if (statusCode === 413) return '数据超过服务端上限 (413)';
  return `请求失败 (${statusCode})`;
}
async function request(path, options = {}) {
  const response = await fetch(path, { ...options, headers: headers(options.headers) });
  if (!response.ok) throw new Error(errorMessage(response.status));
  const body = await response.text();
  return body ? JSON.parse(body) : null;
}
function selectTab(tab) {
  activeTab = tab;
  const files = tab === 'file';
  byId('send-form').hidden = files;
  byId('file-form').hidden = !files;
  byId('list-title').textContent = files ? '传输文件' : '最近 10 条文本';
  for (const name of ['text', 'file']) {
    byId(`${name}-tab`).classList.toggle('active', name === tab);
    byId(`${name}-tab`).setAttribute('aria-selected', String(name === tab));
  }
  refresh().catch(error => status(error.message));
}
function entryDetails(item) {
  const content = document.createElement('div');
  const title = document.createElement(activeTab === 'text' ? 'pre' : 'div');
  title.className = activeTab === 'file' ? 'name' : '';
  title.textContent = activeTab === 'file' ? item.fileName : item.text ?? '';
  const detail = document.createElement('small');
  const size = activeTab === 'file' ? `${(item.size / 1024 / 1024).toFixed(2)} MB · ${item.transport} · ` : '';
  detail.textContent = `${size}${new Date(item.createdAt).toLocaleString()} · ${item.status}`;
  content.append(title, detail);
  return content;
}
async function refresh() {
  if (!digest) return;
  const items = await request('/api/items');
  const list = byId('items');
  list.replaceChildren();
  const visible = items.filter(value => value.kind === activeTab);
  for (const item of (activeTab === 'text' ? visible.slice(0, 10) : visible)) {
    const entry = document.createElement('div');
    entry.className = 'entry';
    const button = document.createElement('button');
    button.className = 'subtle';
    if (activeTab === 'text') {
      button.textContent = '复制文本';
      button.addEventListener('click', async () => {
        const copied = await copyText(item.text ?? '');
        status(copied ? '文本已复制到剪贴板' : '复制失败：浏览器未授权剪贴板访问，请手动选中文本复制');
      });
    } else {
      const direct = item.transport === '局域网直连';
      button.textContent = direct ? '仅客户端接收' : '下载';
      button.disabled = direct;
      if (!direct) button.addEventListener('click', () => download(item));
    }
    entry.append(entryDetails(item), button);
    list.append(entry);
  }
  if (!list.childElementCount) list.textContent = activeTab === 'file' ? '暂无文件' : '暂无文本';
}
async function download(item) {
  let target;
  try {
    if ('showSaveFilePicker' in window)
      target = await window.showSaveFilePicker({ suggestedName: item.fileName });
  } catch (error) {
    if (error.name === 'AbortError') return status('已取消下载');
    return status(error.name === 'SecurityError' ? '浏览器拒绝保存文件：请允许当前页面保存文件后重试' : error.message);
  }
  try {
    status(`正在接收 ${item.fileName}`);
    const response = await fetch(`/api/files/${item.id}`, { headers: headers() });
    if (!response.ok) throw new Error(`接收失败 (${response.status})`);
    if (target) {
      const writable = await target.createWritable();
      try { await response.body.pipeTo(writable); }
      catch (error) { await writable.abort().catch(() => {}); throw error; }
    } else {
      // 不支持文件选择器时退回 Blob 下载；大文件会整块占用浏览器内存。
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = item.fileName;
      document.body.append(link);
      link.click();
      link.remove();
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    }
    status(`已保存 ${item.fileName}`);
    try {
      await request(`/api/items/${item.id}/received`, { method: 'POST' });
      status(`已接收 ${item.fileName}`);
    } catch (error) {
      status(`文件已保存，但接收状态更新失败：${error.message}`);
    }
    await refresh();
  } catch (error) {
    if (error.name === 'AbortError') status('已取消下载');
    else status(error.message || '下载失败');
  }
}
function upload(file) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `/api/files?name=${encodeURIComponent(file.name)}`);
    for (const [name, value] of Object.entries(headers({ 'Content-Type': 'application/octet-stream' })))
      xhr.setRequestHeader(name, value);
    const progress = byId('upload-progress');
    progress.hidden = false;
    progress.value = 0;
    xhr.upload.onprogress = event => {
      if (!event.lengthComputable) return;
      const percent = Math.round(event.loaded / event.total * 100);
      progress.value = percent;
      byId('upload-state').textContent = `上传中 ${percent}%`;
    };
    xhr.onload = () => xhr.status >= 200 && xhr.status < 300
      ? resolve(JSON.parse(xhr.responseText))
      : reject(new Error(`上传失败 (${xhr.status})`));
    xhr.onerror = () => reject(new Error('上传失败：网络连接中断'));
    xhr.send(file);
  });
}
byId('connect').addEventListener('click', async () => {
  if (!secureContextReady()) return status('当前页面不是安全上下文（需要 HTTPS 或 localhost），浏览器不提供 Web Crypto，无法计算密钥摘要');
  const key = byId('key').value;
  if (!key) return status('请输入密钥');
  let bytes;
  try {
    bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(key));
  } catch (error) { return status(`无法计算密钥摘要：${error.message}`); }
  digest = Array.from(new Uint8Array(bytes), byte => byte.toString(16).padStart(2, '0')).join('').toUpperCase();
  try {
    await refresh();
    byId('key').value = '';
    byId('login').hidden = true;
    byId('workspace').hidden = false;
    status('已连接');
    clearInterval(refreshTimer);
    refreshTimer = setInterval(() => refresh().catch(error => status(error.message)), 10000);
  } catch (error) { digest = null; status(error.message); }
});
byId('logout').addEventListener('click', () => {
  clearInterval(refreshTimer);
  refreshTimer = null;
  digest = null;
  byId('items').replaceChildren();
  byId('workspace').hidden = true;
  byId('login').hidden = false;
  status('已退出');
});
byId('text-tab').addEventListener('click', () => selectTab('text'));
byId('file-tab').addEventListener('click', () => selectTab('file'));
byId('refresh').addEventListener('click', () => refresh().catch(error => status(error.message)));
byId('send-form').addEventListener('submit', async event => {
  event.preventDefault();
  const message = byId('message');
  if (!message.value) return;
  if (message.value.length > 1_000_000) return status('文本不能超过 1,000,000 个字符');
  try {
    await request('/api/text', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ text: message.value, sender: deviceId }) });
    message.value = '';
    await refresh();
    status('已发送');
  } catch (error) { status(error.message); }
});
byId('file-form').addEventListener('submit', async event => {
  event.preventDefault();
  const file = byId('file').files[0];
  if (!file) return status('请选择文件');
  if (file.size > 2147483648) return status('文件不能超过 2 GiB');
  const button = byId('upload');
  button.disabled = true;
  try {
    await upload(file);
    byId('file').value = '';
    byId('upload-state').textContent = '已传至服务器';
    await refresh();
    status('文件已传至服务器');
  } catch (error) {
    byId('upload-state').textContent = error.message;
    status(error.message);
  } finally { button.disabled = false; }
});
if (!secureContextReady()) {
  const hint = byId('secure-hint');
  hint.textContent = '当前页面不是安全上下文：浏览器不会提供 Web Crypto，无法计算密钥摘要，剪贴板 API 也可能不可用。请通过 HTTPS 打开网页（自签名证书需先在浏览器中接受例外）或使用 localhost，也可以改用桌面 / Android 客户端。';
  hint.hidden = false;
  byId('connect').disabled = true;
}
