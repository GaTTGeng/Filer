import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { readFile } from 'node:fs/promises';
import { DatabaseSync } from 'node:sqlite';
import { test } from 'node:test';
import worker from '../src/index.mjs';
import { AREAS, MAX_REQUEST_BYTES, MiB } from '../src/validate.mjs';
import { runDomainAutoRenew } from '../src/renew.mjs';
import {
  PBKDF2_ITERATIONS,
  bytesToBase64,
  decryptBytes,
  decryptJson,
  derivePasswordHash,
  importAesKey,
  randomHex,
} from '../src/crypto.mjs';

const SCHEMA =
  (await readFile(new URL('../migrations/0001_init.sql', import.meta.url), 'utf8')) +
  '\n' +
  (await readFile(new URL('../migrations/0002_domain_renewals.sql', import.meta.url), 'utf8'));
const ORIGIN = 'https://filer-feedback-admin.pages.dev';
const ENVIRONMENT = { appVersion: '1.4.0-release.g0123456789ab', installScope: 'user', windowsVersion: '10.0.26100', architecture: 'x64' };
const CONTEXT = [
  { time: '2026-12-14T16:10:15Z', area: 'Storage', level: 'INF', event: 'google_authorized', anchor: false },
  { time: '2026-12-14T16:10:18Z', area: 'Storage', level: 'WRN', event: 'google_registration_failed', error: 'HttpRequestException', anchor: true },
];

// Minimal valid 1x1 PNG (67 bytes)
const VALID_PNG = new Uint8Array([
  0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
  0x00, 0x00, 0x00, 0x0d, 0x49, 0x48, 0x44, 0x52,
  0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
  0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
  0xde, 0x00, 0x00, 0x00, 0x0c, 0x49, 0x44, 0x41,
  0x54, 0x08, 0xd7, 0x63, 0xf8, 0xcf, 0xc0, 0x00,
  0x00, 0x03, 0x01, 0x01, 0x00, 0x18, 0xdd, 0x8d,
  0xb0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e,
  0x44, 0xae, 0x42, 0x60, 0x82,
]);

class MockD1Statement {
  constructor(db, sql, params = []) {
    this.db = db;
    this.sql = sql;
    this.params = params;
  }
  bind(...params) {
    return new MockD1Statement(this.db, this.sql, params);
  }
  async first() {
    const stmt = this.db.prepare(this.sql);
    const row = stmt.get(...this.params);
    return row ?? null;
  }
  async all() {
    const stmt = this.db.prepare(this.sql);
    return { results: stmt.all(...this.params) };
  }
  async run() {
    const stmt = this.db.prepare(this.sql);
    const info = stmt.run(...this.params);
    return { success: true, meta: { changes: Number(info.changes ?? 0) } };
  }
}

class MockD1Database {
  constructor() {
    this.sqlite = new DatabaseSync(':memory:');
    this.sqlite.exec('PRAGMA foreign_keys = ON;');
    this.sqlite.exec(SCHEMA);
    this.failNextBatch = false;
  }
  prepare(sql) {
    return new MockD1Statement(this.sqlite, sql);
  }
  async batch(statements) {
    if (this.failNextBatch) {
      this.failNextBatch = false;
      throw new Error('Simulated D1 failure');
    }
    this.sqlite.exec('BEGIN');
    try {
      const results = [];
      for (const s of statements) results.push(await s.run());
      this.sqlite.exec('COMMIT');
      return results;
    } catch (err) {
      this.sqlite.exec('ROLLBACK');
      throw err;
    }
  }
}

class MockR2Bucket {
  constructor() {
    this.objects = new Map();
    this.failNextDelete = false;
  }
  async put(key, value) {
    const bytes = value instanceof Uint8Array ? new Uint8Array(value) : new Uint8Array(value);
    this.objects.set(key, bytes);
  }
  async get(key) {
    const bytes = this.objects.get(key);
    if (!bytes) return null;
    return { arrayBuffer: async () => bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) };
  }
  async delete(key) {
    if (this.failNextDelete) {
      this.failNextDelete = false;
      throw new Error('Simulated R2 delete failure');
    }
    this.objects.delete(key);
  }
}

