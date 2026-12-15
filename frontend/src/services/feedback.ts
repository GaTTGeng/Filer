import { BridgeRpcError, hostBridge } from '../bridge/hostBridge';

export type FeedbackCategory = 'bug' | 'feature' | 'performance' | 'other';

export interface FeedbackReceipt {
  id: string;
  diagnosticsIncluded: boolean;
  contentRedacted?: boolean;
  eventCount?: number;
  summaryCount?: number;
  capture?: { context: string; history: string };
}

export const MAX_ATTACHMENTS = 5;
const MIB = 1024 * 1024;
const MAX_TOTAL = 2 * MIB;

export function checkAttachments(files: File[]): string | null {
  if (files.length > MAX_ATTACHMENTS) return '最多支持添加 5 个附件。';
  let total = 0;
  for (const file of files) {
    const isImage = ['image/png', 'image/jpeg'].includes(file.type);
    if (!isImage && !/\.(txt|md)$/i.test(file.name)) return '仅支持 PNG、JPEG 截图和 UTF-8 文本（TXT、MD）。';
    if (file.size === 0 || file.size > (isImage ? MIB : 65536)) return '文件不能为空，单张截图最多 1 MiB，单个文本最多 64 KiB。';
    total += file.size;
  }
  return total > MAX_TOTAL ? '附件合计不能超过 2 MiB。' : null;
}

function encode(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result).split(',')[1]);
    reader.onerror = reader.onabort = () => reject(new Error());
    reader.readAsDataURL(blob);
  });
}

async function cleanImage(file: File): Promise<Blob> {
  // Send only pixels, never the source file's metadata, location tags or filename.
  const bitmap = await createImageBitmap(file);
  try {
    if (bitmap.width * bitmap.height > 16_000_000) throw new Error();
    const canvas = document.createElement('canvas');
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    const context = canvas.getContext('2d');
    if (!context) throw new Error();
    context.drawImage(bitmap, 0, 0);
    return await new Promise<Blob>((resolve, reject) =>
      canvas.toBlob(blob => blob ? resolve(blob) : reject(new Error()), 'image/png')
    );
  } finally {
    bitmap.close();
  }
}

export async function submitFeedback(form: {
  category: FeedbackCategory;
  body: string;
  errorMessage?: string;
  includeEnvironment: boolean;
  includeExceptionContext: boolean;
  contact: string;
  files: File[];
}): Promise<FeedbackReceipt> {
  const invalid = checkAttachments(form.files);
  if (invalid) throw new Error(invalid);
  const attachments = [];
  let total = 0;
  for (const file of form.files) {
    const isImage = ['image/png', 'image/jpeg'].includes(file.type);
    const blob = isImage ? await cleanImage(file).catch(() => null) : file;
    if (!blob) throw new Error('截图无法读取或分辨率过大，请更换后重试。');
    total += blob.size;
    if (blob.size > MIB || total > MAX_TOTAL) throw new Error('移除图片元数据后附件过大，请裁剪截图后重试。');
    const data = await encode(blob).catch(() => null);
    if (!data) throw new Error('附件读取失败，请重新选择。');
    attachments.push({ type: isImage ? 'image/png' : 'text/plain', data });
  }

  const controller = new AbortController();
  const timeout = window.setTimeout(() => controller.abort(), 30_000);
  try {
    const receipt = await hostBridge.call<FeedbackReceipt>('diagnostics.submitFeedback', {
      category: form.category,
      body: form.body.trim(),
      errorMessage: form.errorMessage?.trim() || undefined,
      includeEnvironment: form.includeEnvironment,
      includeExceptionContext: form.includeExceptionContext,
      includeLogs: true,
      contact: form.contact.trim() || undefined,
      attachments,
    }, 30_000, controller.signal);
    if (!receipt || typeof receipt.id !== 'string' ||
        !/^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(receipt.id)) throw new Error();
    return receipt;
  } catch (error) {
    if (error instanceof BridgeRpcError && [-32602, -32020, -32023].includes(error.code)) throw error;
    throw new Error('未确认反馈送达，请检查桌面应用和网络连接后重试。');
  } finally {
    window.clearTimeout(timeout);
  }
}
