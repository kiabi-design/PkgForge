'use strict';
const $ = (s, r = document) => r.querySelector(s);
const store = {
  get(k, d) { try { const v = localStorage.getItem(k); return v === null ? d : JSON.parse(v); } catch { return d; } },
  set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch {} }
};
const S = {
  lang: store.get('lang', (navigator.language || '').startsWith('ru') ? 'ru' : 'en'),
  theme: store.get('theme', 'dark'),
  tab: 'open', pkg: null, info: null, list: null, cwd: '', sel: new Set(),
  project: store.get('project', ''), status: null,
  outDir: store.get('outDir', ''), extractDir: '', verifyPath: '', verifyResult: null,
  host: { platform: 'web', permission: true }, roots: [], built: null
};
const t = (k, ...a) => (I18N[S.lang][k] ?? k).replace(/\{(\d)\}/g, (_, i) => a[i]);
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const size = n => { const u = ['B','KB','MB','GB','TB']; let i = 0; while (n >= 1024 && i < 4) { n /= 1024; i++; } return (i ? n.toFixed(1) : n) + ' ' + u[i]; };
const join = (a, b) => a.replace(/\/+$/, '') + '/' + b;

/* ---------- bridge ---------- */
let seq = 0; const pending = new Map();
function post(msg) {
  if (window.webkit?.messageHandlers?.forge) window.webkit.messageHandlers.forge.postMessage(msg);
  else if (window.ForgeAndroid || /Android/.test(navigator.userAgent) && location.protocol === 'file:') prompt('forge:' + msg);
  else fetch('/api', { method: 'POST', body: msg });
}
function call(method, args = {}) {
  return new Promise((resolve, reject) => {
    const id = ++seq; pending.set(id, { resolve, reject });
    post(JSON.stringify({ id, method, args }));
  });
}
window.onForge = m => {
  if (m.event === 'progress') return showProgress(m);
  if (m.event === 'resume') return boot(false);
  const p = pending.get(m.id); if (!p) return;
  pending.delete(m.id);
  m.ok ? p.resolve(m.result) : p.reject(m);
};
if (location.protocol.startsWith('http')) new EventSource('/events').onmessage = e => window.onForge(JSON.parse(e.data));

function toast(text, bad) {
  const el = $('#toast'); el.textContent = text; el.className = bad ? 'bad' : ''; el.hidden = false;
  clearTimeout(toast.t); toast.t = setTimeout(() => el.hidden = true, bad ? 7000 : 3500);
}
function fail(e) {
  if (!e.code) { console.error(e); return toast(String(e), true); }
  let text = t(e.code);
  if (e.code === 'NO_SPACE' && e.detail) { const [need, free] = e.detail.split('|').map(Number); text += ` (${size(need)} / ${size(free)})`; }
  else if (['ERROR','WRITE','SFO_NUMBER','SFO_TOO_LONG','BAD_CONTENT_ID'].includes(e.code) && e.detail) text += ': ' + e.detail;
  toast(text, e.code !== 'CANCELLED');
}

/* ---------- long jobs ---------- */
let jobStart = 0, jobStage = '';
async function job(method, args) {
  const el = $('#job');
  el.innerHTML = `<div class="panel"><h2 id="jStage">${t('st_')}</h2><div class="big" id="jPct">0%</div><div class="bar"><i id="jBar"></i></div>
    <p class="dim" id="jInfo"></p><p class="dim" id="jFile" style="word-break:break-all"></p><p class="note">${t('keepOpen')}</p>
    <button class="btn ghost" id="jCancel">${t('cancel')}</button></div>`;
  el.hidden = false; jobStage = '';
  $('#jCancel').onclick = () => call('job.cancel');
  try { return await call(method, args); }
  finally { el.hidden = true; }
}
function showProgress(m) {
  if ($('#job').hidden) return;
  if (m.stage !== jobStage) { jobStage = m.stage; jobStart = Date.now(); }
  const pct = m.total ? Math.min(100, m.done * 100 / m.total) : 0;
  $('#jStage').textContent = t('st_' + m.stage);
  $('#jPct').textContent = Math.floor(pct) + '%';
  $('#jBar').style.width = pct + '%';
  const secs = (Date.now() - jobStart) / 1000;
  let info = '';
  if (secs > 2 && m.done > 0) {
    const left = Math.round(secs * (m.total - m.done) / m.done);
    info = `${Math.floor(left / 60)}:${String(left % 60).padStart(2, '0')} ${t('left')}`;
    if (!['sign','encrypt'].includes(m.stage)) info = `${size(m.done)} / ${size(m.total)} · ${size(Math.round(m.done / secs))}/s · ` + info;
  }
  $('#jInfo').textContent = info;
  $('#jFile').textContent = m.file || '';
}

