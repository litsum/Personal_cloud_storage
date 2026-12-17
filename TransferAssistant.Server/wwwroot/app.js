'use strict';

const $ = id => document.getElementById(id);
const paths = {
  lock:'M6 10h12a2 2 0 012 2v8H4v-8a2 2 0 012-2ZM7 10V7a5 5 0 0110 0v3M12 14v2',
  eye:'M2 12Q12-4 22 12Q12 28 2 12ZM15 12a3 3 0 11-6 0 3 3 0 016 0',
  hide:'M3 3l18 18M9 5Q16 3 22 12l-3 4M6 6l-4 6q6 9 14 6',
  arrow:'M4 12h16m-6-6 6 6-6 6',
  drive:'M3 13l3-9h12l3 9M3 13h18v7H3ZM7 16.5h.1M11 16.5h.1',
  search:'M18 10.5a7.5 7.5 0 11-15 0 7.5 7.5 0 0115 0ZM16 16l5 5',
  cloud:'M7 19a5 5 0 01-1-10 7 7 0 0113.3 1A4.5 4.5 0 0118 19H7Zm2-6 2 2 4-4',
  refresh:'M20 5v5h-5m5 0a8 8 0 10-1 7',
  logout:'M10 4H4v16h6m-1-8h12m-5-5 5 5-5 5',
  upload:'M12 16V3m-5 5 5-5 5 5M4 15v5h16v-5',
  download:'M12 3v13m-5-5 5 5 5-5M4 16v5h16v-5',
  send:'M21 3 3 10l7 4 4 7 7-18Zm-11 11L21 3',
  sort:'M3 5h12M3 11h8M3 17h5m10-9v12l-4-4m4 4 4-4',
  chevron:'M6 9l6 6 6-6',
  list:'M8 5h13M8 12h13M8 19h13M3 5h.5M3 12h.5M3 19h.5',
  grid:'M3 3h7v7H3ZM14 3h7v7h-7ZM3 14h7v7H3ZM14 14h7v7h-7Z',
  x:'M6 6l12 12M18 6 6 18',
  all:'M3 7V4h7l2 3h9v13H3ZM3 10h18',
  folderPlus:'M2 5h8l2 3h10v12H2ZM12 11v6m-3-3h6',
  image:'M5 3h14a2 2 0 012 2v14a2 2 0 01-2 2H5a2 2 0 01-2-2V5a2 2 0 012-2ZM3 17l6-6 5 5 3-3 4 4M16 8a1 1 0 11-2 0 1 1 0 012 0',
  doc:'M5 3h10l4 4v14H5ZM14 3v5h5M9 12h6m-6 4h5',
  video:'M5 3h14a2 2 0 012 2v14a2 2 0 01-2 2H5a2 2 0 01-2-2V5a2 2 0 012-2ZM10 8l6 4-6 4Z',
  audio:'M9 17V6l11-3v12M9 17a3 3 0 11-6 0 3 3 0 016 0m11-2a3 3 0 11-6 0 3 3 0 016 0',
  other:'M12 2 3 7v10l9 5 9-5V7Zm0 20V12L3 7m9 5 9-5M7.5 4.5l9 5',
  text:'M5 4h14a2 2 0 012 2v10a2 2 0 01-2 2h-9l-5 4v-4a2 2 0 01-2-2V6a2 2 0 012-2ZM7 9h10M7 13h6',
  copy:'M9 9h12v12H9ZM15 6V3H3v12h3',
  edit:'M4 16 17 3l4 4-13 13-5 1 1-5ZM14 6l4 4',
  remove:'M3 6h18M9 6V3h6v3M5 6l1 15h12l1-15M10 10v7m4-7v7',
  retry:'M4 10a8 8 0 111 7M4 4v6h6'
};
function element(tag, cls = '', text = '') {
  const el = document.createElement(tag);
  if (cls) el.className = cls;
  if (text) el.textContent = text;
  return el;
}
function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg','svg');
  svg.setAttribute('viewBox','0 0 24 24');
  svg.setAttribute('aria-hidden','true');
  svg.innerHTML = '<path fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" d="' + paths[name] + '"/>';
  return svg;
}
document.querySelectorAll('[data-icon]').forEach(el => el.replaceWith(icon(el.dataset.icon)));
function action(name, label, handler) {
  const button = element('button', 'icon ' + name);
  button.title = label;
  button.setAttribute('aria-label', label);
  button.append(icon(name));
  button.onclick = handler;
  return button;
}

