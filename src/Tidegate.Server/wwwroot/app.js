const $ = (s, r = document) => r.querySelector(s);
const view = $('#view');

// Builds elements from data. Text always goes in as text, never as markup.
function h(tag, props = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
    else if (k in e && k !== 'list') e[k] = v;
    else if (v != null && v !== false) e.setAttribute(k, v);
  }
  e.append(...kids.flat().filter(k => k != null && k !== false));
  return e;
}

class ApiFailure extends Error {}
async function api(path, method = 'GET', body) {
  let r;
  try {
    r = await fetch('api/' + path, { method, headers: { 'X-Tidegate': '1', ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
  } catch { throw new ApiFailure('The server cannot be reached.'); }
  if (r.status === 401 && path !== 'login') { showLogin(); throw new ApiFailure('Sign in again.'); }
  const text = await r.text();
  if (!r.ok) {
    let m = r.status === 429 ? 'Too many attempts. Wait a minute.' : 'The server answered with error ' + r.status + '.';
    try { m = JSON.parse(text).error ?? m; } catch { /* keep the general message */ }
    throw new ApiFailure(m);
  }
  return text ? JSON.parse(text) : null;
}

let toastTimer;
function toast(m) { $('#toast').textContent = m; clearTimeout(toastTimer); toastTimer = setTimeout(() => $('#toast').textContent = '', 5000); }
const act = fn => async (...a) => { try { await fn(...a); } catch (e) { toast(e.message); if (!(e instanceof ApiFailure)) console.error(e); } };

const date = s => s ? new Date(s).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' }) : '';
const time = s => s ? new Date(s).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) : '';
const size = n => { if (!n) return ''; const u = ['B', 'KB', 'MB', 'GB', 'TB']; let i = 0; while (n >= 1024 && i < 4) { n /= 1024; i++; } return n.toFixed(n < 10 && i ? 1 : 0) + ' ' + u[i]; };
const cap = s => s[0].toUpperCase() + s.slice(1);
const num = n => n.toLocaleString();
const show = (...n) => view.replaceChildren(...n.filter(Boolean));

// ---- sign in ----
function showLogin() { $('#app').hidden = true; $('#login').hidden = false; $('#password').focus(); }
$('#login-form').addEventListener('submit', async e => {
  e.preventDefault();
  $('#login-error').textContent = '';
  try {
    await api('login', 'POST', { password: $('#password').value });
    $('#password').value = '';
    start();
  } catch (x) { $('#login-error').textContent = x.message; }
});
$('#logout').addEventListener('click', act(async () => { await api('logout', 'POST'); showLogin(); }));

// ---- sync progress, shown on every page ----
let wasRunning = false, poll;
async function watchSync() {
  clearTimeout(poll);
  if ($('#app').hidden) return;
  let s;
  try { s = (await api('sync')).status; } catch { poll = setTimeout(watchSync, 10000); return; }
  const bar = $('#syncbar');
  bar.hidden = !s.running;
  $('span', bar).textContent = s.total ? `Syncing ${s.stage.toLowerCase()}: ${num(s.done)} of ${num(s.total)}` : `Syncing: ${s.stage.toLowerCase()}`;
  const p = $('progress', bar);
  if (s.total) { p.max = s.total; p.value = s.done; } else p.removeAttribute('value');
  if (wasRunning && !s.running && ['overview', 'sync', 'scope'].includes(page())) route();
  wasRunning = s.running;
  poll = setTimeout(watchSync, s.running ? 1500 : 10000);
}
const startSync = act(async () => { await api('sync', 'POST'); wasRunning = true; await watchSync(); if (page() === 'sync') route(); });

// ---- pages ----
async function overview() {
  const o = await api('overview');
  const fig = (label, n) => h('div', {}, h('dt', {}, label), h('dd', {}, num(n)));
  const first = !o.products || !o.classifications;
  show(h('h1', {}, 'Overview'),
    o.mustChangePassword && h('p', { className: 'notice' }, 'You are using the generated password. ', h('a', { href: '#settings' }, 'Set your own password')),
    first && h('section', { className: 'panel' }, h('h2', {}, 'Finish setup'),
      h('p', {}, o.lastSync?.result === 'succeeded' ? 'The product list is ready. Choose which products and classifications to sync.' : 'Run a first sync to get the product list from Microsoft. No update files are downloaded.'),
      o.lastSync?.result === 'succeeded' ? h('a', { href: '#scope' }, 'Choose products') : h('button', { className: 'primary', onclick: startSync, disabled: o.sync.running }, 'Get product list')),
    h('section', { className: 'panel' }, h('dl', { className: 'figures' }, fig('Need a decision', o.undecided), fig('Approved', o.approved), fig('Declined', o.declined), fig('Updates in catalog', o.updates))),
    o.lastSync && h('p', { className: 'dim' }, `Last sync ${o.lastSync.result} · ${time(o.lastSync.finished ?? o.lastSync.started)}. `, h('a', { href: '#sync' }, 'Sync history')),
    o.needsReview.length > 0 && h('section', {}, h('h2', {}, 'Newest updates that need a decision'),
      h('div', { className: 'scroll' }, h('table', {}, h('tbody', {}, o.needsReview.map(u => h('tr', {},
        h('td', {}, h('button', { className: 'link', onclick: () => { filter = { state: 'undecided', current: true, page: 1 }; opened = u.id; location.hash = 'updates'; } }, u.title)),
        h('td', { className: 'n' }, u.classification), h('td', { className: 'n' }, date(u.created)))))))));
}

let filter = { state: 'undecided', current: true, page: 1 }, chosen = new Set(), opened = null, searchTimer;
async function updates() {
  const [cats, groups] = await Promise.all([api('categories'), api('groups')]);
  const list = h('div'), side = h('div'), split = h('div', { className: 'split' }, list, side);
  const pick = (key, label, options) => h('select', { 'aria-label': label, onchange: e => { filter[key] = e.target.value; filter.page = 1; load(); } },
    options.map(([v, t]) => h('option', { value: v, selected: (filter[key] ?? '') === v }, t)));
  const of = type => cats.filter(c => c.selected && c.type === type).map(c => [c.id, c.title]);
  const group = h('select', { 'aria-label': 'Group to approve for' }, groups.map(g => h('option', { value: g.id }, g.name)));
  const count = h('span', { className: 'dim' });
  const buttons = [['Approve', 'approve'], ['Decline', 'decline'], ['Restore', 'restore']].map(([t, a]) => h('button', {
    className: a === 'approve' ? 'primary' : '', onclick: act(async () => {
      const r = await api('decisions', 'POST', { ids: [...chosen], action: a, groupId: a === 'approve' ? +group.value : null });
      toast(`${num(r.count)} ${r.count === 1 ? 'update' : 'updates'} ${{ approve: 'approved', decline: 'declined', restore: 'restored' }[a]}.`);
      chosen.clear(); await load();
    }) }, t));
  const refresh = () => { count.textContent = chosen.size ? `${chosen.size} selected` : 'Select updates to decide on them'; for (const b of buttons) b.disabled = !chosen.size; };

  let latest = 0;
  async function load() {
    const mine = ++latest;
    const q = new URLSearchParams(Object.entries(filter).filter(([, v]) => v));
    const p = await api('updates?' + q);
    if (mine !== latest) return;
    chosen = new Set(p.items.map(i => i.id).filter(i => chosen.has(i)));
    const pages = Math.max(1, Math.ceil(p.total / p.pageSize));
    const go = d => act(async () => { filter.page += d; chosen.clear(); await load(); });
    const all = h('input', { type: 'checkbox', 'aria-label': 'Select all on this page', onchange: e => { for (const b of list.querySelectorAll('tbody input')) if (b.checked !== e.target.checked) b.click(); } });
    list.replaceChildren(p.items.length ? h('div', { className: 'scroll' }, h('table', {},
      h('thead', {}, h('tr', {}, h('th', {}, all), ['Title', 'Classification', 'Released', 'Size', 'Status'].map(t => h('th', { scope: 'col' }, t)))),
      h('tbody', {}, p.items.map(u => {
        const row = h('tr', { className: chosen.has(u.id) ? 'sel' : '' },
          h('td', {}, h('input', { type: 'checkbox', checked: chosen.has(u.id), 'aria-label': 'Select ' + u.title, onchange: e => { e.target.checked ? chosen.add(u.id) : chosen.delete(u.id); row.className = e.target.checked ? 'sel' : ''; refresh(); } })),
          h('td', {}, h('button', { className: 'link', onclick: () => open(u.id) }, u.title), u.superseded && h('div', { className: 'dim' }, 'Superseded')),
          h('td', {}, u.classification, u.severity && h('div', { className: 'dim' }, u.severity)),
          h('td', { className: 'n' }, date(u.created)), h('td', { className: 'n' }, size(u.size)), h('td', { className: 'n ' + u.state }, cap(u.state)));
        return row;
      })))) : h('p', { className: 'empty' }, cats.some(c => c.selected) ? 'No updates match these filters.' : 'Nothing is synced yet. Choose products first.'),
      h('div', { className: 'bar below' }, h('span', { className: 'dim' }, `${num(p.total)} ${p.total === 1 ? 'update' : 'updates'} · page ${filter.page} of ${num(pages)}`),
        h('button', { className: 'end', disabled: filter.page <= 1, onclick: go(-1) }, 'Previous'), h('button', { disabled: filter.page >= pages, onclick: go(1) }, 'Next')));
    refresh();
  }
  const open = act(async id => {
    const d = await api('updates/' + encodeURIComponent(id));
    opened = id;
    const u = d.update, sec = (t, items) => items.length > 0 && [h('h3', {}, t), h('ul', {}, items.map(i => h('li', {}, i)))];
    const safe = d.moreInfoUrl && /^https?:\/\//i.test(d.moreInfoUrl);
    split.classList.add('open');
    side.replaceChildren(h('aside', { className: 'panel', 'aria-label': 'Update details' },
      h('div', { className: 'bar' }, h('span', { className: u.state }, cap(u.state)), h('button', { className: 'quiet end', onclick: () => { opened = null; side.replaceChildren(); split.classList.remove('open'); } }, 'Close')),
      h('h2', {}, u.title), d.description && h('p', {}, d.description),
      h('p', { className: 'dim' }, [u.kb && 'KB' + u.kb, u.severity, 'Released ' + date(u.created), 'Revision ' + u.revision].filter(Boolean).join(' · ')),
      safe && h('a', { href: d.moreInfoUrl, target: '_blank', rel: 'noopener noreferrer' }, 'More information'),
      h('h3', {}, 'Approved for'), d.groups.map(g => h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: g.approved, onchange: act(async e => {
        try { await api('decisions', 'POST', { ids: [id], action: e.target.checked ? 'approve' : 'unapprove', groupId: g.groupId }); } finally { await Promise.all([load(), open(id)]); }
      }) }), g.groupName)),
      sec('Computers', d.computers.map(c => `${num(c.count)} ${statusText[c.status] ?? c.status}`)),
      d.notOffered.flatMap(n => sec(`Approved, but not offered to ${num(n.count)} ${n.count === 1 ? 'computer' : 'computers'}`, [n.reason, n.computers.join(', ') + (n.count > n.computers.length ? ', …' : '')])), sec('Superseded by', d.supersededBy), sec('Products', d.products), sec(`Files (${d.files.length})`, d.files.map(f => `${f.name} ${size(f.size)}`))));
  });
  show(h('h1', {}, 'Updates'),
    h('div', { className: 'bar' },
      h('input', { type: 'search', placeholder: 'Search title or KB number', 'aria-label': 'Search updates', value: filter.q ?? '', oninput: e => { clearTimeout(searchTimer); searchTimer = setTimeout(act(async () => { filter.q = e.target.value; filter.page = 1; await load(); }), 250); } }),
      pick('state', 'Status', [['', 'Any status'], ['undecided', 'Undecided'], ['approved', 'Approved'], ['declined', 'Declined']]),
      pick('classification', 'Classification', [['', 'All classifications'], ...of('UpdateClassification')]),
      pick('product', 'Product', [['', 'All products'], ...of('Product')]),
      h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: filter.current, onchange: act(async e => { filter.current = e.target.checked; filter.page = 1; await load(); }) }), 'Hide superseded')),
    h('div', { className: 'bar' }, count, h('span', { className: 'end dim' }, 'Approve for'), group, ...buttons), split);
  await load();
  if (opened) await open(opened);
}

