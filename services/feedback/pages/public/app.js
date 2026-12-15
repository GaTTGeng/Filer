'use strict';

const get = id => document.getElementById(id);
const labels = { all: '全部', bug: '问题', feature: '建议', performance: '性能', other: '其他' };
const statusLabels = { all: '全部状态', open: '未处理', in_progress: '处理中', resolved: '已解决', ignored: '已忽略' };
const WORKER_API_BASE = 'https://api.filer.dpdns.org/filer/inbox/api/';
const narrow = matchMedia('(max-width: 760px)');
const filters = get('categories');
const statusFilters = get('statuses');
const list = get('list');
const detail = get('detail');
const category = () => Object.hasOwn(labels, location.hash.slice(1)) ? location.hash.slice(1) : 'all';
let statusFilter = 'all';
let items = [];
let selected = null;
let session = 0;
let revision = 0;
let hasMore = false;

function element(tag, text, className = '') {
  const node = document.createElement(tag);
  if (text !== undefined && text !== null) node.textContent = text;
  if (className) node.className = className;
  return node;
}

function action(text, handler) {
  const button = element('button', text);
  button.type = 'button';
  button.onclick = handler;
  return button;
}

function empty(target, title, text, button) {
  const state = get('empty').content.firstElementChild.cloneNode(true);
  state.querySelector('h2').textContent = title;
  state.querySelector('p').textContent = text;
  if (button) state.append(button);
  target.replaceChildren(state);
}

