import React, { useEffect, useRef, useState } from 'react';
import {
  X,
  ChevronLeft,
  ChevronRight,
  FolderOpen,
  Copy,
  Check,
  ExternalLink,
  Loader2,
  AlertCircle,
  RotateCw,
} from 'lucide-react';
import { FileNode, FilePreview, StorageVolume } from '../types';
import { filerApi } from '../services/filerApi';
import { formatBytes, formatDateTime, formatPosixMode } from '../utils/format';
import { FileIcon } from './FileIcon';
import { Tooltip } from './Tooltip';
import { ModalOverlay } from './ModalOverlay';

interface QuickLookModalProps {
  node: FileNode | null;
  volume?: StorageVolume;
  isRealLocal?: boolean;
  isRealNfs?: boolean;
  isRealCloud?: boolean;
  canPrev: boolean;
  canNext: boolean;
  onClose: () => void;
  onPrev: () => void;
  onNext: () => void;
  onOpenNode: (node: FileNode) => void;
  onOpenExternal?: (node: FileNode) => void;
}

function CopyPreviewButton({ text }: { text: string }) {
  const [status, setStatus] = useState<'idle' | 'pending' | 'copied' | 'failed'>('idle');

  useEffect(() => {
    if (status !== 'copied' && status !== 'failed') return;
    const timer = window.setTimeout(() => setStatus('idle'), status === 'failed' ? 4000 : 1600);
    return () => window.clearTimeout(timer);
  }, [status]);

  const handleCopyText = async () => {
    setStatus('pending');
    try {
      await navigator.clipboard.writeText(text);
      setStatus('copied');
    } catch {
      // Clipboard access can be missing or denied in an embedded browser.
      setStatus('failed');
    }
  };

  return (
    <button
      type="button"
      onClick={handleCopyText}
      disabled={status === 'pending'}
      className="flex items-center gap-1.5 px-2.5 py-1 rounded-[6px] text-[12px] font-medium bg-black/[0.05] dark:bg-white/[0.08] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.09] dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
    >
      {status === 'copied' ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
      <span aria-live="polite">
        {status === 'copied' ? '已复制' : status === 'failed' ? '复制失败，请手动复制' : '复制内容'}
      </span>
    </button>
  );
}

export const QuickLookModal: React.FC<QuickLookModalProps> = ({
  node,
  volume,
  isRealLocal = false,
  isRealNfs = false,
  isRealCloud = false,
  canPrev,
  canNext,
  onClose,
  onPrev,
  onNext,
  onOpenNode,
  onOpenExternal,
}) => {
  const dialogRef = useRef<HTMLDivElement>(null);
  const isOpen = Boolean(node);
  const [preview, setPreview] = useState<FilePreview | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [reloadNonce, setReloadNonce] = useState(0);
  const [naturalDimensions, setNaturalDimensions] = useState<string | null>(null);
  const activeStreamIdRef = useRef<string | null>(null);
  const isRealHostNode = isRealLocal || isRealNfs || isRealCloud;

  const releaseActiveStream = () => {
    const streamId = activeStreamIdRef.current;
    if (!streamId) return;
    activeStreamIdRef.current = null;
    if (filerApi.isDesktopHost) {
      void filerApi.storage.releasePreview(streamId).catch(() => {
        // Ignore cleanup failures if host closed or stream already evicted.
      });
    }
  };

  useEffect(() => {
    setNaturalDimensions(null);
    setError(null);
    setPreview(null);
    releaseActiveStream();

    if (!node) {
      setLoading(false);
      return;
    }

    const shouldLoadFromHost =
      isRealHostNode &&
      node.kind !== 'folder' &&
      !node.trashed &&
      (filerApi.isDesktopHost || filerApi.isDemoMode);

    if (!shouldLoadFromHost) {
      setLoading(false);
      return;
    }

    let cancelled = false;
    setLoading(true);

    filerApi.storage
      .getPreview({
        volumeId: node.volumeId,
        path: node.path ?? '/',
      })
      .then((result) => {
        if (cancelled) {
          if (result.streamId) {
            void filerApi.storage.releasePreview(result.streamId).catch(() => {});
          }
          return;
        }
        activeStreamIdRef.current = result.streamId ?? null;
        setPreview(result);
        setLoading(false);
      })
      .catch((err: unknown) => {
        if (cancelled) return;
        const message = err instanceof Error ? err.message : '加载预览失败';
        setError(message);
        setLoading(false);
      });

    return () => {
      cancelled = true;
      releaseActiveStream();
    };
  }, [node?.id, node?.modifiedAt, node?.sizeBytes, isRealHostNode, reloadNonce]);

  useEffect(() => {
    if (!isOpen) return;
    const opener = document.activeElement;
    dialogRef.current?.focus({ preventScroll: true });
    return () => {
      if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
    };
  }, [isOpen]);

  useEffect(() => {
    if (!node) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.defaultPrevented) return;
      const target = e.target instanceof Element ? e.target : null;
      if (
        e.key !== 'Escape' &&
        target?.closest('video, audio, input, textarea, select, [contenteditable="true"], [role="slider"]')
      ) return;
      if (e.key === ' ' && target?.closest('button, a[href], [role="button"]')) return;

      if (e.key === 'Escape' || e.key === ' ') {
        e.preventDefault();
        onClose();
      } else if (e.key === 'ArrowLeft' && canPrev) {
        e.preventDefault();
        onPrev();
      } else if (e.key === 'ArrowRight' && canNext) {
        e.preventDefault();
        onNext();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [node, canPrev, canNext, onClose, onPrev, onNext]);

  if (!node) return null;

  const streamUrl =
    preview?.streamId ? filerApi.getPreviewStreamUrl(preview.streamId) : null;
  const effectiveImageUrl =
    preview?.kind === 'image' ? streamUrl ?? node.imageUrl ?? null : node.imageUrl ?? null;
  const effectiveVideoUrl = preview?.kind === 'video' ? streamUrl : null;
  const effectiveAudioUrl = preview?.kind === 'audio' ? streamUrl : null;
  const effectiveTextContent =
    preview?.kind === 'text' ? preview.textContent ?? '' : node.textContent;
  const isTextPreview =
    preview?.kind === 'text' || (!preview && node.textContent !== undefined);
  const canOpenInDefaultApp =
    Boolean(onOpenExternal) && isRealLocal && node.kind !== 'folder' && !node.trashed;
  const displayedDimensions = naturalDimensions ?? node.imageDimensions;

  return (
    <ModalOverlay onBackdropClick={onClose} className="p-6">
      <div
        ref={dialogRef}
        role="dialog"
        aria-modal="true"
        aria-label={`快速预览：${node.name}`}
        tabIndex={-1}
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-3xl max-h-[84vh] rounded-[14px] bg-white/96 dark:bg-[#1E1F23]/96 glass-modal-card backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-2xl flex flex-col overflow-hidden outline-none focus:outline-none focus-visible:outline-none"
      >
        {/* Top bar */}
        <div className="h-[46px] px-4 border-b border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between gap-4 shrink-0">
          <div className="flex items-center gap-2 min-w-0">
            <Tooltip label="关闭预览" shortcut="Esc">
              <button
                type="button"
                aria-label="关闭预览"
                onClick={onClose}
                className="p-1.5 rounded-md text-neutral-500 hover:text-neutral-900 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
              >
                <X className="w-4 h-4" />
              </button>
            </Tooltip>
            <div className="flex items-center gap-0.5 ml-1">
              <Tooltip label="上一个" shortcut="←" disabled={!canPrev}>
                <button
                  type="button"
                  onClick={onPrev}
                  disabled={!canPrev}
                  className="p-1 rounded-md text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-30 cursor-pointer"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
              </Tooltip>
              <Tooltip label="下一个" shortcut="→" disabled={!canNext}>
                <button
                  type="button"
                  onClick={onNext}
                  disabled={!canNext}
                  className="p-1 rounded-md text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-30 cursor-pointer"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </Tooltip>
            </div>
            <span className="ml-2 text-[13.5px] font-semibold text-neutral-900 dark:text-white truncate">
              {node.name}
            </span>
          </div>

          <div className="flex items-center gap-2 shrink-0">
            {isTextPreview && effectiveTextContent !== undefined && effectiveTextContent.length > 0 && (
              <CopyPreviewButton key={node.id} text={effectiveTextContent} />
            )}
            {canOpenInDefaultApp && onOpenExternal && (
              <button
                type="button"
                onClick={() => onOpenExternal(node)}
                className="flex items-center gap-1.5 px-2.5 py-1 rounded-[6px] text-[12px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
              >
                <ExternalLink className="w-3.5 h-3.5" />
                <span>默认程序打开</span>
              </button>
            )}
            {node.kind === 'folder' && (
              <button
                type="button"
                onClick={() => {
                  onClose();
                  onOpenNode(node);
                }}
                className="flex items-center gap-1.5 px-3 py-1 rounded-[6px] text-[12px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
              >
                <FolderOpen className="w-3.5 h-3.5" />
                <span>打开文件夹</span>
              </button>
            )}
          </div>
        </div>

        {/* Content body */}
        <div className="flex-1 min-h-[300px] overflow-auto bg-[#F8F9FA] dark:bg-[#131417] glass:bg-slate-900/[0.03] flex items-center justify-center p-6">
          {loading ? (
            <div className="flex flex-col items-center gap-2.5 text-neutral-500 dark:text-neutral-400">
              <Loader2 className="w-6 h-6 animate-spin text-[#007AFF]" />
              <span className="text-[12.5px]">正在加载预览…</span>
            </div>
          ) : error ? (
            <div className="flex flex-col items-center text-center py-8 max-w-md">
              <AlertCircle className="w-9 h-9 text-amber-500" />
              <p className="mt-3 text-[14px] font-semibold text-neutral-900 dark:text-white">
                无法预览此文件
              </p>
              <p className="mt-1 text-[12.5px] text-neutral-500 dark:text-neutral-400 break-words">
                {error}
              </p>
              <div className="mt-4 flex items-center gap-2">
                <button
                  type="button"
                  onClick={() => setReloadNonce((n) => n + 1)}
                  className="flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] font-medium bg-black/[0.06] dark:bg-white/[0.09] text-neutral-800 dark:text-neutral-100 hover:bg-black/[0.1] dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
                >
                  <RotateCw className="w-3.5 h-3.5" />
                  <span>重试</span>
                </button>
                {canOpenInDefaultApp && onOpenExternal && (
                  <button
                    type="button"
                    onClick={() => onOpenExternal(node)}
                    className="flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
                  >
                    <ExternalLink className="w-3.5 h-3.5" />
                    <span>使用默认程序打开</span>
                  </button>
                )}
              </div>
            </div>
          ) : effectiveImageUrl ? (
            <img
              src={effectiveImageUrl}
              alt={node.name}
              referrerPolicy="no-referrer"
              onLoad={(e) => {
                const { naturalWidth, naturalHeight } = e.currentTarget;
                if (naturalWidth > 0 && naturalHeight > 0) {
                  setNaturalDimensions(`${naturalWidth} × ${naturalHeight}`);
                }
              }}
              onError={() => setError('图片解码或流式加载失败。')}
              className="max-h-[60vh] max-w-full rounded-lg shadow-sm object-contain"
            />
          ) : effectiveVideoUrl ? (
            <video
              key={effectiveVideoUrl}
              src={effectiveVideoUrl}
              controls
              preload="metadata"
              onError={() => setError('视频流加载或编码不受当前 WebView 支持。')}
              className="max-h-[60vh] max-w-full rounded-lg shadow-sm bg-black"
            />
          ) : effectiveAudioUrl ? (
            <div className="w-full max-w-md flex flex-col items-center text-center py-6">
              <FileIcon node={node} size="xl" showThumbnail={false} />
              <p className="mt-4 text-[15px] font-semibold text-neutral-900 dark:text-white break-all">
                {node.name}
              </p>
              <p className="mt-1 text-[12.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                {node.kindLabel} · {formatBytes(node.sizeBytes)}
              </p>
              <audio
                key={effectiveAudioUrl}
                src={effectiveAudioUrl}
                controls
                preload="metadata"
                onError={() => setError('音频流加载或编码不受当前 WebView 支持。')}
                className="w-full mt-5"
              />
            </div>
          ) : isTextPreview ? (
            <div className="w-full h-full flex flex-col gap-2.5 max-h-[60vh]">
              {preview?.truncated && (
                <div className="px-3 py-1.5 rounded-lg bg-amber-500/10 border border-amber-500/25 text-[11.5px] text-amber-800 dark:text-amber-200 flex items-center justify-between gap-2 shrink-0">
                  <span>
                    文件较大，已安全截取前 {formatBytes(preview.bytesRead)} 预览（共 {formatBytes(node.sizeBytes)}）
                  </span>
                  {preview.encoding && (
                    <span className="font-mono opacity-80">{preview.encoding}</span>
                  )}
                </div>
              )}
              {effectiveTextContent && effectiveTextContent.length > 0 ? (
                <pre className="w-full flex-1 min-h-0 overflow-auto p-5 rounded-xl bg-white dark:bg-[#1A1B1F] glass-surface-control border border-neutral-200/80 dark:border-white/[0.08] text-[12.5px] leading-relaxed font-mono text-neutral-800 dark:text-neutral-200 whitespace-pre-wrap break-words">
                  {effectiveTextContent}
                </pre>
              ) : (
                <div className="flex-1 flex items-center justify-center rounded-xl bg-white dark:bg-[#1A1B1F] glass-surface-control border border-neutral-200/80 dark:border-white/[0.08] text-[12.5px] text-neutral-400">
                  （空文本文件）
                </div>
              )}
            </div>
          ) : (
            <div className="flex flex-col items-center text-center py-8">
              <FileIcon node={node} size="xl" showThumbnail={false} />
              <p className="mt-4 text-[15px] font-semibold text-neutral-900 dark:text-white break-all">
                {node.name}
              </p>
              <p className="mt-1 text-[12.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                {node.kindLabel} · {formatBytes(node.sizeBytes)}
              </p>
              {node.symlinkTarget && (
                <p className="mt-2 text-[12px] font-mono text-neutral-600 dark:text-neutral-300">
                  符号链接目标：{node.symlinkTarget}
                </p>
              )}
              {preview?.reason && (
                <p className="mt-2 text-[12px] text-neutral-500 dark:text-neutral-400 max-w-md">
                  {preview.reason}
                </p>
              )}
              {canOpenInDefaultApp && onOpenExternal && (
                <button
                  type="button"
                  onClick={() => onOpenExternal(node)}
                  className="mt-4 flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
                >
                  <ExternalLink className="w-3.5 h-3.5" />
                  <span>使用默认程序打开</span>
                </button>
              )}
            </div>
          )}
        </div>

        {/* Footer metadata bar (clean unboxed text) */}
        <div className="px-4 py-2.5 border-t border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex flex-wrap items-center justify-between gap-3 text-[11.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
          <div className="flex items-center gap-2">
            <span>{volume?.name ?? '本地磁盘'}</span>
            <span aria-hidden="true">·</span>
            <span>{node.kindLabel}</span>
            <span aria-hidden="true">·</span>
            <span>{formatBytes(node.sizeBytes)}</span>
            {displayedDimensions && (
              <>
                <span aria-hidden="true">·</span>
                <span className="font-mono">{displayedDimensions}</span>
              </>
            )}
            {preview?.encoding && (
              <>
                <span aria-hidden="true">·</span>
                <span className="font-mono">{preview.encoding}</span>
              </>
            )}
          </div>
          <div className="flex items-center gap-2 font-mono-tabular">
            {node.posixMode !== undefined && (
              <>
                <span>
                  {formatPosixMode(node.posixMode, node.kind === 'folder', node.kind === 'symlink')}
                </span>
                <span aria-hidden="true">·</span>
              </>
            )}
            <span>修改于 {formatDateTime(node.modifiedAt)}</span>
          </div>
        </div>
      </div>
    </ModalOverlay>
  );
};
