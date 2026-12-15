import fields from './diagnostic-fields.json' with { type: 'json' };
import { base64ToBytes, bytesToBase64 } from './crypto.mjs';

export const MiB = 1024 * 1024;
export const MAX_REQUEST_BYTES = 3 * MiB;
export const CATEGORIES = ['bug', 'feature', 'performance', 'other'];
export const STATUSES = ['open', 'in_progress', 'resolved', 'ignored'];
export const AREAS = fields.area;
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
    !shape(form, ['category', 'body', 'contact', 'attachments', 'diagnostics', 'errorMessage', 'environment', 'exceptionContext', 'capture']) ||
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

  let errorMessage;
  if (form.errorMessage != null) {
    if (typeof form.errorMessage !== 'string' || form.errorMessage.length > 500 ||
        !form.errorMessage.trim() || form.errorMessage.includes('\0')) return null;
    const normalized = form.errorMessage.normalize('NFKC');
    if (/(?:[a-z]+:\/\/|[a-z]:[\\/]|\\\\|\/(?:home|users)\/)|[\w.+-]+@[\w.-]+|\b(?:\d{1,3}\.){3}\d{1,3}\b|1[3-9]\d{9}|[a-z0-9_+/=-]{40,}/i.test(normalized) ||
        /(?:password|passwd|pwd|token|secret|authorization|api[-_ ]?key|access[-_ ]?key|cookie|credential|密码|令牌|密钥|凭据)["'\s]*[:=：]|\b(?:bearer|basic)\s+\S+|(?:gh[pousr]_|github_pat_|ya29\.|akia|asia|akid|ltai|aiza|eyj|sk-)[\w.-]{8,}|-----BEGIN\s+.*PRIVATE\s+KEY/i.test(normalized)) return null;
    errorMessage = form.errorMessage.trim();
  }

  let environment;
  if (form.environment != null) {
    const info = form.environment;
    const optionalMatch = (value, pattern) => value === undefined ||
      (typeof value === 'string' && value.trim() === value && pattern.test(value));
    if (!shape(info, ['appVersion', 'installScope', 'windowsVersion', 'architecture']) ||
        !['machine', 'user', 'portable', 'unknown'].includes(info.installScope) ||
        !optionalMatch(info.appVersion, /^\d{1,10}\.\d{1,10}\.\d{1,10}(?:-release\.g[a-f0-9]{12})?$/) ||
        !optionalMatch(info.windowsVersion, /^\d{1,10}\.\d{1,10}(?:\.\d{1,10})?$/) ||
        (info.architecture !== undefined && !['x86', 'x64', 'arm', 'arm64'].includes(info.architecture))) return null;
    environment = info;
  }

  const capture = form.capture;
  if (capture !== undefined) {
    const states = ['notRequested', 'empty', 'captured', 'partial', 'unavailable'];
    if (!shape(capture, ['version', 'context', 'history']) || capture.version !== 2 ||
        !states.includes(capture.context) || !states.includes(capture.history)) return null;
  }

  let exceptionContext;
  if (form.exceptionContext != null) {
    const entries = form.exceptionContext;
    if (!Array.isArray(entries) || !entries.length || entries.length > (capture ? 64 : 21)) return null;
    const allowed = ['time', 'area', 'level', 'event', 'error', 'anchor'];
    if (capture) allowed.push('operation', 'provider', 'stage', 'outcome', 'httpStatus', 'elapsedMs', 'route', 'target', 'trace', 'previousRun');
    const within = (value, min, max) => value === undefined ||
      (Number.isSafeInteger(value) && value >= min && value <= max);
    if (entries.some((item, index) => !shape(item, allowed) ||
        (item.previousRun !== undefined && (item.previousRun !== true || index !== 0 || item.trace !== undefined ||
          item.level === 'INF' || !['Desktop', 'Frontend'].includes(item.area) ||
          !['desktop_crash', 'desktop_startup', 'desktop_renderer', 'frontend_failure'].includes(item.event))) ||
        typeof item.time !== 'string' || ![20, 24].includes(item.time.length) ||
        !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{3})?Z$/.test(item.time) ||
        !Number.isFinite(Date.parse(item.time)) ||
        new Date(item.time).toISOString() !== (item.time.length === 20 ? item.time.slice(0, -1) + '.000Z' : item.time) ||
        !AREAS.includes(item.area) || !['INF', 'WRN', 'ERR', 'CRT'].includes(item.level) ||
        typeof item.anchor !== 'boolean' || (item.anchor && item.level === 'INF') ||
        Object.entries(fields).some(([key, values]) => item[key] !== undefined && !values.includes(item[key])) ||
        !within(item.httpStatus, 100, 599) || !within(item.elapsedMs, 0, 600000) || !within(item.trace, 1, 64))) return null;

    const anchors = entries.map((item, index) => item.anchor ? index : -1).filter(index => index !== -1);
    // An all-information timeline is useful for silent failures and performance reports.
    if (capture) {
      if (anchors.length !== (entries.some(item => item.level !== 'INF') ? 1 : 0)) return null;
    } else if (anchors.length !== 1 || anchors[0] > 10 || entries.length - 1 - anchors[0] > 10) return null;
    exceptionContext = entries;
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

  if (capture) {
    const hasContext = Boolean(exceptionContext?.length);
    const hasHistory = Boolean(diagnostics?.length);
    if (hasContext !== ['captured', 'partial'].includes(capture.context) ||
        (hasHistory && !['captured', 'partial'].includes(capture.history)) ||
        (!hasHistory && capture.history === 'captured')) return null;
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
    errorMessage,
    environment,
    exceptionContext,
    capture,
    diagnostics,
    attachments: decodedAttachments,
  };
}
