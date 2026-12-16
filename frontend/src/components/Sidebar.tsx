import React, { useState } from 'react';
import {
  Clock,
  Star,
  Monitor,
  FileText,
  Download,
  Trash2,
  HardDrive,
  Usb,
  Network,
  Cloud,
  Server,
  ChevronDown,
  ChevronRight,
  Plus,
  Pencil,
  Power,
  PlugZap,
  RefreshCw,
  Activity,
  Loader2,
  X,
} from 'lucide-react';
import {
  SidebarSectionCollapsed,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  SystemFolder,
} from '../types';
import { formatCapacity } from '../utils/format';
import { STORAGE_ROOT_PATH, storageAddressesEqual } from '../utils/storagePath';
import { DriveControls } from './DriveControls';
import { Tooltip } from './Tooltip';

interface SidebarProps {
  volumes: StorageVolume[];
  systemFolders: SystemFolder[];
  volumesLoading?: boolean;
  refreshingDisks: boolean;
  checkingNfsId: string | null;
  onRefreshDisks: () => void;
  onCheckNfs: (volumeId: string) => void;
  onNfsDrive?: (volume: StorageVolume, letter: string, map: boolean) => Promise<void>;
  activeLocation: SpecialLocation;
  trashCount: number;
  collapsedSections?: SidebarSectionCollapsed;
  onToggleSection?: (key: keyof SidebarSectionCollapsed) => void;
  onNavigate: (loc: SpecialLocation) => void;
  onToggleMount: (volumeId: string) => void;
  onReconnectVolume?: (volumeId: string) => void;
  onRemoveSavedVolume?: (volumeId: string) => void;
  onOpenMountModal: (defaultTab: 'nfs' | 'cloud', target?: StorageVolume) => void;
  onDropOnVolume: (targetVolumeId: string, draggedIds: string[]) => void;
  draggingIds: string[];
  onDropOnSystemFolder: (folder: SystemFolder, mode: 'cut' | 'copy') => void;
  onDropOnTrash: () => void;
}