async function api(path, body) {
  const res = await fetch(`./api/${path}`, {
    cache: 'no-store',
    signal: AbortSignal.timeout(20000),
    ...(body && { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
  });
  if (!res.ok) throw new Error(res.statusText, { cause: res.status });
  return res.json();
}

async function apiDelete(path) {
  const res = await fetch(`./api/${path}`, {
    method: 'DELETE',
    cache: 'no-store',
    signal: AbortSignal.timeout(20000),
  });
  if (!res.ok) throw new Error(res.statusText, { cause: res.status });
  return res.json();
}

function failure(error, fallback) {
  return error.cause === 429 ? '请求过于频繁，请稍后重试。' : fallback;
}

function showLogin(message = '') {
  closeSecurity();
  session++;
  revision++;
  items = [];
  selected = null;
  list.replaceChildren();
  detail.replaceChildren();
  get('notice').textContent = get('search').value = get('count').textContent = '';
  get('inbox').hidden = true;
  get('inbox').classList.remove('reading');
  get('gate').hidden = false;
  get('error').textContent = message;
  get('submit').disabled = false;
  get('password').value = '';
  get('password').type = 'password';
  get('reveal').setAttribute('aria-pressed', 'false');
  get('reveal').setAttribute('aria-label', '显示密码');
  get('password').focus();
}

get('reveal').onclick = () => {
  const visible = get('password').type === 'password';
  get('password').type = visible ? 'text' : 'password';
  get('reveal').setAttribute('aria-pressed', String(visible));
  get('reveal').setAttribute('aria-label', visible ? '隐藏密码' : '显示密码');
};

get('login').onsubmit = async event => {
  event.preventDefault();
  if (get('submit').disabled) return;
  get('error').textContent = '';
  get('submit').disabled = true;
  get('submit').textContent = '正在登录…';
  try {
    await api('login', { username: get('username').value, password: get('password').value });
    get('password').value = '';
    await refresh(true);
  } catch (error) {
    showLogin(error.cause === 401 ? '用户名或密码错误，请重新输入。' : failure(error, '登录失败，请检查网络后重试。'));
  } finally {
    get('submit').textContent = '登录';
    get('submit').disabled = false;
  }
};

get('logout').onclick = async () => {
  closeSecurity();
  get('account').disabled = true;
  get('logout').disabled = true;
  session++;
  revision++;
  try {
    await api('logout', {});
    history.replaceState(null, '', location.pathname);
    showLogin();
  } catch (error) {
    if (error.cause === 401) showLogin();
    else get('notice').textContent = failure(error, '退出失败，请重试。');
  } finally {
    get('account').disabled = false;
    get('logout').disabled = false;
  }
};

async function refresh(initial = false) {
  const active = session;
  get('refresh').disabled = true;
  get('notice').textContent = '';
  if (initial) get('submit').textContent = '正在读取收件箱…';
  else get('count').textContent = '正在刷新…';
  try {
    const data = await api('recent?limit=100');
    if (active !== session) return;
    items = data.items;
    hasMore = data.hasMore;
    if (data.unreadable) get('notice').textContent = '部分反馈暂时无法读取。';
    get('gate').hidden = true;
    get('inbox').hidden = false;
    if (initial) get('search').focus();
    renderList();
  } catch (error) {
    if (active !== session) return;
    if (error.cause === 401) return showLogin(initial ? '' : '登录已过期，请重新登录。');
    const message = failure(error, '收件箱加载失败，请检查网络后重试。');
    if (initial) showLogin(message);
    else get('count').textContent = message;
  } finally {
    get('refresh').disabled = false;
    get('submit').textContent = '登录';
  }
}

function timestamp(value, short = false) {
  const d = new Date(value);
  const date = d.toLocaleDateString('zh-CN', { year: short ? undefined : 'numeric', month: '2-digit', day: '2-digit' });
  return `${date} ${d.toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit', hour12: false })}`;
}

function formatBytes(n) {
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KiB`;
  return `${(n / (1024 * 1024)).toFixed(2)} MiB`;
}

function renderList() {
  const current = category();
  for (const button of filters.children) button.setAttribute('aria-pressed', String(button.value === current));
  for (const button of statusFilters.children) button.setAttribute('aria-pressed', String(button.value === statusFilter));
  const term = get('search').value.trim().toLowerCase();
  const shown = items.filter(row =>
    (current === 'all' || row.category === current) &&
    (statusFilter === 'all' || row.status === statusFilter) &&
    (row.body.toLowerCase().includes(term) || row.id.toLowerCase().includes(term))
  );
  get('count').textContent = `${shown.length} 条反馈${hasMore ? '，仅显示最近 100 条中的结果' : ''}`;
  list.replaceChildren();
  if (!shown.length) {
    revision++;
    selected = null;
    get('inbox').classList.remove('reading');
    const target = narrow.matches ? list : detail;
    if (items.length) empty(target, '没有匹配的反馈', '试试其他关键词、分类或状态。', action('清除筛选', () => {
      get('search').value = '';
      statusFilter = 'all';
      history.replaceState(null, '', location.pathname);
      renderList();
    }));
    else empty(target, '暂时没有反馈', '用户提交后，刷新即可查看。', action('刷新收件箱', () => get('refresh').click()));
    return;
  }
  for (const row of shown) {
    const button = action('', () => openDetail(row.id, true));
    button.value = row.id;
    const head = element('strong', labels[row.category] ?? row.category);
    head.append(element('span', statusLabels[row.status] ?? row.status, 'badge'));
    button.append(head, element('time', timestamp(row.receivedAt, true)), element('span', row.body));
    if (row.environment?.appVersion) button.append(element('small', `Filer v${row.environment.appVersion}`));
    if (row.exceptionContextCount) button.append(element('small', `近期操作记录 · ${row.exceptionContextCount} 条`));
    if (row.attachmentCount || row.diagnosticCount) {
      button.append(element('small', [row.attachmentCount && `${row.attachmentCount} 个附件`, row.diagnosticCount && '含诊断摘要'].filter(Boolean).join('，')));
    }
    list.append(button);
  }
  if (!shown.some(row => row.id === selected)) selected = null;
  if (!narrow.matches || get('inbox').classList.contains('reading')) {
    const id = selected ?? shown[0].id;
    if (id === selected && detail.querySelector('.receipt')) {
      for (const row of list.children) row.setAttribute('aria-current', String(row.value === id));
    } else openDetail(id);
  }
}

async function openDetail(id, explicit = false) {
  selected = id;
  const request = ++revision;
  for (const row of list.children) row.setAttribute('aria-current', String(row.value === id));
  if (explicit && narrow.matches) get('inbox').classList.add('reading');
  detail.replaceChildren(element('p', '正在读取反馈…', 'loading'));
  detail.scrollTop = 0;
  if (explicit) detail.focus();
  try {
    const row = await api(`recent/${encodeURIComponent(id)}`);
    if (request !== revision) return;
    const receipt = element('code', row.id);
    const copy = action('复制回执', async () => {
      try {
        await navigator.clipboard.writeText(row.id);
        copy.textContent = '已复制';
        setTimeout(() => { copy.textContent = '复制回执'; }, 1800);
      } catch {
        window.getSelection().selectAllChildren(receipt);
        copy.textContent = '请手动复制';
      }
    });
    const deleteBtn = action('删除反馈', async () => {
      const attHint = row.attachmentCount ? `及其 ${row.attachmentCount} 个附件（含 R2 存储文件）` : '';
      if (!window.confirm(`确认永久删除这条反馈${attHint}？删除后无法恢复。`)) return;
      deleteBtn.disabled = true;
      deleteBtn.textContent = '正在删除…';
      get('notice').textContent = '';
      try {
        await apiDelete(`recent/${encodeURIComponent(row.id)}`);
        if (request !== revision) return;
        items = items.filter(x => x.id !== row.id);
        selected = null;
        get('inbox').classList.remove('reading');
        get('notice').textContent = '反馈及关联附件已删除。';
        renderList();
      } catch (err) {
        if (request !== revision) return;
        if (err.cause === 401) return showLogin('登录已过期，请重新登录。');
        if (err.cause === 404) {
          items = items.filter(x => x.id !== row.id);
          selected = null;
          get('inbox').classList.remove('reading');
          renderList();
          return;
        }
        deleteBtn.disabled = false;
        deleteBtn.textContent = '删除反馈';
        get('notice').textContent = failure(err, '删除反馈失败，请重试。');
      }
    });
    deleteBtn.className = 'danger-btn';
    const stubActions = element('div', '', 'att-actions');
    stubActions.append(copy, deleteBtn);
    const stub = element('div', '', 'receipt');
    stub.append(receipt, stubActions);
    const title = element('h2', labels[row.category] ?? row.category);
    title.append(element('span', statusLabels[row.status] ?? row.status, 'badge'));
    detail.replaceChildren(title, element('time', timestamp(row.receivedAt)), element('p', row.body, 'body'), stub);

    if (row.errorMessage) detail.append(element('h3', '错误提示或错误码'), element('p', row.errorMessage, 'body'));
    if (row.environment) {
      const info = row.environment;
      const scopes = { machine: '系统级', user: '当前用户', portable: '便携版', unknown: '未知' };
      const parts = [
        info.appVersion && `Filer v${info.appVersion}`,
        info.windowsVersion && `Windows ${info.windowsVersion}`,
        info.architecture,
        scopes[info.installScope],
      ].filter(Boolean);
      if (parts.length) detail.append(element('h3', '基础环境'), element('p', parts.join(' · '), 'body'));
    }

    const triage = element('section', '', 'triage');
    const triageRow = element('div', '', 'triage-row');
    const statusSelect = element('select');
    statusSelect.setAttribute('aria-label', '处理状态');
    for (const [k, label] of Object.entries(statusLabels)) {
      if (k === 'all') continue;
      const opt = element('option', label);
      opt.value = k;
      if (k === row.status) opt.selected = true;
      statusSelect.append(opt);
    }
    const notesInput = element('textarea');
    notesInput.placeholder = '管理员内部备注（加密保存）';
    notesInput.maxLength = 2000;
    notesInput.value = row.notes ?? '';
    const saveStatus = element('span', '', 'triage-status');
    const saveBtn = action('保存状态与备注', async () => {
      saveBtn.disabled = true;
      saveStatus.textContent = '正在保存…';
      try {
        const updated = await api(`recent/${encodeURIComponent(row.id)}/status`, {
          status: statusSelect.value,
          notes: notesInput.value,
        });
        const item = items.find(x => x.id === row.id);
        if (item) item.status = updated.status;
        title.querySelector('.badge').textContent = statusLabels[updated.status] ?? updated.status;
        saveStatus.textContent = '已保存';
        renderList();
      } catch (err) {
        if (err.cause === 401) return showLogin('登录已过期，请重新登录。');
        saveStatus.textContent = failure(err, '保存失败，请重试。');
      } finally {
        saveBtn.disabled = false;
      }
    });
    triageRow.append(statusSelect, saveBtn, saveStatus);
    triage.append(triageRow, notesInput);
    detail.append(triage);

    if (row.contact) detail.append(element('h3', '联系方式'), element('p', row.contact));

    if (row.attachments?.length) {
      const attHeading = element('h3', `附件（${row.attachments.length}）`);
      detail.append(attHeading);
      const wrap = element('div', '', 'attachments');
      for (const att of row.attachments) {
        const card = element('div', '', 'attachment-card');
        const head = element('div', '', 'setting-row');
        const label = `${att.mimeType === 'image/png' ? '截图 PNG' : '文本 TXT'} #${att.idx + 1} · ${formatBytes(att.sizeBytes)}`;
        const url = `./api/recent/${encodeURIComponent(row.id)}/attachments/${att.idx}`;
        let blobUrl = null;
        const previewBtn = action('加载预览', async () => {
          previewBtn.disabled = true;
          previewBtn.textContent = '加载中…';
          try {
            const res = await fetch(url, { cache: 'no-store', signal: AbortSignal.timeout(20000) });
            if (!res.ok) throw new Error(res.statusText, { cause: res.status });
            if (att.mimeType === 'image/png') {
              const blob = await res.blob();
              blobUrl = URL.createObjectURL(blob);
              const img = document.createElement('img');
              img.alt = label;
              img.src = blobUrl;
              card.append(img);
            } else {
              const text = await res.text();
              card.append(element('pre', text));
            }
            previewBtn.remove();
          } catch (err) {
            if (err.cause === 401) return showLogin('登录已过期，请重新登录。');
            previewBtn.disabled = false;
            previewBtn.textContent = '加载失败，重试';
          }
        });
        const deleteAttBtn = action('删除附件', async () => {
          if (!window.confirm(`确认永久删除「${label}」？将同时从 R2 存储删除该文件，操作无法恢复。`)) return;
          deleteAttBtn.disabled = true;
          previewBtn.disabled = true;
          deleteAttBtn.textContent = '删除中…';
          get('notice').textContent = '';
          try {
            const res = await apiDelete(`recent/${encodeURIComponent(row.id)}/attachments/${att.idx}`);
            if (request !== revision) return;
            if (blobUrl) URL.revokeObjectURL(blobUrl);
            card.remove();
            const nextCount = typeof res.attachmentCount === 'number' ? res.attachmentCount : Math.max(0, wrap.children.length);
            row.attachmentCount = nextCount;
            const item = items.find(x => x.id === row.id);
            if (item) item.attachmentCount = nextCount;
            if (nextCount > 0) attHeading.textContent = `附件（${nextCount}）`;
            else { attHeading.remove(); wrap.remove(); }
            get('notice').textContent = '附件已从存储中删除。';
            renderList();
          } catch (err) {
            if (request !== revision) return;
            if (err.cause === 401) return showLogin('登录已过期，请重新登录。');
            if (err.cause === 404) {
              if (blobUrl) URL.revokeObjectURL(blobUrl);
              card.remove();
              const nextCount = wrap.children.length;
              row.attachmentCount = nextCount;
              const item = items.find(x => x.id === row.id);
              if (item) item.attachmentCount = nextCount;
              if (nextCount > 0) attHeading.textContent = `附件（${nextCount}）`;
              else { attHeading.remove(); wrap.remove(); }
              renderList();
              return;
            }
            deleteAttBtn.disabled = false;
            previewBtn.disabled = false;
            deleteAttBtn.textContent = '删除附件';
            get('notice').textContent = failure(err, '删除附件失败，请重试。');
          }
        });
        deleteAttBtn.className = 'danger-btn';
        const actions = element('div', '', 'att-actions');
        actions.append(previewBtn, deleteAttBtn);
        head.append(element('span', label), actions);
        card.append(head);
        wrap.append(card);
      }
      detail.append(wrap);
    }

    if (row.capture) {
      const states = { captured: '已采集', empty: '无符合条件的记录', unavailable: '不可用', partial: '部分缺失或截断', notRequested: '未请求' };
      detail.append(element('h3', '诊断采集情况'), element('p',
        `近 30 分钟操作：${states[row.capture.context]} · 近 3 天告警计数：${states[row.capture.history]}`));
    }
    if (row.exceptionContext?.length) {
      const labels = {
        google_authorized: 'Google Drive 授权完成',
        google_registered: 'Google Drive 存储登记完成',
        google_auth_failed: 'Google Drive 授权失败',
        google_registration_failed: 'Google Drive 存储登记失败',
        google_mount_failed: 'Google Drive 挂载验证失败',
        rpc_failed: '客户端调用失败',
        storage_failed: '存储调用失败',
        rpc_unhandled: '客户端调用出现未知异常',
        rpc: '客户端调用', rpc_slow: '慢调用', webdav: 'WebDAV', gateway_request: '网关请求',
        transfer: '传输', connection: '连接状态', update: '更新', update_probe: '检查更新',
        desktop_startup: '启动', desktop_renderer: '渲染', machine_update_rpc: '系统更新服务',
        frontend_failure: '前端异常', desktop_crash: '桌面端严重异常', token_refresh: '刷新授权',
      };
      const table = element('table', undefined, 'timeline');
      const header = table.createTHead().insertRow();
      for (const label of ['时间', '模块', '级别', '事件或错误']) header.append(element('th', label));
      const body = table.createTBody();
      for (const entry of row.exceptionContext) {
        const tr = body.insertRow();
        const summary = [
          entry.anchor && '定位事件', entry.previousRun && '此前运行', entry.trace && `关联 #${entry.trace}`, labels[entry.event] || entry.event,
          entry.operation, entry.provider, entry.target, entry.stage, entry.outcome, entry.error,
          entry.route && `路由 ${entry.route}`, entry.httpStatus && `HTTP ${entry.httpStatus}`,
          entry.elapsedMs !== undefined && `${entry.elapsedMs} ms`,
        ].filter(Boolean).join(' · ');
        if (entry.anchor) tr.className = 'anchor';
        const time = new Date(entry.time).toLocaleString('zh-CN', {
          month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit',
          fractionalSecondDigits: 3, hour12: false,
        });
        for (const value of [time, entry.area, entry.level, summary || '仅保留日志元数据']) {
          tr.append(element('td', value));
        }
      }
      detail.append(element('h3', '近期操作记录'), element('p',
        '时间为本地时间。相同关联号仅代表本次反馈中的同一操作；定位事件不一定是根因。'), table);
    }

    if (row.diagnostics?.length) {
      const table = element('table', '');
      const header = table.createTHead().insertRow();
      for (const label of ['日期', '模块', '级别', '次数']) header.append(element('th', label));
      const body = table.createTBody();
      for (const { day, area, level, count } of row.diagnostics) {
        const tr = body.insertRow();
        for (const value of [day, area, level, count]) tr.append(element('td', value));
      }
      detail.append(element('h3', '诊断摘要'), table);
    }
  } catch (error) {
    if (request !== revision) return;
    if (error.cause === 401) return showLogin('登录已过期，请重新登录。');
    empty(detail, '反馈读取失败', failure(error, '请重试或刷新列表。'), action('重试', () => openDetail(id, true)));
  }
}

