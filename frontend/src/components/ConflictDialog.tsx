import React, { useEffect, useState } from 'react';
import { Copy, FolderInput, X } from 'lucide-react';
import { ConflictResolution } from '../types';

export interface ConflictDialogProps {
  open: boolean;
  mode: 'copy' | 'cut';
  itemName: string;
  targetFolderName: string;
  remainingCount: number;
  onResolve: (resolution: Exclude<ConflictResolution, 'fail'>, applyToAll: boolean) => void;
  onCancel: () => void;
}

export const ConflictDialog: React.FC<ConflictDialogProps> = ({
  open,
  mode,
  itemName,
  targetFolderName,
  remainingCount,
  onResolve,
  onCancel,
}) => {
  const [applyToAll, setApplyToAll] = useState(false);

  useEffect(() => {
    if (open) {
      setApplyToAll(false);
    }
  }, [open, itemName]);

  useEffect(() => {
    if (!open) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        onCancel();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [open, onCancel]);

  if (!open) return null;

  const actionLabel = mode === 'cut' ? '移动' : '复制';

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/35 backdrop-blur-[2px] p-4"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) {
          onCancel();
        }
      }}
    >
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="conflict-dialog-title"
        className="w-full max-w-[440px] rounded-[14px] bg-white/98 dark:bg-[#232529]/98 border border-black/10 dark:border-white/[0.12] shadow-2xl overflow-hidden select-none"
      >
        <div className="px-5 pt-5 pb-4 flex items-start gap-3.5">
          <div className="shrink-0 w-10 h-10 rounded-xl bg-amber-500/12 text-amber-600 dark:text-amber-400 flex items-center justify-center">
            {mode === 'cut' ? (
              <FolderInput className="w-5 h-5" />
            ) : (
              <Copy className="w-5 h-5" />
            )}
          </div>
          <div className="flex-1 min-w-0">
            <div className="flex items-start justify-between gap-2">
              <h2
                id="conflict-dialog-title"
                className="text-[14.5px] font-semibold text-neutral-900 dark:text-neutral-100"
              >
                目标位置已存在同名项目
              </h2>
              <button
                type="button"
                onClick={onCancel}
                className="p-1 -mr-1 -mt-1 rounded-md text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer"
                aria-label="关闭"
              >
                <X className="w-4 h-4" />
              </button>
            </div>
            <p className="mt-1.5 text-[12.5px] text-neutral-600 dark:text-neutral-300 leading-relaxed">
              正在{actionLabel} <span className="font-medium text-neutral-900 dark:text-neutral-100">「{itemName}」</span> 到{' '}
              <span className="font-medium text-neutral-900 dark:text-neutral-100">「{targetFolderName}」</span>
              ，请选择同名冲突处理方式：
            </p>

            {remainingCount > 0 && (
              <label className="mt-3 flex items-center gap-2 text-[12px] text-neutral-600 dark:text-neutral-300 cursor-pointer">
                <input
                  type="checkbox"
                  checked={applyToAll}
                  onChange={(e) => setApplyToAll(e.target.checked)}
                  className="rounded border-neutral-300 dark:border-white/20 text-[#007AFF] focus:ring-[#007AFF]"
                />
                <span>对剩余 {remainingCount} 个同名冲突全部应用此选择</span>
              </label>
            )}
          </div>
        </div>

        <div className="px-5 py-3 bg-neutral-50/90 dark:bg-white/[0.03] border-t border-neutral-200/80 dark:border-white/[0.08] flex items-center justify-between gap-2">
          <button
            type="button"
            onClick={onCancel}
            className="px-3 py-1.5 rounded-[7px] text-[12.5px] text-neutral-600 dark:text-neutral-300 hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer"
          >
            取消全部
          </button>
          <div className="flex items-center gap-2">
            <button
              type="button"
              onClick={() => onResolve('skip', applyToAll)}
              className="px-3 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              跳过
            </button>
            <button
              type="button"
              onClick={() => onResolve('overwrite', applyToAll)}
              className="px-3 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-amber-600 hover:bg-amber-700 text-white transition-colors cursor-pointer"
            >
              替换
            </button>
            <button
              type="button"
              onClick={() => onResolve('keepBoth', applyToAll)}
              className="px-3 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
            >
              保留两者
            </button>
          </div>
        </div>
      </div>
    </div>
  );
};