/* ---------- file picker ---------- */
function picker(mode) {               // mode: 'pkg' | 'dir'
  return new Promise(done => {
    const el = $('#sheet'); let path = null;
    const close = v => { el.hidden = true; done(v); };
    async function draw() {
      let items = [];
      if (path === null) {
        S.roots = await call('host.roots').catch(() => []);
        items = S.roots.map(r => ({ name: r.name, path: r.path, dir: true }));
      } else {
        try { items = await call('fs.list', { path }); }
        catch (e) { fail(e); path = null; return draw(); }
        if (mode === 'dir') items = items.filter(i => i.dir);
        else items = items.filter(i => i.dir || /\.pkg$/i.test(i.name));
      }
      el.innerHTML = `<div class="panel"><h2>${mode === 'pkg' ? t('choosePkg') : t('chooseFolder')}</h2>
        <div class="crumbs">${path === null ? t('places') : `<a id="up">← </a>${esc(path)}`}</div>
        <div class="list">${items.map((i, n) => `<div class="item" data-n="${n}"><span class="ico">${i.dir ? '▸' : '◆'}</span><span class="nm">${esc(i.name)}</span><small>${i.dir ? '' : size(i.size)}</small></div>`).join('') || `<div class="item dim">${t('empty')}</div>`}</div>
        ${path === null && S.host.platform === 'ios' ? `<button class="btn alt" id="sys">${t('addFolder')}</button>` : ''}
        ${mode === 'dir' && path !== null ? `<div class="row"><button class="btn ghost" id="mk">${t('newFolder')}</button><button class="btn" id="use">${t('useFolder')}</button></div><div id="mkBox"></div>` : ''}
        <button class="btn ghost" id="x">${t('close')}</button></div>`;
      el.querySelectorAll('[data-n]').forEach(d => d.onclick = () => { const i = items[d.dataset.n]; if (i.dir) { path = i.path; draw(); } else close(i.path); });
      $('#x', el).onclick = () => close(null);
      if ($('#up', el)) $('#up', el).onclick = () => {
        path = S.roots.some(r => r.path === path) ? null : path.replace(/\/[^/]*\/?$/, '') || null; draw();
      };
      if ($('#use', el)) $('#use', el).onclick = () => close(path);
      if ($('#sys', el)) $('#sys', el).onclick = async () => { await call('host.pickFolder').catch(fail); draw(); };
      if ($('#mk', el)) $('#mk', el).onclick = () => {
        $('#mkBox', el).innerHTML = `<label class="f">${t('folderName')}</label><input type="text" id="mkName"><button class="btn alt" id="mkGo">${t('create')}</button>`;
        $('#mkGo', el).onclick = async () => {
          const name = $('#mkName', el).value.trim(); if (!name) return;
          try { path = await call('fs.mkdir', { path, name }); draw(); } catch (e) { fail(e); }
        };
      };
    }
    el.hidden = false; draw();
  });
}
const pathBox = (id, value) => `<div class="path"><div class="${value ? '' : 'dim'}">${esc(value || '—')}</div><button id="${id}">${t('change')}</button></div>`;
function defaultOut(sub) { const r = S.roots[0]?.path; return r ? join(r, 'PKGForge' + (sub ? '/' + sub : '')) : ''; }

