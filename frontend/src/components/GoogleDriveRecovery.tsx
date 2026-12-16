import { useCallback, useRef, useState } from 'react';
import { filerApi } from '../services/filerApi';

interface DriveIssue {
  volumeId: string;
  status: 'NeedsSignIn' | 'Retry';
}

export function useGoogleDriveRecovery() {
  const [driveIssue, setIssue] = useState<DriveIssue | null>(null);
  const checks = useRef(new Map<string, symbol>());

  const clearDrive = useCallback((volumeId: string) => {
    if (!volumeId.startsWith('cloud-managed-')) return;
    checks.current.delete(volumeId);
    setIssue(current => current?.volumeId === volumeId ? null : current);
  }, []);

  const checkDrive = useCallback((volumeId: string, probe: boolean) => {
    if (!volumeId.startsWith('cloud-managed-') || checks.current.has(volumeId)) return;
    const request = Symbol();
    checks.current.set(volumeId, request);
    void filerApi.cloud.googleDriveStatus(volumeId, probe).then(({ status }) => {
      if (checks.current.get(volumeId) !== request) return;
      if (status === 'NeedsSignIn' || status === 'Retry') setIssue({ volumeId, status });
      else clearDrive(volumeId);
    }).catch(() => {
      // A gateway failure is not evidence that consent expired. Keep normal retry controls.
    }).finally(() => {
      if (checks.current.get(volumeId) === request) checks.current.delete(volumeId);
    });
  }, [clearDrive]);

  return { driveIssue, checkDrive, clearDrive };
}

export function GoogleDriveRecovery({ issue, name, onDismiss, onConnected, onRetryFailed }: {
  issue: DriveIssue;
  name: string;
  onDismiss: () => void;
  onConnected: () => Promise<void>;
  onRetryFailed: () => void;
}) {
  const [pending, setPending] = useState(false);
  const [message, setMessage] = useState('');
  const needsSignIn = issue.status === 'NeedsSignIn';

  const connect = async () => {
    if (pending) return;
    setPending(true);
    setMessage('');
    try {
      if (needsSignIn) {
        const { updated } = await filerApi.cloud.signInAgain(issue.volumeId);
        if (!updated) {
          setMessage('已取消登录，挂载未更改。');
          return;
        }
      } else {
        await filerApi.cloud.reconnect(issue.volumeId);
      }
      await onConnected();
    } catch (error: unknown) {
      if (!needsSignIn) onRetryFailed();
      setMessage(needsSignIn && error instanceof Error ? error.message : '暂时无法连接，请检查网络后重试。');
    } finally {
      setPending(false);
    }
  };

  return (
    <aside role="status" className="fixed bottom-12 left-1/2 z-50 -translate-x-1/2 rounded-xl bg-white dark:bg-neutral-800 glass-popover dark:text-white shadow-lg border border-black/10 p-4 text-sm max-w-md">
      <p>{needsSignIn ? `「${name}」需要使用原 Google 账号重新登录。` : `「${name}」暂时无法连接，请检查网络后重试。`}</p>
      {message && <p className="mt-2">{message}</p>}
      <div className="mt-3 flex justify-end gap-4">
        <button type="button" disabled={pending} onClick={onDismiss}>稍后</button>
        <button type="button" disabled={pending} className="text-blue-600 dark:text-blue-400" onClick={() => void connect()}>
          {pending ? '正在连接…' : needsSignIn ? '重新登录 Google Drive' : '重试连接'}
        </button>
      </div>
    </aside>
  );
}
