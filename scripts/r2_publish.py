"""Mirror an already published Filer Release to private R2 and notify Tencent."""

import argparse
import hashlib
import hmac
import http.client
import io
import json
import os
from pathlib import Path
import re
import ssl
import tarfile
import tempfile
import time

import preview_release as preview
import r2_machine as machine
from preview_release import require


VERSION = r"v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)"
MANIFEST = "SHA256SUMS.txt"


def published(channel, tag, commit):
    require(channel in ('stable', 'preview'), 'Invalid channel')
    is_preview = channel == 'preview'
    pattern = VERSION + (r'(?:-pre\.g[a-f0-9]{6}|-release\.g[a-f0-9]{12})' if is_preview else '')
    require(len(tag) <= 64 and re.fullmatch(pattern, tag), 'Invalid release tag for channel')
    repo = os.environ['GITHUB_REPOSITORY']
    release = json.loads(preview.gh('api', f'repos/{repo}/releases/tags/{tag}'))
    require(release['tag_name'] == tag and release['draft'] is False and
            release['prerelease'] is is_preview and type(release['id']) is int,
            'Not a published release in this channel')
    preview.order(release)
    if is_preview:
        require(preview.managed_preview(release) and
                (commit is None or release['target_commitish'] == commit), 'Wrong preview commit')
        # bundle() also checks the actual Git tag ref before downloading any assets.
    else:
        require(commit is None, 'Only previews take a commit argument')
    files = [f'Filer-{tag[1:]}-win-x64-{suffix}' for suffix in ('setup.exe', 'portable.zip')]
    require(sorted(a['name'] for a in release['assets']) == sorted([*files, MANIFEST]),
            'Missing or unexpected release assets')
    for asset in release['assets']:
        limit = 4096 if asset['name'] == MANIFEST else (1024 if is_preview else 512) * 1024**2
        require(asset['state'] == 'uploaded' and 0 < asset['size'] <= limit, 'Invalid release asset')
    return release, files


def add(archive, name, size, stream):
    # TarInfo defaults to epoch, uid/gid 0 and mode 0644, independent of the runner.
    entry = tarfile.TarInfo(name)
    entry.size = size
    archive.addfile(entry, stream)


def build(channel, tag, commit, path):
    release, files = published(channel, tag, commit)
    assets = {a['name']: a for a in release['assets']}
    with tarfile.open(path, 'w', format=tarfile.USTAR_FORMAT) as archive:
        if channel == 'preview':
            # Reuse the existing receiver protocol and checksum verification. Normalize
            # only tar headers, since the original bundle embeds local file timestamps.
            with tempfile.TemporaryFile() as tmp:
                preview.bundle(tag, release['target_commitish'], tmp)
                tmp.seek(0)
                with tarfile.open(fileobj=tmp, mode='r:') as source:
                    expected = ['meta.json', *files, MANIFEST]
                    require(source.getnames() == expected, 'Unexpected preview bundle')
                    for entry in source:
                        require(entry.isreg(), 'Invalid preview entry')
                        if entry.name == 'meta.json':
                            meta = {k: release[k] for k in ('tag_name', 'target_commitish', 'id', 'published_at')}
                            require(entry.size <= 4096 and json.load(source.extractfile(entry)) == meta,
                                    'Preview changed during download')
                        add(archive, entry.name, entry.size, source.extractfile(entry))
        else:
            meta = {k: release[k] for k in ('tag_name', 'name', 'body', 'draft', 'prerelease', 'published_at')}
            meta['name'] = meta['name'] or f'Filer {tag}'
            meta['body'] = meta['body'] or ''
            raw = json.dumps(meta, ensure_ascii=False, separators=(',', ':')).encode()
            require(len(raw) <= 1024**2, 'Oversized release metadata')
            add(archive, 'meta.json', len(raw), io.BytesIO(raw))
            with tempfile.TemporaryDirectory() as tmp:
                preview.gh('release', 'download', tag, '--repo', os.environ['GITHUB_REPOSITORY'], '--dir', tmp)
                folder = Path(tmp)
                require(all(p.is_file() and not p.is_symlink() and p.name in assets for p in folder.iterdir()),
                        'Unexpected download')
                preview.verify(folder, files)
                for name in [*files, MANIFEST]:
                    with (folder / name).open('rb') as stream:
                        add(archive, 'assets/' + name, (folder / name).stat().st_size, stream)
    with tarfile.open(path, 'r:') as archive:
        for name, asset in assets.items():
            entry = archive.getmember(('assets/' if channel == 'stable' else '') + name)
            require(entry.size == asset['size'], 'Published size mismatch')
            if asset.get('digest'):
                digest = hashlib.file_digest(archive.extractfile(entry), 'sha256').hexdigest()
                require(asset['digest'] == 'sha256:' + digest, 'GitHub asset digest mismatch')


