import { base64ToBytes, bytesToBase64 } from './crypto.mjs';

export const MiB = 1024 * 1024;
export const MAX_REQUEST_BYTES = 3 * MiB;
export const CATEGORIES = ['bug', 'feature', 'performance', 'other'];
export const STATUSES = ['open', 'in_progress', 'resolved', 'ignored'];
export const AREAS = ['Desktop', 'Frontend', 'Bridge', 'Storage', 'Transfer', 'Updates', 'Server', 'Config'];
export const UUID_RE = /^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/;

const CONTACT_RE = /^(?:@?[A-Za-z0-9-]{1,39}|[^\s@:/=]+@[^\s@:/=]+\.[^\s@:/=]+)$/;
const DAY_RE = /^\d{4}-\d{2}-\d{2}$/;
const PNG_SIG = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a];
const IHDR_SIG = [0x49, 0x48, 0x44, 0x52];
const utf8Fatal = new TextDecoder('utf-8', { fatal: true });

function shape(value, keys) {
  return Boolean(
    value &&
    typeof value === 'object' &&
    !Array.isArray(value) &&
    Object.keys(value).every(key => keys.includes(key))
  );
}

function readUint32BE(bytes, offset) {
  return (
    ((bytes[offset] << 24) >>> 0) +
    (bytes[offset + 1] << 16) +
    (bytes[offset + 2] << 8) +
    bytes[offset + 3]
  );
}

function isValidPng(bytes) {
  if (bytes.length < 33) return false;
  for (let i = 0; i < PNG_SIG.length; i++) {
    if (bytes[i] !== PNG_SIG[i]) return false;
  }
  for (let i = 0; i < IHDR_SIG.length; i++) {
    if (bytes[12 + i] !== IHDR_SIG[i]) return false;
  }
  const width = readUint32BE(bytes, 16);
  const height = readUint32BE(bytes, 20);
  return width > 0 && height > 0 && width * height <= 16_000_000;
}

export function validateFeedbackForm(form) {
  if (
    !shape(form, ['category', 'body', 'contact', 'attachments', 'diagnostics']) ||
    !CATEGORIES.includes(form.category) ||
    typeof form.body !== 'string' ||
    !form.body.trim() ||
    form.body.length > 2000 ||
    form.body.includes('\0') ||
    !Array.isArray(form.attachments) ||
    form.attachments.length > 5
  ) {
    return null;
  }

  let contact;
  if ('contact' in form && form.contact !== undefined && form.contact !== null) {
    if (typeof form.contact !== 'string' || form.contact.length > 254 || !CONTACT_RE.test(form.contact)) {
      return null;
    }
    contact = form.contact;
  }

  let diagnostics;
  if ('diagnostics' in form && form.diagnostics !== undefined && form.diagnostics !== null) {
    if (
      !Array.isArray(form.diagnostics) ||
      form.diagnostics.length > AREAS.length * 9 ||
      form.diagnostics.some(
        item =>
          !shape(item, ['day', 'area', 'level', 'count']) ||
          typeof item.day !== 'string' ||
          !DAY_RE.test(item.day) ||
          !AREAS.includes(item.area) ||
          !['WRN', 'ERR', 'CRT'].includes(item.level) ||
          !Number.isSafeInteger(item.count) ||
          item.count < 1 ||
          item.count > MiB
      )
    ) {
      return null;
    }
    diagnostics = form.diagnostics;
  }

  const decodedAttachments = [];
  let total = 0;
  for (const item of form.attachments) {
    if (!shape(item, ['type', 'data']) || typeof item.data !== 'string') return null;
    let bytes;
    try {
      bytes = base64ToBytes(item.data);
    } catch {
      return null;
    }
    total += bytes.length;
    if (!bytes.length || bytes.length > MiB || total > 2 * MiB || bytesToBase64(bytes) !== item.data) {
      return null;
    }
    if (item.type === 'text/plain') {
      if (bytes.length > 65536) return null;
      try {
        if (utf8Fatal.decode(bytes).includes('\0')) return null;
      } catch {
        return null;
      }
    } else if (item.type !== 'image/png' || !isValidPng(bytes)) {
      return null;
    }
    decodedAttachments.push({ type: item.type, bytes });
  }

  return {
    category: form.category,
    body: form.body,
    contact,
    diagnostics,
    attachments: decodedAttachments,
  };
}