/* ---------- views ---------- */
const views = {
  open() {
    const i = S.info;
    let html = `<div class="card"><h2>${t('openTitle')}</h2><p class="dim">${t('openHint')}</p>
      <label class="f">${t('passcode')}</label><input type="text" id="pass" maxlength="32" autocomplete="off" autocapitalize="off" value="${esc(S.passcode || '')}">
      <button class="btn" id="choose">${t('choosePkg')}</button></div>`;
    if (i) {
      const s = i.sfo;
      html += `<div class="card"><div class="game">${i.icon ? `<img src="${i.icon}" alt="">` : '<div class="noimg"></div>'}<div><b>${esc(s.TITLE || i.contentId)}</b>
        <span class="dim">${esc(i.contentId)}</span><div class="tags"><span class="tag">${t(i.type)}</span>${s.APP_VER ? `<span class="tag">v${esc(s.APP_VER)}</span>` : ''}<span class="tag">${size(i.size)}</span><span class="tag">${i.files} ${t('files')}</span></div></div></div>
        ${i.passcodeOk ? '' : `<p class="note">${t('noPasscode')}</p>`}</div>`;
      if (S.list) html += browser() + `<div class="card"><label class="f">${t('extractTo')}</label>${pathBox('exDir', S.extractDir)}
        <button class="btn" id="exSel" ${S.sel.size ? '' : 'disabled'}>${t('extractSel')} (${S.sel.size})</button><button class="btn alt" id="exAll">${t('extractAll')} · ${size(i.dataSize)}</button></div>`;
    }
    return html;
  },
  project() {
    const s = S.status;
    let html = `<div class="card"><h2>${t('projTitle')}</h2><p class="dim" style="margin-bottom:8px">${t('projHint')}</p>${pathBox('prDir', S.project)}
      ${S.project ? `<button class="btn alt" id="refresh">${t('refresh')}</button>` : ''}</div>`;
    if (!s) return html;
    const rows = s.managed ? [...s.modified.map(p => ['mod', p]), ...s.added.map(p => ['add', p]), ...s.removed.map(p => ['del', p])] : [];
    html += `<div class="card"><h2>${t('status')}</h2>${s.managed
      ? `<p class="dim">${t('fromPkg', s.extracted, s.total)}</p>${s.sourceExists ? '' : `<p class="note">${t('srcMissing')}</p>`}
         ${rows.length ? `<div class="list" style="margin-top:8px">${rows.slice(0, 500).map(([k, p]) => `<div class="item"><span class="nm"><span class="badge ${k}">${t(k)}</span>${esc(p)}</span></div>`).join('')}</div>` : `<p style="margin-top:8px">${t('noChanges')}</p>`}`
      : `<p class="note">${t('plain')}</p>`}
      <button class="btn ghost" id="sfo">${t('editSfo')}</button></div>`;
    html += `<div class="card"><h2>${t('build')}</h2><label class="f">${t('outDir')}</label>${pathBox('outDir', S.outDir)}
      <button class="btn" id="full">${t('buildFull')}</button>
      <label class="f">${t('appVer')}</label><input type="text" id="appVer" placeholder="01.01" inputmode="decimal" maxlength="5">
      <label class="check"><input type="checkbox" id="official"><span>${t('official')}</span></label>
      <button class="btn alt" id="patch">${t('buildPatch')}</button><p class="note">${t('buildNote')}</p></div>`;
    const b = S.built;
    if (b) html += `<div class="card"><h2>✓ ${t('built')} · ${size(b.size)}</h2><p class="dim" style="word-break:break-all">${esc(b.path)}</p>
      ${b.sfo.length ? `<p class="note"><b>${t('sfoAuto')}</b><br>${b.sfo.map(esc).join('<br>')}</p>` : ''}
      ${b.warnings.map(w => { const [k, a] = w.split(':'); return `<p class="note">${t('w_' + k, a)}</p>`; }).join('')}
      <button class="btn alt" id="checkBuilt">${t('checkIt')}</button></div>`;
    return html;
  },
  check() {
    const r = S.verifyResult;
    return `<div class="card"><h2>${t('checkTitle')}</h2><p class="dim" style="margin-bottom:8px">${t('checkHint')}</p>${pathBox('vPath', S.verifyPath)}
      <button class="btn" id="verify" ${S.verifyPath ? '' : 'disabled'}>${t('check')}</button></div>
      ${r ? `<div class="card">${r.failed.length ? `<h2 style="color:var(--bad)">${t('checkBad', r.failed.length)}</h2>${r.failed.map(f => `<p>${esc(f)}</p>`).join('')}` : `<h2 style="color:var(--good)">✓ ${t('checkOk', r.ok)}</h2>`}</div>` : ''}`;
  },
  set() {
    return `<div class="card"><label class="f">${t('lang')}</label><select id="lang"><option value="ru">Русский</option><option value="en">English</option></select>
      <label class="f">${t('theme')}</label><select id="theme"><option value="dark">${t('dark')}</option><option value="light">${t('light')}</option></select></div>
      <div class="card"><h2>${t('access')}</h2>${S.host.platform === 'ios' ? `<button class="btn alt" id="pickF">${t('addFolder')}</button>`
        : S.host.permission ? `<p style="color:var(--good)">✓ ${t('granted')}</p>` : `<button class="btn" id="perm">${t('grant')}</button>`}</div>
      <div class="card"><h2>${t('about')}</h2><p class="dim">PKG Forge 1.0<br>${t('aboutText')}</p></div>`;
  }
};