const statusText = { needed: 'need it', downloaded: 'downloaded it', installed: 'installed it', restart: 'need a restart', failed: 'failed' };

async function computers() {
  const [list, groupList] = await Promise.all([api('computers'), api('groups')]);
  const picked = new Set(), count = h('span', { className: 'dim' });
  const target = h('select', { 'aria-label': 'Group to move to' }, groupList.map(g => h('option', { value: g.id }, g.name)));
  const move = h('button', { className: 'primary', onclick: act(async () => { const r = await api('computers/move', 'POST', { ids: [...picked], groupId: +target.value }); toast(`${num(r.count)} moved.`); await computers(); }) }, 'Move');
  const remove = h('button', { onclick: act(async () => { for (const id of picked) await api('computers/' + encodeURIComponent(id), 'DELETE'); toast('Removed. A computer that still uses this server will come back at its next scan.'); await computers(); }) }, 'Remove');
  const refresh = () => { count.textContent = picked.size ? `${picked.size} selected` : 'Select computers to move or remove them'; move.disabled = remove.disabled = !picked.size; };
  refresh();
  show(h('h1', {}, 'Computers'),
    list.length ? h('div', { className: 'bar' }, count, h('span', { className: 'end dim' }, 'Move to'), target, move, remove) : null,
    list.length ? h('div', { className: 'scroll' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', {}), ['Name', 'Group', 'Needed', 'Installed', 'Failed', 'Last scan', 'Last contact'].map(t => h('th', { scope: 'col' }, t)))),
      h('tbody', {}, list.map(c => { const row = h('tr', {},
        h('td', {}, h('input', { type: 'checkbox', 'aria-label': 'Select ' + c.name, onchange: e => { e.target.checked ? picked.add(c.id) : picked.delete(c.id); row.className = e.target.checked ? 'sel' : ''; refresh(); } })),
        h('td', {}, c.name, h('div', { className: 'dim' }, c.os ?? 'Not registered yet'), c.lastError && h('div', { className: 'failed' }, 'Last scan failed: ' + c.lastError)),
        h('td', {}, c.groupName), h('td', { className: 'n' }, num(c.needed)), h('td', { className: 'n' }, num(c.installed)), h('td', { className: 'n' + (c.failed ? ' failed' : '') }, num(c.failed)),
        h('td', { className: 'n' }, time(c.lastScan) || 'Never'), h('td', { className: 'n' }, time(c.lastSeen))); return row; }))))
      : h('p', { className: 'panel empty' }, 'No computer has contacted this server yet. The README explains how to point one here.'));
}