const categories = {all:'全部文件',image:'图片',doc:'文档',video:'视频',audio:'音频',other:'其他',text:'文本中转'};
const formats = {
  image:'png jpg jpeg webp gif avif bmp tif tiff svg heic ico',
  doc:'txt md csv rtf pdf doc docx xls xlsx ppt pptx odt ods odp pages numbers wps epub',
  video:'mp4 webm mov mkv avi m4v flv mpg wmv',
  audio:'mp3 wav ogg flac m4a aac opus wma'
};
const previewable = 'png jpg jpeg webp gif avif mp4 webm m4v mp3 wav ogg m4a'.split(' ');
function classify(item) {
  if (item.kind === 'text') return {...item, category:'text'};
  if (item.kind === 'folder') return {...item, category:'folder'};
  const ext = item.fileName.includes('.') ? item.fileName.split('.').pop().toLowerCase() : '';
  const category = Object.keys(formats).find(k => formats[k].split(' ').includes(ext)) || 'other';
  return {...item, ext, category, previewable:previewable.includes(ext)};
}
function bytes(n) {
  const units = ['B','KB','MB','GB','TB'];
  let index = 0;
  while (n >= 1024 && index < units.length-1) { n /= 1024; index++; }
  return Number(n.toFixed(2)) + ' ' + units[index];
}
function stamp(iso, short = false) {
  const d = new Date(iso);
  const pad = n => String(n).padStart(2,'0');
  const day = pad(d.getMonth()+1) + '-' + pad(d.getDate());
  if (short) return day;
  return d.getFullYear() + '-' + day + ' ' + pad(d.getHours()) + ':' + pad(d.getMinutes());
}
let toastTimer, refreshTimer, reconnectTimer, events, drive, version = 0, category = 'all', grid = false;
let token = null;
let folderId = null, visible = [], jobs = [];
const selected = new Set(), expanded = new Set(), fullTexts = new Map();
try { grid = localStorage.getItem('drive-view') === 'grid'; } catch {}
function toast(message) {
  clearTimeout(toastTimer);
  $('toast').textContent = message;
  $('toast').hidden = false;
  toastTimer = setTimeout(() => $('toast').hidden = true, 3200);
}
function failure(status, body) {
  if (status === 429) return '尝试次数过多，请稍后再试。';
  if (body?.error) return body.error;
  return ({401:'请重新登录。',404:'内容已被删除。',413:'内容超过上传限制。',507:'存储空间不足。'})[status] || '操作失败，请稍后重试。';
}
function apiHeaders() {
  const headers = {'X-Drive':'1'};
  if (token) headers.Authorization = 'Bearer ' + token;
  return headers;
}
async function request(path, method = 'GET', data) {
  const headers = apiHeaders();
  if (data) headers['Content-Type'] = 'application/json';
  let response;
  try {
    response = await fetch('/api/' + path, {method,headers,body:JSON.stringify(data)});
  } catch { throw new Error('无法连接服务器，请检查网络。'); }
  if (response.status === 204) return;
  const json = response.headers.get('Content-Type')?.includes('application/json');
  const body = json ? await response.json() : await response.text();
  if (!response.ok) {
    if (response.status === 401 && path !== 'login') signOut(drive ? '登录已过期，请重新登录。' : '');
    throw new Error(failure(response.status, body));
  }
  return body;
}
function signOut(message = '') {
  if (drive) history.replaceState(null,'');
  version++;
  token = null;
  events?.abort();
  events = null;
  drive = null;
  clearTimeout(refreshTimer);
  clearTimeout(reconnectTimer);
  thumbnails.disconnect();
  for (const job of jobs) job.xhr?.abort();
  jobs = [];
  $('queue').hidden = $('workspace').hidden = $('toast').hidden = $('drop').hidden = true;
  $('login').hidden = false;
  $('login-error').textContent = message;
  $('remember').checked = false;
  $('password').type = 'password';
  $('reveal').replaceChildren(icon('eye'));
  $('reveal').setAttribute('aria-label','显示密码');
  for (const id of ['message','query','password','new-name','picker']) $(id).value = '';
  for (const id of ['items','tasks','media','edit-message','preview-title','heading','destination','move-target']) $(id).replaceChildren();
  $('preview').close();
  $('edit').close();
  selected.clear();
  expanded.clear();
  fullTexts.clear();
  category = 'all';
  folderId = null;
  visible = [];
  $('sort').value = 'newest';
  $('characters').textContent = '';
  document.title = '枫屿网盘';
}
function sync(online) {
  $('sync').classList.toggle('offline', !online);
  $('sync').lastElementChild.textContent = online ? '已同步' : '连接中断';
}
async function subscribe() {
  const controller = events = new AbortController();
  try {
    const response = await fetch('/api/events', {headers:apiHeaders(),signal:controller.signal});
    if (controller.signal.aborted) return;
    if (response.status === 401) return signOut('登录已过期，请重新登录。');
    if (response.ok) {
      // Both ready and changed are invalidations. Coalesce bursts just like manual refreshes.
      const reader = response.body.getReader();
      while (!(await reader.read()).done) scheduleRefresh();
    }
  } catch {}
  if (controller.signal.aborted) return;
  sync(false);
  reconnectTimer = setTimeout(subscribe, 3000);
}
function scheduleRefresh() {
  clearTimeout(refreshTimer);
  refreshTimer = setTimeout(refresh, 160);
}
async function refresh() {
  const current = ++version;
  try {
    const data = await request('items');
    if (current !== version) return;
    if (!drive) restoreLocation();
    drive = {...data, items:data.items.map(classify), folders:new Map()};
    for (const item of drive.items) {
      if (item.kind === 'folder') drive.folders.set(item.id,item);
    }
    $('login').hidden = true;
    $('workspace').hidden = false;
    const ids = new Set(drive.items.map(i => i.id));
    for (const id of expanded) if (!ids.has(id)) expanded.delete(id);
    for (const id of fullTexts.keys()) if (!ids.has(id)) fullTexts.delete(id);
    render();
    sync(true);
    if (!events) subscribe();
  } catch (error) {
    if (current !== version) return;
    if (!drive) signOut(error.message);
    else { sync(false); toast(error.message); }
  }
}
$('login-form').onsubmit = async event => {
  event.preventDefault();
  $('enter').disabled = true;
  $('remember').disabled = true;
  $('login-error').textContent = '';
  try {
    const result = await request('login','POST',{password:$('password').value,remember:$('remember').checked});
    token = result?.token ?? null;
    $('password').value = '';
    $('password').type = 'password';
    await refresh();
  } catch (e) { $('login-error').textContent = e.message; $('password').select(); }
  finally { $('enter').disabled = $('remember').disabled = false; }
};
$('reveal').onclick = () => {
  const reveal = $('password').type === 'password';
  $('password').type = reveal ? 'text' : 'password';
  $('reveal').replaceChildren(icon(reveal ? 'hide' : 'eye'));
  $('reveal').setAttribute('aria-label',reveal ? '隐藏密码':'显示密码');
};
$('logout').onclick = async () => {
  try { await request('logout','POST'); signOut(); }
  catch (error) { if (drive) toast(error.message); }
};
$('refresh').onclick = refresh;
document.addEventListener('visibilitychange', () => { if (!document.hidden && drive) refresh(); });
window.addEventListener('pagehide', () => {
  if (!token) return;
  fetch('/api/logout', {method:'POST',headers:apiHeaders(),keepalive:true}).catch(() => {});
  signOut();
});
window.addEventListener('pageshow', event => { if (event.persisted) refresh(); });