function browser() {
  const dirs = new Map(), files = [];
  const prefix = S.cwd ? S.cwd + '/' : '';
  for (const [p, n] of S.list) {
    if (!p.startsWith(prefix)) continue;
    const rest = p.slice(prefix.length), k = rest.indexOf('/');
    if (k < 0) files.push({ name: rest, path: p, size: n, dir: false });
    else { const d = rest.slice(0, k); dirs.set(d, (dirs.get(d) || 0) + n); }
  }
  const items = [...[...dirs].map(([name, n]) => ({ name, path: prefix + name, size: n, dir: true })), ...files];
  const covered = p => [...S.sel].some(s => p === s || p.startsWith(s + '/'));
  return `<div class="card"><h2>${t('content')}</h2><div class="row"><button class="btn ghost" id="all">${t('selectAll')}</button><button class="btn ghost" id="none">${t('selectNone')}</button></div>
    <div class="crumbs">${S.cwd ? `<a id="upc">← </a>/${esc(S.cwd)}` : '/'}</div><div class="list">${items.map(i => `<div class="item">
    <input type="checkbox" data-sel="${esc(i.path)}" ${covered(i.path) ? 'checked' : ''} ${S.cwd && covered(S.cwd) ? 'disabled' : ''}>
    <span class="ico">${i.dir ? '▸' : ''}</span><span class="nm" ${i.dir ? `data-cd="${esc(i.path)}"` : ''}>${esc(i.name)}</span><small>${size(i.size)}</small></div>`).join('') || `<div class="item dim">${t('empty')}</div>`}</div></div>`;
}

