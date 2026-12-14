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

// Display only: downloads, skip preferences and signatures need the original version.
export function formatUpdateVersionForDisplay(version: string): string {
  return version.replace(/^(v?\d+\.\d+\.\d+)-release\.g([0-9a-f]{6})[0-9a-f]{6}$/, '$1-pre.g$2');
}
