import hashlib
import io
import json
import os
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch

import r2_pull as pull


SHA = '1234567890ab' * 3 + 'abcd'
TAGS = {'stable': 'v1.4.0', 'preview': 'v1.4.0-release.g' + SHA[:12]}


def sha(data):
    return hashlib.sha256(data).hexdigest()


def entries(channel):
    tag = TAGS[channel]
    meta = dict(tag_name=tag, published_at='2026-12-14T06:00:00Z')
    prefix = ''
    if channel == 'preview':
        meta.update(target_commitish=SHA, id=123)
    else:
        meta.update(draft=False, prerelease=False, name='Filer', body='Example')
        prefix = 'assets/'
    files = [(f'Filer-{tag[1:]}-win-x64-{suffix}', suffix.encode()) for suffix in ('setup.exe', 'portable.zip')]
    manifest = ''.join(f'{sha(data)}  {name}\r\n' for name, data in files).encode()
    return [('meta.json', json.dumps(meta).encode()), *[(prefix + name, data) for name, data in files],
            (prefix + pull.SUMS, manifest)]


class PullTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.bundle = self.root / 'bundle.tar'
        roots = patch.dict(pull.ROOTS, {k: self.root / k for k in TAGS})
        roots.start()
        self.addCleanup(roots.stop)

    def pack(self, files, link=None):
        with tarfile.open(self.bundle, 'w', format=tarfile.USTAR_FORMAT) as tar:
            for index, (name, data) in enumerate(files):
                header = tarfile.TarInfo(name)
                header.size = len(data)
                if link == index:
                    header.type = tarfile.SYMTYPE
                    header.linkname = 'elsewhere'
                tar.addfile(header, io.BytesIO(data))

    @patch('r2_pull.time.sleep')
    def test_range_resume_partial_stream(self, sleep):
        payload = b'original bytes'
        self.bundle.write_bytes(payload[:3])
        requests = []

        class Stream(io.BytesIO):
            def read(self, size):
                if self.tell() and len(requests) == 1:
                    raise TimeoutError()
                return super().read(4)

        class R2:
            def get_object(self, **kw):
                requests.append(kw)
                start = int(kw['Range'][6:-1])
                return dict(ContentRange=f'bytes {start}-{len(payload)-1}/{len(payload)}',
                            ContentLength=len(payload)-start, Body=Stream(payload[start:]))

        pull.download(R2(), 'stable', TAGS['stable'], sha(payload), len(payload), self.bundle)
        self.assertEqual([r['Range'] for r in requests], ['bytes=3-', 'bytes=7-'])
        self.assertEqual(requests[0]['Key'], f'bundles/v1.4.0/{sha(payload)}.tar')
        self.assertEqual(requests[0]['Bucket'], 'filer-stable')
        self.assertEqual(self.bundle.read_bytes(), payload)
        self.bundle.write_bytes(b'x' * len(payload))
        with self.assertRaises(ValueError):
            pull.download(R2(), 'stable', TAGS['stable'], sha(payload), len(payload), self.bundle)
        self.assertFalse(self.bundle.exists())

    def test_wrong_range_does_not_append(self):
        class R2:
            def get_object(self, **kw):
                return dict(ContentRange='bytes 0-4/5', ContentLength=5, Body=io.BytesIO(b'wrong'))
        self.bundle.write_bytes(b'x')
        with self.assertRaises(ValueError):
            pull.download(R2(), 'stable', TAGS['stable'], sha(b'wrong'), 5, self.bundle)
        self.assertEqual(self.bundle.read_bytes(), b'x')

    def test_channel_binding_and_unsafe_archives(self):
        for channel in TAGS:
            for tag in ('../v1.0.0', 'v01.0.0', 'v1.0.0\n', TAGS['preview' if channel == 'stable' else 'stable']):
                with self.assertRaises(ValueError):
                    pull.check_tag(channel, tag)
            files = entries(channel)
            meta, first, second, sums = files
            changed = dict(json.loads(meta[1]), tag_name='v1.0.1')
            wrong = dict(json.loads(meta[1]), prerelease=channel == 'stable', target_commitish='0' * 40)
            for invalid in ([meta, first, first, sums], [*files, ('unknown', b'bad')],
                            [meta, ('../' + first[0], first[1]), second, sums],
                            [meta, (first[0], b'altered'), second, sums],
                            [meta, first, second, (sums[0], b'x' * 4097)],
                            [meta, first, second, (sums[0], sums[1].splitlines()[0])],
                            [(meta[0], json.dumps(changed).encode()), first, second, sums],
                            [(meta[0], json.dumps(wrong).encode()), first, second, sums]):
                self.pack(invalid)
                with self.assertRaises(ValueError):
                    pull.verify_bundle(self.bundle, channel, TAGS[channel])
            self.pack(files, link=1)
            with self.assertRaises(ValueError):
                pull.verify_bundle(self.bundle, channel, TAGS[channel])

    def test_publication_checks_immutable_replay_and_order(self):
        for channel, tag in TAGS.items():
            files = entries(channel)
            self.pack(files)
            meta, assets = pull.verify_bundle(self.bundle, channel, tag)
            args = channel, self.bundle, meta, assets
            stable = channel == 'stable'
            releases = pull.ROOTS[channel] / 'releases'
            latest = releases / ('latest.json' if stable else 'latest')
            index = releases / 'tags' / (tag + '.json' if stable else tag)
            folder = releases / 'download' / tag
            base = pull.BASE if stable else pull.BASE + '/preview'
            row = dict(meta, prerelease=not stable, draft=False, assets=[
                dict(name=k, size=v[0], browser_download_url=f'{base}/releases/download/{tag}/{k}')
                for k, v in assets.items()])

            def receiver(command, stdin, env, check, umask):
                self.assertEqual(command, [pull.RECEIVERS[channel]])
                self.assertEqual(stdin.read(), self.bundle.read_bytes())
                self.assertNotIn('AWS_SECRET_ACCESS_KEY', env)
                self.assertEqual(env.get('SSH_ORIGINAL_COMMAND'), None if stable else 'receive-preview')
                self.assertTrue(check)
                self.assertEqual(umask, 0o022)
                folder.mkdir(parents=True)
                for name, data in files[1:]:
                    (folder / Path(name).name).write_bytes(data)
                index.parent.mkdir()
                index.write_text(json.dumps(row))
                latest.write_text(json.dumps(row))

            with patch('r2_pull.subprocess.run', side_effect=receiver) as run:
                self.assertEqual(pull.publish(*args), 'published')
                self.assertEqual(pull.publish(*args), 'already published')
                newer = dict(row, tag_name='v1.10.0' if stable else 'v1.4.0-release.gffffffffffff',
                             target_commitish='f'*40, id=124)
                latest.write_text(json.dumps(newer))
                self.assertEqual(pull.publish(*args), 'superseded')
                (folder / pull.SUMS).write_bytes(b'bad')
                with self.assertRaises(ValueError):
                    pull.publish(*args)
                run.assert_called_once()

    def test_receiver_success_without_index_is_not_acknowledged(self):
        self.pack(entries('stable'))
        meta, assets = pull.verify_bundle(self.bundle, 'stable', TAGS['stable'])
        with patch('r2_pull.subprocess.run'), self.assertRaises(FileNotFoundError):
            pull.publish('stable', self.bundle, meta, assets)

    @unittest.skipUnless(os.name == 'posix', 'Linux receiver uses flock')
    def test_real_ustar_producer_and_preview_receiver(self):
        import preview_release
        import r2_publish

        for channel, tag in TAGS.items():
            records = entries(channel)
            files = {Path(name).name: data for name, data in records[1:]}
            release = dict(json.loads(records[0][1]), assets=[
                dict(name=name, size=len(data), digest='sha256:' + sha(data)) for name, data in files.items()])

            def fake_download(*args):
                for name, data in files.items():
                    (Path(args[-1]) / name).write_bytes(data)

            with patch.dict(os.environ, GITHUB_REPOSITORY='example/test'), \
                    patch.object(r2_publish, 'published', return_value=(release, list(files)[:2])), \
                    patch.object(preview_release, 'lookup', return_value=release), \
                    patch.object(preview_release, 'gh', side_effect=fake_download):
                r2_publish.build(channel, tag, None, self.bundle)
            meta, assets = pull.verify_bundle(self.bundle, channel, tag)
            if channel == 'preview':
                with self.bundle.open('rb') as stream:
                    preview_release.receive(stream, pull.ROOTS[channel], pull.BASE + '/preview')
                self.assertEqual(pull.publish(channel, self.bundle, meta, assets), 'already published')


if __name__ == '__main__':
    unittest.main()
