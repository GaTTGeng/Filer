import type { FileNode, StorageVolume } from '../types';

export function isVolumeReadOnly(volume: StorageVolume): boolean {
  return Boolean(
    volume.readOnly ||
    volume.capabilities?.isReadOnly ||
    volume.nfsConfig?.readOnly ||
    volume.cloudConfig?.readOnly
  );
}

export function canManageEntries(volume: StorageVolume): boolean {
  return !isVolumeReadOnly(volume) && volume.capabilities?.managedDavAccess !== 'uploadOnly';
}

export function managedAccessHint(volume?: StorageVolume): string | null {
  if (!volume?.mounted) return null;
  switch (volume.capabilities?.managedDavAccess) {
    case 'readOnly': return '只读：可以浏览和复制到其他卷。';
    case 'unverified': return '未能确认网关写权限，本次以只读方式挂载。';
    case 'uploadOnly': return '可上传和新建文件夹；不支持重命名、移动、服务端复制或删除。';
    case 'manage': return '网关允许写入和管理；文件操作仍受云端账号权限限制。';
    default: return null;
  }
}

export function entryRestriction(volume: StorageVolume) {
  return volume.capabilities?.managedDavAccess === 'uploadOnly' ? '仅允许上传和新建文件夹' : '为只读挂载';
}

// Results in favorites, recents and search can span multiple volumes.
export function findNonManageableSource(volumes: StorageVolume[], nodes: FileNode[]) {
  return volumes.find(
    (volume) => !canManageEntries(volume) && nodes.some((node) => node.volumeId === volume.id)
  );
}
