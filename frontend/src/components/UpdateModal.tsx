import React, { useEffect } from 'react';
import {
  AlertCircle,
  CheckCircle2,
  Download,
  ExternalLink,
  Loader2,
  RefreshCw,
  ShieldCheck,
  Sparkles,
  X,
} from 'lucide-react';
import { UpdateCheckResult, UpdateDownloadProgressEvent } from '../types';
import { formatBytes, formatDateTime } from '../utils/format';

const ReleaseNotes = React.lazy(() => import('./ReleaseNotes'));

interface UpdateModalProps {
  open: boolean;
  checking: boolean;
  currentVersion: string;
  checkResult: UpdateCheckResult | null;
  progress: UpdateDownloadProgressEvent | null;
  actionError?: string | null;
  onClose: () => void;
  onCheckAgain: () => void;
  onDownload: () => void;
  onCancelDownload: () => void;
  onInstall: () => void;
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
  onClose,
  onCheckAgain,
  onDownload,
  onCancelDownload,
  onInstall,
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
  const activeProgress =
    release && progress?.version && progress.version === release.version ? progress : null;
  const phase = activeProgress?.phase ?? 'idle';
  const isDownloading = phase === 'downloading' || phase === 'verifying';
  const isInstalling = phase === 'installing';
  const isReadyToInstall =
    hasUpdate &&
    isInstalled &&
    (phase === 'ready' || Boolean(checkResult?.downloadedFilePath));
  const errorText =
    actionError || checkResult?.error || (phase === 'error' ? activeProgress?.message : null);
  const isGitHubRelease = Boolean(release?.htmlUrl && /^https:\/\/github\.com\//i.test(release.htmlUrl));

  const installBadgeLabel = isInstalled
    ? installScope === 'machine'
      ? '标准安装版（系统级）'
      : '标准安装版（当前用户）'
    : '便携版（Portable）';

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/45 backdrop-blur-xs p-4"
      onClick={onClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="update-modal-title"
    >
      <div
        className="w-full max-w-[520px] rounded-[14px] bg-white dark:bg-[#23252A] border border-neutral-200/90 dark:border-white/[0.12] shadow-2xl overflow-hidden text-neutral-800 dark:text-neutral-100"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="flex items-center justify-between px-5 py-3.5 border-b border-neutral-200/80 dark:border-white/[0.08]">
          <div className="flex items-center gap-2.5">
            <div className="w-8 h-8 rounded-[9px] bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] flex items-center justify-center">
              <Sparkles className="w-4 h-4" />
            </div>
            <div>
              <h2 id="update-modal-title" className="text-[14.5px] font-semibold leading-tight">
                软件更新
              </h2>
              <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 flex items-center gap-2 mt-0.5">
                <span className="font-mono">当前版本 v{currentVersion}</span>
                <span>·</span>
                <span>{installBadgeLabel}</span>
              </div>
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
          {checking ? (
            <div className="py-8 flex flex-col items-center justify-center gap-2.5 text-neutral-500 dark:text-neutral-400">
              <Loader2 className="w-6 h-6 animate-spin text-[#007AFF]" />
              <div className="text-[13px]">正在检查远程最新版本...</div>
            </div>
          ) : errorText && !hasUpdate ? (
            <div className="rounded-[10px] border border-rose-200 dark:border-rose-500/30 bg-rose-50/70 dark:bg-rose-500/[0.08] p-3.5 flex items-start gap-2.5 text-[12.5px] text-rose-700 dark:text-rose-300">
              <AlertCircle className="w-4 h-4 shrink-0 mt-0.5" />
              <div className="space-y-1">
                <div className="font-medium">检查更新失败</div>
                <div className="opacity-90">{errorText}</div>
              </div>
            </div>
          ) : hasUpdate && release ? (
            <>
              {/* Version comparison banner */}
              <div className="rounded-[10px] bg-[#007AFF]/[0.07] dark:bg-[#0A84FF]/[0.12] border border-[#007AFF]/20 px-4 py-3 flex items-center justify-between gap-3">
                <div>
                  <div className="text-[13.5px] font-semibold text-neutral-900 dark:text-white">
                    发现新版本 {release.tagName}
                  </div>
                  <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 mt-0.5 flex items-center gap-2">
                    <span className="font-mono">
                      v{currentVersion} → v{release.version}
                    </span>
                    {release.publishedAtUtc && (
                      <>
                        <span>·</span>
                        <span>发布于 {formatDateTime(release.publishedAtUtc)}</span>
                      </>
                    )}
                    {release.installerAsset?.sizeBytes ? (
                      <>
                        <span>·</span>
                        <span>{formatBytes(release.installerAsset.sizeBytes)}</span>
                      </>
                    ) : null}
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
                  className="min-w-0 max-w-full max-h-52 overflow-x-hidden overflow-y-auto [overflow-wrap:anywhere] select-text space-y-2 rounded-[9px] bg-neutral-50 dark:bg-[#191B1F] border border-neutral-200/80 dark:border-white/[0.08] p-3 text-[12.5px] leading-relaxed text-neutral-700 dark:text-neutral-200"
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

              {/* Download / Verify progress */}
              {(isDownloading || isInstalling || isReadyToInstall) && (
                <div className="rounded-[9px] bg-neutral-50 dark:bg-[#191B1F] border border-neutral-200/80 dark:border-white/[0.08] p-3 space-y-2">
                  <div className="flex items-center justify-between text-[12px]">
                    <span className="flex items-center gap-1.5 font-medium">
                      {isReadyToInstall && !isInstalling ? (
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
                        : `${Math.round(activeProgress?.percent ?? (isReadyToInstall ? 100 : 0))}%`}
                    </span>
                  </div>
                  <div className="h-1.5 w-full rounded-full bg-neutral-200 dark:bg-white/[0.1] overflow-hidden">
                    <div
                      className={`h-full transition-all duration-150 rounded-full ${
                        isReadyToInstall ? 'bg-emerald-500' : 'bg-[#007AFF]'
                      }`}
                      style={{
                        width: `${Math.min(100, Math.max(0, isReadyToInstall ? 100 : (activeProgress?.percent ?? 0)))}%`,
                      }}
                    />
                  </div>
                </div>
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
              <div className="text-[14px] font-medium">当前已是最新版本</div>
              <div className="text-[12px] text-neutral-500 dark:text-neutral-400">
                Filer v{currentVersion} 已与远程最新正式版保持同步。
              </div>
            </div>
          )}
        </div>

        {/* Footer */}
        <div className="px-5 py-3 bg-neutral-50/80 dark:bg-[#1C1E22] border-t border-neutral-200/80 dark:border-white/[0.08] flex items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            {hasUpdate && release && !isDownloading && !isInstalling && (
              <button
                type="button"
                onClick={() => onSkipVersion(release.version)}
                className="px-2.5 py-1.5 rounded-[7px] text-[12px] text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-100 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
              >
                跳过此版本
              </button>
            )}
            {!hasUpdate && !checking && (
              <button
                type="button"
                onClick={onCheckAgain}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                <RefreshCw className="w-3.5 h-3.5" />
                <span>重新检查</span>
              </button>
            )}
          </div>

          <div className="flex items-center gap-2">
            {isDownloading ? (
              <button
                type="button"
                onClick={onCancelDownload}
                className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                取消下载
              </button>
            ) : (
              <button
                type="button"
                onClick={onClose}
                className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium border border-neutral-200 dark:border-white/[0.12] bg-white dark:bg-white/[0.06] hover:bg-neutral-100 dark:hover:bg-white/[0.1] transition-colors cursor-pointer"
              >
                {hasUpdate ? '稍后提醒' : '关闭'}
              </button>
            )}

            {hasUpdate && release && !checking && (
              isInstalled ? (
                isReadyToInstall ? (
                  <button
                    type="button"
                    disabled={isInstalling}
                    onClick={onInstall}
                    className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-emerald-600 hover:bg-emerald-700 disabled:opacity-50 text-white transition-colors cursor-pointer"
                  >
                    {isInstalling ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : (
                      <ShieldCheck className="w-3.5 h-3.5" />
                    )}
                    <span>{isInstalling ? '正在重启安装...' : '立即安装并重启'}</span>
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
    </div>
  );
};