function restoreLocation() {
  const state = history.state;
  category = Object.hasOwn(categories,state?.category) ? state.category : 'all';
  folderId = category === 'all' ? state?.folderId ?? null : null;
}
window.addEventListener('popstate', () => {
  if (!drive) return;
  restoreLocation();
  $('query').value = '';
  selected.clear();
  render();
});
function navigate(key, id = null) {
  if (category !== key || folderId !== id) history.pushState({category:key, folderId:id},'');
  category = key;
  folderId = id;
  $('query').value = '';
  selected.clear();
  render();
}
function folderTrail(id) {
  const trail = [];
  for (let folder = drive.folders.get(id); folder; folder = drive.folders.get(folder.parentId))
    trail.push(folder);
  trail.push({id:null,fileName:categories.all});
  return trail.reverse();
}
function showPath() {
  const heading = $('heading');
  heading.replaceChildren();
  if (folderId) {
    for (const folder of folderTrail(folderId)) {
      const current = folder.id === folderId;
      const part = element(current ? 'span' : 'button','',folder.fileName);
      if (current) part.setAttribute('aria-current','page');
      else part.onclick = () => navigate('all',folder.id);
      if (heading.childElementCount) heading.append(element('span','separator','\\'));
      heading.append(part);
    }
  } else heading.textContent = categories[category];
  $('destination').textContent = category === 'all' ? heading.textContent : categories.all;
  document.title = heading.textContent + ' · 枫屿网盘';
}
for (const [key, label] of Object.entries(categories)) {
  if (key === 'image') $('categories').append(element('div','nav-label','文件分类'));
  if (key === 'text') $('categories').append(element('div','nav-line'));
  const button = element('button','',label);
  button.dataset.category = key;
  if (key !== 'text') {
    const mobile = button.cloneNode(true);
    if (key === 'all') mobile.textContent = '全部';
    $('mobile-categories').append(mobile);
  } else {
    const counter = element('span');
    counter.id = 'text-count';
    button.append(counter);
  }
  button.prepend(icon(key));
  $('categories').append(button);
}
document.querySelectorAll('[data-category]').forEach(el => el.onclick = () => navigate(el.dataset.category));
$('query').oninput = () => { selected.clear(); render(); };
$('sort').onchange = render;
for (const mode of ['list','grid']) $(mode + '-mode').onclick = () => {
  grid = mode === 'grid';
  try { localStorage.setItem('drive-view',mode); } catch {}
  render();
};
function render() {
  if (!drive) return;
  if (folderId && !drive.folders.has(folderId)) {
    folderId = null;
    history.replaceState({category,folderId},'');
    $('query').value = '';
    selected.clear();
    toast('当前文件夹已删除，已返回全部文件。');
  }
  const text = category === 'text';
  const query = $('query').value.toLocaleLowerCase();
  const sort = $('sort').value;
  visible = drive.items.filter(item =>
    (category === 'all' ? item.kind !== 'text' && (item.parentId ?? null) === folderId : item.category === category) &&
    (item.fileName ?? item.text).toLocaleLowerCase().includes(query));
  if (sort === 'oldest') visible.reverse();
  if (sort === 'name') visible.sort((a,b) => (a.fileName ?? a.text).localeCompare(b.fileName ?? b.text,'zh-CN',{numeric:true}));
  if (sort === 'size') visible.sort((a,b) => b.size - a.size);
  if (category === 'all') visible.sort((a,b) => Number(b.kind === 'folder') - Number(a.kind === 'folder'));
  const ids = new Set(visible.map(i => i.id));
  for (const id of selected) if (!ids.has(id)) selected.delete(id);
  document.querySelectorAll('[data-category]').forEach(el => {
    const active = el.parentElement.id === 'mobile-tabs' ? el.dataset.category === (text?'text':'all') : el.dataset.category === category;
    el.classList.toggle('current',active);
    el.setAttribute('aria-current',active?'page':'false');
  });
  const textCount = drive.items.filter(i => i.kind === 'text').length;
  $('text-count').textContent = textCount;
  $('text-count').hidden = !textCount;
  showPath();
  $('count').textContent = visible.length + (text?' 条':' 项');
  $('query').placeholder = text ? '搜索文本摘要' : category === 'all' ? '搜索当前目录中的文件和文件夹' : '搜索文件名';
  $('new-folder').hidden = category !== 'all';
  $('file-actions').hidden = $('mobile-categories').hidden = $('view-modes').hidden = text;
  $('composer').hidden = !text;
  $('toolbar').hidden = !visible.length;
  $('list-header').hidden = grid || text || !visible.length;
  $('list-mode').classList.toggle('current',!grid);
  $('grid-mode').classList.toggle('current',grid);
  $('usage').value = drive.usedBytes / drive.quotaBytes;
  $('percent').textContent = Math.floor(100 * $('usage').value) + '%';
  $('capacity').textContent = bytes(drive.usedBytes) + ' / ' + bytes(drive.quotaBytes);
  $('footnote').textContent = text ? '' : '已用 ' + $('capacity').textContent + '　·　单个文件上限 ' + bytes(drive.maxFileBytes);
  $('empty').hidden = visible.length > 0;
  $('empty').classList.toggle('text-empty',text);
  if (!visible.length) {
    $('empty').querySelector('h2').textContent = query ? '没有匹配的内容' : text ? '还没有中转文本' : '这里还没有文件';
    $('empty').querySelector('p').textContent = query ? '换个关键词试试' : text ? '发送后，其他已登录的设备就能查看和复制。' :
      matchMedia('(pointer: coarse)').matches ? '从设备中选择文件，支持一次上传多个。' : '拖放文件到此处，或从设备中选择文件';
    $('empty-action').textContent = query ? '清空搜索' : '选择文件';
    $('empty-action').hidden = text && !query;
    $('empty-action').onclick = () => query ? navigate(category,folderId) : $('picker').click();
  }
  $('items').classList.toggle('grid',grid && !text);
  thumbnails.disconnect();
  $('items').replaceChildren(...visible.map(item => text ? textRow(item) : fileRow(item)));
  updateSelection();
  document.querySelectorAll('.text-card pre').forEach(pre => {
    if (!pre.dataset.long && !pre.classList.contains('expanded'))
      pre.nextElementSibling.hidden = pre.scrollHeight <= pre.clientHeight+1;
  });
}
function updateSelection() {
  $('select-all').checked = selected.size > 0 && selected.size === visible.length;
  $('select-all').indeterminate = selected.size > 0 && selected.size < visible.length;
  $('batch').hidden = !selected.size;
  $('batch-move').hidden = category === 'text';
  $('batch-delete').textContent = '删除 (' + selected.size + ')';
}
function checkbox(item,row) {
  const box = element('input');
  box.type = 'checkbox';
  box.setAttribute('aria-label','选择' + (item.fileName || '文本'));
  box.checked = selected.has(item.id);
  row.classList.toggle('selected',box.checked);
  box.onchange = () => {
    if (box.checked) selected.add(item.id); else selected.delete(item.id);
    row.classList.toggle('selected',box.checked);
    updateSelection();
  };
  return box;
}
$('select-all').onchange = () => {
  for (const item of visible) {
    if ($('select-all').checked) selected.add(item.id);
    else selected.delete(item.id);
  }
  render();
};
$('batch-delete').onclick = () => edit(visible.filter(i => selected.has(i.id)));
$('batch-move').onclick = () => edit(visible.filter(i => selected.has(i.id)),'move');
function fileArt(item) {
  if (item.kind === 'folder') return element('span','file-art folder');
  let cls = item.category;
  if (['zip','rar','gz','7z','tar'].includes(item.ext)) cls = 'zip';
  if (['xls','xlsx','csv'].includes(item.ext)) cls = 'sheet';
  if (['ppt','pptx'].includes(item.ext)) cls = 'slides';
  if (item.ext === 'pdf') cls = 'pdf';
  const art = element('div','file-art ' + cls);
  if (['image','audio','video','other'].includes(cls)) art.append(icon(cls));
  else art.append(element('b','',item.ext.toUpperCase().slice(0,4)));
  return art;
}
async function fileUrl(id, preview = false) {
  const path = 'files/' + id;
  if (!token) return '/api/' + path + (preview ? '/preview' : '');
  return (await request(path + '/ticket?preview=' + preview,'POST')).url;
}
function bindDownload(link,item) {
  link.href = '/api/files/' + item.id;
  link.download = item.fileName;
  link.onclick = token ? async event => {
    event.preventDefault();
    try {
      const download = element('a');
      download.href = await fileUrl(item.id);
      download.download = item.fileName;
      if (drive) download.click();
    } catch (error) { if (drive) toast(error.message); }
  } : null;
}
// Request short-lived preview links only as thumbnails enter the viewport.
const thumbnails = new IntersectionObserver(entries => {
  for (const {target:img,isIntersecting} of entries) {
    if (!isIntersecting || !img.isConnected) continue;
    thumbnails.unobserve(img);
    fileUrl(img.dataset.id,true).then(url => { if (img.isConnected) img.src = url; }).catch(img.onerror);
  }
});
function fileRow(item) {
  const folder = item.kind === 'folder';
  const row = element('article',grid ? 'file-card':'file-row');
  const main = element(folder ? 'button':'div','file-main');
  if (folder) main.onclick = () => navigate('all',item.id);
  const label = element('span','file-label');
  const title = element(item.previewable ? 'button':'span','file-name',item.fileName);
  title.title = item.fileName;
  if (item.previewable) title.onclick = () => preview(item);
  label.append(title,element('small','',(folder ? '文件夹' : bytes(item.size)) + ' · ' + stamp(item.createdAt,true)));
  if (grid && item.category === 'image' && item.previewable && item.size < 8*1024*1024) {
    const img = element('img','thumb');
    img.alt = item.fileName;
    img.loading = 'lazy';
    img.dataset.id = item.id;
    img.onerror = () => img.replaceWith(fileArt(item));
    img.onclick = () => preview(item);
    main.append(img);
    thumbnails.observe(img);
  } else main.append(fileArt(item));
  main.append(label);
  const actions = element('div','actions');
  if (!folder) {
    const link = element('a','icon');
    bindDownload(link,item);
    link.title = '下载';
    link.setAttribute('aria-label','下载');
    link.append(icon('download'));
    actions.append(link);
  }
  actions.append(action('edit','重命名',() => edit([item],'rename')),action('remove','删除',() => edit([item])));
  row.append(checkbox(item,row),main);
  if (!grid) row.append(element('small','',folder ? '—' : bytes(item.size)),element('small','',stamp(item.createdAt)));
  row.append(actions);
  return row;
}
async function preview(item) {
  const media = element({image:'img',audio:'audio',video:'video'}[item.category]);
  media.controls = true;
  media.alt = item.fileName;
  media.onerror = () => media.replaceWith(element('p','','无法预览此文件，请下载后查看。'));
  $('preview-title').textContent = item.fileName;
  bindDownload($('preview-download'),item);
  $('media').replaceChildren(media);
  $('preview').showModal();
  try {
    const url = await fileUrl(item.id,true);
    if (media.isConnected) media.src = url;
  } catch { media.onerror(); }
}
$('close-preview').onclick = () => $('preview').close();
$('preview').onclose = () => $('media').replaceChildren();
$('preview').onclick = e => { if (e.target === $('preview')) $('preview').close(); };

