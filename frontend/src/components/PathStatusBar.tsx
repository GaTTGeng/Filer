import React from 'react';
import { HardDrive, Cloud, Server } from 'lucide-react';
import { StorageVolume } from '../types';
import { formatCapacity } from '../utils/format';

interface PathStatusBarProps {
  subtitle?: string;
  volume?: StorageVolume;
  itemCount: number;
  selectedCount: number;
}

export const PathStatusBar: React.FC<PathStatusBarProps> = ({
  subtitle,
  volume,
  itemCount,
  selectedCount,
}) => {
  const VolumeIcon =
    volume?.category === 'nfs'
      ? Server
      : volume?.category === 'cloud'
        ? Cloud
        : HardDrive;

  return (
    <footer className="h-[28px] shrink-0 px-3.5 bg-[#F8F9FA] dark:bg-[#1B1C20] glass:bg-white/[0.14] glass:backdrop-blur-xl glass:backdrop-saturate-200 border-t border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between gap-4 text-[11.5px] text-neutral-500 dark:text-neutral-400 glass:text-slate-600 select-none">
      {/* Left: Quiet Storage & Protocol Context */}
      <div className="flex items-center gap-1.5 min-w-0 truncate">
        {volume && <VolumeIcon className="w-3 h-3 shrink-0 opacity-75" />}
        <span className="truncate font-mono">
          {subtitle ?? (volume ? `${volume.name} · ${volume.fileSystem}` : '访达中心')}
        </span>
      </div>

      {/* Right: Quiet Finder Status Summary */}
      <div className="flex items-center gap-2 shrink-0 tabular-nums">
        <span>
          {selectedCount > 0 ? `已选 ${selectedCount} / 共 ${itemCount} 项` : `${itemCount} 项`}
        </span>
        {volume && volume.totalBytes > 0 && (
          <>
            <span aria-hidden="true">·</span>
            <span>
              可用 {formatCapacity(volume.totalBytes - volume.usedBytes)}
            </span>
          </>
        )}
      </div>
    </footer>
  );
};