const security = get('security');
const securityForm = get('securityForm');
let panelRevision = 0;

function resetSecurity() {
  panelRevision++;
  securityForm.reset();
  securityForm.onsubmit = null;
  for (const field of securityForm.querySelectorAll('input')) field.value = '';
  get('token').textContent = get('securityError').textContent = get('operationHint').textContent = '';
  get('keyList').replaceChildren();
  get('copyToken').textContent = '复制令牌';
  get('confirmOperation').disabled = get('cancelOperation').disabled = false;
}

function closeSecurity() {
  resetSecurity();
  security.close();
}

function panel(view, title) {
  resetSecurity();
  for (const id of ['overview', 'securityForm', 'issued']) get(id).hidden = id !== view;
  get('securityTitle').textContent = title;
  if (!security.open) security.showModal();
  security.scrollTop = 0;
  return panelRevision;
}

async function overview(message = '') {
  const current = panel('overview', '账户与安全');
  get('closeSecurity').focus();
  const rows = get('keyList');
  rows.textContent = '正在读取凭据…';
  try {
    const { keys } = await api('keys');
    if (current !== panelRevision) return;
    rows.replaceChildren();
    if (message) rows.append(element('p', message));
    if (!keys.length) rows.append(element('p', '暂无凭据。可为需要访问反馈的 Agent 创建凭据。'));
    for (const key of keys) {
      const row = element('div', '', 'setting-row');
      const info = element('div', '');
      info.append(element('strong', key.name));
      if (key.prefix) info.append(element('small', `${key.prefix}…`));
      info.append(element('small', key.createdAt ? `创建于 ${timestamp(key.createdAt)}` : '创建时间未知'));
      const revoke = action('撤销', () => operation('revoke', key));
      revoke.setAttribute('aria-label', `撤销 ${key.name}`);
      row.append(info, revoke);
      rows.append(row);
    }
  } catch (error) {
    if (current !== panelRevision) return;
    if (error.cause === 401) return showLogin('登录已过期，请重新登录。');
    rows.replaceChildren(element('p', failure(error, '凭据列表读取失败。')), action('重试', () => overview()));
  }
}