async function createEnv(opts = {}) {
  const db = new MockD1Database();
  const bucket = new MockR2Bucket();
  const encKey = randomHex(32);
  const adminPassword = opts.adminPassword ?? 'Initial-Admin-Password-2026!';
  if (!opts.skipAdmin) {
    const salt = randomHex(16);
    const hash = await derivePasswordHash(adminPassword, salt, PBKDF2_ITERATIONS);
    await db
      .prepare('INSERT INTO admin_auth (id, password_hash, salt, iterations, updated_at) VALUES (1, ?1, ?2, ?3, ?4)')
      .bind(hash, salt, PBKDF2_ITERATIONS, new Date().toISOString())
      .run();
  }

  return {
    env: {
      DB: db,
      BUCKET: bucket,
      FEEDBACK_ENC_KEY: encKey,
      ALLOWED_ORIGIN: ORIGIN,
      FEEDBACK_PER_MINUTE: String(opts.perMinute ?? 30),
      AUTH_PER_MINUTE: String(opts.authPerMinute ?? 6),
    },
    db,
    bucket,
    encKey,
    adminPassword,
  };
}

function makeRequest(path, { method = 'GET', body, headers = {}, ip = '203.0.113.10' } = {}) {
  const initHeaders = { 'cf-connecting-ip': ip, ...headers };
  let payload;
  if (body !== undefined) {
    payload = typeof body === 'string' ? body : JSON.stringify(body);
    if (!Object.keys(initHeaders).some(k => k.toLowerCase() === 'content-type')) {
      initHeaders['content-type'] = 'application/json; charset=utf-8';
    }
  }
  return new Request(`https://filer-feedback-api.gatt-filer.workers.dev${path}`, {
    method,
    headers: initHeaders,
    body: payload,
  });
}

function extractCookie(response) {
  const sc = response.headers.get('set-cookie') ?? '';
  return sc.split(';')[0];
}

test('POST /filer/feedback encrypts payload in D1 and attachments in R2', async () => {
  const { env, db, bucket, encKey } = await createEnv();
  const form = {
    category: 'bug',
    body: 'synthetic report body',
    contact: 'test@example.invalid',
    errorMessage: 'GATEWAY-403', environment: ENVIRONMENT, exceptionContext: CONTEXT,
    attachments: [
      { type: 'image/png', data: bytesToBase64(VALID_PNG) },
      { type: 'text/plain', data: Buffer.from('sample log note').toString('base64') },
    ],
    diagnostics: [{ day: '2026-12-14', area: 'Storage', level: 'ERR', count: 3 }],
  };

  const res = await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: form }), env);
  assert.equal(res.status, 201);
  const { id } = await res.json();
  assert.match(id, /^[a-f0-9-]{36}$/);

  const row = await db.prepare('SELECT * FROM feedback WHERE id = ?1').bind(id).first();
  assert.equal(row.category, 'bug');
  assert.equal(row.status, 'open');
  assert.equal(row.attachment_count, 2);
  assert.equal(row.diagnostic_count, 1);
  assert.equal(row.payload_enc.includes('synthetic report'), false);

  const aesKey = await importAesKey(encKey);
  const decrypted = await decryptJson(aesKey, id, row.payload_enc);
  assert.equal(decrypted.body, form.body);
  assert.equal(decrypted.contact, form.contact);
  assert.deepEqual(decrypted.diagnostics, form.diagnostics);
  assert.equal(decrypted.errorMessage, 'GATEWAY-403');
  assert.deepEqual(decrypted.environment, ENVIRONMENT);
  assert.deepEqual(decrypted.exceptionContext, CONTEXT);
  await assert.rejects(() => decryptJson(aesKey, 'wrong-id', row.payload_enc));

  assert.equal(bucket.objects.size, 2);
  for (const [key, bytes] of bucket.objects.entries()) {
    assert.equal(Buffer.from(bytes).includes('sample log note'), false);
    const idx = key.endsWith('0.png.enc') ? 0 : 1;
    const plain = await decryptBytes(aesKey, `${id}:att:${idx}`, bytes);
    if (idx === 0) assert.deepEqual(plain, VALID_PNG);
    else assert.equal(Buffer.from(plain).toString('utf8'), 'sample log note');
  }

  assert.equal((await worker.fetch(makeRequest('/filer/feedback'), env)).status, 405);
  assert.equal((await worker.fetch(makeRequest(`/filer/feedback/${id}`), env)).status, 404);
});

const CAPTURE = { version: 2, context: 'captured', history: 'empty' };
const TRACE = {
  time: '2026-12-15T08:37:42.305Z', area: 'Storage', event: 'gateway_request', level: 'WRN', anchor: true,
  operation: 'list', stage: 'response', outcome: 'failure', provider: 'google', route: 'proxy',
  target: 'api', error: 'quota', httpStatus: 403, elapsedMs: 125, trace: 1,
};

