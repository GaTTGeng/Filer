import React, { useEffect, useRef, useState } from 'react';
import {
  CheckCircle2,
  File as FileIcon,
  Image as ImageIcon,
  Loader2,
  MessageSquareText,
  Paperclip,
  Send,
  ShieldCheck,
  X,
} from 'lucide-react';
import {
  checkAttachments,
  MAX_ATTACHMENTS,
  submitFeedback,
  type FeedbackCategory,
  type FeedbackReceipt,
} from '../services/feedback';
import { formatBytes } from '../utils/format';
import { getUpdateVersionDisplay } from '../utils/updates';
import { Checkbox } from './Checkbox';
import { ModalOverlay } from './ModalOverlay';
import { HelpTip } from './HelpTip';

interface FeedbackAttachment {
  id: string;
  file: File;
  previewUrl?: string;
  previewFailed?: boolean;
}

interface FeedbackModalProps {
  open: boolean;
  appVersion: string;
  logDirectoryPath?: string;
  initialAttachments?: File[];
  initialErrorMessage?: string;
  onClose: () => void;
  onSubmitted?: (receipt: FeedbackReceipt) => void;
}

const MAX_BODY_LENGTH = 2000;

const CATEGORY_OPTIONS: Array<{ id: FeedbackCategory; label: string }> = [
  { id: 'bug', label: '问题反馈' },
  { id: 'feature', label: '功能建议' },
  { id: 'performance', label: '性能卡顿' },
  { id: 'other', label: '其他' },
];