async function scope() {
  const cats = await api('categories');
  if (!cats.length) return show(h('h1', {}, 'Products'), h('div', { className: 'panel empty' }, h('p', {}, 'The product list has not been downloaded yet.'), h('button', { className: 'primary', onclick: startSync }, 'Get product list')));
  const on = new Set(cats.filter(c => c.selected).map(c => c.id));
  const summary = h('span', { className: 'dim' }), products = h('div');
  const type = new Map(cats.map(c => [c.id, c.type]));
  const tally = () => { const p = [...on].filter(i => type.get(i) === 'Product').length; summary.textContent = `${p} products, ${on.size - p} classifications chosen`; };
  const box = c => h('label', { className: 'check' }, h('input', { type: 'checkbox', checked: on.has(c.id), onchange: e => { e.target.checked ? on.add(c.id) : on.delete(c.id); tally(); } }), c.title);
  const draw = (q = '') => {
    const fam = Map.groupBy(cats.filter(c => c.type === 'Product' && (`${c.title} ${c.parentTitle ?? ''}`).toLowerCase().includes(q.toLowerCase())), c => c.parentTitle ?? 'Other');
    products.replaceChildren(...[...fam].map(([name, items]) => {
      const n = items.filter(i => on.has(i.id)).length;
      return h('details', { open: !!q || n > 0 }, h('summary', {}, name, h('span', { className: 'dim' }, ` ${n ? n + ' of ' : ''}${items.length}`)), h('div', {}, items.map(box)));
    }));
    if (!fam.size) products.replaceChildren(h('p', { className: 'empty' }, 'No product matches.'));
  };
  draw(); tally();
  const save = then => act(async () => { await api('scope', 'PUT', { ids: [...on] }); toast('Choices saved.'); if (then) { await startSync(); location.hash = 'sync'; } });
  show(h('h1', {}, 'Products and classifications'), h('p', { className: 'dim' }, 'Only what you choose here is synced. Start small: some products have tens of thousands of entries.'),
    h('div', { className: 'bar' }, summary, h('button', { className: 'end', onclick: save(false) }, 'Save'), h('button', { className: 'primary', onclick: save(true) }, 'Save and sync')),
    h('div', { className: 'cols' }, h('section', { className: 'panel' }, h('h2', {}, 'Classifications'), cats.filter(c => c.type !== 'Product').map(box)),
      h('section', { className: 'panel' }, h('h2', {}, 'Products'), h('input', { type: 'search', placeholder: 'Find a product', 'aria-label': 'Find a product', className: 'wide', oninput: e => draw(e.target.value) }), products)));
}

