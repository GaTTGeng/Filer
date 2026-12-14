import {
  PBKDF2_ITERATIONS,
  derivePasswordHash,
  importDeviceEcdsaPublicKey,
  randomHex,
  sealClaimPayload,
  sha256Hex,
  timingSafeEqualHex,
  validateClientEcdhPublicKey,
  verifyDeviceSignature,
} from './crypto.mjs';
import {
  DRIVE_SCOPE,
  buildDriveAuthUrl,
  buildIdentityAuthUrl,
  exchangeAuthCode,
  fetchGoogleUserInfo,
  refreshGoogleAccessToken,
} from './google.mjs';
import {
  ADMIN_APP_JS,
  renderAccessRequestPage,
  renderAdminPage,
  renderHomePage,
  renderPrivacyPage,
  renderStatusPage,
} from './pages.mjs';

const COOKIE_NAME = '__Secure-FilerOAuthAdmin';
const SESSION_TTL_SEC = 300;
const READY_TTL_SEC = 120;
const ADMIN_SESSION_TTL_SEC = 8 * 3600;
const CLOCK_SKEW_SEC = 300;
const UUID_RE = /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/i;
const EMAIL_RE = /^[^\s@:/=]+@[^\s@:/=]+\.[^\s@:/=]+$/;
const utf8Fatal = new TextDecoder('utf-8', { fatal: true });

function jsonResponse(status, data = {}, extraHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      'Content-Type': 'application/json; charset=utf-8',
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
      'Referrer-Policy': 'no-referrer',
      ...extraHeaders,
    },
  });
}

function htmlResponse(status, html, { allowSelfScript = false } = {}) {
  return new Response(html, {
    status,
    headers: {
      'Content-Type': 'text/html; charset=utf-8',
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
      'X-Frame-Options': 'DENY',
      'Referrer-Policy': 'no-referrer',
      'Content-Security-Policy': allowSelfScript
        ? "default-src 'none'; style-src 'unsafe-inline'; script-src 'self'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'"
        : "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'",
    },
  });
}

function buildAdminCookie(token, maxAge) {
  return `${COOKIE_NAME}=${token}; Path=/admin; HttpOnly; Secure; SameSite=Strict; Max-Age=${maxAge}`;
}

function parseCookie(header, name) {
  if (!header) return '';
  for (const part of header.split(';')) {
    const idx = part.indexOf('=');
    if (idx === -1) continue;
    if (part.slice(0, idx).trim() === name) return part.slice(idx + 1).trim();
  }
  return '';
}

function getClientIp(request) {
  return request.headers.get('cf-connecting-ip') || request.headers.get('x-real-ip') || 'unknown';
}

async function readBoundedText(request, limit) {
  const declared = request.headers.get('content-length');
  if (declared !== null) {
    const n = Number(declared);
    if (!Number.isFinite(n) || n < 0) return { error: 400 };
    if (n > limit) return { error: 413 };
  }
  if (!request.body) return { text: '' };
  const reader = request.body.getReader();
  const chunks = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > limit) {
      try { await reader.cancel(); } catch {}
      return { error: 413 };
    }
    chunks.push(value);
  }
  const merged = new Uint8Array(total);
  let offset = 0;
  for (const c of chunks) {
    merged.set(c, offset);
    offset += c.byteLength;
  }
  try {
    return { text: utf8Fatal.decode(merged) };
  } catch {
    return { error: 400 };
  }
}

async function checkRateLimit(env, scope, keyMaterial, limitPerMinute) {
  const nowMin = Math.floor(Date.now() / 60_000);
  const salt = env.GOOGLE_CLIENT_SECRET || env.PUBLIC_ORIGIN || 'filer-oauth';
  const bucketKey = `${scope}:${await sha256Hex(`${salt}:${keyMaterial}`)}`;
  const row = await env.DB.prepare(
    `INSERT INTO rate_limits (bucket_key, window_min, count)
     VALUES (?1, ?2, 1)
     ON CONFLICT(bucket_key) DO UPDATE SET
       count = CASE WHEN rate_limits.window_min = excluded.window_min THEN rate_limits.count + 1 ELSE 1 END,
       window_min = excluded.window_min
     RETURNING count`
  )
    .bind(bucketKey, nowMin)
    .first();
  return (row?.count ?? 0) <= limitPerMinute;
}

async function verifyAdminSession(request, env) {
  const raw = parseCookie(request.headers.get('cookie'), COOKIE_NAME);
  if (!/^[a-f0-9]{64}$/.test(raw)) return null;
  const tokenHash = await sha256Hex(raw);
  const nowSec = Math.floor(Date.now() / 1000);
  const row = await env.DB.prepare('SELECT token_hash, expires_at FROM admin_sessions WHERE token_hash = ?1')
    .bind(tokenHash)
    .first();
  if (!row || row.expires_at <= nowSec) {
    if (row) await env.DB.prepare('DELETE FROM admin_sessions WHERE token_hash = ?1').bind(tokenHash).run();
    return null;
  }
  return tokenHash;
}