def build_machine(channel, tag, path):
    raw = machine.canonical(dict(manifest=os.environ['FILER_MACHINE_MANIFEST'],
                                 signature=os.environ['FILER_MACHINE_SIGNATURE']))
    m = machine.verify(raw, channel, os.environ['FILER_MACHINE_PUBLIC_KEY_PEM'].encode('ascii'))
    require(tag == 'v' + m['version'], 'Authorization does not match release tag')
    release, _ = published(channel, tag, None)
    if channel == 'preview':
        ref = json.loads(preview.gh('api', f"repos/{os.environ['GITHUB_REPOSITORY']}/git/ref/tags/{tag}"))
        require(ref['object']['sha'] == release['target_commitish'], 'Wrong preview tag commit')
    installer = next(a for a in release['assets'] if a['name'] == m['installer'])
    require(installer['size'] == m['size'] and installer.get('digest') == 'sha256:' + m['sha256'],
            'Signed installer does not match the published GitHub asset')
    path.write_bytes(raw)


def client():
    import boto3
    from botocore.config import Config

    account = os.environ['R2_ACCOUNT_ID']
    require(re.fullmatch('[a-f0-9]{32}', account), 'Invalid R2 account ID')
    access, secret = os.environ['R2_ACCESS_KEY_ID'], os.environ['R2_SECRET_ACCESS_KEY']
    require(access and secret, 'Missing R2 credentials')
    return boto3.client('s3', endpoint_url=f'https://{account}.r2.cloudflarestorage.com',
                        region_name='auto', aws_access_key_id=access, aws_secret_access_key=secret,
                        config=Config(signature_version='s3v4', request_checksum_calculation='when_required',
                                      retries={'mode': 'standard', 'total_max_attempts': 5}))


def upload(s3, channel, tag, path, *, signed=False):
    with path.open('rb') as stream:
        digest = hashlib.file_digest(stream, 'sha256').hexdigest()
    size = path.stat().st_size
    bucket = 'filer-' + channel
    key = f'machine/{tag}/{digest}.json' if signed else f'bundles/{tag}/{digest}.tar'
    s3.upload_file(str(path), bucket, key)
    require(s3.head_object(Bucket=bucket, Key=key)['ContentLength'] == size, 'R2 size mismatch')
    event = dict(channel=channel, tag=tag, sha256=digest, size=size)
    if signed:
        event['kind'] = 'machine'
    return event


def notify(event, context, secret):
    for attempt in range(4):
        body = json.dumps(dict(event, timestamp=int(time.time())), separators=(',', ':')).encode()
        signature = hmac.new(secret, body, hashlib.sha256).hexdigest()
        conn = http.client.HTTPSConnection('124.222.25.118', 8443, context=context, timeout=20)
        try:
            conn.request('POST', '/filer/updates/notify', body,
                         {'Content-Type': 'application/json', 'X-Filer-Signature': signature})
            status = conn.getresponse().status
            if status == 202:
                return
            raise OSError(f'Mirror notification returned HTTP {status}, expected 202')
        except (OSError, http.client.HTTPException):
            if attempt == 3:
                raise
        finally:
            conn.close()
        time.sleep(2 ** attempt)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('channel', choices=('stable', 'preview'))
    parser.add_argument('tag')
    parser.add_argument('commit', nargs='?')
    parser.add_argument('--upload-only', action='store_true', help='Stage without notifying Tencent')
    parser.add_argument('--machine', action='store_true', help='Promote public signed metadata only')
    args = parser.parse_args()
    if args.machine and args.commit:
        parser.error('Machine promotion uses the exact signed version, not a commit argument')
    if not args.upload_only:
        secret = os.environ['R2_NOTIFY_KEY'].encode()
        require(secret, 'Missing notification secret')
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.load_verify_locations(cadata=os.environ['MIRROR_CA_PEM'])
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / 'bundle.tar'
        if args.machine:
            build_machine(args.channel, args.tag, path)
        else:
            build(args.channel, args.tag, args.commit, path)
        event = upload(client(), args.channel, args.tag, path, signed=args.machine)
    if not args.upload_only:
        notify(event, context, secret)
    print(json.dumps(dict(event, timestamp=int(time.time())), separators=(',', ':')))


if __name__ == '__main__':
    main()
