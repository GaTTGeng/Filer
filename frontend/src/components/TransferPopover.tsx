import React from 'react';
import { CheckCircle2, ArrowRight, X, Trash2 } from 'lucide-react';
import { TransferTask } from '../types';
import { formatBytes } from '../utils/format';
import { Tooltip } from './Tooltip';

interface TransferPopoverProps {
  open: boolean;
  tasks: TransferTask[];
  onClose: () => void;
  onClearCompleted: () => void;
}

export const TransferPopover: React.FC<TransferPopoverProps> = ({
  open,
  tasks,
  onClose,
  onClearCompleted,
}) => {
  if (!open) return null;

  const hasCompleted = tasks.some((t) => t.status === 'completed');

  return (
    <div className="fixed top-[58px] right-5 z-40 w-[348px] rounded-[12px] bg-white/96 dark:bg-[#23252A]/96 backdrop-blur-2xl border border-black/10 dark:border-white/[0.12] shadow-2xl overflow-hidden select-none">
      <div className="px-3.5 py-2.5 border-b border-neutral-200/80 dark:border-white/[0.08] flex items-center justify-between">
        <span className="text-[12.5px] font-semibold text-neutral-900 dark:text-white">
          跨存储传输队列
        </span>
        <div className="flex items-center gap-1.5">
          {hasCompleted && (
            <Tooltip label="清除已完成记录">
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
            onClick={onClose}
            className="p-1 rounded text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </div>
      </div>

      <div className="max-h-[300px] overflow-y-auto divide-y divide-neutral-200/70 dark:divide-white/[0.07]">
        {tasks.length === 0 ? (
          <div className="p-6 text-center text-[12px] text-neutral-500 dark:text-neutral-400">
            暂无正在进行的传输任务。在本地磁盘、云盘与 NFS 共享盘之间拖拽或复制粘贴文件即可触发流式传输。
          </div>
        ) : (
          tasks.map((task) => {
            const pct =
              task.totalBytes > 0
                ? Math.min(100, Math.round((task.transferredBytes / task.totalBytes) * 100))
                : 100;
            return (
              <div key={task.id} className="p-3.5 space-y-1.5">
                <div className="flex items-center justify-between gap-2">
                  <span className="text-[12.5px] font-medium text-neutral-900 dark:text-white truncate">
                    {task.title}
                  </span>
                  {task.status === 'completed' ? (
                    <span className="inline-flex items-center gap-1 text-[11px] text-emerald-600 dark:text-emerald-400 shrink-0">
                      <CheckCircle2 className="w-3.5 h-3.5" />
                      已完成
                    </span>
                  ) : (
                    <span className="text-[11px] font-mono-tabular text-[#007AFF] dark:text-[#409CFF] shrink-0">
                      {task.speedLabel}
                    </span>
                  )}
                </div>

                <div className="flex items-center gap-1.5 text-[11px] text-neutral-500 dark:text-neutral-400 truncate">
                  <span className="truncate">{task.sourceLabel}</span>
                  <ArrowRight className="w-3 h-3 shrink-0 opacity-60" />
                  <span className="truncate">{task.targetLabel}</span>
                </div>

                <div className="h-1.5 w-full rounded-full bg-neutral-200 dark:bg-white/[0.08] overflow-hidden">
                  <div
                    className={`h-full rounded-full transition-all duration-200 ${
                      task.status === 'completed'
                        ? 'bg-emerald-500'
                        : 'bg-[#007AFF] dark:bg-[#0A84FF]'
                    }`}
                    style={{ width: `${pct}%` }}
                  />
                </div>

                <div className="flex items-center justify-between text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                  <span>{task.protocolHint}</span>
                  <span className="font-mono-tabular">
                    {formatBytes(task.transferredBytes)} / {formatBytes(task.totalBytes)}
                  </span>
                </div>
              </div>
            );
          })
        )}
      </div>
    </div>
  );
};
