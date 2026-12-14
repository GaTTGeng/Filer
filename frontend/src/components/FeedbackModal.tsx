import React, { useEffect, useMemo, useRef, useState } from 'react';
import {
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  File as FileIcon,
  FileText,
  Image as ImageIcon,
  Loader2,
  MessageSquareText,
  Paperclip,
  Send,
  ShieldCheck,
  X,
} from 'lucide-react';
import { formatBytes } from '../utils/format';

export type FeedbackCategory = 'bug' | 'feature' | 'performance' | 'other';

interface FeedbackAttachment {
  id: string;
  file: File;
  previewUrl?: string;
}

interface FeedbackModalProps {
  open: boolean;
  appVersion: string;
  logDirectoryPath?: string;
  onClose: () => void;
  onSubmitted?: (summary: {
    category: FeedbackCategory;
    attachmentCount: number;
    logDays: number;
  }) => void;
}

const MAX_BODY_LENGTH = 2000;
const MAX_ATTACHMENTS = 5;
const AUTO_LOG_DAYS = 3;

const CATEGORY_OPTIONS: Array<{ id: FeedbackCategory; label: string }> = [
  { id: 'bug', label: '问题反馈' },
  { id: 'feature', label: '功能建议' },
  { id: 'performance', label: '性能卡顿' },
  { id: 'other', label: '其他' },
];

function getRecentLogFileNames(days: number): Array<{ name: string; label: string }> {
  const today = new Date();
  const labels = ['今天', '昨天', '前天'];
  const items: Array<{ name: string; label: string }> = [];
  for (let i = 0; i < days; i++) {
    const d = new Date(today.getFullYear(), today.getMonth(), today.getDate() - i);
    const yyyy = d.getFullYear();
    const mm = String(d.getMonth() + 1).padStart(2, '0');
    const dd = String(d.getDate()).padStart(2, '0');
    items.push({
      name: `filer-${yyyy}-${mm}-${dd}.log`,
      label: labels[i] ?? `${mm}/${dd}`,
    });
  }
  return items;
}