async function verifyAdminPassword(env, password) {
  const row = await env.DB.prepare('SELECT password_hash, salt, iterations FROM admin_auth WHERE id = 1').first();
  if (!row) return null;
  const derived = await derivePasswordHash(password, row.salt, row.iterations);
  if (!timingSafeEqualHex(derived, row.password_hash)) return null;
  return row;
}

function requireOrigin(request, env) {
  const expected = (env.PUBLIC_ORIGIN || '').replace(/\/+$/, '');
  return Boolean(expected && request.headers.get('origin') === expected);
}

function googleConfigured(env) {
  return Boolean(
    typeof env.GOOGLE_CLIENT_ID === 'string' &&
    env.GOOGLE_CLIENT_ID.endsWith('.apps.googleusercontent.com') &&
    typeof env.GOOGLE_CLIENT_SECRET === 'string' &&
    env.GOOGLE_CLIENT_SECRET.length >= 8
  );
}

function callbackUrl(env) {
  return `${(env.PUBLIC_ORIGIN || 'https://oauth.filer.dpdns.org').replace(/\/+$/, '')}/oauth/google/callback`;
}

async function handleOAuthStart(request, env) {
  if (request.method !== 'POST') return jsonResponse(405);
  if (!googleConfigured(env)) return jsonResponse(503, { error: 'google_not_configured' });

  const ip = getClientIp(request);
  if (!(await checkRateLimit(env, 'start', ip, 12))) return jsonResponse(429, { error: 'rate_limited' });

  const body = await readBoundedText(request, 8192);
  if (body.error) return jsonResponse(body.error);
  let input;
  try {
    input = JSON.parse(body.text);
  } catch {
    return jsonResponse(400, { error: 'invalid_json' });
  }

  const deviceId = typeof input?.deviceId === 'string' ? input.deviceId.trim() : '';
  const devicePublicKeySpki = typeof input?.devicePublicKeySpki === 'string' ? input.devicePublicKeySpki.trim() : '';
  const ephemeralPublicKeySpki = typeof input?.ephemeralPublicKeySpki === 'string' ? input.ephemeralPublicKeySpki.trim() : '';
  const claimSecret = typeof input?.claimSecret === 'string' ? input.claimSecret.trim() : '';
  const deviceLabel = typeof input?.deviceLabel === 'string' ? input.deviceLabel.trim().slice(0, 80) : 'Windows Desktop';

  if (!UUID_RE.test(deviceId) || !/^[a-f0-9]{64}$/i.test(claimSecret)) {
    return jsonResponse(400, { error: 'invalid_params' });
  }
  try {
    await importDeviceEcdsaPublicKey(devicePublicKeySpki);
    await validateClientEcdhPublicKey(ephemeralPublicKeySpki);
  } catch {
    return jsonResponse(400, { error: 'invalid_keys' });
  }

  const sessionId = crypto.randomUUID();
  const state = randomHex(24);
  const claimSecretHash = await sha256Hex(claimSecret);
  const expiresAt = Math.floor(Date.now() / 1000) + SESSION_TTL_SEC;

  await env.DB.prepare(
    `INSERT INTO oauth_sessions
     (session_id, state, stage, device_id, device_public_key_spki, client_ephemeral_pub_spki, device_label, claim_secret_hash, expires_at)
     VALUES (?1, ?2, 'identity', ?3, ?4, ?5, ?6, ?7, ?8)`
  )
    .bind(sessionId, state, deviceId, devicePublicKeySpki, ephemeralPublicKeySpki, deviceLabel, claimSecretHash, expiresAt)
    .run();

  const authorizeUrl = buildIdentityAuthUrl({
    clientId: env.GOOGLE_CLIENT_ID,
    redirectUri: callbackUrl(env),
    state,
  });

  return jsonResponse(200, { sessionId, authorizeUrl, expiresIn: SESSION_TTL_SEC });
}