function moveOptions(items) {
  const sources = new Set(items.map(item => item.parentId ?? null));
  const options = [];
  for (const id of [null,...drive.folders.keys()]) {
    if (sources.size === 1 && sources.has(id)) continue;
    const trail = folderTrail(id);
    if (trail.some(folder => selected.has(folder.id))) continue;
    options.push(new Option(trail.map(folder => folder.fileName).join('\\'),id ?? ''));
  }
  return options.sort((a,b) => a.text.localeCompare(b.text,'zh-CN',{numeric:true}));
}
function edit(items, mode = 'delete') {
  const create = mode === 'create', deleting = mode === 'delete', moving = mode === 'move';
  const parentId = folderId;
  const first = items[0];
  const folder = create || first?.kind === 'folder';
  const kind = folder ? '文件夹' : '文件';
  if (moving) {
    const options = moveOptions(items);
    if (!options.length) return toast('没有可用的目标目录，请先新建文件夹。');
    $('move-target').replaceChildren(...options);
    $('edit-title').textContent = '移动到';
    $('edit-message').textContent = '为所选的 ' + items.length + ' 项内容选择目标目录';
  } else if (deleting) {
    const folders = new Set(items.filter(item => item.kind === 'folder').map(item => item.id));
    if (drive.items.some(item => folders.has(item.parentId)))
      return toast('所选文件夹非空，请先清空文件夹。');
    const subject = items.length > 1 ? '这 ' + items.length + ' 项内容' : first.kind === 'text' ? '这条文本' : '“' + first.fileName + '”';
    $('edit-title').textContent = '确认删除';
    $('edit-message').textContent = '确定要删除' + subject + '吗？删除后无法恢复。';
  } else {
    $('edit-title').textContent = create ? '新建文件夹' : '重命名' + kind;
    $('edit-message').textContent = create ? '输入文件夹名称' : '输入新的' + kind + '名';
  }
  $('move-target').hidden = $('move-target').disabled = !moving;
  $('new-name').hidden = $('new-name').disabled = deleting || moving;
  $('new-name').value = first?.fileName || '';
  $('new-name').setAttribute('aria-label',folder ? '文件夹名称' : '新文件名');
  $('confirm').textContent = {delete:'删除',create:'创建',rename:'保存',move:'移动'}[mode];
  $('confirm').classList.toggle('danger',deleting);
  $('edit').showModal();
  if (deleting) $('cancel').focus();
  else if (moving) $('move-target').focus();
  else $('new-name').select();
  $('edit-form').onsubmit = async e => {
    e.preventDefault();
    $('confirm').disabled = true;
    try {
      const name = $('new-name').value;
      if (moving) {
        await request('items/move','POST',{ids:items.map(item => item.id),parentId:$('move-target').value || null});
        selected.clear();
        toast('已移动 ' + items.length + ' 项');
      } else if (create) {
        await request('folders','POST',{name,parentId});
        $('query').value = '';
        toast('文件夹已创建');
      } else if (!deleting) {
        await request((folder ? 'folders/' : 'files/') + first.id,'PATCH',{name});
        toast(kind + '已重命名');
      } else {
        for (const item of items) await request('items/' + item.id,'DELETE');
        toast('已删除 ' + items.length + ' 项');
      }
      $('edit').close();
    } catch (error) {
      if (!deleting) $('edit-message').textContent = error.message;
      else { $('edit').close(); if (drive) toast('删除未全部完成，' + error.message); }
    } finally {
      $('confirm').disabled = false;
      if (drive) refresh();
    }
  };
}
$('new-folder').onclick = () => edit([],'create');
$('cancel').onclick = () => $('edit').close();
$('edit').onclose = () => { $('edit-form').onsubmit = null; };