export const Sidebar: React.FC<SidebarProps> = ({
  volumes,
  systemFolders,
  volumesLoading = false,
  refreshingDisks,
  checkingNfsId,
  onRefreshDisks,
  onCheckNfs,
  onNfsDrive,
  activeLocation,
  trashCount,
  collapsedSections,
  onToggleSection,
  onNavigate,
  onToggleMount,
  onReconnectVolume,
  onRemoveSavedVolume,
  onOpenMountModal,
  onDropOnVolume,
  draggingIds,
  onDropOnSystemFolder,
  onDropOnTrash,
}) => {
  const [localCollapsed, setLocalCollapsed] = useState<SidebarSectionCollapsed>({
    favorites: false,
    local: false,
    cloud: false,
    nfs: false,
  });
  const collapsed = collapsedSections ?? localCollapsed;
  const [dragOverId, setDragOverId] = useState<string | null>(null);

  const shortcutDrop = (key: string, drop: (copy: boolean) => void) => ({
    onDragOver: (event: React.DragEvent) => {
      if (!draggingIds.length) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = key !== 'trash' && event.ctrlKey ? 'copy' : 'move';
      setDragOverId(key);
    },
    onDragLeave: () => setDragOverId(null),
    onDrop: (event: React.DragEvent) => {
      event.preventDefault();
      event.stopPropagation();
      setDragOverId(null);
      // FileViews writes this exact payload. External drags must never authorize deletion.
      const data = event.dataTransfer.getData('application/x-findawin-ids');
      if (draggingIds.length && data === JSON.stringify(draggingIds)) drop(event.ctrlKey);
    },
  });

  const toggleSection = (key: keyof SidebarSectionCollapsed) => {
    if (onToggleSection) {
      onToggleSection(key);
    } else {
      setLocalCollapsed((prev) => ({ ...prev, [key]: !prev[key] }));
    }
  };

  const localVolumes = volumes.filter((v) => v.category === 'local');
  const cloudVolumes = volumes.filter((v) => v.category === 'cloud');
  const nfsVolumes = volumes.filter((v) => v.category === 'nfs');

  const isAddressActive = (address: StorageAddress) =>
    activeLocation.type === 'folder' && storageAddressesEqual(activeLocation.address, address);

  const itemBase =
    'group w-full flex items-center gap-2.5 px-2.5 py-[6px] rounded-[7px] text-[13px] transition-colors duration-150 cursor-pointer select-none text-left focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[#007AFF]';

  const getItemClass = (active: boolean, isDragOver = false) =>
    `${itemBase} ${
      isDragOver
        ? 'bg-[#007AFF]/18 text-[#0051B3] dark:text-[#66B2FF] ring-1 ring-[#007AFF]/50'
        : active
          ? 'bg-black/[0.08] dark:bg-white/[0.11] glass-active-pill text-neutral-900 dark:text-white font-medium'
          : 'text-neutral-700 dark:text-neutral-300 hover:bg-black/[0.045] dark:hover:bg-white/[0.06] glass:hover:bg-slate-900/[0.06]'
    }`;

  const renderSectionHeader = (
    key: keyof SidebarSectionCollapsed,
    label: string,
    onQuickAdd?: () => void,
    addTitle?: string
  ) => (
    <div className="flex items-center justify-between px-2 pt-3 pb-1">
      <button
        type="button"
        onClick={() => toggleSection(key)}
        className="flex items-center gap-1 text-[11px] font-semibold tracking-wide text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200 transition-colors cursor-pointer"
      >
        {collapsed[key] ? (
          <ChevronRight className="w-3 h-3 opacity-70" />
        ) : (
          <ChevronDown className="w-3 h-3 opacity-70" />
        )}
        <span>{label}</span>
      </button>
      {key === 'local' && (
        <Tooltip label="刷新磁盘" placement="right">
          <button
            type="button"
            aria-label="刷新磁盘"
            aria-busy={refreshingDisks}
            disabled={volumesLoading || refreshingDisks}
            onClick={onRefreshDisks}
            className="p-0.5 rounded text-neutral-400 hover:text-[#007AFF] hover:bg-[#007AFF]/12 disabled:opacity-50 cursor-pointer"
          >
            <RefreshCw className={`w-3.5 h-3.5 ${refreshingDisks ? 'animate-spin' : ''}`} />
          </button>
        </Tooltip>
      )}
      {onQuickAdd && (
        <Tooltip label={addTitle ?? '添加存储'} placement="right">
          <button
            type="button"
            aria-label={addTitle}
            onClick={onQuickAdd}
            className="p-0.5 rounded text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
          >
            <Plus className="w-3.5 h-3.5" />
          </button>
        </Tooltip>
      )}
    </div>
  );

  const renderVolumeRow = (vol: StorageVolume) => {
    const volAddress: StorageAddress = {
      volumeId: vol.id,
      path: vol.rootPath ?? STORAGE_ROOT_PATH,
    };
    const active = isAddressActive(volAddress);
    const hasCapacity = vol.totalBytes > 0;
    const pct = hasCapacity
      ? Math.min(100, Math.max(0, Math.round((vol.usedBytes / vol.totalBytes) * 100)))
      : 0;
    const freeBytes = Math.max(0, vol.totalBytes - vol.usedBytes);
    const isDropTarget = dragOverId === vol.id;

    const isNfs = vol.category === 'nfs';
    const nfsState = isNfs
      ? vol.connectionState ?? (vol.mounted ? 'connected' : 'disconnected')
      : undefined;
    const isNfsReconnecting = isNfs && nfsState === 'reconnecting';
    const isNfsDisconnected = isNfs && vol.mounted && nfsState === 'disconnected';
    const isNfsConnected = isNfs && vol.mounted && nfsState === 'connected';
    const canDropOnVol = vol.mounted && !isNfsDisconnected && !isNfsReconnecting;

    const IconComponent =
      vol.category === 'local'
        ? vol.driveType === 'removable'
          ? Usb
          : vol.driveType === 'network'
            ? Network
            : HardDrive
        : vol.category === 'cloud'
          ? Cloud
          : Server;

    const iconTint =
      vol.category === 'local'
        ? vol.driveType === 'removable'
          ? 'text-emerald-600 dark:text-emerald-400'
          : vol.driveType === 'network'
            ? 'text-indigo-600 dark:text-indigo-400'
            : 'text-neutral-500 dark:text-neutral-400'
        : vol.category === 'cloud'
          ? 'text-sky-600 dark:text-sky-400'
          : isNfsDisconnected
            ? 'text-rose-500 dark:text-rose-400'
            : isNfsReconnecting
              ? 'text-amber-500 dark:text-amber-400'
              : vol.mounted
                ? 'text-[#007AFF] dark:text-[#409CFF]'
                : 'text-neutral-400 dark:text-neutral-500';

    const nfsStatusDot = isNfs ? (
      isNfsReconnecting ? (
        <span
          className="w-2 h-2 rounded-full bg-amber-500 animate-pulse shrink-0"
          title="正在重连 NFS 服务端..."
        />
      ) : isNfsConnected ? (
        <span
          className="w-2 h-2 rounded-full bg-emerald-500 shrink-0"
          title="NFS 已连接"
        />
      ) : isNfsDisconnected ? (
        <span
          className="w-2 h-2 rounded-full bg-rose-500 shrink-0"
          title={vol.connectionError || 'NFS 连接已断开'}
        />
      ) : (
        <span
          className="w-2 h-2 rounded-full bg-neutral-400 dark:bg-neutral-500 shrink-0"
          title="未挂载"
        />
      )
    ) : null;

    return (
      <div
        key={vol.id}
        onDragOver={(e) => {
          if (!canDropOnVol) return;
          e.preventDefault();
          setDragOverId(vol.id);
        }}
        onDragLeave={() => setDragOverId(null)}
        onDrop={(e) => {
          e.preventDefault();
          setDragOverId(null);
          if (!canDropOnVol) return;
          const raw = e.dataTransfer.getData('application/x-findawin-ids');
          if (raw) {
            try {
              const ids = JSON.parse(raw) as string[];
              if (ids.length > 0) onDropOnVolume(vol.id, ids);
            } catch {
              // ignore malformed payload
            }
          }
        }}
        className="relative"
      >
        <div
          role="button"
          tabIndex={0}
          onClick={() => {
            if (isNfsReconnecting) return;
            if (vol.mounted) {
              onNavigate({ type: 'folder', address: volAddress });
            } else if (isNfs && onReconnectVolume) {
              onReconnectVolume(vol.id);
            } else {
              onToggleMount(vol.id);
            }
          }}
          onKeyDown={(e) => {
            if (e.key === 'Enter' || e.key === ' ') {
              // Let nested actions (notably Edit on an offline share) activate
              // without also navigating to or mounting the volume.
              if (e.target !== e.currentTarget) {
                e.stopPropagation();
                return;
              }
              e.preventDefault();
              if (isNfsReconnecting) return;
              if (vol.mounted) {
                onNavigate({ type: 'folder', address: volAddress });
              } else if (isNfs && onReconnectVolume) {
                onReconnectVolume(vol.id);
              } else {
                onToggleMount(vol.id);
              }
            }
          }}
          className={getItemClass(active, isDropTarget)}
        >
          <div className="relative shrink-0">
            <IconComponent className={`w-4 h-4 ${iconTint}`} strokeWidth={1.85} />
            {nfsStatusDot && (
              <span className="absolute -bottom-0.5 -right-0.5 flex items-center justify-center rounded-full ring-[1.5px] ring-[#F3F4F6] dark:ring-[#1C1D20]">
                {nfsStatusDot}
              </span>
            )}
          </div>
          <div className="min-w-0 flex-1">
            <div className="flex items-center justify-between gap-1">
              <span
                className={`truncate ${
                  !vol.mounted
                    ? 'text-neutral-400 dark:text-neutral-500'
                    : isNfsDisconnected
                      ? 'text-rose-700 dark:text-rose-300'
                      : ''
                }`}
              >
                {vol.name}
              </span>
              {isNfsReconnecting && (
                <span className="shrink-0 text-[10px] font-medium px-1.5 py-0.5 rounded bg-amber-500/15 text-amber-700 dark:text-amber-300">
                  重连中
                </span>
              )}
              {isNfsDisconnected && (
                <Tooltip label={vol.connectionError || 'NFS 连接已断开，点击右侧按钮一键重连'} placement="right">
                  <span className="shrink-0 text-[10px] font-medium px-1.5 py-0.5 rounded bg-rose-500/15 text-rose-700 dark:text-rose-300">
                    已断开
                  </span>
                </Tooltip>
              )}
            </div>
            <div className="mt-0.5 flex items-center justify-between gap-2 text-[10.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
              <span className="truncate" title={vol.driveType === 'network' ? vol.subtitle : undefined}>
                {vol.subtitle}
              </span>
              {vol.mounted && hasCapacity && !isNfsDisconnected && (
                <span className="shrink-0 opacity-80">{formatCapacity(freeBytes)} 空闲</span>
              )}
            </div>
            {vol.mounted && hasCapacity && !isNfsDisconnected && (
              <div className="mt-1 h-[3px] w-full rounded-full bg-black/[0.07] dark:bg-white/[0.09] overflow-hidden">
                <div
                  className={`h-full rounded-full transition-all duration-300 ${
                    pct > 85
                      ? 'bg-amber-500'
                      : vol.category === 'nfs'
                        ? 'bg-[#007AFF] dark:bg-[#0A84FF]'
                        : vol.category === 'cloud'
                          ? 'bg-sky-500 dark:bg-sky-400'
                          : 'bg-neutral-500 dark:bg-neutral-400'
                  }`}
                  style={{ width: `${pct}%` }}
                />
              </div>
            )}
          </div>

          {vol.category !== 'local' && (
            <div className="flex items-center gap-0.5 shrink-0">
              {isNfs && vol.mounted && !isNfsReconnecting && (
                <Tooltip label="检查连接 / 刷新容量" placement="right">
                  <button
                    type="button"
                    aria-label={`检查连接 / 刷新容量：${vol.name}`}
                    aria-busy={checkingNfsId === vol.id}
                    disabled={checkingNfsId !== null}
                    onClick={(e) => {
                      e.stopPropagation();
                      onCheckNfs(vol.id);
                    }}
                    className="opacity-0 group-hover:opacity-100 focus:opacity-100 aria-busy:opacity-100 p-1 rounded-md text-neutral-400 hover:text-[#007AFF] hover:bg-[#007AFF]/12 transition-colors cursor-pointer"
                  >
                    {checkingNfsId === vol.id ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : (
                      <Activity className="w-3.5 h-3.5" />
                    )}
                  </button>
                </Tooltip>
              )}
              {isNfs && vol.nfsConfig && !isNfsReconnecting && (
                <Tooltip label="编辑配置" placement="right">
                  <button
                    type="button"
                    aria-label={`编辑配置：${vol.name}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      onOpenMountModal('nfs', vol);
                    }}
                    className="opacity-0 group-hover:opacity-100 focus:opacity-100 shrink-0 p-1 rounded-md text-neutral-400 hover:text-[#007AFF] hover:bg-[#007AFF]/12 transition-colors cursor-pointer"
                  >
                    <Pencil className="w-3.5 h-3.5" />
                  </button>
                </Tooltip>
              )}
              {isNfs && isNfsReconnecting ? (
                <span className="p-1 text-amber-500 dark:text-amber-400" title="正在重新连接...">
                  <Loader2 className="w-3.5 h-3.5 animate-spin" />
                </span>
              ) : isNfs && isNfsDisconnected && onReconnectVolume ? (
                <Tooltip label="一键重连 NFS（保留当前配置）" placement="right">
                  <button
                    type="button"
                    onClick={(e) => {
                      e.stopPropagation();
                      onReconnectVolume(vol.id);
                    }}
                    className="shrink-0 p-1 rounded-md text-rose-600 dark:text-rose-400 hover:bg-rose-500/15 transition-colors cursor-pointer"
                  >
                    <RefreshCw className="w-3.5 h-3.5" />
                  </button>
                </Tooltip>
              ) : null}

              {!isNfsReconnecting && (
                <Tooltip label={vol.mounted ? '卸载该存储卷' : '一键重新挂载该存储卷'} placement="right">
                  <button
                    type="button"
                    aria-label={`${vol.mounted ? '卸载' : '重新挂载'}：${vol.name}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      if (!vol.mounted && isNfs && onReconnectVolume) {
                        onReconnectVolume(vol.id);
                      } else {
                        onToggleMount(vol.id);
                      }
                    }}
                    className={`shrink-0 p-1 rounded-md transition-colors cursor-pointer ${
                      vol.mounted
                        ? 'opacity-0 group-hover:opacity-100 focus:opacity-100 text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.08] dark:hover:bg-white/[0.12]'
                        : 'text-[#007AFF] dark:text-[#409CFF] hover:bg-[#007AFF]/12'
                    }`}
                  >
                    {vol.mounted ? (
                      <Power className="w-3.5 h-3.5" />
                    ) : (
                      <PlugZap className="w-3.5 h-3.5" />
                    )}
                  </button>
                </Tooltip>
              )}

              {!vol.mounted && !isNfsReconnecting && (isNfs || vol.category === 'cloud') && onRemoveSavedVolume && (
                <Tooltip label="移除已保存的挂载记录" placement="right">
                  <button
                    type="button"
                    aria-label={`移除已保存的 ${vol.name}`}
                    onClick={(e) => {
                      e.stopPropagation();
                      onRemoveSavedVolume(vol.id);
                    }}
                    className="opacity-0 group-hover:opacity-100 focus:opacity-100 shrink-0 p-1 rounded-md text-neutral-400 hover:text-red-500 hover:bg-red-500/10 transition-colors cursor-pointer"
                  >
                    <X className="w-3 h-3" />
                  </button>
                </Tooltip>
              )}
            </div>
          )}
        </div>
        {onNfsDrive && isNfsConnected && vol.nfsConfig?.protocol === 'NFSv3 (TCP)' &&
          (vol.readOnly || vol.nfsConfig.directoryCache === false) && (
          <DriveControls key={vol.readOnly ? "ro" : "rw"} volume={vol} onChange={onNfsDrive} />
        )}
      </div>
    );
  };

  return (
    <aside className="w-[254px] shrink-0 h-full flex flex-col bg-[#F3F4F6]/92 dark:bg-[#1C1D20]/95 glass:bg-white/[0.14] glass:backdrop-blur-2xl glass:backdrop-saturate-200 backdrop-blur-xl border-r border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] select-none">
      {/* Scrollable sidebar groups */}
      <div className="flex-1 overflow-y-auto px-2.5 pb-4 pt-1 space-y-0.5">
        {/* Favorites */}
        {renderSectionHeader('favorites', '个人收藏')}
        {!collapsed.favorites && (
          <div className="space-y-0.5">
            <button
              type="button"
              onClick={() => onNavigate({ type: 'recents' })}
              className={getItemClass(activeLocation.type === 'recents')}
            >
              <Clock className="w-4 h-4 shrink-0 text-[#007AFF] dark:text-[#409CFF]" strokeWidth={1.85} />
              <span className="truncate">最近使用</span>
            </button>
            <button
              type="button"
              onClick={() => onNavigate({ type: 'favorites' })}
              className={getItemClass(activeLocation.type === 'favorites')}
            >
              <Star className="w-4 h-4 shrink-0 text-amber-500" strokeWidth={1.85} />
              <span className="truncate">星标收藏</span>
            </button>
            {systemFolders.map((folder) => {
              const FolderIcon =
                folder.key === 'desktop'
                  ? Monitor
                  : folder.key === 'documents'
                    ? FileText
                    : Download;
              return (
                <button
                  key={folder.key}
                  type="button"
                  title={folder.nativePath || folder.name}
                  onClick={() => onNavigate({ type: 'folder', address: folder.address })}
                  {...shortcutDrop(folder.key, (copy) => onDropOnSystemFolder(folder, copy ? 'copy' : 'cut'))}
                  className={getItemClass(isAddressActive(folder.address), dragOverId === folder.key)}
                >
                  <FolderIcon
                    className="w-4 h-4 shrink-0 text-[#007AFF] dark:text-[#409CFF]"
                    strokeWidth={1.85}
                  />
                  <span className="truncate">{folder.name}</span>
                </button>
              );
            })}
            <button
              type="button"
              onClick={() => onNavigate({ type: 'trash' })}
              {...shortcutDrop('trash', onDropOnTrash)}
              className={getItemClass(activeLocation.type === 'trash', dragOverId === 'trash')}
            >
              <Trash2 className="w-4 h-4 shrink-0 text-neutral-500 dark:text-neutral-400" strokeWidth={1.85} />
              <span className="truncate flex-1">废纸篓</span>
              {trashCount > 0 && (
                <span className="text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                  {trashCount}
                </span>
              )}
            </button>
          </div>
        )}

        {/* Local Windows Disks */}
        {renderSectionHeader('local', '本地磁盘')}
        {!collapsed.local && (
          <div className="space-y-1">
            {volumesLoading && localVolumes.length === 0 ? (
              <div className="space-y-1.5 px-2 py-1">
                <div className="h-9 rounded-[7px] bg-black/[0.05] dark:bg-white/[0.06] animate-pulse" />
                <div className="h-9 rounded-[7px] bg-black/[0.04] dark:bg-white/[0.05] animate-pulse" />
              </div>
            ) : localVolumes.length === 0 ? (
              <div className="px-2.5 py-1.5 text-[11.5px] text-neutral-400 dark:text-neutral-500">
                暂无已发现磁盘
              </div>
            ) : (
              localVolumes.map(renderVolumeRow)
            )}
          </div>
        )}

        {/* Cloud Drives */}
        {renderSectionHeader('cloud', '云盘存储', () => onOpenMountModal('cloud'), '连接云盘存储')}
        {!collapsed.cloud && (
          <div className="space-y-1">
            {cloudVolumes.length === 0 ? (
              <div className="px-2.5 py-1.5 text-[11.5px] text-neutral-400 dark:text-neutral-500">
                点击 + 登录并挂载云盘
              </div>
            ) : (
              cloudVolumes.map(renderVolumeRow)
            )}
          </div>
        )}

        {/* NFS Shares */}
        {renderSectionHeader('nfs', 'NFS 共享盘', () => onOpenMountModal('nfs'), '挂载 NFS 导出')}
        {!collapsed.nfs && (
          <div className="space-y-1">
            {nfsVolumes.length === 0 ? (
              <div className="px-2.5 py-1.5 text-[11.5px] text-neutral-400 dark:text-neutral-500">
                点击 + 挂载 NFS 导出
              </div>
            ) : (
              nfsVolumes.map(renderVolumeRow)
            )}
          </div>
        )}
      </div>

      {/* Bottom Mount Action */}
      <div className="p-2.5 border-t border-neutral-200/80 dark:border-white/[0.07] glass:border-slate-900/[0.09]">
        <button
          type="button"
          onClick={() => onOpenMountModal('cloud')}
          className="w-full flex items-center justify-center gap-2 py-2 px-3 rounded-[8px] text-[12.5px] font-medium bg-white dark:bg-white/[0.07] glass-surface-control hover:bg-neutral-50 dark:hover:bg-white/[0.11] text-neutral-800 dark:text-neutral-100 border border-neutral-200/90 dark:border-white/[0.1] shadow-[0_1px_1px_rgba(0,0,0,0.03)] transition-colors cursor-pointer whitespace-nowrap"
        >
          <Plus className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF]" />
          <span>挂载云盘 / NFS</span>
        </button>
      </div>
    </aside>
  );
};