async function handleOAuthCallback(request, env, url, fetchImpl) {
  if (request.method !== 'GET') return htmlResponse(405, renderStatusPage('方法不支持', '请从 Filer 客户端发起登录。'));
  if (!googleConfigured(env)) {
    return htmlResponse(503, renderStatusPage('服务尚未就绪', '管理员尚未配置 Google OAuth 凭据，请稍后再试。'));
  }

  const state = url.searchParams.get('state') || '';
  const code = url.searchParams.get('code') || '';
  const oauthError = url.searchParams.get('error') || '';
  if (!/^[a-f0-9]{48}$/.test(state)) {
    return htmlResponse(400, renderStatusPage('授权链接无效', '请返回 Filer 重新点击「登录 Google Drive」。'));
  }

  const nowSec = Math.floor(Date.now() / 1000);
  const session = await env.DB.prepare('SELECT * FROM oauth_sessions WHERE state = ?1').bind(state).first();
  if (!session || session.expires_at <= nowSec) {
    return htmlResponse(400, renderStatusPage('授权会话已过期', '请返回 Filer 重新发起登录。'));
  }

  function completedPage() {
    return htmlResponse(200, renderStatusPage(
      'Google Drive 授权成功', '已安全加密传回 Filer 桌面客户端。', '请返回 Filer，现在可以关闭此浏览器标签页。'));
  }

  const callbackInProgress = () => htmlResponse(200, renderStatusPage(
    '正在处理授权', '请返回 Filer 等待授权结果，不需要再次提交此页面。'));
  if (session.stage === 'ready') return completedPage();
  if (session.stage === 'identity_processing' || session.stage === 'drive_processing') return callbackInProgress();
  if (session.stage === 'pending_approval') {
    const existing = await env.DB.prepare('SELECT status FROM access_requests WHERE email = ?1')
      .bind(session.verified_email).first();
    return htmlResponse(200, renderAccessRequestPage({
      email: session.verified_email, sessionId: session.session_id, state: session.state,
      existingStatus: existing?.status ?? null,
    }));
  }
  if (session.stage !== 'identity' && session.stage !== 'drive')
    return htmlResponse(400, renderStatusPage('授权会话已完成或无效', '请返回 Filer 查看状态或重新发起登录。'));

  if (!code && !oauthError)
    return htmlResponse(400, renderStatusPage('缺少授权码', '请返回 Filer 重新发起登录。'));

  // Google authorization codes are single-use. Claim this callback before making a network request.
  const processing = session.stage + '_processing';
  const claimed = await env.DB.prepare(
    'UPDATE oauth_sessions SET stage = ?1 WHERE session_id = ?2 AND state = ?3 AND stage = ?4 AND expires_at > ?5'
  ).bind(processing, session.session_id, state, session.stage, nowSec).run();
  if (!claimed.meta.changes) {
    const current = await env.DB.prepare('SELECT stage FROM oauth_sessions WHERE state = ?1').bind(state).first();
    return current?.stage === 'ready' ? completedPage() : callbackInProgress();
  }
  async function finish(stage, errorCode) {
    await env.DB.prepare(
      'UPDATE oauth_sessions SET stage = ?1, error_code = ?2, expires_at = ?3 WHERE session_id = ?4 AND state = ?5 AND stage = ?6'
    ).bind(stage, errorCode, nowSec + READY_TTL_SEC, session.session_id, state, processing).run();
  }

  if (oauthError) {
    await finish('denied', oauthError === 'access_denied' ? 'access_denied' : 'oauth_error');
    return htmlResponse(
      200,
      renderStatusPage('已取消授权', '您已取消 Google 授权，未对 Filer 进行任何更改。', '现在可以关闭此标签页。')
    );
  }

  const exchanged = await exchangeAuthCode(
    {
      clientId: env.GOOGLE_CLIENT_ID,
      clientSecret: env.GOOGLE_CLIENT_SECRET,
      redirectUri: callbackUrl(env),
      code,
    },
    fetchImpl
  ).catch(() => ({ ok: false, error: 'oauth_error' }));
  if (!exchanged.ok) {
    await finish('error', exchanged.error);
    return htmlResponse(502, renderStatusPage('授权换取失败', '未能完成 Google 令牌校验，请返回 Filer 重试。'));
  }

  const user = await fetchGoogleUserInfo(exchanged.accessToken, fetchImpl).catch(() => null);
  if (!user) {
    await finish('error', 'unverified_email');
    return htmlResponse(400, renderStatusPage('无法验证 Google 账号', '仅支持已验证邮箱的 Google 账号，请返回 Filer 重试。'));
  }

  if (session.stage === 'identity') {
    const allowed = await env.DB.prepare(
      'SELECT email, google_sub, status FROM allowed_users WHERE google_sub = ?1 OR email = ?2 LIMIT 1'
    )
      .bind(user.sub, user.email)
      .first();

    if (allowed && (allowed.status !== 'approved' || (allowed.google_sub && allowed.google_sub !== user.sub))) {
      await finish('denied', 'user_revoked');
      return htmlResponse(403, renderStatusPage('访问权限已停用', '该 Google 账号的受邀权限已被管理员停用，请联系管理员。'));
    }

    if (!allowed) {
      const existingReq = await env.DB.prepare('SELECT status FROM access_requests WHERE email = ?1')
        .bind(user.email)
        .first();
      await env.DB.prepare(
        `UPDATE oauth_sessions
         SET stage = 'pending_approval', verified_email = ?1, verified_sub = ?2, verified_name = ?3, expires_at = ?4
         WHERE session_id = ?5 AND stage = 'identity_processing'`
      )
        .bind(user.email, user.sub, user.name, nowSec + SESSION_TTL_SEC, session.session_id)
        .run();
      return htmlResponse(
        200,
        renderAccessRequestPage({
          email: user.email,
          sessionId: session.session_id,
          state: session.state,
          existingStatus: existingReq?.status ?? null,
        })
      );
    }

    // Approved user! Backfill google_sub if pre-approved by email and proceed directly to Drive scope (Stage B).
    const nowIso = new Date().toISOString();
    if (!allowed.google_sub) {
      const bound = await env.DB.prepare(
        `UPDATE allowed_users SET google_sub = ?1, updated_at = ?2
         WHERE email = ?3 AND status = 'approved' AND (google_sub IS NULL OR google_sub = ?1)`
      ).bind(user.sub, nowIso, allowed.email).run();
      if (!bound.meta.changes) {
        await finish('denied', 'user_revoked');
        return htmlResponse(403, renderStatusPage('授权已失效', '请返回 Filer 重新发起登录。'));
      }
    }

    const nextState = randomHex(24);
    await env.DB.prepare(
      `UPDATE oauth_sessions
       SET stage = 'drive', state = ?1, verified_email = ?2, verified_sub = ?3, verified_name = ?4, expires_at = ?5
       WHERE session_id = ?6 AND stage = 'identity_processing'`
    )
      .bind(nextState, allowed.email, user.sub, user.name, nowSec + SESSION_TTL_SEC, session.session_id)
      .run();

    const driveUrl = buildDriveAuthUrl({
      clientId: env.GOOGLE_CLIENT_ID,
      redirectUri: callbackUrl(env),
      state: nextState,
      loginHint: allowed.email,
    });
    return Response.redirect(driveUrl, 302);
  }

  if (session.stage === 'drive') {
    if (user.sub !== session.verified_sub) {
      await finish('denied', 'account_mismatch');
      return htmlResponse(403, renderStatusPage('Google 账号不一致', '请在授权确认步骤中保持使用同一个已批准的 Google 账号，返回 Filer 重试。'));
    }

    const grantedScopes = exchanged.scope.split(/\s+/).filter(Boolean);
    if (!grantedScopes.includes(DRIVE_SCOPE) || !exchanged.refreshToken) {
      await finish('error', !exchanged.refreshToken ? 'missing_refresh_token' : 'partial_scope');
      return htmlResponse(400, renderStatusPage('授权不完整', '未获得完整的 Google Drive 离线访问权限，请返回 Filer 重新授权并勾选全部权限。'));
    }

    const nowIso = new Date().toISOString();
    const sealed = await sealClaimPayload(session.client_ephemeral_pub_spki, session.session_id, {
      refreshToken: exchanged.refreshToken,
      accessToken: exchanged.accessToken,
      expiresIn: exchanged.expiresIn,
      subject: user.sub,
      email: session.verified_email || user.email,
    });

    // Derive the binding from Google's response, never from an account provided by the client.
    const tokenHash = await sha256Hex(exchanged.refreshToken);
    const [, ready] = await env.DB.batch([
      env.DB.prepare(
        `INSERT INTO device_grants
           (device_id, refresh_token_hash, user_email, google_sub, public_key_spki, device_label, created_at, last_used_at)
         SELECT s.device_id, ?1, u.email, u.google_sub, s.device_public_key_spki, s.device_label, ?2, ?2
         FROM oauth_sessions s
         JOIN allowed_users u ON u.email = s.verified_email AND u.google_sub = s.verified_sub
         WHERE s.session_id = ?3 AND s.stage = 'drive_processing' AND s.verified_sub = ?4 AND u.status = 'approved'
         ON CONFLICT(device_id, refresh_token_hash) DO UPDATE SET
           last_used_at = excluded.last_used_at, revoked = 0
         WHERE device_grants.google_sub = excluded.google_sub
           AND device_grants.user_email = excluded.user_email
           AND device_grants.public_key_spki = excluded.public_key_spki`
      ).bind(tokenHash, nowIso, session.session_id, user.sub),
      env.DB.prepare(
        `UPDATE oauth_sessions
         SET stage = 'ready', encrypted_payload = ?1, expires_at = ?2
         WHERE session_id = ?3 AND stage = 'drive_processing' AND EXISTS (
           SELECT 1 FROM device_grants g
           JOIN allowed_users u ON u.email = g.user_email AND u.google_sub = g.google_sub
           WHERE g.device_id = oauth_sessions.device_id AND g.refresh_token_hash = ?4
             AND g.public_key_spki = oauth_sessions.device_public_key_spki
             AND g.google_sub = oauth_sessions.verified_sub AND g.user_email = oauth_sessions.verified_email
             AND g.revoked = 0 AND u.status = 'approved'
         )`
      ).bind(JSON.stringify(sealed), nowSec + READY_TTL_SEC, session.session_id, tokenHash),
    ]);
    if (!ready.meta.changes) {
      await finish('denied', 'user_revoked');
      return htmlResponse(403, renderStatusPage('授权已失效', '请返回 Filer 重新发起登录。'));
    }

    return completedPage();
  }

  return htmlResponse(400, renderStatusPage('授权会话已完成或无效', '请返回 Filer 查看状态或重新发起登录。'));
}

