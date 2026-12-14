import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { DatabaseSync } from 'node:sqlite';
import { test } from 'node:test';
import { createHandler } from '../src/index.mjs';
import {
  PBKDF2_ITERATIONS,
  base64ToBytes,
  bytesToBase64,
  derivePasswordHash,
  randomHex,
  sha256Hex,
} from '../src/crypto.mjs';

const SCHEMA =
  (await readFile(new URL('../migrations/0001_init.sql', import.meta.url), 'utf8')) +
  '\n' +
  (await readFile(new URL('../migrations/0002_device_grants.sql', import.meta.url), 'utf8'));
const ORIGIN = 'https://oauth.filer.dpdns.org';
const encoder = new TextEncoder();
const decoder = new TextDecoder();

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
    return this.db.prepare(this.sql).get(...this.params) ?? null;
  }
  async all() {
    return { results: this.db.prepare(this.sql).all(...this.params) };
  }
  async run() {
    const info = this.db.prepare(this.sql).run(...this.params);
    return { success: true, meta: { changes: Number(info.changes ?? 0) } };
  }
}

class MockD1Database {
  constructor() {
    this.sqlite = new DatabaseSync(':memory:');
    this.sqlite.exec('PRAGMA foreign_keys = ON;');
    this.sqlite.exec(SCHEMA);
  }
  prepare(sql) {
    return new MockD1Statement(this.sqlite, sql);
  }
  async batch(statements) {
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

async function generateClientKeys() {
  const deviceKey = await crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign', 'verify']);
  const ephKey = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
  const deviceSpki = bytesToBase64(new Uint8Array(await crypto.subtle.exportKey('spki', deviceKey.publicKey)));
  const ephSpki = bytesToBase64(new Uint8Array(await crypto.subtle.exportKey('spki', ephKey.publicKey)));
  return { deviceKey, ephKey, deviceSpki, ephSpki };
}

async function unsealClaim(ephPrivateKey, sessionId, encrypted) {
  const serverPub = await crypto.subtle.importKey(
    'spki',
    base64ToBytes(encrypted.serverPublicKeySpki),
    { name: 'ECDH', namedCurve: 'P-256' },
    false,
    []
  );
  const sharedBits = await crypto.subtle.deriveBits({ name: 'ECDH', public: serverPub }, ephPrivateKey, 256);
  const hkdfBase = await crypto.subtle.importKey('raw', sharedBits, 'HKDF', false, ['deriveKey']);
  const aesKey = await crypto.subtle.deriveKey(
    {
      name: 'HKDF',
      hash: 'SHA-256',
      salt: encoder.encode(sessionId),
      info: encoder.encode('filer-google-oauth-claim-v1'),
    },
    hkdfBase,
    { name: 'AES-GCM', length: 256 },
    false,
    ['decrypt']
  );
  const plain = await crypto.subtle.decrypt(
    {
      name: 'AES-GCM',
      iv: base64ToBytes(encrypted.iv),
      additionalData: encoder.encode(sessionId),
      tagLength: 128,
    },
    aesKey,
    base64ToBytes(encrypted.ciphertext)
  );
  return JSON.parse(decoder.decode(new Uint8Array(plain)));
}

async function signRefresh(devicePrivateKey, deviceId, bodyText, ts = Math.floor(Date.now() / 1000)) {
  const bodyHash = await sha256Hex(bodyText);
  const msg = `${ts}\nPOST\n/oauth/google/refresh\n${bodyHash}`;
  const sig = new Uint8Array(
    await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, devicePrivateKey, encoder.encode(msg))
  );
  return {
    'x-filer-device-id': deviceId,
    'x-filer-timestamp': String(ts),
    'x-filer-signature': bytesToBase64(sig),
  };
}

async function setup(fakeGoogleUsers) {
  const db = new MockD1Database();
  const adminPassword = 'Admin-OAuth-Password-2026!';
  const salt = randomHex(16);
  const hash = await derivePasswordHash(adminPassword, salt, PBKDF2_ITERATIONS);
  await db
    .prepare('INSERT INTO admin_auth (id, password_hash, salt, iterations, updated_at) VALUES (1, ?1, ?2, ?3, ?4)')
    .bind(hash, salt, PBKDF2_ITERATIONS, new Date().toISOString())
    .run();

  const exchanges = [];
  const fakeFetch = async (url, init = {}) => {
    if (url === 'https://oauth2.googleapis.com/token') {
      const form = new URLSearchParams(init.body);
      if (form.get('grant_type') === 'authorization_code') {
        const code = form.get('code');
        exchanges.push(code);
        const spec = fakeGoogleUsers[code];
        if (!spec) return new Response(JSON.stringify({ error: 'invalid_grant' }), { status: 400 });
        return new Response(
          JSON.stringify({
            access_token: `at_${code}`,
            refresh_token: spec.refreshToken,
            expires_in: 3600,
            scope: spec.scope,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } }
        );
      }
      if (form.get('grant_type') === 'refresh_token') {
        const rt = form.get('refresh_token');
        if (rt === 'rt_revoked_google') {
          return new Response(JSON.stringify({ error: 'invalid_grant' }), { status: 400 });
        }
        return new Response(
          JSON.stringify({ access_token: `fresh_at_${rt}`, expires_in: 3599, token_type: 'Bearer' }),
          { status: 200, headers: { 'Content-Type': 'application/json' } }
        );
      }
    }
    if (url === 'https://openidconnect.googleapis.com/v1/userinfo') {
      const auth = init.headers?.Authorization || '';
      const code = auth.replace('Bearer at_', '');
      const spec = fakeGoogleUsers[code];
      if (!spec) return new Response('{}', { status: 401 });
      return new Response(
        JSON.stringify({ sub: spec.sub, email: spec.email, email_verified: true, name: spec.name }),
        { status: 200, headers: { 'Content-Type': 'application/json' } }
      );
    }
    return new Response('{}', { status: 404 });
  };

  const env = {
    DB: db,
    PUBLIC_ORIGIN: ORIGIN,
    GOOGLE_CLIENT_ID: 'demo-client.apps.googleusercontent.com',
    GOOGLE_CLIENT_SECRET: 'demo-client-secret-value',
    MAX_APPROVED_USERS: '100',
    REFRESH_PER_MINUTE: '30',
    AUTH_PER_MINUTE: '6',
  };

  return { worker: createHandler(fakeFetch), env, db, adminPassword, exchanges };
}

function req(path, { method = 'GET', body, headers = {} } = {}) {
  const h = { 'cf-connecting-ip': '203.0.113.5', ...headers };
  let payload;
  if (body !== undefined) {
    payload = typeof body === 'string' ? body : JSON.stringify(body);
    if (!Object.keys(h).some(k => k.toLowerCase() === 'content-type')) {
      h['content-type'] = 'application/json';
    }
  }
  return new Request(`${ORIGIN}${path}`, { method, headers: h, body: payload });
}

test('full lifecycle: first-login access request -> admin approve -> Drive login on multiple devices -> refresh -> revoke', async () => {
  const { worker, env, db, adminPassword, exchanges } = await setup({
    code_alice_id: { sub: 'sub-alice', email: 'alice@gmail.com', name: 'Alice', scope: 'openid email profile' },
    code_alice_drive: {
      sub: 'sub-alice',
      email: 'alice@gmail.com',
      name: 'Alice',
      scope: 'openid email https://www.googleapis.com/auth/drive',
      refreshToken: 'rt_alice_secret_value',
    },
    code_bob_drive: {
      sub: 'sub-bob',
      email: 'bob@gmail.com',
      name: 'Bob',
      scope: 'openid email https://www.googleapis.com/auth/drive',
      refreshToken: 'rt_bob',
    },
  });

  // 1. Alice's Device 1 starts OAuth -> Step A only requests non-sensitive openid email profile
  const dev1 = await generateClientKeys();
  const dev1Id = crypto.randomUUID();
  const secret1 = randomHex(32);
  const start1 = await (
    await worker.fetch(
      req('/oauth/google/start', {
        method: 'POST',
        body: {
          deviceId: dev1Id,
          devicePublicKeySpki: dev1.deviceSpki,
          ephemeralPublicKeySpki: dev1.ephSpki,
          claimSecret: secret1,
          deviceLabel: 'Alice PC 1',
        },
      }),
      env
    )
  ).json();

  const authUrl1 = new URL(start1.authorizeUrl);
  assert.equal(authUrl1.searchParams.get('scope'), 'openid email profile');
  const state1 = authUrl1.searchParams.get('state');

  // 2. Step A callback -> Alice not in allowed_users -> renders self-service request form (no Drive scope touched!)
  const cb1 = await worker.fetch(req(`/oauth/google/callback?state=${state1}&code=code_alice_id`), env);
  assert.equal(cb1.status, 200);
  const cb1Html = await cb1.text();
  assert.match(cb1Html, /alice@gmail\.com/);
  assert.match(cb1Html, /提交使用申请/);

  // Submit access request form
  const formBody = new URLSearchParams({ session_id: start1.sessionId, state: state1, note: 'Hi, I am Alice' }).toString();
  const reqRes = await worker.fetch(
    req('/oauth/google/request-access', {
      method: 'POST',
      headers: { origin: ORIGIN, 'content-type': 'application/x-www-form-urlencoded' },
      body: formBody,
    }),
    env
  );
  assert.equal(reqRes.status, 200);

  // Desktop poll learns it's pending_approval
  const claimPending = await (
    await worker.fetch(
      req('/oauth/google/claim', { method: 'POST', body: { sessionId: start1.sessionId, claimSecret: secret1 } }),
      env
    )
  ).json();
  assert.equal(claimPending.status, 'pending_approval');
  assert.equal(claimPending.email, 'alice@gmail.com');
  assert.equal(claimPending.requestSubmitted, true);

  // 3. Admin logs in and approves Alice
  const loginRes = await worker.fetch(
    req('/admin/api/login', {
      method: 'POST',
      headers: { origin: ORIGIN },
      body: { username: 'admin', password: adminPassword },
    }),
    env
  );
  assert.equal(loginRes.status, 200);
  const adminCookie = (loginRes.headers.get('set-cookie') || '').split(';')[0];

  const overview = await (await worker.fetch(req('/admin/api/overview', { headers: { cookie: adminCookie } }), env)).json();
  assert.equal(overview.requests.length, 1);
  assert.equal(overview.requests[0].email, 'alice@gmail.com');

  const approveRes = await worker.fetch(
    req('/admin/api/requests/approve', {
      method: 'POST',
      headers: { origin: ORIGIN, cookie: adminCookie },
      body: { email: 'alice@gmail.com' },
    }),
    env
  );
  assert.equal(approveRes.status, 200);

  // 4. Alice signs in again on Device 1 -> Step A redirects to Step B (Drive scope!)
  const dev1b = await generateClientKeys();
  const secret1b = randomHex(32);
  const start2 = await (
    await worker.fetch(
      req('/oauth/google/start', {
        method: 'POST',
        body: {
          deviceId: dev1Id,
          devicePublicKeySpki: dev1b.deviceSpki,
          ephemeralPublicKeySpki: dev1b.ephSpki,
          claimSecret: secret1b,
        },
      }),
      env
    )
  ).json();
  const state2a = new URL(start2.authorizeUrl).searchParams.get('state');
  const cb2a = await worker.fetch(req(`/oauth/google/callback?state=${state2a}&code=code_alice_id`), env);
  assert.equal(cb2a.status, 302);
  const driveUrl = new URL(cb2a.headers.get('location'));
  assert.match(driveUrl.searchParams.get('scope'), /auth\/drive/);
  assert.equal(driveUrl.searchParams.get('login_hint'), 'alice@gmail.com');
  const state2b = driveUrl.searchParams.get('state');

  // Account switching attack during Step B is blocked!
  const spoofStart = await (
    await worker.fetch(
      req('/oauth/google/start', {
        method: 'POST',
        body: {
          deviceId: crypto.randomUUID(),
          devicePublicKeySpki: dev1b.deviceSpki,
          ephemeralPublicKeySpki: dev1b.ephSpki,
          claimSecret: randomHex(32),
        },
      }),
      env
    )
  ).json();
  const spoofCbA = await worker.fetch(
    req(`/oauth/google/callback?state=${new URL(spoofStart.authorizeUrl).searchParams.get('state')}&code=code_alice_id`),
    env
  );
  const spoofStateB = new URL(spoofCbA.headers.get('location')).searchParams.get('state');
  const spoofCbB = await worker.fetch(req(`/oauth/google/callback?state=${spoofStateB}&code=code_bob_drive`), env);
  assert.equal(spoofCbB.status, 403);

  // Legitimate Step B callback for Alice
  const driveCallback = `/oauth/google/callback?state=${state2b}&code=code_alice_drive`;
  const exchangesBefore = exchanges.length;
  const callbacks = await Promise.all([
    worker.fetch(req(driveCallback), env),
    worker.fetch(req(driveCallback), env),
  ]);
  assert.ok(callbacks.every(response => response.status === 200));
  // Browser refresh and a late cancellation must leave the completed grant intact.
  for (const query of ['code=already_used_code', 'error=access_denied']) {
    const replay = await worker.fetch(req(`/oauth/google/callback?state=${state2b}&${query}`), env);
    assert.equal(replay.status, 200);
    assert.match(await replay.text(), /Google Drive 授权成功/);
  }

  assert.deepEqual(exchanges.slice(exchangesBefore), ['code_alice_drive']);

  // Verify D1 does NOT store plaintext refresh_token!
  const storedRow = await db.prepare('SELECT encrypted_payload FROM oauth_sessions WHERE session_id = ?1').bind(start2.sessionId).first();
  assert.equal(storedRow.encrypted_payload.includes('rt_alice_secret_value'), false);

  // Desktop claims and decrypts atomically
  const claimReady = await (
    await worker.fetch(
      req('/oauth/google/claim', { method: 'POST', body: { sessionId: start2.sessionId, claimSecret: secret1b } }),
      env
    )
  ).json();
  assert.equal(claimReady.status, 'ready');
  const plain = await unsealClaim(dev1b.ephKey.privateKey, start2.sessionId, claimReady.encrypted);
  assert.equal(plain.refreshToken, 'rt_alice_secret_value');
  assert.equal(plain.subject, 'sub-alice');
  assert.equal(plain.email, 'alice@gmail.com');

  // Second claim fails (404, already deleted!)
  assert.equal(
    (
      await worker.fetch(
        req('/oauth/google/claim', { method: 'POST', body: { sessionId: start2.sessionId, claimSecret: secret1b } }),
        env
      )
    ).status,
    404
  );

  // 5. Device 1 refreshes access token with ECDSA P-256 signature
  const refreshBody = JSON.stringify({ refreshToken: plain.refreshToken });
  const sigHeaders = await signRefresh(dev1b.deviceKey.privateKey, dev1Id, refreshBody);
  const refreshRes = await worker.fetch(
    req('/oauth/google/refresh', { method: 'POST', headers: sigHeaders, body: refreshBody }),
    env
  );
  assert.equal(refreshRes.status, 200);
  const refreshed = await refreshRes.json();
  assert.equal(refreshed.access_token, 'fresh_at_rt_alice_secret_value');

  // Tampered body rejected
  const badRefresh = await worker.fetch(
    req('/oauth/google/refresh', { method: 'POST', headers: sigHeaders, body: JSON.stringify({ refreshToken: 'other' }) }),
    env
  );
  assert.equal(badRefresh.status, 401);

  // 6. Admin revokes Alice -> refresh immediately returns 403 invalid_grant
  assert.equal(
    (
      await worker.fetch(
        req('/admin/api/users/revoke', {
          method: 'POST',
          headers: { origin: ORIGIN, cookie: adminCookie },
          body: { email: 'alice@gmail.com' },
        }),
        env
      )
    ).status,
    200
  );
  const sigHeaders2 = await signRefresh(dev1b.deviceKey.privateKey, dev1Id, refreshBody);
  const revokedRes = await worker.fetch(
    req('/oauth/google/refresh', { method: 'POST', headers: sigHeaders2, body: refreshBody }),
    env
  );
  assert.equal(revokedRes.status, 403);
  assert.equal((await revokedRes.json()).error, 'invalid_grant');
});

test('one installation can refresh two accounts independently across revocation and reapproval', async () => {
  const alice = { sub: 'sub-alice', email: 'alice@example.org', scope: 'openid email profile' };
  const bob = { sub: 'sub-bob', email: 'bob@example.org', scope: 'openid email profile' };
  const scope = 'openid email https://www.googleapis.com/auth/drive';
  const { worker, env, db, adminPassword } = await setup({
    alice,
    bob,
    alice_drive: { ...alice, scope, refreshToken: 'rt_alice' },
    alice_mobile: { ...alice, scope, refreshToken: 'rt_alice_mobile' },
    alice_new: { ...alice, scope, refreshToken: 'rt_alice_new' },
    bob_drive: { ...bob, scope, refreshToken: 'rt_bob' },
  });
  const post = (path, body, headers = {}) => worker.fetch(req(path, { method: 'POST', body, headers }), env);
  const login = await post('/admin/api/login', { username: 'admin', password: adminPassword }, { origin: ORIGIN });
  assert.equal(login.status, 200);
  const cookie = login.headers.get('set-cookie').split(';')[0];
  const admin = async (action, email) => {
    assert.equal((await post('/admin/api/users/' + action, { email }, { cookie, origin: ORIGIN })).status, 200);
  };
  const counts = async () => {
    const overview = await (await worker.fetch(req('/admin/api/overview', { headers: { cookie } }), env)).json();
    return Object.fromEntries(overview.users.map(u => [u.email, u.device_count]));
  };
  const pc = { id: crypto.randomUUID(), ...await generateClientKeys() };
  const mobile = { id: crypto.randomUUID(), ...await generateClientKeys() };
  const authorize = async (device, identity, consent) => {
    const claimSecret = randomHex(32);
    const start = await (await post('/oauth/google/start', {
      deviceId: device.id,
      devicePublicKeySpki: device.deviceSpki,
      ephemeralPublicKeySpki: device.ephSpki,
      claimSecret,
    })).json();
    const state = new URL(start.authorizeUrl).searchParams.get('state');
    const callback = await worker.fetch(req(`/oauth/google/callback?state=${state}&code=${identity}`), env);
    assert.equal(callback.status, 302);
    const next = new URL(callback.headers.get('location')).searchParams.get('state');
    assert.equal((await worker.fetch(req(`/oauth/google/callback?state=${next}&code=${consent}`), env)).status, 200);
    const claim = await (await post('/oauth/google/claim', { sessionId: start.sessionId, claimSecret })).json();
    const payload = await unsealClaim(device.ephKey.privateKey, start.sessionId, claim.encrypted);
    return payload.refreshToken;
  };
  const refresh = async (device, refreshToken) => {
    const body = JSON.stringify({ refreshToken });
    const headers = await signRefresh(device.deviceKey.privateKey, device.id, body);
    return (await post('/oauth/google/refresh', body, headers)).status;
  };

  await admin('add', alice.email);
  await admin('add', bob.email);
  const a = await authorize(pc, 'alice', 'alice_drive');
  const b = await authorize(pc, 'bob', 'bob_drive');
  const other = await authorize(mobile, 'alice', 'alice_mobile');
  assert.deepEqual(await counts(), { [alice.email]: 2, [bob.email]: 1 });
  assert.equal(await refresh(pc, a), 200);
  assert.equal(await refresh(pc, b), 200);
  assert.equal(await refresh(mobile, other), 200);
  assert.equal(await refresh(pc, other), 401);
  const rows = db.sqlite.prepare('SELECT * FROM device_grants').all();
  assert.equal(rows.length, 3);
  assert.ok(!JSON.stringify(rows).includes('rt_alice'));
  assert.equal(rows.find(row => row.user_email === bob.email).refresh_token_hash, await sha256Hex(b));

  await admin('revoke', alice.email);
  assert.deepEqual(await counts(), { [alice.email]: 0, [bob.email]: 1 });
  assert.equal(await refresh(pc, a), 403);
  assert.equal(await refresh(mobile, other), 403);
  assert.equal(await refresh(pc, b), 200);

  await admin('add', alice.email);
  assert.equal(await refresh(pc, a), 403);
  const renewed = await authorize(pc, 'alice', 'alice_new');
  assert.equal(await refresh(pc, renewed), 200);
  assert.equal(await refresh(pc, a), 403);
  await admin('revoke', bob.email);
  assert.deepEqual(await counts(), { [alice.email]: 1, [bob.email]: 0 });
  assert.equal(await refresh(pc, b), 403);
  assert.equal(await refresh(pc, renewed), 200);
});

test('upgrading a legacy device does not invent a refresh grant or change approvals', async () => {
  const db = new DatabaseSync(':memory:');
  db.exec('PRAGMA foreign_keys = ON;');
  db.exec(await readFile(new URL('../migrations/0001_init.sql', import.meta.url), 'utf8'));
  db.exec(`INSERT INTO allowed_users(email, google_sub, approved_at, updated_at)
           VALUES ('alice@example.org', 'sub-alice', 'now', 'now');
           INSERT INTO user_devices(device_id, user_email, google_sub, public_key_spki, created_at, last_used_at)
           VALUES ('legacy', 'alice@example.org', 'sub-alice', 'legacy-key', 'now', 'now');`);
  db.exec(await readFile(new URL('../migrations/0002_device_grants.sql', import.meta.url), 'utf8'));
  assert.equal(db.prepare('SELECT status FROM allowed_users').get().status, 'approved');
  assert.equal(db.prepare('SELECT revoked FROM user_devices').get().revoked, 1);
  assert.equal(db.prepare('SELECT COUNT(*) AS n FROM device_grants').get().n, 0);
  db.close();
});
