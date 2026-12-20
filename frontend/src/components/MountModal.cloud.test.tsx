import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { filerApi, FilerApiService } from '../services/filerApi';
import { MountModal } from './MountModal';

describe('Google Drive mount picker', () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
  });

  it('reserves the first slot but does not fake authorization in demo or fallback mode', async () => {
    const api = new FilerApiService('demo');
    const { presets } = await api.cloud.getPresets();
    expect(presets.map(({ id }) => id)).toEqual([
      'googledrive', 'baidu', 'aliyun', 'onedrive', 'nextcloud', 'webdav',
    ]);
    await expect(api.cloud.signInAndMount(presets[0].id)).rejects.toThrow(/正式版授权/);

    vi.spyOn(filerApi.cloud, 'getPresets').mockRejectedValue(new Error('Unavailable'));
    const signIn = vi.fn();
    render(<MountModal open onMountNfs={vi.fn()} onSignInCloud={signIn} onClose={vi.fn()} />);
    const google = screen.getByRole('button', { name: /Google Drive.*内置网关/ });
    expect(google.previousElementSibling).toBeNull();
    expect(screen.queryByRole('button', { name: /坚果云/ })).toBeNull();
    fireEvent.click(google);
    expect(screen.getByRole('status').textContent).toContain('正式版授权');
    const submit = screen.getByRole('button', { name: '登录并连接 Google Drive' });
    expect(submit.hasAttribute('disabled')).toBe(true);
    fireEvent.click(submit);
    expect(signIn).not.toHaveBeenCalled();
  });

  it('uses the built-in gateway for the Mobile Cloud preset', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const signIn = vi.fn().mockResolvedValue({ volume: null });
    render(<MountModal open onMountNfs={vi.fn()} onSignInCloud={signIn} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /移动云盘.*内置网关/ }));
    expect(screen.queryByLabelText('WebDAV 服务地址')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 移动云盘' }));
    await waitFor(() => expect(signIn).toHaveBeenCalledWith('nextcloud'));
  });

  it('routes Quark through the built-in gateway login', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const signIn = vi.fn().mockResolvedValue({ volume: null });
    render(<MountModal open onMountNfs={vi.fn()} onSignInCloud={signIn} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /夸克网盘.*内置网关/ }));
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 夸克网盘' }));
    await waitFor(() => expect(signIn).toHaveBeenCalledWith('webdav'));
  });

  it('routes a configured desktop sign-in by ID, without generic web login or account fields', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    presets[0].unavailableReason = null;
    presets[0].badge = '已配置';
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const webLogin = vi.spyOn(filerApi.cloud, 'startWebLogin');
    const signIn = vi.fn().mockResolvedValue(false);
    const mount = vi.fn();
    const close = vi.fn();
    render(
      <MountModal open onMountNfs={vi.fn()} onMountCloud={mount}
        onSignInCloud={signIn} onClose={close} />
    );
    fireEvent.click(await screen.findByRole('button', { name: /Google Drive.*已配置/ }));
    expect(screen.queryByRole('textbox')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 Google Drive' }));

    expect(await screen.findByText('已取消登录')).toBeTruthy();
    expect(signIn.mock.calls).toEqual([['googledrive']]);
    expect(webLogin).not.toHaveBeenCalled();
    expect(mount).not.toHaveBeenCalled();
    expect(close).not.toHaveBeenCalled();
  });
});
