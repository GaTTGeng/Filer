import React, { useEffect } from 'react';
import {
  AlertCircle,
  CheckCircle2,
  Download,
  ExternalLink,
  FlaskConical,
  FolderOpen,
  Loader2,
  RefreshCw,
  ShieldCheck,
  Sparkles,
  X,
} from 'lucide-react';
import { UpdateCheckResult, UpdateDownloadProgressEvent } from '../types';
import { formatBytes, formatDateTime } from '../utils/format';
import { canRestartUpdate, getUpdateVersionDisplay } from '../utils/updates';
import { ModalOverlay } from './ModalOverlay';
import { HelpTip } from './HelpTip';

const ReleaseNotes = React.lazy(() => import('./ReleaseNotes'));

interface UpdateModalProps {
  open: boolean;
  checking: boolean;
  currentVersion: string;
  checkResult: UpdateCheckResult | null;
  progress: UpdateDownloadProgressEvent | null;
  actionError?: string | null;
  previewUpdatesEnabled?: boolean;
  pendingStableReturn?: boolean;
  onTogglePreviewUpdates?: () => void;
  onClose: () => void;
  onCheckAgain: () => void;
  onDownload: () => void;
  onCancelDownload: () => void;
  onInstall: () => void;
  onReveal: () => void;
  onOpenReleasePage: (url?: string) => void;
  onSkipVersion: (version: string) => void;
}

