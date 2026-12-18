import React, { useEffect, useLayoutEffect, useRef, useState } from 'react';
import {
  AppWindow,
  ArrowDownToLine,
  ArrowDownUp,
  Check,
  ChevronRight,
  Clock,
  Cloud,
  Download,
  FileText,
  Folder,
  HardDrive,
  MessageSquareText,
  Monitor,
  Plus,
  Power,
  RefreshCw,
  Rocket,
  Server,
  Settings,
  SlidersHorizontal,
  Sparkles,
  Star,
  Trash2,
} from 'lucide-react';
import {
  CloseWindowAction,
  FileNode,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  SystemFolder,
  TrayPreferences,
} from '../types';
import { STORAGE_ROOT_PATH } from '../utils/storagePath';
import { formatUpdateVersionForDisplay } from '../utils/updates';
import { FilerAppIcon } from './FilerAppIcon';

export interface TrayContextMenuPosition {
  x: number;
  y: number;
  /** Prefer anchoring bottom-aligned (like a real Windows taskbar tray menu) */
  anchorBottom?: boolean;
}

export interface TrayContextMenuProps {
  open: boolean;
  position: TrayContextMenuPosition | null;
  appVersion: string;
  windowVisible: boolean;
  trayPreferences: TrayPreferences;
  volumes: StorageVolume[];
  systemFolders: SystemFolder[];
  favoriteNodes: FileNode[];
  activeTransferCount: number;
  updateAvailableVersion: string | null;
  onClose: () => void;
  onToggleWindow: () => void;
  onNewTab: () => void;
  onNavigate: (location: SpecialLocation) => void;
  onOpenVolume: (address: StorageAddress) => void;
  onReconnectVolume: (volumeId: string) => void;
  onOpenMountModal: (tab: 'nfs' | 'cloud') => void;
  onOpenTransfers: () => void;
  onToggleLaunchAtStartup: () => void;
  onChangeCloseAction: (action: CloseWindowAction) => void;
  onCheckUpdates: () => void;
  onOpenSettings: (category?: 'general' | 'tray') => void;
  onOpenFeedback: () => void;
  onQuit: () => void;
}

type SubmenuId = 'quickAccess' | 'mounts' | 'closeAction' | null;

const SYSTEM_FOLDER_ICONS: Record<string, React.ReactNode> = {
  desktop: <Monitor className="w-3.5 h-3.5 shrink-0" />,
  documents: <FileText className="w-3.5 h-3.5 shrink-0" />,
  downloads: <Download className="w-3.5 h-3.5 shrink-0" />,
};