async function handleRequestAccess(request, env) {
  if (request.method !== 'POST') return htmlResponse(405, renderStatusPage('方法不支持', '请从申请页面提交表单。'));
  if (!requireOrigin(request, env)) return htmlResponse(403, renderStatusPage('来源校验失败', '请从原申请页面直接提交。'));

  const ip = getClientIp(request);
  if (!(await checkRateLimit(env, 'req_access', ip, 6))) {
    return htmlResponse(429, renderStatusPage('请求过于频繁', '请稍后再试。'));
  }

  const body = await readBoundedText(request, 4096);
  if (body.error) return htmlResponse(body.error, renderStatusPage('表单内容过大', '请精简说明后重试。'));
  const form = new URLSearchParams(body.text);
  const sessionId = (form.get('session_id') || '').trim();
  const state = (form.get('state') || '').trim();
  const note = (form.get('note') || '').trim().slice(0, 200);

  if (!UUID_RE.test(sessionId) || !/^[a-f0-9]{48}$/.test(state)) {
    return htmlResponse(400, renderStatusPage('申请参数无效', '请返回 Filer 重新点击「登录 Google Drive」。'));
  }

  const nowSec = Math.floor(Date.now() / 1000);
  const session = await env.DB.prepare(
    'SELECT session_id, stage, verified_email, verified_sub, verified_name, expires_at FROM oauth_sessions WHERE session_id = ?1 AND state = ?2'
  )
    .bind(sessionId, state)
    .first();

  if (!session || session.expires_at <= nowSec || session.stage !== 'pending_approval' || !session.verified_email || !session.verified_sub) {
    return htmlResponse(400, renderStatusPage('申请会话已过期', '请返回 Filer 重新点击「登录 Google Drive」。'));
  }

  const nowIso = new Date().toISOString();
  await env.DB.prepare(
    `INSERT INTO access_requests (email, google_sub, display_name, note, status, requested_at, reviewed_at)
     VALUES (?1, ?2, ?3, ?4, 'pending', ?5, NULL)
     ON CONFLICT(email) DO UPDATE SET
       google_sub = excluded.google_sub,
       display_name = excluded.display_name,
       note = excluded.note,
       status = 'pending',
       requested_at = excluded.requested_at,
       reviewed_at = NULL`
  )
    .bind(session.verified_email, session.verified_sub, session.verified_name || '', note, nowIso)
    .run();

  return htmlResponse(
    200,
    renderStatusPage(
      '申请已提交',
      `已提交 ${session.verified_email} 的使用申请，等待管理员审批。`,
      '审批通过后回到 Filer 重新点击「登录 Google Drive」即可在任意客户端直接使用，现在可以关闭此标签页。'
    )
  );
}

