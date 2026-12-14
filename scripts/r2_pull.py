#!/usr/bin/env python3
"""Pull one authenticated release event from R2 and feed the existing mirror receiver."""

import argparse
from contextlib import closing
from datetime import datetime
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
import time


MIB = 1024**2
ROOTS = {'stable': Path('/srv/filer-updates'), 'preview': Path('/srv/filer-preview/preview')}
RECEIVERS = {'stable': '/usr/local/bin/filer-mirror-receive.py', 'preview': '/opt/filer-preview/receive'}
BASE = 'https://124.222.25.118:8443/filer/updates'
VERSION = r'v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)'
SUMS = 'SHA256SUMS.txt'
MACHINE_KEY = Path('/opt/filer-r2/machine-update-public.pem')
MAX_MACHINE_BYTES = 32 * 1024


def require(ok, message):
    if not ok:
        raise ValueError(message)


def check_tag(channel, tag):
    pattern = VERSION + (r'(?:-pre\.g[a-f0-9]{6}|-release\.g[a-f0-9]{12})' if channel == 'preview' else '')
    require(channel in ROOTS and len(tag) <= 64 and re.fullmatch(pattern, tag), 'Invalid release channel or tag')


def order(channel, meta):
    tag = meta['tag_name']
    check_tag(channel, tag)
    require(meta.get('draft', False) is False, 'Draft release')
    stamp = datetime.fromisoformat(meta['published_at'])
    require(stamp.tzinfo is not None, 'Missing publication timezone')
    if channel == 'stable':
        require(meta['prerelease'] is False and meta['draft'] is False, 'Invalid stable release')
        return tuple(map(int, tag[1:].split('.')))
    sha = meta['target_commitish']
    require(meta.get('prerelease', True) is True and re.fullmatch('[0-9a-f]{40}', sha)
            and tag.endswith(('-pre.g' + sha[:6], '-release.g' + sha[:12])),
            'Wrong preview commit')
    require(type(meta['id']) is int and meta['id'] > 0, 'Invalid release ID')
    return stamp, meta['id']


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def download(client, channel, tag, sha256, size, part, stream_errors=(), *, signed=False):
    """Botocore retries requests. Resume interrupted response bodies from the last written byte."""
    for attempt in range(5):
        start = part.stat().st_size if part.exists() else 0
        if start >= size:
            break
        key = f'machine/{tag}/{sha256}.json' if signed else f'bundles/{tag}/{sha256}.tar'
        reply = client.get_object(Bucket='filer-' + channel, Key=key,
                                  Range=f'bytes={start}-')
        with closing(reply['Body']) as body:
            require(reply['ContentRange'] == f'bytes {start}-{size-1}/{size}' and
                    reply['ContentLength'] == size - start, 'Unexpected R2 byte range')
            with part.open('ab') as out:
                while True:
                    try:
                        block = body.read(MIB)
                    except (OSError, *stream_errors):
                        if attempt == 4:
                            raise
                        break
                    if not block:
                        break
                    require(out.tell() + len(block) <= size, 'Oversized response')
                    out.write(block)
        if part.stat().st_size == size:
            break
        if attempt < 4:
            time.sleep(2**attempt)
    if part.stat().st_size < size:
        raise EOFError('Incomplete download; retaining partial data')
    if part.stat().st_size != size or digest(part) != sha256:
        part.unlink()
        raise ValueError('Bundle size or SHA-256 mismatch')


def verify_bundle(path, channel, tag):
    # The producer writes uncompressed USTAR. Read bounded headers directly so extension
    # records cannot rewrite names/sizes or cause tarfile to allocate unbounded PAX data.
    stable = channel == 'stable'
    prefix = 'assets/' if stable else ''
    files = [f'Filer-{tag[1:]}-win-x64-{kind}' for kind in ('setup.exe', 'portable.zip')]
    limits = {'meta.json': MIB if stable else 4096, prefix + SUMS: 4096,
              **{prefix + name: (512 if stable else 1024) * MIB for name in files}}
    assets = {}
    with path.open('rb') as stream:
        for index in range(4):
            header = tarfile.TarInfo.frombuf(stream.read(512), 'utf-8', 'strict')
            name = header.name
            require(header.type == tarfile.REGTYPE and name in limits and not header.linkname,
                    'Unexpected, duplicate or non-regular tar member')
            require(index or name == 'meta.json', 'Expected metadata first')
            require(0 < header.size <= limits.pop(name), 'Invalid member size')
            remaining = header.size
            if name == 'meta.json':
                meta = json.loads(stream.read(remaining).decode('utf-8'))
                require(meta['tag_name'] == tag, 'Wrong release tag')
                order(channel, meta)
                if stable:
                    require(all(isinstance(meta.get(k) or '', str) for k in ('name', 'body')), 'Invalid release text')
            else:
                hasher = hashlib.sha256()
                if name == prefix + SUMS:
                    sums = stream.read(remaining)
                    hasher.update(sums)
                    remaining = 0
                while remaining:
                    chunk = stream.read(min(remaining, MIB))
                    require(chunk, 'Truncated member')
                    hasher.update(chunk)
                    remaining -= len(chunk)
                assets[name.removeprefix(prefix)] = (header.size, hasher.hexdigest())
            stream.seek(-header.size % 512, os.SEEK_CUR)
        # The two zero blocks may straddle a 10 KiB record boundary.
        tail = stream.read(tarfile.RECORDSIZE + 513)
        require(1024 <= len(tail) <= tarfile.RECORDSIZE + 512 and len(tail) % 512 == 0 and not any(tail),
                'Invalid tar terminator')
    expected = sorted(f'{assets[name][1]}  {name}' for name in files)
    require(sorted(sums.decode('ascii').splitlines()) == expected, 'Invalid checksum manifest')
    return meta, assets