test('v2 preserves informational timelines and distinguishes missing diagnostics from truncated data', async () => {
  const { env, db, encKey } = await createEnv();
  const aesKey = await importAesKey(encKey);
  const info = { ...CONTEXT[0], area: 'Transfer', operation: 'transfer.updated',
    event: 'transfer', provider: 'nfs', stage: 'transfer', outcome: 'success', elapsedMs: 0 };
  for (const form of [
    { capture: CAPTURE, exceptionContext: [info] },
    { capture: CAPTURE, exceptionContext: [{ ...CONTEXT[1], area: 'Desktop', event: 'desktop_renderer',
      error: 'ProcessExited', previousRun: true }, info] },
    { capture: { version: 2, context: 'empty', history: 'unavailable' } },
    { capture: { version: 2, context: 'partial', history: 'partial' },
      exceptionContext: [TRACE, ...Array(63).fill(info)] },
  ]) {
    const res = await worker.fetch(makeRequest('/filer/feedback', {
      method: 'POST', body: { category: 'performance', body: 'test', attachments: [], ...form },
    }), env);
    assert.equal(res.status, 201);
    const { id } = await res.json();
    const row = await db.prepare('SELECT payload_enc FROM feedback WHERE id = ?1').bind(id).first();
    const decrypted = await decryptJson(aesKey, id, row.payload_enc);
    assert.deepEqual(decrypted.capture, form.capture);
    assert.deepEqual(decrypted.exceptionContext, form.exceptionContext);
  }
});

test('managed cloud authorization stages survive feedback ingestion and encrypted storage', async () => {
  const { env, db, encKey } = await createEnv();
  const start = {
    ...CONTEXT[0], event: 'cloud_authorization', operation: 'cloud.signInAndMount',
    stage: 'authorization_start', outcome: 'start', provider: 'quark', target: 'managed_gateway', trace: 1,
  };
  const failure = {
    ...CONTEXT[1], event: 'cloud_authorization', operation: 'quarkyun', stage: 'callback_validation',
    outcome: 'failure', error: 'nonce_mismatch', provider: 'quarkyun', route: 'quarkyun', trace: 1,
  };
  const request = exceptionContext => worker.fetch(makeRequest('/filer/feedback', {
    method: 'POST', body: { category: 'bug', body: 'test', attachments: [], capture: CAPTURE, exceptionContext },
  }), env);

  const exceptionContext = [start, failure];
  const res = await request(exceptionContext);
  assert.equal(res.status, 201);
  const { id } = await res.json();
  const row = await db.prepare('SELECT payload_enc FROM feedback WHERE id = ?1').bind(id).first();
  const record = await decryptJson(await importAesKey(encKey), id, row.payload_enc);
  assert.deepEqual(record.exceptionContext, exceptionContext);
  for (const injected of [
    { error: 'Bearer test-secret' }, { route: 'https://private.invalid/?nonce=test-secret' },
    { provider: 'private@example.invalid' }, { target: '/private-folder' }, { refreshToken: 'test-secret' },
  ]) {
    assert.equal((await request([start, { ...failure, ...injected }])).status, 400);
  }
});

test('v2 rejects injected text, unbounded metrics and invalid capture states', async () => {
  const { env } = await createEnv();
  const base = { category: 'bug', body: 'test', attachments: [], capture: CAPTURE, exceptionContext: [TRACE] };
  const invalidEvents = [
    { previousRun: true }, { path: 'C:\\private' }, { operation: 'local-file.txt' }, { target: 'https://private.invalid' },
    { route: '127.0.0.1' }, { provider: 'example@invalid' }, { error: 'Bearer synthetic' },
    { stage: 'unknownStage' }, { outcome: 'raw message' }, { area: 'other' }, { trace: '0123456789abcdef' },
    { trace: 65 }, { httpStatus: 600 }, { elapsedMs: -1 }, { elapsedMs: 600001 }, { httpStatus: 100.5 },
    { time: '2026-02-30T08:37:42.305Z' }, { anchor: false }, { level: 'INF' },
  ];
  for (const bad of [
    ...invalidEvents.map(value => ({ exceptionContext: [{ ...TRACE, ...value }] })),
    { exceptionContext: [TRACE, ...Array(64).fill(CONTEXT[0])] },
    { capture: { ...CAPTURE, context: 'empty' } }, { capture: { ...CAPTURE, history: 'captured' } },
    { capture: { ...CAPTURE, version: 3 } }, { capture: { ...CAPTURE, device: 'private' } },
  ]) {
    const res = await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: { ...base, ...bad } }), env);
    assert.equal(res.status, 400, JSON.stringify(bad));
  }
});

