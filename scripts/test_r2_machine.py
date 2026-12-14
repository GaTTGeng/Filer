"""End-to-end machine promotion with disposable signing keys and local transports only."""

import base64
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
import http.client
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

import r2_machine as machine
import r2_notify as notify
import r2_publish as publisher
import r2_pull as receiver


def sha(data):
    return hashlib.sha256(data).hexdigest()


def b64(data):
    return base64.b64encode(data).decode('ascii')


class Storage:
    def __init__(self):
        self.objects = {}

    def upload_file(self, path, bucket, key):
        self.objects[bucket, key] = Path(path).read_bytes()

    def head_object(self, Bucket, Key):
        return {'ContentLength': len(self.objects[Bucket, Key])}

    def get_object(self, Bucket, Key, Range):
        data = self.objects[Bucket, Key]
        start = int(Range[6:-1])
        return dict(ContentRange=f'bytes {start}-{len(data)-1}/{len(data)}',
                    ContentLength=len(data)-start, Body=io.BytesIO(data[start:]))


class SignedMirrorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        keys = tempfile.TemporaryDirectory()
        cls.addClassCleanup(keys.cleanup)
        cls.private = Path(keys.name) / 'fixture.pem'
        cls.public = Path(keys.name) / 'public.pem'
        subprocess.run(['openssl', 'genpkey', '-algorithm', 'RSA', '-pkeyopt', 'rsa_keygen_bits:3072',
                        '-out', str(cls.private)], check=True, capture_output=True)
        subprocess.run(['openssl', 'pkey', '-in', str(cls.private), '-pubout', '-out', str(cls.public)],
                       check=True, capture_output=True)

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.state = self.root / 'state'
        self.state.mkdir()
        self.s3 = Storage()
        self.commit = 'a' * 40
        self.binary = b'Windows installer test bytes'
        self.enterContext(patch.dict(receiver.ROOTS, {c: self.root / c for c in ('stable', 'preview')}))
        self.enterContext(patch.object(receiver, 'MACHINE_KEY', self.public))
        self.enterContext(patch.dict(os.environ, GITHUB_REPOSITORY='owner/repo',
                                     FILER_MACHINE_PUBLIC_KEY_PEM=self.public.read_text()))

    def fixture(self, channel='preview', base='1.4.0', sequence=1):
        self.channel = channel
        self.version = base + ('-release.g' + self.commit[:12] if channel == 'preview' else '')
        self.tag = 'v' + self.version
        self.name = f'Filer-{self.version}-win-x64-setup.exe'
        self.folder = receiver.ROOTS[channel]
        self.feed = self.folder / 'machine' / 'latest.json'
        self.installer = self.folder / 'releases' / 'download' / self.tag / self.name
        self.release = dict(tag_name=self.tag, id=5, draft=False, prerelease=channel == 'preview',
                            target_commitish=self.commit, published_at='2026-12-14T08:30:00Z',
                            body='Commit: ' + self.commit, assets=[
                                dict(name=n, state='uploaded', size=len(self.binary), digest='sha256:' + sha(self.binary))
                                for n in (self.name, self.name.replace('setup.exe', 'portable.zip'), 'SHA256SUMS.txt')])
        installer = self.root / self.name
        installer.write_bytes(self.binary)
        output = Path(tempfile.mkdtemp(dir=self.root)) / 'authorization'
        subprocess.run([sys.executable, str(Path(__file__).with_name('sign-machine-update.py')),
                        '--version', self.version, '--installer', str(installer), '--sequence', str(sequence),
                        '--private-key', str(self.private), '--output', str(output)], check=True, capture_output=True)
        self.manifest = (output / 'machine-update.json').read_bytes()
        self.signature = (output / 'machine-update.sig').read_bytes()
        os.environ['FILER_MACHINE_MANIFEST'] = b64(self.manifest)
        os.environ['FILER_MACHINE_SIGNATURE'] = b64(self.signature)
        self.raw = machine.canonical(dict(manifest=b64(self.manifest), signature=b64(self.signature)))

    def mirror(self):
        self.installer.parent.mkdir(parents=True, exist_ok=True)
        self.installer.write_bytes(self.binary)
        releases = self.folder / 'releases'
        (releases / 'tags').mkdir(exist_ok=True)
        tag_file = self.tag + ('.json' if self.channel == 'stable' else '')
        self.current = releases / ('latest.json' if self.channel == 'stable' else 'latest')
        for path in (releases / 'tags' / tag_file, self.current):
            path.write_text(json.dumps(self.release))

    def publish(self):
        def gh(*args, **kwargs):
            if args[1].endswith('/git/ref/tags/' + self.tag):
                return json.dumps(dict(object=dict(sha=self.commit)))
            self.assertEqual(args, ('api', 'repos/owner/repo/releases/tags/' + self.tag))
            return json.dumps(self.release)
        with (patch.object(publisher.preview, 'gh', side_effect=gh),
              patch.object(publisher, 'client', return_value=self.s3),
              patch('sys.argv', ['r2_publish.py', self.channel, self.tag, '--machine', '--upload-only']),
              patch('sys.stdout', new_callable=io.StringIO) as output):
            publisher.main()
            event = json.loads(output.getvalue())
        self.assertEqual(event['kind'], 'machine')
        self.assertEqual(event['sha256'], sha(self.raw))
        self.assertEqual(self.s3.objects['filer-' + self.channel, f'machine/{self.tag}/{sha(self.raw)}.json'], self.raw)
        return event

    def drain(self):
        return receiver.drain(self.channel, self.root / 'queue' / self.channel, self.state,
                              client_factory=lambda: self.s3, errors_factory=lambda: ())

    def test_sign_notify_wait_for_installer_then_publish_atomically_in_both_channels(self):
        secrets = {'stable': b'fixture-stable', 'preview': b'fixture-preview'}
        server = notify.create_server('127.0.0.1', 0, secrets, self.root / 'queue')
        self.addCleanup(server.server_close)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.shutdown)

        def post(event, secret):
            data = machine.canonical(event)
            headers = {'Content-Type': 'application/json',
                       'X-Filer-Signature': hmac.new(secret, data, hashlib.sha256).hexdigest()}
            conn = http.client.HTTPConnection('127.0.0.1', server.server_address[1], timeout=5)
            try:
                conn.request('POST', '/filer/updates/notify', data, headers)
                return conn.getresponse().status
            finally:
                conn.close()

        for channel in ('preview', 'stable'):
            self.fixture(channel)
            event = self.publish()
            self.assertEqual(post(event, b'wrong channel'), 401)
            self.assertEqual(post(dict(event, size=machine.MAX_ENVELOPE + 1), secrets[channel]), 400)
            self.assertEqual(post(dict(event, kind='other'), secrets[channel]), 400)
            self.assertEqual(post(event, secrets[channel]), 202)
            self.assertEqual(self.drain(), 1)
            self.assertFalse(self.feed.exists())
            self.mirror()
            self.installer.unlink()
            self.assertEqual(self.drain(), 1)
            self.assertFalse(self.feed.exists())
            self.installer.write_bytes(self.binary)
            before = self.current.read_bytes()
            self.assertEqual(self.drain(), 0)
            self.assertEqual(self.current.read_bytes(), before)
            self.assertEqual(self.feed.read_bytes(), self.raw)
            self.assertEqual(self.feed.stat().st_mode & 0o777, 0o644)
            self.assertEqual(self.drain(), 0)
            self.assertEqual(receiver.promote_machine(channel, self.tag, self.raw), 'already published')

    def test_wrong_key_expiry_noncanonical_or_cross_channel_fail_closed(self):
        self.fixture()
        key = self.public.read_bytes()
        for raw in (self.raw.rstrip(), self.raw.replace(b'{', b'{"manifest":"",', 1),
                    self.raw.replace(b'"manifest":"', b'"manifest":" ', 1),
                    machine.canonical(dict(manifest=b64(self.manifest), signature=b64(bytes(384)))),
                    b' ' * (machine.MAX_ENVELOPE + 1)):
            with self.assertRaises(ValueError):
                machine.verify(raw, 'preview', key)
        with self.assertRaises(ValueError):
            machine.verify(self.raw, 'stable', key)
        with self.assertRaises(ValueError):
            machine.verify(self.raw, 'preview', key + key)
        future = datetime.now(timezone.utc) + timedelta(days=8)
        with self.assertRaises(ValueError):
            machine.verify(self.raw, 'preview', key, now=future)
        self.assertEqual(machine.verify(self.raw, 'preview', key, previous=True, now=future)['sequence'], 1)
        with patch.dict(os.environ, FILER_MACHINE_PUBLIC_KEY_PEM=''), self.assertRaises(ValueError):
            self.publish()
        self.assertFalse(self.s3.objects)

    def test_reject_mismatched_github_and_mirror_installer(self):
        self.fixture()
        self.release['assets'][0]['digest'] = 'sha256:' + '0' * 64
        with self.assertRaisesRegex(ValueError, 'GitHub asset'):
            self.publish()
        self.assertFalse(self.s3.objects)
        self.mirror()
        self.installer.write_bytes(b'X' * len(self.binary))
        with self.assertRaisesRegex(ValueError, 'Mirrored installer'):
            receiver.promote_machine(self.channel, self.tag, self.raw)
        self.assertFalse(self.feed.exists())

    def test_stale_conflicting_or_superseded_event_cannot_replace_signed_feed(self):
        self.fixture(sequence=5)
        self.mirror()
        self.assertEqual(receiver.promote_machine(self.channel, self.tag, self.raw), 'published')
        accepted = self.feed.read_bytes()
        self.fixture(sequence=4)
        self.assertEqual(receiver.promote_machine(self.channel, self.tag, self.raw), 'superseded')
        self.fixture(sequence=5)
        with self.assertRaisesRegex(ValueError, 'Conflicting machine sequence'):
            receiver.promote_machine(self.channel, self.tag, self.raw)
        self.fixture(sequence=6)
        self.current.write_text(json.dumps(dict(self.release, id=6, target_commitish='b' * 40,
                                                tag_name='v1.4.0-release.gbbbbbbbbbbbb')))
        self.assertEqual(receiver.promote_machine(self.channel, self.tag, self.raw), 'superseded')
        self.assertEqual(self.feed.read_bytes(), accepted)
        self.mirror()
        self.assertEqual(receiver.promote_machine(self.channel, self.tag, self.raw), 'published')
        self.assertEqual(self.feed.read_bytes(), self.raw)

    def test_higher_sequence_does_not_allow_base_version_rollback(self):
        self.fixture(channel='stable', base='1.5.0', sequence=1)
        self.mirror()
        self.assertEqual(receiver.promote_machine(self.channel, self.tag, self.raw), 'published')
        previous = self.feed.read_bytes()
        self.fixture(channel='stable', base='1.4.0', sequence=2)
        self.mirror()
        with self.assertRaisesRegex(ValueError, 'version rollback'):
            receiver.promote_machine(self.channel, self.tag, self.raw)
        self.assertEqual(self.feed.read_bytes(), previous)

    def test_cannot_authorize_legacy_versions(self):
        with self.assertRaises(subprocess.CalledProcessError):
            self.fixture(base='1.3.2')


if __name__ == '__main__':
    unittest.main()
