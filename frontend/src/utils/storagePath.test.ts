import { describe, expect, it } from 'vitest';
import {
  STORAGE_ROOT_PATH,
  combinePosixStoragePath,
  combineStoragePath,
  createStorageAddress,
  getParentStoragePath,
  getStorageFileName,
  getStoragePathSegments,
  isPosixVolume,
  isRootStoragePath,
  normalizeStoragePath,
  parseStorageNodeId,
  storageAddressesEqual,
  syncVolumeCategories,
  toStorageNodeId,
  validateVolumeId,
} from './storagePath';
import {
  formatBytes,
  formatCapacity,
  formatPosixMode,
  formatPosixOctal,
  getVolumeCategoryLabel,
} from './format';

describe('storagePath utilities', () => {
  it('validates volume IDs and rejects invalid characters', () => {
    expect(validateVolumeId(' vol-local-c ')).toBe('vol-local-c');
    expect(() => validateVolumeId('')).toThrow();
    expect(() => validateVolumeId('   ')).toThrow();
    expect(() => validateVolumeId('vol/bad')).toThrow();
    expect(() => validateVolumeId('vol\\bad')).toThrow();
    expect(() => validateVolumeId('vol:bad')).toThrow();
    expect(() => validateVolumeId('vol\0bad')).toThrow();
  });

  it('normalizes local paths with backslashes, dot segments, and redundant slashes', () => {
    expect(normalizeStoragePath(null)).toBe(STORAGE_ROOT_PATH);
    expect(normalizeStoragePath('')).toBe(STORAGE_ROOT_PATH);
    expect(normalizeStoragePath('/')).toBe(STORAGE_ROOT_PATH);
    expect(normalizeStoragePath('\\Users\\Demo\\..\\Docs//notes.txt')).toBe('/Users/Docs/notes.txt');
    expect(normalizeStoragePath('/a/./b/c/')).toBe('/a/b/c');
    expect(isRootStoragePath('/')).toBe(true);
    expect(isRootStoragePath('/docs')).toBe(false);
  });

  it('preserves backslashes on POSIX/NFS paths and rejects traversal above root or null bytes', () => {
    expect(normalizeStoragePath('/exports/a\\b/file.txt', true)).toBe('/exports/a\\b/file.txt');
    expect(() => normalizeStoragePath('/a/../../escape')).toThrow(/traverse above/i);
    expect(() => normalizeStoragePath('/bad\0path')).toThrow(/null/i);
  });

  it('extracts segments, parent paths, file names, and combines paths safely', () => {
    expect(getStoragePathSegments('/a/b/c')).toEqual(['a', 'b', 'c']);
    expect(getStoragePathSegments('/')).toEqual([]);
    expect(getParentStoragePath('/')).toBeNull();
    expect(getParentStoragePath('/docs')).toBe('/');
    expect(getParentStoragePath('/docs/specs/v1.md')).toBe('/docs/specs');
    expect(getStorageFileName('/')).toBe('');
    expect(getStorageFileName('/docs/specs/v1.md')).toBe('v1.md');

    expect(combineStoragePath('/docs', 'sub\\child', 'file.txt')).toBe('/docs/sub/child/file.txt');
    expect(combinePosixStoragePath('/exports', 'a\\b', 'file.txt')).toBe('/exports/a\\b/file.txt');
  });

  it('formats and parses storage node IDs and tracks volume categories', () => {
    syncVolumeCategories([
      { id: 'vol-local-c', category: 'local' },
      { id: 'custom-nas-1', category: 'nfs' },
    ]);

    expect(isPosixVolume('vol-local-c')).toBe(false);
    expect(isPosixVolume('custom-nas-1')).toBe(true);
    expect(isPosixVolume('vol-nfs-unseen')).toBe(true);

    const addr = createStorageAddress('vol-local-c', '\\Projects\\Filer');
    expect(addr).toEqual({ volumeId: 'vol-local-c', path: '/Projects/Filer' });
    expect(toStorageNodeId(addr)).toBe('vol-local-c:/Projects/Filer');
    expect(parseStorageNodeId('vol-local-c:/Projects/Filer')).toEqual(addr);
    expect(parseStorageNodeId('invalid-node-id')).toBeNull();
    expect(parseStorageNodeId('vol-local-c:/../../escape')).toBeNull();

    expect(
      storageAddressesEqual(
        { volumeId: 'vol-local-c', path: '\\Projects\\Filer\\' },
        { volumeId: 'vol-local-c', path: '/Projects/Filer' }
      )
    ).toBe(true);
    expect(
      storageAddressesEqual(
        { volumeId: 'vol-local-c', path: '/a' },
        { volumeId: 'vol-local-d', path: '/a' }
      )
    ).toBe(false);
  });
});

describe('format utilities', () => {
  it.each([
    [0o4755, false, '-rwsr-xr-x', '4755'],
    [0o4644, false, '-rwSr--r--', '4644'],
    [0o2750, true, 'drwxr-s---', '2750'],
    [0o2640, true, 'drw-r-S---', '2640'],
    [0o1777, true, 'drwxrwxrwt', '1777'],
    [0o1666, true, 'drw-rw-rwT', '1666'],
    [0o7777, false, '-rwsrwsrwt', '7777'],
    [0, false, '----------', '0000'],
  ] as const)('formats all twelve POSIX bits of %i', (mode, folder, symbolic, octal) => {
    expect(formatPosixMode(mode, folder)).toBe(symbolic);
    expect(formatPosixOctal(mode)).toBe(octal);
  });

  it('formats byte sizes, capacities, POSIX modes, and volume labels', () => {
    expect(formatBytes(0)).toBe('--');
    expect(formatBytes(512)).toBe('512 B');
    expect(formatBytes(1536)).toBe('1.5 KB');
    expect(formatBytes(1024 * 1024 * 250)).toBe('250 MB');

    expect(formatCapacity(500 * 1024 ** 3)).toBe('500.0 GB');
    expect(formatCapacity(2 * 1024 ** 4)).toBe('2.00 TB');

    expect(formatPosixMode(undefined)).toBe('权限未知');
    expect(formatPosixMode(0o755, true, false)).toBe('drwxr-xr-x');
    expect(formatPosixMode(0o640, false, false)).toBe('-rw-r-----');
    expect(formatPosixMode(0o777, false, true)).toBe('lrwxrwxrwx');
    expect(formatPosixOctal(0o644)).toBe('0644');
    expect(formatPosixOctal(undefined)).toBe('----');

    expect(getVolumeCategoryLabel(undefined)).toBe('本地磁盘');
    expect(
      getVolumeCategoryLabel({
        id: 'vol-nfs-1',
        name: 'NAS',
        subtitle: '',
        category: 'nfs',
        rootFolderId: 'vol-nfs-1:/',
        mounted: true,
        readOnly: false,
        usedBytes: 0,
        totalBytes: 0,
        fileSystem: 'NFSv3',
        nfsConfig: {
          host: '10.0.0.1',
          port: 2049,
          exportPath: '/export',
          protocol: 'NFSv3 (TCP)',
          uid: 1000,
          gid: 1000,
          privilegedSourcePort: false,
          directoryCache: true,
          readOnly: false,
          authMode: 'AUTH_SYS',
        },
      })
    ).toBe('NFSv3 (TCP)');
  });
});
