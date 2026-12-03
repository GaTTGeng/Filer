import { StorageAddress } from '../types';

export const STORAGE_ROOT_PATH = '/';

export function validateVolumeId(volumeId: string): string {
  const trimmed = volumeId.trim();
  if (!trimmed) {
    throw new Error('Volume ID must not be empty.');
  }
  if (
    trimmed.includes('\0') ||
    trimmed.includes('/') ||
    trimmed.includes('\\') ||
    trimmed.includes(':')
  ) {
    throw new Error(`Volume ID '${volumeId}' contains invalid characters.`);
  }
  return trimmed;
}

export function normalizeStoragePath(
  path?: string | null,
  preserveBackslashes = false
): string {
  if (!path) {
    return STORAGE_ROOT_PATH;
  }

  if (path.includes('\0')) {
    throw new Error('Path must not contain null characters.');
  }

  const unified = preserveBackslashes ? path : path.replace(/\\/g, '/');
  if (!unified || unified === STORAGE_ROOT_PATH) {
    return STORAGE_ROOT_PATH;
  }

  const rawSegments = unified.split('/').filter((segment) => segment.length > 0);
  const resolved: string[] = [];

  for (const segment of rawSegments) {
    if (segment === '.') {
      continue;
    }
    if (segment === '..') {
      if (resolved.length === 0) {
        throw new Error(`Path '${path}' attempts to traverse above the volume root.`);
      }
      resolved.pop();
      continue;
    }
    resolved.push(segment);
  }

  return resolved.length === 0 ? STORAGE_ROOT_PATH : `/${resolved.join('/')}`;
}

export function isRootStoragePath(path?: string | null): boolean {
  return normalizeStoragePath(path) === STORAGE_ROOT_PATH;
}

export function getStoragePathSegments(
  path?: string | null,
  preserveBackslashes = false
): string[] {
  const normalized = normalizeStoragePath(path, preserveBackslashes);
  return normalized === STORAGE_ROOT_PATH ? [] : normalized.slice(1).split('/');
}

export function getParentStoragePath(
  path?: string | null,
  preserveBackslashes = false
): string | null {
  const normalized = normalizeStoragePath(path, preserveBackslashes);
  if (normalized === STORAGE_ROOT_PATH) {
    return null;
  }
  const lastSlash = normalized.lastIndexOf('/');
  return lastSlash <= 0 ? STORAGE_ROOT_PATH : normalized.slice(0, lastSlash);
}

export function getStorageFileName(
  path?: string | null,
  preserveBackslashes = false
): string {
  const normalized = normalizeStoragePath(path, preserveBackslashes);
  if (normalized === STORAGE_ROOT_PATH) {
    return '';
  }
  const lastSlash = normalized.lastIndexOf('/');
  return lastSlash < 0 ? normalized : normalized.slice(lastSlash + 1);
}

export function combineStoragePath(basePath: string | null | undefined, ...segments: string[]): string {
  let current = normalizeStoragePath(basePath);
  for (const segment of segments) {
    if (!segment) {
      continue;
    }
    const cleaned = segment.replace(/\\/g, '/').replace(/^\/+/, '');
    current = normalizeStoragePath(current === STORAGE_ROOT_PATH ? `/${cleaned}` : `${current}/${cleaned}`);
  }
  return current;
}

export function combinePosixStoragePath(
  basePath: string | null | undefined,
  ...segments: string[]
): string {
  let current = normalizeStoragePath(basePath, true);
  for (const segment of segments) {
    if (!segment) {
      continue;
    }
    const cleaned = segment.replace(/^\/+/, '');
    current = normalizeStoragePath(
      current === STORAGE_ROOT_PATH ? `/${cleaned}` : `${current}/${cleaned}`,
      true
    );
  }
  return current;
}

export function createStorageAddress(
  volumeId: string,
  path: string = STORAGE_ROOT_PATH,
  preserveBackslashes = false
): StorageAddress {
  return {
    volumeId: validateVolumeId(volumeId),
    path: normalizeStoragePath(path, preserveBackslashes),
  };
}

export function toStorageNodeId(
  address: StorageAddress,
  preserveBackslashes = false
): string {
  const normalized = createStorageAddress(address.volumeId, address.path, preserveBackslashes);
  return `${normalized.volumeId}:${normalized.path}`;
}

const volumeCategoryRegistry = new Map<string, 'local' | 'cloud' | 'nfs'>();

export function syncVolumeCategories(
  volumes: ReadonlyArray<{ id: string; category: 'local' | 'cloud' | 'nfs' }>
): void {
  for (const vol of volumes) {
    volumeCategoryRegistry.set(vol.id, vol.category);
  }
}

export function isPosixVolume(volumeId?: string | null): boolean {
  if (!volumeId) return false;
  const category = volumeCategoryRegistry.get(volumeId);
  if (category !== undefined) {
    return category === 'nfs';
  }
  return volumeId.startsWith('vol-nfs-');
}

export function getStorageAddressKey(
  address: StorageAddress,
  preserveBackslashes?: boolean
): string {
  const shouldPreserve = preserveBackslashes ?? isPosixVolume(address.volumeId);
  return toStorageNodeId(address, shouldPreserve);
}

export function storageAddressesEqual(
  a: StorageAddress | null | undefined,
  b: StorageAddress | null | undefined,
  preserveBackslashes?: boolean
): boolean {
  if (!a || !b) return false;
  if (a.volumeId !== b.volumeId) return false;
  const shouldPreserve = preserveBackslashes ?? isPosixVolume(a.volumeId);
  return (
    normalizeStoragePath(a.path, shouldPreserve) ===
    normalizeStoragePath(b.path, shouldPreserve)
  );
}

export function parseStorageNodeId(
  nodeId: string,
  preserveBackslashes?: boolean
): StorageAddress | null {
  const idx = nodeId.indexOf(':');
  if (idx <= 0) return null;
  const volumeId = nodeId.slice(0, idx);
  const rawPath = nodeId.slice(idx + 1);
  const shouldPreserve = preserveBackslashes ?? isPosixVolume(volumeId);
  try {
    return {
      volumeId,
      path: normalizeStoragePath(rawPath, shouldPreserve),
    };
  } catch {
    return null;
  }
}
