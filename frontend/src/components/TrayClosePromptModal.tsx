import React, { useLayoutEffect, useRef, useState } from 'react';
import {
  AlertTriangle,
  ArrowDownToLine,
  Check,
  Power,
  Settings2,
  X,
} from 'lucide-react';
import { CloseWindowAction } from '../types';
import { ClosePromptReason } from '../utils/tray';
import { formatUpdateVersionForDisplay } from '../utils/updates';
import { ModalOverlay } from './ModalOverlay';
import { Checkbox } from './Checkbox';
import { FilerAppIcon } from './FilerAppIcon';

export type ResolvedCloseChoice = Exclude<CloseWindowAction, 'ask'>;

export interface TrayClosePromptModalProps {
  open: boolean;
  reason: ClosePromptReason;
  appVersion: string;
  initialChoice?: ResolvedCloseChoice;
  defaultRemember?: boolean;
  activeTransferCount?: number;
  mountedRemoteCount?: number;
  busy?: boolean;
  onConfirm: (choice: ResolvedCloseChoice, remember: boolean) => void;
  onOpenTraySettings: () => void;
  onCancel: () => void;
}

export const TrayClosePromptModal: React.FC<TrayClosePromptModalProps> = ({
  open,
  reason,
  appVersion,
  initialChoice = 'minimize_to_tray',
  defaultRemember,
  activeTransferCount = 0,
  mountedRemoteCount = 0,
  busy = false,
  onConfirm,
  onOpenTraySettings,
  onCancel,
}) => {
  const isPostUpdate = reason === 'post_update';
  const [choice, setChoice] = useState<ResolvedCloseChoice>(initialChoice);
  const [remember, setRemember] = useState<boolean>(
    defaultRemember ?? isPostUpdate
  );

  const dialogRef = useRef<HTMLDivElement>(null);
  const radios = useRef<Partial<Record<ResolvedCloseChoice, HTMLButtonElement>>>({});

  useLayoutEffect(() => {
    if (!open) return;
    const previous = document.activeElement;
    (radios.current[initialChoice] ?? dialogRef.current)?.focus();
    return () => {
      const focused = document.activeElement;
      if ((focused === document.body || focused === dialogRef.current || dialogRef.current?.contains(focused)) &&
          previous instanceof HTMLElement && previous.isConnected) {
        previous.focus();
      }
    };
  }, [open, initialChoice]);

  useLayoutEffect(() => {
    if (!open) return;
    setChoice(initialChoice);
    setRemember(defaultRemember ?? isPostUpdate);
  }, [open, initialChoice, defaultRemember, isPostUpdate]);

  const handleDialogKey = (event: React.KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      if (!busy) onCancel();
      return;
    }
    if (event.key !== 'Tab') return;

    const stops = Array.from(event.currentTarget.querySelectorAll<HTMLElement>(
      'button:not([disabled]), input:not([disabled])'
    )).filter((element) => element.tabIndex >= 0);
    const first = stops[0];
    const last = stops.at(-1);
    if (!first || !last) {
      event.preventDefault();
    } else if (event.shiftKey && (document.activeElement === first || document.activeElement === event.currentTarget)) {
      event.preventDefault();
      last.focus();
    } else if (!event.shiftKey && document.activeElement === last) {
      event.preventDefault();
      first.focus();
    }
  };

  if (!open) return null;

  const formattedVersion = formatUpdateVersionForDisplay(appVersion);
  const showTransferWarning = activeTransferCount > 0 && choice === 'exit';
  const showMountHint = !showTransferWarning && mountedRemoteCount > 0 && choice === 'exit';

  const options: Array<{
    id: ResolvedCloseChoice;
    title: string;
    badge?: string;
    description: string;
    icon: React.ReactNode;
    accentClass: string;
  }> = [
    {
      id: 'minimize_to_tray',
      title: '最小化到系统托盘',
      badge: '推荐',
      description: '后台驻留，保持挂载与传输',
      icon: <ArrowDownToLine className="w-4 h-4" />,
      accentClass: 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]',
    },
    {
      id: 'exit',
      title: '直接退出',
      description: '关闭窗口并结束应用进程',
      icon: <Power className="w-4 h-4" />,
      accentClass:
        choice === 'exit' && activeTransferCount > 0
          ? 'bg-rose-500/12 text-rose-600 dark:text-rose-400'
          : 'bg-neutral-200/75 dark:bg-white/[0.09] text-neutral-600 dark:text-neutral-300',
    },
  ];

  return (
    <ModalOverlay
      onBackdropMouseDown={() => {
        if (!busy) {
          onCancel();
        }
      }}
    >
      <div
        ref={dialogRef}
        role="dialog"
        tabIndex={-1}
        onKeyDown={handleDialogKey}
        aria-modal="true"
        aria-labelledby="tray-close-prompt-title"
        aria-describedby="tray-close-prompt-desc"
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-[396px] max-h-[calc(100dvh-2rem)] overflow-y-auto rounded-[14px] bg-white/98 dark:bg-[#232529]/98 glass-modal-card border border-black/10 dark:border-white/[0.12] shadow-2xl text-neutral-900 dark:text-neutral-100 select-none"
      >
        {/* Compact Header */}
        <div className="px-4 pt-4 pb-3 flex items-start gap-3">
          <FilerAppIcon className="w-8 h-8 shrink-0 mt-0.5 drop-shadow-xs" />
          <div className="flex-1 min-w-0">
            <div className="flex items-center justify-between gap-2">
              <div className="flex items-center gap-2 min-w-0">
                <h2
                  id="tray-close-prompt-title"
                  className="text-[14.5px] font-semibold text-neutral-900 dark:text-white leading-snug"
                >
                  关闭 Filer
                </h2>
                {isPostUpdate && (
                  <span className="text-[11px] font-mono tabular-nums text-[#007AFF] dark:text-[#409CFF]">
                    v{formattedVersion}
                  </span>
                )}
              </div>
              <button
                type="button"
                disabled={busy}
                onClick={onCancel}
                aria-label="关闭提示框"
                className="p-1 -mr-1 -mt-1 rounded-md text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/5 dark:hover:bg-white/10 transition-colors cursor-pointer disabled:opacity-40"
              >
                <X className="w-4 h-4" />
              </button>
            </div>
            <p
              id="tray-close-prompt-desc"
              className="mt-0.5 text-[12px] text-neutral-500 dark:text-neutral-400"
            >
              {isPostUpdate ? '更新后首次关闭，请选择默认行为。' : '选择关闭窗口后的处理方式。'}
            </p>
          </div>
        </div>

        {/* Radio Choice Cards */}
        <div
          role="radiogroup"
          aria-label="关闭窗口行为选择"
          className="px-4 pb-3 space-y-2"
        >
          {options.map((opt) => {
            const selected = choice === opt.id;
            return (
              <button
                key={opt.id}
                type="button"
                role="radio"
                aria-checked={selected}
                tabIndex={selected ? 0 : -1}
                ref={(node) => { if (node) radios.current[opt.id] = node; else delete radios.current[opt.id]; }}
                disabled={busy}
                onKeyDown={(event) => {
                  if (!['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(event.key)) return;
                  event.preventDefault();
                  event.stopPropagation();
                  const next = opt.id === 'minimize_to_tray' ? 'exit' : 'minimize_to_tray';
                  setChoice(next);
                  radios.current[next]?.focus();
                }}
                onClick={() => setChoice(opt.id)}
                className={`w-full px-3 py-2.5 rounded-[10px] border text-left flex items-center gap-2.5 transition-all cursor-pointer disabled:opacity-60 ${
                  selected
                    ? 'border-[#007AFF] bg-[#007AFF]/[0.06] dark:bg-[#0A84FF]/[0.12] glass-active-card ring-1 ring-[#007AFF]/25'
                    : 'border-neutral-200/90 dark:border-white/[0.09] glass-surface-control hover:border-neutral-300 dark:hover:border-white/20'
                }`}
              >
                <div
                  className={`w-7 h-7 rounded-[7px] flex items-center justify-center shrink-0 ${opt.accentClass}`}
                >
                  {opt.icon}
                </div>
                <div className="flex-1 min-w-0">
                  <div className="flex items-center gap-1.5">
                    <span className="text-[13px] font-medium text-neutral-900 dark:text-white">
                      {opt.title}
                    </span>
                    {opt.badge && (
                      <span className="px-1.5 py-0.25 rounded-[4px] bg-[#007AFF]/12 dark:bg-[#0A84FF]/22 text-[#007AFF] dark:text-[#66B2FF] text-[10px] font-medium">
                        {opt.badge}
                      </span>
                    )}
                  </div>
                  <p className="text-[11.5px] text-neutral-500 dark:text-neutral-400">
                    {opt.description}
                  </p>
                </div>
                <span
                  aria-hidden="true"
                  className={`w-4 h-4 rounded-full flex items-center justify-center shrink-0 border transition-colors ${
                    selected
                      ? 'bg-[#007AFF] border-[#007AFF] text-white'
                      : 'border-neutral-300 dark:border-white/25 bg-white dark:bg-transparent'
                  }`}
                >
                  {selected && <Check className="w-2.5 h-2.5" strokeWidth={3} />}
                </span>
              </button>
            );
          })}

          {showTransferWarning && (
            <div className="flex items-center gap-2 px-2.5 py-1.5 rounded-[7px] bg-amber-500/10 border border-amber-500/25 text-[11.5px] text-amber-800 dark:text-amber-300">
              <AlertTriangle className="w-3.5 h-3.5 shrink-0 text-amber-600 dark:text-amber-400" />
              <span>当前有 {activeTransferCount} 项传输进行中，退出将中断任务。</span>
            </div>
          )}

          {showMountHint && (
            <div className="flex items-center gap-2 px-2.5 py-1.5 rounded-[7px] bg-neutral-100/90 dark:bg-white/[0.05] glass:bg-slate-900/[0.04] border border-neutral-200/80 dark:border-white/[0.08] text-[11.5px] text-neutral-600 dark:text-neutral-300">
              <AlertTriangle className="w-3.5 h-3.5 shrink-0 text-neutral-500 dark:text-neutral-400" />
              <span>当前有 {mountedRemoteCount} 个远程卷在线，退出将断开连接。</span>
            </div>
          )}

          <div className="pt-0.5">
            <label className="inline-flex items-center gap-2 text-[12px] text-neutral-600 dark:text-neutral-300 cursor-pointer">
              <Checkbox
                checked={remember}
                disabled={busy}
                onChange={(e) => setRemember(e.target.checked)}
              />
              <span>记住选择，下次不再提示</span>
            </label>
          </div>
        </div>

        {/* Footer */}
        <div className="px-4 py-2.5 bg-neutral-50/90 dark:bg-white/[0.03] glass:bg-slate-900/[0.03] border-t border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between gap-3">
          <button
            type="button"
            disabled={busy}
            onClick={onOpenTraySettings}
            className="inline-flex items-center gap-1 text-[12px] text-neutral-500 dark:text-neutral-400 hover:text-[#007AFF] dark:hover:text-[#409CFF] transition-colors cursor-pointer disabled:opacity-40"
          >
            <Settings2 className="w-3.5 h-3.5" />
            <span>托盘设置</span>
          </button>

          <div className="flex items-center gap-2">
            <button
              type="button"
              disabled={busy}
              onClick={onCancel}
              className="px-3 py-1.5 rounded-[7px] text-[12px] font-medium bg-white dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer disabled:opacity-50"
            >
              取消
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => onConfirm(choice, remember)}
              className={`px-3.5 py-1.5 rounded-[7px] text-[12px] font-medium text-white transition-all cursor-pointer disabled:opacity-50 ${
                choice === 'exit' && activeTransferCount > 0
                  ? 'bg-rose-600 hover:bg-rose-700'
                  : 'bg-[#007AFF] hover:bg-[#0066D6] glass-primary-btn'
              }`}
            >
              {busy
                ? '处理中…'
                : choice === 'minimize_to_tray'
                  ? '最小化到托盘'
                  : '退出'}
            </button>
          </div>
        </div>
      </div>
    </ModalOverlay>
  );
};
