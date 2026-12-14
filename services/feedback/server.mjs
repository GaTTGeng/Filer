// Only the exact feedback location in the HTTPS reverse proxy reaches this listener.
import { createCipheriv, randomBytes, randomUUID } from 'node:crypto';
import { mkdir, readFile, rename, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { isIP } from 'node:net';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const MiB = 1024 * 1024;
const maxRequest = 3 * MiB;
const areas = ['Desktop', 'Frontend', 'Bridge', 'Storage', 'Transfer', 'Updates', 'Server', 'Config'];
const shape = (value, keys) => value && typeof value === 'object' && !Array.isArray(value)
  && Object.keys(value).every(key => keys.includes(key));

function validate(form) {
  if (!shape(form, ['category', 'body', 'contact', 'attachments', 'diagnostics']) ||
      !['bug', 'feature', 'performance', 'other'].includes(form.category) ||
      typeof form.body !== 'string' || !form.body.trim() || form.body.length > 2000 || form.body.includes('\0') ||
      !Array.isArray(form.attachments) || form.attachments.length > 5) return false;

  if ('contact' in form && (typeof form.contact !== 'string' || form.contact.length > 254 ||
      !/^(?:@?[A-Za-z0-9-]{1,39}|[^\s@:/=]+@[^\s@:/=]+\.[^\s@:/=]+)$/.test(form.contact))) return false;

  if ('diagnostics' in form && (!Array.isArray(form.diagnostics) || form.diagnostics.length > areas.length * 9 ||
      form.diagnostics.some(item => !shape(item, ['day', 'area', 'level', 'count']) ||
        typeof item.day !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(item.day) ||
        !areas.includes(item.area) || !['WRN', 'ERR', 'CRT'].includes(item.level) ||
        !Number.isSafeInteger(item.count) || item.count < 1 || item.count > MiB))) return false;

  let total = 0;
  for (const item of form.attachments) {
    if (!shape(item, ['type', 'data']) || typeof item.data !== 'string') return false;
    const bytes = Buffer.from(item.data, 'base64');
    total += bytes.length;
    if (!bytes.length || bytes.length > MiB || total > 2 * MiB || bytes.toString('base64') !== item.data)
      return false;
    if (item.type === 'text/plain') {
      if (bytes.length > 65536 || new TextDecoder('utf-8', { fatal: true }).decode(bytes).includes('\0'))
        return false;
    } else if (item.type !== 'image/png' || bytes.length < 33 ||
        bytes.readBigUInt64BE() !== 0x89504e470d0a1a0an || bytes.readUInt32BE(12) !== 0x49484452 ||
        !bytes.readUInt32BE(16) || !bytes.readUInt32BE(20) ||
        bytes.readUInt32BE(16) * bytes.readUInt32BE(20) > 16_000_000) return false;
  }
  return true;
}

export async function feedbackServer({ directory, key, perMinute = 5 }) {
  if (!Buffer.isBuffer(key) || key.length !== 32) throw new Error('Invalid storage key');
  await mkdir(directory, { mode: 0o700, recursive: true });
  const buckets = new Map();
  let minute = 0;
  let active = 0;

  const server = createServer({ requestTimeout: 20000, headersTimeout: 10000 }, async (req, res) => {
    function finish(status, result = {}) {
      if (!req.complete) res.setHeader('Connection', 'close');
      res.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' });
      res.end(JSON.stringify(result));
    }
    if (req.url !== '/filer/feedback') return finish(404);
    if (req.method !== 'POST') return finish(405);
    if (!/^application\/json(?:;\s*charset=utf-8)?$/i.test(req.headers['content-type'] ?? '') ||
        req.headers['content-encoding']) return finish(415);

    // The reverse proxy overwrites X-Real-IP. Do not trust a forwarded chain from the client.
    const ip = req.headers['x-real-ip'] ?? req.socket.remoteAddress;
    if (!isIP(ip)) return finish(400);
    const now = Math.floor(Date.now() / 60_000);
    if (minute !== now) { buckets.clear(); minute = now; }
    if (active >= 8 || buckets.size >= 4096 || (buckets.get(ip) ?? 0) >= perMinute) return finish(429);
    buckets.set(ip, (buckets.get(ip) ?? 0) + 1);
    if (Number(req.headers['content-length']) > maxRequest) return finish(413);

    active++;
    try {
      const chunks = [];
      let size = 0;
      for await (const chunk of req.iterator({ destroyOnReturn: false })) {
        size += chunk.length;
        if (size > maxRequest) return finish(413);
        chunks.push(chunk);
      }
      let form;
      try {
        form = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks)));
        if (!validate(form)) return finish(400);
      } catch {
        return finish(400);
      }
      const id = randomUUID();
      const iv = randomBytes(12);
      const cipher = createCipheriv('aes-256-gcm', key, iv);
      cipher.setAAD(Buffer.from(id));
      const encrypted = cipher.update(JSON.stringify({ receivedAt: new Date(), form }));
      const record = Buffer.concat([iv, encrypted, cipher.final(), cipher.getAuthTag()]);
      const path = join(directory, id);
      await writeFile(path + '.tmp', record, { flag: 'wx', mode: 0o600, flush: true });
      await rename(path + '.tmp', path + '.bin');
      finish(201, { id });
    } catch {
      // No exceptions, request data, headers or attachments in logs or error responses.
      if (!res.headersSent) finish(503);
    } finally {
      active--;
    }
  });
  server.maxConnections = 32;
  return server;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const server = await feedbackServer({
    directory: process.env.FILER_FEEDBACK_DIR,
    key: await readFile(process.env.FILER_FEEDBACK_KEY_FILE),
  });
  server.listen(Number(process.env.FILER_FEEDBACK_PORT || 9086), '127.0.0.1');
}
