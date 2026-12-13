import type { StorageAddress, StorageVolume } from '../types';
import { normalizeStoragePath } from './storagePath';

function driveLetter(volume: StorageVolume) {
  // A saved NFS preference is not proof of a live Windows mapping.
  if (volume.category === 'nfs' && !volume.mounted) return undefined;
  const letter = volume.driveLetter ?? (volume.category === 'local' ? /^vol-local-([a-z])$/i.exec(volume.id)?.[1] : undefined);
  return letter?.replace(/:$/, '').toUpperCase();
}

export function formatAddress(address: StorageAddress, volumes: StorageVolume[]): string {
  const volume = volumes.find((vol) => vol.id === address.volumeId);
  if (volume?.category === 'local' && driveLetter(volume)) {
    return driveLetter(volume) + ':' + address.path.replaceAll('/', '\\');
  }
  if (volume?.category === 'nfs' && volume.nfsConfig) {
    const { host, exportPath } = volume.nfsConfig;
    const root = exportPath.replace(/\/+$/, '');
    const candidate = host + ':' + (root && address.path === '/' ? root : root + address.path);
    // A nested export may shadow this path, even when that mount is offline.
    try {
      const resolved = parseAddress(candidate, volumes);
      if (resolved.volumeId === address.volumeId && resolved.path === address.path) return candidate;
    } catch {
      // Keep the explicit volume ID when the host path cannot be resolved uniquely.
    }
  }
  return address.volumeId + ':' + address.path;
}

function resolveVolume(matches: StorageVolume[], path: string, quoted: boolean): StorageAddress {
  const mounted = matches.filter((vol) =>
    vol.mounted && vol.connectionState !== 'disconnected' && vol.connectionState !== 'reconnecting'
  );
  if (mounted.length === 0) throw new Error('找不到可用的存储卷，请检查盘符、共享路径或挂载状态。');
  if (mounted.length > 1) throw new Error('路径匹配多个存储卷，请使用卷 ID:/路径。');
  const volume = mounted[0];
  if (volume.category === 'local' && /[<>:"|?*]/.test(path)) {
    throw new Error('本地路径含有无效字符。');
  }
  const isNfs = volume.category === 'nfs';
  const storagePath = isNfs || quoted ? path : path.trimEnd();
  try {
    return { volumeId: volume.id, path: normalizeStoragePath(storagePath, isNfs) };
  } catch {
    throw new Error('路径无效或超出了存储卷根目录。');
  }
}

// Only resolve drives and exports already known to Filer. Never open a URI or mount a host.
export function parseAddress(
  input: string,
  volumes: StorageVolume[],
  currentVolume?: StorageVolume
): StorageAddress {
  // A trailing space may belong to an NFS export or filename. Defer trimming
  // unquoted paths until we know which provider owns the address.
  const text = input.trimStart();
  const value = text.replace(/^"(.+)"\s*$/, '$1');
  const quoted = value !== text;
  if (!value || /[\x00-\x1f]/.test(value) || value.startsWith('//')) {
    throw new Error('请输入有效的目录路径。');
  }
  const drive = /^([a-z]):([\\/].*)$/i.exec(value);
  if (drive) {
    const matches = volumes.filter((vol) => driveLetter(vol) === drive[1].toUpperCase());
    return resolveVolume(matches, drive[2].replaceAll('\\', '/'), quoted);
  }
  if (value.startsWith('/') && currentVolume) {
    return resolveVolume(volumes.filter((vol) => vol.id === currentVolume.id), value, quoted);
  }
  const virtual = volumes.find((vol) => value.startsWith(vol.id + ':/'));
  if (virtual) return resolveVolume([virtual], value.slice(virtual.id.length + 1), quoted);

  const nfs = /^(?:nfs:\/\/([^/]+)|([^/\\]+):)(\/.*)$/i.exec(value);
  if (!nfs || nfs[3].startsWith('//')) {
    throw new Error('请输入绝对路径，例如 C:\\Users 或 nas:/export/folder。');
  }
  const host = (nfs[1] ?? nfs[2]).toLowerCase();
  const fullPath = nfs[3];
  // Match the most specific export before normalizing the suffix so ".." cannot
  // leave a nested share or silently fall back to a different provider.
  const exports = volumes.flatMap((volume) => {
    const config = volume.nfsConfig;
    if (volume.category !== 'nfs' || !config || config.host.toLowerCase() !== host) return [];
    const root = config.exportPath.replace(/\/+$/, '');
    return fullPath === root || fullPath.startsWith(root + '/') ? [{ volume, root }] : [];
  });
  if (!exports.length) throw new Error('未找到匹配的 NFS 共享，请检查主机和导出路径。');
  const longest = Math.max(...exports.map(({ root }) => root.length));
  const matches = exports.filter(({ root }) => root.length === longest).map(({ volume }) => volume);
  return resolveVolume(matches, fullPath.slice(longest) || '/', quoted);
}
