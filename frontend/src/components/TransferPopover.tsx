import React, { useEffect, useRef } from 'react';
import {
  AlertCircle,
  ArrowRight,
  Ban,
  CheckCircle2,
  Clock,
  RotateCw,
  Square,
  Trash2,
  X,
} from 'lucide-react';
import { TransferTask } from '../types';
import { formatBytes } from '../utils/format';
import { Tooltip } from './Tooltip';

interface TransferPopoverProps {
  open: boolean;
  tasks: TransferTask[];
  onClose: () => void;
  onClearCompleted: () => void;
  onCancelTask?: (taskId: string) => void;
  onRetryTask?: (taskId: string) => void;
}

export const TransferPopover: React.FC<TransferPopoverProps> = ({
  open,
  tasks,
  onClose,
  onClearCompleted,
  onCancelTask,
  onRetryTask,
}) => {
  const panelRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    const handleOutside = (event: MouseEvent) => {
      const target = event.target;
      if (!(target instanceof Node) || panelRef.current?.contains(target)) return;
      // The toolbar button toggles the queue itself on click.
      if (target instanceof Element && target.closest('[aria-controls="transfer-queue"]')) return;
      onClose();
    };
    const handleEscape = (event: KeyboardEvent) => {
      if (event.key === 'Escape') onClose();
    };
    document.addEventListener('mousedown', handleOutside, true);
    window.addEventListener('keydown', handleEscape);
    return () => {
      document.removeEventListener('mousedown', handleOutside, true);
      window.removeEventListener('keydown', handleEscape);
    };
  }, [open, onClose]);

  if (!open) return null;

  const hasClearable = tasks.some(
    (t) => t.status === 'completed' || t.status === 'failed' || t.status === 'cancelled'
  );

  return (
    <div
      ref={panelRef}
      id="transfer-queue"
      className="absolute top-1 right-2 z-40 flex flex-col w-[372px] max-w-[calc(100%-1rem)] max-h-[calc(100%-0.5rem)] rounded-[12px] bg-white/96 dark:bg-[#23252A]/96 glass-popover backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-2xl overflow-hidden select-none"
    >
      <div className="shrink-0 px-3.5 py-2.5 border-b border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between">
        <span className="text-[12.5px] font-semibold text-neutral-900 dark:text-white">
          跨存储传输队列
        </span>
        <div className="flex items-center gap-1.5">
          {hasClearable && (
            <Tooltip label="清除已结束记录">
              <button
                type="button"
                onClick={onClearCompleted}
                className="p-1 rounded text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
              >
                <Trash2 className="w-3.5 h-3.5" />
              </button>
            </Tooltip>
          )}
          <button
            type="button"
            aria-label="关闭传输队列"
            onClick={onClose}
            className="p-1 rounded text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </div>
      </div>

      <div className="max-h-[340px] overflow-y-auto divide-y divide-neutral-200/70 dark:divide-white/[0.07] glass:divide-slate-900/[0.08]">
        {tasks.length === 0 ? (
          <div className="p-6 text-center text-[12px] text-neutral-500 dark:text-neutral-400">
            暂无正在进行的传输任务。在本地磁盘与 NFS 共享盘之间拖拽或复制粘贴文件即可触发流式传输。
          </div>
        ) : (
          tasks.map((task) => {
            const pct =
              task.status === 'completed'
                ? 100
                : task.totalBytes > 0
                  ? Math.min(100, Math.round((task.transferredBytes / task.totalBytes) * 100))
                  : task.status === 'pending'
                    ? 0
                    : 100;

            const isActive = task.status === 'running' || task.status === 'pending';
            const canRetry = task.status === 'failed' || task.status === 'cancelled';

            const progressBarColor =
              task.status === 'completed'
                ? 'bg-emerald-500'
                : task.status === 'failed'
                  ? 'bg-rose-500'
                  : task.status === 'cancelled'
                    ? 'bg-amber-500'
                    : 'bg-[#007AFF] dark:bg-[#0A84FF]';

            const showItemProgress =
              typeof task.totalItems === 'number' && task.totalItems > 1;

            return (
              <div key={task.id} className="p-3.5 space-y-1.5">
                <div className="flex items-center justify-between gap-2">
                  <div className="flex items-center gap-1.5 min-w-0">
                    <span className="text-[12.5px] font-medium text-neutral-900 dark:text-white truncate">
                      {task.title}
                    </span>
                    {task.operation === 'move' && (
                      <span className="text-[10px] px-1.5 py-0.5 rounded bg-neutral-100 dark:bg-white/[0.08] text-neutral-500 dark:text-neutral-400 shrink-0">
                        移动
                      </span>
                    )}
                  </div>

                  <div className="flex items-center gap-1.5 shrink-0">
                    {task.status === 'completed' && (
                      <span className="inline-flex items-center gap-1 text-[11px] text-emerald-600 dark:text-emerald-400">
                        <CheckCircle2 className="w-3.5 h-3.5" />
                        已完成
                      </span>
                    )}
                    {task.status === 'failed' && (
                      <span className="inline-flex items-center gap-1 text-[11px] text-rose-600 dark:text-rose-400">
                        <AlertCircle className="w-3.5 h-3.5" />
                        失败
                      </span>
                    )}
                    {task.status === 'cancelled' && (
                      <span className="inline-flex items-center gap-1 text-[11px] text-amber-600 dark:text-amber-400">
                        <Ban className="w-3.5 h-3.5" />
                        已取消
                      </span>
                    )}
                    {task.status === 'pending' && (
                      <span className="inline-flex items-center gap-1 text-[11px] text-neutral-500 dark:text-neutral-400">
                        <Clock className="w-3.5 h-3.5" />
                        等待中
                      </span>
                    )}
                    {task.status === 'running' && (
                      <span className="text-[11px] font-mono-tabular text-[#007AFF] dark:text-[#409CFF]">
                        {task.speedLabel || '传输中...'}
                      </span>
                    )}

                    {isActive && onCancelTask && (
                      <Tooltip label="取消传输">
                        <button
                          type="button"
                          onClick={() => onCancelTask(task.id)}
                          className="p-1 rounded text-neutral-400 hover:text-rose-600 dark:hover:text-rose-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
                        >
                          <Square className="w-3 h-3 fill-current" />
                        </button>
                      </Tooltip>
                    )}

                    {canRetry && onRetryTask && (
                      <Tooltip label="重试传输">
                        <button
                          type="button"
                          onClick={() => onRetryTask(task.id)}
                          className="p-1 rounded text-neutral-400 hover:text-[#007AFF] dark:hover:text-[#409CFF] hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
                        >
                          <RotateCw className="w-3.5 h-3.5" />
                        </button>
                      </Tooltip>
                    )}
                  </div>
                </div>

                <div className="flex items-center gap-1.5 text-[11px] text-neutral-500 dark:text-neutral-400 truncate">
                  <span className="truncate">{task.sourceLabel}</span>
                  <ArrowRight className="w-3 h-3 shrink-0 opacity-60" />
                  <span className="truncate">{task.targetLabel}</span>
                </div>

                <div className="h-1.5 w-full rounded-full bg-neutral-200 dark:bg-white/[0.08] overflow-hidden">
                  <div
                    className={`h-full rounded-full transition-all duration-150 ${progressBarColor}`}
                    style={{ width: `${pct}%` }}
                  />
                </div>

                <div className="flex items-center justify-between gap-2 text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                  <span className="truncate">
                    {showItemProgress
                      ? `${task.completedItems ?? 0}/${task.totalItems} 项${task.currentItemName && task.status === 'running' ? ` · ${task.currentItemName}` : ''}`
                      : task.protocolHint}
                  </span>
                  <span className="font-mono-tabular shrink-0">
                    {formatBytes(task.transferredBytes)} / {formatBytes(task.totalBytes)}
                  </span>
                </div>

                {task.status === 'failed' && task.error?.message && (
                  <div className="text-[11px] text-rose-600 dark:text-rose-400 bg-rose-500/8 dark:bg-rose-500/12 rounded px-2 py-1 break-words">
                    {task.error.message}
                  </div>
                )}
              </div>
            );
          })
        )}
      </div>
    </div>
  );
};