def publish(channel, bundle, meta, assets):
    tag = meta['tag_name']
    stable = channel == 'stable'
    releases = ROOTS[channel] / 'releases'
    target = releases / 'download' / tag
    tag_index = releases / 'tags' / (tag + '.json' if stable else tag)
    latest = releases / ('latest.json' if stable else 'latest')
    base = BASE if stable else BASE + '/preview'
    expected = {name: (size, f'{base}/releases/download/{tag}/{name}') for name, (size, _) in assets.items()}

    def check_assets():
        require(not target.is_symlink() and {p.name for p in target.iterdir()} == assets.keys(), 'Conflicting assets')
        for name, (size, sha) in assets.items():
            path = target / name
            require(not path.is_symlink() and path.is_file() and path.stat().st_size == size and digest(path) == sha,
                    'Conflicting immutable release bytes')

    def check_index(row):
        require(row['tag_name'] == tag and row['published_at'] == meta['published_at'] and
                row['prerelease'] is (not stable) and row['draft'] is False and
                order(channel, row) == order(channel, meta), 'Conflicting release metadata')
        if stable:
            require(row['name'] == (meta.get('name') or f'Filer {tag}') and row['body'] == (meta.get('body') or ''),
                    'Conflicting stable release notes')
        else:
            require(row['target_commitish'] == meta['target_commitish'], 'Conflicting preview SHA')
        require(len(row['assets']) == len(expected) and
                {a['name']: (a['size'], a['browser_download_url']) for a in row['assets']} == expected,
                'Wrong mirror index assets')

    if target.exists() or target.is_symlink():
        check_assets()
    if stable:
        meta_file = ROOTS[channel] / 'meta' / (tag + '.json')
        if meta_file.exists():
            require(json.loads(meta_file.read_bytes()) == meta, 'Conflicting stable metadata')
    if tag_index.exists():
        check_index(json.loads(tag_index.read_bytes()))
        require(target.exists(), 'Indexed assets missing')
    if latest.exists():
        current = json.loads(latest.read_bytes())
        if current['tag_name'] == tag:
            check_index(current)
            require(tag_index.exists(), 'Missing published tag index')
            return 'already published'
        if order(channel, current) > order(channel, meta):
            return 'superseded'
        require(order(channel, current) < order(channel, meta), 'Ambiguous publication order')
    # Receiver inherits neither AWS credentials nor the event delivery secret.
    env = {'PATH': '/usr/bin:/bin', 'LANG': 'C.UTF-8'}
    if not stable:
        env['SSH_ORIGINAL_COMMAND'] = 'receive-preview'
    with bundle.open('rb') as stream:
        subprocess.run([RECEIVERS[channel]], stdin=stream, env=env, check=True, umask=0o022)
    check_assets()
    check_index(json.loads(tag_index.read_bytes()))
    check_index(json.loads(latest.read_bytes()))
    return 'published'


