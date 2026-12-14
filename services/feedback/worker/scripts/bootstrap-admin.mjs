import { derivePasswordHash, PBKDF2_ITERATIONS, randomHex } from '../src/crypto.mjs';

try {
  if (process.argv.length !== 2 || process.stdin.isTTY) throw new Error();
  const chunks = [];
  let size = 0;
  for await (const chunk of process.stdin) {
    size += chunk.length;
    if (size > 512) throw new Error();
    chunks.push(chunk);
  }
  const password = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true })
    .decode(Buffer.concat(chunks));
  if (password.length < 16 || password.length > 128 || !password.trim() || /[\r\n\0]/.test(password)) {
    throw new Error();
  }

  const salt = randomHex(16);
  const hash = await derivePasswordHash(password, salt, PBKDF2_ITERATIONS);
  const timestamp = new Date().toISOString();
  // Plain INSERT intentionally refuses to replace an existing administrator.
  process.stdout.write(
    "INSERT INTO admin_auth (id, password_hash, salt, iterations, updated_at) VALUES " +
    `(1, '${hash}', '${salt}', ${PBKDF2_ITERATIONS}, '${timestamp}');\n`
  );
} catch {
  console.error('Provide a strong 16–128 character UTF-8 password via stdin, without a trailing newline. Do not pass it as an argument.');
  process.exitCode = 1;
}
