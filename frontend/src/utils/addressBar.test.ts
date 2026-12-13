import { describe, expect, it } from 'vitest';
import type { StorageVolume } from '../types';
import { formatAddress, parseAddress } from './addressBar';

const drive: StorageVolume = {
  id: 'local', name: 'Data', category: 'local', driveLetter: 'D:', rootFolderId: 'local:/',
  fileSystem: 'NTFS', subtitle: '', mounted: true, totalBytes: 0, usedBytes: 0,
};
const share: StorageVolume = {
  ...drive, id: 'remote', category: 'nfs', driveLetter: 'X:', rootFolderId: 'remote:/',
  nfsConfig: {
    host: 'nas', exportPath: '/export/', protocol: 'NFSv3 (TCP)', port: 2049, uid: 0, gid: 0,
    authMode: 'AUTH_SYS', privilegedSourcePort: false, readOnly: false, directoryCache: true,
  },
};
const volumes = [drive, share];

describe('address bar', () => {
  it('never routes a drive by a saved NFS preference or unmounted placeholder', () => {
    const saved = { ...share, driveLetter: undefined, nfsConfig: { ...share.nfsConfig!, driveLetter: 'W:' } };
    expect(() => parseAddress('W:/docs', [saved])).toThrow();
    expect(() => parseAddress('X:/docs', [{ ...share, mounted: false }])).toThrow();
  });

  it('round trips quoted local paths, NFS paths with literal backslashes, and roots', () => {
    expect(parseAddress('"d:\\A B\\..\\文稿"', volumes)).toEqual({ volumeId: drive.id, path: '/文稿' });
    for (const [volume, path] of [[drive, '/'], [share, '/'], [share, '/A B\\c']] as const) {
      const address = { volumeId: volume.id, path };
      expect(parseAddress(formatAddress(address, volumes), volumes)).toEqual(address);
    }
    for (const path of ['NAS:/export/child', 'nfs://nas/export/child', 'remote:/child', 'X:\\child', '/child']) {
      expect(parseAddress(path, volumes, share)).toEqual({ volumeId: share.id, path: '/child' });
    }
  });

  it('preserves trailing NFS whitespace before export matching and path normalization', () => {
    const nested = {
      ...share, id: 'nested', driveLetter: 'Y:', nfsConfig: { ...share.nfsConfig!, exportPath: '/export/docs' },
    };
    const mounts = [...volumes, nested];
    const target = { volumeId: share.id, path: '/docs ' };
    expect(formatAddress(target, mounts)).toBe('nas:/export/docs ');
    for (const input of ['nas:/export/docs ', 'nfs://nas/export/docs ', 'remote:/docs ', 'X:\\docs ',
      '/docs ', '  "nas:/export/docs "  ']) {
      expect(parseAddress(input, mounts, share)).toEqual(target);
    }
    expect(parseAddress('nas:/export/docs', mounts)).toEqual({ volumeId: nested.id, path: '/' });
    const shadowed = { ...target, path: '/docs/name  \u3000' };
    const explicit = formatAddress(shadowed, mounts);
    expect(explicit).toBe('remote:/docs/name  \u3000');
    expect(parseAddress(explicit, mounts)).toEqual(shadowed);
  });

  it('still ignores padding outside local paths and keeps quoted content', () => {
    for (const input of ['  D:\\docs  ', '  local:/docs  ', '  /docs  ', '  "D:\\docs"  ']) {
      expect(parseAddress(input, volumes, drive)).toEqual({ volumeId: drive.id, path: '/docs' });
    }
    expect(parseAddress('  "D:\\docs "  ', volumes)).toEqual({ volumeId: drive.id, path: '/docs ' });
  });

  it('formats only round-trippable NFS paths using the host name', () => {
    const nested = { ...share, id: 'nested', nfsConfig: { ...share.nfsConfig!, exportPath: '/export/private' } };
    const mounts = [...volumes, nested];
    const outer = { volumeId: share.id, path: '/private/docs' };
    const inner = { volumeId: nested.id, path: '/docs' };
    const hostPath = 'nas:/export/private/docs';
    expect(formatAddress(outer, mounts)).toBe('remote:/private/docs');
    expect(formatAddress(inner, mounts)).toBe(hostPath);
    expect(parseAddress(hostPath, mounts)).toEqual(inner);
    expect(formatAddress(outer, [...volumes, { ...share, id: 'duplicate' }])).toBe('remote:/private/docs');
    expect(formatAddress({ ...outer, path: '/private-other' }, mounts)).toBe('nas:/export/private-other');
  });

  it('uses exact export boundaries and rejects ambiguous, unmounted or escaping destinations', () => {
    const nested = { ...share, id: 'nested', nfsConfig: { ...share.nfsConfig!, exportPath: '/export/private' } };
    expect(parseAddress('nas:/export/private/docs', [...volumes, nested]))
      .toEqual({ volumeId: 'nested', path: '/docs' });
    expect(() => parseAddress('nas:/export/private/../docs', [...volumes, nested])).toThrow();
    expect(() => parseAddress('nas:/export/private', [...volumes, { ...nested, mounted: false }])).toThrow();
    expect(() => parseAddress('nas:/export', [...volumes, { ...share, id: 'other' }])).toThrow();
    for (const input of ['', 'D:relative', 'D:\\..\\bad', 'D:\\bad:fork', 'Z:\\', 'nas:/exported',
      'other:/export', 'https://nas/export', '\\\\nas\\share', 'D:\\a\0b']) {
      expect(() => parseAddress(input, volumes)).toThrow();
    }
  });
});