def promote_machine(channel, tag, raw):
    # The systemd entry point runs under Python -I. Load only this root-installed
    # sibling, never a module supplied by the working directory or the download.
    spec = importlib.util.spec_from_file_location('r2_machine', Path(__file__).with_name('r2_machine.py'))
    machine = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(machine)
    require(not MACHINE_KEY.is_symlink() and MACHINE_KEY.stat().st_size <= 4096, 'Invalid provisioned key')
    public_key = MACHINE_KEY.read_bytes()
    m = machine.verify(raw, channel, public_key)
    require('v' + m['version'] == tag, 'Wrong machine release tag')
    root = ROOTS[channel]
    destination = root / 'machine'
    latest = destination / 'latest.json'
    require(not destination.is_symlink() and not latest.is_symlink(), 'Unexpected machine feed symlink')
    if latest.exists():
        require(latest.is_file() and latest.stat().st_size <= MAX_MACHINE_BYTES, 'Invalid machine feed')
        old = latest.read_bytes()
        previous = machine.verify(old, channel, public_key, previous=True)
        if old == raw:
            return 'already published'
        if m['sequence'] < previous['sequence']:
            return 'superseded'
        require(m['sequence'] > previous['sequence'], 'Conflicting machine sequence')
        require(machine.version_base(m['version']) >= machine.version_base(previous['version']),
                'Machine version rollback')
        if m['version'] == previous['version']:
            require(m['sha256'] == previous['sha256'] and m['size'] == previous['size'],
                    'Conflicting immutable machine installer')

    # An ordinary release event can still be in flight. Missing indexes/bytes are
    # retryable (FileNotFoundError); a newer published release wins over a late event.
    releases = root / 'releases'
    stable = channel == 'stable'
    tag_file = releases / 'tags' / (tag + '.json' if stable else tag)
    current_file = releases / ('latest.json' if stable else 'latest')
    record = json.loads(tag_file.read_bytes())
    current = json.loads(current_file.read_bytes())
    require(record['tag_name'] == tag, 'Incorrect mirrored tag')
    if current['tag_name'] != tag:
        if order(channel, current) > order(channel, record):
            return 'superseded'
        raise FileNotFoundError('Ordinary mirror publication is not yet current')
    require(order(channel, current) == order(channel, record), 'Inconsistent mirror release order')
    directory = releases / 'download' / tag
    installer = directory / m['installer']
    require(not directory.is_symlink() and not installer.is_symlink(), 'Unexpected installer symlink')
    require(installer.stat().st_size == m['size'] and installer.is_file() and digest(installer) == m['sha256'],
            'Mirrored installer does not match authorization')
    # Do not expose partial or detached halves. The per-channel flock in main
    # serializes index changes for both kinds of R2 event.
    if not destination.exists():
        destination.mkdir()
        destination.chmod(0o755)
    fd, tmp = tempfile.mkstemp(prefix='.authorization-', dir=destination)
    try:
        with os.fdopen(fd, 'wb') as out:
            out.write(raw)
            out.flush()
            os.fchmod(out.fileno(), 0o644)
            os.fsync(out.fileno())
        require(json.loads(current_file.read_bytes())['tag_name'] == tag, 'Mirror advanced during publication')
        os.replace(tmp, latest)
        dir_fd = os.open(destination, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(dir_fd)
        finally:
            os.close(dir_fd)
    finally:
        Path(tmp).unlink(missing_ok=True)
    return 'published'


def load_r2_credentials():
    creds = {k: os.environ.get(k, '') for k in ('R2_ACCOUNT_ID', 'AWS_ACCESS_KEY_ID', 'AWS_SECRET_ACCESS_KEY')}
    if not all(creds.values()) and (cred_dir := os.environ.get('CREDENTIALS_DIRECTORY')):
        cred_file = Path(cred_dir) / 'r2'
        if cred_file.is_file():
            for raw in cred_file.read_text(encoding='utf-8').splitlines():
                line = raw.strip()
                if line and not line.startswith('#') and '=' in line:
                    k, v = line.split('=', 1)
                    if k in creds and not creds[k]:
                        creds[k] = v.strip()
    account, access, secret = creds['R2_ACCOUNT_ID'], creds['AWS_ACCESS_KEY_ID'], creds['AWS_SECRET_ACCESS_KEY']
    require(re.fullmatch('[a-f0-9]{32}', account) and access and secret, 'Invalid or missing R2 credentials')
    return account, access, secret


def make_client():
    import boto3
    from botocore.config import Config

    account, access, secret = load_r2_credentials()
    return boto3.client('s3', region_name='auto', endpoint_url=f'https://{account}.r2.cloudflarestorage.com',
                        aws_access_key_id=access, aws_secret_access_key=secret,
                        config=Config(signature_version='s3v4', s3={'addressing_style': 'path'},
                                      retries={'mode': 'standard', 'total_max_attempts': 5}))


def stream_error_types():
    from botocore.exceptions import IncompleteReadError, ReadTimeoutError, ResponseStreamingError

    return (IncompleteReadError, ReadTimeoutError, ResponseStreamingError)


def pull_one(client, state, channel, tag, sha256, size, stream_errors=(), *, signed=False):
    check_tag(channel, tag)
    require(re.fullmatch('[a-f0-9]{64}', sha256) and 0 < size <= 3 * 1024**3, 'Invalid digest or size')
    if signed:
        require(size <= MAX_MACHINE_BYTES, 'Oversized machine envelope')
    part = state / f'{channel}-{"machine-" if signed else ""}{sha256}.part'
    try:
        download(client, channel, tag, sha256, size, part, stream_errors, signed=signed)
    except ValueError:
        part.unlink(missing_ok=True)
        raise
    try:
        if signed:
            return promote_machine(channel, tag, part.read_bytes())
        meta, assets = verify_bundle(part, channel, tag)
        return publish(channel, part, meta, assets)
    finally:
        part.unlink(missing_ok=True)


def save_handled(path, handled):
    if len(handled) > 64:
        keep = sorted(handled.items(), key=lambda kv: kv[1].get('updated', 0))[-64:]
        handled = dict(keep)
    fd, tmp = tempfile.mkstemp(prefix='.handled.', dir=path.parent)
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as out:
            json.dump(handled, out, separators=(',', ':'))
            out.flush()
            os.fsync(out.fileno())
            if hasattr(os, 'fchmod'):
                os.fchmod(out.fileno(), 0o600)
        os.replace(tmp, path)
    finally:
        Path(tmp).unlink(missing_ok=True)


def drain(channel, queue_dir, state, client_factory=make_client, errors_factory=stream_error_types):
    require(channel in ROOTS, 'Invalid channel')
    handled_path = state / 'handled.json'
    handled = json.loads(handled_path.read_text(encoding='utf-8')) if handled_path.is_file() else {}
    pending = []
    for entry in sorted(queue_dir.glob('*.json')):
        if entry.is_symlink() or not entry.is_file() or entry.stat().st_size > 4096:
            continue
        try:
            event = json.loads(entry.read_text(encoding='utf-8'))
            if (not isinstance(event, dict) or event.get('channel') != channel or
                    type(event.get('size')) is not int or type(event.get('timestamp')) is not int):
                continue
            signed = event.get('kind') == 'machine'
            fields = {'channel', 'tag', 'timestamp', 'size', 'sha256'}
            if event.keys() != (fields | {'kind'} if signed else fields):
                continue
            tag, sha256, size = event['tag'], event['sha256'], event['size']
            if signed and size > MAX_MACHINE_BYTES:
                continue
            check_tag(channel, tag)
            require(re.fullmatch('[a-f0-9]{64}', sha256) and 0 < size <= 3 * 1024**3, 'Invalid event')
        except (OSError, ValueError, KeyError, TypeError):
            continue
        key = ('machine:' if signed else '') + f'{tag}:{sha256}'
        prev = handled.get(key)
        if prev and (prev.get('status') in ('published', 'already published', 'superseded', 'rejected')
                     or prev.get('attempts', 0) >= 8):
            continue
        pending.append((event['timestamp'], entry.name, key, tag, sha256, size, signed))
    if not pending:
        return 0
    pending.sort()
    client = client_factory()
    stream_errors = errors_factory()
    failed = False
    for _, _, key, tag, sha256, size, signed in pending:
        label = f'{channel} {"machine " if signed else ""}{tag}'
        attempts = handled.get(key, {}).get('attempts', 0) + 1
        try:
            result = pull_one(client, state, channel, tag, sha256, size, stream_errors, signed=signed)
            handled[key] = {'status': result, 'attempts': attempts, 'updated': int(time.time())}
            save_handled(handled_path, handled)
            print(f'{label}: {result}')
        except ValueError as err:
            handled[key] = {'status': 'rejected', 'attempts': attempts, 'updated': int(time.time())}
            save_handled(handled_path, handled)
            print(f'{label}: rejected ({err})')
            failed = True
        except Exception as err:
            handled[key] = {'status': 'retry', 'attempts': attempts, 'updated': int(time.time())}
            save_handled(handled_path, handled)
            print(f'{label}: transient failure #{attempts} ({type(err).__name__}: {err})')
            failed = True
    return 1 if failed else 0


def main():
    import fcntl

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('channel', choices=ROOTS)
    parser.add_argument('tag', nargs='?')
    parser.add_argument('sha256', nargs='?')
    parser.add_argument('size', nargs='?', type=int)
    parser.add_argument('--drain', type=Path, help='Drain validated event files from a channel queue directory')
    args = parser.parse_args()
    state = Path(os.environ['STATE_DIRECTORY'])
    os.umask(0o077)
    with (state / f'{args.channel}.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if args.drain:
            if args.tag or args.sha256 or args.size is not None:
                parser.error('--drain does not take tag/sha256/size')
            raise SystemExit(drain(args.channel, args.drain, state))
        if not (args.tag and args.sha256 and args.size is not None):
            parser.error('tag, sha256, and size are required unless --drain is given')
        result = pull_one(make_client(), state, args.channel, args.tag, args.sha256, args.size, stream_error_types())
        print(f'{args.channel} {args.tag}: {result}')


if __name__ == '__main__':
    main()
