import { filerApi } from '../services/filerApi';
import type { ClientErrorKind } from '../types';

let installed = false;
const recentFingerprints = new Map<string, number>();
const DEDUPE_WINDOW_MS = 10_000;

function shouldReport(fingerprint: string): boolean {
  const now = Date.now();
  const last = recentFingerprints.get(fingerprint);
  if (last !== undefined && now - last < DEDUPE_WINDOW_MS) {
    return false;
  }

  recentFingerprints.set(fingerprint, now);
  if (recentFingerprints.size > 64) {
    for (const [key, ts] of recentFingerprints.entries()) {
      if (now - ts >= DEDUPE_WINDOW_MS) {
        recentFingerprints.delete(key);
      }
    }
  }

  return true;
}

export function classifyClientError(error: unknown): ClientErrorKind {
  const name = error instanceof Error || (typeof DOMException !== 'undefined' && error instanceof DOMException)
    ? error.name
    : undefined;
  switch (name) {
    case 'TypeError':
    case 'SyntaxError':
    case 'RangeError':
    case 'ReferenceError':
    case 'AbortError':
      return name;
    default:
      return 'Other';
  }
}

export function reportFrontendError(params: {
  source: string;
  message: string;
  stack?: string;
  errorKind?: ClientErrorKind;
  componentStack?: string;
  severity?: 'warning' | 'error' | 'critical';
  extra?: string;
}): void {
  const message = params.message?.trim() || 'Unknown frontend error';
  const fingerprint = `${params.source}|${message}|${params.stack?.slice(0, 120) ?? ''}`;
  if (!shouldReport(fingerprint)) {
    return;
  }

  void filerApi.diagnostics
    .reportClientError({
      source: params.source,
      errorKind: params.errorKind,
      message,
      stack: params.stack,
      componentStack: params.componentStack,
      severity: params.severity ?? 'error',
      url: typeof window !== 'undefined' ? window.location.href : undefined,
      extra: params.extra,
    })
    .catch(() => {
      // Never allow error reporting itself to throw.
    });
}

export function installGlobalErrorHandlers(): void {
  if (installed || typeof window === 'undefined') {
    return;
  }
  installed = true;

  window.addEventListener('error', (event: ErrorEvent) => {
    const err = event.error instanceof Error ? event.error : null;
    const message = err?.message || event.message || 'Uncaught window error';
    const stack = err?.stack;
    const location =
      event.filename ? `${event.filename}:${event.lineno}:${event.colno}` : undefined;

    console.error('[Filer] Uncaught window error:', event.error ?? event.message);
    reportFrontendError({
      source: 'window.onerror',
      errorKind: classifyClientError(event.error),
      message,
      stack,
      severity: 'error',
      extra: location,
    });
  });

  window.addEventListener('unhandledrejection', (event: PromiseRejectionEvent) => {
    const reason = event.reason;
    const message =
      reason instanceof Error
        ? reason.message
        : typeof reason === 'string'
          ? reason
          : 'Unhandled promise rejection';
    const stack = reason instanceof Error ? reason.stack : undefined;

    console.error('[Filer] Unhandled promise rejection:', reason);
    reportFrontendError({
      source: 'window.unhandledrejection',
      errorKind: classifyClientError(reason),
      message,
      stack,
      severity: 'error',
    });
  });
}