async function groups() {
  const list = await api('groups'), name = h('input', { 'aria-label': 'New group name', placeholder: 'New group name', maxLength: 100, required: true });
  show(h('h1', {}, 'Groups'), h('p', { className: 'dim' }, 'Approve updates for a pilot group before everyone else. An update approved for All computers applies to every group.'),
    h('form', { className: 'bar', onsubmit: act(async e => { e.preventDefault(); await api('groups', 'POST', { name: name.value }); await groups(); }) }, name, h('button', { className: 'primary' }, 'Add group')),
    h('div', { className: 'scroll' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', {}, 'Name'), h('th', {}, 'Computers'), h('th', {}, 'Approved updates'), h('th', {}))),
      h('tbody', {}, list.map(g => {
        const cell = h('td', { className: 'n' });
        const ask = () => cell.replaceChildren(h('button', { onclick: () => cell.replaceChildren(del) }, 'Keep'), ' ', h('button', { onclick: act(async () => { await api('groups/' + g.id, 'DELETE'); await groups(); }) }, 'Delete group and its approvals'));
        const del = h('button', { onclick: ask, 'aria-label': 'Delete ' + g.name }, 'Delete');
        if (!g.builtIn) cell.append(del);
        return h('tr', {}, h('td', {}, g.name), h('td', { className: 'n' }, num(g.computers)), h('td', { className: 'n' }, num(g.approvals)), cell);
      })))));
}