function operation(mode, key) {
  const change = mode === 'password';
  const create = mode === 'create';
  const title = change ? '修改密码' : create ? '创建凭据' : '撤销凭据';
  const current = panel('securityForm', title);
  const activeSession = session;
  const confirm = get('confirmOperation');
  const errorBox = get('securityError');
  get('operationHint').textContent = change
    ? '修改后所有设备都会退出登录，请妥善保存新密码。'
    : create
    ? '输入 1 至 40 个字符的名称，用于区分不同的 Agent。'
    : `确认撤销「${key.name}」？使用此令牌的 Agent 将立即失去访问权限，操作无法撤回。`;
  get('nameField').hidden = get('keyName').disabled = !create;
  get('newFields').hidden = get('newPassword').disabled = get('repeatPassword').disabled = !change;
  confirm.textContent = change ? '保存新密码' : create ? '创建凭据' : '确认撤销';
  confirm.classList.toggle('danger', mode === 'revoke');
  get(create ? 'keyName' : 'currentPassword').focus();
  securityForm.onsubmit = async event => {
    event.preventDefault();
    if (confirm.disabled || current !== panelRevision) return;
    const password = get('currentPassword').value;
    const name = get('keyName').value.trim();
    const newPassword = get('newPassword').value;
    if (create && !name) return errorBox.textContent = '请输入凭据名称。';
    if (change && (!newPassword.trim() || newPassword.length < 12 || newPassword.length > 128))
      return errorBox.textContent = '新密码须为 12 至 128 个字符，不能全为空格。';
    if (change && password === newPassword) return errorBox.textContent = '请使用与当前密码不同的新密码。';
    if (change && newPassword !== get('repeatPassword').value) return errorBox.textContent = '两次输入的新密码不一致。';
    confirm.disabled = get('cancelOperation').disabled = true;
    errorBox.textContent = '';
    try {
      const path = change ? 'password' : create ? 'keys' : `keys/${encodeURIComponent(key.id)}/revoke`;
      const result = await api(path, change ? { password, newPassword } : create ? { name, password } : { password });
      if (activeSession !== session) return;
      if (change) return showLogin('密码已修改，请使用新密码重新登录。');
      if (current !== panelRevision) return;
      if (!create) return overview('凭据已撤销。');
      panel('issued', '凭据已创建');
      get('token').textContent = result.token;
      get('copyToken').focus();
    } catch (error) {
      if (current !== panelRevision) return;
      if (error.cause === 401) return showLogin('登录已过期，请重新登录。');
      if (error.cause === 404 && mode === 'revoke') return overview('该凭据已撤销。');
      get('currentPassword').value = '';
      get('currentPassword').focus();
      errorBox.textContent = ({
        400: '输入不符合要求，请检查后重试。',
        403: '当前密码错误，请重新输入。',
        409: create ? '名称已被使用或凭据列表已更新，请返回核对。' : '账户信息已更新，请返回重试。',
        429: create ? '请求过于频繁或已达到 20 个凭据上限。' : '请求过于频繁，请稍后重试。',
      })[error.cause] ?? '未能确认操作结果，请检查网络并核对账户状态。';
    } finally {
      if (current === panelRevision) confirm.disabled = get('cancelOperation').disabled = false;
    }
  };
}

