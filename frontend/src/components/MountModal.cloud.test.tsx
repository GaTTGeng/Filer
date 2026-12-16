import { cleanup, fireEvent, render, screen } from '@testing-library/react';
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

  it('honors the host login capabilities without disabling manual WebDAV connections', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: false, presets });
    const webLogin = vi.spyOn(filerApi.cloud, 'startWebLogin');
    const mount = vi.fn();
    render(<MountModal open onMountNfs={vi.fn()} onMountCloud={mount} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /Nextcloud.*私有云/ }));
    await screen.findByText(/当前环境不支持网页登录/);
    const endpoint = screen.getByLabelText('WebDAV 服务地址');
    expect(endpoint.getAttribute('placeholder')).toBe(presets.find(p => p.id === 'nextcloud')!.endpointPlaceholder);
    fireEvent.change(endpoint, { target: { value: 'https://dav.example.invalid/files' } });
    expect(screen.queryByRole('button', { name: /登录并连接/ })).toBeNull();
    fireEvent.change(screen.getByLabelText('账号（可选）'), { target: { value: 'demo' } });
    fireEvent.click(screen.getByRole('button', { name: '连接并挂载 Nextcloud' }));
    expect(mount).toHaveBeenCalledWith(expect.objectContaining({ credentials: { username: 'demo' } }));
    expect(webLogin).not.toHaveBeenCalled();
  });

  it('binds the web login result to the chosen WebDAV address during login and retries', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const webLogin = vi.spyOn(filerApi.cloud, 'startWebLogin')
      .mockResolvedValueOnce({ captured: true, cancelled: false, credentialKey: 'test-key',
        hasBearerToken: false, hasCookie: true, cookieCount: 1, message: '' })
      .mockResolvedValueOnce({ captured: false, cancelled: true, hasBearerToken: false,
        hasCookie: false, cookieCount: 0, message: '' });
    const mount = vi.fn().mockRejectedValueOnce(new Error('首次挂载失败'));
    render(<MountModal open onMountNfs={vi.fn()} onMountCloud={mount} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /WebDAV.*自定义/ }));
    const endpoint = screen.getByLabelText('WebDAV 服务地址');
    fireEvent.change(endpoint, { target: { value: 'https://first.example.invalid/dav' } });
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 WebDAV' }));
    expect(endpoint.hasAttribute('disabled')).toBe(true);
    expect(screen.getByRole('button', { name: /Nextcloud.*私有云/ }).hasAttribute('disabled')).toBe(true);
    await screen.findByText('首次挂载失败');
    expect(screen.getByText('已登录')).toBeTruthy();
    fireEvent.change(endpoint, { target: { value: 'https://second.example.invalid/dav' } });
    expect(screen.queryByText('已登录')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '登录并连接' }));
    await screen.findByText('已取消登录');
    expect(webLogin).toHaveBeenLastCalledWith(expect.objectContaining({ targetEndpoint: 'https://second.example.invalid/dav' }));
    expect(mount).toHaveBeenCalledTimes(1);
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
