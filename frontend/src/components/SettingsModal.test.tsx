import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { SettingsModal } from './SettingsModal';

function renderSettings(overrides: Partial<React.ComponentProps<typeof SettingsModal>> = {}) {
  const props: React.ComponentProps<typeof SettingsModal> = {
    open: true,
    onClose: vi.fn(),
    appearanceTheme: 'light',
    onChangeAppearanceTheme: vi.fn(),
    uiDensity: 'comfortable',
    onChangeUiDensity: vi.fn(),
    sidebarCollapsed: false,
    onToggleSidebar: vi.fn(),
    inspectorOpen: true,
    onToggleInspector: vi.fn(),
    sidebarSections: { favorites: false, local: false, cloud: false, nfs: false },
    onToggleSidebarSection: vi.fn(),
    viewMode: 'list',
    onViewModeChange: vi.fn(),
    sortField: 'name',
    sortDirection: 'asc',
    onSortFieldChange: vi.fn(),
    onSortDirectionChange: vi.fn(),
    restoreTabsOnStartup: true,
    onToggleRestoreTabs: vi.fn(),
    rememberWindowBounds: true,
    onToggleRememberWindowBounds: vi.fn(),
    showHiddenFiles: false,
    onToggleShowHiddenFiles: vi.fn(),
    showJunctions: false,
    onToggleShowJunctions: vi.fn(),
    appVersion: '1.2.0',
    autoCheckUpdates: true,
    onToggleAutoCheckUpdates: vi.fn(),
    previewUpdatesEnabled: false,
    pendingStableReturn: false,
    onTogglePreviewUpdates: vi.fn(),
    checkingForUpdates: false,
    updateAvailableVersion: null,
    onCheckForUpdates: vi.fn(),
    onOpenFeedback: vi.fn(),
    onResetPreferences: vi.fn(),
    ...overrides,
  };
  render(<SettingsModal {...props} />);
  return props;
}

describe('SettingsModal', () => {
  afterEach(cleanup);

  it('switches between left-side categories and allows choosing Light, Dark, or Liquid Glass themes', () => {
    const props = renderSettings();
    expect(screen.getByRole('tab', { name: '常规' }).getAttribute('aria-selected')).toBe('true');

    fireEvent.click(screen.getByRole('tab', { name: '外观' }));
    expect(screen.getByRole('tab', { name: '外观' }).getAttribute('aria-selected')).toBe('true');

    const glassRadio = screen.getByRole('radio', { name: /液态玻璃/ });
    const darkRadio = screen.getByRole('radio', { name: /深色/ });
    const lightRadio = screen.getByRole('radio', { name: /浅色/ });

    expect(lightRadio.getAttribute('aria-checked')).toBe('true');
    fireEvent.click(glassRadio);
    expect(props.onChangeAppearanceTheme).toHaveBeenCalledWith('glass');

    fireEvent.click(darkRadio);
    expect(props.onChangeAppearanceTheme).toHaveBeenCalledWith('dark');

    fireEvent.click(screen.getByRole('button', { name: '紧凑' }));
    expect(props.onChangeUiDensity).toHaveBeenCalledWith('compact');
  });

  it('keeps preview channel help inside a hover/focus HelpTip rather than verbose inline copy', () => {
    renderSettings();
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    expect(screen.queryByText(/开启后检查并下载最新预览版/)).toBeNull();

    const helpIcon = screen.getByRole('img', { name: '说明' });
    fireEvent.focus(helpIcon);
    expect(screen.getByRole('tooltip').textContent).toContain('不会自动重启');
  });

  it('opens feedback and triggers preference reset from the about category', () => {
    const props = renderSettings();
    fireEvent.click(screen.getByRole('tab', { name: '反馈与关于' }));

    fireEvent.click(screen.getByRole('button', { name: '重置偏好' }));
    expect(props.onResetPreferences).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: '打开反馈' }));
    expect(props.onClose).toHaveBeenCalledTimes(1);
    expect(props.onOpenFeedback).toHaveBeenCalledTimes(1);
  });

  it('opens the custom themed sort dropdown and updates the selected sort field', () => {
    const props = renderSettings();
    const trigger = screen.getByRole('button', { name: '名称' });
    expect(trigger.getAttribute('aria-haspopup')).toBe('listbox');
    fireEvent.click(trigger);

    const option = within(screen.getByRole('listbox')).getByRole('option', { name: '修改日期' });
    fireEvent.click(option);
    expect(props.onSortFieldChange).toHaveBeenCalledWith('modifiedAt');
  });

  it('renders the System Tray settings category and updates tray preferences & preview actions', () => {
    const onUpdateTrayPreferences = vi.fn();
    const onResetFirstClosePrompt = vi.fn();
    const onPreviewTrayMenu = vi.fn();
    const onPreviewClosePrompt = vi.fn();
    const onPreviewTrayBalloon = vi.fn();

    const props = renderSettings({
      initialCategory: 'tray',
      trayPreferences: {
        showTrayIcon: true,
        closeAction: 'minimize_to_tray',
        minimizeToTrayOnMinimize: false,
        startMinimizedToTray: false,
        launchAtStartup: false,
        trayClickAction: 'toggle_window',
        showTrayBalloonNotifications: true,
        keepMountsAliveInTray: true,
        promptOnFirstCloseAfterUpdate: true,
        lastPromptedVersion: '1.2.0',
      },
      onUpdateTrayPreferences,
      onResetFirstClosePrompt,
      onPreviewTrayMenu,
      onPreviewClosePrompt,
      onPreviewTrayBalloon,
    });

    expect(screen.getByRole('tab', { name: '系统托盘' }).getAttribute('aria-selected')).toBe('true');

    // Change close action
    fireEvent.click(screen.getByRole('button', { name: '直接退出' }));
    expect(onUpdateTrayPreferences).toHaveBeenCalledWith({ closeAction: 'exit' });

    fireEvent.click(screen.getByRole('button', { name: '每次询问' }));
    expect(onUpdateTrayPreferences).toHaveBeenCalledWith({ closeAction: 'ask' });

    // Reset post-update first-close prompt
    fireEvent.click(screen.getByRole('button', { name: '重置提示' }));
    expect(onResetFirstClosePrompt).toHaveBeenCalledTimes(1);

    // Toggle switches
    fireEvent.click(screen.getByRole('switch', { name: '开机自动启动' }));
    expect(onUpdateTrayPreferences).toHaveBeenCalledWith({ launchAtStartup: true });

    fireEvent.click(screen.getByRole('switch', { name: '最小化时隐藏到托盘' }));
    expect(onUpdateTrayPreferences).toHaveBeenCalledWith({ minimizeToTrayOnMinimize: true });

    // Change single-click action via custom Select
    fireEvent.click(screen.getByRole('button', { name: '显示/隐藏窗口' }));
    fireEvent.click(within(screen.getByRole('listbox')).getByRole('option', { name: '新建标签页' }));
    expect(onUpdateTrayPreferences).toHaveBeenCalledWith({ trayClickAction: 'new_tab' });

    // Preview buttons
    fireEvent.click(screen.getByRole('button', { name: '测试通知' }));
    expect(onPreviewTrayBalloon).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: '关闭提示' }));
    expect(props.onClose).toHaveBeenCalled();
    expect(onPreviewClosePrompt).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: '托盘菜单' }));
    expect(onPreviewTrayMenu).toHaveBeenCalledTimes(1);
  });
});
