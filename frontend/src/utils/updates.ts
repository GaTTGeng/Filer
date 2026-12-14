import type { UpdateCheckResult, UpdateDownloadResult } from '../types';

export function canRestartUpdate(check: UpdateCheckResult | null): boolean {
  return check?.installKind === 'installed' && (check.installScope === 'user' || check.installScope === 'machine') && !check.manualUpdateReason;
}

export function withVerifiedDownload(check: UpdateCheckResult, download: UpdateDownloadResult): UpdateCheckResult {
  if (!download.verified || !download.filePath || download.version !== check.release?.version) {
    throw new Error('更新安装包校验失败，请重试。');
  }
  return {
    ...check,
    downloadedFilePath: download.filePath,
    applyOnExitSupported: download.applyOnExitSupported,
    manualUpdateReason: download.manualUpdateReason || check.manualUpdateReason,
  };
}

export function isPreviewUpdateVersion(value: string): boolean {
  return /^v?\d+\.\d+\.\d+(?:-pre\.g[0-9a-f]{6}|-release\.g[0-9a-f]{12})$/.test(value);
}