export const UpdateModal: React.FC<UpdateModalProps> = ({
  open,
  checking,
  currentVersion,
  checkResult,
  progress,
  actionError,
  previewUpdatesEnabled = false,
  pendingStableReturn = false,
  onTogglePreviewUpdates,
  onClose,
  onCheckAgain,
  onDownload,
  onCancelDownload,
  onInstall,
  onReveal,
  onOpenReleasePage,
  onSkipVersion,
}) => {
  useEffect(() => {
    if (!open) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [open, onClose]);

  if (!open) return null;

  const release = checkResult?.release ?? null;
  const hasUpdate = Boolean(checkResult?.updateAvailable && release);
  const installKind = checkResult?.installKind ?? 'portable';
  const installScope = checkResult?.installScope ?? 'portable';
  const isInstalled = installKind === 'installed';
  const canRestart = canRestartUpdate(checkResult);
  const activeProgress =
    release && progress?.version && progress.version === release.version ? progress : null;
  const phase = activeProgress?.phase ?? 'idle';
  const isDownloading = phase === 'downloading' || phase === 'verifying';
  const isInstalling = phase === 'installing';
  const waiting = phase === 'waiting';
  // A progress event can arrive before the host reports whether the package supports restart.
  const isPackageReady = hasUpdate && isInstalled && !waiting && !isDownloading &&
    Boolean(checkResult?.downloadedFilePath);
  const manualReason = installScope === 'machine' && !canRestart
    ? '系统级安装需要管理员确认。请在校验通过后运行安装包，选择“所有用户”覆盖原目录。'
    : checkResult?.manualUpdateReason;
  const errorText =
    actionError || checkResult?.error || (phase === 'error' ? activeProgress?.message : null);
  const isGitHubRelease = Boolean(release?.htmlUrl && /^https:\/\/github\.com\//i.test(release.htmlUrl));
  const isPreviewRelease = Boolean(
    release && (/-release(?:\.g[0-9a-f]{12})?$/i.test(release.version) || /-release(?:\.g[0-9a-f]{12})?$/i.test(release.tagName))
  );

  const currentDisplay = getUpdateVersionDisplay(currentVersion);
  const nextDisplay = release ? getUpdateVersionDisplay(release.version) : null;

  const installBadgeLabel = isInstalled
    ? installScope === 'machine'
      ? '标准安装版（系统级）'
      : '标准安装版（当前用户）'
    : '便携版（Portable）';

  return (
    <ModalOverlay
      role="dialog"
      ariaModal
      ariaLabelledBy="update-modal-title"
      onBackdropClick={onClose}
    >
      <div
        className="w-full max-w-[520px] rounded-[14px] bg-white dark:bg-[#23252A] glass-modal-card border border-neutral-200/90 dark:border-white/[0.12] shadow-2xl overflow-hidden text-neutral-800 dark:text-neutral-100"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="flex items-center justify-between px-5 py-3.5 border-b border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09]">
          <div className="flex items-center gap-2.5">
            <div className="w-8 h-8 rounded-[9px] bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] flex items-center justify-center">
              <Sparkles className="w-4 h-4" />
            </div>
            <div>
              <h2 id="update-modal-title" className="text-[14.5px] font-semibold leading-tight">
                软件更新
              </h2>
              <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 flex items-center gap-2 mt-0.5 flex-wrap">
                <span className="font-mono">当前版本 v{currentDisplay.label}</span>
                <span>·</span>
                <span>{installBadgeLabel}</span>
                {previewUpdatesEnabled ? (
                  <>
                    <span>·</span>
                    <span className="text-amber-600 dark:text-amber-300 font-medium">
                      预览版通道
                    </span>
                  </>
                ) : pendingStableReturn ? (
                  <>
                    <span>·</span>
                    <span className="text-[#007AFF] dark:text-[#409CFF] font-medium">
                      待切回正式版
                    </span>
                  </>
                ) : null}
              </div>
              {currentDisplay.shortCommit && (
                <div className="mt-0.5 font-mono text-[10.5px] text-neutral-500 dark:text-neutral-400" title={currentVersion}>
                  提交 {currentDisplay.shortCommit}
                </div>
              )}
            </div>
          </div>
          <button
            type="button"
            aria-label="关闭更新窗口"
            onClick={onClose}
            className="p-1.5 rounded-[7px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {/* Body */}
        <div className="px-5 py-4 space-y-4">
          {onTogglePreviewUpdates && (
            <div
              className={`rounded-[10px] border px-3.5 py-2.5 flex items-center justify-between gap-3 ${
                previewUpdatesEnabled
                  ? 'border-amber-300/70 dark:border-amber-400/25 bg-amber-50/75 dark:bg-amber-500/[0.09]'
                  : 'border-neutral-200/80 dark:border-white/[0.08] glass-surface-control bg-neutral-50/80 dark:bg-white/[0.03]'
              }`}
            >
              <div className="flex items-center gap-2.5 min-w-0">
                <FlaskConical
                  className={`w-4 h-4 shrink-0 ${
                    previewUpdatesEnabled
                      ? 'text-amber-600 dark:text-amber-400'
                      : 'text-neutral-400 dark:text-neutral-500'
                  }`}
                />
                <div className="text-[12.5px] font-medium text-neutral-800 dark:text-neutral-100 flex items-center gap-1.5 min-w-0">
                  <span>预览版更新</span>
                  <HelpTip
                    text={
                      previewUpdatesEnabled
                        ? '优先获取最新预览版更新，关闭后将在下一次正式版发布时切回正式通道。'
                        : pendingStableReturn
                          ? '已关闭预览版更新，将在下一次正式版发布时切回正式通道。'
                          : '开启后检查并下载最新预览版，不会自动重启。'
                    }
                  />
                  <span className="text-[10.5px] font-normal text-neutral-500 dark:text-neutral-400">
                    {previewUpdatesEnabled ? '预览通道' : '正式通道'}
                  </span>
                </div>
              </div>
              <button
                type="button"
                role="switch"
                aria-label="切换预览版更新通道"
                aria-checked={previewUpdatesEnabled}
                onClick={onTogglePreviewUpdates}
                disabled={isInstalling}
                className={`w-8 h-[18px] rounded-full p-0.5 transition-colors flex items-center shrink-0 cursor-pointer ${
                  previewUpdatesEnabled
                    ? 'bg-amber-500 justify-end'
                    : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                }`}
              >
                <span className="w-3.5 h-3.5 rounded-full bg-white shadow-xs" />
              </button>
            </div>
          )}

          {checking ? (
            <div className="py-8 flex flex-col items-center justify-center gap-2.5 text-neutral-500 dark:text-neutral-400">
              <Loader2 className="w-6 h-6 animate-spin text-[#007AFF]" />
              <div className="text-[13px]">
                {previewUpdatesEnabled
                  ? '正在检查最新预览版...'
                  : '正在检查远程最新版本...'}
              </div>
            </div>
          ) : errorText && !hasUpdate ? (
            <div className="rounded-[10px] border border-rose-200 dark:border-rose-500/30 bg-rose-50/70 dark:bg-rose-500/[0.08] p-3.5 flex items-start gap-2.5 text-[12.5px] text-rose-700 dark:text-rose-300">
              <AlertCircle className="w-4 h-4 shrink-0 mt-0.5" />
              <div className="space-y-1">
                <div className="font-medium">检查更新失败</div>
                <div className="opacity-90">{errorText}</div>
              </div>
            </div>
          ) : hasUpdate && release && nextDisplay ? (
            <>
              {/* Version comparison banner */}
              <div
                className={`rounded-[10px] border px-4 py-3 flex items-center justify-between gap-3 ${
                  isPreviewRelease
                    ? 'bg-amber-500/[0.08] dark:bg-amber-400/[0.11] border-amber-500/25'
                    : 'bg-[#007AFF]/[0.07] dark:bg-[#0A84FF]/[0.12] border-[#007AFF]/20'
                }`}
              >
                <div>
                  <div className="text-[13.5px] font-semibold text-neutral-900 dark:text-white flex items-center gap-2">
                    <span title={release.tagName}>发现新版本 {`v${nextDisplay.label}`}</span>
                    {isPreviewRelease && (
                      <span className="px-1.5 py-0.5 rounded-[4px] text-[10px] font-semibold leading-none bg-amber-500/20 text-amber-800 dark:text-amber-200">
                        预览版
                      </span>
                    )}
                  </div>
                  {nextDisplay.shortCommit && (
                    <div className="mt-0.5 font-mono text-[11.5px] text-neutral-500 dark:text-neutral-400" title={release.tagName}>
                      提交 {nextDisplay.shortCommit}
                    </div>
                  )}
                  <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 mt-0.5 flex items-center gap-2 flex-wrap">
                    {currentDisplay.label !== nextDisplay.label && (
                      <span className="font-mono">v{currentDisplay.label} → v{nextDisplay.label}</span>
                    )}
                    {release.publishedAtUtc && <span>发布于 {formatDateTime(release.publishedAtUtc)}</span>}
                    {release.installerAsset?.sizeBytes ? <span>{formatBytes(release.installerAsset.sizeBytes)}</span> : null}
                  </div>
                </div>
                <button
                  type="button"
                  onClick={() => onOpenReleasePage(release.htmlUrl)}
                  className="inline-flex items-center gap-1 text-[12px] text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer shrink-0"
                >
                  <span>{isGitHubRelease ? 'GitHub' : '发布页'}</span>
                  <ExternalLink className="w-3.5 h-3.5" />
                </button>
              </div>

              {/* Release notes */}
              <div>
                <div className="text-[12px] font-medium text-neutral-500 dark:text-neutral-400 mb-1.5">
                  更新说明（Release Notes）
                </div>
                <div
                  role="region"
                  aria-label="更新说明"
                  className="min-w-0 max-w-full max-h-52 overflow-x-hidden overflow-y-auto [overflow-wrap:anywhere] select-text space-y-2 rounded-[9px] bg-neutral-50 dark:bg-[#191B1F] glass:bg-slate-900/[0.03] border border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.1] p-3 text-[12.5px] leading-relaxed text-neutral-700 dark:text-neutral-200"
                >
                  {release.releaseNotes.trim() ? (
                    <React.Suspense fallback="正在加载更新说明...">
                      <ReleaseNotes text={release.releaseNotes} onOpenReleasePage={onOpenReleasePage} />
                    </React.Suspense>
                  ) : (
                    '此版本未提供详细变更说明。'
                  )}
                </div>
              </div>

              {/* Portable notice */}
              {!isInstalled && (
                <div className="rounded-[9px] bg-amber-50/80 dark:bg-amber-500/[0.1] border border-amber-200/80 dark:border-amber-400/25 px-3.5 py-2.5 text-[12px] text-amber-800 dark:text-amber-200">
                  当前为便携版（Portable），请前往 Release 页面下载新版压缩包并解压替换；您的个人配置保存在{' '}
                  <code className="font-mono">%LOCALAPPDATA%\Filer</code>，不会丢失。
                </div>
              )}

              {isInstalled && (manualReason || checkResult?.restartInterrupted) && (
                <div role="status" className="rounded-[9px] bg-amber-50/80 dark:bg-amber-500/10 px-3.5 py-2.5 text-[12px] text-amber-800 dark:text-amber-200">
                  {manualReason || '上次更新未完成，已保留原版本。本次不会在退出时应用，请手动重试。'}
                </div>
              )}

              {/* Download / Verify progress */}
              {(isDownloading || isInstalling || waiting || isPackageReady) && (
                <div className="rounded-[9px] bg-neutral-50 dark:bg-[#191B1F] glass:bg-slate-900/[0.03] border border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.1] p-3 space-y-2">
                  <div className="flex items-center justify-between text-[12px]">
                    <span className="flex items-center gap-1.5 font-medium">
                      {isPackageReady && !isInstalling ? (
                        <>
                          <ShieldCheck className="w-4 h-4 text-emerald-500" />
                          <span>SHA256 校验通过，已准备就绪</span>
                        </>
                      ) : (
                        <>
                          <Loader2 className="w-3.5 h-3.5 animate-spin text-[#007AFF]" />
                          <span>{activeProgress?.message || '正在处理更新...'}</span>
                        </>
                      )}
                    </span>
                    <span className="font-mono tabular-nums text-neutral-500 dark:text-neutral-400">
                      {activeProgress?.totalBytes
                        ? `${formatBytes(activeProgress.bytesReceived)} / ${formatBytes(activeProgress.totalBytes)} (${Math.round(activeProgress.percent)}%)`
                        : `${Math.round(activeProgress?.percent ?? (isPackageReady ? 100 : 0))}%`}
                    </span>
                  </div>
                  <div className="h-1.5 w-full rounded-full bg-neutral-200 dark:bg-white/[0.1] overflow-hidden">
                    <div
                      className={`h-full transition-all duration-150 rounded-full ${
                        isPackageReady ? 'bg-emerald-500' : 'bg-[#007AFF]'
                      }`}
                      style={{
                        width: `${Math.min(100, Math.max(0, isPackageReady ? 100 : (activeProgress?.percent ?? 0)))}%`,
                      }}
                    />
                  </div>
                </div>
              )}

              {isPackageReady && canRestart && !isInstalling && !waiting && checkResult?.applyOnExitSupported && !checkResult.restartInterrupted && (
                <p className="text-[12px] text-neutral-500 dark:text-neutral-400">
                  可立即重启更新，也可继续使用。正常退出后会在后台更新，不会重新打开 Filer。
                </p>
              )}

              {/* Inline error during download/install */}
              {errorText && (
                <div className="rounded-[9px] border border-rose-200 dark:border-rose-500/30 bg-rose-50/70 dark:bg-rose-500/[0.08] p-3 flex items-start gap-2 text-[12px] text-rose-700 dark:text-rose-300">
                  <AlertCircle className="w-4 h-4 shrink-0 mt-0.5" />
                  <span>{errorText}</span>
                </div>
              )}
            </>
          ) : (
            <div className="py-6 flex flex-col items-center justify-center gap-2 text-center">
              <CheckCircle2 className="w-8 h-8 text-emerald-500" />
              <div className="text-[14px] font-medium">{pendingStableReturn ? '正在等待下一次正式版发布' : '当前已是最新版本'}</div>
              <div className="text-[12px] text-neutral-500 dark:text-neutral-400">
                {previewUpdatesEnabled
                  ? `Filer v${currentDisplay.label} 已与远程最新预览版保持同步。`
                  : pendingStableReturn
                    ? '已关闭预览版更新，下一次正式版发布时将自动检查更新。'
                    : `Filer v${currentDisplay.label} 已与远程最新正式版保持同步。`}
              </div>
            </div>
          )}
        </div>

        {/* Footer */}
        <div className="px-5 py-3 bg-neutral-50/80 dark:bg-[#1C1E22] glass:bg-slate-900/[0.03] border-t border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            {hasUpdate && release && !isDownloading && !isInstalling && !waiting && !pendingStableReturn && (
              <button
                type="button"
                onClick={() => onSkipVersion(release.version)}
                className="px-2.5 py-1.5 rounded-[7px] text-[12px] text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-100 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] glass:hover:bg-slate-900/[0.06] transition-colors cursor-pointer"
              >
                跳过此版本
              </button>
            )}
            {!hasUpdate && !checking && (
              <button
                type="button"
                onClick={onCheckAgain}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] glass-surface-control hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                <RefreshCw className="w-3.5 h-3.5" />
                <span>重新检查</span>
              </button>
            )}
          </div>

          <div className="flex items-center gap-2">
            {isDownloading || waiting ? (
              <button
                type="button"
                onClick={onCancelDownload}
                className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] glass-surface-control hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                {waiting ? '取消本次安装' : '取消下载'}
              </button>
            ) : (
              <button
                type="button"
                onClick={onClose}
                className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] glass-surface-control hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                {hasUpdate ? '稍后提醒' : '关闭'}
              </button>
            )}

            {hasUpdate && release && !checking && !waiting && (
              isInstalled ? (
                isPackageReady ? (
                  <button
                    type="button"
                    disabled={isInstalling}
                    onClick={canRestart ? onInstall : onReveal}
                    className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-emerald-600 hover:bg-emerald-700 disabled:opacity-50 text-white transition-colors cursor-pointer"
                  >
                    {isInstalling ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : canRestart ? (
                      <ShieldCheck className="w-3.5 h-3.5" />
                    ) : (
                      <FolderOpen className="w-3.5 h-3.5" />
                    )}
                    <span>{isInstalling ? '正在重启…' : canRestart ? '重启更新' : '在资源管理器中显示安装包'}</span>
                  </button>
                ) : (
                  <button
                    type="button"
                    disabled={isDownloading}
                    onClick={onDownload}
                    className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] disabled:opacity-50 text-white transition-colors cursor-pointer"
                  >
                    {isDownloading ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : (
                      <Download className="w-3.5 h-3.5" />
                    )}
                    <span>{isDownloading ? '下载中...' : '下载更新'}</span>
                  </button>
                )
              ) : (
                <button
                  type="button"
                  onClick={() => onOpenReleasePage(release.htmlUrl)}
                  className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
                >
                  <ExternalLink className="w-3.5 h-3.5" />
                  <span>前往 Release 页面下载</span>
                </button>
              )
            )}
          </div>
        </div>
      </div>
    </ModalOverlay>
  );
};
