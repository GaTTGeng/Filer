import React, { useEffect } from 'react';
import { X, ChevronLeft, ChevronRight, FolderOpen, Copy, Check } from 'lucide-react';
import { FileNode, StorageVolume } from '../types';
import { formatBytes, formatDateTime, formatPosixMode } from '../utils/format';
import { FileIcon } from './FileIcon';
import { Tooltip } from './Tooltip';

interface QuickLookModalProps {
  node: FileNode | null;
  volume?: StorageVolume;
  canPrev: boolean;
  canNext: boolean;
  onClose: () => void;
  onPrev: () => void;
  onNext: () => void;
  onOpenNode: (node: FileNode) => void;
}

export const QuickLookModal: React.FC<QuickLookModalProps> = ({
  node,
  volume,
  canPrev,
  canNext,
  onClose,
  onPrev,
  onNext,
  onOpenNode,
}) => {
  const [copied, setCopied] = React.useState(false);

  useEffect(() => {
    if (!node) return;
    const handleKeyDown = (e: KeyboardEvent) => {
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

  const handleCopyText = () => {
    if (!node.textContent) return;
    navigator.clipboard?.writeText(node.textContent);
    setCopied(true);
    setTimeout(() => setCopied(false), 1600);
  };

  return (
    <div
      className="fixed inset-0 z-50 bg-black/45 backdrop-blur-xs flex items-center justify-center p-6"
      onClick={onClose}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-3xl max-h-[84vh] rounded-[14px] bg-white/96 dark:bg-[#1E1F23]/96 backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-2xl flex flex-col overflow-hidden"
      >
        {/* Top bar */}
        <div className="h-[46px] px-4 border-b border-neutral-200/80 dark:border-white/[0.08] flex items-center justify-between gap-4 shrink-0">
          <div className="flex items-center gap-2 min-w-0">
            <Tooltip label="关闭预览" shortcut="Esc">
              <button
                type="button"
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
            {node.textContent && (
              <button
                type="button"
                onClick={handleCopyText}
                className="flex items-center gap-1.5 px-2.5 py-1 rounded-[6px] text-[12px] font-medium bg-black/[0.05] dark:bg-white/[0.08] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.09] dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
              >
                {copied ? <Check className="w-3.5 h-3.5 text-emerald-500" /> : <Copy className="w-3.5 h-3.5" />}
                <span>{copied ? '已复制' : '复制内容'}</span>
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
        <div className="flex-1 min-h-[300px] overflow-auto bg-[#F8F9FA] dark:bg-[#131417] flex items-center justify-center p-6">
          {node.imageUrl ? (
            <img
              src={node.imageUrl}
              alt={node.name}
              referrerPolicy="no-referrer"
              className="max-h-[60vh] max-w-full rounded-lg shadow-sm object-contain"
            />
          ) : node.textContent ? (
            <pre className="w-full h-full max-h-[60vh] overflow-auto p-5 rounded-xl bg-white dark:bg-[#1A1B1F] border border-neutral-200/80 dark:border-white/[0.08] text-[12.5px] leading-relaxed font-mono text-neutral-800 dark:text-neutral-200 whitespace-pre-wrap">
              {node.textContent}
            </pre>
          ) : (
            <div className="flex flex-col items-center text-center py-8">
              <FileIcon node={node} size="xl" showThumbnail={false} />
              <p className="mt-4 text-[15px] font-semibold text-neutral-900 dark:text-white">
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
            </div>
          )}
        </div>

        {/* Footer metadata bar (clean unboxed text) */}
        <div className="px-4 py-2.5 border-t border-neutral-200/80 dark:border-white/[0.08] flex flex-wrap items-center justify-between gap-3 text-[11.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
          <div className="flex items-center gap-2">
            <span>{volume?.name ?? '本地磁盘'}</span>
            <span aria-hidden="true">·</span>
            <span>{node.kindLabel}</span>
            <span aria-hidden="true">·</span>
            <span>{formatBytes(node.sizeBytes)}</span>
            {node.imageDimensions && (
              <>
                <span aria-hidden="true">·</span>
                <span className="font-mono">{node.imageDimensions}</span>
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
    </div>
  );
};
