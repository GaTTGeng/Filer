import React from 'react';
import {
  AppWindow,
  BellOff,
  ChevronUp,
  Power,
  RotateCcw,
  Settings,
  X,
} from 'lucide-react';
import { TrayBalloonNotification, TrayPreferences } from '../types';
import { formatUpdateVersionForDisplay } from '../utils/updates';
import { getTrayClickActionLabel } from '../utils/tray';
import { FilerAppIcon } from './FilerAppIcon';
import { TrayContextMenuPosition } from './TrayContextMenu';

interface SystemTrayWidgetProps {
  /** Whether the app is running inside the real Windows WebView2 host */
  isDesktopHost: boolean;
  appVersion: string;
  trayPreferences: TrayPreferences;
  windowHiddenToTray: boolean;
  appExitedInBrowser: boolean;
  activeTransferCount: number;
  mountedRemoteCount: number;
  updateAvailableVersion: string | null;
  balloons: TrayBalloonNotification[];
  onDismissBalloon: (id: string) => void;
  onDisableBalloons: () => void;
  onTrayIconClick: () => void;
  onTrayIconContextMenu: (pos: TrayContextMenuPosition) => void;
  onRestoreWindow: () => void;
  onOpenTraySettings: () => void;
  onRelaunchInBrowser: () => void;
}

