import { StorageVolume } from '../types';

export function formatBytes(bytes: number): string {
  if (bytes === 0) return '--';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const k = 1024;
  const i = Math.min(Math.floor(Math.log(bytes) / Math.log(k)), units.length - 1);
  const val = bytes / Math.pow(k, i);
  return `${val >= 100 || i === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[i]}`;
}

export function formatCapacity(bytes: number): string {
  const gb = bytes / (1024 ** 3);
  if (gb >= 1024) {
    return `${(gb / 1024).toFixed(2)} TB`;
  }
  return `${gb.toFixed(1)} GB`;
}

export function formatDateTime(iso: string): string {
  const date = new Date(iso);
  const y = date.getFullYear();
  const m = String(date.getMonth() + 1).padStart(2, '0');
  const d = String(date.getDate()).padStart(2, '0');
  const hh = String(date.getHours()).padStart(2, '0');
  const mm = String(date.getMinutes()).padStart(2, '0');
  return `${y}/${m}/${d} ${hh}:${mm}`;
}

export function formatPosixMode(mode?: number, isDir?: boolean, isSymlink?: boolean): string {
  if (mode === undefined) return '权限未知';
  const exec = (bit: number, special: number, letter: 's' | 't') => {
    const executable = (mode & bit) !== 0;
    if (!(mode & special)) return executable ? 'x' : '-';
    return executable ? letter : letter.toUpperCase();
  };
  const prefix = isSymlink ? 'l' : isDir ? 'd' : '-';
  const bits = [
    (mode & 0o400) ? 'r' : '-',
    (mode & 0o200) ? 'w' : '-',
    exec(0o100, 0o4000, 's'),
    (mode & 0o040) ? 'r' : '-',
    (mode & 0o020) ? 'w' : '-',
    exec(0o010, 0o2000, 's'),
    (mode & 0o004) ? 'r' : '-',
    (mode & 0o002) ? 'w' : '-',
    exec(0o001, 0o1000, 't'),
  ];
  return prefix + bits.join('');
}

export function formatPosixOctal(mode?: number): string {
  if (mode === undefined) return '----';
  return (mode & 0o7777).toString(8).padStart(4, '0');
}

export function getVolumeCategoryLabel(volume?: StorageVolume): string {
  if (!volume) return '本地磁盘';
  if (volume.category === 'nfs') return volume.nfsConfig?.protocol ?? 'NFS 共享';
  if (volume.category === 'cloud') return volume.cloudConfig?.provider ?? '云盘';
  return `本地 ${volume.fileSystem}`;
}
