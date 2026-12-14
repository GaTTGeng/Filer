#!/usr/bin/env python3
"""Authenticated webhook receiver that enqueues verified R2 mirror events per channel."""

import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import tempfile
import threading
import time

MAX_BODY = 2048
MAX_SKEW = 300
MAX_QUEUE_FILES = 16
MAX_BUNDLE_BYTES = 3 * 1024**3
REQUIRED_KEYS = frozenset({'channel', 'tag', 'sha256', 'size', 'timestamp'})
HEX64 = re.compile(r'^[a-f0-9]{64}$')
JSON_CT = re.compile(r'^application/json(?:;\s*charset=utf-8)?$', re.IGNORECASE)
TAG_RE = {
    'stable': re.compile(r'^v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)$'),
    'preview': re.compile(r'^v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-pre\.g[a-f0-9]{6}|-release\.g[a-f0-9]{12})$'),
}


def enqueue(queue_root, event):
    channel_dir = queue_root / event['channel']
    channel_dir.mkdir(mode=0o755, parents=True, exist_ok=True)
    name = f"{event['timestamp']:011d}-{event['sha256'][:16]}.json"
    target = channel_dir / name
    payload = json.dumps(event, separators=(',', ':')) + '\n'
    fd, tmp = tempfile.mkstemp(prefix='.event.', dir=channel_dir)
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as out:
            out.write(payload)
            out.flush()
            os.fsync(out.fileno())
            if hasattr(os, 'fchmod'):
                os.fchmod(out.fileno(), 0o644)
        os.replace(tmp, target)
    finally:
        Path(tmp).unlink(missing_ok=True)
    existing = sorted(p for p in channel_dir.glob('*.json') if not p.is_symlink() and p.is_file())
    for stale in existing[:-MAX_QUEUE_FILES]:
        stale.unlink(missing_ok=True)
    return target


def create_server(host, port, secrets, queue_root, clock=time.time, per_minute=30):
    if set(secrets) != {'stable', 'preview'} or not all(secrets.values()) or secrets['stable'] == secrets['preview']:
        raise ValueError('Distinct non-empty stable and preview notification secrets are required')
    queue_root = Path(queue_root)
    for ch in ('stable', 'preview'):
        (queue_root / ch).mkdir(mode=0o755, parents=True, exist_ok=True)
    lock = threading.Lock()
    rate = {'minute': 0, 'total': 0, 'ips': {}}

    def allow(ip):
        minute = int(clock() // 60)
        with lock:
            if rate['minute'] != minute:
                rate['minute'], rate['total'], rate['ips'] = minute, 0, {}
            if rate['total'] >= per_minute * 2 or len(rate['ips']) >= 4096:
                return False
            count = rate['ips'].get(ip, 0) + 1
            if count > per_minute:
                return False
            rate['ips'][ip] = count
            rate['total'] += 1
            return True

    class Handler(BaseHTTPRequestHandler):
        protocol_version = 'HTTP/1.1'

        def log_message(self, fmt, *args):
            # Never log raw headers, signatures, or request payloads.
            return

        def finish_json(self, code, data=None):
            raw = json.dumps(data or {}, separators=(',', ':')).encode('utf-8')
            self.send_response(code)
            self.send_header('Content-Type', 'application/json')
            self.send_header('Cache-Control', 'no-store')
            self.send_header('Content-Length', str(len(raw)))
            self.send_header('Connection', 'close')
            self.end_headers()
            self.wfile.write(raw)

        def reject_method(self):
            if self.path != '/filer/updates/notify':
                return self.finish_json(404)
            return self.finish_json(405)

        do_GET = do_HEAD = do_PUT = do_DELETE = do_PATCH = do_OPTIONS = reject_method

        def do_POST(self):
            if self.path != '/filer/updates/notify':
                return self.finish_json(404)
            ip = self.headers.get('X-Real-IP') or self.client_address[0]
            if not allow(ip):
                return self.finish_json(429)
            if not JSON_CT.fullmatch((self.headers.get('Content-Type') or '').strip()) or self.headers.get('Content-Encoding'):
                return self.finish_json(415)
            try:
                length = int(self.headers.get('Content-Length', ''))
            except ValueError:
                return self.finish_json(400)
            if length <= 0 or length > MAX_BODY:
                return self.finish_json(413 if length > MAX_BODY else 400)
            raw = self.rfile.read(length)
            if len(raw) != length:
                return self.finish_json(400)
            sig = (self.headers.get('X-Filer-Signature') or '').strip()
            if not HEX64.fullmatch(sig):
                return self.finish_json(401)
            try:
                body = json.loads(raw.decode('utf-8'))
            except (UnicodeDecodeError, ValueError):
                return self.finish_json(400)
            signed = isinstance(body, dict) and body.get('kind') == 'machine'
            fields = REQUIRED_KEYS | {'kind'} if signed else REQUIRED_KEYS
            if not isinstance(body, dict) or body.keys() != fields:
                return self.finish_json(400)
            channel = body.get('channel')
            if not isinstance(channel, str) or channel not in secrets:
                return self.finish_json(400)
            expected = hmac.new(secrets[channel], raw, hashlib.sha256).hexdigest()
            if not hmac.compare_digest(sig, expected):
                return self.finish_json(401)
            timestamp = body['timestamp']
            if type(timestamp) is not int or abs(int(clock()) - timestamp) > MAX_SKEW:
                return self.finish_json(401)
            tag, sha256, size = body['tag'], body['sha256'], body['size']
            limit = 32 * 1024 if signed else MAX_BUNDLE_BYTES
            if (not isinstance(tag, str) or len(tag) > 64 or not TAG_RE[channel].fullmatch(tag) or
                    not isinstance(sha256, str) or not HEX64.fullmatch(sha256) or
                    type(size) is not int or not (0 < size <= limit)):
                return self.finish_json(400)
            event = {'channel': channel, 'tag': tag, 'sha256': sha256, 'size': size, 'timestamp': timestamp}
            if signed:
                event['kind'] = 'machine'
            try:
                with lock:
                    enqueue(queue_root, event)
            except OSError:
                return self.finish_json(503)
            return self.finish_json(202, {'accepted': True, 'channel': channel, 'tag': tag})

    class NotifyServer(ThreadingHTTPServer):
        daemon_threads = True
        allow_reuse_address = True
        request_queue_size = 16

        def process_request(self, request, client_address):
            request.settimeout(10)
            return super().process_request(request, client_address)

    return NotifyServer((host, port), Handler)


def main():
    cred_dir = Path(os.environ['CREDENTIALS_DIRECTORY'])
    secrets = {ch: (cred_dir / ch).read_text(encoding='utf-8').strip().encode('utf-8') for ch in ('stable', 'preview')}
    queue_root = Path(os.environ['STATE_DIRECTORY'])
    port = int(os.environ.get('FILER_NOTIFY_PORT', '9088'))
    server = create_server('127.0.0.1', port, secrets, queue_root)
    server.serve_forever()


if __name__ == '__main__':
    main()