test('full timeline plus 3 days of counters and the 2 MiB attachment budget still fit', async () => {
  const { env } = await createEnv();
  const bytes = new Uint8Array(MiB);
  bytes.set(VALID_PNG);
  const attachment = { type: 'image/png', data: bytesToBase64(bytes) };
  const body = {
    category: 'bug', body: '例'.repeat(2000), errorMessage: '错'.repeat(500), environment: ENVIRONMENT,
    capture: { ...CAPTURE, history: 'captured' }, attachments: [attachment, attachment],
    exceptionContext: Array.from({ length: 64 }, (_, i) => ({
      ...TRACE, operation: 'cloud.gateway.updatePreferences', error: 'UnauthorizedAccessException',
      elapsedMs: 600000, trace: i + 1, anchor: i === 63,
    })),
    diagnostics: AREAS.flatMap(area => ['WRN', 'ERR', 'CRT'].flatMap(level =>
      ['2026-12-13', '2026-12-14', '2026-12-15'].map(day => ({ day, area, level, count: 10000 })))),
  };
  const serialized = JSON.stringify(body).replace(/[^\x00-\x7F]/g, c => '\\u' + c.charCodeAt(0).toString(16).padStart(4, '0'));
  assert.ok(Buffer.byteLength(serialized) < MAX_REQUEST_BYTES);
  const res = await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: serialized }), env);
  assert.equal(res.status, 201);
});

test('validation rejects malformed inputs and rolls back R2 objects on D1 failure', async () => {
  const { env, db, bucket } = await createEnv();
  const basic = { category: 'feature', body: 'ok', attachments: [] };
  for (const bad of [
    { body: '   ' },
    { body: 'x'.repeat(2001) },
    { category: 'invalid' },
    { contact: 'bad@@domain' },
    { diagnostics: [{ day: '2026-12-14', message: 'raw' }] },
    { extraField: 1 },
    { errorMessage: 'x'.repeat(501) },
    { errorMessage: 'Authorization: Bearer synthetic' },
    { environment: { ...ENVIRONMENT, deviceName: 'private-device' } },
    { environment: { ...ENVIRONMENT, appVersion: '1.4.0\n' } },
    { exceptionContext: [...CONTEXT, { ...CONTEXT[1], message: 'private log' }] },
    { exceptionContext: [...CONTEXT, CONTEXT[1]] },
    { exceptionContext: Array(12).fill(CONTEXT[0]).concat(CONTEXT[1]) },
    { attachments: [{ type: 'image/png', data: 'YQ==' }] },
    { attachments: [{ type: 'text/plain', data: '??' }] },
    { attachments: Array(6).fill({ type: 'text/plain', data: 'YQ==' }) },
  ]) {
    const res = await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: { ...basic, ...bad } }), env);
    assert.equal(res.status, 400);
  }

  const big = await worker.fetch(
    makeRequest('/filer/feedback', { method: 'POST', body: { ...basic, body: 'x'.repeat(3 * 1024 * 1024) } }),
    env
  );
  assert.equal(big.status, 413);

  db.failNextBatch = true;
  const failed = await worker.fetch(
    makeRequest('/filer/feedback', {
      method: 'POST',
      body: { ...basic, attachments: [{ type: 'text/plain', data: Buffer.from('rollback me').toString('base64') }] },
    }),
    env
  );
  assert.equal(failed.status, 503);
  assert.equal(bucket.objects.size, 0);
});

test('rate limits feedback submissions per IP', async () => {
  const { env } = await createEnv({ perMinute: 2 });
  const basic = { category: 'other', body: 'rate limit test', attachments: [] };
  assert.equal((await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: basic }), env)).status, 201);
  assert.equal((await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: basic }), env)).status, 201);
  assert.equal((await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: basic }), env)).status, 429);
  assert.equal(
    (await worker.fetch(makeRequest('/filer/feedback', { method: 'POST', body: basic, ip: '203.0.113.11' }), env)).status,
    201
  );
});