async function handleOAuthClaim(request, env) {
  if (request.method !== 'POST') return jsonResponse(405);
  const body = await readBoundedText(request, 2048);
  if (body.error) return jsonResponse(body.error);
  let input;
  try {
    input = JSON.parse(body.text);
  } catch {
    return jsonResponse(400, { error: 'invalid_json' });
  }

  const sessionId = typeof input?.sessionId === 'string' ? input.sessionId.trim() : '';
  const claimSecret = typeof input?.claimSecret === 'string' ? input.claimSecret.trim() : '';
  if (!UUID_RE.test(sessionId) || !/^[a-f0-9]{64}$/i.test(claimSecret)) {
    return jsonResponse(400, { error: 'invalid_params' });
  }

  const secretHash = await sha256Hex(claimSecret);
  const nowSec = Math.floor(Date.now() / 1000);
  const session = await env.DB.prepare('SELECT * FROM oauth_sessions WHERE session_id = ?1')
    .bind(sessionId)
    .first();

  if (!session || session.expires_at <= nowSec || !timingSafeEqualHex(secretHash, session.claim_secret_hash)) {
    return jsonResponse(404, { error: 'session_not_found' });
  }

  if (['identity', 'drive', 'identity_processing', 'drive_processing'].includes(session.stage)) {
    return jsonResponse(200, { status: 'pending' });
  }

  if (session.stage === 'pending_approval') {
    const reqRow = session.verified_email
      ? await env.DB.prepare('SELECT status FROM access_requests WHERE email = ?1')
          .bind(session.verified_email)
          .first()
      : null;
    return jsonResponse(200, {
      status: 'pending_approval',
      email: session.verified_email,
      requestSubmitted: reqRow?.status === 'pending',
    });
  }

  if (session.stage === 'denied' || session.stage === 'error') {
    await env.DB.prepare('DELETE FROM oauth_sessions WHERE session_id = ?1').bind(sessionId).run();
    return jsonResponse(200, { status: session.stage, error: session.error_code || 'authorization_failed' });
  }

  if (session.stage === 'ready') {
    const deleted = await env.DB.prepare(
      "DELETE FROM oauth_sessions WHERE session_id = ?1 AND stage = 'ready' RETURNING encrypted_payload"
    )
      .bind(sessionId)
      .first();
    if (!deleted?.encrypted_payload) return jsonResponse(404, { error: 'already_claimed' });
    return jsonResponse(200, { status: 'ready', encrypted: JSON.parse(deleted.encrypted_payload) });
  }

  return jsonResponse(404, { error: 'invalid_state' });
}

