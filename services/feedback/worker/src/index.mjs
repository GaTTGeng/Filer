import {
  PBKDF2_ITERATIONS,
  decryptBytes,
  decryptJson,
  derivePasswordHash,
  encryptBytes,
  encryptJson,
  importAesKey,
  randomBase64Url,
  randomHex,
  sha256Hex,
  timingSafeEqualHex,
} from './crypto.mjs';
import {
  CATEGORIES,
  MAX_REQUEST_BYTES,
  STATUSES,
  UUID_RE,
  validateFeedbackForm,
} from './validate.mjs';
import { runDomainAutoRenew } from './renew.mjs';

const COOKIE_NAME = '__Secure-FilerInbox';
const SESSION_LIFETIME_SEC = 8 * 3600;
const INBOX_PREFIX = '/filer/inbox/api/';
const MAX_ADMIN_BODY = 4096;
const MAX_NOTES_LENGTH = 2000;
// Each UTF-16 code unit can occupy six bytes in escaped JSON, plus the status and envelope.
const MAX_STATUS_BODY = MAX_NOTES_LENGTH * 6 + 256;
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

function buildSessionCookie(token, maxAge) {
  return `${COOKIE_NAME}=${token}; Path=/; HttpOnly; Secure; SameSite=Strict; Max-Age=${maxAge}`;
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

async function readBoundedBytes(request, limit) {
  const lenHeader = request.headers.get('content-length');
  if (lenHeader !== null) {
    const declared = Number(lenHeader);
    if (!Number.isFinite(declared) || declared < 0) return { error: 400 };
    if (declared > limit) return { error: 413 };
  }
  if (!request.body) return { bytes: new Uint8Array(0) };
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
  const out = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    out.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return { bytes: out };
}

function getClientIp(request) {
  return (
    request.headers.get('cf-connecting-ip') ||
    request.headers.get('x-real-ip') ||
    'unknown'
  );
}

async function checkRateLimit(env, scope, ip, limitPerMinute) {
  const nowMin = Math.floor(Date.now() / 60_000);
  const bucketKey = `${scope}:${await sha256Hex(`${env.FEEDBACK_ENC_KEY}:${ip}`)}`;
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

  if (Math.random() < 0.05) {
    await env.DB.prepare('DELETE FROM rate_limits WHERE window_min < ?1')
      .bind(nowMin - 10)
      .run()
      .catch(() => {});
  }
  return (row?.count ?? 0) <= limitPerMinute;
}

async function resetRateLimit(env, scope, ip) {
  const bucketKey = `${scope}:${await sha256Hex(`${env.FEEDBACK_ENC_KEY}:${ip}`)}`;
  await env.DB.prepare('DELETE FROM rate_limits WHERE bucket_key = ?1').bind(bucketKey).run();
}

async function verifyAdminSession(request, env) {
  const raw = parseCookie(request.headers.get('cookie'), COOKIE_NAME);
  if (!/^[a-f0-9]{64}$/.test(raw)) return null;
  const tokenHash = await sha256Hex(raw);
  const nowSec = Math.floor(Date.now() / 1000);
  const row = await env.DB.prepare(
    'SELECT token_hash, expires_at FROM admin_sessions WHERE token_hash = ?1'
  )
    .bind(tokenHash)
    .first();
  if (!row || row.expires_at <= nowSec) {
    if (row) {
      await env.DB.prepare('DELETE FROM admin_sessions WHERE token_hash = ?1').bind(tokenHash).run();
    }
    return null;
  }
  return tokenHash;
}

async function verifyBearerToken(request, env) {
  const auth = request.headers.get('authorization');
  if (!auth || !auth.startsWith('Bearer ')) return false;
  const token = auth.slice(7);
  if (!token || token.length > 256) return false;
  const digest = await sha256Hex(token);
  const row = await env.DB.prepare('SELECT digest FROM api_tokens WHERE digest = ?1')
    .bind(digest)
    .first();
  return Boolean(row && timingSafeEqualHex(digest, row.digest));
}

function checkOrigin(request, env) {
  const expected = env.ALLOWED_ORIGIN;
  if (!expected) return false;
  const origin = request.headers.get('origin');
  if (!origin) return false;
  return expected.split(',').some(item => item.trim() === origin);
}

async function verifyAdminPassword(env, password) {
  const row = await env.DB.prepare(
    'SELECT password_hash, salt, iterations FROM admin_auth WHERE id = 1'
  ).first();
  if (!row) return null;
  const derived = await derivePasswordHash(password, row.salt, row.iterations);
  if (!timingSafeEqualHex(derived, row.password_hash)) return null;
  return row;
}

async function handleSubmitFeedback(request, env) {
  if (request.method !== 'POST') return jsonResponse(405);
  const ct = request.headers.get('content-type') ?? '';
  if (!/^application\/json(?:;\s*charset=utf-8)?$/i.test(ct) || request.headers.get('content-encoding')) {
    return jsonResponse(415);
  }

  const perMinute = Number(env.FEEDBACK_PER_MINUTE ?? 5);
  const ip = getClientIp(request);
  if (!(await checkRateLimit(env, 'submit', ip, perMinute))) {
    return jsonResponse(429);
  }

  const bodyRead = await readBoundedBytes(request, MAX_REQUEST_BYTES);
  if (bodyRead.error) return jsonResponse(bodyRead.error);

  let parsed;
  try {
    parsed = JSON.parse(utf8Fatal.decode(bodyRead.bytes));
  } catch {
    return jsonResponse(400);
  }

  const validated = validateFeedbackForm(parsed);
  if (!validated) return jsonResponse(400);

  const aesKey = await importAesKey(env.FEEDBACK_ENC_KEY);
  const id = crypto.randomUUID();
  const receivedAt = new Date().toISOString();
  const dayPrefix = receivedAt.slice(0, 10).replace(/-/g, '/');

  const payload = { body: validated.body };
  if (validated.contact !== undefined) payload.contact = validated.contact;
  if (validated.errorMessage !== undefined) payload.errorMessage = validated.errorMessage;
  if (validated.environment !== undefined) payload.environment = validated.environment;
  if (validated.capture !== undefined) payload.capture = validated.capture;
  if (validated.exceptionContext !== undefined) payload.exceptionContext = validated.exceptionContext;
  if (validated.diagnostics !== undefined) payload.diagnostics = validated.diagnostics;

  const payloadEnc = await encryptJson(aesKey, id, payload);

  const uploadedKeys = [];
  const attachmentRows = [];
  try {
    for (let idx = 0; idx < validated.attachments.length; idx++) {
      const att = validated.attachments[idx];
      const ext = att.type === 'image/png' ? 'png' : 'txt';
      const r2Key = `${dayPrefix}/${id}/${idx}.${ext}.enc`;
      const encrypted = await encryptBytes(aesKey, `${id}:att:${idx}`, att.bytes);
      await env.BUCKET.put(r2Key, encrypted, {
        httpMetadata: { contentType: 'application/octet-stream' },
      });
      uploadedKeys.push(r2Key);
      attachmentRows.push({ idx, mimeType: att.type, sizeBytes: att.bytes.length, r2Key });
    }

    const statements = [
      env.DB.prepare(
        `INSERT INTO feedback (id, received_at, category, status, attachment_count, diagnostic_count, payload_enc)
         VALUES (?1, ?2, ?3, 'open', ?4, ?5, ?6)`
      ).bind(
        id,
        receivedAt,
        validated.category,
        attachmentRows.length,
        validated.diagnostics?.length ?? 0,
        payloadEnc
      ),
      ...attachmentRows.map(att =>
        env.DB.prepare(
          `INSERT INTO attachments (feedback_id, idx, mime_type, size_bytes, r2_key)
           VALUES (?1, ?2, ?3, ?4, ?5)`
        ).bind(id, att.idx, att.mimeType, att.sizeBytes, att.r2Key)
      ),
    ];

    await env.DB.batch(statements);
    return jsonResponse(201, { id });
  } catch {
    if (uploadedKeys.length > 0) {
      await Promise.allSettled(uploadedKeys.map(key => env.BUCKET.delete(key)));
    }
    return jsonResponse(503);
  }
}

async function handleInbox(request, env, url) {
  const path = url.pathname.slice(INBOX_PREFIX.length);
  const adminSessionHash = await verifyAdminSession(request, env);
  const human = Boolean(adminSessionHash);

  if (request.method === 'POST') {
    if (!checkOrigin(request, env)) return jsonResponse(403);
    const ct = request.headers.get('content-type') ?? '';
    if (!/^application\/json(?:;\s*charset=utf-8)?$/i.test(ct)) return jsonResponse(415);

    if (path === 'logout') {
      if (!human) return jsonResponse(401);
      await env.DB.prepare('DELETE FROM admin_sessions WHERE token_hash = ?1')
        .bind(adminSessionHash)
        .run();
      return jsonResponse(200, {}, { 'Set-Cookie': buildSessionCookie('', 0) });
    }

    if (path === 'domains/check') {
      if (!human) return jsonResponse(401);
      const summary = await runDomainAutoRenew(env);
      return jsonResponse(200, summary);
    }

    const statusMatch = /^recent\/([a-f0-9-]{36})\/status$/.exec(path);
    if (statusMatch && UUID_RE.test(statusMatch[1])) {
      if (!human) return jsonResponse(401);
      const bodyRead = await readBoundedBytes(request, MAX_STATUS_BODY);
      if (bodyRead.error) return jsonResponse(bodyRead.error);
      let input;
      try {
        input = JSON.parse(utf8Fatal.decode(bodyRead.bytes));
      } catch {
        return jsonResponse(400);
      }
      if (!input || typeof input !== 'object' || Array.isArray(input)) return jsonResponse(400);
      const id = statusMatch[1];
      const existing = await env.DB.prepare('SELECT id, status, notes_enc FROM feedback WHERE id = ?1')
        .bind(id)
        .first();
      if (!existing) return jsonResponse(404);

      const nextStatus = input.status ?? existing.status;
      if (!STATUSES.includes(nextStatus)) return jsonResponse(400);

      let nextNotesEnc = existing.notes_enc;
      let nextNotes = null;
      const aesKey = await importAesKey(env.FEEDBACK_ENC_KEY);
      if ('notes' in input) {
        if (typeof input.notes !== 'string' || input.notes.length > MAX_NOTES_LENGTH || input.notes.includes('\0')) {
          return jsonResponse(400);
        }
        const trimmed = input.notes.trim();
        nextNotes = trimmed || null;
        nextNotesEnc = trimmed ? await encryptJson(aesKey, `${id}:notes`, { notes: trimmed }) : null;
      } else if (existing.notes_enc) {
        nextNotes = (await decryptJson(aesKey, `${id}:notes`, existing.notes_enc)).notes ?? null;
      }

      await env.DB.prepare('UPDATE feedback SET status = ?1, notes_enc = ?2 WHERE id = ?3')
        .bind(nextStatus, nextNotesEnc, id)
        .run();
      return jsonResponse(200, { id, status: nextStatus, notes: nextNotes });
    }

    const revokeMatch = /^keys\/([a-f0-9-]{36})\/revoke$/.exec(path);
    const isPasswordChange = path === 'password';
    const isCreateKey = path === 'keys';
    const isLogin = path === 'login';
    if (!isLogin && !isPasswordChange && !isCreateKey && !revokeMatch) return jsonResponse(404);
    if (!isLogin && !human) return jsonResponse(401);

    const ip = getClientIp(request);
    if (!(await checkRateLimit(env, 'auth', ip, Number(env.AUTH_PER_MINUTE ?? 6)))) {
      return jsonResponse(429);
    }

    const bodyRead = await readBoundedBytes(request, MAX_ADMIN_BODY);
    if (bodyRead.error) return jsonResponse(bodyRead.error);
    let input;
    try {
      input = JSON.parse(utf8Fatal.decode(bodyRead.bytes));
    } catch {
      return jsonResponse(400);
    }

    const denied = isLogin ? 401 : 403;
    if ((isLogin && input?.username !== 'admin') || typeof input?.password !== 'string') {
      return jsonResponse(denied);
    }

    const verified = await verifyAdminPassword(env, input.password);
    if (!verified) return jsonResponse(denied);
    await resetRateLimit(env, 'auth', ip);

    if (isPasswordChange) {
      const next = input.newPassword;
      if (
        typeof next !== 'string' ||
        next.length < 12 ||
        next.length > 128 ||
        !next.trim() ||
        next === input.password
      ) {
        return jsonResponse(400);
      }
      const nextSha = await sha256Hex(next);
      const tokenCollision = await env.DB.prepare('SELECT id FROM api_tokens WHERE digest = ?1')
        .bind(nextSha)
        .first();
      if (tokenCollision) return jsonResponse(400);

      const salt = randomHex(16);
      const passwordHash = await derivePasswordHash(next, salt, PBKDF2_ITERATIONS);
      await env.DB.batch([
        env.DB.prepare(
          'UPDATE admin_auth SET password_hash = ?1, salt = ?2, iterations = ?3, updated_at = ?4 WHERE id = 1'
        ).bind(passwordHash, salt, PBKDF2_ITERATIONS, new Date().toISOString()),
        env.DB.prepare('DELETE FROM admin_sessions'),
      ]);
      return jsonResponse(200, {}, { 'Set-Cookie': buildSessionCookie('', 0) });
    }

    if (revokeMatch) {
      if (!UUID_RE.test(revokeMatch[1])) return jsonResponse(404);
      const res = await env.DB.prepare('DELETE FROM api_tokens WHERE id = ?1')
        .bind(revokeMatch[1])
        .run();
      if ((res.meta?.changes ?? 0) === 0) return jsonResponse(404);
      return jsonResponse(200, {});
    }

    if (isCreateKey) {
      const name = typeof input.name === 'string' ? input.name.trim() : '';
      if (!name || name.length > 40 || /[\p{Cc}]/u.test(name)) return jsonResponse(400);
      const countRow = await env.DB.prepare('SELECT COUNT(*) AS cnt FROM api_tokens').first();
      if ((countRow?.cnt ?? 0) >= 20) return jsonResponse(429);
      const dup = await env.DB.prepare('SELECT id FROM api_tokens WHERE name = ?1').bind(name).first();
      if (dup) return jsonResponse(409);

      const token = 'fi_' + randomBase64Url(32);
      const id = crypto.randomUUID();
      const createdAt = new Date().toISOString();
      const prefix = token.slice(0, 11);
      const digest = await sha256Hex(token);
      await env.DB.prepare(
        'INSERT INTO api_tokens (id, name, prefix, digest, created_at) VALUES (?1, ?2, ?3, ?4, ?5)'
      )
        .bind(id, name, prefix, digest, createdAt)
        .run();
      return jsonResponse(201, { token, key: { id, name, prefix, createdAt } });
    }

    // Login: create new session
    const sessionToken = randomHex(32);
    const sessionHash = await sha256Hex(sessionToken);
    const nowSec = Math.floor(Date.now() / 1000);
    const expiresAt = nowSec + SESSION_LIFETIME_SEC;
    await env.DB.batch([
      env.DB.prepare('DELETE FROM admin_sessions WHERE expires_at <= ?1').bind(nowSec),
      env.DB.prepare('INSERT INTO admin_sessions (token_hash, expires_at) VALUES (?1, ?2)').bind(
        sessionHash,
        expiresAt
      ),
    ]);
    return jsonResponse(200, {}, { 'Set-Cookie': buildSessionCookie(sessionToken, SESSION_LIFETIME_SEC) });
  }

  if (request.method === 'DELETE') {
    if (human) {
      if (!checkOrigin(request, env)) return jsonResponse(403);
    } else if (!(await verifyBearerToken(request, env))) {
      return jsonResponse(401);
    }

    const attMatch = /^recent\/([a-f0-9-]{36})\/attachments\/(\d+)$/.exec(path);
    if (attMatch && UUID_RE.test(attMatch[1])) {
      const feedbackId = attMatch[1];
      const idx = Number(attMatch[2]);
      if (!Number.isSafeInteger(idx) || idx < 0 || idx >= 5) return jsonResponse(404);
      const attRow = await env.DB.prepare(
        'SELECT r2_key FROM attachments WHERE feedback_id = ?1 AND idx = ?2'
      )
        .bind(feedbackId, idx)
        .first();
      if (!attRow) return jsonResponse(404);

      await env.BUCKET.delete(attRow.r2_key);
      await env.DB.batch([
        env.DB.prepare('DELETE FROM attachments WHERE feedback_id = ?1 AND idx = ?2').bind(feedbackId, idx),
        env.DB.prepare(
          'UPDATE feedback SET attachment_count = (SELECT COUNT(*) FROM attachments WHERE feedback_id = ?1) WHERE id = ?1'
        ).bind(feedbackId),
      ]);
      const countRow = await env.DB.prepare('SELECT attachment_count FROM feedback WHERE id = ?1')
        .bind(feedbackId)
        .first();
      return jsonResponse(200, {
        id: feedbackId,
        idx,
        deleted: true,
        attachmentCount: countRow?.attachment_count ?? 0,
      });
    }

    if (path.startsWith('recent/')) {
      const id = path.slice('recent/'.length);
      if (!UUID_RE.test(id)) return jsonResponse(404);
      const existing = await env.DB.prepare('SELECT id FROM feedback WHERE id = ?1').bind(id).first();
      if (!existing) return jsonResponse(404);

      const { results: atts } = await env.DB.prepare(
        'SELECT r2_key FROM attachments WHERE feedback_id = ?1'
      )
        .bind(id)
        .all();

      if (atts.length > 0) {
        await Promise.all(atts.map(a => env.BUCKET.delete(a.r2_key)));
      }
      await env.DB.batch([
        env.DB.prepare('DELETE FROM attachments WHERE feedback_id = ?1').bind(id),
        env.DB.prepare('DELETE FROM feedback WHERE id = ?1').bind(id),
      ]);
      return jsonResponse(200, { id, deleted: true, deletedAttachments: atts.length });
    }

    return jsonResponse(404);
  }

  if (request.method !== 'GET') return jsonResponse(405);

  if (path === 'keys') {
    if (!human) return jsonResponse(401);
    const { results } = await env.DB.prepare(
      'SELECT id, name, prefix, created_at FROM api_tokens ORDER BY created_at DESC'
    ).all();
    return jsonResponse(200, {
      keys: results.map(r => ({ id: r.id, name: r.name, prefix: r.prefix, createdAt: r.created_at })),
    });
  }

  if (path === 'domains') {
    if (!human) return jsonResponse(401);
    const { results } = await env.DB.prepare(
      'SELECT domain, expires_at, days_remaining, last_checked_at, last_action, last_result FROM domain_renewals ORDER BY domain ASC'
    ).all();
    return jsonResponse(200, { domains: results });
  }

  if (!human && !(await verifyBearerToken(request, env))) {
    return jsonResponse(401);
  }

  const aesKey = await importAesKey(env.FEEDBACK_ENC_KEY);

  const attMatch = /^recent\/([a-f0-9-]{36})\/attachments\/(\d+)$/.exec(path);
  if (attMatch && UUID_RE.test(attMatch[1])) {
    const feedbackId = attMatch[1];
    const idx = Number(attMatch[2]);
    if (!Number.isSafeInteger(idx) || idx < 0 || idx >= 5) return jsonResponse(404);
    const attRow = await env.DB.prepare(
      'SELECT mime_type, r2_key FROM attachments WHERE feedback_id = ?1 AND idx = ?2'
    )
      .bind(feedbackId, idx)
      .first();
    if (!attRow) return jsonResponse(404);
    const obj = await env.BUCKET.get(attRow.r2_key);
    if (!obj) return jsonResponse(404);
    const plain = await decryptBytes(aesKey, `${feedbackId}:att:${idx}`, await obj.arrayBuffer());
    const ext = attRow.mime_type === 'image/png' ? 'png' : 'txt';
    const contentType = attRow.mime_type === 'text/plain' ? 'text/plain; charset=utf-8' : 'image/png';
    return new Response(plain, {
      status: 200,
      headers: {
        'Content-Type': contentType,
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff',
        'Referrer-Policy': 'no-referrer',
        'Content-Security-Policy': "default-src 'none'; sandbox",
        'Content-Disposition': `inline; filename="attachment-${idx}.${ext}"`,
      },
    });
  }

  if (path === 'recent') {
    const limitRaw = url.searchParams.get('limit') ?? '20';
    if (!/^(?:[1-9]\d?|100)$/.test(limitRaw)) return jsonResponse(400);
    const limit = Number(limitRaw);

    const category = url.searchParams.get('category');
    const status = url.searchParams.get('status');
    if (category && !CATEGORIES.includes(category)) return jsonResponse(400);
    if (status && !STATUSES.includes(status)) return jsonResponse(400);

    const clauses = [];
    const binds = [];
    if (category) {
      clauses.push(`category = ?${binds.length + 1}`);
      binds.push(category);
    }
    if (status) {
      clauses.push(`status = ?${binds.length + 1}`);
      binds.push(status);
    }
    const where = clauses.length ? `WHERE ${clauses.join(' AND ')}` : '';
    const sql = `SELECT id, received_at, category, status, attachment_count, diagnostic_count, payload_enc
                 FROM feedback ${where}
                 ORDER BY received_at DESC, id ASC
                 LIMIT ?${binds.length + 1}`;
    binds.push(limit + 1);

    const { results } = await env.DB.prepare(sql).bind(...binds).all();
    const hasMore = results.length > limit;
    const slice = hasMore ? results.slice(0, limit) : results;
    const items = [];
    let unreadable = 0;

    for (const row of slice) {
      try {
        const payload = await decryptJson(aesKey, row.id, row.payload_enc);
        items.push({
          id: row.id,
          receivedAt: row.received_at,
          category: row.category,
          status: row.status,
          body: payload.body,
          environment: payload.environment,
          exceptionContextCount: payload.exceptionContext?.length,
          attachmentCount: row.attachment_count,
          diagnosticCount: row.diagnostic_count,
        });
      } catch {
        unreadable++;
      }
    }
    return jsonResponse(200, { items, unreadable, hasMore });
  }

  if (path.startsWith('recent/')) {
    const id = path.slice('recent/'.length);
    if (!UUID_RE.test(id)) return jsonResponse(404);
    const row = await env.DB.prepare(
      `SELECT id, received_at, category, status, attachment_count, diagnostic_count, payload_enc, notes_enc
       FROM feedback WHERE id = ?1`
    )
      .bind(id)
      .first();
    if (!row) return jsonResponse(404);

    let payload;
    try {
      payload = await decryptJson(aesKey, row.id, row.payload_enc);
    } catch {
      return jsonResponse(503);
    }

    const result = {
      id: row.id,
      receivedAt: row.received_at,
      category: row.category,
      status: row.status,
      body: payload.body,
      attachmentCount: row.attachment_count,
      diagnosticCount: row.diagnostic_count,
    };
    if (payload.diagnostics !== undefined) result.diagnostics = payload.diagnostics;
    if (payload.environment !== undefined) result.environment = payload.environment;
    if (payload.errorMessage !== undefined) result.errorMessage = payload.errorMessage;
    if (payload.capture !== undefined) result.capture = payload.capture;
    if (payload.exceptionContext !== undefined) result.exceptionContext = payload.exceptionContext;
    if (payload.contact !== undefined) result.contact = payload.contact;
    if (row.notes_enc) {
      try {
        result.notes = (await decryptJson(aesKey, `${row.id}:notes`, row.notes_enc)).notes ?? null;
      } catch {
        result.notes = null;
      }
    } else {
      result.notes = null;
    }
    const { results: atts } = await env.DB.prepare(
      'SELECT idx, mime_type, size_bytes FROM attachments WHERE feedback_id = ?1 ORDER BY idx ASC'
    )
      .bind(row.id)
      .all();
    result.attachments = atts.map(a => ({
      idx: a.idx,
      mimeType: a.mime_type,
      sizeBytes: a.size_bytes,
    }));
    return jsonResponse(200, result);
  }

  return jsonResponse(404);
}

export default {
  async fetch(request, env) {
    try {
      const url = new URL(request.url);
      if (url.pathname === '/health' && request.method === 'GET') {
        return jsonResponse(200, { ok: true });
      }
      if (url.pathname === '/filer/feedback') {
        return await handleSubmitFeedback(request, env);
      }
      if (url.pathname.startsWith(INBOX_PREFIX)) {
        return await handleInbox(request, env, url);
      }
      return jsonResponse(404);
    } catch {
      return jsonResponse(503);
    }
  },
  async scheduled(_controller, env, ctx) {
    ctx.waitUntil(runDomainAutoRenew(env));
  },
};
