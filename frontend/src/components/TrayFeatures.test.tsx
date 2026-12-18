import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  DEFAULT_TRAY_PREFERENCES,
  TRAY_PREFERENCES_STORAGE_KEY,
  loadCachedTrayPreferences,
  normalizeTrayPreferences,
  saveCachedTrayPreferences,
  shouldShowClosePrompt,
} from '../utils/tray';
import { TrayClosePromptModal } from './TrayClosePromptModal';
import { TrayContextMenu } from './TrayContextMenu';
import { SystemTrayWidget } from './SystemTrayWidget';
import type { FileNode, StorageVolume, SystemFolder } from '../types';

const sampleVolumes: StorageVolume[] = [
  {
    id: 'vol-local-c',
    name: '本地磁盘 (C:)',
    subtitle: 'NTFS',
    category: 'local',
    rootFolderId: 'vol-local-c:/',
    rootPath: '/',
    mounted: true,
    usedBytes: 100,
    totalBytes: 500,
    fileSystem: 'NTFS',
  },
  {
    id: 'vol-nfs-nas',
    name: 'Studio NAS',
    subtitle: '10.0.0.8:/media',
    category: 'nfs',
    rootFolderId: 'vol-nfs-nas:/',
    rootPath: '/',
    mounted: true,
    connectionState: 'disconnected',
    usedBytes: 50,
    totalBytes: 500,
    fileSystem: 'NFSv3 (TCP)',
  },
  {
    id: 'vol-cloud-drive',
    name: '坚果云',
    subtitle: 'WebDAV',
    category: 'cloud',
    rootFolderId: 'vol-cloud-drive:/',
    rootPath: '/',
    mounted: true,
    connectionState: 'connected',
    usedBytes: 20,
    totalBytes: 100,
    fileSystem: 'WebDAV',
  },
];

const sampleSystemFolders: SystemFolder[] = [
  {
    key: 'desktop',
    name: '桌面',
    address: { volumeId: 'vol-local-c', path: '/Users/Demo/Desktop' },
    nativePath: 'C:\\Users\\Demo\\Desktop',
    nodeId: 'vol-local-c:/Users/Demo/Desktop',
    exists: true,
  },
  {
    key: 'downloads',
    name: '下载',
    address: { volumeId: 'vol-local-c', path: '/Users/Demo/Downloads' },
    nativePath: 'C:\\Users\\Demo\\Downloads',
    nodeId: 'vol-local-c:/Users/Demo/Downloads',
    exists: true,
  },
];

const sampleFavorites: FileNode[] = [
  {
    id: 'vol-local-c:/Projects',
    volumeId: 'vol-local-c',
    parentId: 'vol-local-c:/',
    path: '/Projects',
    parentPath: '/',
    name: 'Projects',
    kind: 'folder',
    kindLabel: '文件夹',
    sizeBytes: 0,
    modifiedAt: '2026-12-01T10:00:00Z',
    createdAt: '2026-12-01T10:00:00Z',
  },
];