test('admin login, status/notes, attachment decrypt, API keys isolation, password change', async () => {
  const { env, adminPassword } = await createEnv();

  // Submit one feedback item with contact & PNG attachment
  const submitRes = await worker.fetch(
    makeRequest('/filer/feedback', {
      method: 'POST',
      body: {
        category: 'performance',
        body: 'scrolling slows down',
        errorMessage: 'GATEWAY-403', environment: ENVIRONMENT, capture: CAPTURE, exceptionContext: [CONTEXT[0], TRACE],
        contact: 'user@example.invalid',
        attachments: [{ type: 'image/png', data: bytesToBase64(VALID_PNG) }],
      },
    }),
    env
  );
  assert.equal(submitRes.status, 201);
  const { id } = await submitRes.json();

  // Unauthenticated access denied
  assert.equal((await worker.fetch(makeRequest('/filer/inbox/api/recent'), env)).status, 401);

  // Wrong origin rejected on POST
  assert.equal(
    (
      await worker.fetch(
        makeRequest('/filer/inbox/api/login', {
          method: 'POST',
          headers: { origin: 'https://evil.invalid' },
          body: { username: 'admin', password: adminPassword },
        }),
        env
      )
    ).status,
    403
  );

  // Valid admin login
  const loginRes = await worker.fetch(
    makeRequest('/filer/inbox/api/login', {
      method: 'POST',
      headers: { origin: ORIGIN },
      body: { username: 'admin', password: adminPassword },
    }),
    env
  );
  assert.equal(loginRes.status, 200);
  const cookie = extractCookie(loginRes);
  assert.match(cookie, /^__Secure-FilerInbox=[a-f0-9]{64}$/);

  // Admin reads detail -> sees contact & attachment metadata
  const adminDetail = await (
    await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}`, { headers: { cookie } }), env)
  ).json();
  assert.equal(adminDetail.contact, 'user@example.invalid');
  assert.equal(adminDetail.attachments.length, 1);
  assert.equal(adminDetail.attachments[0].mimeType, 'image/png');

  // Admin downloads decrypted attachment
  const attRes = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}/attachments/0`, { headers: { cookie } }),
    env
  );
  assert.equal(attRes.status, 200);
  assert.equal(attRes.headers.get('content-type'), 'image/png');
  assert.deepEqual(new Uint8Array(await attRes.arrayBuffer()), VALID_PNG);

  // Admin updates status & notes
  const statusRes = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}/status`, {
      method: 'POST',
      headers: { origin: ORIGIN, cookie },
      body: { status: 'in_progress', notes: 'investigating renderer' },
    }),
    env
  );
  assert.equal(statusRes.status, 200);
  assert.deepEqual(await statusRes.json(), { id, status: 'in_progress', notes: 'investigating renderer' });

  // Admin creates Agent API token
  const keyRes = await worker.fetch(
    makeRequest('/filer/inbox/api/keys', {
      method: 'POST',
      headers: { origin: ORIGIN, cookie },
      body: { name: 'CI Agent', password: adminPassword },
    }),
    env
  );
  assert.equal(keyRes.status, 201);
  const { token, key } = await keyRes.json();
  assert.match(token, /^fi_[A-Za-z0-9_-]{43}$/);

  // Agent reads list, detail & attachment -> matches admin view exactly
  const adminList = await (
    await worker.fetch(makeRequest('/filer/inbox/api/recent?limit=10', { headers: { cookie } }), env)
  ).json();
  const agentList = await (
    await worker.fetch(
      makeRequest('/filer/inbox/api/recent?limit=10', { headers: { authorization: `Bearer ${token}` } }),
      env
    )
  ).json();
  assert.deepEqual(agentList, adminList);
  assert.equal(agentList.items.length, 1);
  assert.equal(agentList.items[0].status, 'in_progress');
  assert.deepEqual(agentList.items[0].environment, ENVIRONMENT);
  assert.equal(agentList.items[0].exceptionContextCount, 2);

  const adminDetailAfterUpdate = await (
    await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}`, { headers: { cookie } }), env)
  ).json();
  const agentDetail = await (
    await worker.fetch(
      makeRequest(`/filer/inbox/api/recent/${id}`, { headers: { authorization: `Bearer ${token}` } }),
      env
    )
  ).json();
  assert.deepEqual(agentDetail, adminDetailAfterUpdate);
  assert.equal(agentDetail.contact, 'user@example.invalid');
  assert.equal(agentDetail.errorMessage, 'GATEWAY-403');
  assert.deepEqual(agentDetail.exceptionContext, [CONTEXT[0], TRACE]);
  assert.deepEqual(agentDetail.capture, CAPTURE);
  assert.equal(agentDetail.notes, 'investigating renderer');
  assert.equal(agentDetail.attachments.length, 1);
  assert.equal(agentDetail.attachments[0].mimeType, 'image/png');

  // Agent can download decrypted attachments
  const agentAttRes = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}/attachments/0`, { headers: { authorization: `Bearer ${token}` } }),
    env
  );
  assert.equal(agentAttRes.status, 200);
  assert.equal(agentAttRes.headers.get('content-type'), 'image/png');
  assert.deepEqual(new Uint8Array(await agentAttRes.arrayBuffer()), VALID_PNG);

  // Agent cannot list keys or modify status/notes
  assert.equal(
    (await worker.fetch(makeRequest('/filer/inbox/api/keys', { headers: { authorization: `Bearer ${token}` } }), env))
      .status,
    401
  );
  assert.equal(
    (
      await worker.fetch(
        makeRequest(`/filer/inbox/api/recent/${id}/status`, {
          method: 'POST',
          headers: { origin: ORIGIN, authorization: `Bearer ${token}` },
          body: { status: 'resolved' },
        }),
        env
      )
    ).status,
    401
  );

  // Revoke Agent key -> immediately 401 for both GET and DELETE
  assert.equal(
    (
      await worker.fetch(
        makeRequest(`/filer/inbox/api/keys/${key.id}/revoke`, {
          method: 'POST',
          headers: { origin: ORIGIN, cookie },
          body: { password: adminPassword },
        }),
        env
      )
    ).status,
    200
  );
  assert.equal(
    (
      await worker.fetch(
        makeRequest('/filer/inbox/api/recent', { headers: { authorization: `Bearer ${token}` } }),
        env
      )
    ).status,
    401
  );
  assert.equal(
    (
      await worker.fetch(
        makeRequest(`/filer/inbox/api/recent/${id}`, {
          method: 'DELETE',
          headers: { authorization: `Bearer ${token}` },
        }),
        env
      )
    ).status,
    401
  );

  // Password change invalidates existing session
  const newPassword = 'Rotated-Admin-Password-2026!';
  assert.equal(
    (
      await worker.fetch(
        makeRequest('/filer/inbox/api/password', {
          method: 'POST',
          headers: { origin: ORIGIN, cookie },
          body: { password: adminPassword, newPassword },
        }),
        env
      )
    ).status,
    200
  );
  assert.equal((await worker.fetch(makeRequest('/filer/inbox/api/recent', { headers: { cookie } }), env)).status, 401);
});

test('inbox saves 2000 Chinese note characters and enforces bounded status requests', async () => {
  const { env, adminPassword } = await createEnv();
  const { id } = await (await worker.fetch(makeRequest('/filer/feedback', {
    method: 'POST', body: { category: 'bug', body: 'example', attachments: [] },
  }), env)).json();
  const cookie = extractCookie(await worker.fetch(makeRequest('/filer/inbox/api/login', {
    method: 'POST', headers: { origin: ORIGIN }, body: { username: 'admin', password: adminPassword },
  }), env));
  const path = `/filer/inbox/api/recent/${id}`;
  const save = body => worker.fetch(makeRequest(`${path}/status`, {
    method: 'POST', headers: { origin: ORIGIN, cookie }, body,
  }), env);
  const notes = '已复现。'.repeat(500);
  const payload = JSON.stringify({ status: 'in_progress', notes });
  assert.equal((await save(payload)).status, 200);
  const escaped = payload.replace(/[^\x00-\x7f]/g, c => '\\u' + c.charCodeAt(0).toString(16).padStart(4, '0'));
  assert.equal((await save(escaped)).status, 200);
  assert.equal((await save({ notes: notes + '。' })).status, 400);
  assert.equal((await save({ notes: ' '.repeat(16000) })).status, 413);
  const detail = await (await worker.fetch(makeRequest(path, { headers: { cookie } }), env)).json();
  assert.equal(detail.notes, notes);
  assert.equal(detail.status, 'in_progress');
});

test('admin can delete individual attachments and full feedback records with R2 cleanup', async () => {
  const { env, db, bucket, adminPassword } = await createEnv();
  const { id } = await (
    await worker.fetch(
      makeRequest('/filer/feedback', {
        method: 'POST',
        body: {
          category: 'bug',
          body: 'cleanup storage test',
          attachments: [
            { type: 'image/png', data: bytesToBase64(VALID_PNG) },
            { type: 'text/plain', data: Buffer.from('diagnostic text').toString('base64') },
          ],
        },
      }),
      env
    )
  ).json();
  assert.equal(bucket.objects.size, 2);

  const loginRes = await worker.fetch(
    makeRequest('/filer/inbox/api/login', {
      method: 'POST',
      headers: { origin: ORIGIN },
      body: { username: 'admin', password: adminPassword },
    }),
    env
  );
  const cookie = extractCookie(loginRes);

  // Missing Origin rejected with 403
  assert.equal(
    (await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}`, { method: 'DELETE', headers: { cookie } }), env))
      .status,
    403
  );

  // R2 delete failure keeps D1 intact so admin can retry without leaking R2 objects
  bucket.failNextDelete = true;
  assert.equal(
    (
      await worker.fetch(
        makeRequest(`/filer/inbox/api/recent/${id}/attachments/0`, {
          method: 'DELETE',
          headers: { origin: ORIGIN, cookie },
        }),
        env
      )
    ).status,
    503
  );
  assert.equal(bucket.objects.size, 2);
  assert.equal((await db.prepare('SELECT COUNT(*) AS cnt FROM attachments WHERE feedback_id = ?1').bind(id).first()).cnt, 2);

  // Delete single attachment 0 -> R2 object removed, attachment 1 preserved, count updated to 1
  const delAttRes = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}/attachments/0`, {
      method: 'DELETE',
      headers: { origin: ORIGIN, cookie },
    }),
    env
  );
  assert.equal(delAttRes.status, 200);
  assert.deepEqual(await delAttRes.json(), { id, idx: 0, deleted: true, attachmentCount: 1 });
  assert.equal(bucket.objects.size, 1);
  assert.equal(
    (await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}/attachments/0`, { headers: { cookie } }), env))
      .status,
    404
  );
  const remainingAtt = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}/attachments/1`, { headers: { cookie } }),
    env
  );
  assert.equal(remainingAtt.status, 200);
  assert.equal(await remainingAtt.text(), 'diagnostic text');

  const detailAfterAttDel = await (
    await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}`, { headers: { cookie } }), env)
  ).json();
  assert.equal(detailAfterAttDel.attachmentCount, 1);
  assert.deepEqual(detailAfterAttDel.attachments.map(a => a.idx), [1]);

  // Delete entire feedback -> remaining R2 object and D1 rows removed
  const delFeedbackRes = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id}`, {
      method: 'DELETE',
      headers: { origin: ORIGIN, cookie },
    }),
    env
  );
  assert.equal(delFeedbackRes.status, 200);
  assert.deepEqual(await delFeedbackRes.json(), { id, deleted: true, deletedAttachments: 1 });
  assert.equal(bucket.objects.size, 0);
  assert.equal((await db.prepare('SELECT COUNT(*) AS cnt FROM feedback WHERE id = ?1').bind(id).first()).cnt, 0);
  assert.equal((await db.prepare('SELECT COUNT(*) AS cnt FROM attachments WHERE feedback_id = ?1').bind(id).first()).cnt, 0);
  assert.equal(
    (await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id}`, { headers: { cookie } }), env)).status,
    404
  );
  assert.equal(
    (
      await worker.fetch(
        makeRequest(`/filer/inbox/api/recent/${id}`, { method: 'DELETE', headers: { origin: ORIGIN, cookie } }),
        env
      )
    ).status,
    404
  );

  // API Bearer token can also delete individual attachments and full feedback without Origin header
  const { token } = await (
    await worker.fetch(
      makeRequest('/filer/inbox/api/keys', {
        method: 'POST',
        headers: { origin: ORIGIN, cookie },
        body: { name: 'Cleanup Agent', password: adminPassword },
      }),
      env
    )
  ).json();

  const { id: id2 } = await (
    await worker.fetch(
      makeRequest('/filer/feedback', {
        method: 'POST',
        body: {
          category: 'other',
          body: 'bearer delete test',
          attachments: [
            { type: 'image/png', data: bytesToBase64(VALID_PNG) },
            { type: 'text/plain', data: Buffer.from('second attachment').toString('base64') },
          ],
        },
      }),
      env
    )
  ).json();
  assert.equal(bucket.objects.size, 2);

  // Unauthenticated DELETE returns 401
  assert.equal(
    (await worker.fetch(makeRequest(`/filer/inbox/api/recent/${id2}`, { method: 'DELETE' }), env)).status,
    401
  );

  // Bearer token deletes attachment 0
  const bearerAttDel = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id2}/attachments/0`, {
      method: 'DELETE',
      headers: { authorization: `Bearer ${token}` },
    }),
    env
  );
  assert.equal(bearerAttDel.status, 200);
  assert.deepEqual(await bearerAttDel.json(), { id: id2, idx: 0, deleted: true, attachmentCount: 1 });
  assert.equal(bucket.objects.size, 1);

  // Bearer token deletes entire feedback and remaining R2 object
  const bearerDel = await worker.fetch(
    makeRequest(`/filer/inbox/api/recent/${id2}`, {
      method: 'DELETE',
      headers: { authorization: `Bearer ${token}` },
    }),
    env
  );
  assert.equal(bearerDel.status, 200);
  assert.deepEqual(await bearerDel.json(), { id: id2, deleted: true, deletedAttachments: 1 });
  assert.equal(bucket.objects.size, 0);
  assert.equal((await db.prepare('SELECT COUNT(*) AS cnt FROM feedback WHERE id = ?1').bind(id2).first()).cnt, 0);
});

test('runDomainAutoRenew checks expiry and only renews free domains within 115-day window', async () => {
  const { env, db } = await createEnv();
  env.DIGITALPLAT_API_TOKEN = 'dp_live_synthetic_token';
  env.DIGITALPLAT_RENEW_BEFORE_DAYS = '115';

  const calls = [];
  const fakeFetch = async (url, init = {}) => {
    calls.push({ url, method: init.method ?? 'GET', body: init.body });
    if (url.endsWith('/domains')) {
      return new Response(
        JSON.stringify({
          success: true,
          data: [
            { domain: 'far.dpdns.org', expires_at: '20271214', slot_type: 'free' },
            { domain: 'due.dpdns.org', expires_at: '20270301', slot_type: 'free' },
            { domain: 'paid.dpdns.org', expires_at: '20270115', slot_type: 'paid' },
          ],
        }),
        { status: 200, headers: { 'Content-Type': 'application/json' } }
      );
    }
    if (url.endsWith('/domains/due.dpdns.org/renew')) {
      return new Response(JSON.stringify({ success: true }), { status: 200 });
    }
    return new Response('{}', { status: 404 });
  };

  const now = Date.UTC(2026, 11, 14); // 2026-12-14 -> 365d for far, 77d for due, 32d for paid
  const res = await runDomainAutoRenew(env, { now, fetchImpl: fakeFetch });
  assert.equal(res.domains.length, 3);
  assert.deepEqual(
    res.domains.map(d => [d.domain, d.action, d.result]),
    [
      ['far.dpdns.org', 'checked', 'outside_window'],
      ['due.dpdns.org', 'renew', 'renewed'],
      ['paid.dpdns.org', 'checked', 'skipped_slot_paid'],
    ]
  );
  assert.equal(calls.length, 2);
  assert.equal(calls[1].method, 'POST');
  assert.deepEqual(JSON.parse(calls[1].body), { renewal_type: 'free', years: 1 });

  const stored = await db.prepare('SELECT domain, last_action, last_result FROM domain_renewals ORDER BY domain').all();
  assert.equal(stored.results.length, 3);
  assert.equal(stored.results.find(r => r.domain === 'due.dpdns.org').last_result, 'renewed');
});


test('bootstrap CLI initializes an empty D1 database and refuses to replace its administrator', async () => {
  const { env, db } = await createEnv({ skipAdmin: true });
  const cli = fileURLToPath(new URL('../scripts/bootstrap-admin.mjs', import.meta.url));
  const password = "Initial-'Admin-密码-2026!";
  const login = password => worker.fetch(
    makeRequest('/filer/inbox/api/login', {
      method: 'POST',
      headers: { origin: ORIGIN },
      body: { username: 'admin', password },
    }),
    env
  );
  assert.equal((await login(password)).status, 401);

  const run = input => spawnSync(process.execPath, [cli], { input, encoding: 'utf8' });
  assert.equal(run('too-short').status, 1);
  const first = run(password);
  assert.equal(first.status, 0, first.stderr);
  assert.ok(!first.stdout.includes(password));
  db.sqlite.exec(first.stdout);
  assert.equal((await login(password)).status, 200);

  const replacement = 'Different-Admin-Password-2026!';
  const second = run(replacement);
  assert.equal(second.status, 0, second.stderr);
  assert.throws(() => db.sqlite.exec(second.stdout), /UNIQUE constraint failed/);
  assert.equal((await login(replacement)).status, 401);
  assert.equal((await login(password)).status, 200);
});