/* ---------- actions ---------- */
async function openPkg(path) {
  S.passcode = $('#pass')?.value.trim() ?? S.passcode;
  try {
    const args = { path, passcode: S.passcode };
    const info = await call('pkg.info', args);
    const list = await call('pkg.list', args);
    Object.assign(S, { pkg: path, info, list, cwd: '', sel: new Set(), verifyPath: path,
      extractDir: defaultOut((info.sfo.TITLE_ID || 'game') + (info.type === 'patch' ? '-patch' : '')) });
    render();
  } catch (e) { fail(e); }
}
async function extract(selection) {
  if (!S.extractDir) return;
  try {
    const r = await job('pkg.extract', { path: S.pkg, passcode: S.passcode, dir: S.extractDir, selection });
    S.project = r.dir; store.set('project', r.dir); S.status = null;
    toast(t('extracted', r.written, r.kept));
    S.tab = 'project'; await loadStatus();
  } catch (e) { fail(e); }
}
async function loadStatus() {
  if (!S.project) return render();
  try { S.status = await job('project.status', { dir: S.project }); }
  catch (e) { S.status = null; fail(e); }
  render();
}
async function build(patch) {
  if (!S.outDir) return;
  S.built = null;
  try {
    S.built = await job('build', { dir: S.project, outDir: S.outDir, patch, official: $('#official').checked, appVer: patch ? $('#appVer').value.trim().replace(',', '.') : '' });
    S.verifyPath = S.built.path; S.verifyResult = null;
    render(); $('#view').scrollTop = 1e9;
  } catch (e) { fail(e); }
}
async function sfoEditor() {
  let rows;
  try { rows = await call('sfo.get', { dir: S.project }); } catch (e) { return fail(e); }
  const el = $('#sheet');
  el.innerHTML = `<div class="panel"><h2>${t('editSfo')}</h2>${rows.map((r, n) => `<label class="f">${esc(r.key)}</label><input type="text" data-k="${n}" value="${esc(r.value)}">`).join('')}
    <p class="note">${t('fwHint')}</p><label class="f">${t('addKey')}</label><div class="row"><input type="text" id="nk" placeholder="${t('key')}" autocapitalize="characters"><input type="text" id="nv" placeholder="${t('value')}"></div>
    <div class="row"><button class="btn ghost" id="x">${t('close')}</button><button class="btn" id="ok">${t('save')}</button></div></div>`;
  el.hidden = false;
  $('#x', el).onclick = () => el.hidden = true;
  $('#ok', el).onclick = async () => {
    const entries = rows.map((r, n) => ({ key: r.key, value: $(`[data-k="${n}"]`, el).value, old: r.value })).filter(e => e.value !== e.old);
    const k = $('#nk', el).value.trim().toUpperCase();
    if (k) entries.push({ key: k, value: $('#nv', el).value });
    try { await call('sfo.set', { dir: S.project, entries }); el.hidden = true; toast(t('saved')); await loadStatus(); }
    catch (e) { fail(e); }
  };
}