async function sync() {
  const s = await api('sync');
  const local = u => new Date(Date.UTC(2000, 0, 1, u)).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
  const hour = h('select', { 'aria-label': 'Daily sync time', onchange: act(async e => { await api('schedule', 'PUT', { dailyHourUtc: e.target.value === '' ? null : +e.target.value }); toast('Schedule saved.'); }) },
    h('option', { value: '' }, 'Off'), Array.from({ length: 24 }, (_, i) => (i + new Date(2000, 0, 1).getUTCHours()) % 24).map(u => h('option', { value: u, selected: s.dailyHourUtc === u }, local(u))));
  show(h('h1', {}, 'Sync'), h('div', { className: 'bar' }, s.status.running ? h('button', { onclick: act(async () => { await api('sync', 'DELETE'); await watchSync(); }) }, 'Stop sync') : h('button', { className: 'primary', onclick: startSync }, 'Sync now'),
    h('label', { className: 'check end' }, 'Sync every day at', hour)),
    s.history.length ? h('div', { className: 'scroll' }, h('table', {}, h('thead', {}, h('tr', {}, ['Started', 'Finished', 'Result', 'New or revised', 'Details'].map(t => h('th', {}, t)))),
      h('tbody', {}, s.history.map(r => h('tr', {}, h('td', { className: 'n' }, time(r.started)), h('td', { className: 'n' }, time(r.finished)), h('td', { className: r.result }, cap(r.result)), h('td', { className: 'n' }, num(r.added)), h('td', {}, r.message ?? '')))))) : h('p', { className: 'panel empty' }, 'No sync has run yet.'));
}

async function settings() {
  const f = (label, auto) => { const i = h('input', { type: 'password', autocomplete: auto, required: true }); return [i, h('label', {}, label, i)]; };
  const [cur, a] = f('Current password', 'current-password'), [next, b] = f('New password (at least 12 characters)', 'new-password'), [again, c] = f('New password again', 'new-password');
  const err = h('p', { className: 'error', role: 'alert' });
  show(h('h1', {}, 'Settings'), h('form', { className: 'panel narrow', onsubmit: async e => {
    e.preventDefault(); err.textContent = '';
    if (next.value !== again.value) { err.textContent = 'The new passwords do not match.'; return; }
    try { await api('password', 'POST', { current: cur.value, new: next.value }); e.target.reset(); toast('Password changed. Other sessions were signed out.'); } catch (x) { err.textContent = x.message; }
  } }, h('h2', {}, 'Change password'), a, b, c, err, h('button', { className: 'primary' }, 'Change password')));
}

const pages = { overview, updates, computers, scope, groups, sync, settings };
const page = () => pages[location.hash.slice(1)] ? location.hash.slice(1) : 'overview';
async function route() {
  if ($('#app').hidden) return;
  for (const a of document.querySelectorAll('nav a')) a.getAttribute('href') === '#' + page() ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current');
  try { await pages[page()](); } catch (e) { if (!$('#app').hidden) show(h('p', { className: 'panel error' }, e.message)); }
}
window.addEventListener('hashchange', () => { route(); view.focus({ preventScroll: true }); });
async function start() { $('#login').hidden = true; $('#app').hidden = false; await route(); watchSync(); }
start();
