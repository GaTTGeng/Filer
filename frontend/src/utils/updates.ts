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
export function getUpdateVersionDisplay(version: string): { label: string; shortCommit: string | null } {
  const preview = /^(v?\d+\.\d+\.\d+)-release\.g([0-9a-f]{12})$/.exec(version);
  return preview
    ? { label: `${preview[1]}-pre`, shortCommit: preview[2].slice(0, 6) }
    : { label: version, shortCommit: null };
}

export function formatUpdateVersionForDisplay(version: string): string {
  return getUpdateVersionDisplay(version).label;
}