/* ---------- render ---------- */
const ICONS = {
  open: '<path d="M4 7l8-4 8 4v10l-8 4-8-4z"/><path d="M4 7l8 4 8-4M12 11v10"/>',
  project: '<path d="M3 6h6l2 2h10v11H3z"/>',
  check: '<path d="M12 3l7 3v6c0 4.500-3 7.500-7 9-4-1.500-7-4.500-7-9V6z"/><path d="M9 12l2 2 4-4"/>',
  set: '<path d="M4 7h16M4 17h16"/><circle cx="9" cy="7" r="2.500"/><circle cx="15" cy="17" r="2.500"/>'
};
function render() {
  document.documentElement.dataset.theme = S.theme;
  document.documentElement.lang = S.lang;
  $('#langBtn').textContent = S.lang === 'ru' ? 'EN' : 'RU';
  $('#themeBtn').textContent = S.theme === 'dark' ? '☀' : '☾';
  $('#nav').innerHTML = [['open','tabOpen'],['project','tabProject'],['check','tabCheck'],['set','tabSet']]
    .map(([k, n]) => `<button data-tab="${k}" class="${S.tab === k ? 'on' : ''}"><svg viewBox="0 0 24 24">${ICONS[k]}</svg>${t(n)}</button>`).join('');
  $('#nav').querySelectorAll('button').forEach(b => b.onclick = () => { S.tab = b.dataset.tab; render(); $('#view').scrollTop = 0; });
  const view = $('#view'), top = view.scrollTop, listTop = $('.list', view)?.scrollTop;
  const needPerm = !S.host.permission ? `<div class="card"><h2>${t('access')}</h2><button class="btn" id="perm">${t('grant')}</button></div>` : '';
  view.innerHTML = (S.tab === 'set' ? '' : needPerm) + views[S.tab]();
  view.scrollTop = top;
  if (listTop && $('.list', view)) $('.list', view).scrollTop = listTop;
  const on = (id, fn) => { const el = $('#' + id, view); if (el) el.onclick = fn; };
  on('perm', () => call('host.requestPermission').catch(fail));
  on('pickF', () => call('host.pickFolder').then(() => boot(false)).catch(fail));
  on('choose', async () => { S.passcode = $('#pass').value.trim(); const p = await picker('pkg'); if (p) openPkg(p); });
  on('exDir', async () => { const p = await picker('dir'); if (p) { S.extractDir = p; render(); } });
  on('exSel', () => extract([...S.sel]));
  on('exAll', () => extract([]));
  on('all', () => { S.sel = new Set(S.list.map(([p]) => p.split('/')[0])); render(); });
  on('none', () => { S.sel.clear(); render(); });
  on('upc', () => { S.cwd = S.cwd.includes('/') ? S.cwd.slice(0, S.cwd.lastIndexOf('/')) : ''; render(); });
  view.querySelectorAll('[data-cd]').forEach(el => el.onclick = () => { S.cwd = el.dataset.cd; render(); });
  view.querySelectorAll('[data-sel]').forEach(el => el.onchange = () => {
    const p = el.dataset.sel;
    for (const s of [...S.sel]) if (s === p || s.startsWith(p + '/')) S.sel.delete(s);
    if (el.checked) S.sel.add(p);
    render();
  });
  on('prDir', async () => { const p = await picker('dir'); if (p) { S.project = p; store.set('project', p); S.status = S.built = null; loadStatus(); } });
  on('refresh', loadStatus);
  on('sfo', sfoEditor);
  on('outDir', async () => { const p = await picker('dir'); if (p) { S.outDir = p; store.set('outDir', p); render(); } });
  on('full', () => build(false));
  on('patch', () => build(true));
  on('checkBuilt', () => { S.tab = 'check'; render(); });
  on('vPath', async () => { const p = await picker('pkg'); if (p) { S.verifyPath = p; S.verifyResult = null; render(); } });
  on('verify', async () => { try { S.verifyResult = await job('pkg.verify', { path: S.verifyPath }); render(); } catch (e) { fail(e); } });
  if ($('#lang', view)) { $('#lang', view).value = S.lang; $('#lang', view).onchange = e => setLang(e.target.value); }
  if ($('#theme', view)) { $('#theme', view).value = S.theme; $('#theme', view).onchange = e => setTheme(e.target.value); }
}
function setLang(v) { S.lang = v; store.set('lang', v); render(); }
function setTheme(v) { S.theme = v; store.set('theme', v); call('host.theme', { dark: v === 'dark' }).catch(() => {}); render(); }
$('#langBtn').onclick = () => setLang(S.lang === 'ru' ? 'en' : 'ru');
$('#themeBtn').onclick = () => setTheme(S.theme === 'dark' ? 'light' : 'dark');

async function boot(first = true) {
  if (first) render();
  try {
    S.host = await call('host.info');
    S.roots = await call('host.roots');
    // iOS moves the app container between updates: forget folders that are gone
    for (const k of ['outDir', 'project']) if (S[k]) await call('fs.list', { path: S[k] }).catch(() => S[k] = '');
    if (!S.outDir) S.outDir = defaultOut('out');
    if (first) call('host.theme', { dark: S.theme === 'dark' }).catch(() => {});
  } catch (e) { fail(e); }
  render();
}
/* Android back button */
window.onBack = () => {
  if (!$('#job').hidden) return true;
  if (!$('#sheet').hidden) { ($('#x') || {}).click?.(); return true; }
  if (S.tab === 'open' && S.cwd) { S.cwd = S.cwd.includes('/') ? S.cwd.slice(0, S.cwd.lastIndexOf('/')) : ''; render(); return true; }
  if (S.tab !== 'open') { S.tab = 'open'; render(); return true; }
  return false;
};
boot();