describe('tray utilities', () => {
  afterEach(() => {
    localStorage.removeItem(TRAY_PREFERENCES_STORAGE_KEY);
  });

  it('normalizes partial/invalid tray preferences with defaults', () => {
    const normalized = normalizeTrayPreferences({
      showTrayIcon: false,
      closeAction: 'invalid' as unknown as 'exit',
      launchAtStartup: true,
      lastPromptedVersion: '2.0.0',
    });
    expect(normalized).toEqual({
      ...DEFAULT_TRAY_PREFERENCES,
      showTrayIcon: false,
      closeAction: 'minimize_to_tray',
      launchAtStartup: true,
      lastPromptedVersion: '2.0.0',
    });
  });

  it('determines when to show the post-update prompt vs ask-on-close prompt', () => {
    // Post-update first close
    expect(
      shouldShowClosePrompt(
        { ...DEFAULT_TRAY_PREFERENCES, promptOnFirstCloseAfterUpdate: true, lastPromptedVersion: '1.0.0' },
        '1.1.0'
      )
    ).toEqual({ show: true, reason: 'post_update' });

    // Already acknowledged on current version, minimize_to_tray -> no prompt
    expect(
      shouldShowClosePrompt(
        { ...DEFAULT_TRAY_PREFERENCES, promptOnFirstCloseAfterUpdate: true, lastPromptedVersion: '1.1.0' },
        '1.1.0'
      )
    ).toEqual({ show: false, reason: null });

    // Close action is 'ask' -> ask_on_close prompt
    expect(
      shouldShowClosePrompt(
        {
          ...DEFAULT_TRAY_PREFERENCES,
          closeAction: 'ask',
          promptOnFirstCloseAfterUpdate: true,
          lastPromptedVersion: '1.1.0',
        },
        '1.1.0'
      )
    ).toEqual({ show: true, reason: 'ask_on_close' });

    // Tray icon disabled -> never prompts
    expect(
      shouldShowClosePrompt(
        { ...DEFAULT_TRAY_PREFERENCES, showTrayIcon: false, closeAction: 'ask', lastPromptedVersion: null },
        '1.1.0'
      )
    ).toEqual({ show: false, reason: null });
  });

  it('persists and loads cached tray preferences from localStorage', () => {
    const custom = {
      ...DEFAULT_TRAY_PREFERENCES,
      closeAction: 'exit' as const,
      launchAtStartup: true,
      lastPromptedVersion: '1.3.0',
    };
    saveCachedTrayPreferences(custom);
    expect(loadCachedTrayPreferences()).toEqual(custom);
  });
});

describe('TrayClosePromptModal', () => {
  afterEach(cleanup);

  it('displays post-update badge, transfer warning when choosing exit, and submits choice + remember flag', () => {
    const onConfirm = vi.fn();
    const onOpenTraySettings = vi.fn();
    const onCancel = vi.fn();

    render(
      <TrayClosePromptModal
        open
        reason="post_update"
        appVersion="1.2.3"
        activeTransferCount={2}
        mountedRemoteCount={1}
        onConfirm={onConfirm}
        onOpenTraySettings={onOpenTraySettings}
        onCancel={onCancel}
      />
    );

    expect(screen.getByText(/更新后首次关闭/)).toBeTruthy();
    expect(screen.getByText('v1.2.3')).toBeTruthy();

    // Switch to direct exit -> displays active transfer warning
    fireEvent.click(screen.getByRole('radio', { name: /直接退出/ }));
    expect(screen.getByText(/当前有 2 项传输进行中/)).toBeTruthy();

    // Toggle off "remember"
    fireEvent.click(screen.getByRole('checkbox'));

    // Submit exit choice
    fireEvent.click(screen.getByRole('button', { name: '退出' }));
    expect(onConfirm).toHaveBeenCalledWith('exit', false);

    // Open tray settings link
    fireEvent.click(screen.getByRole('button', { name: '托盘设置' }));
    expect(onOpenTraySettings).toHaveBeenCalledTimes(1);

    // Escape cancels
    fireEvent.keyDown(window, { key: 'Escape' });
    expect(onCancel).toHaveBeenCalledTimes(1);
  });
});