async function handleOAuthRefresh(request, env, fetchImpl) {
  if (request.method !== 'POST') return jsonResponse(405);
  if (!googleConfigured(env)) return jsonResponse(503, { error: 'google_not_configured' });

  const deviceId = (request.headers.get('x-filer-device-id') || '').trim();
  const tsRaw = (request.headers.get('x-filer-timestamp') || '').trim();
  const sigB64 = (request.headers.get('x-filer-signature') || '').trim();

  if (!UUID_RE.test(deviceId) || !/^\d{9,12}$/.test(tsRaw) || !sigB64) {
    return jsonResponse(401, { error: 'missing_device_auth' });
  }
  const ts = Number(tsRaw);
  const nowSec = Math.floor(Date.now() / 1000);
  if (Math.abs(nowSec - ts) > CLOCK_SKEW_SEC) {
    return jsonResponse(401, { error: 'clock_skew' });
  }

  const body = await readBoundedText(request, 8192);
  if (body.error) return jsonResponse(body.error);

  let input;
  try {
    input = JSON.parse(body.text);
  } catch {
    return jsonResponse(400, { error: 'invalid_json' });
  }
  const refreshToken = typeof input?.refreshToken === 'string' ? input.refreshToken.trim() : '';
  if (!refreshToken || refreshToken.length > 4096) {
    return jsonResponse(400, { error: 'missing_refresh_token' });
  }

  const tokenHash = await sha256Hex(refreshToken);
  const grant = await env.DB.prepare(
    `SELECT g.public_key_spki, g.revoked, u.status AS user_status
     FROM device_grants g
     JOIN allowed_users u ON u.email = g.user_email AND u.google_sub = g.google_sub
     WHERE g.device_id = ?1 AND g.refresh_token_hash = ?2`
  )
    .bind(deviceId, tokenHash)
    .first();

  if (!grant) return jsonResponse(401, { error: 'invalid_grant' });
  const bodyHash = await sha256Hex(body.text);
  const signingInput = `${tsRaw}\nPOST\n/oauth/google/refresh\n${bodyHash}`;
  const validSig = await verifyDeviceSignature(grant.public_key_spki, sigB64, signingInput);
  if (!validSig) return jsonResponse(401, { error: 'invalid_signature' });
  if (grant.revoked || grant.user_status !== 'approved') {
    return jsonResponse(403, { error: 'invalid_grant', reason: 'access_revoked' });
  }

  if (!(await checkRateLimit(env, 'refresh', deviceId, Number(env.REFRESH_PER_MINUTE ?? 30)))) {
    return jsonResponse(429, { error: 'rate_limited' });
  }

  const refreshed = await refreshGoogleAccessToken(
    {
      clientId: env.GOOGLE_CLIENT_ID,
      clientSecret: env.GOOGLE_CLIENT_SECRET,
      refreshToken,
    },
    fetchImpl
  );

  if (!refreshed.ok) {
    if (refreshed.error === 'invalid_grant') {
      return jsonResponse(401, { error: 'invalid_grant' });
    }
    return jsonResponse(502, { error: refreshed.error });
  }

  // A revocation while Google was processing the refresh must also suppress delivery.
  const active = await env.DB.prepare(
    `UPDATE device_grants SET last_used_at = ?1
     WHERE device_id = ?2 AND refresh_token_hash = ?3 AND revoked = 0
       AND EXISTS (SELECT 1 FROM allowed_users u WHERE u.email = device_grants.user_email
                   AND u.google_sub = device_grants.google_sub AND u.status = 'approved')`
  ).bind(new Date().toISOString(), deviceId, tokenHash).run();
  if (!active.meta.changes) return jsonResponse(403, { error: 'invalid_grant', reason: 'access_revoked' });

  return jsonResponse(200, {
    access_token: refreshed.accessToken,
    expires_in: refreshed.expiresIn,
    token_type: refreshed.tokenType,
  });
}

