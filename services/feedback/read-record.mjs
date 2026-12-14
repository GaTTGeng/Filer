// Local operator utility. Never expose decrypted reports through the HTTP listener or stdout.
import { createDecipheriv } from 'node:crypto';
import { readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

export function decryptRecord(id, key, data) {
  const decipher = createDecipheriv('aes-256-gcm', key, data.subarray(0, 12));
  decipher.setAAD(Buffer.from(id));
  decipher.setAuthTag(data.subarray(-16));
  return Buffer.concat([decipher.update(data.subarray(12, -16)), decipher.final()]);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [, , id, output] = process.argv;
  if (!/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/.test(id) || !output)
    throw new Error('Usage: node read-record.mjs <receipt-id> <new-private-file>');
  const key = await readFile(process.env.FILER_FEEDBACK_KEY_FILE);
  const data = await readFile(join(process.env.FILER_FEEDBACK_DIR, id + '.bin'));
  await writeFile(output, decryptRecord(id, key, data), { flag: 'wx', mode: 0o600 });
}
