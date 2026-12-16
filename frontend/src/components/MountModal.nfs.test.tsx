import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { filerApi, FilerApiService } from '../services/filerApi';
import { MountModal } from './MountModal';

const pathInput = () => screen.getByLabelText('导出路径 (Export Path)') as HTMLInputElement;
const fill = (label: string, value: string) =>
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
const click = (name: string) => fireEvent.click(screen.getByRole('button', { name }));

function openPicker() {
  const mount = vi.fn();
  vi.spyOn(filerApi, 'isDemoMode', 'get').mockReturnValue(true);
  const discover = vi.spyOn(filerApi.nfs, 'discoverExports')
    .mockImplementation(new FilerApiService('demo').nfs.discoverExports);
  render(<MountModal open defaultTab="nfs" onMountNfs={mount} onClose={vi.fn()} />);
  fill('NFS 服务端主机 / IP', 'nas.invalid');
  fill('协议版本', 'NFSv4.1 (实验)');
  fill('TCP 端口', '3049');
  return { discover, mount };
}

describe('NFSv4.1 pseudo-filesystem picker', () => {
  afterEach(() => {
    cleanup();
    vi.restoreAllMocks();
  });

  it('browses one level per request and mounts the selected nested directory only', async () => {
    const { discover, mount } = openPicker();
    click('浏览伪根目录');
    await screen.findByText('/srv');
    expect(discover).toHaveBeenCalledTimes(1);
    expect(pathInput().value).toBe('/srv');
    click('浏览此路径');
    await screen.findByText('/srv/datasets');
    expect(discover).toHaveBeenLastCalledWith(expect.objectContaining({
      pseudoPath: '/srv', port: 3049, protocol: 'NFSv4.1 (实验)',
      uid: 1000, gid: 1000, portmapPort: undefined, privilegedSourcePort: false,
    }));
    click('/srv/datasets');
    click('浏览此路径');
    await screen.findByText(/没有可见的子目录/);
    expect(pathInput().value).toBe('/srv/datasets');
    click('上一级');
    await screen.findByText('当前浏览：/srv');
    expect(pathInput().value).toBe('/srv/datasets');
    expect(mount).not.toHaveBeenCalled();
    click('挂载 NFS');
    await waitFor(() => expect(mount).toHaveBeenCalledWith('nas.invalid:/srv/datasets',
      expect.objectContaining({ exportPath: '/srv/datasets', port: 3049, readOnly: true }), undefined));
  });

  it('keeps direct TCP and Portmap ports separate through both protocol controls', async () => {
    const { discover, mount } = openPicker();
    click('切换回 NFSv3');
    const tcp = screen.getByLabelText('TCP 端口') as HTMLInputElement;
    expect(tcp.value).toBe('2049');
    expect(tcp.readOnly).toBe(true);
    fill('Portmap 端口', '2111');
    click('NFSv3 (TCP) · 推荐');
    fireEvent.click(within(screen.getByRole('listbox')).getByRole('option', { name: 'NFSv4.1 (实验)' }));
    expect(tcp.value).toBe('3049');
    click('NFSv4.1 (实验)');
    fireEvent.click(within(screen.getByRole('listbox')).getByRole('option', { name: 'NFSv3 (TCP) · 推荐' }));
    click('探测导出目录');
    const expected = { protocol: 'NFSv3 (TCP)', port: 2049, portmapPort: 2111 };
    expect(discover).toHaveBeenCalledWith(expect.objectContaining(expected));
    await waitFor(() => expect(pathInput().value).not.toBe(''));
    const path = pathInput().value;
    click('挂载 NFS');
    await waitFor(() => expect(mount).toHaveBeenCalledWith('nas.invalid:' + path,
      expect.objectContaining({ ...expected, exportPath: path }), undefined));
  });

  it('can browse a known directory without listing its parent or changing a typed path', async () => {
    const { discover } = openPicker();
    const typePath = (value: string) => fireEvent.change(pathInput(), { target: { value } });
    discover.mockRejectedValueOnce(new Error('伪根拒绝列举'));
    click('浏览伪根目录');
    await screen.findByText('伪根拒绝列举');
    typePath('/volume1/');
    click('浏览此路径');
    await screen.findByText('/volume1/media');
    expect(pathInput().value).toBe('/volume1/');
    click('选择当前目录');
    expect(pathInput().value).toBe('/volume1');
    click('上一级');
    await screen.findByText('当前浏览：/');
    click('选择当前目录');
    expect(pathInput().value).toBe('/');
    expect(discover).toHaveBeenCalledTimes(3);
  });

  it('ignores stale replies and does not carry a discovered path across identities', async () => {
    const { discover } = openPicker();
    click('浏览伪根目录');
    await screen.findByText('/srv');
    let finish!: () => void;
    discover.mockImplementationOnce(() => new Promise(resolve => {
      finish = () => resolve({
        host: 'nas.invalid', protocol: 'NFSv4.1 (实验)', exports: [{ path: '/srv/late', groups: [] }],
      });
    }));
    click('浏览此路径');
    expect(screen.getByRole('button', { name: '挂载 NFS' }).hasAttribute('disabled')).toBe(true);
    fill('AUTH_SYS UID', '42');
    expect(pathInput().value).toBe('');
    fireEvent.change(pathInput(), { target: { value: '/manual' } });
    await act(async () => finish());
    expect(screen.queryByText('/srv/late')).toBeNull();
    expect(pathInput().value).toBe('/manual');
    fill('协议版本', 'NFSv3 (TCP)');
    expect(screen.queryByText('浏览此路径')).toBeNull();
    expect(screen.getByLabelText('Portmap 端口')).toBeTruthy();
  });
});