describe('TrayContextMenu', () => {
  afterEach(cleanup);

  it('supports primary actions, Quick Access / Mounts / Close Behavior submenus, and Quit', () => {
    const handlers = {
      onClose: vi.fn(),
      onToggleWindow: vi.fn(),
      onNewTab: vi.fn(),
      onNavigate: vi.fn(),
      onOpenVolume: vi.fn(),
      onReconnectVolume: vi.fn(),
      onOpenMountModal: vi.fn(),
      onOpenTransfers: vi.fn(),
      onToggleLaunchAtStartup: vi.fn(),
      onChangeCloseAction: vi.fn(),
      onCheckUpdates: vi.fn(),
      onOpenSettings: vi.fn(),
      onOpenFeedback: vi.fn(),
      onQuit: vi.fn(),
    };

    render(
      <TrayContextMenu
        open
        position={{ x: 400, y: 400, anchorBottom: true }}
        appVersion="1.2.3"
        windowVisible
        trayPreferences={DEFAULT_TRAY_PREFERENCES}
        volumes={sampleVolumes}
        systemFolders={sampleSystemFolders}
        favoriteNodes={sampleFavorites}
        activeTransferCount={1}
        updateAvailableVersion="1.3.0"
        {...handlers}
      />
    );

    expect(screen.getByText('正在传输 1 个任务')).toBeTruthy();
    expect(screen.getByText('v1.3.0')).toBeTruthy();

    // Quick Access submenu
    fireEvent.click(screen.getByRole('menuitem', { name: /快速访问/ }));
    const quickMenu = screen.getByRole('menu', { name: '快速访问子菜单' });
    fireEvent.click(within(quickMenu).getByRole('menuitem', { name: '桌面' }));
    expect(handlers.onNavigate).toHaveBeenCalledWith({
      type: 'folder',
      address: { volumeId: 'vol-local-c', path: '/Users/Demo/Desktop' },
    });

    // Mounts submenu -> disconnected NFS triggers reconnect
    fireEvent.click(screen.getByRole('menuitem', { name: /挂载与存储卷/ }));
    const mountsMenu = screen.getByRole('menu', { name: '挂载与存储卷子菜单' });
    fireEvent.click(within(mountsMenu).getByRole('menuitem', { name: /Studio NAS/ }));
    expect(handlers.onReconnectVolume).toHaveBeenCalledWith('vol-nfs-nas');

    // Close action submenu
    fireEvent.click(screen.getByRole('menuitem', { name: /关闭按钮行为/ }));
    const closeMenu = screen.getByRole('menu', { name: '关闭按钮行为子菜单' });
    fireEvent.click(within(closeMenu).getByRole('menuitemradio', { name: '直接退出 Filer' }));
    expect(handlers.onChangeCloseAction).toHaveBeenCalledWith('exit');

    // Launch at startup toggle
    fireEvent.click(screen.getByRole('menuitemcheckbox', { name: '开机自动启动' }));
    expect(handlers.onToggleLaunchAtStartup).toHaveBeenCalledTimes(1);

    // Quit
    fireEvent.click(screen.getByRole('menuitem', { name: /退出 Filer/ }));
    expect(handlers.onQuit).toHaveBeenCalledTimes(1);
  });
});

describe('SystemTrayWidget', () => {
  afterEach(cleanup);

  it('renders simulated taskbar tray icon, hidden overlay, and dismissible balloon notifications', () => {
    const onTrayIconClick = vi.fn();
    const onTrayIconContextMenu = vi.fn();
    const onRestoreWindow = vi.fn();
    const onRelaunchInBrowser = vi.fn();
    const onDismissBalloon = vi.fn();
    const onDisableBalloons = vi.fn();
    const onOpenTraySettings = vi.fn();

    render(
      <SystemTrayWidget
        isDesktopHost={false}
        appVersion="1.2.3"
        trayPreferences={DEFAULT_TRAY_PREFERENCES}
        windowHiddenToTray
        appExitedInBrowser={false}
        activeTransferCount={0}
        mountedRemoteCount={1}
        updateAvailableVersion={null}
        balloons={[
          {
            id: 'b-1',
            title: 'Filer 已最小化到系统托盘',
            message: '点击右下角托盘图标可随时恢复窗口。',
            tone: 'info',
            createdAt: Date.now(),
            allowSuppress: true,
          },
        ]}
        onTrayIconClick={onTrayIconClick}
        onTrayIconContextMenu={onTrayIconContextMenu}
        onRestoreWindow={onRestoreWindow}
        onRelaunchInBrowser={onRelaunchInBrowser}
        onDismissBalloon={onDismissBalloon}
        onDisableBalloons={onDisableBalloons}
        onOpenTraySettings={onOpenTraySettings}
      />
    );

    expect(screen.getByText('Filer 正在系统托盘中后台运行')).toBeTruthy();
    expect(screen.getByText('Filer 已最小化到系统托盘')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '不再显示托盘通知' }));
    expect(onDisableBalloons).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole('button', { name: '打开主窗口' }));
    expect(onRestoreWindow).toHaveBeenCalledTimes(1);

    const trayBtn = screen.getByRole('button', { name: /Filer 系统托盘图标/ });
    fireEvent.click(trayBtn);
    expect(onTrayIconClick).toHaveBeenCalledTimes(1);

    fireEvent.contextMenu(trayBtn);
    expect(onTrayIconContextMenu).toHaveBeenCalledTimes(1);
  });
});
