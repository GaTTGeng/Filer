"""Filer machine authorization: only public data, verified against a provisioned RSA key."""

import base64
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import re
import subprocess
import tempfile


MAX_ENVELOPE = 32 * 1024
FIELDS = ('format', 'channel', 'version', 'sequence', 'issued_at', 'expires_at', 'installer', 'size', 'sha256')
UTC = '%Y-%m-%dT%H:%M:%SZ'


def require(ok, message):
    if not ok:
        raise ValueError(message)


def canonical(data):
    return (json.dumps(data, separators=(',', ':')) + '\n').encode('ascii')


def parse(raw, fields):
    try:
        result = json.loads(raw.decode('ascii'))
    except RecursionError as exc:
        raise ValueError('Excessive JSON depth') from exc
    require(type(result) is dict and tuple(result) == fields and raw == canonical(result),
            'Unexpected, duplicate or noncanonical fields')
    return result


def decode(value):
    require(type(value) is str, 'Expected Base64')
    raw = base64.b64decode(value, validate=True)
    require(base64.b64encode(raw).decode('ascii') == value, 'Noncanonical Base64')
    return raw


def check_signature(manifest, signature, public_key):
    # OpenSSL reads no private material. Reject mixed keys and PEM appended to the trust anchor.
    require(len(public_key) <= 4096 and re.fullmatch(
        rb'-----BEGIN PUBLIC KEY-----\r?\n[A-Za-z0-9+/=\r\n]+-----END PUBLIC KEY-----\r?\n?', public_key),
        'Expected one provisioned public key')
    with tempfile.TemporaryDirectory() as tmp:
        key = Path(tmp) / 'public.pem'
        sig = Path(tmp) / 'signature'
        key.write_bytes(public_key)
        sig.write_bytes(signature)
        descriptor = subprocess.run(
            ['openssl', 'rsa', '-pubin', '-in', str(key), '-noout', '-text'],
            capture_output=True, timeout=10)
        bits = re.match(rb'Public-Key: \(([0-9]+) bit\)', descriptor.stdout)
        require(descriptor.returncode == 0 and bits and 3072 <= int(bits[1]) <= 8192
                and int(bits[1]) == len(signature) * 8, 'Unsupported RSA key or signature length')
        result = subprocess.run(
            ['openssl', 'dgst', '-sha256', '-verify', str(key), '-signature', str(sig),
             '-sigopt', 'rsa_padding_mode:pss', '-sigopt', 'rsa_pss_saltlen:digest',
             '-sigopt', 'rsa_mgf1_md:sha256'], input=manifest, capture_output=True, timeout=10)
        require(result.returncode == 0, 'Invalid machine release signature')


def version_base(version):
    return tuple(map(int, version.partition('-')[0].split('.')))


def verify(raw, channel, public_key, *, previous=False, now=None):
    """An expired, still-authentic previous envelope remains the sequence high-water mark."""
    require(0 < len(raw) <= MAX_ENVELOPE, 'Invalid machine envelope size')
    envelope = parse(raw, ('manifest', 'signature'))
    manifest = decode(envelope['manifest'])
    signature = decode(envelope['signature'])
    require(0 < len(manifest) <= 16 * 1024 and 384 <= len(signature) <= 1024, 'Invalid signed data size')
    check_signature(manifest, signature, public_key)
    m = parse(manifest, FIELDS)
    require(m['format'] == 'filer-machine-update-v1' and channel in ('stable', 'preview')
            and m['channel'] == channel, 'Wrong machine channel or format')
    v = m['version']
    version = r'(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)'
    require(type(v) is str and len(v) < 64 and
            re.fullmatch(version + (r'(?:-pre\.g[a-f0-9]{6}|-release\.g[a-f0-9]{12})' if channel == 'preview' else ''), v)
            and max(version_base(v)) <= 2147483647 and version_base(v) >= (1, 4, 0),
            'Invalid machine release version')
    require(type(m['sequence']) is int and 0 < m['sequence'] < 2**63
            and type(m['size']) is int and 0 < m['size'] <= 1024**3
            and m['installer'] == f'Filer-{v}-win-x64-setup.exe'
            and type(m['sha256']) is str and re.fullmatch(r'[a-f0-9]{64}', m['sha256']),
            'Invalid sequence or installer metadata')
    require(all(type(m[k]) is str and re.fullmatch(r'\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ', m[k], re.ASCII)
                for k in ('issued_at', 'expires_at')), 'Invalid signed timestamp')
    issued, expires = (datetime.strptime(m[k], UTC).replace(tzinfo=timezone.utc)
                       for k in ('issued_at', 'expires_at'))
    now = now or datetime.now(timezone.utc)
    require(issued <= now + timedelta(minutes=10) and issued < expires
            and expires - issued <= timedelta(days=30) and (previous or expires > now),
            'Expired or invalid machine authorization')
    return m
