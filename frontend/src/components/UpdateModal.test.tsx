import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { UpdateModal } from './UpdateModal';

function renderNotes(releaseNotes: string, preparedMachine = false) {
  const onOpenReleasePage = vi.fn();
  const onInstall = vi.fn();
  render(
    <UpdateModal
      open
      checking={false}
      currentVersion="1.1.1"
      checkResult={{
        currentVersion: '1.1.1',
        installKind: 'installed',
        installScope: preparedMachine ? 'machine' : 'user',
        applyOnExitSupported: preparedMachine,
        downloadedFilePath: preparedMachine ? 'Filer-1.2.0-win-x64-setup.exe' : null,
        updateAvailable: true,
        isSkipped: false,
        checkedAtUtc: '2026-12-11T10:00:00Z',
        release: {
          tagName: 'v1.2.0',
          version: '1.2.0',
          name: 'Filer v1.2.0',
          releaseNotes,
          htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.2.0',
        },
      }}
      progress={null}
      onClose={vi.fn()}
      onCheckAgain={vi.fn()}
      onDownload={vi.fn()}
      onCancelDownload={vi.fn()}
      onInstall={onInstall}
      onReveal={vi.fn()}
      onOpenReleasePage={onOpenReleasePage}
      onSkipVersion={vi.fn()}
    />
  );
  return { notes: screen.getByRole('region', { name: '更新说明' }), onOpenReleasePage, onInstall };
}

describe('UpdateModal release notes', () => {
  afterEach(cleanup);

  it('renders structured notes and keeps wide checksum lines in the code block', async () => {
    const hash = '0123456789abcdef'.repeat(4);
    const checksum = hash + '  Filer-1.2.0-win-x64-setup.exe';
    const { notes } = renderNotes([
      '## Filer v1.2.0',
      '### 下载',
      '- **安装版**：`setup.exe`',
      '- 便携版',
      '',
      '#### 步骤',
      '1. 下载',
      '2. 校验',
      '',
      hash,
      '',
      '```text',
      checksum,
      '```',
    ].join('\n'));

    const view = within(notes);
    expect(await view.findByRole('heading', { level: 2, name: 'Filer v1.2.0' })).toBeTruthy();
    expect(view.getByRole('heading', { level: 3, name: '下载' })).toBeTruthy();
    expect(view.getByRole('heading', { level: 4, name: '步骤' })).toBeTruthy();
    expect(view.getAllByRole('list').map(list => list.tagName)).toEqual(['UL', 'OL']);
    expect(view.getAllByRole('listitem')).toHaveLength(4);
    expect(view.getByText('安装版').tagName).toBe('STRONG');
    expect(view.getByText('setup.exe').tagName).toBe('CODE');
    expect(view.getByText(hash).tagName).toBe('P');
    expect(notes.classList.contains('[overflow-wrap:anywhere]')).toBe(true);
    expect(notes.classList.contains('overflow-x-hidden')).toBe(true);
    const code = notes.querySelector('pre > code');
    expect(code?.textContent?.trim()).toBe(checksum);
    expect(code?.parentElement?.classList.contains('overflow-x-auto')).toBe(true);
  });

  it('opens known links only through the desktop callback, including bare changelog URLs', async () => {
    const runtime = 'https://developer.microsoft.com/microsoft-edge/webview2/';
    const changelog = 'https://github.com/GaTTGeng/Filer/compare/v1.1.1...v1.2.0';
    const { notes, onOpenReleasePage } = renderNotes(
      '[WebView2](' + runtime + ')\n\n**Full Changelog:** ' + changelog
    );
    const view = within(notes);
    const link = await view.findByRole('link', { name: 'WebView2' });
    expect(notes.querySelector('a[href]')).toBeNull();
    expect(onOpenReleasePage).not.toHaveBeenCalled();
    fireEvent.click(link);
    fireEvent.click(view.getByRole('link', { name: changelog }));
    expect(onOpenReleasePage.mock.calls).toEqual([[runtime], [changelog]]);
  });

  it('keeps raw markup, remote images and unsupported destinations inert', async () => {
    const { notes, onOpenReleasePage } = renderNotes([
      '<em>原文</em>',
      '![图表](https://example.org/chart.png)',
      '[本地](./notes)',
      '[其他仓库](https://github.com/GaTTGeng/Filer-archive)',
      '[非加密](http://github.com/GaTTGeng/Filer)',
      '[其他页面](https://developer.microsoft.com/microsoft-edge/)',
    ].join('\n\n'));
    expect(await within(notes).findByText('图表')).toBeTruthy();
    expect(notes.textContent).toContain('<em>原文</em>');
    expect(notes.textContent).toContain('其他仓库');
    expect(notes.querySelector('em, img, a, button')).toBeNull();
    expect(onOpenReleasePage).not.toHaveBeenCalled();
  });

  it('leaves a verified machine update idle until the user clicks restart', () => {
    const { onInstall } = renderNotes('', true);
    expect(screen.getByText(/正常退出后会在后台更新/)).toBeTruthy();
    expect(onInstall).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button', { name: '重启更新' }));
    expect(onInstall).toHaveBeenCalledTimes(1);
  });

  it('shows the existing fallback when notes are blank', () => {
    const { notes } = renderNotes('  \n\t ');
    expect(notes.textContent).toBe('此版本未提供详细变更说明。');
  });
});
