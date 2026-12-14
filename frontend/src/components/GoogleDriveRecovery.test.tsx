import { act, cleanup, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { filerApi } from '../services/filerApi';
import { GoogleDriveRecovery, useGoogleDriveRecovery } from './GoogleDriveRecovery';

const volumeId = 'cloud-managed-47';

describe('Google Drive recovery', () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
  });

  it('never prompts from a stale diagnostic or starts sign-in in the background', async () => {
    const check = vi.spyOn(filerApi.cloud, 'googleDriveStatus').mockResolvedValue({ status: 'NeedsSignIn' });
    const signIn = vi.spyOn(filerApi.cloud, 'signInAgain');
    const { result } = renderHook(() => useGoogleDriveRecovery());
    await act(async () => {
      result.current.checkDrive('vol-jianguoyun', false);
      result.current.checkDrive(volumeId, true);
      result.current.checkDrive(volumeId, true);
      result.current.clearDrive(volumeId);
    });
    expect(check.mock.calls).toEqual([[volumeId, true]]);
    expect(result.current.driveIssue).toBeNull();
    await act(async () => result.current.checkDrive(volumeId, false));
    expect(result.current.driveIssue).toEqual({ volumeId, status: 'NeedsSignIn' });
    expect(signIn).not.toHaveBeenCalled();
  });

  it('waits for a click, keeps the existing mount on cancellation and refreshes after success', async () => {
    const signIn = vi.spyOn(filerApi.cloud, 'signInAgain')
      .mockResolvedValueOnce({ updated: false })
      .mockResolvedValueOnce({ updated: true });
    const connected = vi.fn().mockResolvedValue(undefined);
    render(<GoogleDriveRecovery issue={{ volumeId, status: 'NeedsSignIn' }} name="Team Drive"
      onDismiss={vi.fn()} onRetryFailed={vi.fn()} onConnected={connected} />);
    const button = screen.getByRole('button', { name: '重新登录 Google Drive' });
    expect(signIn).not.toHaveBeenCalled();
    fireEvent.click(button);
    expect(await screen.findByText('已取消登录，挂载未更改。')).toBeTruthy();
    expect(connected).not.toHaveBeenCalled();
    fireEvent.click(button);
    await waitFor(() => expect(connected).toHaveBeenCalledOnce());
    expect(signIn.mock.calls).toEqual([[volumeId], [volumeId]]);
  });

  it('offers retry, not consent, on a temporary failure', async () => {
    const signIn = vi.spyOn(filerApi.cloud, 'signInAgain');
    const retry = vi.spyOn(filerApi.cloud, 'reconnect').mockRejectedValue(new Error('network'));
    const failed = vi.fn();
    render(<GoogleDriveRecovery issue={{ volumeId, status: 'Retry' }} name="Team Drive"
      onDismiss={vi.fn()} onRetryFailed={failed} onConnected={vi.fn()} />);
    expect(screen.queryByText(/重新登录/)).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '重试连接' }));
    await waitFor(() => expect(failed).toHaveBeenCalledOnce());
    expect(retry).toHaveBeenCalledWith(volumeId);
    expect(signIn).not.toHaveBeenCalled();
  });
});