export const FeedbackModal: React.FC<FeedbackModalProps> = ({
  open,
  appVersion,
  logDirectoryPath,
  onClose,
  onSubmitted,
}) => {
  const [category, setCategory] = useState<FeedbackCategory>('bug');
  const [content, setContent] = useState('');
  const [contact, setContact] = useState('');
  const [attachments, setAttachments] = useState<FeedbackAttachment[]>([]);
  const [attachmentNotice, setAttachmentNotice] = useState<string | null>(null);
  const [dragActive, setDragActive] = useState(false);
  const [logsExpanded, setLogsExpanded] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [submitted, setSubmitted] = useState(false);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const submitTimerRef = useRef<number | null>(null);
  const attachmentsRef = useRef<FeedbackAttachment[]>([]);
  attachmentsRef.current = attachments;

  const recentLogs = useMemo(() => getRecentLogFileNames(AUTO_LOG_DAYS), []);

  const clearAttachments = () => {
    for (const item of attachmentsRef.current) {
      if (item.previewUrl) URL.revokeObjectURL(item.previewUrl);
    }
    setAttachments([]);
  };

  const resetForm = () => {
    if (submitTimerRef.current !== null) {
      window.clearTimeout(submitTimerRef.current);
      submitTimerRef.current = null;
    }
    clearAttachments();
    setCategory('bug');
    setContent('');
    setContact('');
    setAttachmentNotice(null);
    setDragActive(false);
    setLogsExpanded(false);
    setSubmitting(false);
    setSubmitted(false);
  };

  const handleClose = () => {
    if (submitting) return;
    resetForm();
    onClose();
  };

  useEffect(() => {
    if (!open) return;
    const focusTimer = window.setTimeout(() => textareaRef.current?.focus(), 30);
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !submitting) {
        e.preventDefault();
        resetForm();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => {
      window.clearTimeout(focusTimer);
      window.removeEventListener('keydown', handleKeyDown);
    };
  }, [open, submitting, onClose]);

  useEffect(() => {
    return () => {
      if (submitTimerRef.current !== null) {
        window.clearTimeout(submitTimerRef.current);
      }
      for (const item of attachmentsRef.current) {
        if (item.previewUrl) URL.revokeObjectURL(item.previewUrl);
      }
    };
  }, []);

  if (!open) return null;

  const addFiles = (incoming: FileList | File[]) => {
    const list = Array.from(incoming);
    if (list.length === 0) return;

    const remaining = MAX_ATTACHMENTS - attachments.length;
    if (remaining <= 0) {
      setAttachmentNotice(`最多支持添加 ${MAX_ATTACHMENTS} 个附件`);
      return;
    }

    const accepted = list.slice(0, remaining);
    const nextItems: FeedbackAttachment[] = accepted.map((file, idx) => ({
      id: `${Date.now()}-${idx}-${file.name}`,
      file,
      previewUrl: file.type.startsWith('image/') ? URL.createObjectURL(file) : undefined,
    }));

    setAttachments((prev) => [...prev, ...nextItems]);
    setAttachmentNotice(
      list.length > remaining ? `已达到附件上限，仅保留前 ${MAX_ATTACHMENTS} 个文件` : null
    );
  };

  const handleRemoveAttachment = (id: string) => {
    setAttachments((prev) => {
      const target = prev.find((item) => item.id === id);
      if (target?.previewUrl) URL.revokeObjectURL(target.previewUrl);
      return prev.filter((item) => item.id !== id);
    });
    setAttachmentNotice(null);
  };

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (!content.trim() || submitting) return;

    setSubmitting(true);
    submitTimerRef.current = window.setTimeout(() => {
      submitTimerRef.current = null;
      setSubmitting(false);
      setSubmitted(true);
      onSubmitted?.({
        category,
        attachmentCount: attachments.length,
        logDays: AUTO_LOG_DAYS,
      });
    }, 450);
  };

  const canSubmit = content.trim().length > 0 && !submitting;

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/45 backdrop-blur-xs p-4"
      onClick={handleClose}
      role="dialog"
      aria-modal="true"
      aria-labelledby="feedback-modal-title"
    >
      <div
        className="w-full max-w-[540px] max-h-[calc(100vh-32px)] flex flex-col rounded-[14px] bg-white dark:bg-[#23252A] border border-neutral-200/90 dark:border-white/[0.12] shadow-2xl overflow-hidden text-neutral-800 dark:text-neutral-100"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="shrink-0 flex items-center justify-between px-5 py-3.5 border-b border-neutral-200/80 dark:border-white/[0.08]">
          <div className="flex items-center gap-2.5">
            <div className="w-8 h-8 rounded-[9px] bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] flex items-center justify-center">
              <MessageSquareText className="w-4 h-4" />
            </div>
            <div>
              <h2 id="feedback-modal-title" className="text-[14.5px] font-semibold leading-tight">
                意见反馈
              </h2>
              <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 mt-0.5">
                <span className="font-mono">Filer v{appVersion}</span>
                <span className="mx-1.5">·</span>
                <span>提交时将自动附带最近 {AUTO_LOG_DAYS} 天运行日志</span>
              </div>
            </div>
          </div>
          <button
            type="button"
            aria-label="关闭反馈窗口"
            onClick={handleClose}
            disabled={submitting}
            className="p-1.5 rounded-[7px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] disabled:opacity-40 transition-colors cursor-pointer"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {submitted ? (
          /* Submitted Confirmation View */
          <div className="px-6 py-8 flex flex-col items-center text-center">
            <div className="w-12 h-12 rounded-full bg-emerald-500/12 text-emerald-600 dark:text-emerald-400 flex items-center justify-center mb-3.5">
              <CheckCircle2 className="w-6 h-6" />
            </div>
            <h3 className="text-[15.5px] font-semibold text-neutral-900 dark:text-white">
              感谢您的反馈
            </h3>
            <p className="mt-1.5 text-[12.5px] text-neutral-500 dark:text-neutral-400 max-w-[360px] leading-relaxed">
              您的反馈正文
              {attachments.length > 0 ? `、${attachments.length} 个附件` : ''}
              以及最近 {AUTO_LOG_DAYS} 天的诊断日志已整理完毕，感谢帮助我们持续打磨 Filer。
            </p>
            <button
              type="button"
              onClick={handleClose}
              className="mt-5 px-5 py-1.5 rounded-[8px] bg-[#007AFF] hover:bg-[#0066D6] text-white text-[13px] font-medium transition-colors cursor-pointer"
            >
              完成
            </button>
          </div>
        ) : (
          <form onSubmit={handleSubmit} className="flex flex-col min-h-0">
            {/* Scrollable Body */}
            <div className="flex-1 overflow-y-auto px-5 py-4 space-y-4">
              {/* Feedback Category */}
              <div className="space-y-1.5">
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                  反馈类型
                </label>
                <div
                  role="radiogroup"
                  aria-label="反馈类型"
                  className="grid grid-cols-4 gap-1.5 p-1 rounded-[9px] bg-neutral-100/90 dark:bg-white/[0.05] border border-neutral-200/70 dark:border-white/[0.07]"
                >
                  {CATEGORY_OPTIONS.map((opt) => {
                    const active = category === opt.id;
                    return (
                      <button
                        key={opt.id}
                        type="button"
                        role="radio"
                        aria-checked={active}
                        onClick={() => setCategory(opt.id)}
                        className={`py-1.5 px-2 rounded-[7px] text-[12px] font-medium transition-all cursor-pointer ${
                          active
                            ? 'bg-white dark:bg-[#2F3239] text-[#007AFF] dark:text-[#409CFF] shadow-xs ring-1 ring-black/[0.06] dark:ring-white/[0.1]'
                            : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200'
                        }`}
                      >
                        {opt.label}
                      </button>
                    );
                  })}
                </div>
              </div>

              {/* Feedback Body */}
              <div className="space-y-1.5">
                <div className="flex items-center justify-between">
                  <label
                    htmlFor="feedback-body"
                    className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300"
                  >
                    反馈正文 <span className="text-rose-500">*</span>
                  </label>
                  <span className="text-[11px] font-mono tabular-nums text-neutral-400 dark:text-neutral-500">
                    {content.length} / {MAX_BODY_LENGTH}
                  </span>
                </div>
                <textarea
                  ref={textareaRef}
                  id="feedback-body"
                  rows={5}
                  maxLength={MAX_BODY_LENGTH}
                  value={content}
                  onChange={(e) => setContent(e.target.value)}
                  placeholder="请详细描述遇到的问题、操作步骤或您的改进建议…"
                  className="w-full px-3 py-2.5 rounded-[9px] text-[13px] leading-relaxed bg-neutral-50/70 dark:bg-[#1A1C20] border border-neutral-200/90 dark:border-white/[0.1] text-neutral-900 dark:text-neutral-100 placeholder:text-neutral-400 dark:placeholder:text-neutral-500 focus:outline-none focus:bg-white dark:focus:bg-[#17191D] focus:border-[#007AFF] focus:ring-2 focus:ring-[#007AFF]/15 resize-none transition-colors"
                />
              </div>

              {/* Attachments Uploader */}
              <div className="space-y-2">
                <div className="flex items-center justify-between">
                  <span className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                    添加附件（选填）
                  </span>
                  <span className="text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                    {attachments.length} / {MAX_ATTACHMENTS}
                  </span>
                </div>

                <input
                  ref={fileInputRef}
                  type="file"
                  multiple
                  accept="image/*,.txt,.log,.md,.json,.zip,.pdf"
                  className="hidden"
                  onChange={(e) => {
                    if (e.target.files) addFiles(e.target.files);
                    e.target.value = '';
                  }}
                />

                <div
                  onDragOver={(e) => {
                    e.preventDefault();
                    setDragActive(true);
                  }}
                  onDragLeave={(e) => {
                    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                      setDragActive(false);
                    }
                  }}
                  onDrop={(e) => {
                    e.preventDefault();
                    setDragActive(false);
                    if (e.dataTransfer.files?.length) {
                      addFiles(e.dataTransfer.files);
                    }
                  }}
                  onClick={() => fileInputRef.current?.click()}
                  role="button"
                  tabIndex={0}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' || e.key === ' ') {
                      e.preventDefault();
                      fileInputRef.current?.click();
                    }
                  }}
                  className={`flex items-center justify-center gap-2.5 px-3.5 py-3 rounded-[9px] border border-dashed transition-colors cursor-pointer select-none ${
                    dragActive
                      ? 'border-[#007AFF] bg-[#007AFF]/[0.07] text-[#007AFF] dark:text-[#409CFF]'
                      : 'border-neutral-300/90 dark:border-white/[0.14] bg-neutral-50/50 dark:bg-white/[0.02] hover:border-[#007AFF]/60 hover:bg-neutral-100/60 dark:hover:bg-white/[0.04] text-neutral-500 dark:text-neutral-400'
                  }`}
                >
                  <Paperclip className="w-4 h-4 shrink-0" />
                  <div className="text-[12px]">
                    <span className="font-medium text-neutral-700 dark:text-neutral-200">
                      点击添加附件
                    </span>
                    <span className="mx-1">或拖拽文件至此</span>
                    <span className="text-neutral-400 dark:text-neutral-500">
                      （支持截图、文档、压缩包）
                    </span>
                  </div>
                </div>

                {attachmentNotice && (
                  <p className="text-[11.5px] text-amber-600 dark:text-amber-400">
                    {attachmentNotice}
                  </p>
                )}

                {attachments.length > 0 && (
                  <ul className="space-y-1.5">
                    {attachments.map((item) => {
                      const isImage = item.file.type.startsWith('image/');
                      return (
                        <li
                          key={item.id}
                          className="flex items-center gap-2.5 px-2.5 py-1.5 rounded-[8px] bg-neutral-50 dark:bg-white/[0.04] border border-neutral-200/80 dark:border-white/[0.08]"
                        >
                          {item.previewUrl ? (
                            <img
                              src={item.previewUrl}
                              alt={item.file.name}
                              className="w-7 h-7 rounded-[5px] object-cover shrink-0 border border-black/[0.06] dark:border-white/[0.08]"
                            />
                          ) : (
                            <div className="w-7 h-7 rounded-[5px] bg-[#007AFF]/10 text-[#007AFF] dark:text-[#409CFF] flex items-center justify-center shrink-0">
                              {isImage ? (
                                <ImageIcon className="w-3.5 h-3.5" />
                              ) : (
                                <FileIcon className="w-3.5 h-3.5" />
                              )}
                            </div>
                          )}
                          <div className="min-w-0 flex-1">
                            <div className="text-[12px] font-medium text-neutral-800 dark:text-neutral-100 truncate">
                              {item.file.name}
                            </div>
                            <div className="text-[10.5px] text-neutral-400 dark:text-neutral-500 font-mono tabular-nums">
                              {formatBytes(item.file.size)}
                            </div>
                          </div>
                          <button
                            type="button"
                            aria-label={`移除附件 ${item.file.name}`}
                            onClick={() => handleRemoveAttachment(item.id)}
                            className="p-1 rounded-[5px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
                          >
                            <X className="w-3.5 h-3.5" />
                          </button>
                        </li>
                      );
                    })}
                  </ul>
                )}
              </div>

              {/* Automatic 3-Day Logs Notice Card */}
              <div className="rounded-[10px] border border-[#007AFF]/20 dark:border-[#409CFF]/20 bg-[#007AFF]/[0.045] dark:bg-[#0A84FF]/[0.08] px-3.5 py-2.5">
                <div className="flex items-start gap-2.5">
                  <ShieldCheck className="w-4 h-4 shrink-0 mt-0.5 text-[#007AFF] dark:text-[#409CFF]" />
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-[12px] font-semibold text-neutral-800 dark:text-neutral-100">
                        自动附带最近 {AUTO_LOG_DAYS} 天的诊断日志
                      </span>
                      <button
                        type="button"
                        onClick={() => setLogsExpanded((v) => !v)}
                        className="flex items-center gap-0.5 text-[11px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer shrink-0"
                      >
                        <span>{logsExpanded ? '收起明细' : '查看范围'}</span>
                        {logsExpanded ? (
                          <ChevronUp className="w-3 h-3" />
                        ) : (
                          <ChevronDown className="w-3 h-3" />
                        )}
                      </button>
                    </div>
                    <p className="text-[11.5px] text-neutral-600 dark:text-neutral-300 mt-0.5 leading-relaxed">
                      提交时将自动收集并随反馈一并发送近 {AUTO_LOG_DAYS} 天的应用运行日志，用于快速排查异常（不会包含您的密码或网盘凭据）。
                    </p>

                    {logsExpanded && (
                      <div className="mt-2 pt-2 border-t border-[#007AFF]/15 dark:border-white/[0.08] space-y-1">
                        {recentLogs.map((log) => (
                          <div
                            key={log.name}
                            className="flex items-center justify-between text-[11px] text-neutral-600 dark:text-neutral-300"
                          >
                            <span className="flex items-center gap-1.5 font-mono truncate">
                              <FileText className="w-3 h-3 shrink-0 opacity-70" />
                              <span className="truncate">{log.name}</span>
                            </span>
                            <span className="text-neutral-400 dark:text-neutral-500 shrink-0 ml-2">
                              {log.label}
                            </span>
                          </div>
                        ))}
                        <div className="pt-1 text-[10.5px] font-mono text-neutral-400 dark:text-neutral-500 truncate">
                          目录：{logDirectoryPath || '%LOCALAPPDATA%\\Filer\\logs'}
                        </div>
                      </div>
                    )}
                  </div>
                </div>
              </div>

              {/* Optional Contact */}
              <div className="space-y-1.5">
                <label
                  htmlFor="feedback-contact"
                  className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300"
                >
                  联系方式（选填）
                </label>
                <input
                  id="feedback-contact"
                  type="text"
                  value={contact}
                  onChange={(e) => setContact(e.target.value)}
                  placeholder="邮箱或 GitHub 用户名，便于我们同步处理进度"
                  className="w-full px-3 py-2 rounded-[9px] text-[12.5px] bg-neutral-50/70 dark:bg-[#1A1C20] border border-neutral-200/90 dark:border-white/[0.1] text-neutral-900 dark:text-neutral-100 placeholder:text-neutral-400 dark:placeholder:text-neutral-500 focus:outline-none focus:bg-white dark:focus:bg-[#17191D] focus:border-[#007AFF] focus:ring-2 focus:ring-[#007AFF]/15 transition-colors"
                />
              </div>
            </div>

            {/* Footer */}
            <div className="shrink-0 flex items-center justify-between gap-3 px-5 py-3 bg-neutral-50/80 dark:bg-[#1D1F24] border-t border-neutral-200/80 dark:border-white/[0.08]">
              <span className="text-[11.5px] text-neutral-500 dark:text-neutral-400 truncate">
                提交将包含近 {AUTO_LOG_DAYS} 天日志
                {attachments.length > 0 ? ` · ${attachments.length} 个附件` : ''}
              </span>
              <div className="flex items-center gap-2 shrink-0">
                <button
                  type="button"
                  onClick={handleClose}
                  disabled={submitting}
                  className="px-3.5 py-1.5 rounded-[8px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-200 bg-white dark:bg-white/[0.08] border border-neutral-200/90 dark:border-white/[0.12] hover:bg-neutral-100 dark:hover:bg-white/[0.14] disabled:opacity-40 transition-colors cursor-pointer"
                >
                  取消
                </button>
                <button
                  type="submit"
                  disabled={!canSubmit}
                  className="flex items-center gap-1.5 px-4 py-1.5 rounded-[8px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] disabled:opacity-45 disabled:pointer-events-none transition-colors cursor-pointer"
                >
                  {submitting ? (
                    <>
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                      <span>正在提交…</span>
                    </>
                  ) : (
                    <>
                      <Send className="w-3.5 h-3.5" />
                      <span>提交反馈</span>
                    </>
                  )}
                </button>
              </div>
            </div>
          </form>
        )}
      </div>
    </div>
  );
};