async function completeText(item) {
  if (!item.truncated) return item.text;
  if (!fullTexts.has(item.id)) {
    const value = await request('text/' + item.id);
    if (!drive) throw new Error('已退出登录。');
    fullTexts.set(item.id,value);
  }
  return fullTexts.get(item.id);
}
async function copyText(text) {
  try { await navigator.clipboard.writeText(text); return true; } catch {}
  const field = element('textarea','clipboard');
  field.value = text;
  document.body.append(field);
  field.select();
  try { return document.execCommand('copy'); }
  catch { return false; }
  finally { field.remove(); }
}
function textRow(item) {
  const row = element('article','text-card');
  const info = element('div','text-info');
  const content = element('pre','',fullTexts.get(item.id) ?? item.text);
  if (item.truncated) content.dataset.long = 'true';
  const toggle = element('button','expand');
  function show(open) {
    content.classList.toggle('expanded',open);
    toggle.setAttribute('aria-expanded',String(open));
    toggle.textContent = open ? '收起' : '展开全文';
    if (open) expanded.add(item.id); else expanded.delete(item.id);
  }
  show(expanded.has(item.id));
  toggle.onclick = async () => {
    try {
      content.textContent = await completeText(item);
      show(!expanded.has(item.id));
    } catch (error) { toast(error.message); }
  };
  const copy = element('button','copy','复制');
  copy.prepend(icon('copy'));
  copy.onclick = async () => {
    try {
      const text = await completeText(item);
      if (await copyText(text)) toast('文本已复制');
      else {
        content.textContent = text;
        show(true);
        window.getSelection().selectAllChildren(content);
        toast('浏览器未授权复制，请手动复制选中的文本。');
      }
    } catch (error) { toast(error.message); }
  };
  info.append(checkbox(item,row),stamp(item.createdAt),copy,action('remove','删除',() => edit([item])));
  row.append(info,content,toggle);
  return row;
}
$('message').oninput = () => {
  $('characters').textContent = $('message').value.length ? $('message').value.length.toLocaleString() + ' 字符' : '';
};
$('message').onkeydown = e => {
  if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !e.isComposing) {
    e.preventDefault();
    if (!$('send').disabled) $('composer').requestSubmit();
  }
};
$('composer').onsubmit = async e => {
  e.preventDefault();
  const text = $('message').value;
  if (!text.length || text.length > 1000000) return toast('请发送 1～1,000,000 个字符。');
  $('send').disabled = true;
  try {
    await request('text','POST',{text});
    if (!drive) return;
    if ($('message').value === text) $('message').value = '';
    $('message').oninput();
    $('query').value = '';
    toast('文本已发送');
    await refresh();
  } catch (error) { toast(error.message); }
  finally { $('send').disabled = false; }
};

