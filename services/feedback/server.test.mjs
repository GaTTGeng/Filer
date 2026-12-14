import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { once } from 'node:events';
import { mkdtemp, readFile, readdir, rm, stat } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { feedbackServer } from './server.mjs';
import { decryptRecord } from './read-record.mjs';

const basic = { category: 'feature', body: 'synthetic report', attachments: [] };
async function start(t, perMinute = 30) {
  const directory = await mkdtemp(join(tmpdir(), 'feedback-test-'));
  const key = randomBytes(32);
  const server = await feedbackServer({ directory, key, perMinute });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(async () => {
    server.close();
    await rm(directory, { recursive: true, force: true });
  });
  const base = 'http://127.0.0.1:' + server.address().port;
  function post(form, path = '/filer/feedback') {
    return fetch(base + path, {
      method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' },
      body: JSON.stringify(form),
    });
  }
  return { directory, key, post, base };
}

test('201 acknowledges only an encrypted, private record; submissions are not downloadable', async t => {
  const { post, key, directory, base } = await start(t);
  const input = {
    ...basic, contact: 'test@example.invalid',
    attachments: [{ type: 'text/plain', data: Buffer.from('sample').toString('base64') }],
    diagnostics: [{ day: '2026-12-14', level: 'ERR', area: 'Storage', count: 1 }],
  };
  const response = await post(input);
  assert.equal(response.status, 201);
  const result = await response.json();
  assert.deepEqual(Object.keys(result), ['id']);
  assert.match(result.id, /^[a-f0-9-]{36}$/);
  const file = join(directory, result.id + '.bin');
  const data = await readFile(file);
  assert.equal(data.includes(input.body), false);
  if (process.platform !== 'win32') assert.equal((await stat(file)).mode & 0o077, 0);
  const record = JSON.parse(decryptRecord(result.id, key, data));
  assert.throws(() => decryptRecord('different-id', key, data));
  assert.throws(() => decryptRecord(result.id, randomBytes(32), data));
  assert.deepEqual(record.form, input);
  assert.equal((await fetch(base + '/filer/feedback')).status, 405);
  assert.equal((await fetch(base + '/filer/feedback/' + result.id)).status, 404);
});

test('rejects malformed or oversized forms and does not accept updates or download routes', async t => {
  const { post, directory } = await start(t);
  const attachment = data => ({ type: 'text/plain', data });
  for (const extra of [
    { body: ' ' }, { body: 'x'.repeat(2001) }, { category: 'unknown' }, { contact: 'bad@@domain' },
    { diagnostics: [{ day: '2026-12-14', message: 'raw' }] }, { logs: 'raw' },
    { attachments: [attachment('??')] }, { attachments: Array(6).fill(attachment('YQ==')) },
    { attachments: [attachment(Buffer.alloc(65537, 32).toString('base64'))] },
    { attachments: [{ type: 'image/png', data: 'YQ==' }] },
    { attachments: [{ ...attachment('YQ=='), name: 'private.txt' }] },
  ]) {
    const res = await post({ ...basic, ...extra });
    assert.equal(res.status, 400);
    assert.deepEqual(await res.json(), {});
  }
  assert.equal((await post({ ...basic, body: 'x'.repeat(3 * 1024 * 1024) })).status, 413);
  assert.equal((await post(basic, '/filer/updates/releases/latest')).status, 404);
  assert.equal((await post(basic, '/filer/updates/assets/file.zip')).status, 404);
  assert.deepEqual(await readdir(directory), []);
});

test('rate limits clients and never acknowledges a failed write', async t => {
  const { post, directory } = await start(t, 2);
  assert.equal((await post(basic)).status, 201);
  await rm(directory, { recursive: true });
  assert.equal((await post(basic)).status, 503);
  assert.equal((await post(basic)).status, 429);
  await assert.rejects(feedbackServer({ directory, key: randomBytes(16) }));
});