export const SystemTrayWidget: React.FC<SystemTrayWidgetProps> = ({
  isDesktopHost,
  appVersion,
  trayPreferences,
  windowHiddenToTray,
  appExitedInBrowser,
  activeTransferCount,
  mountedRemoteCount,
  updateAvailableVersion,
  balloons,
  onDismissBalloon,
  onDisableBalloons,
  onTrayIconClick,
  onTrayIconContextMenu,
  onRestoreWindow,
  onOpenTraySettings,
  onRelaunchInBrowser,
}) => {
  const formattedVersion = formatUpdateVersionForDisplay(appVersion);

  const handleOpenMenuAtElement = (el: HTMLElement | null, fallbackX?: number, fallbackY?: number) => {
    if (el) {
      const rect = el.getBoundingClientRect();
      onTrayIconContextMenu({
        x: fallbackX ?? rect.right - 248,
        y: fallbackY ?? rect.top - 8,
        anchorBottom: true,
      });
      return;
    }
    onTrayIconContextMenu({
      x: fallbackX ?? window.innerWidth - 260,
      y: fallbackY ?? window.innerHeight - 54,
      anchorBottom: true,
    });
  };

  const trayTooltip = `Filer v${formattedVersion} · ${
    activeTransferCount > 0
      ? `正在传输 ${activeTransferCount} 项`
      : mountedRemoteCount > 0
        ? `${mountedRemoteCount} 个远程卷在线`
        : windowHiddenToTray
          ? '后台驻留中'
          : '运行中'
  }\n左键：${getTrayClickActionLabel(trayPreferences.trayClickAction)}\n右键：打开托盘菜单`;

  // Show the simulated bottom-right Windows system tray bar in browser mode (when tray icon is enabled)
  // or whenever the window is hidden to tray in frontend simulation.
  const showFloatingTrayDock =
    !appExitedInBrowser &&
    trayPreferences.showTrayIcon &&
    (!isDesktopHost || windowHiddenToTray);

  return (
    <>
      {/* Hidden-to-Tray Desktop Overlay (Browser / Frontend Simulation) */}
      {windowHiddenToTray && !appExitedInBrowser && (
        <div
          role="region"
          aria-label="Filer 系统托盘后台驻留"
          className="fixed inset-0 z-40 flex flex-col items-center justify-center p-6 bg-[#DCE3EC]/92 dark:bg-[#0D0F13]/94 glass:bg-transparent backdrop-blur-md select-none"
        >
          <div className="w-full max-w-[400px] p-6 rounded-[16px] bg-white/95 dark:bg-[#1E2025]/95 glass-modal-card border border-black/10 dark:border-white/[0.12] shadow-2xl text-center">
            <div className="mx-auto w-14 h-14 rounded-[16px] bg-[#007AFF]/10 dark:bg-[#0A84FF]/14 flex items-center justify-center mb-3.5 relative">
              <FilerAppIcon className="w-10 h-10 drop-shadow-xs" />
              <span
                aria-hidden="true"
                className={`absolute -right-0.5 -bottom-0.5 w-3 h-3 rounded-full ring-2 ring-white dark:ring-[#1E2025] ${
                  activeTransferCount > 0 ? 'bg-[#007AFF] animate-pulse' : 'bg-emerald-500'
                }`}
              />
            </div>

            <h2 className="text-[15.5px] font-semibold text-neutral-900 dark:text-white">
              Filer 正在系统托盘中后台运行
            </h2>
            <p className="mt-1.5 text-[12.5px] text-neutral-500 dark:text-neutral-400 leading-relaxed">
              {activeTransferCount > 0
                ? `正在后台继续 ${activeTransferCount} 项传输任务`
                : mountedRemoteCount > 0 && trayPreferences.keepMountsAliveInTray
                  ? `已保持 ${mountedRemoteCount} 个云盘 / NFS 远程卷在线`
                  : '点击右下角托盘图标可随时恢复主窗口，右键可打开完整托盘菜单。'}
            </p>

            <div className="mt-5 flex items-center justify-center gap-2">
              <button
                type="button"
                onClick={onRestoreWindow}
                className="inline-flex items-center gap-1.5 px-4 py-2 rounded-[8px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] glass-primary-btn text-white transition-all cursor-pointer"
              >
                <AppWindow className="w-3.5 h-3.5" />
                <span>打开主窗口</span>
              </button>
              <button
                type="button"
                onClick={(e) => handleOpenMenuAtElement(e.currentTarget)}
                className="inline-flex items-center gap-1.5 px-3.5 py-2 rounded-[8px] text-[12.5px] font-medium bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14] transition-all cursor-pointer"
              >
                <span>打开托盘菜单</span>
              </button>
            </div>

            <button
              type="button"
              onClick={onOpenTraySettings}
              className="mt-3.5 inline-flex items-center gap-1 text-[11.5px] text-neutral-400 hover:text-[#007AFF] dark:hover:text-[#409CFF] transition-colors cursor-pointer"
            >
              <Settings className="w-3 h-3" />
              <span>更改关闭与托盘设置</span>
            </button>
          </div>
        </div>
      )}

      {/* Browser Exited State Overlay */}
      {appExitedInBrowser && !isDesktopHost && (
        <div
          role="region"
          aria-label="Filer 已退出"
          className="fixed inset-0 z-50 flex flex-col items-center justify-center p-6 bg-[#DCE3EC]/96 dark:bg-[#0D0F13]/96 glass:bg-transparent backdrop-blur-md select-none"
        >
          <div className="w-full max-w-[360px] p-6 rounded-[16px] bg-white/95 dark:bg-[#1E2025]/95 glass-modal-card border border-black/10 dark:border-white/[0.12] shadow-2xl text-center">
            <div className="mx-auto w-12 h-12 rounded-[14px] bg-neutral-100 dark:bg-white/[0.06] flex items-center justify-center mb-3.5 text-neutral-500 dark:text-neutral-400">
              <Power className="w-5 h-5" />
            </div>
            <h2 className="text-[15px] font-semibold text-neutral-900 dark:text-white">
              Filer 已退出
            </h2>
            <p className="mt-1 text-[12.5px] text-neutral-500 dark:text-neutral-400">
              主窗口及系统托盘驻留已关闭（浏览器预览模式）。
            </p>
            <button
              type="button"
              onClick={onRelaunchInBrowser}
              className="mt-5 inline-flex items-center gap-1.5 px-4 py-2 rounded-[8px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] glass-primary-btn text-white transition-all cursor-pointer"
            >
              <RotateCcw className="w-3.5 h-3.5" />
              <span>重新启动 Filer</span>
            </button>
          </div>
        </div>
      )}

      {/* Windows 11-style Tray Balloon Notifications */}
      {balloons.length > 0 && (
        <div
          aria-live="polite"
          className="fixed right-3.5 bottom-14 z-[65] flex flex-col gap-2 w-[316px] max-w-[calc(100vw-28px)] pointer-events-none select-none"
        >
          {balloons.map((item) => (
            <div
              key={item.id}
              role="status"
              className="pointer-events-auto p-3 rounded-[12px] bg-white/96 dark:bg-[#25272C]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-xl flex items-start gap-2.5 animate-dropdown-in"
            >
              <FilerAppIcon className="w-7 h-7 shrink-0 mt-0.5" />
              <div className="flex-1 min-w-0">
                <div className="flex items-start justify-between gap-2">
                  <span className="text-[12.5px] font-semibold text-neutral-900 dark:text-white leading-snug">
                    {item.title}
                  </span>
                  <button
                    type="button"
                    aria-label="关闭通知"
                    onClick={() => onDismissBalloon(item.id)}
                    className="p-0.5 -mr-0.5 -mt-0.5 rounded text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 transition-colors cursor-pointer"
                  >
                    <X className="w-3.5 h-3.5" />
                  </button>
                </div>
                <p className="mt-0.5 text-[11.5px] text-neutral-600 dark:text-neutral-300 leading-relaxed">
                  {item.message}
                </p>
                {item.allowSuppress && (
                  <div className="mt-2 flex items-center gap-3">
                    <button
                      type="button"
                      onClick={() => {
                        onDisableBalloons();
                        onDismissBalloon(item.id);
                      }}
                      className="inline-flex items-center gap-1 text-[11px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 transition-colors cursor-pointer"
                    >
                      <BellOff className="w-3 h-3" />
                      <span>不再显示托盘通知</span>
                    </button>
                  </div>
                )}
              </div>
            </div>
          ))}
        </div>
      )}

      {/* Simulated Windows 11 Taskbar Notification Area Tray Icon */}
      {showFloatingTrayDock && (
        <div
          aria-label="Windows 系统托盘预览"
          className="fixed right-3 bottom-2 z-[60] flex items-center gap-0.5 px-1.5 py-1 rounded-[10px] bg-white/92 dark:bg-[#23252A]/92 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.14] shadow-lg select-none"
        >
          <button
            type="button"
            aria-label="展开托盘右键菜单"
            title="点击打开 Filer 托盘右键菜单"
            onClick={(e) => handleOpenMenuAtElement(e.currentTarget)}
            className="w-6 h-7 rounded-[6px] flex items-center justify-center text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.09] transition-colors cursor-pointer"
          >
            <ChevronUp className="w-3.5 h-3.5" />
          </button>

          <button
            type="button"
            aria-label="Filer 系统托盘图标"
            title={trayTooltip}
            onClick={onTrayIconClick}
            onContextMenu={(e) => {
              e.preventDefault();
              handleOpenMenuAtElement(e.currentTarget, e.clientX, e.clientY);
            }}
            className="relative h-7 px-2 rounded-[7px] flex items-center gap-1.5 hover:bg-black/[0.06] dark:hover:bg-white/[0.1] active:scale-[0.97] transition-all cursor-pointer"
          >
            <span className="relative flex items-center justify-center">
              <FilerAppIcon className="w-4 h-4" />
              <span
                aria-hidden="true"
                className={`absolute -right-0.5 -bottom-0.5 w-1.5 h-1.5 rounded-full ring-1 ring-white dark:ring-[#23252A] ${
                  activeTransferCount > 0
                    ? 'bg-[#007AFF] animate-pulse'
                    : updateAvailableVersion
                      ? 'bg-amber-500'
                      : 'bg-emerald-500'
                }`}
              />
            </span>
            <span className="text-[11.5px] font-medium text-neutral-700 dark:text-neutral-200 hidden sm:inline">
              托盘
            </span>
          </button>
        </div>
      )}
    </>
  );
};
