import React, { useEffect } from 'react';
import { AlertTriangle, X } from 'lucide-react';
import { ModalOverlay } from './ModalOverlay';

export interface ConfirmDialogProps {
  open: boolean;
  title: string;
  description: string;
  details?: string[];
  confirmLabel?: string;
  cancelLabel?: string;
  destructive?: boolean;
  busy?: boolean;
  onConfirm: () => void;
  onCancel: () => void;
}

export const ConfirmDialog: React.FC<ConfirmDialogProps> = ({
  open,
  title,
  description,
  details,
  confirmLabel = '确认',
  cancelLabel = '取消',
  destructive = true,
  busy = false,
  onConfirm,
  onCancel,
}) => {
  useEffect(() => {
    if (!open) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busy) {
        e.preventDefault();
        onCancel();
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [open, busy, onCancel]);

  if (!open) return null;

  return (
    <ModalOverlay
      onBackdropMouseDown={() => {
        if (!busy) {
          onCancel();
        }
      }}
    >
      <div
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="confirm-dialog-title"
        aria-describedby="confirm-dialog-desc"
        className="w-full max-w-[420px] rounded-[14px] bg-white/98 dark:bg-[#232529]/98 glass-modal-card border border-black/10 dark:border-white/[0.12] shadow-2xl overflow-hidden select-none"
      >
        <div className="px-5 pt-5 pb-4 flex items-start gap-3.5">
          <div
            className={`shrink-0 w-10 h-10 rounded-xl flex items-center justify-center ${
              destructive
                ? 'bg-rose-500/12 text-rose-600 dark:text-rose-400'
                : 'bg-[#007AFF]/12 text-[#007AFF]'
            }`}
          >
            <AlertTriangle className="w-5 h-5" />
          </div>
          <div className="flex-1 min-w-0">
            <div className="flex items-start justify-between gap-2">
              <h2
                id="confirm-dialog-title"
                className="text-[14.5px] font-semibold text-neutral-900 dark:text-neutral-100 leading-snug"
              >
                {title}
              </h2>
              <button
                type="button"
                disabled={busy}
                onClick={onCancel}
                className="p-1 -mr-1 -mt-1 rounded-md text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer disabled:opacity-40"
                aria-label="关闭"
              >
                <X className="w-4 h-4" />
              </button>
            </div>
            <p
              id="confirm-dialog-desc"
              className="mt-1.5 text-[12.5px] text-neutral-600 dark:text-neutral-300 leading-relaxed"
            >
              {description}
            </p>
            {details && details.length > 0 && (
              <div className="mt-3 max-h-[112px] overflow-y-auto rounded-[8px] bg-neutral-100/80 dark:bg-white/[0.05] glass:bg-slate-900/[0.035] border border-neutral-200/70 dark:border-white/[0.07] glass:border-slate-900/[0.09] px-3 py-2 space-y-1">
                {details.slice(0, 6).map((item, idx) => (
                  <div
                    key={`${item}-${idx}`}
                    className="text-[12px] text-neutral-700 dark:text-neutral-200 truncate"
                    title={item}
                  >
                    {item}
                  </div>
                ))}
                {details.length > 6 && (
                  <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400">
                    以及其余 {details.length - 6} 个项目…
                  </div>
                )}
              </div>
            )}
          </div>
        </div>

        <div className="px-5 py-3 bg-neutral-50/90 dark:bg-white/[0.03] glass:bg-slate-900/[0.03] border-t border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-end gap-2">
          <button
            type="button"
            disabled={busy}
            onClick={onCancel}
            className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer disabled:opacity-50"
          >
            {cancelLabel}
          </button>
          <button
            type="button"
            disabled={busy}
            onClick={onConfirm}
            className={`px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium text-white transition-colors cursor-pointer disabled:opacity-50 ${
              destructive
                ? 'bg-rose-600 hover:bg-rose-700'
                : 'bg-[#007AFF] hover:bg-[#0066D6]'
            }`}
          >
            {busy ? '正在处理…' : confirmLabel}
          </button>
        </div>
      </div>
    </ModalOverlay>
  );
};