get('apiBase').textContent = WORKER_API_BASE;
get('account').onclick = get('cancelOperation').onclick = get('savedToken').onclick = () => overview();
get('closeSecurity').onclick = closeSecurity;
security.oncancel = event => { event.preventDefault(); closeSecurity(); };
window.addEventListener('pagehide', closeSecurity);
get('changePassword').onclick = () => operation('password');
get('createKey').onclick = () => operation('create');
get('copyToken').onclick = async () => {
  const current = panelRevision;
  try {
    await navigator.clipboard.writeText(get('token').textContent);
    if (current === panelRevision) get('copyToken').textContent = '已复制';
  } catch {
    if (current !== panelRevision) return;
    window.getSelection().selectAllChildren(get('token'));
    get('copyToken').textContent = '请手动复制';
  }
};

for (const [key, label] of Object.entries(labels)) {
  const button = action(label, () => {
    history.replaceState(null, '', `#${key}`);
    renderList();
  });
  button.value = key;
  filters.append(button);
}
for (const [key, label] of Object.entries(statusLabels)) {
  const button = action(label, () => {
    statusFilter = key;
    renderList();
  });
  button.value = key;
  statusFilters.append(button);
}
get('search').oninput = renderList;
get('refresh').onclick = () => refresh();
get('back').onclick = () => {
  get('inbox').classList.remove('reading');
  list.querySelector('[aria-current="true"]')?.focus();
};
narrow.onchange = () => {
  get('inbox').classList.remove('reading');
  if (!get('inbox').hidden) renderList();
};
refresh(true);