async function handleAdminApi(request, env, path) {
  const sessionHash = await verifyAdminSession(request, env);
  const human = Boolean(sessionHash);

  if (request.method === 'GET') {
    if (!human) return jsonResponse(401);
    if (path === 'overview') {
      const [{ results: requests }, { results: users }] = await Promise.all([
        env.DB.prepare(
          "SELECT email, google_sub, display_name, note, requested_at FROM access_requests WHERE status = 'pending' ORDER BY requested_at DESC"
        ).all(),
        env.DB.prepare(
          `SELECT u.email, u.google_sub, u.status, u.note, u.approved_at,
                  (SELECT COUNT(DISTINCT g.device_id) FROM device_grants g
                   WHERE g.user_email = u.email AND g.google_sub = u.google_sub AND g.revoked = 0) AS device_count
           FROM allowed_users u
           ORDER BY u.status ASC, u.approved_at DESC`
        ).all(),
      ]);
      const approvedCount = users.filter(u => u.status === 'approved').length;
      return jsonResponse(200, {
        approvedCount,
        maxApprovedUsers: Number(env.MAX_APPROVED_USERS ?? 100),
        requests,
        users,
      });
    }
    return jsonResponse(404);
  }

  if (request.method !== 'POST') return jsonResponse(405);
  if (!requireOrigin(request, env)) return jsonResponse(403, { error: 'bad_origin' });

  const body = await readBoundedText(request, 4096);
  if (body.error) return jsonResponse(body.error);
  let input = {};
  if (body.text) {
    try {
      input = JSON.parse(body.text);
    } catch {
      return jsonResponse(400, { error: 'invalid_json' });
    }
  }

  if (path === 'login') {
    const ip = getClientIp(request);
    if (!(await checkRateLimit(env, 'admin_auth', ip, Number(env.AUTH_PER_MINUTE ?? 6)))) {
      return jsonResponse(429, { error: 'rate_limited' });
    }
    if (input?.username !== 'admin' || typeof input?.password !== 'string') return jsonResponse(401);
    const verified = await verifyAdminPassword(env, input.password);
    if (!verified) return jsonResponse(401);
    const token = randomHex(32);
    const hash = await sha256Hex(token);
    const nowSec = Math.floor(Date.now() / 1000);
    await env.DB.batch([
      env.DB.prepare('DELETE FROM admin_sessions WHERE expires_at <= ?1').bind(nowSec),
      env.DB.prepare('INSERT INTO admin_sessions (token_hash, expires_at) VALUES (?1, ?2)').bind(
        hash,
        nowSec + ADMIN_SESSION_TTL_SEC
      ),
    ]);
    return jsonResponse(200, {}, { 'Set-Cookie': buildAdminCookie(token, ADMIN_SESSION_TTL_SEC) });
  }

  if (!human) return jsonResponse(401);

  if (path === 'logout') {
    await env.DB.prepare('DELETE FROM admin_sessions WHERE token_hash = ?1').bind(sessionHash).run();
    return jsonResponse(200, {}, { 'Set-Cookie': buildAdminCookie('', 0) });
  }

  if (path === 'password') {
    const cur = input?.password;
    const next = input?.newPassword;
    if (typeof cur !== 'string' || typeof next !== 'string' || next.length < 12 || next.length > 128 || !next.trim() || cur === next) {
      return jsonResponse(400, { error: 'invalid_password' });
    }
    if (!(await verifyAdminPassword(env, cur))) return jsonResponse(403, { error: 'wrong_password' });
    const salt = randomHex(16);
    const hash = await derivePasswordHash(next, salt, PBKDF2_ITERATIONS);
    await env.DB.batch([
      env.DB.prepare('UPDATE admin_auth SET password_hash = ?1, salt = ?2, iterations = ?3, updated_at = ?4 WHERE id = 1').bind(
        hash,
        salt,
        PBKDF2_ITERATIONS,
        new Date().toISOString()
      ),
      env.DB.prepare('DELETE FROM admin_sessions'),
    ]);
    return jsonResponse(200, {}, { 'Set-Cookie': buildAdminCookie('', 0) });
  }

  const email = typeof input?.email === 'string' ? input.email.trim().toLowerCase() : '';
  if (!EMAIL_RE.test(email) || email.length > 254) return jsonResponse(400, { error: 'invalid_email' });
  const nowIso = new Date().toISOString();

  if (path === 'requests/approve' || path === 'users/add') {
    const existing = await env.DB.prepare('SELECT status FROM allowed_users WHERE email = ?1').bind(email).first();
    if (!existing || existing.status !== 'approved') {
      const countRow = await env.DB.prepare("SELECT COUNT(*) AS cnt FROM allowed_users WHERE status = 'approved'").first();
      if ((countRow?.cnt ?? 0) >= Number(env.MAX_APPROVED_USERS ?? 100)) {
        return jsonResponse(409, { error: 'user_limit_reached' });
      }
    }
    const reqRow = await env.DB.prepare('SELECT google_sub, note FROM access_requests WHERE email = ?1').bind(email).first();
    const note = typeof input?.note === 'string' && input.note.trim()
      ? input.note.trim().slice(0, 200)
      : reqRow?.note ?? '';
    await env.DB.batch([
      env.DB.prepare(
        `INSERT INTO allowed_users (email, google_sub, status, note, approved_at, updated_at)
         VALUES (?1, ?2, 'approved', ?3, ?4, ?4)
         ON CONFLICT(email) DO UPDATE SET
           google_sub = COALESCE(allowed_users.google_sub, excluded.google_sub),
           status = 'approved',
           note = CASE WHEN excluded.note <> '' THEN excluded.note ELSE allowed_users.note END,
           updated_at = excluded.updated_at`
      ).bind(email, reqRow?.google_sub ?? null, note, nowIso),
      env.DB.prepare("UPDATE access_requests SET status = 'approved', reviewed_at = ?1 WHERE email = ?2").bind(nowIso, email),
    ]);
    return jsonResponse(200, { email, status: 'approved' });
  }

  if (path === 'requests/reject') {
    await env.DB.prepare("UPDATE access_requests SET status = 'rejected', reviewed_at = ?1 WHERE email = ?2")
      .bind(nowIso, email)
      .run();
    return jsonResponse(200, { email, status: 'rejected' });
  }

  if (path === 'users/revoke') {
    await env.DB.batch([
      env.DB.prepare("UPDATE allowed_users SET status = 'revoked', updated_at = ?1 WHERE email = ?2").bind(nowIso, email),
      env.DB.prepare('UPDATE device_grants SET revoked = 1 WHERE user_email = ?1').bind(email),
      env.DB.prepare("DELETE FROM oauth_sessions WHERE verified_email = ?1 AND stage IN ('drive', 'drive_processing', 'ready')").bind(email),
    ]);
    return jsonResponse(200, { email, status: 'revoked' });
  }

  return jsonResponse(404);
}

