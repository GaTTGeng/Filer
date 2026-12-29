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
      'googledrive', 'baidu', 'aliyun', 'onedrive', 'nextcloud', 'quark', 'webdav',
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

  it('blocks new Mobile Cloud mounts but still routes Quark through the managed gateway', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const webLogin = vi.spyOn(filerApi.cloud, 'startWebLogin');
    const signIn = vi.fn().mockResolvedValue(false);
    render(<MountModal open onMountNfs={vi.fn()} onSignInCloud={signIn} onClose={vi.fn()} />);

    await expect(new FilerApiService('demo').cloud.signInAndMount('nextcloud')).rejects.toThrow(/暂不支持新建挂载/);
    fireEvent.click(screen.getByRole('button', { name: /移动云盘.*暂不可用/ }));
    expect(screen.getByRole('status').textContent).toContain('已有挂载不受此限制');
    const unavailable = screen.getByRole('button', { name: '登录并连接 移动云盘' });
    expect(unavailable.hasAttribute('disabled')).toBe(true);
    fireEvent.click(unavailable);
    expect(signIn).not.toHaveBeenCalled();
    expect(webLogin).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: /夸克网盘.*账号登录/ }));
    expect(screen.queryByLabelText('WebDAV 服务地址')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 夸克网盘' }));

    expect(await screen.findByText('已取消登录')).toBeTruthy();
    expect(signIn).toHaveBeenCalledWith('quark');
    expect(webLogin).not.toHaveBeenCalled();
  });

  it('keeps generic WebDAV available for custom endpoints', async () => {
    const { presets } = await new FilerApiService('demo').cloud.getPresets();
    vi.spyOn(filerApi.cloud, 'getPresets').mockResolvedValue({ webLoginSupported: true, presets });
    const webLogin = vi.spyOn(filerApi.cloud, 'startWebLogin')
      .mockResolvedValueOnce({ captured: true, cancelled: false, credentialKey: 'test-key',
        hasBearerToken: false, hasCookie: true, cookieCount: 1, message: '' });
    const mount = vi.fn().mockRejectedValueOnce(new Error('首次挂载失败'));
    render(<MountModal open onMountNfs={vi.fn()} onMountCloud={mount} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole('button', { name: /WebDAV.*自定义/ }));
    const endpoint = screen.getByLabelText('WebDAV 服务地址');
    fireEvent.change(endpoint, { target: { value: 'https://first.example.invalid/dav' } });
    fireEvent.click(screen.getByRole('button', { name: '登录并连接 WebDAV' }));
    expect(endpoint.hasAttribute('disabled')).toBe(true);
    expect(screen.getByRole('button', { name: /移动云盘.*暂不可用/ }).hasAttribute('disabled')).toBe(true);
    await screen.findByText('首次挂载失败');
    expect(screen.getByText('已登录')).toBeTruthy();
    expect(webLogin).toHaveBeenCalledWith(expect.objectContaining({ targetEndpoint: 'https://first.example.invalid/dav' }));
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
