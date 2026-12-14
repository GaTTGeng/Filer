"""Exercise both R2 mirror protocols without contacting GitHub, R2, or Tencent."""

import hashlib
import hmac
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import Mock, patch

import r2_publish as r2


@patch.dict(os.environ, {'GITHUB_REPOSITORY': 'owner/repo'})
class PublishTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / 'bundle.tar'
        self.sha = 'a' * 40
        self.fixture('stable')
        gh = patch.object(r2.preview, 'gh', side_effect=self.github)
        self.gh = gh.start()
        self.addCleanup(gh.stop)

    def fixture(self, channel):
        is_preview = channel == 'preview'
        self.tag = 'v1.3.1' + ('-release.g' + self.sha[:12] if is_preview else '')
        names = [f'Filer-{self.tag[1:]}-win-x64-{s}' for s in ('setup.exe', 'portable.zip')]
        self.files = {name: name.encode() for name in names}
        self.files[r2.MANIFEST] = ''.join(f'{hashlib.sha256(data).hexdigest()}  {name}\r\n'
                                          for name, data in self.files.items()).encode()
        self.release = dict(id=6, name='正式版', tag_name=self.tag, target_commitish=self.sha,
                            body=f'Commit: {self.sha}', draft=False, prerelease=is_preview,
                            published_at='2026-12-14T05:00:00Z', assets=[
                                dict(name=n, state='uploaded', size=len(d), digest='sha256:' + hashlib.sha256(d).hexdigest())
                                for n, d in self.files.items()])

    def github(self, *args, **kwargs):
        if args == ('api', 'repos/owner/repo/git/ref/tags/' + self.tag):
            return json.dumps({'object': {'sha': self.sha}})
        if args == ('api', 'repos/owner/repo/releases/tags/' + self.tag):
            return json.dumps(self.release)
        self.assertEqual(args[:-1], ('release', 'download', self.tag, '--repo', 'owner/repo', '--dir'))
        for name, data in self.files.items():
            (Path(args[-1]) / name).write_bytes(data)

    def test_bundles_are_deterministic_and_match_receivers(self):
        for channel in ('stable', 'preview'):
            self.fixture(channel)
            r2.build(channel, self.tag, None, self.path)
            first = self.path.read_bytes()
            r2.build(channel, self.tag, self.sha if channel == 'preview' else None, self.path)
            self.assertEqual(self.path.read_bytes(), first)
            prefix = 'assets/' if channel == 'stable' else ''
            with tarfile.open(self.path) as archive:
                self.assertEqual(archive.getnames(), ['meta.json', *(prefix+n for n in self.files)])
                keys = ('tag_name', 'name', 'body', 'draft', 'prerelease', 'published_at') if prefix else (
                    'tag_name', 'target_commitish', 'id', 'published_at')
                self.assertEqual(json.load(archive.extractfile('meta.json')), {k:self.release[k] for k in keys})
                for name, data in self.files.items():
                    self.assertEqual(archive.extractfile(prefix + name).read(), data)
            if channel == 'preview' and os.name == 'posix':
                root = self.path.parent / 'preview'
                r2.preview.receive(io.BytesIO(first), root, 'https://mirror.invalid/preview')
                self.assertEqual(json.loads((root / 'releases/latest').read_text())['tag_name'], self.tag)

    def test_reject_injection_and_wrong_channel_before_gh(self):
        for channel, tag in [('stable','../foo'), ('stable','v1.3.1\n'), ('stable','v1.3.1-release.gaaaaaaaaaaaa'),
                             ('preview','v1.3.1'), ('other','v1.3.1'), ('stable','--help')]:
            with self.assertRaises(ValueError):
                r2.build(channel, tag, None, self.path)
        self.gh.assert_not_called()

    def test_reject_incomplete_or_forged_releases(self):
        for patch_data in [dict(draft=True), dict(prerelease=True), dict(tag_name='v1.3.2'),
                           dict(published_at='2026-12-14'), dict(assets=[{'name':'../other'}])]:
            with patch.dict(self.release, patch_data), self.assertRaises(ValueError):
                r2.build('stable', self.tag, None, self.path)
        self.fixture('preview')
        with self.assertRaises(ValueError):
            r2.build('preview', self.tag, 'b'*40, self.path)
        self.sha = 'b'*40
        with self.assertRaises(ValueError):
            r2.build('preview', self.tag, None, self.path)

    def test_reject_bad_sha_in_both_channels(self):
        for channel in ('stable', 'preview'):
            self.fixture(channel)
            self.release['assets'][0]['digest'] = 'sha256:' + '0'*64
            with self.assertRaisesRegex(ValueError, 'digest mismatch'):
                r2.build(channel, self.tag, None, self.path)
            self.files[r2.MANIFEST] = b'wrong'
            with self.assertRaisesRegex(ValueError, 'SHA256SUMS'):
                r2.build(channel, self.tag, None, self.path)

    def test_size_gate_and_upload_only(self):
        s3 = Mock()
        s3.head_object.return_value = {'ContentLength':0}
        with (patch.object(r2, 'client', return_value=s3), patch.object(r2, 'notify') as notify,
              patch('sys.argv', ['r2_publish.py', 'stable', self.tag, '--upload-only']),
              patch('sys.stdout', new_callable=io.StringIO) as output):
            with self.assertRaisesRegex(ValueError, 'size mismatch'):
                r2.main()
            self.assertEqual(output.getvalue(), '')
            r2.build('stable', self.tag, None, self.path)
            digest = hashlib.sha256(self.path.read_bytes()).hexdigest()
            size = self.path.stat().st_size
            s3.head_object.return_value = {'ContentLength':size}
            r2.main()
            event = json.loads(output.getvalue())
            self.assertIs(type(event.pop('timestamp')), int)
            self.assertEqual(event, dict(channel='stable', tag=self.tag, sha256=digest, size=size))
            s3.head_object.assert_called_with(Bucket='filer-stable', Key=f'bundles/{self.tag}/{digest}.tar')
            notify.assert_not_called()

    @patch('time.sleep')
    @patch('http.client.HTTPSConnection')
    def test_notify_signs_raw_bytes_only_202_succeeds(self, https, sleep):
        event = dict(channel='preview', tag='v1.3.1-release.gaaaaaaaaaaaa', sha256='b'*64, size=42)
        context = object()
        connection = https.return_value
        connection.getresponse.side_effect = [OSError('offline'), Mock(status=302), Mock(status=202)]
        r2.notify(event, context, b'fixture')
        https.assert_called_with('124.222.25.118', 8443, context=context, timeout=20)
        self.assertEqual(connection.request.call_count, 3)
        for call in connection.request.call_args_list:
            method, path, raw, headers = call.args
            self.assertEqual((method,path), ('POST','/filer/updates/notify'))
            self.assertEqual(headers['X-Filer-Signature'], hmac.new(b'fixture',raw,'sha256').hexdigest())
            data = json.loads(raw)
            self.assertIs(type(data.pop('timestamp')), int)
            self.assertEqual(data,event)
        connection.getresponse.side_effect = None
        connection.getresponse.return_value.status = 200
        with self.assertRaisesRegex(OSError, 'expected 202'):
            r2.notify(event, context, b'fixture')