export const FeedbackModal: React.FC<FeedbackModalProps> = ({
  open,
  appVersion,
  logDirectoryPath,
  initialAttachments,
  initialErrorMessage,
  onClose,
  onSubmitted,
}) => {
  const versionDisplay = getUpdateVersionDisplay(appVersion);
  const [category, setCategory] = useState<FeedbackCategory>('bug');
  const [content, setContent] = useState('');
  const [errorMessage, setErrorMessage] = useState('');
  const [contact, setContact] = useState('');
  const [attachments, setAttachments] = useState<FeedbackAttachment[]>([]);
  const [attachmentNotice, setAttachmentNotice] = useState<string | null>(null);
  const [dragActive, setDragActive] = useState(false);
  const [reviewed, setReviewed] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const [receipt, setReceipt] = useState<FeedbackReceipt | null>(null);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const attachmentsRef = useRef<FeedbackAttachment[]>([]);
  attachmentsRef.current = attachments;
  const wasOpenRef = useRef(false);

  const clearAttachments = () => {
    for (const item of attachmentsRef.current) {
      if (item.previewUrl) URL.revokeObjectURL(item.previewUrl);
    }
    setAttachments([]);
  };

  const resetForm = () => {
    clearAttachments();
    setCategory('bug');
    setContent('');
    setErrorMessage('');
    setContact('');
    setAttachmentNotice(null);
    setDragActive(false);
    setReviewed(false);
    setSubmitError(null);
    setSubmitting(false);
    setReceipt(null);
  };

  const handleClose = () => {
    if (submitting) return;
    resetForm();
    onClose();
  };

  const createPreviewUrl = (file: File): string | undefined => {
    if (!['image/png', 'image/jpeg'].includes(file.type)) return undefined;
    try {
      return URL.createObjectURL(file);
    } catch {
      return undefined;
    }
  };

  useEffect(() => {
    if (!open) {
      wasOpenRef.current = false;
      return;
    }
    if (!wasOpenRef.current) {
      wasOpenRef.current = true;
      if (initialErrorMessage) {
        setErrorMessage(initialErrorMessage.slice(0, 500));
      }
      if (initialAttachments && initialAttachments.length > 0) {
        const issue = checkAttachments(initialAttachments);
        if (!issue) {
          for (const item of attachmentsRef.current) {
            if (item.previewUrl) URL.revokeObjectURL(item.previewUrl);
          }
          const seeded: FeedbackAttachment[] = initialAttachments.map((file, idx) => ({
            id: `init-${Date.now()}-${idx}-${file.name}`,
            file,
            previewUrl: createPreviewUrl(file),
          }));
          setAttachments(seeded);
          setReviewed(false);
          setAttachmentNotice(null);
        }
      }
    }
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
  }, [open, submitting, onClose, initialAttachments, initialErrorMessage]);

  useEffect(() => {
    return () => {
      for (const item of attachmentsRef.current) {
        if (item.previewUrl) URL.revokeObjectURL(item.previewUrl);
      }
    };
  }, []);

  if (!open) return null;

  const addFiles = (incoming: FileList | File[]) => {
    const list = Array.from(incoming);
    if (list.length === 0) return;

    if (submitting) return;
    const issue = checkAttachments([...attachments.map(item => item.file), ...list]);
    if (issue) {
      setAttachmentNotice(issue);
      return;
    }
    setReviewed(false);
    const nextItems: FeedbackAttachment[] = list.map((file, idx) => ({
      id: `${Date.now()}-${idx}-${file.name}`,
      file,
      previewUrl: createPreviewUrl(file),
    }));

    setAttachments((prev) => [...prev, ...nextItems]);
    setAttachmentNotice(null);
  };

  const handleRemoveAttachment = (id: string) => {
    setAttachments((prev) => {
      const target = prev.find((item) => item.id === id);
      if (target?.previewUrl) URL.revokeObjectURL(target.previewUrl);
      return prev.filter((item) => item.id !== id);
    });
    setAttachmentNotice(null);
  };

  const handleAttachmentPreviewError = (id: string) => {
    setAttachments((prev) =>
      prev.map((item) => (item.id === id ? { ...item, previewFailed: true } : item))
    );
  };

  const canSubmit = content.trim().length > 0 && !submitting && (!attachments.length || reviewed);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!canSubmit) return;
    setSubmitting(true);
    setSubmitError(null);
    try {
      const result = await submitFeedback({
        category, body: content, errorMessage: category === 'bug' || category === 'performance' ? errorMessage : undefined,
        includeEnvironment: true, includeExceptionContext: true, contact, files: attachments.map(item => item.file),
      });
      setReceipt(result);
      onSubmitted?.(result);
    } catch (error) {
      setSubmitError(error instanceof Error ? error.message : '未确认反馈送达，请稍后重试。');
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <ModalOverlay
      role="dialog"
      ariaModal
      ariaLabelledBy="feedback-modal-title"
      onBackdropClick={handleClose}
    >
      <div
        className="w-full max-w-[560px] max-h-[calc(100vh-32px)] flex flex-col rounded-[14px] bg-white dark:bg-[#23252A] glass-modal-card border border-neutral-200/90 dark:border-white/[0.12] shadow-2xl overflow-hidden text-neutral-800 dark:text-neutral-100"
        onClick={(e) => e.stopPropagation()}
      >
        {/* Header */}
        <div className="shrink-0 flex items-center justify-between px-5 py-3.5 border-b border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09]">
          <div className="flex items-center gap-2.5">
            <div className="w-8 h-8 rounded-[9px] bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] flex items-center justify-center">
              <MessageSquareText className="w-4 h-4" />
            </div>
            <div>
              <h2 id="feedback-modal-title" className="text-[14.5px] font-semibold leading-tight">
                意见反馈
              </h2>
              <div className="text-[11.5px] text-neutral-500 dark:text-neutral-400 mt-0.5">
                <span className="font-mono">Filer v{versionDisplay.label}</span>
                <span className="mx-1.5">·</span>
                <span>发送至国内反馈服务</span>
              </div>
              {versionDisplay.shortCommit && (
                <div className="mt-0.5 font-mono text-[10.5px] text-neutral-500 dark:text-neutral-400" title={appVersion}>
                  提交 {versionDisplay.shortCommit}
                </div>
              )}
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

        {receipt ? (
          /* Submitted Confirmation View */
          <div className="px-6 py-8 flex flex-col items-center text-center">
            <div className="w-12 h-12 rounded-full bg-emerald-500/12 text-emerald-600 dark:text-emerald-400 flex items-center justify-center mb-3.5">
              <CheckCircle2 className="w-6 h-6" />
            </div>
            <h3 className="text-[15.5px] font-semibold text-neutral-900 dark:text-white">
              感谢您的反馈
            </h3>
            <p className="mt-1.5 text-[12.5px] text-neutral-500 dark:text-neutral-400 max-w-[360px] leading-relaxed">
              反馈已收到，编号：<code className="break-all">{receipt.id}</code>
              {receipt.capture
                ? `（已附 ${receipt.eventCount ?? 0} 条事件、${receipt.summaryCount ?? 0} 组告警计数${[receipt.capture.context, receipt.capture.history].some(value => ['partial', 'unavailable'].includes(value)) ? '，部分诊断缺失或已截断' : ''}）`
                : !receipt.diagnosticsIncluded && '（没有符合条件的近期事件）'}
            </p>
            {receipt.contentRedacted && (
              <p className="mt-2 text-[12.5px] text-neutral-500 dark:text-neutral-400">
                已在发送副本中遮盖检测到的敏感信息，原文和原文件未改动。
              </p>
            )}
            <button
              type="button"
              onClick={handleClose}
              className="mt-5 px-5 py-1.5 rounded-[8px] bg-[#007AFF] hover:bg-[#0066D6] text-white text-[13px] font-medium transition-colors cursor-pointer"
            >
              完成
            </button>
          </div>
        ) : (
          <form onSubmit={handleSubmit} className="flex flex-col flex-1 min-h-0 overflow-hidden">
            {/* Scrollable Body (div scroll container required because Chromium fieldset ignores overflow scrolling) */}
            <div className="flex-1 min-h-0 overflow-y-auto overscroll-contain px-5 py-4">
              <fieldset disabled={submitting} className="min-w-0 space-y-3.5 border-0 p-0 m-0">
                {/* Feedback Category */}
                <div className="space-y-1.5">
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                    反馈类型
                  </label>
                  <div
                    role="radiogroup"
                    aria-label="反馈类型"
                    className="grid grid-cols-4 gap-1.5 p-1 rounded-[9px] bg-neutral-100/90 dark:bg-white/[0.05] glass-segmented-track border border-neutral-200/70 dark:border-white/[0.07]"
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
                              ? 'bg-white dark:bg-[#2F3239] glass-active-pill text-[#007AFF] dark:text-[#409CFF] shadow-xs ring-1 ring-black/[0.06] dark:ring-white/[0.1] glass:ring-0'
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
                    rows={4}
                    maxLength={MAX_BODY_LENGTH}
                    value={content}
                    onChange={(e) => setContent(e.target.value)}
                    placeholder="描述问题、复现步骤或建议"
                    className="w-full px-3 py-2 rounded-[9px] text-[13px] leading-relaxed bg-neutral-50/70 dark:bg-[#1A1C20] glass-surface-control border border-neutral-200/90 dark:border-white/[0.1] text-neutral-900 dark:text-neutral-100 placeholder:text-neutral-400 dark:placeholder:text-neutral-500 focus:outline-none focus:bg-white dark:focus:bg-[#17191D] focus:border-[#007AFF] focus:ring-2 focus:ring-[#007AFF]/15 resize-none transition-colors"
                  />
                </div>

                {(category === 'bug' || category === 'performance') && (
                  <div className="space-y-1.5">
                    <div className="flex items-center gap-1">
                      <label htmlFor="feedback-error" className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                        错误提示或错误码（选填）
                      </label>
                      <HelpTip text="检测到的账号、网址、路径和密钥会在发送副本中自动遮盖" />
                    </div>
                    <textarea
                      id="feedback-error"
                      rows={2}
                      maxLength={500}
                      value={errorMessage}
                      onChange={e => setErrorMessage(e.target.value)}
                      placeholder="粘贴错误提示或错误码"
                      className="w-full px-3 py-2 rounded-[9px] text-[13px] bg-neutral-50/70 dark:bg-[#1A1C20] glass-surface-control border border-neutral-200/90 dark:border-white/[0.1] focus:outline-none focus:ring-2 focus:ring-[#007AFF]/15 resize-none"
                    />
                  </div>
                )}

                {/* Attachments Uploader */}
                <div className="space-y-2">
                  <div className="flex items-center justify-between">
                    <span className="inline-flex items-center gap-1 text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                      <span>添加附件（选填）</span>
                      <HelpTip text="支持 PNG/JPEG（单张 ≤ 1 MiB）与 UTF-8 文本（单文件 ≤ 64 KiB），合计 ≤ 2 MiB。请勿提交密码、令牌或隐私信息。" />
                    </span>
                    <span className="text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                      {attachments.length} / {MAX_ATTACHMENTS}
                    </span>
                  </div>

                  <input
                    ref={fileInputRef}
                    type="file"
                    multiple
                    accept="image/png,image/jpeg,.txt,.md"
                    aria-label="选择反馈附件"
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
                    onClick={() => !submitting && fileInputRef.current?.click()}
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
                        : 'border-neutral-300/90 dark:border-white/[0.14] glass:border-slate-900/[0.18] bg-neutral-50/50 dark:bg-white/[0.02] glass:bg-slate-900/[0.025] hover:border-[#007AFF]/60 hover:bg-neutral-100/60 dark:hover:bg-white/[0.04] glass:hover:bg-slate-900/[0.045] text-neutral-500 dark:text-neutral-400'
                    }`}
                  >
                    <Paperclip className="w-4 h-4 shrink-0" />
                    <div className="text-[12px]">
                      <span className="font-medium text-neutral-700 dark:text-neutral-200">
                        点击添加附件
                      </span>
                      <span className="mx-1">或拖拽文件至此</span>
                      <span className="text-neutral-400 dark:text-neutral-500">
                        （PNG/JPEG、TXT/MD）
                      </span>
                    </div>
                  </div>

                  {attachmentNotice && (
                    <p className="text-[11.5px] text-amber-600 dark:text-amber-400">
                      {attachmentNotice}
                    </p>
                  )}

                  {attachments.length > 0 && (
                    <ul className="grid grid-cols-1 sm:grid-cols-2 gap-1.5">
                      {attachments.map((item) => {
                        const isImage = item.file.type.startsWith('image/');
                        return (
                          <li
                            key={item.id}
                            className="flex items-center gap-2 px-2.5 py-1.5 rounded-[8px] bg-neutral-50 dark:bg-white/[0.04] glass-surface-control border border-neutral-200/80 dark:border-white/[0.08] min-w-0"
                          >
                            {item.previewUrl && !item.previewFailed ? (
                              <img
                                src={item.previewUrl}
                                alt={item.file.name}
                                referrerPolicy="no-referrer"
                                onError={() => handleAttachmentPreviewError(item.id)}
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
                              <div
                                title={item.file.name}
                                className="text-[12px] font-medium text-neutral-800 dark:text-neutral-100 truncate"
                              >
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
                              className="p-1 rounded-[5px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] transition-colors cursor-pointer shrink-0"
                            >
                              <X className="w-3.5 h-3.5" />
                            </button>
                          </li>
                        );
                      })}
                    </ul>
                  )}
                </div>

                {attachments.length > 0 && (
                  <label className="flex gap-2 items-center text-[12px] cursor-pointer select-none">
                    <Checkbox
                      checked={reviewed}
                      onChange={(e) => setReviewed(e.target.checked)}
                    />
                    <span>我已检查并遮盖附件中的敏感信息</span>
                    <HelpTip text="截图中的文字不会自动打码，提交前请确认已遮盖隐私内容。" />
                  </label>
                )}
                <div className="rounded-[10px] bg-[#007AFF]/[0.045] px-3.5 py-2.5 text-[12px]">
                  <p className="flex items-center gap-1.5 font-medium">
                    <ShieldCheck className="w-4 h-4 text-[#007AFF]" />
                    <span>提交时附带的诊断信息</span>
                    <HelpTip text="包含版本、架构、安装范围及脱敏操作事件；不含日志原文、堆栈、账号、文件名或路径。" />
                  </p>
                  <p className="mt-1 text-[11.5px] text-neutral-500 dark:text-neutral-400">
                    附带基础环境、近 30 分钟最多 64 条事件及近 3 天告警计数（不含文件名或路径）。
                  </p>
                  {logDirectoryPath && <p className="mt-1 text-[11.5px] text-neutral-500 dark:text-neutral-400 truncate">本地日志目录：{logDirectoryPath}</p>}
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
                    maxLength={254}
                    type="text"
                    value={contact}
                    onChange={(e) => setContact(e.target.value)}
                    placeholder="邮箱或 GitHub 用户名"
                    className="w-full px-3 py-2 rounded-[9px] text-[12.5px] bg-neutral-50/70 dark:bg-[#1A1C20] glass-surface-control border border-neutral-200/90 dark:border-white/[0.1] text-neutral-900 dark:text-neutral-100 placeholder:text-neutral-400 dark:placeholder:text-neutral-500 focus:outline-none focus:bg-white dark:focus:bg-[#17191D] focus:border-[#007AFF] focus:ring-2 focus:ring-[#007AFF]/15 transition-colors"
                  />
                </div>
              </fieldset>
            </div>
            {submitError && (
              <p
                role="alert"
                className="shrink-0 px-5 py-2 border-t border-rose-200/70 dark:border-rose-500/20 bg-rose-50/70 dark:bg-rose-500/[0.08] text-[12px] text-rose-600 dark:text-rose-400"
              >
                {submitError}
              </p>
            )}

            {/* Footer */}
            <div className="shrink-0 flex items-center justify-between gap-3 px-5 py-3 bg-neutral-50 dark:bg-[#1D1F24] glass:bg-slate-900/[0.03] border-t border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09]">
              <span className="text-[11.5px] text-neutral-500 dark:text-neutral-400 truncate">
                附带基础环境、操作记录与告警计数
                {attachments.length > 0 ? ` · ${attachments.length} 个附件` : ''}
              </span>
              <div className="flex items-center gap-2 shrink-0">
                <button
                  type="button"
                  onClick={handleClose}
                  disabled={submitting}
                  className="px-3.5 py-1.5 rounded-[8px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-200 bg-white dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] hover:bg-neutral-100 dark:hover:bg-white/[0.14] disabled:opacity-40 transition-colors cursor-pointer"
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
    </ModalOverlay>
  );
};
