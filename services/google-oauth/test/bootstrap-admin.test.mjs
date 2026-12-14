import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import { DatabaseSync } from 'node:sqlite';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { createHandler } from '../src/index.mjs';

const origin = 'https://oauth.filer.example';
const cli = fileURLToPath(new URL('../scripts/bootstrap-admin.mjs', import.meta.url));

test('bootstrap creates the first administrator without overwriting an existing one', async () => {
  const sqlite = new DatabaseSync(':memory:');
  try {
    sqlite.exec(await readFile(new URL('../migrations/0001_init.sql', import.meta.url), 'utf8'));
    const prepare = (sql, params = []) => ({
      bind: (...params) => prepare(sql, params),
      first: () => sqlite.prepare(sql).get(...params),
      run: async () => sqlite.prepare(sql).run(...params),
    });
    const DB = { prepare, batch: statements => Promise.all(statements.map(s => s.run())) };
    const worker = createHandler();
    const login = password => worker.fetch(new Request(origin + '/admin/api/login', {
      method: 'POST',
      headers: { origin, 'content-type': 'application/json' },
      body: JSON.stringify({ username: 'admin', password }),
    }), { DB, PUBLIC_ORIGIN: origin });
    const run = input => spawnSync(process.execPath, [cli], { input, encoding: 'utf8' });
    const password = "Initial-'Admin-密码-2026!";
    const replacement = 'Different-Admin-Password-2026!';

    assert.equal((await login(password)).status, 401);
    const invalid = run('too-short');
    assert.equal(invalid.status, 1);
    assert.equal(invalid.stdout, '');
    const first = run(password);
    assert.equal(first.status, 0, first.stderr);
    assert.ok(!first.stdout.includes(password));
    sqlite.exec(first.stdout);
    assert.equal((await login(password)).status, 200);

    const second = run(replacement);
    assert.equal(second.status, 0, second.stderr);
    assert.throws(() => sqlite.exec(second.stdout), /UNIQUE constraint failed/);
    assert.equal((await login(replacement)).status, 401);
    assert.equal((await login(password)).status, 200);
  } finally {
    sqlite.close();
  }
});