async function cleanupExpired(env) {
  const nowSec = Math.floor(Date.now() / 1000);
  const nowMin = Math.floor(Date.now() / 60_000);
  await env.DB.batch([
    env.DB.prepare('DELETE FROM oauth_sessions WHERE expires_at <= ?1').bind(nowSec),
    env.DB.prepare('DELETE FROM admin_sessions WHERE expires_at <= ?1').bind(nowSec),
    env.DB.prepare('DELETE FROM rate_limits WHERE window_min < ?1').bind(nowMin - 10),
  ]);
}

export function createHandler(fetchImpl = fetch) {
  return {
    async fetch(request, env) {
      try {
        const url = new URL(request.url);
        if (url.pathname === '/' && request.method === 'GET') {
          return htmlResponse(200, renderHomePage());
        }
        if (url.pathname === '/privacy' && request.method === 'GET') {
          return htmlResponse(200, renderPrivacyPage());
        }
        if (url.pathname === '/health' && request.method === 'GET') {
          return jsonResponse(200, { ok: true, googleConfigured: googleConfigured(env) });
        }
        if (url.pathname === '/admin' || url.pathname === '/admin/') {
          if (request.method !== 'GET') return htmlResponse(405, renderStatusPage('方法不支持', ''));
          return htmlResponse(200, renderAdminPage(), { allowSelfScript: true });
        }
        if (url.pathname === '/admin/app.js' && request.method === 'GET') {
          return new Response(ADMIN_APP_JS, {
            status: 200,
            headers: {
              'Content-Type': 'text/javascript; charset=utf-8',
              'Cache-Control': 'no-store',
              'X-Content-Type-Options': 'nosniff',
            },
          });
        }
        if (url.pathname.startsWith('/admin/api/')) {
          return await handleAdminApi(request, env, url.pathname.slice('/admin/api/'.length));
        }
        if (url.pathname === '/oauth/google/start') {
          return await handleOAuthStart(request, env);
        }
        if (url.pathname === '/oauth/google/callback') {
          return await handleOAuthCallback(request, env, url, fetchImpl);
        }
        if (url.pathname === '/oauth/google/request-access') {
          return await handleRequestAccess(request, env);
        }
        if (url.pathname === '/oauth/google/claim') {
          return await handleOAuthClaim(request, env);
        }
        if (url.pathname === '/oauth/google/refresh') {
          return await handleOAuthRefresh(request, env, fetchImpl);
        }
        return jsonResponse(404);
      } catch {
        return jsonResponse(503);
      }
    },
    async scheduled(_controller, env, ctx) {
      ctx.waitUntil(cleanupExpired(env));
    },
  };
}

export default createHandler();
