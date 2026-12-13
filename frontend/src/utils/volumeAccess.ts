import type { FileNode, StorageVolume } from '../types';

export function isVolumeReadOnly(volume: StorageVolume): boolean {
  return Boolean(
    volume.readOnly ||
    volume.capabilities?.isReadOnly ||
    volume.nfsConfig?.readOnly ||
    volume.cloudConfig?.readOnly
  );
}

// Results in favorites, recents and search can span multiple volumes.
export function findReadOnlySource(volumes: StorageVolume[], nodes: FileNode[]) {
  return volumes.find(
    (volume) => isVolumeReadOnly(volume) && nodes.some((node) => node.volumeId === volume.id)
  );
}