export const TrayContextMenu: React.FC<TrayContextMenuProps> = ({
  open,
  position,
  appVersion,
  windowVisible,
  trayPreferences,
  volumes,
  systemFolders,
  favoriteNodes,
  activeTransferCount,
  updateAvailableVersion,
  onClose,
  onToggleWindow,
  onNewTab,
  onNavigate,
  onOpenVolume,
  onReconnectVolume,
  onOpenMountModal,
  onOpenTransfers,
  onToggleLaunchAtStartup,
  onChangeCloseAction,
  onCheckUpdates,
  onOpenSettings,
  onOpenFeedback,
  onQuit,
}) => {
  const menuRef = useRef<HTMLDivElement>(null);
  const [activeSubmenu, setActiveSubmenu] = useState<SubmenuId>(null);
  const [coords, setCoords] = useState<{ left: number; top: number; openLeft: boolean }>({
    left: 16,
    top: 16,
    openLeft: true,
  });

  useEffect(() => {
    if (!open) {
      setActiveSubmenu(null);
    }
  }, [open, position]);

  useLayoutEffect(() => {
    if (!open || !position) return;
    const menuWidth = menuRef.current?.offsetWidth || 248;
    const menuHeight = menuRef.current?.offsetHeight || 420;
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const pad = 10;

    let left = position.x;
    if (left + menuWidth > vw - pad) {
      left = Math.max(pad, vw - menuWidth - pad);
    }
    left = Math.max(pad, left);

    let top = position.anchorBottom ? position.y - menuHeight : position.y;
    if (top + menuHeight > vh - pad) {
      top = Math.max(pad, vh - menuHeight - pad);
    }
    top = Math.max(pad, top);

    const openLeft = left + menuWidth + 236 > vw - pad;
    setCoords({ left, top, openLeft });
  }, [open, position]);

  useEffect(() => {
    if (!open) return;
    const handleOutside = (e: MouseEvent) => {
      if (menuRef.current && !menuRef.current.contains(e.target as Node)) {
        onClose();
      }
    };
    const handleEsc = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        onClose();
      }
    };
    document.addEventListener('mousedown', handleOutside);
    document.addEventListener('keydown', handleEsc);
    return () => {
      document.removeEventListener('mousedown', handleOutside);
      document.removeEventListener('keydown', handleEsc);
    };
  }, [open, onClose]);

  if (!open || !position) return null;

  const remoteVolumes = volumes.filter((v) => v.category === 'nfs' || v.category === 'cloud');
  const mountedRemoteCount = remoteVolumes.filter(
    (v) => v.mounted && v.connectionState !== 'disconnected'
  ).length;
  const favoriteFolders = favoriteNodes.filter((n) => n.kind === 'folder').slice(0, 5);
  const formattedVersion = formatUpdateVersionForDisplay(appVersion);

  const itemCls =
    'group/item w-full px-2.5 py-1.5 rounded-[6px] flex items-center justify-between gap-3 text-[12.5px] text-neutral-800 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer disabled:opacity-40 disabled:pointer-events-none';
  const dangerItemCls =
    'group/item w-full px-2.5 py-1.5 rounded-[6px] flex items-center justify-between gap-3 text-[12.5px] text-rose-600 dark:text-rose-400 hover:bg-rose-600 hover:text-white transition-colors cursor-pointer';
  const dividerCls = 'my-1 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]';
  const submenuPanelCls = `absolute top-0 ${
    coords.openLeft ? 'right-full mr-1' : 'left-full ml-1'
  } w-[232px] max-h-[min(380px,calc(100vh-32px))] overflow-y-auto p-1.5 rounded-[11px] bg-white/96 dark:bg-[#26282C]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-xl z-50 animate-dropdown-in`;

  const closeActionOptions: Array<{ id: CloseWindowAction; label: string }> = [
    { id: 'minimize_to_tray', label: '最小化到系统托盘' },
    { id: 'exit', label: '直接退出 Filer' },
    { id: 'ask', label: '每次关闭时询问' },
  ];

  const statusLine = activeTransferCount > 0
    ? `正在传输 ${activeTransferCount} 个任务`
    : mountedRemoteCount > 0
      ? `后台运行 · ${mountedRemoteCount} 个远程卷在线`
      : windowVisible
        ? '主窗口运行中'
        : '已最小化到系统托盘';

  return (
    <div
      ref={menuRef}
      role="menu"
      aria-label="系统托盘右键菜单"
      style={{ left: coords.left, top: coords.top }}
      className="fixed z-[70] w-[248px] p-1.5 rounded-[12px] bg-white/96 dark:bg-[#26282C]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-2xl select-none animate-dropdown-in"
    >
      {/* Header Status Strip */}
      <div className="px-2.5 py-2 mb-1 rounded-[8px] bg-neutral-100/80 dark:bg-white/[0.05] glass:bg-slate-900/[0.04] flex items-center gap-2.5">
        <div className="relative shrink-0">
          <FilerAppIcon className="w-6 h-6" />
          <span
            aria-hidden="true"
            className={`absolute -right-0.5 -bottom-0.5 w-2 h-2 rounded-full ring-[1.5px] ring-white dark:ring-[#26282C] ${
              activeTransferCount > 0
                ? 'bg-[#007AFF] animate-pulse'
                : 'bg-emerald-500'
            }`}
          />
        </div>
        <div className="min-w-0 flex-1">
          <div className="flex items-center justify-between gap-2">
            <span className="text-[12.5px] font-semibold text-neutral-900 dark:text-white truncate">
              Filer
            </span>
            <span className="text-[10.5px] font-mono tabular-nums text-neutral-400 dark:text-neutral-500 shrink-0">
              v{formattedVersion}
            </span>
          </div>
          <div className="text-[11px] text-neutral-500 dark:text-neutral-400 truncate">
            {statusLine}
          </div>
        </div>
      </div>

      {/* Primary Window Controls */}
      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onToggleWindow();
          onClose();
        }}
        className={`${itemCls} font-medium`}
      >
        <span className="flex items-center gap-2">
          {windowVisible ? (
            <ArrowDownToLine className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
          ) : (
            <AppWindow className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
          )}
          <span>{windowVisible ? '隐藏到系统托盘' : '显示 Filer 主窗口'}</span>
        </span>
      </button>

      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onNewTab();
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <Plus className="w-3.5 h-3.5 shrink-0" />
          <span>新建标签页</span>
        </span>
        <span className="text-[10.5px] font-mono opacity-60">Ctrl+T</span>
      </button>

      {/* Quick Access Submenu */}
      <div
        className="relative"
        onMouseEnter={() => setActiveSubmenu('quickAccess')}
        onMouseLeave={() => setActiveSubmenu((cur) => (cur === 'quickAccess' ? null : cur))}
      >
        <button
          type="button"
          role="menuitem"
          aria-haspopup="menu"
          aria-expanded={activeSubmenu === 'quickAccess'}
          onClick={() =>
            setActiveSubmenu((cur) => (cur === 'quickAccess' ? null : 'quickAccess'))
          }
          className={itemCls}
        >
          <span className="flex items-center gap-2">
            <Folder className="w-3.5 h-3.5 shrink-0" />
            <span>快速访问</span>
          </span>
          <ChevronRight className="w-3.5 h-3.5 opacity-60 shrink-0" />
        </button>

        {activeSubmenu === 'quickAccess' && (
          <div role="menu" aria-label="快速访问子菜单" className={submenuPanelCls}>
            {systemFolders.map((folder) => (
              <button
                key={folder.key}
                type="button"
                role="menuitem"
                onClick={() => {
                  onNavigate({ type: 'folder', address: folder.address });
                  onClose();
                }}
                className={itemCls}
              >
                <span className="flex items-center gap-2 min-w-0">
                  {SYSTEM_FOLDER_ICONS[folder.key] ?? <Folder className="w-3.5 h-3.5 shrink-0" />}
                  <span className="truncate">{folder.name}</span>
                </span>
              </button>
            ))}

            {systemFolders.length > 0 && <div className={dividerCls} />}

            <button
              type="button"
              role="menuitem"
              onClick={() => {
                onNavigate({ type: 'recents' });
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Clock className="w-3.5 h-3.5 shrink-0" />
                <span>最近使用</span>
              </span>
            </button>
            <button
              type="button"
              role="menuitem"
              onClick={() => {
                onNavigate({ type: 'favorites' });
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Star className="w-3.5 h-3.5 shrink-0" />
                <span>个人收藏</span>
              </span>
            </button>
            <button
              type="button"
              role="menuitem"
              onClick={() => {
                onNavigate({ type: 'trash' });
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Trash2 className="w-3.5 h-3.5 shrink-0" />
                <span>废纸篓</span>
              </span>
            </button>

            {favoriteFolders.length > 0 && (
              <>
                <div className={dividerCls} />
                <div className="px-2.5 py-1 text-[10.5px] font-semibold uppercase tracking-wide text-neutral-400 dark:text-neutral-500">
                  已收藏目录
                </div>
                {favoriteFolders.map((node) => (
                  <button
                    key={node.id}
                    type="button"
                    role="menuitem"
                    onClick={() => {
                      onOpenVolume({
                        volumeId: node.volumeId,
                        path: node.path ?? STORAGE_ROOT_PATH,
                      });
                      onClose();
                    }}
                    className={itemCls}
                  >
                    <span className="flex items-center gap-2 min-w-0">
                      <Folder className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
                      <span className="truncate">{node.name}</span>
                    </span>
                  </button>
                ))}
              </>
            )}
          </div>
        )}
      </div>

      <div className={dividerCls} />

      {/* Storage Mounts Submenu */}
      <div
        className="relative"
        onMouseEnter={() => setActiveSubmenu('mounts')}
        onMouseLeave={() => setActiveSubmenu((cur) => (cur === 'mounts' ? null : cur))}
      >
        <button
          type="button"
          role="menuitem"
          aria-haspopup="menu"
          aria-expanded={activeSubmenu === 'mounts'}
          onClick={() => setActiveSubmenu((cur) => (cur === 'mounts' ? null : 'mounts'))}
          className={itemCls}
        >
          <span className="flex items-center gap-2">
            <HardDrive className="w-3.5 h-3.5 shrink-0" />
            <span>挂载与存储卷</span>
          </span>
          <span className="flex items-center gap-1.5 shrink-0">
            {remoteVolumes.length > 0 && (
              <span className="text-[10.5px] font-mono tabular-nums opacity-65">
                {mountedRemoteCount}/{remoteVolumes.length}
              </span>
            )}
            <ChevronRight className="w-3.5 h-3.5 opacity-60" />
          </span>
        </button>

        {activeSubmenu === 'mounts' && (
          <div role="menu" aria-label="挂载与存储卷子菜单" className={submenuPanelCls}>
            <button
              type="button"
              role="menuitem"
              onClick={() => {
                onOpenMountModal('nfs');
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Server className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
                <span>挂载 NFS 共享盘…</span>
              </span>
            </button>
            <button
              type="button"
              role="menuitem"
              onClick={() => {
                onOpenMountModal('cloud');
                onClose();
              }}
              className={itemCls}
            >
              <span className="flex items-center gap-2">
                <Cloud className="w-3.5 h-3.5 shrink-0 text-sky-500 dark:text-sky-400 group-hover/item:text-white" />
                <span>挂载云盘存储…</span>
              </span>
            </button>

            {volumes.length > 0 && (
              <>
                <div className={dividerCls} />
                <div className="px-2.5 py-1 text-[10.5px] font-semibold uppercase tracking-wide text-neutral-400 dark:text-neutral-500">
                  存储卷列表
                </div>
                {volumes.map((vol) => {
                  const isDisconnected = vol.connectionState === 'disconnected' || !vol.mounted;
                  const VolIcon =
                    vol.category === 'nfs'
                      ? Server
                      : vol.category === 'cloud'
                        ? Cloud
                        : HardDrive;
                  return (
                    <button
                      key={vol.id}
                      type="button"
                      role="menuitem"
                      onClick={() => {
                        if (isDisconnected && vol.category === 'nfs') {
                          onReconnectVolume(vol.id);
                        } else {
                          onOpenVolume({
                            volumeId: vol.id,
                            path: vol.rootPath ?? STORAGE_ROOT_PATH,
                          });
                        }
                        onClose();
                      }}
                      className={itemCls}
                    >
                      <span className="flex items-center gap-2 min-w-0">
                        <VolIcon className="w-3.5 h-3.5 shrink-0 opacity-80" />
                        <span className="truncate">{vol.name}</span>
                      </span>
                      <span className="flex items-center gap-1 shrink-0">
                        {isDisconnected && vol.category === 'nfs' ? (
                          <RefreshCw className="w-3 h-3 opacity-80" />
                        ) : (
                          <span
                            className={`w-1.5 h-1.5 rounded-full ${
                              vol.connectionState === 'reconnecting'
                                ? 'bg-amber-500 animate-pulse'
                                : isDisconnected
                                  ? 'bg-neutral-400'
                                  : 'bg-emerald-500'
                            }`}
                          />
                        )}
                      </span>
                    </button>
                  );
                })}
              </>
            )}
          </div>
        )}
      </div>

      {/* Transfers Queue */}
      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onOpenTransfers();
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <ArrowDownUp className="w-3.5 h-3.5 shrink-0" />
          <span>传输队列</span>
        </span>
        {activeTransferCount > 0 ? (
          <span className="px-1.5 py-0.5 rounded-[4px] bg-[#007AFF]/12 text-[#007AFF] dark:text-[#66B2FF] group-hover/item:bg-white/20 group-hover/item:text-white text-[10.5px] font-medium tabular-nums">
            {activeTransferCount} 进行中
          </span>
        ) : (
          <span className="text-[11px] opacity-55">空闲</span>
        )}
      </button>

      <div className={dividerCls} />

      {/* Launch at Startup Quick Toggle */}
      <button
        type="button"
        role="menuitemcheckbox"
        aria-checked={trayPreferences.launchAtStartup}
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onToggleLaunchAtStartup();
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <Rocket className="w-3.5 h-3.5 shrink-0" />
          <span>开机自动启动</span>
        </span>
        {trayPreferences.launchAtStartup && <Check className="w-3.5 h-3.5 shrink-0" />}
      </button>

      {/* Close Button Behavior Submenu */}
      <div
        className="relative"
        onMouseEnter={() => setActiveSubmenu('closeAction')}
        onMouseLeave={() => setActiveSubmenu((cur) => (cur === 'closeAction' ? null : cur))}
      >
        <button
          type="button"
          role="menuitem"
          aria-haspopup="menu"
          aria-expanded={activeSubmenu === 'closeAction'}
          onClick={() =>
            setActiveSubmenu((cur) => (cur === 'closeAction' ? null : 'closeAction'))
          }
          className={itemCls}
        >
          <span className="flex items-center gap-2">
            <SlidersHorizontal className="w-3.5 h-3.5 shrink-0" />
            <span>关闭按钮行为</span>
          </span>
          <ChevronRight className="w-3.5 h-3.5 opacity-60 shrink-0" />
        </button>

        {activeSubmenu === 'closeAction' && (
          <div role="menu" aria-label="关闭按钮行为子菜单" className={submenuPanelCls}>
            {closeActionOptions.map((opt) => {
              const selected = trayPreferences.closeAction === opt.id;
              return (
                <button
                  key={opt.id}
                  type="button"
                  role="menuitemradio"
                  aria-checked={selected}
                  onClick={() => {
                    onChangeCloseAction(opt.id);
                    onClose();
                  }}
                  className={itemCls}
                >
                  <span>{opt.label}</span>
                  {selected && <Check className="w-3.5 h-3.5 shrink-0" />}
                </button>
              );
            })}
          </div>
        )}
      </div>

      {/* Updates, Settings & Feedback */}
      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onCheckUpdates();
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <Sparkles className="w-3.5 h-3.5 shrink-0" />
          <span>检查更新</span>
        </span>
        {updateAvailableVersion && (
          <span className="inline-flex items-center gap-1 text-[10.5px] font-medium text-[#007AFF] dark:text-[#66B2FF] group-hover/item:text-white">
            <span className="w-1.5 h-1.5 rounded-full bg-current" />
            <span>v{formatUpdateVersionForDisplay(updateAvailableVersion)}</span>
          </span>
        )}
      </button>

      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onOpenSettings('tray');
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <Settings className="w-3.5 h-3.5 shrink-0" />
          <span>托盘与偏好设置…</span>
        </span>
        <span className="text-[10.5px] font-mono opacity-60">Ctrl+,</span>
      </button>

      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onOpenFeedback();
          onClose();
        }}
        className={itemCls}
      >
        <span className="flex items-center gap-2">
          <MessageSquareText className="w-3.5 h-3.5 shrink-0" />
          <span>意见反馈…</span>
        </span>
      </button>

      <div className={dividerCls} />

      {/* Quit Filer */}
      <button
        type="button"
        role="menuitem"
        onMouseEnter={() => setActiveSubmenu(null)}
        onClick={() => {
          onQuit();
          onClose();
        }}
        className={dangerItemCls}
      >
        <span className="flex items-center gap-2 font-medium">
          <Power className="w-3.5 h-3.5 shrink-0" />
          <span>退出 Filer</span>
        </span>
        {activeTransferCount > 0 && (
          <span className="text-[10.5px] opacity-80 tabular-nums">
            {activeTransferCount} 任务
          </span>
        )}
      </button>
    </div>
  );
};
