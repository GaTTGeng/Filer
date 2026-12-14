"""Tests for the authenticated R2 mirror notification webhook and queue drain."""

import hashlib
import hmac
import http.client
import json
from pathlib import Path
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch

import r2_notify as notify
import r2_pull as pull


STABLE_SECRET = b'stable-notify-secret-fixture'
PREVIEW_SECRET = b'preview-notify-secret-fixture'
DIGEST = 'a' * 64


class NotifyAndDrainTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.now = 1_797_231_600
        self.server = notify.create_server(
            '127.0.0.1', 0, {'stable': STABLE_SECRET, 'preview': PREVIEW_SECRET},
            self.root / 'queue', clock=lambda: self.now, per_minute=20,
        )
        thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.port = self.server.server_address[1]

    def post(self, payload, secret=STABLE_SECRET, path='/filer/updates/notify', headers=None, method='POST'):
        raw = payload if isinstance(payload, bytes) else json.dumps(payload, separators=(',', ':')).encode('utf-8')
        req_headers = {'Content-Type': 'application/json'}
        if secret is not None:
            req_headers['X-Filer-Signature'] = hmac.new(secret, raw, hashlib.sha256).hexdigest()
        if headers:
            req_headers.update(headers)
        conn = http.client.HTTPConnection('127.0.0.1', self.port, timeout=5)
        try:
            conn.request(method, path, raw if method == 'POST' else None, req_headers)
            resp = conn.getresponse()
            return resp.status, resp.read()
        finally:
            conn.close()

    def test_valid_event_enqueued_and_cross_channel_rejected(self):
        event = {'channel': 'stable', 'tag': 'v1.3.1', 'sha256': DIGEST, 'size': 1024, 'timestamp': self.now}
        status, body = self.post(event, secret=PREVIEW_SECRET)
        self.assertEqual(status, 401)
        self.assertEqual(list((self.root / 'queue' / 'stable').glob('*.json')), [])

        status, body = self.post(event, secret=STABLE_SECRET)
        self.assertEqual(status, 202)
        self.assertEqual(json.loads(body), {'accepted': True, 'channel': 'stable', 'tag': 'v1.3.1'})
        files = list((self.root / 'queue' / 'stable').glob('*.json'))
        self.assertEqual(len(files), 1)
        self.assertEqual(json.loads(files[0].read_text(encoding='utf-8')), event)

    def test_reject_invalid_method_path_ct_timestamp_and_payload(self):
        event = {'channel': 'preview', 'tag': 'v1.3.1-release.g1234567890ab', 'sha256': DIGEST, 'size': 99, 'timestamp': self.now}
        self.assertEqual(self.post(event, secret=PREVIEW_SECRET, method='GET')[0], 405)
        self.assertEqual(self.post(event, secret=PREVIEW_SECRET, path='/other')[0], 404)
        self.assertEqual(self.post(event, secret=PREVIEW_SECRET, headers={'Content-Type': 'text/plain'})[0], 415)
        self.assertEqual(self.post(event, secret=PREVIEW_SECRET, headers={'Content-Encoding': 'gzip'})[0], 415)
        self.assertEqual(self.post(b'x' * (notify.MAX_BODY + 1), secret=PREVIEW_SECRET)[0], 413)
        self.assertEqual(self.post(dict(event, timestamp=self.now - 301), secret=PREVIEW_SECRET)[0], 401)
        self.assertEqual(self.post(dict(event, timestamp=self.now + 301), secret=PREVIEW_SECRET)[0], 401)
        self.assertEqual(self.post(dict(event, extra=1), secret=PREVIEW_SECRET)[0], 400)
        self.assertEqual(self.post(dict(event, tag='v1.3.1'), secret=PREVIEW_SECRET)[0], 400)
        self.assertEqual(self.post(dict(event, size=0), secret=PREVIEW_SECRET)[0], 400)
        self.assertEqual(self.post(event, secret=None)[0], 401)

    def test_queue_prunes_oldest_entries(self):
        for i in range(notify.MAX_QUEUE_FILES + 4):
            event = {'channel': 'stable', 'tag': f'v1.3.{i}', 'sha256': f'{i:064x}', 'size': 10, 'timestamp': self.now + i}
            notify.enqueue(self.root / 'queue', event)
        files = sorted((self.root / 'queue' / 'stable').glob('*.json'))
        self.assertEqual(len(files), notify.MAX_QUEUE_FILES)
        self.assertEqual(json.loads(files[0].read_text())['tag'], 'v1.3.4')

    def test_drain_skips_handled_retries_transient_and_rejects_bad_bundle(self):
        queue_dir = self.root / 'queue' / 'stable'
        state_dir = self.root / 'state'
        state_dir.mkdir()
        event = {'channel': 'stable', 'tag': 'v1.3.1', 'sha256': DIGEST, 'size': 123, 'timestamp': self.now}
        notify.enqueue(self.root / 'queue', event)

        factory = Mock(return_value=object())
        with patch.object(pull, 'pull_one', side_effect=[EOFError('drop'), 'published']) as mock_pull:
            self.assertEqual(pull.drain('stable', queue_dir, state_dir, client_factory=factory, errors_factory=lambda: ()), 1)
            self.assertEqual(pull.drain('stable', queue_dir, state_dir, client_factory=factory, errors_factory=lambda: ()), 0)
            self.assertEqual(mock_pull.call_count, 2)

        # Idle drain must not create an S3 client or contact R2.
        factory.reset_mock()
        self.assertEqual(pull.drain('stable', queue_dir, state_dir, client_factory=factory, errors_factory=lambda: ()), 0)
        factory.assert_not_called()

        # Permanent validation failure is marked rejected and not retried infinitely.
        bad = {'channel': 'stable', 'tag': 'v1.3.2', 'sha256': 'b' * 64, 'size': 456, 'timestamp': self.now + 1}
        notify.enqueue(self.root / 'queue', bad)
        with patch.object(pull, 'pull_one', side_effect=ValueError('bad sha')) as mock_pull:
            self.assertEqual(pull.drain('stable', queue_dir, state_dir, client_factory=factory, errors_factory=lambda: ()), 1)
            self.assertEqual(pull.drain('stable', queue_dir, state_dir, client_factory=factory, errors_factory=lambda: ()), 0)
            mock_pull.assert_called_once()


if __name__ == '__main__':
    unittest.main()