// Keep the upload queue independent of list refreshes and stream File objects directly.
function updateQueue() {
  const active = jobs.filter(j => j.state === 'uploading' || j.state === 'waiting').length;
  const failed = jobs.filter(j => j.state === 'failed').length;
  $('queue').hidden = !jobs.length;
  $('clear').hidden = active > 0;
  $('queue-title').textContent = active ? '正在上传 · 剩余 ' + active + ' 项' :
    failed ? failed + ' 项上传失败' : '上传完成 · ' + jobs.length + ' 项';
}
function pump() {
  updateQueue();
  const running = jobs.filter(j => j.state === 'uploading').length;
  for (const job of jobs.filter(j => j.state === 'waiting').slice(0,2-running)) sendFile(job);
}
function sendFile(job) {
  const {file, bar, status, row} = job;
  const xhr = job.xhr = new XMLHttpRequest();
  job.state = 'uploading';
  row.classList.remove('failed');
  bar.value = 0;
  status.textContent = '准备上传…';
  job.cancel.title = '取消上传';
  job.cancel.setAttribute('aria-label',job.cancel.title);
  const query = new URLSearchParams({name:file.name});
  if (job.parentId) query.set('parentId',job.parentId);
  xhr.open('POST','/api/files?' + query);
  for (const [name,value] of Object.entries(apiHeaders())) xhr.setRequestHeader(name,value);
  xhr.responseType = 'json';
  xhr.upload.onprogress = e => {
    bar.value = e.loaded;
    status.textContent = e.loaded === file.size ? '正在保存…' : bytes(e.loaded) + ' / ' + bytes(file.size) +
      ' · ' + Math.floor(e.loaded/file.size*100) + '%';
  };
  function done(error) {
    if (!jobs.includes(job)) return;
    job.xhr = null;
    job.state = error ? 'failed' : 'complete';
    status.textContent = error || '上传成功 · ' + bytes(file.size);
    if (error) {
      row.classList.add('failed');
      const retry = action('retry','重试',() => {
        retry.remove();
        job.state = 'waiting';
        status.textContent = '等待上传';
        pump();
      });
      row.insertBefore(retry,job.cancel);
    } else {
      bar.value = bar.max;
      job.file = null;
      scheduleRefresh();
    }
    job.cancel.title = '移除记录';
    job.cancel.setAttribute('aria-label',job.cancel.title);
    pump();
  }
  xhr.onload = () => {
    if (xhr.status === 401) return signOut('登录已过期，请重新登录。');
    if (!jobs.includes(job)) return;
    done(xhr.status >= 200 && xhr.status < 300 ? '' : failure(xhr.status,xhr.response));
  };
  xhr.onerror = () => done('上传中断，请检查网络后重试。');
  xhr.send(file);
}
function enqueue(files) {
  if (!drive || !files.length) return;
  if (category !== 'all' || $('query').value) navigate('all',folderId);
  $('tasks').hidden = false;
  let skipped = 0;
  for (const file of files) {
    if (file.size > drive.maxFileBytes) { skipped++; continue; }
    const row = element('div','task');
    const info = element('div');
    const bar = element('progress');
    bar.max = file.size || 1;
    bar.value = 0;
    const status = element('small','','等待上传');
    const job = {row, file, bar, status, parentId:folderId, state:'waiting'};
    job.cancel = action('x','取消上传',() => {
      jobs = jobs.filter(j => j !== job);
      job.xhr?.abort();
      row.remove();
      pump();
    });
    info.append(element('span','',file.name),bar,status);
    row.append(info,job.cancel);
    $('tasks').append(row);
    jobs.push(job);
  }
  if (skipped) toast(skipped + ' 个文件超过 ' + bytes(drive.maxFileBytes) + ' 上限，已跳过。');
  pump();
}
$('clear').onclick = () => { jobs = []; $('tasks').replaceChildren(); updateQueue(); };
$('fold').onclick = () => { $('tasks').hidden = !$('tasks').hidden; };
$('upload').onclick = () => $('picker').click();
$('picker').onchange = () => { enqueue($('picker').files); $('picker').value = ''; };
document.addEventListener('dragover', e => {
  if (!e.dataTransfer.types.includes('Files')) return;
  e.preventDefault();
  if (drive) $('drop').hidden = false;
});
document.addEventListener('dragleave', e => { if (!e.relatedTarget) $('drop').hidden = true; });
document.addEventListener('drop', e => {
  e.preventDefault();
  $('drop').hidden = true;
  if (drive && !document.querySelector('dialog[open]')) enqueue(e.dataTransfer.files);
});
refresh();
