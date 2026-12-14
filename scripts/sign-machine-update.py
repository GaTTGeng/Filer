#!/usr/bin/env python3
"""Prepare detached Filer update authorization on a trusted, separate signing computer."""

import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tempfile

VERSION = re.compile(r'(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-pre\.g[0-9a-f]{6}|-release\.g[0-9a-f]{12})?')
MAX_PACKAGE = 1024 * 1024 * 1024


def create_signed_metadata(installer, version, sequence, days, private_key, output):
    match = VERSION.fullmatch(version)
    if (not match or len(version) > 80 or any(int(n) > 2147483647 for n in match.groups()[:3])
            or tuple(map(int, match.groups()[:3])) < (1, 4, 0)
            or not 0 < sequence <= 2**63 - 1 or not 1 <= days <= 30):
        raise ValueError('Invalid version, sequence, or validity period.')
    name = f'Filer-{version}-win-x64-setup.exe'
    if installer.name != name or installer.is_symlink() or output.exists() or output.is_symlink():
        raise ValueError('Use the exact installer filename and a new local output directory.')

    with installer.open('rb') as package:
        before = os.fstat(package.fileno())
        if not stat.S_ISREG(before.st_mode) or not 0 < before.st_size <= MAX_PACKAGE:
            raise ValueError('Installer must be a nonempty regular Windows release file.')
        digest = hashlib.file_digest(package, 'sha256').hexdigest()
        after = os.fstat(package.fileno())
        if (before.st_size, before.st_mtime_ns) != (after.st_size, after.st_mtime_ns):
            raise ValueError('Installer changed while hashing. Use an immutable local build artifact.')

    now = datetime.now(timezone.utc).replace(microsecond=0)
    as_utc = '%Y-%m-%dT%H:%M:%SZ'
    metadata = {
        'format': 'filer-machine-update-v1',
        'channel': 'preview' if match.group(4) else 'stable',
        'version': version,
        'sequence': sequence,
        'issued_at': now.strftime(as_utc),
        'expires_at': (now + timedelta(days=days)).strftime(as_utc),
        'installer': name,
        'size': before.st_size,
        'sha256': digest,
    }

    staging = Path(tempfile.mkdtemp(prefix='.filer-sign-', dir=output.parent))
    try:
        manifest = staging / 'machine-update.json'
        signature = staging / 'machine-update.sig'
        manifest.write_bytes((json.dumps(metadata, separators=(',', ':')) + '\n').encode('utf-8'))
        # Do not accept a passphrase in arguments or environment. OpenSSL prompts locally if necessary.
        subprocess.run(['openssl', 'dgst', '-sha256', '-sign', str(private_key),
                        '-sigopt', 'rsa_padding_mode:pss', '-sigopt', 'rsa_pss_saltlen:digest',
                        '-out', str(signature), str(manifest)], check=True)
        if not 384 <= signature.stat().st_size <= 1024:
            raise ValueError('Choose an RSA signing key between 3072 and 8192 bits.')
        staging.rename(output)
    finally:
        if staging.exists():
            shutil.rmtree(staging)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--installer', type=Path, required=True)
    parser.add_argument('--version', required=True)
    parser.add_argument('--sequence', type=int, required=True, help='Strictly increasing within this channel.')
    parser.add_argument('--days', type=int, default=7)
    parser.add_argument('--private-key', type=Path, required=True, help='Locally held RSA private key. Never upload it.')
    parser.add_argument('--output', type=Path, required=True, help='New local directory for the two public files.')
    args = parser.parse_args()
    try:
        create_signed_metadata(args.installer, args.version, args.sequence, args.days, args.private_key, args.output)
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, f'Signing failed: {error}\n')


if __name__ == '__main__':
    main()
