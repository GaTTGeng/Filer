export function escapeHtml(str) {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

const BASE_CSS = `
:root{--bg:#f6f5f0;--card:#fff;--ink:#1b2a24;--muted:#5b6b64;--line:#d9e0dc;--green:#2d8a64;--deep:#20684b;--danger:#b8382c;--tint:#eef6f2}
*{box-sizing:border-box}
body{margin:0;font:15px/1.6 system-ui,'PingFang SC','Microsoft YaHei',sans-serif;background:var(--bg);color:var(--ink)}
main{max-width:720px;margin:48px auto;padding:0 20px}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:28px 32px;box-shadow:0 8px 28px rgba(0,0,0,.05)}
h1{margin:0 0 8px;font-size:22px}
h2{margin:24px 0 10px;font-size:17px}
p{margin:8px 0;color:var(--muted)}
.email{display:inline-block;padding:4px 10px;border-radius:8px;background:var(--tint);color:var(--deep);font-family:ui-monospace,Consolas,monospace;font-size:14px}
label{display:block;margin:16px 0 6px;font-weight:500;font-size:14px}
input,textarea{width:100%;padding:10px 12px;border:1px solid var(--line);border-radius:10px;font:inherit;color:var(--ink);background:#fff}
textarea{min-height:84px;resize:vertical}
button{cursor:pointer;border:0;border-radius:10px;padding:10px 16px;font:inherit;font-weight:500;background:var(--tint);color:var(--deep)}
button.primary{background:var(--deep);color:#fff}
button.primary:hover{background:var(--green)}
button.danger{background:#fbeae8;color:var(--danger)}
button:disabled{opacity:.55;cursor:not-allowed}
.row{display:flex;gap:10px;align-items:center;flex-wrap:wrap;justify-content:space-between}
.list{display:grid;gap:10px;margin-top:12px}
.item{border:1px solid var(--line);border-radius:10px;padding:14px 16px;background:#fcfcfa}
.meta{font-size:13px;color:var(--muted)}
.msg{margin:12px 0;color:var(--deep);font-size:14px}
.err{margin:12px 0;color:var(--danger);font-size:14px}
[hidden]{display:none!important}
a{color:var(--deep)}
`;

function layout(title, bodyHtml, { scriptSrc } = {}) {
  return `<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>${escapeHtml(title)} | Filer</title>
<style>${BASE_CSS}</style>
${scriptSrc ? `<script src="${escapeHtml(scriptSrc)}" defer></script>` : ''}
</head>
<body><main><div class="card">${bodyHtml}</div></main></body>
</html>`;
}

export function renderHomePage() {
  return layout(
    'Google Drive 授权服务',
    `<h1>Filer Google Drive 授权中转服务</h1>
<p>本服务仅供受邀用户在 <strong>Filer Windows 桌面客户端</strong> 中连接自己的 Google Drive，提供受控 OAuth 授权与访问令牌刷新，不中转、不存储用户网盘文件。</p>
<p><a href="/privacy">查看隐私政策</a> · <a href="/admin">管理员审批入口</a></p>`
  );
}

export function renderPrivacyPage() {
  return layout(
    '隐私政策',
    `<h1>Filer Google Drive 授权服务隐私政策</h1>
<p>最后更新：2026-12-14</p>
<h2>1. 服务说明</h2>
<p>本服务（<code>oauth.filer.dpdns.org</code>）是 Filer 桌面客户端的受邀制 Google Drive OAuth 授权与令牌刷新中转服务，仅向经管理员批准的受邀 Google 账号开放。</p>
<h2>2. 收集与保存的数据</h2>
<ul>
<li><strong>账号识别信息</strong>：Google 唯一标识符（<code>sub</code>）、已验证邮箱地址及您主动填写的申请备注，用于白名单审批与权限管理。</li>
<li><strong>设备公钥</strong>：您的 Filer 客户端在本地生成的设备标识与公钥，用于验证令牌刷新请求归属您的已批准账号。</li>
<li><strong>授权绑定</strong>：服务端保存刷新令牌的 SHA-256 指纹，与已授权的 Google 账号及设备公钥关联，以便逐个账号核验和撤销授权。</li>
<li><strong>不保存明文令牌</strong>：首次登录换取的 <code>refresh_token</code> 会立即使用客户端一次性临时公钥加密后交付，服务端不持久化保存明文 <code>refresh_token</code> 或 <code>access_token</code>，也不将其写入日志。</li>
<li><strong>不接触网盘文件</strong>：所有 Google Drive 文件读写均由您的本地 Filer 客户端直接与 Google 服务器通信完成，不经过本服务。</li>
</ul>
<h2>3. 令牌刷新与信任边界</h2>
<p>您的 <code>refresh_token</code> 使用 Windows DPAPI 加密保存在本地设备。当 <code>access_token</code> 过期时，客户端会通过加密连接向本服务提交 <code>refresh_token</code>，由本服务在内存中附带应用密钥向 Google 刷新并仅返回新的 <code>access_token</code>。</p>
<h2>4. 权限撤销与数据删除</h2>
<p>您可以随时在 Google 账号安全设置中撤销 Filer 的访问授权，或联系管理员（<code>genggatt@gmail.com</code>）从受邀名单中移除您的账号与设备记录。</p>
<p><a href="/">返回首页</a></p>`
  );
}

export function renderStatusPage(title, message, detail = '') {
  return layout(
    title,
    `<h1>${escapeHtml(title)}</h1>
<p>${escapeHtml(message)}</p>
${detail ? `<p class="meta">${escapeHtml(detail)}</p>` : ''}`
  );
}

export function renderAccessRequestPage({ email, sessionId, state, existingStatus }) {
  if (existingStatus === 'pending') {
    return layout(
      '等待管理员审批',
      `<h1>已收到您的使用申请</h1>
<p>Google 账号：<span class="email">${escapeHtml(email)}</span></p>
<p>您的申请正在等待管理员审批。审批通过后，请回到 Filer 重新点击「登录 Google Drive」，之后即可在任意 Filer 客户端直接使用，无需再次申请。</p>
<p class="meta">现在可以关闭此浏览器标签页。</p>`
    );
  }

  const rejectedHint =
    existingStatus === 'rejected'
      ? '<p class="err">您之前的申请未获通过；如情况有更新，可补充说明后重新提交。</p>'
      : '';

  return layout(
    '申请使用权限',
    `<h1>申请 Google Drive 使用权限</h1>
<p>已识别 Google 账号：<span class="email">${escapeHtml(email)}</span></p>
<p>本服务采用受邀制，该 Google 账号尚未在受邀名单中。提交申请并经管理员批准后，此 Google 账号即可在任意 Filer 客户端直接使用。</p>
${rejectedHint}
<form method="post" action="/oauth/google/request-access">
  <input type="hidden" name="session_id" value="${escapeHtml(sessionId)}">
  <input type="hidden" name="state" value="${escapeHtml(state)}">
  <label for="note">申请说明（可选，例如您的称呼或来源）</label>
  <textarea id="note" name="note" maxlength="200" placeholder="例如：我是张三，用于个人电脑同步"></textarea>
  <div style="margin-top:16px">
    <button type="submit" class="primary">提交使用申请</button>
  </div>
</form>`
  );
}

export function renderAdminPage() {
  return layout(
    'Google OAuth 受邀名单管理',
    `<section id="gate">
  <h1>Google OAuth 审批与名单管理</h1>
  <p>请使用管理员密码登录</p>
  <form id="loginForm">
    <label for="username">用户名</label>
    <input id="username" value="admin" autocomplete="username" required>
    <label for="password">密码</label>
    <input id="password" type="password" autocomplete="current-password" required>
    <div id="loginErr" class="err"></div>
    <button type="submit" class="primary" id="loginBtn">登录</button>
  </form>
</section>
<section id="app" hidden>
  <div class="row">
    <div>
      <h1>Google Drive 受邀名单管理</h1>
      <p id="quota" class="meta"></p>
    </div>
    <div class="row">
      <button type="button" id="refreshBtn">刷新</button>
      <button type="button" id="pwToggleBtn">修改密码</button>
      <button type="button" id="logoutBtn">退出</button>
    </div>
  </div>
  <div id="statusMsg" class="msg"></div>
  <div id="errMsg" class="err"></div>

  <section id="pwBox" class="item" hidden>
    <h2 style="margin-top:0">修改管理员密码</h2>
    <form id="pwForm">
      <label for="curPw">当前密码</label>
      <input id="curPw" type="password" autocomplete="current-password" required>
      <label for="newPw">新密码（12 至 128 个字符）</label>
      <input id="newPw" type="password" minlength="12" maxlength="128" autocomplete="new-password" required>
      <label for="repPw">确认新密码</label>
      <input id="repPw" type="password" minlength="12" maxlength="128" autocomplete="new-password" required>
      <div style="margin-top:12px" class="row">
        <button type="button" id="pwCancelBtn">取消</button>
        <button type="submit" class="primary">保存新密码</button>
      </div>
    </form>
  </section>

  <h2>待审批申请</h2>
  <div id="requestsList" class="list"></div>

  <h2>手动添加受邀 Google 账号</h2>
  <form id="addForm" class="item">
    <label for="addEmail" style="margin-top:0">Google 邮箱</label>
    <input id="addEmail" type="email" placeholder="example@gmail.com" required>
    <label for="addNote">备注（可选）</label>
    <input id="addNote" maxlength="200" placeholder="例如：同事/自用">
    <div style="margin-top:12px">
      <button type="submit" class="primary">直接加入受邀名单</button>
    </div>
  </form>

  <h2>受邀名单（批准后可在任意 Filer 客户端使用）</h2>
  <div id="usersList" class="list"></div>
</section>`,
    { scriptSrc: '/admin/app.js' }
  );
}

export const ADMIN_APP_JS = `'use strict';
const $ = id => document.getElementById(id);
const el = (tag, text, cls) => {
  const n = document.createElement(tag);
  if (text !== undefined && text !== null) n.textContent = text;
  if (cls) n.className = cls;
  return n;
};
const btn = (text, fn, cls) => {
  const b = el('button', text, cls);
  b.type = 'button';
  b.onclick = fn;
  return b;
};

async function api(path, body) {
  const res = await fetch('/admin/api/' + path, {
    cache: 'no-store',
    ...(body ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) } : {}),
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw Object.assign(new Error(data.error || res.statusText), { status: res.status, data });
  return data;
}

function showGate(msg = '') {
  $('app').hidden = true;
  $('gate').hidden = false;
  $('loginErr').textContent = msg;
  $('password').value = '';
}

function setMsg(ok = '', err = '') {
  $('statusMsg').textContent = ok;
  $('errMsg').textContent = err;
}

async function loadOverview() {
  setMsg();
  try {
    const data = await api('overview');
    $('gate').hidden = true;
    $('app').hidden = false;
    $('quota').textContent = '已批准 ' + data.approvedCount + ' / ' + data.maxApprovedUsers + ' 个 Google 账号';

    const reqBox = $('requestsList');
    reqBox.replaceChildren();
    if (!data.requests.length) {
      reqBox.append(el('p', '暂无待审批申请。', 'meta'));
    } else {
      for (const r of data.requests) {
        const card = el('div', '', 'item');
        const head = el('div', '', 'row');
        const info = el('div');
        info.append(el('span', r.email, 'email'));
        if (r.display_name) info.append(el('div', '昵称：' + r.display_name, 'meta'));
        if (r.note) info.append(el('div', '备注：' + r.note));
        info.append(el('div', '申请时间：' + new Date(r.requested_at).toLocaleString('zh-CN'), 'meta'));
        const actions = el('div', '', 'row');
        actions.append(
          btn('批准', async () => {
            try { await api('requests/approve', { email: r.email }); setMsg('已批准 ' + r.email); await loadOverview(); }
            catch (e) { setMsg('', '批准失败：' + e.message); }
          }, 'primary'),
          btn('拒绝', async () => {
            try { await api('requests/reject', { email: r.email }); setMsg('已拒绝 ' + r.email); await loadOverview(); }
            catch (e) { setMsg('', '操作失败：' + e.message); }
          }, 'danger')
        );
        head.append(info, actions);
        card.append(head);
        reqBox.append(card);
      }
    }

    const userBox = $('usersList');
    userBox.replaceChildren();
    if (!data.users.length) {
      userBox.append(el('p', '名单为空。', 'meta'));
    } else {
      for (const u of data.users) {
        const card = el('div', '', 'item');
        const head = el('div', '', 'row');
        const info = el('div');
        info.append(el('span', u.email, 'email'));
        info.append(el('div', '状态：' + (u.status === 'approved' ? '已批准' : '已撤销') + ' · 已绑定设备：' + u.device_count + ' 台', 'meta'));
        if (u.note) info.append(el('div', '备注：' + u.note));
        const actions = el('div', '', 'row');
        if (u.status === 'approved') {
          actions.append(btn('撤销权限', async () => {
            try { await api('users/revoke', { email: u.email }); setMsg('已撤销 ' + u.email); await loadOverview(); }
            catch (e) { setMsg('', '撤销失败：' + e.message); }
          }, 'danger'));
        } else {
          actions.append(btn('恢复批准', async () => {
            try { await api('users/add', { email: u.email, note: u.note || '' }); setMsg('已恢复 ' + u.email); await loadOverview(); }
            catch (e) { setMsg('', '恢复失败：' + e.message); }
          }, 'primary'));
        }
        head.append(info, actions);
        card.append(head);
        userBox.append(card);
      }
    }
  } catch (e) {
    if (e.status === 401) return showGate();
    setMsg('', '加载失败：' + e.message);
  }
}

$('loginForm').onsubmit = async ev => {
  ev.preventDefault();
  $('loginBtn').disabled = true;
  $('loginErr').textContent = '';
  try {
    await api('login', { username: $('username').value, password: $('password').value });
    await loadOverview();
  } catch (e) {
    $('loginErr').textContent = e.status === 401 ? '用户名或密码错误' : '登录失败（' + e.status + '）';
  } finally {
    $('loginBtn').disabled = false;
  }
};

$('logoutBtn').onclick = async () => {
  await api('logout', {}).catch(() => {});
  showGate();
};
$('refreshBtn').onclick = () => loadOverview();
$('pwToggleBtn').onclick = () => { $('pwBox').hidden = !$('pwBox').hidden; };
$('pwCancelBtn').onclick = () => { $('pwBox').hidden = true; $('pwForm').reset(); };

$('pwForm').onsubmit = async ev => {
  ev.preventDefault();
  if ($('newPw').value !== $('repPw').value) return setMsg('', '两次输入的新密码不一致');
  try {
    await api('password', { password: $('curPw').value, newPassword: $('newPw').value });
    $('pwForm').reset();
    $('pwBox').hidden = true;
    showGate('密码已修改，请重新登录。');
  } catch (e) {
    setMsg('', '修改密码失败：' + e.message);
  }
};

$('addForm').onsubmit = async ev => {
  ev.preventDefault();
  try {
    await api('users/add', { email: $('addEmail').value.trim(), note: $('addNote').value.trim() });
    $('addForm').reset();
    setMsg('已加入受邀名单');
    await loadOverview();
  } catch (e) {
    setMsg('', '添加失败：' + e.message);
  }
};

loadOverview();
`;
