import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  AppConfigSnapshot,
  DirectoryListing,
  FileNode,
  NfsConnectionStateChangedEvent,
  StorageAddress,
  StorageVolume,
  TransferTask,
  TrayActionEvent,
  TrayContextMenuRequestedEvent,
  WindowCloseRequestedEvent,
} from './types';
import { BridgeRpcError } from './bridge/hostBridge';
import { filerApi } from './services/filerApi';

const {
  listeners,
  mockLocalVolume,
  mockNfsVolume,
  rootEntries,
  projectsEntries,
  defaultConfig,
  listDirectoryMock,
  createDirectoryMock,
  updateCheckMock,
  updateDownloadMock,
  updateInstallMock,
  updateUpdatesConfigMock,
} = vi.hoisted(() => {
  const hoistedListeners = {
    volumesChanged: new Set<(evt: { volumeId: string; action: 'registered' | 'updated' | 'unregistered' }) => void>(),
    directoryChanged: new Set<(evt: unknown) => void>(),
    transferUpdated: new Set<(task: TransferTask) => void>(),
    nfsStateChanged: new Set<(evt: NfsConnectionStateChangedEvent) => void>(),
    windowStateChanged: new Set<(state: unknown) => void>(),
    updateProgress: new Set<(evt: unknown) => void>(),
    trayAction: new Set<(evt: TrayActionEvent) => void>(),
    trayContextMenuRequested: new Set<(evt: TrayContextMenuRequestedEvent) => void>(),
    windowCloseRequested: new Set<(evt: WindowCloseRequestedEvent) => void>(),
    windowHiddenToTrayChanged: new Set<(evt: { hidden: boolean }) => void>(),
  };

  const localVol: StorageVolume = {
    id: 'vol-local-c',
    name: '本地磁盘 (C:)',
    subtitle: 'NTFS · 500 GB',
    category: 'local',
    rootFolderId: 'vol-local-c:/',
    rootPath: '/',
    mounted: true,
    readOnly: false,
    usedBytes: 200 * 1024 ** 3,
    totalBytes: 500 * 1024 ** 3,
    fileSystem: 'NTFS',
  };

  const nfsVol: StorageVolume = {
    id: 'vol-nfs-lab',
    name: 'Lab NFS',
    subtitle: '10.0.0.8:/export',
    category: 'nfs',
    rootFolderId: 'vol-nfs-lab:/',
    rootPath: '/',
    mounted: true,
    readOnly: false,
    usedBytes: 10 * 1024 ** 3,
    totalBytes: 100 * 1024 ** 3,
    fileSystem: 'NFSv3 (TCP)',
    connectionState: 'connected',
    nfsConfig: {
      host: '10.0.0.8',
      port: 2049,
      exportPath: '/export',
      protocol: 'NFSv3 (TCP)',
      uid: 1000,
      gid: 1000,
      privilegedSourcePort: false,
      directoryCache: true,
      readOnly: false,
      authMode: 'AUTH_SYS',
    },
  };

  const rootItems: FileNode[] = [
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
    {
      id: 'vol-local-c:/readme.md',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/',
      path: '/readme.md',
      parentPath: '/',
      name: 'readme.md',
      kind: 'code',
      kindLabel: 'Markdown 文档',
      extension: 'md',
      sizeBytes: 2048,
      modifiedAt: '2026-12-02T10:00:00Z',
      createdAt: '2026-12-01T10:00:00Z',
    },
  ];

  const projectItems: FileNode[] = [
    {
      id: 'vol-local-c:/Projects/filer-spec.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/filer-spec.txt',
      parentPath: '/Projects',
      name: 'filer-spec.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 512,
      modifiedAt: '2026-12-03T10:00:00Z',
      createdAt: '2026-12-03T10:00:00Z',
    },
  ];

  const cfg: AppConfigSnapshot = {
    schemaVersion: 1,
    ui: {
      viewMode: 'list',
      sortField: 'name',
      sortDirection: 'asc',
      darkMode: false,
      sidebarCollapsed: false,
      sidebarSections: { favorites: false, local: false, cloud: false, nfs: false },
      inspectorOpen: false,
      showJunctions: false,
      showHiddenFiles: false,
      restoreTabsOnStartup: true,
      rememberWindowBounds: true,
      tray: {
        showTrayIcon: true,
        closeAction: 'exit',
        minimizeToTrayOnMinimize: false,
        startMinimizedToTray: false,
        launchAtStartup: false,
        trayClickAction: 'toggle_window',
        showTrayBalloonNotifications: true,
        keepMountsAliveInTray: true,
        promptOnFirstCloseAfterUpdate: false,
        lastPromptedVersion: '1.0.1',
      },
    },
    savedNfsMounts: [],
    favorites: [],
    recents: [],
    session: {
      tabs: [{ type: 'folder', volumeId: 'vol-local-c', path: '/' }],
      activeTabIndex: 0,
    },
    credentials: [],
    recoveredFromCorruption: false,
  };

  return {
    listeners: hoistedListeners,
    mockLocalVolume: localVol,
    mockNfsVolume: nfsVol,
    rootEntries: rootItems,
    projectsEntries: projectItems,
    defaultConfig: cfg,
    listDirectoryMock: vi.fn<(address: StorageAddress) => Promise<DirectoryListing>>(),
    createDirectoryMock: vi.fn(),
    updateCheckMock: vi.fn(),
    updateDownloadMock: vi.fn(),
    updateInstallMock: vi.fn(),
    updateUpdatesConfigMock: vi.fn(),
  };
});

vi.mock('./services/filerApi', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./services/filerApi')>();
  return {
    ...actual,
    filerApi: {
      mode: 'host',
      isDemoMode: false,
      isDesktopHost: true,
      ping: vi.fn().mockResolvedValue({ pong: true }),
      getPreviewStreamUrl: vi.fn().mockReturnValue(null),
      events: {
        onWindowStateChanged: (fn: (s: unknown) => void) => {
          listeners.windowStateChanged.add(fn);
          return () => listeners.windowStateChanged.delete(fn);
        },
        onVolumesChanged: (fn: (e: { volumeId: string; action: 'registered' | 'updated' | 'unregistered' }) => void) => {
          listeners.volumesChanged.add(fn);
          return () => listeners.volumesChanged.delete(fn);
        },
        onDirectoryChanged: (fn: (e: unknown) => void) => {
          listeners.directoryChanged.add(fn);
          return () => listeners.directoryChanged.delete(fn);
        },
        onTransferUpdated: (fn: (t: TransferTask) => void) => {
          listeners.transferUpdated.add(fn);
          return () => listeners.transferUpdated.delete(fn);
        },
        onNfsConnectionStateChanged: (fn: (e: NfsConnectionStateChangedEvent) => void) => {
          listeners.nfsStateChanged.add(fn);
          return () => listeners.nfsStateChanged.delete(fn);
        },
        onUpdateProgress: (fn: (e: unknown) => void) => {
          listeners.updateProgress.add(fn);
          return () => listeners.updateProgress.delete(fn);
        },
        onCloudGatewayStateChanged: () => () => {},
        onCloudGatewayProgress: () => () => {},
        onTrayAction: (fn: (e: TrayActionEvent) => void) => {
          listeners.trayAction.add(fn);
          return () => listeners.trayAction.delete(fn);
        },
        onTrayContextMenuRequested: (fn: (e: TrayContextMenuRequestedEvent) => void) => {
          listeners.trayContextMenuRequested.add(fn);
          return () => listeners.trayContextMenuRequested.delete(fn);
        },
        onWindowCloseRequested: (fn: (e: WindowCloseRequestedEvent) => void) => {
          listeners.windowCloseRequested.add(fn);
          return () => listeners.windowCloseRequested.delete(fn);
        },
        onWindowHiddenToTrayChanged: (fn: (e: { hidden: boolean }) => void) => {
          listeners.windowHiddenToTrayChanged.add(fn);
          return () => listeners.windowHiddenToTrayChanged.delete(fn);
        },
      },
      windowControls: {
        getState: vi.fn().mockResolvedValue({ isMaximized: false, isMinimized: false, isFocused: true }),
        minimize: vi.fn().mockResolvedValue({ isMaximized: false, isMinimized: true, isFocused: false }),
        toggleMaximize: vi.fn().mockResolvedValue({ isMaximized: true, isMinimized: false, isFocused: true }),
        close: vi.fn().mockResolvedValue({ closing: true }),
        hideToTray: vi.fn().mockResolvedValue({ hidden: true }),
        showFromTray: vi.fn().mockResolvedValue({ shown: true }),
        quit: vi.fn().mockResolvedValue({ quitting: true }),
        startDrag: vi.fn().mockResolvedValue({ dragging: false }),
      },
      tray: {
        syncConfig: vi.fn().mockResolvedValue({ synced: true }),
        syncMenu: vi.fn().mockResolvedValue({ synced: true }),
        showBalloon: vi.fn().mockResolvedValue({ shown: true }),
        setAutoStart: vi.fn().mockResolvedValue({ enabled: false }),
      },
      storage: {
        listVolumes: vi.fn().mockResolvedValue([mockLocalVolume, mockNfsVolume]),
        refreshLocalVolumes: vi.fn().mockResolvedValue([mockLocalVolume]),
        listSystemFolders: vi.fn().mockResolvedValue([]),
        getVolume: vi.fn().mockResolvedValue(mockLocalVolume),
        listDirectory: vi.fn((addr: StorageAddress) => listDirectoryMock(addr)),
        getNode: vi.fn().mockResolvedValue(rootEntries[0]),
        createDirectory: (...args: unknown[]) => createDirectoryMock(...args),
        createFile: vi.fn(),
        move: vi.fn(),
        copy: vi.fn(),
        delete: vi.fn().mockResolvedValue({ deleted: true }),
        search: vi.fn().mockResolvedValue({ searchId: 's1', query: '', matches: [], truncated: false }),
        cancelSearch: vi.fn().mockResolvedValue({ cancelled: true, searchId: 's1' }),
        getRecycleBinInfo: vi.fn().mockResolvedValue({ supported: true, itemCount: 0, totalBytes: 0 }),
        listRecycleBinItems: vi.fn().mockResolvedValue([]),
        restoreRecycleBinItems: vi.fn().mockResolvedValue({ count: 1 }),
        deleteRecycleBinItems: vi.fn().mockResolvedValue({ count: 1 }),
        openRecycleBin: vi.fn().mockResolvedValue({ opened: true }),
        emptyRecycleBin: vi.fn().mockResolvedValue({ emptied: true }),
        listDemoTrash: vi.fn().mockReturnValue([]),
        restoreDemoTrash: vi.fn(),
        watchDirectory: vi.fn().mockResolvedValue({
          watching: true,
          watchKey: 'active',
          volumeId: 'vol-local-c',
          path: '/',
          folderId: 'vol-local-c:/',
        }),
        unwatchDirectory: vi.fn().mockResolvedValue({ unwatched: true, watchKey: 'active' }),
        getPreview: vi.fn().mockResolvedValue({
          kind: 'text',
          textContent: '# Filer README',
          bytesRead: 14,
          truncated: false,
          encoding: 'UTF-8',
        }),
        releasePreview: vi.fn().mockResolvedValue({ released: true }),
        openWithDefaultApp: vi.fn().mockResolvedValue({ opened: true, nativePath: 'C:\\readme.md' }),
        openDirectoryInExplorer: vi.fn().mockResolvedValue({ opened: true }),
        revealInExplorer: vi.fn().mockResolvedValue({ revealed: true, nativePath: 'C:\\readme.md' }),
        resolveNativePath: vi.fn().mockResolvedValue({ nativePath: 'C:\\' }),
      },
      nfs: {
        discoverExports: vi.fn().mockResolvedValue({ host: '10.0.0.8', protocol: 'NFSv3 (TCP)', exports: [] }),
        mount: vi.fn().mockResolvedValue(mockNfsVolume),
        setDrive: vi.fn(),
        unmount: vi.fn().mockResolvedValue({ unmounted: true, volumeId: 'vol-nfs-lab' }),
        getVolumeStat: vi.fn(),
        setPosixMode: vi.fn(),
        getAcl: vi.fn(),
        resolveSymlink: vi.fn(),
        reconnect: vi.fn().mockResolvedValue({ ...mockNfsVolume, connectionState: 'connected' }),
        checkHealth: vi.fn().mockResolvedValue([mockNfsVolume]),
      },
      diagnostics: {
        getLogInfo: vi.fn().mockResolvedValue({
          logDirectory: 'C:\\Users\\Demo\\AppData\\Local\\Filer\\logs',
          retainedFileCount: 1,
          totalSizeBytes: 1024,
          loggingEnabled: true,
        }),
        openLogDirectory: vi.fn().mockResolvedValue({ opened: true, logDirectory: 'C:\\logs' }),
        reportClientError: vi.fn().mockResolvedValue({ logged: true }),
      },
      cloud: {
        getPresets: vi.fn().mockResolvedValue({
          webLoginSupported: true,
          presets: [
            {
              id: 'jianguoyun',
              name: '坚果云',
              badge: '官方直连',
              description: '登录坚果云账号后直接连接云盘',
              defaultDisplayName: '坚果云',
              defaultEndpoint: 'https://dav.jianguoyun.com/dav',
              endpointPlaceholder: 'https://dav.jianguoyun.com/dav',
              requiresEndpointConfiguration: false,
              usesBuiltInGateway: false,
              defaultRoot: '/',
              defaultLoginUrl: 'https://www.jianguoyun.com/d/login',
              supportsWebLogin: true,
              preferredAuthMode: 'web_login',
              captureCookieNames: ['session'],
              captureTokenKeys: ['token'],
            },
            {
              id: 'aliyun',
              name: '阿里云盘',
              badge: '内置服务',
              description: '通过内置 WebDAV 网关连接阿里云盘，无需外部部署',
              defaultDisplayName: '阿里云盘',
              defaultEndpoint: '',
              endpointPlaceholder: '由内置 WebDAV 服务自动分配',
              requiresEndpointConfiguration: false,
              usesBuiltInGateway: true,
              defaultRoot: '/',
              defaultLoginUrl: 'https://www.alipan.com/sign/in',
              supportsWebLogin: false,
              preferredAuthMode: 'builtin_gateway',
              captureCookieNames: ['token', 'session'],
              captureTokenKeys: ['token', 'access_token'],
            },
            {
              id: 'nextcloud',
              name: 'Nextcloud',
              badge: '私有云',
              description: '填写 Nextcloud WebDAV 地址后，登录账号并连接',
              defaultDisplayName: 'Nextcloud',
              defaultEndpoint: '',
              endpointPlaceholder: 'https://cloud.example.com/remote.php/dav/files/username',
              requiresEndpointConfiguration: true,
              usesBuiltInGateway: false,
              defaultRoot: '/',
              defaultLoginUrl: '',
              supportsWebLogin: true,
              preferredAuthMode: 'web_login',
              captureCookieNames: ['nc_token'],
              captureTokenKeys: ['token'],
            },
          ],
        }),
        startWebLogin: vi.fn().mockResolvedValue({
          captured: true,
          cancelled: false,
          credentialKey: 'cloud:weblogin:mock-key',
          accountHint: 'user@cloud',
          hasBearerToken: true,
          hasCookie: true,
          cookieCount: 2,
          message: '登录成功',
        }),
        testConnection: vi.fn().mockResolvedValue({
          reachable: true,
          provider: 'WebDAV',
          endpoint: 'http://127.0.0.1:15244/dav',
          rootPath: '/',
          totalBytes: 1024 * 1024 * 1024,
          usedBytes: 1024 * 1024,
          message: '连接测试通过',
        }),
        signInAndMount: vi.fn().mockResolvedValue({
          volume: {
            id: 'cloud-managed-1',
            name: '阿里云盘',
            subtitle: '直连挂载',
            category: 'cloud',
            rootFolderId: 'cloud-managed-1:/',
            rootPath: '/',
            mounted: true,
            usedBytes: 1024 * 1024,
            totalBytes: 1024 * 1024 * 1024,
            fileSystem: '云盘',
            cloudConfig: {
              provider: 'WebDAV',
              endpoint: 'http://127.0.0.1:15244/dav',
              bucketOrRoot: '/filer-aliyun',
              account: '',
              syncMode: '直连挂载',
            },
            connectionState: 'connected',
          },
        }),
        mount: vi.fn().mockImplementation(async (request) => ({
          id: 'vol-cloud-external',
          name: request.displayName,
          category: 'cloud',
          rootFolderId: 'vol-cloud-external:/',
          rootPath: '/',
          mounted: true,
          cloudConfig: request.config,
        })),
        unmount: vi.fn().mockResolvedValue({ unmounted: true, volumeId: 'vol-cloud-aliyun' }),
        reconnect: vi.fn(),
        googleDriveStatus: vi.fn().mockResolvedValue({ status: null }),
        signInAgain: vi.fn(),
        refreshQuota: vi.fn(),
        mountDemo: vi.fn(),
        unmountDemo: vi.fn(),
      },
      transfer: {
        beginSubmission: vi.fn().mockResolvedValue('submission'),
        endSubmission: vi.fn().mockResolvedValue(undefined),
        enqueue: vi.fn(),
        list: vi.fn().mockResolvedValue([]),
        get: vi.fn(),
        cancel: vi.fn(),
        retry: vi.fn(),
        clearCompleted: vi.fn().mockResolvedValue({ cleared: 0 }),
      },
      config: {
        get: vi.fn().mockResolvedValue(defaultConfig),
        updateUi: vi.fn().mockResolvedValue(defaultConfig.ui),
        updateUpdates: (...args: unknown[]) => updateUpdatesConfigMock(...args),
        saveNfsMount: vi.fn().mockResolvedValue([]),
        removeNfsMount: vi.fn().mockResolvedValue({ removed: true, volumeId: 'vol-nfs-lab' }),
        saveCloudMount: vi.fn().mockResolvedValue([]),
        removeCloudMount: vi.fn().mockResolvedValue({ removed: true, volumeId: 'vol-cloud-aliyun' }),
        setFavorites: vi.fn().mockResolvedValue([]),
        setRecents: vi.fn().mockResolvedValue([]),
        updateSession: vi.fn().mockResolvedValue(defaultConfig.session),
        updateWindowBounds: vi.fn().mockResolvedValue(null),
        resolvePaths: vi.fn().mockResolvedValue({ valid: [], invalid: [] }),
        setCredential: vi.fn(),
        hasCredential: vi.fn().mockResolvedValue({ key: '', exists: false }),
        deleteCredential: vi.fn().mockResolvedValue({ key: '', deleted: false }),
      },
      updates: {
        confirmStartup: vi.fn().mockResolvedValue({ autoCheckOnStartup: false }),
        getStatus: vi.fn().mockResolvedValue({
          currentVersion: '1.0.1',
          installKind: 'installed',
          installScope: 'user',
          preferences: { autoCheckOnStartup: false },
          lastCheck: null,
          progress: {
            version: '',
            phase: 'idle',
            bytesReceived: 0,
            totalBytes: null,
            percent: 0,
            sha256Verified: false,
          },
        }),
        check: (...args: unknown[]) => updateCheckMock(...args),
        download: (...args: unknown[]) => updateDownloadMock(...args),
        cancelDownload: vi.fn().mockResolvedValue({ cancelled: true }),
        reveal: vi.fn().mockResolvedValue({ revealed: true }),
        install: (...args: unknown[]) => updateInstallMock(...args),
        openReleasePage: vi.fn().mockResolvedValue({ opened: true, url: 'https://github.com/GaTTGeng/Filer/releases' }),
      },
    },
  };
});

import { App } from './App';

describe('App core state flows', () => {
  beforeEach(() => {
    listeners.volumesChanged.clear();
    listeners.directoryChanged.clear();
    listeners.transferUpdated.clear();
    listeners.nfsStateChanged.clear();
    listeners.windowStateChanged.clear();
    listeners.updateProgress.clear();
    listeners.trayAction.clear();
    listeners.trayContextMenuRequested.clear();
    listeners.windowCloseRequested.clear();
    listeners.windowHiddenToTrayChanged.clear();
    localStorage.removeItem('filer:tray-preferences:v1');

    updateCheckMock.mockReset().mockResolvedValue({
      currentVersion: '1.0.1',
      installKind: 'installed',
      installScope: 'user',
      updateAvailable: false,
      isSkipped: false,
      checkedAtUtc: new Date().toISOString(),
      release: null,
    });
    updateDownloadMock.mockReset();
    updateInstallMock.mockReset();
    updateUpdatesConfigMock.mockReset().mockResolvedValue({ autoCheckOnStartup: true });

    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.volumeId === 'vol-local-c' && address.path === '/Projects') {
        return {
          address,
          entries: projectsEntries,
          listedAtUtc: new Date().toISOString(),
        };
      }
      if (address.volumeId === 'vol-nfs-lab') {
        return {
          address,
          entries: [],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });
  });

  afterEach(() => {
    cleanup();
    vi.clearAllMocks();
  });

  describe('appearance preferences', () => {
    afterEach(() => {
      localStorage.removeItem('filer:appearance-theme');
      localStorage.removeItem('filer:ui-density');
      document.documentElement.classList.remove('dark', 'glass');
    });

    it('restores host settings over stale cache and saves theme, density and reset from Settings', async () => {
      localStorage.setItem('filer:appearance-theme', 'dark');
      localStorage.setItem('filer:ui-density', 'comfortable');
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, ui: { ...defaultConfig.ui, appearanceTheme: 'glass', uiDensity: 'compact' },
      });
      render(<App />);
      const row = (await screen.findByText('readme.md')).closest('tr');
      expect(document.documentElement.classList.contains('glass')).toBe(true);
      expect(document.documentElement.classList.contains('dark')).toBe(false);
      expect(row?.classList.contains('h-[29px]')).toBe(true);
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '外观' }));
      expect(screen.getByRole('radio', { name: /液态玻璃/ }).getAttribute('aria-checked')).toBe('true');

      const expectSaved = (appearanceTheme: string, uiDensity: string) => waitFor(() =>
        expect(filerApi.config.updateUi).toHaveBeenLastCalledWith(
          expect.objectContaining({ appearanceTheme, uiDensity, darkMode: appearanceTheme === 'dark' })
        )
      );
      await expectSaved('glass', 'compact');
      fireEvent.click(screen.getByRole('radio', { name: /浅色/ }));
      await expectSaved('light', 'compact');
      fireEvent.click(screen.getByRole('button', { name: '标准' }));
      await expectSaved('light', 'comfortable');
      fireEvent.click(screen.getByRole('radio', { name: /深色/ }));
      fireEvent.click(screen.getByRole('button', { name: '紧凑' }));
      await expectSaved('dark', 'compact');
      fireEvent.click(screen.getByRole('tab', { name: '反馈与关于' }));
      fireEvent.click(screen.getByRole('button', { name: '重置偏好' }));
      await expectSaved('light', 'comfortable');
    });

    it('imports WebView-only preferences when the host has only the legacy darkMode flag', async () => {
      localStorage.setItem('filer:appearance-theme', 'glass');
      localStorage.setItem('filer:ui-density', 'compact');
      render(<App />);
      await screen.findByText('readme.md');
      await waitFor(() => expect(filerApi.config.updateUi).toHaveBeenCalledWith(
        expect.objectContaining({ appearanceTheme: 'glass', uiDensity: 'compact', darkMode: false })
      ));
    });
  });

  it('bootstraps volumes and initial directory, navigates into a subfolder, and handles back navigation', async () => {
    render(<App />);

    // Initial directory entries render from mocked host backend
    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
      expect(screen.getByText('readme.md')).toBeTruthy();
    });

    // Double-click folder to navigate into /Projects
    fireEvent.doubleClick(screen.getByText('Projects'));

    await waitFor(() => {
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
    });

    // Click the back button (first enabled button inside the navigation bar, or breadcrumb root)
    const navButtons = Array.from(document.querySelectorAll('button')).filter(
      (btn) => btn.querySelector('.lucide-chevron-left') !== null
    );
    expect(navButtons.length).toBeGreaterThan(0);
    fireEvent.click(navButtons[0]);

    await waitFor(() => {
      expect(screen.getByText('readme.md')).toBeTruthy();
    });
  });

  describe('desktop title bar', () => {
    const button = (name: string) => screen.getByRole('button', { name });

    it('routes title gestures to the host without dragging tabs or caption buttons', async () => {
      render(<App />);
      await screen.findByText('Projects');
      const title = screen.getByRole('banner').firstElementChild!;
      const controls = filerApi.windowControls;
      for (const target of [screen.getByRole('tab'), button('最小化'), button('最大化'), button('关闭')]) {
        fireEvent.mouseDown(target);
        fireEvent.doubleClick(target);
      }
      expect(controls.startDrag).not.toHaveBeenCalled();
      expect(controls.toggleMaximize).not.toHaveBeenCalled();
      fireEvent.mouseDown(title);
      fireEvent.mouseDown(title, { detail: 2 });
      fireEvent.doubleClick(title);
      expect(controls.startDrag).toHaveBeenCalledOnce();
      expect(controls.toggleMaximize).toHaveBeenCalledOnce();
      await screen.findByRole('button', { name: '向下还原' });
      act(() => listeners.windowStateChanged.forEach(handler => handler({ isMaximized: false })));
      fireEvent.click(button('最大化'));
      expect(controls.toggleMaximize).toHaveBeenCalledTimes(2);
      fireEvent.click(button('最小化'));
      expect(controls.minimize).toHaveBeenCalledOnce();
    });

    it('leaves native activation of the close button on an inactive tab intact', async () => {
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(button('新建标签页'));
      const first = screen.getAllByRole('tab')[0];
      const close = within(first).getByRole('button', { name: '关闭标签页' });
      for (const key of ['Enter', ' ']) {
        expect(fireEvent.keyDown(close, { key })).toBe(true);
        expect(first.getAttribute('aria-selected')).toBe('false');
      }
      fireEvent.click(close);
      expect(screen.getAllByRole('tab')).toHaveLength(1);
      expect(filerApi.windowControls.close).not.toHaveBeenCalled();
    });

    it('saves the latest session and window preferences before a single native close', async () => {
      render(<App />);
      await screen.findByText('Projects');
      const close = button('关闭');
      const add = button('新建标签页');
      fireEvent.click(button('偏好设置与诊断'));
      const remember = screen.getByRole('switch', { name: '记住上次窗口位置与尺寸' });
      const dismiss = button('关闭设置窗口');
      let finish!: (ui: AppConfigSnapshot['ui']) => void;
      vi.mocked(filerApi.config.updateUi).mockReturnValueOnce(new Promise(resolve => { finish = resolve; }));
      fireEvent.click(remember);
      fireEvent.click(dismiss);
      fireEvent.click(add);
      fireEvent.click(close);
      fireEvent.click(close);
      expect(filerApi.config.updateUi).toHaveBeenLastCalledWith(expect.objectContaining({ rememberWindowBounds: false }));
      expect(filerApi.config.updateSession).toHaveBeenLastCalledWith({
        tabs: [defaultConfig.session.tabs[0], defaultConfig.session.tabs[0]], activeTabIndex: 1,
      });
      expect(filerApi.windowControls.close).not.toHaveBeenCalled();
      await act(async () => finish(defaultConfig.ui));
      expect(filerApi.windowControls.close).toHaveBeenCalledOnce();
    });

    it('does not trap users in the window if a save stalls', async () => {
      render(<App />);
      await screen.findByText('Projects');
      const close = button('关闭');
      const add = button('新建标签页');
      vi.useFakeTimers();
      try {
        vi.mocked(filerApi.config.updateSession).mockReturnValueOnce(new Promise(() => {}));
        fireEvent.click(add);
        fireEvent.click(close);
        expect(filerApi.windowControls.close).not.toHaveBeenCalled();
        await act(async () => { await vi.advanceTimersByTimeAsync(1000); });
        expect(filerApi.windowControls.close).toHaveBeenCalledOnce();
      } finally {
        vi.useRealTimers();
      }
    });
  });

  describe('current location toolbar', () => {
    const refresh = () => screen.getByRole<HTMLButtonElement>('button', { name: '刷新' });
    const explorer = () => screen.getByRole<HTMLButtonElement>('button', { name: '在系统资源管理器中打开' });

    it('rereads a nested folder once, keeps its path and opens it instead of selecting it in its parent', async () => {
      render(<App />);
      fireEvent.doubleClick(await screen.findByText('Projects'));
      fireEvent.click(await screen.findByText('filer-spec.txt'));
      const address = { volumeId: mockLocalVolume.id, path: '/Projects' };
      fireEvent.click(explorer());
      expect(filerApi.storage.openDirectoryInExplorer).toHaveBeenCalledWith(address);
      expect(filerApi.storage.revealInExplorer).not.toHaveBeenCalled();

      let finish!: (value: DirectoryListing) => void;
      listDirectoryMock.mockClear().mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
      fireEvent.click(refresh());
      expect(refresh().disabled).toBe(true);
      fireEvent.click(refresh());
      fireEvent.keyDown(window, { key: 'F5' });
      fireEvent.keyDown(window, { key: 'r', ctrlKey: true });
      await act(async () => finish({ address, entries: [], listedAtUtc: new Date().toISOString() }));
      await screen.findByText('此文件夹为空');
      expect(refresh().disabled).toBe(false);
      expect(listDirectoryMock.mock.calls).toEqual([[address]]);
      expect(filerApi.storage.listVolumes).toHaveBeenCalledOnce();
      expect(filerApi.storage.refreshLocalVolumes).not.toHaveBeenCalled();
    });

    it('refreshes the live remote directory without mounting or using a saved letter, and permits retry', async () => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        mockLocalVolume, { ...mockNfsVolume, nfsConfig: { ...mockNfsVolume.nfsConfig!, driveLetter: 'T:' } },
      ]);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByText('Lab NFS'));
      await screen.findByText('此文件夹为空');
      expect(explorer().disabled).toBe(true);
      expect(explorer().getAttribute('aria-description')).toContain('盘符映射');
      fireEvent.click(explorer());
      expect(filerApi.storage.openDirectoryInExplorer).not.toHaveBeenCalled();
      listDirectoryMock.mockClear().mockRejectedValueOnce(new Error('无法刷新测试目录'));
      fireEvent.click(refresh());
      await screen.findAllByText(/无法刷新测试目录/);
      expect(refresh().disabled).toBe(false);
      fireEvent.click(refresh());
      await screen.findByText('此文件夹为空');
      const address = { volumeId: mockNfsVolume.id, path: '/' };
      expect(listDirectoryMock.mock.calls).toEqual([[address], [address]]);
      expect(filerApi.storage.listDirectory).toHaveBeenLastCalledWith(address, {
        includeHidden: false, bypassCache: true,
      });
      expect(filerApi.nfs.mount).not.toHaveBeenCalled();
      expect(filerApi.nfs.reconnect).not.toHaveBeenCalled();
    });

    it('sends only the storage address for a connected mapped share and reports a lost mapping', async () => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        mockLocalVolume, { ...mockNfsVolume, driveLetter: 'W:', readOnly: true },
      ]);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByText('Lab NFS'));
      await screen.findByText('此文件夹为空');
      expect(explorer().disabled).toBe(false);
      vi.mocked(filerApi.storage.openDirectoryInExplorer).mockRejectedValueOnce(new Error('盘符已失效'));
      fireEvent.click(explorer());
      await screen.findByText('盘符已失效');
      expect(filerApi.storage.openDirectoryInExplorer).toHaveBeenCalledWith({ volumeId: mockNfsVolume.id, path: '/' });
    });

    it('coalesces trash refreshes and disables Explorer if the host reports no Recycle Bin', async () => {
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByText('废纸篓'));
      await screen.findByText('Windows 系统回收站是空的');
      let finish!: (value: { supported: boolean; itemCount: number; totalBytes: number }) => void;
      vi.mocked(filerApi.storage.getRecycleBinInfo).mockClear()
        .mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
      vi.mocked(filerApi.storage.listRecycleBinItems).mockClear();
      fireEvent.click(refresh());
      expect(refresh().disabled).toBe(true);
      fireEvent.keyDown(window, { key: 'F5' });
      await act(async () => finish({ supported: false, itemCount: 0, totalBytes: 0 }));
      expect(filerApi.storage.getRecycleBinInfo).toHaveBeenCalledOnce();
      expect(filerApi.storage.listRecycleBinItems).not.toHaveBeenCalled();
      expect(screen.getByRole<HTMLButtonElement>('button', { name: '打开系统回收站' }).disabled).toBe(true);
    });
  });

  it('sorts by modification date within each level and keeps expanded children with their parent', async () => {
    const nested = {
      ...rootEntries[0], id: 'vol-local-c:/Projects/Docs', parentId: rootEntries[0].id,
      path: '/Projects/Docs', parentPath: '/Projects', name: 'Docs', modifiedAt: '2026-12-04T10:00:00Z',
    };
    listDirectoryMock.mockImplementation(async (address) => ({
      address,
      listedAtUtc: new Date().toISOString(),
      entries: address.path === '/' ? rootEntries : [nested, projectsEntries[0]],
    }));
    render(<App />);
    fireEvent.click(await screen.findByRole('button', { name: '展开 Projects' }));
    await screen.findByText('filer-spec.txt');
    const rowIds = () => Array.from(document.querySelectorAll('tr[data-file-id]'), (row) => row.getAttribute('data-file-id'));
    const [parent, file] = rootEntries;
    const child = projectsEntries[0];
    const date = screen.getByRole('columnheader', { name: '修改日期' });

    fireEvent.click(date);
    expect(rowIds()).toEqual([parent.id, child.id, nested.id, file.id]);
    fireEvent.click(date);
    expect(rowIds()).toEqual([file.id, parent.id, nested.id, child.id]);
    fireEvent.click(screen.getByRole('columnheader', { name: '名称' }));
    expect(rowIds()).toEqual([parent.id, nested.id, child.id, file.id]);
  });

  describe('storage controls', () => {
    const newEntryButton = () => screen.getByRole<HTMLButtonElement>('button', { name: '新建' });
    const createNewTextFileFromToolbar = () => {
      fireEvent.click(newEntryButton());
      fireEvent.click(screen.getByRole('menuitem', { name: /文本文档/ }));
    };
    const checkNfs = () => screen.getByRole<HTMLButtonElement>('button', {
      name: '检查连接 / 刷新容量：Lab NFS',
    });
    const root = { volumeId: mockLocalVolume.id, path: '/' };
    const hidden = {
      ...rootEntries[1], name: '.settings', path: '/.settings', id: 'vol-local-c:/.settings', isHidden: true,
    };
    const blank: FileNode = {
      ...rootEntries[1], name: '新建文件.txt', path: '/新建文件.txt', id: 'vol-local-c:/新建文件.txt',
      kind: 'document', kindLabel: '文本文档', sizeBytes: 0, extension: 'txt',
    };

    it('refreshes the directory and expanded rows, persists the switch and clears hidden selection', async () => {
      const child = {
        ...projectsEntries[0], name: 'private.txt', path: '/Projects/private.txt',
        id: 'vol-local-c:/Projects/private.txt', isHidden: true,
      };
      listDirectoryMock.mockImplementation(async (address) => ({
        address,
        listedAtUtc: new Date().toISOString(),
        entries: address.path === '/' ? [...rootEntries, hidden] : [...projectsEntries, child],
      }));
      render(<App />);
      fireEvent.click(await screen.findByRole('button', { name: '展开 Projects' }));
      await screen.findByText('filer-spec.txt');
      expect(filerApi.storage.listDirectory).toHaveBeenCalledWith(root, { includeHidden: false });
      expect(screen.queryByText(hidden.name)).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      const toggle = screen.getByRole('switch', { name: '显示隐藏文件' });
      expect(toggle.getAttribute('aria-checked')).toBe('false');
      fireEvent.click(toggle);
      await screen.findByText(child.name);
      expect(filerApi.storage.listDirectory).toHaveBeenCalledWith(root, { includeHidden: true });
      expect(filerApi.storage.listDirectory).toHaveBeenCalledWith(
        { ...root, path: '/Projects' }, { includeHidden: true }
      );
      await waitFor(() => expect(filerApi.config.updateUi).toHaveBeenCalledWith(
        expect.objectContaining({ showHiddenFiles: true })
      ));
      fireEvent.click(screen.getByRole('button', { name: '关闭设置窗口' }));
      fireEvent.click(screen.getByText(hidden.name));
      fireEvent.keyDown(window, { key: '>', code: 'Period', ctrlKey: true, shiftKey: true });
      await screen.findByText('filer-spec.txt');
      expect(screen.queryByText(child.name)).toBeNull();
      expect(screen.queryByText(hidden.name)).toBeNull();
      fireEvent.keyDown(window, { key: 'Delete' });
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      await waitFor(() => expect(filerApi.config.updateUi).toHaveBeenLastCalledWith(
        expect.objectContaining({ showHiddenFiles: false })
      ));
    });

    describe('filtered directory reconciliation', () => {
      const listing = (entries: FileNode[]) => ({
        address: root, entries, listedAtUtc: new Date().toISOString(),
      });
      const startUnfiltered = (entry: FileNode) => {
        vi.mocked(filerApi.config.get).mockResolvedValueOnce({
          ...defaultConfig, ui: { ...defaultConfig.ui, showHiddenFiles: true },
        });
        listDirectoryMock.mockResolvedValueOnce(listing([...rootEntries, entry]));
      };
      const refreshRoot = () => act(async () => {
        listeners.directoryChanged.forEach((notify) => notify({ ...root, folderId: mockLocalVolume.rootFolderId }));
      });
      const toggle = () => act(async () => { fireEvent.keyDown(window, { key: 'h', ctrlKey: true }); });

      it.each([
        ['c', 'copy', hidden],
        ['x', 'move', { ...hidden, id: 'vol-local-c:/settings', path: '/settings', name: 'settings' }],
      ] as const)('preserves a hidden %s source across repeated filtered refreshes', async (key, operation, source) => {
        startUnfiltered(source);
        render(<App />);
        fireEvent.click(await screen.findByText(source.name));
        fireEvent.keyDown(window, { key, ctrlKey: true });
        await toggle();
        await refreshRoot();
        expect(screen.queryByText(source.name)).toBeNull();
        expect(filerApi.storage.listDirectory).toHaveBeenLastCalledWith(root, { includeHidden: false });
        fireEvent.doubleClick(screen.getByText('Projects'));
        await screen.findByText('filer-spec.txt');
        vi.mocked(filerApi.transfer.enqueue).mockResolvedValueOnce({
          id: 'transfer', status: 'pending', title: source.name, totalBytes: 1, transferredBytes: 0,
          sourceLabel: 'source', targetLabel: 'target', speedLabel: '', protocolHint: 'local',
        });
        await act(async () => { fireEvent.keyDown(window, { key: 'v', ctrlKey: true }); });
        expect(filerApi.transfer.enqueue).toHaveBeenCalledWith(expect.objectContaining({
          operation, source: { ...root, path: source.path },
          destination: { ...root, path: '/Projects/' + source.name },
        }));
      });

      it.each([false, true])('preserves a favorite below an omitted folder (known=%s)', async (known) => {
        const parent = { ...rootEntries[0], name: 'Private', path: '/Private', id: 'vol-local-c:/Private', isSystem: true };
        const child = {
          ...projectsEntries[0], parentId: parent.id, parentPath: parent.path,
          path: '/Private/filer-spec.txt', id: 'vol-local-c:/Private/filer-spec.txt',
        };
        vi.mocked(filerApi.config.get).mockResolvedValueOnce({
          ...defaultConfig, ui: { ...defaultConfig.ui, showHiddenFiles: known },
          favorites: [{ ...root, path: child.path }],
        });
        vi.mocked(filerApi.config.resolvePaths)
          .mockResolvedValueOnce({ valid: [child], invalid: [] })
          .mockRejectedValueOnce(new Error('Cannot revalidate while offline'));
        if (known) listDirectoryMock.mockResolvedValueOnce(listing([...rootEntries, parent]));
        render(<App />);
        await screen.findByText('Projects');
        if (known) await toggle();
        await refreshRoot();
        await act(async () => { fireEvent.click(screen.getByText('星标收藏')); });
        expect(screen.getByText(child.name)).toBeTruthy();
      });

      it.each([false, true])('clears a deleted source with includeHidden=%s', async (includeHidden) => {
        const source = includeHidden ? hidden : rootEntries[1];
        if (includeHidden) startUnfiltered(source);
        render(<App />);
        fireEvent.click(await screen.findByText(source.name));
        fireEvent.keyDown(window, { key: 'c', ctrlKey: true });
        listDirectoryMock.mockResolvedValueOnce(listing([rootEntries[0]]));
        await refreshRoot();
        expect(screen.queryByText(source.name)).toBeNull();
        fireEvent.contextMenu(screen.getByText('Projects').closest('table')!);
        expect(screen.getByText('粘贴项目').closest('button')!.disabled).toBe(true);
      });
    });

    it('hydrates the preference, reruns search and leaves editable fields alone', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, ui: { ...defaultConfig.ui, showHiddenFiles: true },
      });
      const result = {
        query: 'settings', entries: [hidden], truncated: false, scannedDirectories: 1, durationMs: 1,
      };
      vi.mocked(filerApi.storage.search)
        .mockResolvedValueOnce(result)
        .mockResolvedValueOnce({ ...result, entries: [] });
      render(<App />);
      await screen.findByText('Projects');
      expect(filerApi.storage.listDirectory).toHaveBeenCalledWith(root, { includeHidden: true });
      fireEvent.keyDown(window, { key: 'f', ctrlKey: true });
      const search = screen.getByRole('textbox', { name: '搜索文件' });
      fireEvent.keyDown(search, { key: 'h', ctrlKey: true });
      fireEvent.change(search, { target: { value: 'settings' } });
      await screen.findByText(hidden.name);
      expect(screen.queryByRole('button', { name: '新建' })).toBeNull();
      expect(screen.getByRole<HTMLButtonElement>('button', { name: '新建', hidden: true }).disabled).toBe(true);
      expect(filerApi.storage.search).toHaveBeenCalledWith(
        expect.objectContaining({ query: 'settings', includeHidden: true }), expect.anything()
      );
      search.blur();
      fireEvent.keyDown(window, { key: 'h', ctrlKey: true });
      await waitFor(() => expect(filerApi.storage.search).toHaveBeenLastCalledWith(
        expect.objectContaining({ query: 'settings', includeHidden: false }), expect.anything()
      ));
      expect(screen.queryByText(hidden.name)).toBeNull();
    });

    it('creates a blank file from the canvas without overwriting, then starts inline rename', async () => {
      const second = { ...blank, name: '新建文件 2.txt', path: '/新建文件 2.txt', id: 'vol-local-c:/新建文件 2.txt' };
      listDirectoryMock.mockResolvedValueOnce({
        address: root, entries: [...rootEntries, blank], listedAtUtc: new Date().toISOString(),
      });
      vi.mocked(filerApi.storage.createFile).mockResolvedValueOnce(second);
      vi.mocked(filerApi.storage.move).mockResolvedValueOnce({
        ...second, name: 'notes.txt', id: 'vol-local-c:/notes.txt', path: '/notes.txt',
      });
      render(<App />);
      fireEvent.contextMenu((await screen.findByText('Projects')).closest('table')!);
      fireEvent.mouseEnter(screen.getByText('新建'));
      fireEvent.click(screen.getByText('新建'));
      fireEvent.click(screen.getByRole('menuitem', { name: /文本文档/ }));
      const editor = await screen.findByDisplayValue(second.name);
      expect(filerApi.storage.createFile).toHaveBeenCalledWith(
        { ...root, path: second.path }, { overwrite: false, templateId: 'txt' }
      );
      fireEvent.change(editor, { target: { value: 'notes.txt' } });
      fireEvent.keyDown(editor, { key: 'Enter' });
      await screen.findByText('notes.txt');
      expect(filerApi.storage.move).toHaveBeenCalledWith(
        { ...root, path: second.path }, { ...root, path: '/notes.txt' }, 'fail'
      );
    });

    it('passes the selected toolbar template to storage and uses the returned file metadata', async () => {
      const workbook: FileNode = {
        ...blank, id: 'vol-local-c:/新建 Excel 表格.xlsx', path: '/新建 Excel 表格.xlsx',
        name: '新建 Excel 表格.xlsx', extension: 'xlsx', sizeBytes: 1500, kindLabel: '文稿',
      };
      vi.mocked(filerApi.storage.createFile).mockResolvedValueOnce(workbook);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(newEntryButton());
      fireEvent.click(screen.getByRole('menuitem', { name: /Excel 表格/ }));
      await screen.findByDisplayValue(workbook.name);
      expect(filerApi.storage.createFile).toHaveBeenCalledWith(
        { ...root, path: workbook.path }, { overwrite: false, templateId: 'xlsx' }
      );
    });

    it('does not leave an invisible deletion target after renaming the new file to a dotfile', async () => {
      vi.mocked(filerApi.storage.createFile).mockResolvedValueOnce(blank);
      vi.mocked(filerApi.storage.move).mockResolvedValueOnce(hidden);
      render(<App />);
      await screen.findByText('Projects');
      createNewTextFileFromToolbar();
      const editor = await screen.findByDisplayValue(blank.name);
      fireEvent.change(editor, { target: { value: hidden.name } });
      // Dispatch when the rename first reaches the DOM, without waiting for passive effects.
      let delivered = false;
      const observer = new MutationObserver(() => {
        if (!screen.queryByText('已重命名为「.settings」')) return;
        observer.disconnect();
        window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete', bubbles: true }));
        delivered = true;
      });
      observer.observe(document.body, { childList: true, subtree: true, characterData: true });
      try {
        fireEvent.keyDown(editor, { key: 'Enter' });
        await waitFor(() => expect(delivered).toBe(true));
      } finally {
        observer.disconnect();
      }
      expect(screen.queryByText(hidden.name)).toBeNull();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      expect(screen.queryByRole('alertdialog')).toBeNull();
    });

    it('does not start editing in another directory after a slow toolbar create', async () => {
      let finish!: (node: FileNode) => void;
      vi.mocked(filerApi.storage.createFile).mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
      render(<App />);
      const folder = await screen.findByText('Projects');
      createNewTextFileFromToolbar();
      expect(newEntryButton().disabled).toBe(true);
      fireEvent.doubleClick(folder);
      await screen.findByText('filer-spec.txt');
      await act(async () => finish(blank));
      expect(screen.queryByDisplayValue(blank.name)).toBeNull();
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
      expect(newEntryButton().disabled).toBe(false);
    });

    it('blocks new files on read-only mounts and virtual views', async () => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        { ...mockLocalVolume, readOnly: true }, { ...mockNfsVolume, readOnly: true },
      ]);
      render(<App />);
      const folder = await screen.findByText('Projects');
      expect(newEntryButton().disabled).toBe(true);
      fireEvent.contextMenu(folder.closest('table')!);
      expect(screen.getByText('新建').closest('button')!.disabled).toBe(true);
      fireEvent.keyDown(document, { key: 'Escape' });
      for (const label of ['Lab NFS', '星标收藏', '最近使用']) {
        fireEvent.click(screen.getByText(label));
        expect(newEntryButton().disabled).toBe(true);
      }
      fireEvent.click(screen.getByText('废纸篓'));
      expect(screen.queryByRole('button', { name: '新建' })).toBeNull();
      expect(filerApi.storage.createFile).not.toHaveBeenCalled();
    });

    it('reconciles a local disk refresh without dropping or probing remote mounts', async () => {
      const usb = { ...mockLocalVolume, id: 'vol-usb', name: 'Fixture USB', rootFolderId: 'vol-usb:/' };
      vi.mocked(filerApi.storage.refreshLocalVolumes)
        .mockRejectedValueOnce(new Error('枚举磁盘失败'))
        .mockResolvedValueOnce([mockLocalVolume, usb]);
      render(<App />);
      await screen.findByText('Projects');
      const refresh = screen.getByRole('button', { name: '刷新磁盘' });
      fireEvent.click(refresh);
      await screen.findByText('枚举磁盘失败');
      fireEvent.click(refresh);
      await screen.findByText(usb.name);
      expect(screen.getByText(mockNfsVolume.name)).toBeTruthy();
      expect(filerApi.storage.refreshLocalVolumes).toHaveBeenCalledTimes(2);
      expect(filerApi.storage.listVolumes).toHaveBeenCalledTimes(1);
      expect(filerApi.nfs.checkHealth).not.toHaveBeenCalled();
    });

    it('checks only the chosen NFS mount, refreshes its capacity and skips stats on disconnect', async () => {
      const gb = 1024 ** 3;
      vi.mocked(filerApi.nfs.getVolumeStat).mockResolvedValueOnce({
        volumeId: mockNfsVolume.id, totalBytes: 50 * gb, usedBytes: 7 * gb,
        freeBytes: 43 * gb, availableBytes: 43 * gb, totalFiles: 10, freeFiles: 5, availableFiles: 5,
      });
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(checkNfs());
      expect(checkNfs().disabled).toBe(true);
      await screen.findByText('43.0 GB 空闲');
      expect(filerApi.nfs.checkHealth).toHaveBeenCalledWith(mockNfsVolume.id);
      expect(filerApi.nfs.getVolumeStat).toHaveBeenCalledWith(mockNfsVolume.id);
      expect(screen.getByText('Projects')).toBeTruthy();
      vi.mocked(filerApi.nfs.checkHealth).mockResolvedValueOnce([{
        ...mockNfsVolume, connectionState: 'disconnected', connectionError: 'NFS 测试连接超时',
      }]);
      fireEvent.click(checkNfs());
      await screen.findByText('已断开');
      expect(screen.queryByText('43.0 GB 空闲')).toBeNull();
      expect(filerApi.nfs.getVolumeStat).toHaveBeenCalledTimes(1);
    });

    it('ignores late health replies after a mount disappears', async () => {
      let finish!: (volumes: StorageVolume[]) => void;
      vi.mocked(filerApi.nfs.checkHealth).mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(checkNfs());
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([mockLocalVolume]);
      await act(async () => {
        listeners.volumesChanged.forEach((fn) => fn({ volumeId: mockNfsVolume.id, action: 'unregistered' }));
        finish([mockNfsVolume]);
      });
      expect(filerApi.nfs.getVolumeStat).not.toHaveBeenCalled();
      expect(screen.queryByRole('button', { name: /检查连接/ })).toBeNull();
    });

    it('does not offer health checks for unmounted NFS records', async () => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        mockLocalVolume, { ...mockNfsVolume, mounted: false },
      ]);
      render(<App />);
      await screen.findByText('Projects');
      expect(screen.queryByRole('button', { name: /检查连接/ })).toBeNull();
    });
  });

  describe('directory junction visibility', () => {
    const junction: FileNode = {
      ...rootEntries[0],
      id: 'vol-local-c:/Documents and Settings',
      path: '/Documents and Settings',
      name: 'Documents and Settings',
      kindLabel: '目录联接',
      isJunction: true,
    };
    const childJunction: FileNode = {
      ...junction,
      id: 'vol-local-c:/Projects/My Music',
      parentId: rootEntries[0].id,
      parentPath: '/Projects',
      path: '/Projects/My Music',
      name: 'My Music',
    };

    beforeEach(() => {
      listDirectoryMock.mockImplementation(async (address) => ({
        address,
        entries:
          address.path === '/Projects'
            ? [...projectsEntries, childJunction]
            : [...rootEntries, junction],
        listedAtUtc: new Date().toISOString(),
      }));
      // jsdom lacks the scrolling method used by the columns view.
      if (!Element.prototype.scrollTo) {
        Element.prototype.scrollTo = vi.fn();
        return () => { Reflect.deleteProperty(Element.prototype, 'scrollTo'); };
      }
    });

    function openJunctionSwitch() {
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      return screen.getByRole('switch', { name: '显示目录联接（Junction）' });
    }

    it('hides junctions by default, toggles cached rows and counts, and saves the preference', async () => {
      render(<App />);
      fireEvent.click(await screen.findByRole('button', { name: '展开 Projects' }));
      await screen.findByText('filer-spec.txt');
      expect(screen.queryByText(junction.name)).toBeNull();
      expect(screen.queryByText(childJunction.name)).toBeNull();
      expect(screen.getByText('2 项')).toBeTruthy();

      const calls = listDirectoryMock.mock.calls.length;
      const toggle = openJunctionSwitch();
      expect(toggle.getAttribute('aria-checked')).toBe('false');
      fireEvent.click(toggle);
      expect(toggle.getAttribute('aria-checked')).toBe('true');
      expect(screen.getByText(junction.name)).toBeTruthy();
      expect(screen.getByText(childJunction.name)).toBeTruthy();
      expect(screen.getByText('3 项')).toBeTruthy();
      await waitFor(() => {
        expect(filerApi.config.updateUi).toHaveBeenCalledWith(
          expect.objectContaining({ showJunctions: true })
        );
      });

      vi.mocked(filerApi.config.updateUi).mockClear();
      fireEvent.click(screen.getByText(junction.name));
      expect(screen.getByText('已选 1 / 共 3 项')).toBeTruthy();
      fireEvent.click(toggle);
      expect(screen.queryByText(junction.name)).toBeNull();
      expect(screen.queryByText(childJunction.name)).toBeNull();
      expect(screen.getByText('2 项')).toBeTruthy();
      await waitFor(() => {
        expect(filerApi.config.updateUi).toHaveBeenCalledWith(
          expect.objectContaining({ showJunctions: false })
        );
      });
      fireEvent.click(toggle);
      expect(screen.getByText('3 项')).toBeTruthy();
      expect(listDirectoryMock).toHaveBeenCalledTimes(calls);
    });

    it.each(['icons', 'columns', 'gallery'] as const)('honors saved visibility in %s', async (viewMode) => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig,
        ui: { ...defaultConfig.ui, viewMode, showJunctions: true },
      });
      render(<App />);
      await screen.findAllByText(junction.name);
      const toggle = openJunctionSwitch();
      expect(toggle.getAttribute('aria-checked')).toBe('true');
      fireEvent.click(toggle);
      expect(screen.queryAllByText(junction.name)).toHaveLength(0);
      expect(screen.getByText('2 项')).toBeTruthy();
    });

    it('filters cached search matches without hiding symbolic links', async () => {
      vi.mocked(filerApi.storage.search).mockResolvedValueOnce({
        query: 'My',
        entries: [
          childJunction,
          {
            ...rootEntries[0],
            id: 'vol-local-c:/My link',
            path: '/My link',
            name: 'My link',
            isSymlink: true,
          },
        ],
        truncated: false,
        scannedDirectories: 2,
        durationMs: 1,
      });
      render(<App />);
      await screen.findByText('readme.md');
      fireEvent.keyDown(window, { key: 'f', ctrlKey: true });
      fireEvent.change(screen.getByRole('textbox', { name: '搜索文件' }), { target: { value: 'My' } });
      await screen.findByText('My link');
      expect(screen.queryByText(childJunction.name)).toBeNull();
      expect(screen.getByText(/共 1 项匹配/)).toBeTruthy();
      fireEvent.click(openJunctionSwitch());
      expect(screen.getByText(childJunction.name)).toBeTruthy();
      expect(screen.getByText(/共 2 项匹配/)).toBeTruthy();
      expect(filerApi.storage.search).toHaveBeenCalledTimes(1);
    });
  });

  it('surfaces directory load errors and recovers when retrying', async () => {
    let shouldFail = true;
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.volumeId === 'vol-nfs-lab' && shouldFail) {
        throw new BridgeRpcError({
          code: -32023,
          message: 'NFS 请求超时',
          data: {
            errorCode: 'NETWORK_TIMEOUT',
            rpcCode: -32023,
            message: 'NFS 请求超时',
            retryable: true,
          },
        });
      }
      return {
        address,
        entries:
          address.volumeId === 'vol-nfs-lab'
            ? [
                {
                  id: 'vol-nfs-lab:/recovered.txt',
                  volumeId: 'vol-nfs-lab',
                  parentId: 'vol-nfs-lab:/',
                  path: '/recovered.txt',
                  parentPath: '/',
                  name: 'recovered.txt',
                  kind: 'document',
                  kindLabel: '文本文档',
                  extension: 'txt',
                  sizeBytes: 128,
                  modifiedAt: '2026-12-03T10:00:00Z',
                  createdAt: '2026-12-03T10:00:00Z',
                },
              ]
            : rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    // Navigate to NFS volume -> fails with NETWORK_TIMEOUT
    fireEvent.click(screen.getByText('Lab NFS'));

    await waitFor(() => {
      expect(screen.getAllByText('NFS 请求超时').length).toBeGreaterThan(0);
    });

    // Recover on retry
    shouldFail = false;
    fireEvent.click(screen.getByRole('button', { name: /重试/ }));

    await waitFor(() => {
      expect(screen.getByText('recovered.txt')).toBeTruthy();
      expect(screen.queryByRole('button', { name: /重试/ })).toBeNull();
    });
  });

  it('reacts to real-time NFS connection state and transfer progress events', async () => {
    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    // Emit NFS disconnect event -> sidebar displays disconnected badge
    act(() => {
      listeners.nfsStateChanged.forEach((fn) =>
        fn({
          volumeId: 'vol-nfs-lab',
          state: 'disconnected',
          message: '连接已断开',
          errorCode: 'NetworkUnreachable',
          updatedAtUtc: new Date().toISOString(),
        })
      );
    });

    await waitFor(() => {
      expect(screen.getByText('已断开')).toBeTruthy();
    });

    // Emit running transfer event -> active transfer count badge renders
    act(() => {
      listeners.transferUpdated.forEach((fn) =>
        fn({
          id: 'tx-live-1',
          title: 'dataset.tar',
          sourceLabel: '本地磁盘 (C:)',
          targetLabel: 'Lab NFS',
          operation: 'copy',
          totalBytes: 1000,
          transferredBytes: 500,
          speedLabel: '12 MB/s',
          status: 'running',
          protocolHint: 'NFSv3',
          createdAtUtc: new Date().toISOString(),
        })
      );
    });

    await waitFor(() => {
      const transferBtn = Array.from(document.querySelectorAll('button')).find(
        (btn) => btn.querySelector('.lucide-arrow-down-up') !== null
      );
      expect(transferBtn).toBeTruthy();
      expect(transferBtn?.textContent).toContain('1');
    });
  });

  describe('saved NFS mounts', () => {
    const input = (label: string) => screen.getByLabelText(label) as HTMLInputElement;
    const fill = (label: string, value: string) => fireEvent.change(input(label), { target: { value } });
    const openNew = () => fireEvent.click(screen.getByRole('button', { name: '挂载 NFS 导出' }));

    it('uses direct TCP and pseudo-root paths for 4.1 without carrying v3-only flags', async () => {
      vi.mocked(filerApi.nfs.discoverExports).mockResolvedValueOnce({
        host: 'test.invalid', protocol: 'NFSv4.1 (实验)', exports: [{ path: '/projects', groups: [] }],
      });
      render(<App />);
      await screen.findByText('Lab NFS');
      openNew();
      fill('NFS 服务端主机 / IP', 'test.invalid');
      fill('Portmap 端口', '0');
      fireEvent.click(input('使用特权源端口'));
      fill('协议版本', 'NFSv4.1 (实验)');
      expect(screen.queryByLabelText('Portmap 端口')).toBeNull();
      expect(input('只读挂载').checked).toBe(true);
      fill('TCP 端口', '3049');
      fireEvent.click(screen.getByText('浏览伪根目录'));
      await waitFor(() => expect(input('导出路径 (Export Path)').value).toBe('/projects'));
      const endpoint = {
        host: 'test.invalid', port: 3049, protocol: 'NFSv4.1 (实验)',
        portmapPort: undefined, privilegedSourcePort: false,
      };
      expect(filerApi.nfs.discoverExports).toHaveBeenCalledWith(expect.objectContaining(endpoint));
      fill('导出路径 (Export Path)', '/projects/deep');
      fireEvent.click(screen.getByText('挂载 NFS'));
      await waitFor(() => expect(filerApi.nfs.mount).toHaveBeenCalledWith(expect.objectContaining({
        config: expect.objectContaining({
          ...endpoint, exportPath: '/projects/deep', readOnly: true, directoryCache: false,
        }),
      })));
    });

    it('starts blank on every open and isolates late discovery from the new draft', async () => {
      let finish!: () => void;
      vi.mocked(filerApi.nfs.discoverExports).mockImplementationOnce(() => new Promise((resolve) => {
        finish = () => resolve({
          host: 'test.invalid', protocol: 'NFSv3 (TCP)', exports: [{ path: '/stale', groups: [] }],
        });
      }));
      render(<App />);
      await screen.findByText('Lab NFS');
      openNew();
      expect(input('NFS 服务端主机 / IP').value).toBe('');
      expect(input('导出路径 (Export Path)').value).toBe('');
      expect(input('显示名称').value).toBe('');
      fill('NFS 服务端主机 / IP', 'test.invalid');
      fill('显示名称', 'Draft');
      fill('Portmap 端口', '3111');
      fill('AUTH_SYS UID', '44');
      fireEvent.click(input('只读挂载'));
      fireEvent.click(screen.getByText('探测导出目录'));
      expect(filerApi.nfs.discoverExports).toHaveBeenCalledWith(expect.objectContaining({
        host: 'test.invalid', portmapPort: 3111, uid: 44,
      }));

      fireEvent.keyDown(window, { key: 'Escape' });
      openNew();
      await act(async () => finish());
      expect(input('NFS 服务端主机 / IP').value).toBe('');
      expect(input('显示名称').value).toBe('');
      expect(input('Portmap 端口').value).toBe('111');
      expect(input('AUTH_SYS UID').value).toBe('1000');
      expect(input('只读挂载').checked).toBe(false);
      expect(input('导出路径 (Export Path)').value).toBe('');
      expect(screen.queryByText('/stale')).toBeNull();
      expect(filerApi.nfs.mount).not.toHaveBeenCalled();
    });

    it('edits an unmounted share in place, retains metadata and uses saved values for remount', async () => {
      const saved = {
        volumeId: 'vol-nfs-offline',
        displayName: 'Cold archive',
        autoMount: false,
        lastMountedAtUtc: '2026-01-01T00:00:00Z',
        credentialKey: 'test-key',
        config: { ...mockNfsVolume.nfsConfig!, driveLetter: 'S:', portmapPort: 2111, uid: 0 },
      };
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({ ...defaultConfig, savedNfsMounts: [saved] });
      vi.mocked(filerApi.config.saveNfsMount)
        .mockRejectedValueOnce(new Error('无法写入配置'))
        .mockImplementationOnce(async (record) => [record]);
      render(<App />);
      const edit = await screen.findByRole('button', { name: /编辑配置：Cold archive/ });
      expect(fireEvent.keyDown(edit, { key: 'Enter' })).toBe(true);
      fireEvent.click(edit);
      expect(input('显示名称').value).toBe('Cold archive');
      expect(input('NFS 服务端主机 / IP').value).toBe(saved.config.host);
      expect(input('TCP 端口').value).toBe('2049');
      expect(input('Portmap 端口').value).toBe('2111');
      expect(input('AUTH_SYS UID').value).toBe('0');
      expect(input('导出路径 (Export Path)').value).toBe(saved.config.exportPath);
      fill('显示名称', ' Backup ');
      fill('NFS 服务端主机 / IP', ' backup.test ');
      fill('导出路径 (Export Path)', '/archive');
      fill('Portmap 端口', '3111');
      fill('AUTH_SYS UID', '1024');
      fill('AUTH_SYS GID', '0');
      fireEvent.click(input('启用目录缓存 (READDIRPLUS)'));
      fireEvent.click(input('使用特权源端口'));
      fireEvent.click(input('只读挂载'));
      fireEvent.click(screen.getByText('保存配置'));
      await screen.findByText('无法写入配置');
      expect(input('显示名称').value).toBe(' Backup ');
      fireEvent.click(screen.getByText('保存配置'));
      await screen.findByText('Backup (未挂载)');
      const config = {
        ...saved.config, host: 'backup.test', exportPath: '/archive', portmapPort: 3111,
        uid: 1024, gid: 0, directoryCache: false, privilegedSourcePort: true, readOnly: true,
      };
      expect(filerApi.config.saveNfsMount).toHaveBeenLastCalledWith({ ...saved, displayName: 'Backup', config });
      expect(filerApi.nfs.mount).not.toHaveBeenCalled();
      expect(filerApi.config.removeNfsMount).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: /重新挂载：Backup/ }));
      await waitFor(() => expect(filerApi.nfs.mount).toHaveBeenCalledWith({
        volumeId: saved.volumeId, displayName: 'Backup', config,
      }));
    });

    it('prompts for remount instead of interrupting a live connection, and reopens the saved draft', async () => {
      vi.mocked(filerApi.config.saveNfsMount).mockImplementationOnce(async (record) => [record]);
      render(<App />);
      const edit = await screen.findByRole('button', { name: '编辑配置：Lab NFS' });
      fireEvent.click(edit);
      expect(screen.getByText(/保存不会中断当前连接/)).toBeTruthy();
      fill('显示名称', 'New name');
      fireEvent.click(screen.getByText('保存配置'));
      await screen.findByText('配置已保存，请卸载并重新挂载后生效');
      expect(filerApi.nfs.unmount).not.toHaveBeenCalled();
      expect(filerApi.nfs.mount).not.toHaveBeenCalled();
      fireEvent.click(edit);
      expect(input('显示名称').value).toBe('New name');
      fireEvent.click(screen.getByText('取消'));
      openNew();
      expect(input('显示名称').value).toBe('');
    });
  });

  it('signs in and mounts a managed cloud drive from Filer and still connects to a custom Nextcloud server', async () => {
    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    // Cloud storage section is visible in sidebar
    expect(screen.getByText('云盘存储')).toBeTruthy();

    // Bottom sidebar mount button opens MountModal on Cloud tab
    const mountButton = screen.getByRole('button', { name: '挂载云盘 / NFS' });
    fireEvent.click(mountButton);

    await waitFor(() => {
      expect(screen.getByText('连接云盘存储')).toBeTruthy();
    });

    // Cloud Advanced Settings button is completely removed
    expect(screen.queryByRole('button', { name: '高级设置' })).toBeNull();

    // Switching to AliyunDrive uses the built-in gateway with zero endpoint input required
    fireEvent.click(screen.getByRole('button', { name: /阿里云盘/ }));
    expect(screen.queryByLabelText('WebDAV 服务地址')).toBeNull();

    expect(screen.queryByRole('button', { name: '管理云盘账号' })).toBeNull();
    const signIn = screen.getByRole('button', { name: '登录并连接 阿里云盘' });
    vi.mocked(filerApi.cloud.signInAndMount).mockResolvedValueOnce({ volume: null });
    fireEvent.click(signIn);
    expect(await screen.findByText('已取消登录')).toBeTruthy();
    fireEvent.click(signIn);
    await waitFor(() => expect(filerApi.cloud.signInAndMount).toHaveBeenCalledWith('aliyun'));
    expect(filerApi.cloud.mount).not.toHaveBeenCalled();

    // Modal closes after successful mount; reopen and verify Nextcloud endpoint + web login + NFS tab
    await waitFor(() => {
      expect(screen.queryByText('连接云盘存储')).toBeNull();
    });
    fireEvent.click(mountButton);
    await waitFor(() => {
      expect(screen.getByText('连接云盘存储')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: /Nextcloud/ }));
    const nextcloudBtn = await screen.findByRole('button', { name: /登录并连接 Nextcloud/ });
    expect((nextcloudBtn as HTMLButtonElement).disabled).toBe(true);

    const endpointInput = screen.getByLabelText('WebDAV 服务地址');
    fireEvent.change(endpointInput, {
      target: { value: 'https://cloud.example.com/remote.php/dav/files/alice' },
    });
    expect((nextcloudBtn as HTMLButtonElement).disabled).toBe(false);

    fireEvent.click(nextcloudBtn);
    await waitFor(() => {
      expect(filerApi.cloud.startWebLogin).toHaveBeenCalledWith(
        expect.objectContaining({
          presetId: 'nextcloud',
          targetEndpoint: 'https://cloud.example.com/remote.php/dav/files/alice',
        })
      );
      expect(filerApi.cloud.mount).toHaveBeenCalledWith(
        expect.objectContaining({
          displayName: 'Nextcloud',
          credentialKey: 'cloud:weblogin:mock-key',
          config: expect.objectContaining({
            endpoint: 'https://cloud.example.com/remote.php/dav/files/alice',
            bucketOrRoot: '/',
            syncMode: '直连挂载',
            readOnly: false,
            allowInsecureTls: false,
          }),
        })
      );
    });

    // Reopen and switch to NFS tab
    await waitFor(() => {
      expect(screen.queryByText('连接云盘存储')).toBeNull();
    });
    fireEvent.click(mountButton);
    await waitFor(() => {
      expect(screen.getByText('连接云盘存储')).toBeTruthy();
    });
    const nfsButtons = screen.getAllByRole('button', { name: 'NFS 共享盘' });
    fireEvent.click(nfsButtons[nfsButtons.length - 1]);
    await waitFor(() => {
      expect(screen.getByText('挂载 NFS')).toBeTruthy();
    });

    expect(screen.queryByText('映射盘符')).toBeNull();
    expect(screen.queryByText('W:\\ (规划中)')).toBeNull();
    expect(screen.queryByText('NfsSharp')).toBeNull();

    // Pressing Escape closes the modal
    fireEvent.keyDown(window, { key: 'Escape' });
    await waitFor(() => {
      expect(screen.queryByText('挂载 NFS')).toBeNull();
    });
  });

  it('supports Basic-auth username/password mounting for external WebDAV presets and clears credentials on preset switch', async () => {
    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '挂载云盘 / NFS' }));
    await waitFor(() => {
      expect(screen.getByText('连接云盘存储')).toBeTruthy();
    });

    // Switch to Jianguoyun, enter Basic-auth credentials, then switch to Nextcloud to ensure they are cleared
    fireEvent.click(screen.getByRole('button', { name: '坚果云官方直连' }));
    expect(screen.queryByRole('button', { name: '高级设置' })).toBeNull();

    fireEvent.change(screen.getByLabelText('账号（可选）'), {
      target: { value: 'stale@jianguoyun.com' },
    });
    fireEvent.change(screen.getByLabelText('密码 / 应用密码（可选）'), {
      target: { value: 'stale-app-password' },
    });

    fireEvent.click(screen.getByRole('button', { name: /Nextcloud/ }));
    expect((screen.getByLabelText('账号（可选）') as HTMLInputElement).value).toBe('');
    expect((screen.getByLabelText('密码 / 应用密码（可选）') as HTMLInputElement).value).toBe('');

    // Enter Basic-auth endpoint and credentials for Nextcloud and mount directly without browser login
    fireEvent.change(screen.getByLabelText('WebDAV 服务地址'), {
      target: { value: 'https://dav.apache.example.com/files' },
    });
    fireEvent.change(screen.getByLabelText('账号（可选）'), {
      target: { value: 'davuser' },
    });
    fireEvent.change(screen.getByLabelText('密码 / 应用密码（可选）'), {
      target: { value: 'dav-basic-secret' },
    });

    const connectBtn = screen.getByRole('button', { name: /连接并挂载 Nextcloud/ });
    fireEvent.click(connectBtn);

    await waitFor(() => {
      expect(filerApi.cloud.mount).toHaveBeenCalledWith(
        expect.objectContaining({
          displayName: 'Nextcloud',
          config: expect.objectContaining({
            endpoint: 'https://dav.apache.example.com/files',
            account: 'davuser',
            syncMode: '直连挂载',
            readOnly: false,
            allowInsecureTls: false,
          }),
          credentials: {
            username: 'davuser',
            password: 'dav-basic-secret',
          },
        })
      );
    });
    expect(filerApi.cloud.startWebLogin).not.toHaveBeenCalled();
  });

  describe('QuickLook keyboard and clipboard handling', () => {
    const openPreview = async () => {
      render(<App />);
      const item = await screen.findByText('readme.md');
      fireEvent.click(item);
      // Prime the file clipboard so a leaked paste would have a source.
      fireEvent.keyDown(window, { key: 'c', ctrlKey: true });
      fireEvent.keyDown(window, { key: ' ' });
      return item;
    };

    it('preserves native text selection shortcuts and blocks background file operations until close', async () => {
      const item = await openPreview();
      const text = await screen.findByText('# Filer README');
      const dialog = screen.getByRole('dialog', { name: '快速预览：readme.md' });
      expect(document.activeElement).toBe(dialog);
      expect(item.closest('[inert]')).not.toBeNull();
      const range = document.createRange();
      range.selectNodeContents(text);
      window.getSelection()!.removeAllRanges();
      window.getSelection()!.addRange(range);
      for (const key of ['c', 'x', 'v']) {
        expect(fireEvent.keyDown(text, { key, ctrlKey: true })).toBe(true);
        expect(fireEvent.keyDown(text, { key, metaKey: true })).toBe(true);
      }
      expect(window.getSelection()?.toString()).toBe('# Filer README');
      fireEvent.keyDown(text, { key: 'F2' });
      fireEvent.keyDown(text, { key: 'Delete' });
      fireEvent.keyDown(text, { key: 'Delete', shiftKey: true });
      fireEvent.keyDown(text, { key: 'Enter' });
      expect(screen.queryByDisplayValue('readme.md')).toBeNull();
      expect(screen.queryByRole('alertdialog')).toBeNull();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      expect(filerApi.storage.openWithDefaultApp).not.toHaveBeenCalled();
      expect(filerApi.transfer.enqueue).not.toHaveBeenCalled();

      fireEvent.keyDown(dialog, { key: 'Escape' });
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(item.closest('[inert]')).toBeNull();
      fireEvent.keyDown(window, { key: 'F2' });
      expect(await screen.findByDisplayValue('readme.md')).toBeTruthy();
    });

    it.each(['video', 'audio'] as const)('leaves Space and seeking to the %s player but still accepts Escape', async (kind) => {
      vi.mocked(filerApi.storage.getPreview).mockResolvedValueOnce({
        kind, mimeType: kind + '/mp4', streamId: 'stream', sizeBytes: 128, bytesRead: 0, truncated: false,
      });
      vi.mocked(filerApi.getPreviewStreamUrl).mockReturnValue('/stream/test');
      try {
        await openPreview();
        const player = await waitFor(() => {
          const el = document.querySelector(kind + '[controls]');
          expect(el).not.toBeNull();
          return el!;
        });
        expect(fireEvent.keyDown(player, { key: ' ' })).toBe(true);
        expect(fireEvent.keyDown(player, { key: 'ArrowLeft' })).toBe(true);
        expect(player.isConnected).toBe(true);
        fireEvent.keyDown(player, { key: 'Escape' });
        expect(screen.queryByRole('dialog')).toBeNull();
        expect(filerApi.storage.releasePreview).toHaveBeenCalledWith('stream');
      } finally {
        vi.mocked(filerApi.getPreviewStreamUrl).mockReturnValue(null);
      }
    });

    it('only confirms a completed clipboard write and keeps Space native on the copy button', async () => {
      let finish!: () => void;
      const writeText = vi.fn(() => new Promise<void>((resolve) => { finish = resolve; }));
      vi.stubGlobal('navigator', { clipboard: { writeText } });
      try {
        await openPreview();
        const copy = await screen.findByRole('button', { name: '复制内容' });
        expect(fireEvent.keyDown(copy, { key: ' ' })).toBe(true);
        fireEvent.click(copy);
        expect(writeText).toHaveBeenCalledWith('# Filer README');
        expect(screen.queryByText('已复制')).toBeNull();
        await act(async () => finish());
        expect(screen.getByText('已复制')).toBeTruthy();
        fireEvent.keyDown(screen.getByText('# Filer README'), { key: ' ' });
        expect(screen.queryByRole('dialog')).toBeNull();
      } finally {
        vi.unstubAllGlobals();
      }
    });

    it.each(['unavailable', 'denied'])('offers manual copying when clipboard access is %s', async (reason) => {
      const clipboard = reason === 'denied'
        ? { writeText: vi.fn().mockRejectedValue(new Error('denied')) }
        : undefined;
      vi.stubGlobal('navigator', { clipboard });
      try {
        await openPreview();
        fireEvent.click(await screen.findByRole('button', { name: '复制内容' }));
        expect(await screen.findByText('复制失败，请手动复制')).toBeTruthy();
        expect(screen.queryByText('已复制')).toBeNull();
        fireEvent.click(screen.getByRole('button', { name: '关闭预览' }));
        expect(screen.queryByRole('dialog')).toBeNull();
      } finally {
        vi.unstubAllGlobals();
      }
    });
  });

  it('loads host-backed preview content in QuickLookModal for mounted cloud files', async () => {
    const cloudVolume: StorageVolume = {
      id: 'vol-cloud-webdav-preview',
      name: '坚果云',
      subtitle: 'dav.jianguoyun.com',
      category: 'cloud',
      rootPath: '/',
      rootFolderId: 'vol-cloud-webdav-preview:/',
      mounted: true,
      fileSystem: 'WebDAV',
      totalBytes: 1024 * 1024,
      usedBytes: 1024,
      connectionState: 'connected',
      cloudConfig: {
        provider: 'WebDAV',
        endpoint: 'https://dav.jianguoyun.com/dav',
        bucketOrRoot: '/',
        account: 'alice',
        syncMode: '直连挂载',
        readOnly: false,
        allowInsecureTls: false,
      },
    };

    const cloudFile: FileNode = {
      id: 'vol-cloud-webdav-preview:/cloud-note.md',
      parentId: 'vol-cloud-webdav-preview:/',
      volumeId: 'vol-cloud-webdav-preview',
      path: '/cloud-note.md',
      name: 'cloud-note.md',
      kind: 'document',
      kindLabel: 'Markdown 文档',
      sizeBytes: 24,
      modifiedAt: '2026-12-10T00:00:00Z',
      createdAt: '2026-12-10T00:00:00Z',
      extension: 'md',
      starred: false,
      cloudStatus: '仅云端',
    };

    vi.mocked(filerApi.storage.listVolumes).mockResolvedValue([mockLocalVolume, mockNfsVolume, cloudVolume]);
    listDirectoryMock.mockImplementation(async (address: StorageAddress): Promise<DirectoryListing> => {
      if (address.volumeId === cloudVolume.id) {
        return {
          address,
          entries: [cloudFile],
          listedAtUtc: '2026-12-10T00:00:00Z',
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: '2026-12-10T00:00:00Z',
      };
    });
    vi.mocked(filerApi.storage.getPreview).mockResolvedValue({
      kind: 'text',
      mimeType: 'text/markdown',
      sizeBytes: 32,
      textContent: 'Hello from WebDAV cloud preview!',
      bytesRead: 32,
      truncated: false,
      encoding: 'UTF-8',
    });

    try {
      render(<App />);

      await waitFor(() => {
        expect(screen.getByText('坚果云')).toBeTruthy();
      });

      fireEvent.click(screen.getByText('坚果云'));
      await waitFor(() => {
        expect(screen.getByText('cloud-note.md')).toBeTruthy();
      });

      fireEvent.doubleClick(screen.getByText('cloud-note.md'));

      await waitFor(() => {
        expect(filerApi.storage.getPreview).toHaveBeenCalledWith({
          volumeId: cloudVolume.id,
          path: '/cloud-note.md',
        });
        expect(screen.getByText('Hello from WebDAV cloud preview!')).toBeTruthy();
      });
    } finally {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValue([mockLocalVolume, mockNfsVolume]);
      vi.mocked(filerApi.storage.getPreview).mockResolvedValue({
        kind: 'text',
        mimeType: 'text/markdown',
        sizeBytes: 14,
        textContent: '# Filer README',
        bytesRead: 14,
        truncated: false,
        encoding: 'UTF-8',
      });
    }
  });

  it('allows removing a disconnected saved cloud mount from the sidebar', async () => {
    const savedCloudRecord = {
      volumeId: 'vol-cloud-webdav-saved',
      displayName: '已保存云盘',
      config: {
        provider: 'WebDAV',
        endpoint: 'https://dav.jianguoyun.com/dav',
        bucketOrRoot: '/',
        account: 'alice',
        syncMode: '直连挂载' as const,
        readOnly: false,
        allowInsecureTls: false,
      },
      autoMount: true,
      credentialKey: 'cloud:weblogin:saved-key',
      lastMountedAtUtc: '2026-12-10T00:00:00Z',
    };

    const origConfigGet = vi.mocked(filerApi.config.get).getMockImplementation();
    const baseConfig = await filerApi.config.get();
    vi.mocked(filerApi.config.get).mockResolvedValue({
      ...baseConfig,
      savedCloudMounts: [savedCloudRecord],
    });

    try {
      render(<App />);

      await waitFor(() => {
        expect(screen.getByText('已保存云盘 (未挂载)')).toBeTruthy();
      });

      const removeBtn = screen.getByRole('button', { name: '移除已保存的 已保存云盘 (未挂载)' });
      fireEvent.click(removeBtn);

      await waitFor(() => {
        expect(filerApi.config.removeCloudMount).toHaveBeenCalledWith('vol-cloud-webdav-saved');
      });
    } finally {
      if (origConfigGet) {
        vi.mocked(filerApi.config.get).mockImplementation(origConfigGet);
      } else {
        vi.mocked(filerApi.config.get).mockResolvedValue(baseConfig);
      }
    }
  });

  it('binds Enter key to open the selected folder and shows accurate delete action on NFS context menu', async () => {
    listDirectoryMock.mockImplementation(async (address: StorageAddress): Promise<DirectoryListing> => {
      if (address.volumeId === 'vol-nfs-lab') {
        return {
          address,
          entries: [
            {
              id: 'vol-nfs-lab:/remote.log',
              volumeId: 'vol-nfs-lab',
              parentId: 'vol-nfs-lab:/',
              path: '/remote.log',
              parentPath: '/',
              name: 'remote.log',
              kind: 'document',
              kindLabel: '文本文档',
              extension: 'log',
              sizeBytes: 64,
              modifiedAt: '2026-12-03T10:00:00Z',
              createdAt: '2026-12-03T10:00:00Z',
            },
          ],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: address.path === '/Projects' ? projectsEntries : rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Single-click selects Projects, then pressing Enter opens it
    fireEvent.click(screen.getByText('Projects'));
    fireEvent.keyDown(window, { key: 'Enter' });

    await waitFor(() => {
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
    });

    // Navigate to NFS volume and open context menu on an NFS file
    fireEvent.click(screen.getByText('Lab NFS'));
    await waitFor(() => {
      expect(screen.getByText('remote.log')).toBeTruthy();
    });

    fireEvent.contextMenu(screen.getByText('remote.log'));
    await waitFor(() => {
      expect(screen.getByText('删除…')).toBeTruthy();
    });
    expect(screen.queryByText('移到废纸篓')).toBeNull();
  });

  it.each(['cloud', 'nfs'] as const)('retains %s folder, selection and history across tray suspension, but not unmount', async (category) => {
    const remote: StorageVolume = { ...mockNfsVolume, category, name: 'Tray remote' };
    const folder = {
      ...rootEntries[0], volumeId: remote.id, id: `${remote.id}:/Projects`, parentId: `${remote.id}:/`,
    };
    const file = {
      ...projectsEntries[0], volumeId: remote.id, id: `${remote.id}:/Projects/tray-note.txt`,
      parentId: folder.id, path: '/Projects/tray-note.txt', name: 'tray-note.txt',
    };
    const list = vi.mocked(filerApi.storage.listVolumes);
    list.mockResolvedValueOnce([mockLocalVolume, remote]);
    listDirectoryMock.mockImplementation(async (address: StorageAddress): Promise<DirectoryListing> => ({
      address,
      entries: address.volumeId !== remote.id ? rootEntries : address.path === '/' ? [folder] : [file],
      listedAtUtc: '2026-12-10T00:00:00Z',
    }));
    const publish = async (action: 'registered' | 'unregistered', volumes: StorageVolume[]) => {
      list.mockResolvedValueOnce(volumes);
      await act(async () => listeners.volumesChanged.forEach((fn) => fn({ volumeId: remote.id, action })));
    };

    render(<App />);
    fireEvent.click(await screen.findByText(remote.name));
    fireEvent.doubleClick(await screen.findByText(folder.name, { selector: '[data-file-id] *' }));
    const item = (await screen.findByText(file.name)).closest('[data-file-id]')!;
    fireEvent.click(item);
    expect(item.getAttribute('aria-selected')).toBe('true');

    const countBefore = listDirectoryMock.mock.calls.length;
    await publish('unregistered', [mockLocalVolume, { ...remote, mounted: false, traySuspended: true }]);
    expect(listDirectoryMock).toHaveBeenCalledTimes(countBefore);
    expect(screen.getByText(file.name).closest('[data-file-id]')?.getAttribute('aria-selected')).toBe('true');

    await publish('registered', [mockLocalVolume, remote]);
    await waitFor(() => expect(listDirectoryMock.mock.calls.length).toBeGreaterThan(countBefore));
    expect(screen.getByText(file.name).closest('[data-file-id]')?.getAttribute('aria-selected')).toBe('true');

    fireEvent.keyDown(window, { key: 'ArrowLeft', altKey: true });
    await waitFor(() => expect(listDirectoryMock).toHaveBeenLastCalledWith({ volumeId: remote.id, path: '/' }));
    fireEvent.keyDown(window, { key: 'ArrowRight', altKey: true });
    await screen.findByText(file.name);

    await publish('unregistered', [mockLocalVolume]);
    await waitFor(() => expect(screen.queryByText(file.name)).toBeNull());
    expect(listDirectoryMock).toHaveBeenLastCalledWith({ volumeId: mockLocalVolume.id, path: '/' });
  });

  describe('keyboard navigation and multi-selection', () => {
    const press = (key: string, modifiers: KeyboardEventInit = {}) => fireEvent.keyDown(window, { key, ...modifiers });
    const selected = () => Array.from(
      document.querySelectorAll<HTMLElement>('[data-file-id][aria-selected="true"], [data-file-id][aria-pressed="true"]'),
      (el) => el.dataset.fileId
    );
    const file = (id: string) => document.querySelector<HTMLElement>('[data-file-id="' + id + '"]')!;
    const folder = rootEntries[0].id;
    const readme = rootEntries[1].id;
    const extra = { ...rootEntries[1], name: 'zz.md', path: '/zz.md', id: 'vol-local-c:/zz.md' };

    async function openView(viewMode: 'list' | 'icons' | 'columns' | 'gallery') {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({ ...defaultConfig, ui: { ...defaultConfig.ui, viewMode } });
      listDirectoryMock.mockImplementation(async (address) => ({
        address, entries: address.path === '/' ? [...rootEntries, extra] : projectsEntries,
        listedAtUtc: new Date().toISOString(),
      }));
      render(<App />);
      await screen.findByText('zz.md');
    }

    it.each(['list', 'icons', 'columns', 'gallery'] as const)('moves, extends, shrinks and toggles a range in %s', async (mode) => {
      await openView(mode);
      press('ArrowDown');
      expect(selected()).toEqual([folder]);
      press('ArrowRight', { shiftKey: true });
      press('ArrowRight', { shiftKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
      press('ArrowLeft', { shiftKey: true });
      expect(selected()).toEqual([folder, readme]);
      press('ArrowDown');
      expect(selected()).toEqual([extra.id]);
      expect(document.activeElement).toBe(file(extra.id));
      fireEvent.click(file(folder), { shiftKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
      fireEvent.click(file(readme), { ctrlKey: true });
      expect(selected()).toEqual([folder, extra.id]);
      fireEvent.contextMenu(file(extra.id));
      expect(selected()).toEqual([folder, extra.id]);
      press('Delete');
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      expect(fireEvent.keyDown(document, { key: 'Escape' })).toBe(false);
      expect(selected()).toEqual([folder, extra.id]);
      press('a', { ctrlKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
      press('Escape');
      expect(selected()).toEqual([]);
    });

    it('steps by the rendered grid width and reaches the short final row', async () => {
      await openView('icons');
      file(folder).parentElement!.style.gridTemplateColumns = '100px 100px';
      press('ArrowRight');
      press('ArrowDown');
      expect(selected()).toEqual([extra.id]);
      press('ArrowUp', { shiftKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
    });

    it('uses visible nested list order, but select-all only targets direct entries', async () => {
      await openView('list');
      fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
      await screen.findByText('filer-spec.txt');
      const child = projectsEntries[0].id;
      fireEvent.click(file(folder));
      fireEvent.click(file(readme), { shiftKey: true });
      expect(selected()).toEqual([folder, child, readme]);
      press('ArrowUp', { shiftKey: true });
      expect(selected()).toEqual([folder, child]);
      press('a', { ctrlKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
      fireEvent.click(file(child));
      fireEvent.click(screen.getByRole('button', { name: '收起 Projects' }));
      press('Delete');
      expect(selected()).toEqual([]);
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
    });

    it('never repeats deletion or dispatches an extra delete for a selected descendant', async () => {
      await openView('list');
      fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
      const child = await screen.findByText('filer-spec.txt');
      fireEvent.click(child);
      fireEvent.click(file(folder), { shiftKey: true });
      expect(selected()).toEqual([folder, projectsEntries[0].id]);
      press('Delete', { repeat: true });
      press('Delete', { ctrlKey: true });
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      await act(async () => { press('Delete'); });
      expect(filerApi.storage.delete).toHaveBeenCalledOnce();
      expect(filerApi.storage.delete).toHaveBeenCalledWith(
        { volumeId: mockLocalVolume.id, path: '/Projects' }, { recursive: true, useRecycleBin: true }
      );
    });

    it('does not move a child out of its selected folder when pasting a cut back in place', async () => {
      await openView('list');
      fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
      fireEvent.click(await screen.findByText('filer-spec.txt'));
      fireEvent.click(file(folder), { ctrlKey: true });
      expect(selected()).toEqual([folder, projectsEntries[0].id]);
      press('x', { ctrlKey: true });
      await act(async () => { press('v', { ctrlKey: true }); });
      expect(filerApi.transfer.enqueue).not.toHaveBeenCalled();
    });

    it('navigates folders and history, reloads the current view and never closes the last tab', async () => {
      await openView('list');
      press('ArrowDown');
      press('Enter');
      await screen.findByText('filer-spec.txt');
      press('ArrowLeft', { altKey: true });
      await screen.findByText('zz.md');
      press('ArrowRight', { altKey: true });
      await screen.findByText('filer-spec.txt');
      press('ArrowUp', { altKey: true });
      await screen.findByText('zz.md');
      fireEvent.doubleClick(file(folder));
      await screen.findByText('filer-spec.txt');
      press('Backspace');
      await screen.findByText('zz.md');
      for (const [key, ctrlKey] of [['F5', false], ['r', true]] as const) {
        const count = listDirectoryMock.mock.calls.length;
        press(key, { ctrlKey });
        await waitFor(() => expect(listDirectoryMock.mock.calls.length).toBeGreaterThan(count));
        await screen.findByText('zz.md');
      }
      press('t', { ctrlKey: true });
      expect(screen.getAllByRole('tab')).toHaveLength(2);
      fireEvent(screen.getAllByRole('tab')[0], new MouseEvent('auxclick', { button: 1, bubbles: true }));
      expect(screen.getAllByRole('tab')).toHaveLength(1);
      press('t', { ctrlKey: true });
      press('w', { ctrlKey: true });
      expect(screen.getAllByRole('tab')).toHaveLength(1);
      expect(press('w', { ctrlKey: true })).toBe(false);
      expect(screen.getByRole('tab').getAttribute('aria-selected')).toBe('true');
    });

    it('creates one folder and preserves editor, preview and confirmation shortcuts', async () => {
      await openView('list');
      const newFolder = { ...rootEntries[0], name: '新建文件夹', path: '/新建文件夹', id: 'vol-local-c:/新建文件夹' };
      createDirectoryMock.mockResolvedValueOnce(newFolder);
      press('N', { ctrlKey: true, shiftKey: true });
      const rename = await screen.findByDisplayValue(newFolder.name);
      expect(createDirectoryMock).toHaveBeenCalledWith({ volumeId: mockLocalVolume.id, path: newFolder.path });
      const tryKeys = (target: Element) => {
        fireEvent.keyDown(target, { key: 'a', ctrlKey: true });
        fireEvent.keyDown(target, { key: 'ArrowDown' });
        fireEvent.keyDown(target, { key: 'Delete' });
        fireEvent.keyDown(target, { key: 'N', ctrlKey: true, shiftKey: true });
      };
      tryKeys(rename);
      fireEvent.keyDown(rename, { key: 'Escape' });
      expect(selected()).toEqual([newFolder.id]);
      fireEvent.click(file(readme));
      press('l', { ctrlKey: true });
      const address = screen.getByLabelText('输入目录路径');
      tryKeys(address);
      fireEvent.keyDown(address, { key: 'Escape' });
      expect(selected()).toEqual([readme]);
      press(' ');
      const preview = await screen.findByRole('dialog');
      tryKeys(preview);
      fireEvent.keyDown(preview, { key: 'Escape' });
      expect(selected()).toEqual([readme]);
      press('Delete', { shiftKey: true });
      const confirm = screen.getByRole('alertdialog');
      tryKeys(confirm);
      expect(selected()).toEqual([readme]);
      expect(createDirectoryMock).toHaveBeenCalledOnce();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
    });

    it('keeps column range and marquee selection scoped to the promoted directory', async () => {
      await openView('columns');
      fireEvent.click(file(folder));
      await screen.findByText('filer-spec.txt');
      press('a', { ctrlKey: true });
      expect(selected()).toEqual([folder, readme, extra.id]);
      const column = file(folder).closest<HTMLElement>('[data-column-id]')!;
      const rect = (top: number, height: number) => new DOMRect(0, top, 200, height);
      column.getBoundingClientRect = () => rect(0, 300);
      [folder, readme, extra.id].forEach((id, i) => { file(id).getBoundingClientRect = () => rect(i * 30, 28); });
      fireEvent.mouseDown(column, { button: 0, clientX: 10, clientY: 110 });
      fireEvent.mouseMove(window, { clientX: 180, clientY: 38 });
      fireEvent.mouseUp(window);
      expect(selected()).toEqual([readme, extra.id]);
      fireEvent.click(file(folder));
      fireEvent.click(await screen.findByText('filer-spec.txt'), { ctrlKey: true });
      await waitFor(() => expect(selected()).toEqual([projectsEntries[0].id]));
      press('ArrowLeft');
      await waitFor(() => expect(selected()).toEqual([folder]));
      press('ArrowRight');
      await waitFor(() => expect(listDirectoryMock).toHaveBeenLastCalledWith({ volumeId: mockLocalVolume.id, path: '/Projects' }));
    });

    it('targets the gallery item or blank canvas and drops only the active drag onto a folder', async () => {
      await openView('gallery');
      const strip = file(folder).parentElement!;
      fireEvent.contextMenu(file(readme));
      expect(screen.getByText('快速预览')).toBeTruthy();
      expect(selected()).toEqual([readme]);
      fireEvent.keyDown(document, { key: 'Escape' });
      for (const background of [strip, strip.previousElementSibling!]) {
        fireEvent.contextMenu(background);
        expect(screen.getByText('刷新')).toBeTruthy();
        expect(screen.queryByText('快速预览')).toBeNull();
        fireEvent.keyDown(document, { key: 'Escape' });
      }
      const dataTransfer = { setData: vi.fn(), getData: () => JSON.stringify([extra.id]) };
      fireEvent.drop(file(folder), { dataTransfer });
      expect(filerApi.transfer.enqueue).not.toHaveBeenCalled();
      vi.mocked(filerApi.transfer.enqueue).mockResolvedValueOnce({
        id: 'transfer', status: 'pending', title: 'readme.md', totalBytes: 1, transferredBytes: 0,
        sourceLabel: 'source', targetLabel: 'target', speedLabel: '', protocolHint: 'local',
      });
      fireEvent.dragStart(file(readme), { dataTransfer });
      fireEvent.dragOver(file(folder), { dataTransfer });
      fireEvent.drop(file(folder), { dataTransfer });
      await waitFor(() => expect(filerApi.transfer.enqueue).toHaveBeenCalledWith(expect.objectContaining({
        operation: 'move', source: { volumeId: mockLocalVolume.id, path: '/readme.md' },
        destination: { volumeId: mockLocalVolume.id, path: '/Projects/readme.md' },
      })));
      expect(filerApi.transfer.enqueue).toHaveBeenCalledOnce();
    });
  });

  describe('address, sidebar and context actions', () => {
    const addressInput = () => screen.getByRole<HTMLInputElement>('textbox', { name: '输入目录路径' });
    const enterPath = (value: string) => {
      fireEvent.change(addressInput(), { target: { value } });
      fireEvent.keyDown(addressInput(), { key: 'Enter' });
    };

    it('edits paths without hijacking crumbs, checks folders and keeps navigation history', async () => {
      render(<App />);
      await screen.findByText('Projects');
      const bar = screen.getByRole('navigation', { name: '面包屑路径栏' });
      fireEvent.click(bar.querySelector('button')!);
      expect(screen.queryByLabelText('输入目录路径')).toBeNull();
      fireEvent.click(bar);
      expect(addressInput().value).toBe('C:\\');
      fireEvent.keyDown(addressInput(), { key: 'Escape' });
      expect(screen.queryByLabelText('输入目录路径')).toBeNull();

      fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
      expect(document.activeElement).toBe(addressInput());
      expect(addressInput().selectionEnd).toBe(3);
      enterPath('Z:\\unmounted');
      expect(await screen.findByRole('alert')).toBeTruthy();
      expect(filerApi.storage.getNode).not.toHaveBeenCalled();
      vi.mocked(filerApi.storage.getNode).mockResolvedValueOnce(rootEntries[1]);
      enterPath('C:\\readme.md');
      expect(await screen.findByText(/该路径指向文件/)).toBeTruthy();
      expect(screen.getByText('Projects')).toBeTruthy();
      enterPath('C:\\Projects');
      expect(await screen.findByText('filer-spec.txt')).toBeTruthy();

      fireEvent.keyDown(window, { key: 'd', altKey: true });
      expect(addressInput().value).toBe('C:\\Projects');
      const address = { volumeId: mockNfsVolume.id, path: '/data' };
      vi.mocked(filerApi.storage.getNode).mockResolvedValueOnce({
        ...rootEntries[0], ...address, name: 'data', id: 'vol-nfs-lab:/data',
      });
      enterPath('10.0.0.8:/export/data');
      await waitFor(() => expect(listDirectoryMock).toHaveBeenCalledWith(address));
      fireEvent.click(document.querySelector('.lucide-chevron-left')!.closest('button')!);
      expect(await screen.findByText('filer-spec.txt')).toBeTruthy();
    });

    it.each([true, false])('keeps the outer volume on unchanged Enter (nested mounted: %s)', async (mounted) => {
      const nested = {
        ...mockNfsVolume, id: 'nested', name: 'Private', mounted, rootFolderId: 'nested:/',
        nfsConfig: { ...mockNfsVolume.nfsConfig!, exportPath: '/export/private' },
      };
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([mockLocalVolume, mockNfsVolume, nested]);
      const outer = { volumeId: mockNfsVolume.id, path: '/private/docs' };
      const folder = { ...rootEntries[0], ...outer, id: 'vol-nfs-lab:/private/docs', name: 'docs' };
      vi.mocked(filerApi.storage.getNode).mockResolvedValueOnce(folder).mockResolvedValueOnce(folder);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
      enterPath('vol-nfs-lab:/private/docs');
      await waitFor(() => expect(listDirectoryMock).toHaveBeenCalledWith(outer));

      fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
      expect(addressInput().value).toBe('vol-nfs-lab:/private/docs');
      fireEvent.keyDown(addressInput(), { key: 'Enter' });
      await waitFor(() => expect(screen.queryByLabelText('输入目录路径')).toBeNull());
      expect(filerApi.storage.getNode).toHaveBeenLastCalledWith(outer);
      expect(listDirectoryMock).not.toHaveBeenCalledWith(expect.objectContaining({ volumeId: nested.id }));
    });

    it('keeps the exact NFS directory on unchanged Enter when a trimmed sibling exists', async () => {
      const volumeId = mockNfsVolume.id;
      const folders = ['docs', 'docs '].map((name) => ({
        ...rootEntries[0], volumeId, name, path: '/' + name, id: volumeId + ':/' + name,
        parentId: mockNfsVolume.rootFolderId,
      }));
      const lookup = async (address: StorageAddress) =>
        folders.find((node) => node.volumeId === address.volumeId && node.path === address.path)!;
      vi.mocked(filerApi.storage.getNode).mockImplementationOnce(lookup).mockImplementationOnce(lookup);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
      enterPath('"vol-nfs-lab:/docs "');
      const target = { volumeId, path: '/docs ' };
      await waitFor(() => expect(listDirectoryMock).toHaveBeenCalledWith(target));

      fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
      expect(addressInput().value.endsWith('/docs ')).toBe(true);
      fireEvent.keyDown(addressInput(), { key: 'Enter' });
      await waitFor(() => expect(screen.queryByLabelText('输入目录路径')).toBeNull());
      expect(filerApi.storage.getNode).toHaveBeenLastCalledWith(target);
      expect(listDirectoryMock).not.toHaveBeenCalledWith({ volumeId, path: '/docs' });
    });

    it('ignores a late lookup after cancelling or editing the draft', async () => {
      render(<App />);
      await screen.findByText('Projects');
      for (const cancel of [false, true]) {
        let finish!: (node: FileNode) => void;
        vi.mocked(filerApi.storage.getNode).mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
        fireEvent.keyDown(window, { key: 'l', ctrlKey: true });
        enterPath('C:\\Projects');
        if (cancel) fireEvent.keyDown(addressInput(), { key: 'Escape' });
        else fireEvent.change(addressInput(), { target: { value: 'C:\\other' } });
        await act(async () => finish(rootEntries[0]));
        expect(screen.queryByText('filer-spec.txt')).toBeNull();
      }
    });

    const startDrag = (source: HTMLElement) => {
      const payload = new Map<string, string>();
      const dataTransfer = {
        setData: (key: string, value: string) => payload.set(key, value),
        getData: (key: string) => payload.get(key) ?? '',
      };
      fireEvent.dragStart(source.closest('tr')!, { dataTransfer });
      return dataTransfer;
    };

    it.each(['move', 'copy'] as const)('routes a %s to the system folder address', async (operation) => {
      const address = { volumeId: mockLocalVolume.id, path: '/Users/Test/Downloads' };
      vi.mocked(filerApi.storage.listSystemFolders).mockResolvedValueOnce([{
        key: 'downloads', name: '下载', exists: true, address, nativePath: 'C:\\Users\\Test\\Downloads',
        nodeId: 'vol-local-c:/Users/Test/Downloads',
      }]);
      vi.mocked(filerApi.transfer.enqueue).mockResolvedValueOnce({
        id: 'test', status: 'pending', title: 'readme.md', totalBytes: 1, transferredBytes: 0,
        sourceLabel: 'source', targetLabel: 'target', speedLabel: '', protocolHint: 'local',
      });
      render(<App />);
      const dataTransfer = startDrag(await screen.findByText('readme.md'));
      const target = screen.getByText('下载');
      // jsdom's generic drop event omits keyboard modifiers.
      const drop = new MouseEvent('drop', { bubbles: true, ctrlKey: operation === 'copy' });
      Object.defineProperty(drop, 'dataTransfer', { value: dataTransfer });
      fireEvent(target, drop);
      await waitFor(() => expect(filerApi.transfer.enqueue).toHaveBeenCalledWith(expect.objectContaining({
        operation, source: { volumeId: mockLocalVolume.id, path: '/readme.md' },
        destination: { ...address, path: '/Users/Test/Downloads/readme.md' },
      })));
    });

    it('transfers only recursive roots when dragging an expanded range to Downloads', async () => {
      const address = { volumeId: mockLocalVolume.id, path: '/Downloads' };
      vi.mocked(filerApi.storage.listSystemFolders).mockResolvedValueOnce([{
        key: 'downloads', name: '下载', exists: true, address, nativePath: 'C:\\Downloads',
        nodeId: 'vol-local-c:/Downloads',
      }]);
      const task = (title: string): TransferTask => ({
        id: title, status: 'pending', title, totalBytes: 1, transferredBytes: 0,
        sourceLabel: 'source', targetLabel: 'target', speedLabel: '', protocolHint: 'local',
      });
      const enqueue = vi.mocked(filerApi.transfer.enqueue);
      let completeSecond!: (result: TransferTask) => void;
      enqueue.mockResolvedValueOnce(task('Projects')).mockReturnValueOnce(
        new Promise((resolve) => { completeSecond = resolve; }),
      );
      render(<App />);
      fireEvent.click(await screen.findByRole('button', { name: '展开 Projects' }));
      await screen.findByText('filer-spec.txt');
      fireEvent.click(screen.getByText('Projects'));
      fireEvent.click(screen.getByText('readme.md'), { shiftKey: true });
      const dataTransfer = startDrag(screen.getByText('Projects'));
      await act(async () => { fireEvent.drop(screen.getByText('下载'), { dataTransfer }); });
      await waitFor(() => expect(enqueue).toHaveBeenCalledTimes(2));
      expect(filerApi.transfer.beginSubmission).toHaveBeenCalledOnce();
      expect(vi.mocked(filerApi.transfer.beginSubmission).mock.invocationCallOrder[0])
        .toBeLessThan(enqueue.mock.invocationCallOrder[0]);
      expect(filerApi.transfer.endSubmission).not.toHaveBeenCalled();
      await act(async () => completeSecond(task('readme.md')));
      expect(filerApi.transfer.endSubmission).toHaveBeenCalledExactlyOnceWith('submission');
      expect(enqueue.mock.calls.map(([request]) => request.source.path))
        .toEqual(['/Projects', '/readme.md']);
    });

    it('only recycles the actual drag and refuses forged, stale and mapped-drive drops', async () => {
      render(<App />);
      const item = await screen.findByText('readme.md');
      const trash = screen.getByText('废纸篓');
      const forged = { getData: () => JSON.stringify([rootEntries[0].id]) };
      fireEvent.drop(trash, { dataTransfer: forged });
      fireEvent.click(screen.getByText('Projects'));
      const dataTransfer = startDrag(item);
      fireEvent.drop(trash, { dataTransfer: forged });
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      await act(async () => { fireEvent.drop(trash, { dataTransfer }); });
      fireEvent.drop(trash, { dataTransfer });
      expect(filerApi.storage.delete).toHaveBeenCalledTimes(1);
      expect(filerApi.storage.delete).toHaveBeenCalledWith(
        { volumeId: mockLocalVolume.id, path: '/readme.md' }, { recursive: true, useRecycleBin: true }
      );
      cleanup();
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([{ ...mockLocalVolume, driveType: 'network' }]);
      render(<App />);
      const mappedDrag = startDrag(await screen.findByText('readme.md'));
      fireEvent.drop(screen.getByText('废纸篓'), { dataTransfer: mappedDrag });
      expect(screen.getByText(/未删除任何项目/)).toBeTruthy();
      expect(filerApi.storage.delete).toHaveBeenCalledTimes(1);
      expect(screen.queryByRole('alertdialog')).toBeNull();
    });

    it('refreshes the canvas and toggles stars without the inspector', async () => {
      render(<App />);
      const folder = await screen.findByText('Projects');
      const initial = listDirectoryMock.mock.calls.length;
      fireEvent.contextMenu(folder.closest('table')!);
      fireEvent.click(screen.getByText('刷新'));
      await waitFor(() => expect(listDirectoryMock.mock.calls.length).toBeGreaterThan(initial));
      fireEvent.contextMenu(await screen.findByText('Projects'));
      fireEvent.click(screen.getByText('收藏'));
      expect(filerApi.config.setFavorites).toHaveBeenCalledWith([expect.objectContaining({ path: '/Projects' })]);
      fireEvent.contextMenu(screen.getByText('Projects'));
      fireEvent.click(screen.getByText('取消收藏'));
      expect(filerApi.config.setFavorites).toHaveBeenLastCalledWith([]);
    });

    it('removes one or all recent records without deleting their files or leaving a stale selection', async () => {
      const items = [rootEntries[1], projectsEntries[0]];
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, recents: items.map(({ volumeId, path }) => ({ volumeId, path: path! })),
      });
      vi.mocked(filerApi.config.resolvePaths)
        .mockResolvedValueOnce({ valid: items, invalid: [] })
        .mockResolvedValueOnce({ valid: items, invalid: [] });
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByText('最近使用'));
      fireEvent.contextMenu(await screen.findByText('filer-spec.txt'));
      fireEvent.click(screen.getByText('从最近使用中移除'));
      expect(filerApi.config.setRecents).toHaveBeenLastCalledWith([expect.objectContaining({ path: '/readme.md' })]);
      fireEvent.keyDown(window, { key: 'Delete' });
      fireEvent.click(screen.getByText('readme.md'));
      fireEvent.click(screen.getByRole('button', { name: '清空最近记录' }));
      expect(filerApi.config.setRecents).toHaveBeenLastCalledWith([]);
      expect(screen.queryByText('readme.md')).toBeNull();
      fireEvent.keyDown(window, { key: 'Delete' });
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
    });
  });

  describe('volume and action boundaries', () => {
    const button = (label: string) => screen.getByText(label).closest('button')!;
    const newFolder = () => screen.getByRole<HTMLButtonElement>('button', { name: '新建' });

    it.each([0, -1])('hides unknown capacity (%i) in the inspector and status bar', async (totalBytes) => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        mockLocalVolume, { ...mockNfsVolume, totalBytes, usedBytes: 0 },
      ]);
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
      const inspector = screen.getByTestId('inspector-panel');
      const status = screen.getByRole('contentinfo');
      expect(inspector.textContent).toContain('可用空间：300.0 GB');
      expect(status.textContent).toContain('可用 300.0 GB');
      fireEvent.click(screen.getByText('Lab NFS'));
      expect(inspector.textContent).toContain('NFSv3');
      expect(inspector.textContent).not.toMatch(/可用空间|已用|NaN/);
      expect(status.textContent).not.toContain('可用');
    });

    describe('NFSv4.1 permission details', () => {
      const volume: StorageVolume = {
        ...mockNfsVolume,
        nfsConfig: { ...mockNfsVolume.nfsConfig!, protocol: 'NFSv4.1 (实验)' },
      };
      const entry: FileNode = {
        ...rootEntries[0], id: 'vol-nfs-lab:/team', volumeId: volume.id,
        parentId: volume.rootFolderId, path: '/team', name: 'team',
      };

      async function inspect(item: FileNode) {
        vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([mockLocalVolume, volume]);
        listDirectoryMock.mockImplementation(async (address) => ({
          address, entries: address.volumeId === volume.id ? [item] : rootEntries,
          listedAtUtc: new Date().toISOString(),
        }));
        render(<App />);
        fireEvent.click(await screen.findByText('Lab NFS'));
        fireEvent.click(await screen.findByText('team'));
        fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
        return within(screen.getByTestId('inspector-panel'));
      }

      it('separates file ownership from mount identity and preserves special bits', async () => {
        const panel = await inspect({ ...entry, posixMode: 0o3770, uid: 0, gid: 42 });
        expect(screen.getAllByText(/drwxrws--T/).length).toBeGreaterThanOrEqual(2);
        expect(panel.getByText('3770')).toBeTruthy();
        expect(panel.getByText('属主 UID:GID').nextElementSibling?.textContent).toBe('0:42');
        expect(panel.getByText('AUTH_SYS UID:GID').nextElementSibling?.textContent).toBe('1000:1000');
        expect(filerApi.nfs.getAcl).not.toHaveBeenCalled();
        vi.mocked(filerApi.nfs.getAcl).mockResolvedValueOnce({
          owner: 'editor@example.org', group: 'team@example.org', entries: [],
        });
        fireEvent.click(panel.getByText('查看 NFSv4 ACL'));
        expect(await panel.findByText(/editor@example.org/)).toBeTruthy();
        expect(filerApi.nfs.getAcl).toHaveBeenCalledWith({ volumeId: volume.id, path: '/team' });
        expect(filerApi.nfs.setPosixMode).not.toHaveBeenCalled();
      });

      it('does not poll when GETATTR returns ownership without a mode', async () => {
        vi.mocked(filerApi.storage.getNode).mockResolvedValueOnce({ ...entry, uid: 0, gid: 42 });
        const panel = await inspect(entry);
        await panel.findByText('0:42');
        expect(filerApi.storage.getNode).toHaveBeenCalledTimes(1);
        expect(panel.getByText('----')).toBeTruthy();
        expect(panel.getByText('权限未知')).toBeTruthy();
        const boxes = panel.getAllByRole('checkbox') as HTMLInputElement[];
        expect(boxes).toHaveLength(9);
        expect(boxes.every((box) => box.disabled)).toBe(true);
        expect(filerApi.nfs.setPosixMode).not.toHaveBeenCalled();

        fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
        vi.mocked(filerApi.storage.getNode).mockResolvedValueOnce({ ...entry, posixMode: 0 });
        fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
        expect(await screen.findByText('0000')).toBeTruthy();
        expect(filerApi.storage.getNode).toHaveBeenCalledTimes(2);
      });

      it('retains special bits in a permission change and displays the returned mode', async () => {
        vi.mocked(filerApi.nfs.setPosixMode).mockResolvedValueOnce({ ...entry, posixMode: 0o350 });
        const panel = await inspect({ ...entry, posixMode: 0o2750 });
        fireEvent.click(panel.getAllByRole('checkbox')[0]);
        await waitFor(() => expect(filerApi.nfs.setPosixMode).toHaveBeenCalledWith({
          volumeId: volume.id, path: '/team', posixMode: 0o2350,
        }));
        expect(await panel.findByText('0350')).toBeTruthy();
        expect(await screen.findByText('已更新权限为 0350')).toBeTruthy();
      });
    });

    it.each(['folder', 'document'] as const)('follows a resolved NFS %s link without inventing ownership', async (kind) => {
      const link: FileNode = {
        ...rootEntries[0], kind, id: 'vol-nfs-lab:/link', volumeId: mockNfsVolume.id,
        parentId: mockNfsVolume.rootFolderId, path: '/link', name: 'link',
        isSymlink: true, symlinkTarget: '/target', posixMode: 0o755, uid: 0,
      };
      const target = {
        ...link, id: 'vol-nfs-lab:/target', path: '/target', name: 'target',
        isSymlink: false, symlinkTarget: undefined, uid: undefined,
      };
      listDirectoryMock.mockImplementation(async (address) => ({
        address, entries: address.volumeId === mockNfsVolume.id ? [link, target] : rootEntries,
        listedAtUtc: new Date().toISOString(),
      }));
      vi.mocked(filerApi.nfs.resolveSymlink).mockResolvedValueOnce({
        volumeId: mockNfsVolume.id, linkPath: '/link', rawTarget: '/target',
        targetPath: '/target', targetNode: target,
      });
      render(<App />);
      fireEvent.click(await screen.findByText('Lab NFS'));
      const item = await screen.findByText('link');
      expect(item.closest('tr')?.textContent).toContain('0:--');
      expect(screen.getByText('target').closest('tr')?.textContent).toContain('--:--');
      fireEvent.click(item);
      fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
      expect(screen.getByTestId('inspector-panel').textContent).toContain('0:--');
      fireEvent.click(screen.getByTitle('跳转到符号链接目标'));
      expect(filerApi.nfs.resolveSymlink).toHaveBeenCalledWith({ volumeId: mockNfsVolume.id, path: '/link' });
      expect(await screen.findByText('已跳转至符号链接目标：/target')).toBeTruthy();
    });

    it('disables writes on a read-only volume but preserves copy and file preview', async () => {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([{ ...mockLocalVolume, readOnly: true }]);
      render(<App />);
      const folder = await screen.findByText('Projects');
      expect(newFolder().disabled).toBe(true);
      fireEvent.contextMenu(folder);
      expect(screen.queryByText('快速预览')).toBeNull();
      for (const action of ['重命名', '剪切', '移到废纸篓', '永久删除…']) {
        expect(button(action).disabled).toBe(true);
      }
      expect(button('拷贝').disabled).toBe(false);
      fireEvent.contextMenu(screen.getByText('readme.md'));
      expect(button('快速预览').disabled).toBe(false);
      fireEvent.keyDown(document, { key: 'Escape' });
      fireEvent.keyDown(window, { key: 'F2' });
      expect(screen.queryByDisplayValue('readme.md')).toBeNull();
      expect(createDirectoryMock).not.toHaveBeenCalled();
    });

    it.each([
      ['readOnly', false], ['uploadOnly', true], ['manage', true], ['unverified', false],
    ] as const)('shows the managed %s access and gates file actions', async (access, mayUpload) => {
      const volume: StorageVolume = {
        ...mockLocalVolume, category: 'cloud', fileSystem: '云盘', readOnly: !mayUpload,
        capabilities: { managedDavAccess: access, isReadOnly: !mayUpload, supportsPosixMode: false,
          supportsRecycleBin: false, supportsSymlinks: false, supportsDirectoryWatch: false,
          supportsStreamingRead: true, supportsStreamingWrite: mayUpload, supportsCaseSensitiveNames: true },
      };
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([volume]);
      render(<App />);
      const folder = await screen.findByText('Projects');
      expect(await screen.findByText(/云盘权限：/)).toBeTruthy();
      expect(newFolder().disabled).toBe(!mayUpload);
      fireEvent.contextMenu(folder);
      for (const action of ['重命名', '剪切', '删除…']) {
        expect(button(action).disabled).toBe(access !== 'manage');
      }
      expect(button('拷贝').disabled).toBe(false);
    });

    it('guards the whole selection when a writable item precedes a read-only NFS favorite', async () => {
      const remote = {
        ...rootEntries[1], name: 'remote.md', path: '/remote.md', id: 'vol-nfs-lab:/remote.md',
        volumeId: mockNfsVolume.id, parentId: mockNfsVolume.rootFolderId,
      };
      const favorites = [rootEntries[1], remote];
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValueOnce([
        mockLocalVolume, { ...mockNfsVolume, nfsConfig: { ...mockNfsVolume.nfsConfig!, readOnly: true } },
      ]);
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, favorites: favorites.map(({ volumeId, path }) => ({ volumeId, path: path! })),
      });
      // The app resolves favorites during bootstrap and again when opening the view.
      vi.mocked(filerApi.config.resolvePaths)
        .mockResolvedValueOnce({ valid: favorites, invalid: [] })
        .mockResolvedValueOnce({ valid: favorites, invalid: [] });
      render(<App />);
      await screen.findByText('Projects');
      expect(newFolder().disabled).toBe(false);
      fireEvent.click(screen.getByText('星标收藏'));
      const remoteItem = await screen.findByText('remote.md');
      expect(newFolder().disabled).toBe(true);
      const localItem = screen.getByText('readme.md');
      fireEvent.click(localItem);
      fireEvent.click(remoteItem, { ctrlKey: true });
      fireEvent.contextMenu(localItem);
      expect(button('剪切').disabled).toBe(true);
      expect(button('删除…').disabled).toBe(true);
      expect(button('拷贝').disabled).toBe(false);
      fireEvent.keyDown(document, { key: 'Escape' });
      fireEvent.keyDown(window, { key: 'x', ctrlKey: true });
      expect(screen.getByText(/Lab NFS.*无法剪切移动/)).toBeTruthy();
      for (const shiftKey of [false, true]) {
        fireEvent.keyDown(window, { key: 'Delete', shiftKey });
        expect(screen.queryByRole('alertdialog')).toBeNull();
        expect(screen.getByText(/Lab NFS.*无法删除/)).toBeTruthy();
      }
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      fireEvent.click(screen.getByText('最近使用'));
      expect(newFolder().disabled).toBe(true);
      fireEvent.click(screen.getByText('废纸篓'));
      expect(screen.queryByRole('button', { name: '新建' })).toBeNull();
    });

    it('dismisses transfers on Escape, outside presses and a second toolbar click only', async () => {
      render(<App />);
      await screen.findByText('Projects');
      const toggle = screen.getByRole('button', { name: '传输任务队列' });
      const queue = () => screen.queryByText('跨存储传输队列');
      fireEvent.click(toggle);
      fireEvent.mouseDown(queue()!);
      expect(queue()).toBeTruthy();
      fireEvent.keyDown(window, { key: 'Escape' });
      expect(queue()).toBeNull();
      fireEvent.click(toggle);
      fireEvent.mouseDown(document.body);
      expect(queue()).toBeNull();
      fireEvent.click(toggle);
      fireEvent.mouseDown(toggle.querySelector('svg')!);
      fireEvent.click(toggle);
      expect(queue()).toBeNull();
    });
  });

  it('shows the mapped UNC path and requires confirmation for both menu and keyboard deletion', async () => {
    const mapped: StorageVolume = {
      ...mockLocalVolume,
      id: 'vol-local-s',
      name: 'datasets (S:)',
      subtitle: String.raw`\\fileserver\datasets`,
      rootFolderId: 'vol-local-s:/',
      driveLetter: 'S:',
      driveType: 'network',
      // Even a host that omits capabilities must not advertise local recycling.
      capabilities: undefined,
    };
    const item = {
      ...rootEntries[1],
      id: 'vol-local-s:/remote.md',
      volumeId: mapped.id,
      parentId: mapped.rootFolderId,
      name: 'remote.md',
      path: '/remote.md',
    };
    vi.mocked(filerApi.storage.listVolumes).mockResolvedValue([mockLocalVolume, mapped]);
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => ({
      address,
      entries: address.volumeId === mapped.id ? [item] : rootEntries,
      listedAtUtc: new Date().toISOString(),
    }));
    try {
      render(<App />);
      fireEvent.click(await screen.findByText(mapped.name));
      await screen.findByText(item.name);
      expect(screen.getByTitle(mapped.subtitle).textContent).toBe(mapped.subtitle);
      fireEvent.keyDown(window, { key: 'i', ctrlKey: true });
      expect((await screen.findByTestId('inspector-panel')).textContent).toContain(mapped.subtitle);
      fireEvent.keyDown(window, { key: 'i', ctrlKey: true });

      fireEvent.contextMenu(screen.getByText(item.name));
      expect(screen.queryByText('移到废纸篓')).toBeNull();
      fireEvent.click(screen.getByText('删除…'));
      expect(screen.getByRole('alertdialog').textContent).toContain('不支持系统回收站');
      fireEvent.click(screen.getByRole('button', { name: '取消' }));
      expect(filerApi.storage.delete).not.toHaveBeenCalled();

      fireEvent.keyDown(window, { key: 'Delete' });
      expect(screen.getByRole('alertdialog')).toBeTruthy();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '永久删除' }));
      await waitFor(() => expect(filerApi.storage.delete).toHaveBeenCalledWith(
        { volumeId: mapped.id, path: item.path },
        { recursive: true, useRecycleBin: false }
      ));
    } finally {
      vi.mocked(filerApi.storage.listVolumes).mockResolvedValue([mockLocalVolume, mockNfsVolume]);
    }
  });

  it('preserves Space QuickLook when a Gallery filmstrip button is focused', async () => {
    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('readme.md')).toBeTruthy();
    });

    // Switch to Gallery view via toolbar view-mode switcher
    const viewSwitcher = Array.from(document.querySelectorAll('button')).find(
      (btn) => btn.querySelector('.lucide-list') !== null
    );
    expect(viewSwitcher).toBeTruthy();
    fireEvent.click(viewSwitcher!);
    fireEvent.click(screen.getByRole('button', { name: '画廊' }));

    // Click and focus the Gallery filmstrip button for readme.md
    const filmstripButtons = Array.from(
      document.querySelectorAll('button[data-file-item="true"]')
    ) as HTMLButtonElement[];
    const readmeBtn = filmstripButtons.find((btn) => btn.textContent?.includes('readme.md'));
    expect(readmeBtn).toBeTruthy();

    fireEvent.click(readmeBtn!);
    readmeBtn!.focus();

    // Pressing Space while focus is on the filmstrip button opens QuickLook
    fireEvent.keyDown(readmeBtn!, { key: ' ' });
    await waitFor(() => {
      expect(screen.getByText(/修改于/)).toBeTruthy();
    });
  });

  it('switches InspectorPanel between overlay drawer (< 1080px) and docked mode (>= 1080px)', async () => {
    const originalWidth = window.innerWidth;
    try {
      Object.defineProperty(window, 'innerWidth', {
        configurable: true,
        writable: true,
        value: 960,
      });

      render(<App />);

      await waitFor(() => {
        expect(screen.getByText('readme.md')).toBeTruthy();
      });

      // Open inspector via Ctrl+I
      fireEvent.keyDown(window, { key: 'i', ctrlKey: true });

      await waitFor(() => {
        expect(screen.getByTestId('inspector-panel').getAttribute('data-layout-mode')).toBe(
          'overlay'
        );
      });
      expect(screen.getByTestId('inspector-backdrop')).toBeTruthy();

      // Resize window wider to >= 1080px -> switches back to docked mode
      act(() => {
        Object.defineProperty(window, 'innerWidth', {
          configurable: true,
          writable: true,
          value: 1280,
        });
        window.dispatchEvent(new Event('resize'));
      });

      await waitFor(() => {
        expect(screen.getByTestId('inspector-panel').getAttribute('data-layout-mode')).toBe(
          'docked'
        );
      });
      expect(screen.queryByTestId('inspector-backdrop')).toBeNull();
    } finally {
      Object.defineProperty(window, 'innerWidth', {
        configurable: true,
        writable: true,
        value: originalWidth,
      });
    }
  });

  describe('preview update channel', () => {
    const version = '1.2.0-release.g0123456789ab';
    const release = {
      version, tagName: `v${version}`, name: 'Preview', releaseNotes: 'Preview changes',
      htmlUrl: 'https://github.com/GaTTGeng/Filer/releases',
    };
    const result = {
      currentVersion: '1.1.0', installKind: 'installed', installScope: 'user',
      updateAvailable: true, isSkipped: false, checkedAtUtc: '2026-12-01T00:00:00Z', release,
    };
    const downloaded = { version, verified: true, filePath: 'preview.exe' };

    beforeEach(() => {
      updateUpdatesConfigMock.mockImplementation(async ({ previewEnabled }) => ({
        previewEnabled, autoCheckOnStartup: false,
        stableReturnAfterUtc: previewEnabled ? null : '2026-12-01T00:00:00Z',
      }));
      updateCheckMock.mockResolvedValue(result);
      updateDownloadMock.mockResolvedValue(downloaded);
      updateInstallMock.mockResolvedValue({ launched: true });
    });

    async function enable() {
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
      fireEvent.click(screen.getByRole('switch', { name: '预览版更新' }));
    }

    it('persists the channel before checking and hands off only a verified preview', async () => {
      await enable();
      const restart = await screen.findByRole('button', { name: '重启更新' });
      expect(updateInstallMock).not.toHaveBeenCalled();
      fireEvent.click(restart);
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith(version));
      expect(updateUpdatesConfigMock).toHaveBeenCalledWith({ previewEnabled: true });
      expect(updateUpdatesConfigMock.mock.invocationCallOrder[0]).toBeLessThan(updateCheckMock.mock.invocationCallOrder[0]);
      expect(updateDownloadMock).toHaveBeenCalledWith(version);
      expect(screen.getByText('发现新版本 v1.2.0-pre').getAttribute('title')).toBe(`v${version}`);
      expect(screen.getByText('预览版')).toBeTruthy();
      expect(screen.getByText('提交 012345').getAttribute('title')).toBe(`v${version}`);
      act(() => listeners.updateProgress.forEach(fn => fn({
        version, phase: 'waiting', percent: 100, message: '正在等待文件传输完成',
      })));
      expect(screen.getByText('正在等待文件传输完成')).toBeTruthy();
      expect(screen.getByRole('button', { name: '取消本次安装' })).toBeTruthy();
      expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
    });

    it('shows one update dialog and preserves the channel when disabling preview fails', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, updates: { autoCheckOnStartup: false, previewEnabled: true },
      });
      updateUpdatesConfigMock.mockRejectedValueOnce(new Error('预览设置保存失败'));
      render(<App />);
      await screen.findByText('Projects');
      vi.mocked(filerApi.updates.getStatus).mockRejectedValueOnce(new Error('状态不可用'));
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
      fireEvent.click(screen.getByRole('switch', { name: '预览版更新' }));
      await screen.findByText('预览设置保存失败');
      expect(updateUpdatesConfigMock).toHaveBeenCalledWith({ previewEnabled: false });
      expect(screen.getAllByRole('dialog')).toHaveLength(1);
      expect(screen.getByRole('switch', { name: '切换预览版更新通道' }).getAttribute('aria-checked')).toBe('true');
      expect(updateCheckMock).not.toHaveBeenCalled();
    });

    it('does not install results from a superseded channel even if download resolves late', async () => {
      let finish!: (v: typeof downloaded) => void;
      updateDownloadMock.mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }));
      await enable();
      await waitFor(() => expect(updateDownloadMock).toHaveBeenCalledWith(version));
      fireEvent.click(screen.getByRole('switch', { name: '切换预览版更新通道' }));
      await waitFor(() => expect(updateUpdatesConfigMock).toHaveBeenLastCalledWith({ previewEnabled: false }));
      await act(async () => { finish(downloaded); });
      expect(updateInstallMock).not.toHaveBeenCalled();
      expect(updateCheckMock).toHaveBeenCalledTimes(1);
      expect(screen.getByText('正在等待下一次正式版发布')).toBeTruthy();
    });

    it('never retries an interrupted preview on its own', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, restartInterrupted: true });
      await enable();
      await screen.findByText(/上次更新未完成/);
      expect(updateDownloadMock).not.toHaveBeenCalled();
      expect(updateInstallMock).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '下载更新' }));
      fireEvent.click(await screen.findByRole('button', { name: '重启更新' }));
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith(version));
    });

    it('offers the manual path for an incompatible package and never closes', async () => {
      updateDownloadMock.mockResolvedValueOnce({ ...downloaded, manualUpdateReason: '需要手动安装' });
      await enable();
      await screen.findByText('需要手动安装');
      fireEvent.click(screen.getByRole('button', { name: '在资源管理器中显示安装包' }));
      expect(filerApi.updates.reveal).toHaveBeenCalledWith(version);
      fireEvent.click(screen.getByRole('button', { name: 'GitHub' }));
      expect(filerApi.updates.openReleasePage).toHaveBeenCalledWith(release.htmlUrl);
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('prepares a stable update in the background and flushes tabs before explicit restart', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig, updates: { autoCheckOnStartup: true, previewEnabled: false },
      });
      const stableResult = { ...result, release: { ...release, version: '1.3.0', tagName: 'v1.3.0' } };
      updateCheckMock.mockResolvedValueOnce(stableResult);
      updateCheckMock.mockResolvedValueOnce({ ...stableResult, downloadedFilePath: downloaded.filePath });
      updateDownloadMock.mockResolvedValueOnce({ ...downloaded, version: '1.3.0' });
      render(<App />);
      await waitFor(() => expect(updateDownloadMock).toHaveBeenCalledWith('1.3.0'), { timeout: 4000 });
      expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
      fireEvent.click(await screen.findByText('查看新版本 v1.3.0'));
      const restart = await screen.findByRole('button', { name: '重启更新' });
      expect(filerApi.updates.confirmStartup).toHaveBeenCalled();
      expect(updateDownloadMock).toHaveBeenCalledWith('1.3.0');
      expect(updateInstallMock).not.toHaveBeenCalled();
      vi.mocked(filerApi.config.updateSession).mockClear();
      fireEvent.click(restart);
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith('1.3.0'));
      expect(vi.mocked(filerApi.config.updateSession).mock.invocationCallOrder[0])
        .toBeLessThan(updateInstallMock.mock.invocationCallOrder[0]);
    });

    it('waits for a pending appearance write before restarting without issuing a duplicate', async () => {
      let finish!: () => void;
      vi.mocked(filerApi.config.updateUi).mockImplementationOnce(() =>
        new Promise((resolve) => { finish = () => resolve(defaultConfig.ui); })
      );
      await enable();
      const restart = await screen.findByRole('button', { name: '重启更新' });
      await waitFor(() => expect(filerApi.config.updateUi).toHaveBeenCalledTimes(1));
      await act(async () => { fireEvent.click(restart); });
      expect(updateInstallMock).not.toHaveBeenCalled();
      await act(async () => { finish(); });
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith(version));
      expect(filerApi.config.updateUi).toHaveBeenCalledTimes(1);
    });

    it('leaves the window open if saving the latest tabs fails', async () => {
      await enable();
      const restart = await screen.findByRole('button', { name: '重启更新' });
      vi.mocked(filerApi.config.updateSession).mockRejectedValueOnce(new Error('无法保存标签页'));
      fireEvent.click(restart);
      await screen.findByText(/无法保存标签页/);
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('prepares a machine preview without restarting, elevating or opening Explorer automatically', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, installScope: 'machine' });
      await enable();
      await screen.findByText('SHA256 校验通过，已准备就绪');
      expect(screen.queryByText(/系统级安装需要管理员确认/)).toBeNull();
      expect(updateDownloadMock).toHaveBeenCalledWith(version);
      expect(filerApi.updates.reveal).not.toHaveBeenCalled();
      expect(updateInstallMock).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '重启更新' }));
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith(version));
    });

    it('offers an in-app stable download for machine installs and retries after a failed recheck', async () => {
      const stable = '1.3.0';
      updateCheckMock.mockResolvedValueOnce({
        ...result, installScope: 'machine', manualUpdateReason: '系统级安装需要管理员确认',
        release: { ...release, version: stable, tagName: 'v1.3.0' },
      });
      updateDownloadMock.mockResolvedValueOnce({ ...downloaded, version: stable, filePath: 'setup.exe' });
      vi.mocked(filerApi.updates.reveal).mockRejectedValueOnce(new Error('安装包复核失败，请重新下载。'));
      render(<App />);
      await screen.findByText('Projects');
      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
      fireEvent.click(screen.getByText('检查更新'));
      const download = await screen.findByRole('button', { name: '下载更新' });
      expect(updateDownloadMock).not.toHaveBeenCalled();
      fireEvent.click(download);
      const reveal = await screen.findByRole('button', { name: '在资源管理器中显示安装包' });
      expect(updateDownloadMock).toHaveBeenCalledWith(stable);
      fireEvent.click(reveal);
      await screen.findByText(/安装包复核失败/);
      expect(filerApi.updates.reveal).toHaveBeenCalledWith(stable);
      expect(screen.getByRole('button', { name: '下载更新' })).toBeTruthy();
      expect(screen.queryByText(/SHA256 校验通过/)).toBeNull();
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('keeps a manual-only check even if the download response omits the reason', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, manualUpdateReason: '必须手动安装' });
      await enable();
      await screen.findByRole('button', { name: '在资源管理器中显示安装包' });
      expect(screen.getByText('必须手动安装')).toBeTruthy();
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('does not offer an unverified installer based on a progress event alone', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, installScope: 'machine' });
      updateDownloadMock.mockImplementationOnce(async () => {
        listeners.updateProgress.forEach(fn => fn({
          version, phase: 'ready', percent: 100, downloadedFilePath: 'preview.exe', sha256Verified: true,
        }));
        return { ...downloaded, verified: false };
      });
      await enable();
      await screen.findByText(/更新安装包校验失败/);
      expect(screen.queryByText(/SHA256 校验通过/)).toBeNull();
      expect(screen.queryByRole('button', { name: '在资源管理器中显示安装包' })).toBeNull();
      expect(screen.getByRole('button', { name: '下载更新' })).toBeTruthy();
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('keeps portable builds on the release page without downloading an installer', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, installKind: 'portable', installScope: 'portable' });
      await enable();
      fireEvent.click(await screen.findByRole('button', { name: '前往 Release 页面下载' }));
      expect(filerApi.updates.openReleasePage).toHaveBeenCalledWith(release.htmlUrl);
      expect(updateDownloadMock).not.toHaveBeenCalled();
      expect(filerApi.updates.reveal).not.toHaveBeenCalled();
      expect(updateInstallMock).not.toHaveBeenCalled();
    });

    it('rejects a stable response on the preview channel and allows a retry', async () => {
      updateCheckMock.mockResolvedValueOnce({ ...result, release: { ...release, version: '1.3.0' } });
      await enable();
      await screen.findByText(/更新源返回了不属于当前通道的版本/);
      expect(updateDownloadMock).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '重新检查' }));
      fireEvent.click(await screen.findByRole('button', { name: '重启更新' }));
      await waitFor(() => expect(updateInstallMock).toHaveBeenCalledWith(version));
    });

    it('resumes a pending stable return at startup even after a numerically higher preview', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig,
        updates: { autoCheckOnStartup: false, previewEnabled: false, stableReturnAfterUtc: '2026-11-30T00:00:00Z' },
      });
      vi.mocked(filerApi.updates.confirmStartup).mockResolvedValueOnce({
        autoCheckOnStartup: false, stableReturnAfterUtc: '2026-11-30T00:00:00Z',
      });
      updateCheckMock.mockResolvedValueOnce({
        ...result, currentVersion: '9.9.9-release.g0123456789ab', release: { ...release, version: '1.3.0', tagName: 'v1.3.0' },
      });
      updateDownloadMock.mockResolvedValueOnce({ ...downloaded, version: '1.3.0' });
      render(<App />);
      await waitFor(() => expect(updateDownloadMock).toHaveBeenCalledWith('1.3.0'), { timeout: 4000 });
      expect(updateInstallMock).not.toHaveBeenCalled();
      expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
      expect(updateUpdatesConfigMock).not.toHaveBeenCalled();
    });
  });

  it('checks for updates from Settings, shows release notes, downloads with progress, and launches installer', async () => {
    updateCheckMock.mockResolvedValue({
      currentVersion: '1.0.1',
      installKind: 'installed',
      installScope: 'user',
      updateAvailable: true,
      isSkipped: false,
      checkedAtUtc: '2026-12-10T10:00:00Z',
      release: {
        tagName: 'v1.1.0',
        version: '1.1.0',
        name: 'Filer v1.1.0',
        releaseNotes: '## 更新内容\n- 新增内置自动更新能力',
        htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.1.0',
        publishedAtUtc: '2026-12-10T09:00:00Z',
        installerAsset: {
          name: 'Filer-1.1.0-win-x64-setup.exe',
          downloadUrl: 'https://example.invalid/setup.exe',
          sizeBytes: 24 * 1024 * 1024,
        },
      },
    });
    updateDownloadMock.mockImplementation(async () => {
      for (const listener of listeners.updateProgress) {
        listener({
          version: '1.1.0',
          phase: 'ready',
          bytesReceived: 24 * 1024 * 1024,
          totalBytes: 24 * 1024 * 1024,
          percent: 100,
          downloadedFilePath: 'C:\\Users\\Demo\\AppData\\Local\\Filer\\updates\\Filer-1.1.0-win-x64-setup.exe',
          sha256Verified: true,
          message: '安装包已下载并通过 SHA256 校验，可立即安装。',
        });
      }
      return {
        version: '1.1.0',
        filePath: 'C:\\Users\\Demo\\AppData\\Local\\Filer\\updates\\Filer-1.1.0-win-x64-setup.exe',
        sizeBytes: 24 * 1024 * 1024,
        sha256: 'abc123',
        verified: true,
      };
    });
    updateInstallMock.mockResolvedValue({
      launched: true,
      installerPath: 'C:\\Users\\Demo\\AppData\\Local\\Filer\\updates\\Filer-1.1.0-win-x64-setup.exe',
      installScope: 'user',
      message: '安装程序已启动，Filer 将自动重启完成更新。',
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Open Settings modal and click "检查更新"
    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('检查更新'));

    await waitFor(() => {
      expect(screen.getByText('发现新版本 v1.1.0')).toBeTruthy();
      expect(screen.getByText(/新增内置自动更新能力/)).toBeTruthy();
    });

    // Click "下载更新"
    fireEvent.click(screen.getByRole('button', { name: '下载更新' }));

    await waitFor(() => {
      expect(screen.getByText('SHA256 校验通过，已准备就绪')).toBeTruthy();
      expect(screen.getByRole('button', { name: '重启更新' })).toBeTruthy();
    });

    // Click "重启更新"
    fireEvent.click(screen.getByRole('button', { name: '重启更新' }));
    await waitFor(() => {
      expect(updateInstallMock).toHaveBeenCalledWith('1.1.0');
    });

    // Click "跳过此版本" persists skippedVersion
    fireEvent.click(screen.getByRole('button', { name: '跳过此版本' }));
    await waitFor(() => {
      expect(updateUpdatesConfigMock).toHaveBeenCalledWith({ skippedVersion: '1.1.0' });
    });
  });

  it('shows Download button instead of Install when a newer release supersedes a previously downloaded version', async () => {
    updateCheckMock
      .mockResolvedValueOnce({
        currentVersion: '1.0.1',
        installKind: 'installed',
        installScope: 'user',
        updateAvailable: true,
        isSkipped: false,
        checkedAtUtc: '2026-12-10T10:00:00Z',
        release: {
          tagName: 'v1.1.0',
          version: '1.1.0',
          name: 'Filer v1.1.0',
          releaseNotes: 'Release 1.1.0',
          htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.1.0',
          installerAsset: {
            name: 'Filer-1.1.0-win-x64-setup.exe',
            downloadUrl: 'https://example.invalid/1.1.0.exe',
            sizeBytes: 20 * 1024 * 1024,
          },
        },
      })
      .mockResolvedValueOnce({
        currentVersion: '1.0.1',
        installKind: 'installed',
        installScope: 'user',
        updateAvailable: true,
        isSkipped: false,
        checkedAtUtc: '2026-12-10T11:00:00Z',
        release: {
          tagName: 'v1.2.0',
          version: '1.2.0',
          name: 'Filer v1.2.0',
          releaseNotes: 'Release 1.2.0',
          htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.2.0',
          installerAsset: {
            name: 'Filer-1.2.0-win-x64-setup.exe',
            downloadUrl: 'https://example.invalid/1.2.0.exe',
            sizeBytes: 22 * 1024 * 1024,
          },
        },
      });

    updateDownloadMock.mockImplementation(async () => {
      for (const listener of listeners.updateProgress) {
        listener({
          version: '1.1.0',
          phase: 'ready',
          bytesReceived: 20 * 1024 * 1024,
          totalBytes: 20 * 1024 * 1024,
          percent: 100,
          downloadedFilePath: 'C:\\updates\\Filer-1.1.0-win-x64-setup.exe',
          sha256Verified: true,
        });
      }
      return {
        version: '1.1.0',
        filePath: 'C:\\updates\\Filer-1.1.0-win-x64-setup.exe',
        sizeBytes: 20 * 1024 * 1024,
        sha256: 'abc',
        verified: true,
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Check and download v1.1.0, then postpone installation
    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('检查更新'));
    await waitFor(() => {
      expect(screen.getByText('发现新版本 v1.1.0')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '下载更新' }));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: '重启更新' })).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '稍后提醒' }));

    // Re-check later when v1.2.0 is published: must offer "下载更新", NOT "重启更新"
    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('查看新版本 v1.1.0'));

    await waitFor(() => {
      expect(screen.getByText('发现新版本 v1.2.0')).toBeTruthy();
    });
    expect(screen.getByRole('button', { name: '下载更新' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
  });

  it('does not attach a completed download from version A to a newly checked version B', async () => {
    let resolveDownloadA!: (res: {
      version: string;
      filePath: string;
      sizeBytes: number;
      sha256: string;
      verified: boolean;
    }) => void;
    const downloadAPromise = new Promise<{
      version: string;
      filePath: string;
      sizeBytes: number;
      sha256: string;
      verified: boolean;
    }>((resolve) => {
      resolveDownloadA = resolve;
    });

    updateCheckMock
      .mockResolvedValueOnce({
        currentVersion: '1.0.1',
        installKind: 'installed',
        installScope: 'user',
        updateAvailable: true,
        isSkipped: false,
        checkedAtUtc: '2026-12-10T10:00:00Z',
        release: {
          tagName: 'v1.1.0',
          version: '1.1.0',
          name: 'Filer v1.1.0',
          releaseNotes: 'Release 1.1.0',
          htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.1.0',
          installerAsset: {
            name: 'Filer-1.1.0-win-x64-setup.exe',
            downloadUrl: 'https://example.invalid/1.1.0.exe',
            sizeBytes: 20 * 1024 * 1024,
          },
        },
      })
      .mockResolvedValueOnce({
        currentVersion: '1.0.1',
        installKind: 'installed',
        installScope: 'user',
        updateAvailable: true,
        isSkipped: false,
        checkedAtUtc: '2026-12-10T11:00:00Z',
        release: {
          tagName: 'v1.2.0',
          version: '1.2.0',
          name: 'Filer v1.2.0',
          releaseNotes: 'Release 1.2.0',
          htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.2.0',
          installerAsset: {
            name: 'Filer-1.2.0-win-x64-setup.exe',
            downloadUrl: 'https://example.invalid/1.2.0.exe',
            sizeBytes: 22 * 1024 * 1024,
          },
        },
      });

    updateDownloadMock.mockReturnValueOnce(downloadAPromise);

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // 1. Check v1.1.0 and start downloading it
    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('检查更新'));
    await waitFor(() => {
      expect(screen.getByText('发现新版本 v1.1.0')).toBeTruthy();
    });
    fireEvent.click(screen.getByRole('button', { name: '下载更新' }));

    // 2. Close modal and re-check while v1.1.0 download is still in flight -> v1.2.0 is now latest
    fireEvent.click(screen.getByRole('button', { name: '关闭更新窗口' }));
    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('查看新版本 v1.1.0'));
    await waitFor(() => {
      expect(screen.getByText('发现新版本 v1.2.0')).toBeTruthy();
    });

    // 3. Now v1.1.0 download finishes: must NOT mark v1.2.0 as ready to install
    await act(async () => {
      resolveDownloadA({
        version: '1.1.0',
        filePath: 'C:\\updates\\Filer-1.1.0-win-x64-setup.exe',
        sizeBytes: 20 * 1024 * 1024,
        sha256: 'abc',
        verified: true,
      });
      await Promise.resolve();
    });

    expect(screen.getByRole('button', { name: '下载更新' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
  });

  it('reverts from Install to Download when pre-install verification rejects a damaged installer', async () => {
    updateCheckMock.mockResolvedValue({
      currentVersion: '1.0.1',
      installKind: 'installed',
      installScope: 'user',
      updateAvailable: true,
      isSkipped: false,
      checkedAtUtc: '2026-12-10T10:00:00Z',
      downloadedFilePath: 'C:\\updates\\Filer-1.1.0-win-x64-setup.exe',
      release: {
        tagName: 'v1.1.0',
        version: '1.1.0',
        name: 'Filer v1.1.0',
        releaseNotes: 'Release 1.1.0',
        htmlUrl: 'https://github.com/GaTTGeng/Filer/releases/tag/v1.1.0',
        installerAsset: {
          name: 'Filer-1.1.0-win-x64-setup.exe',
          downloadUrl: 'https://example.invalid/1.1.0.exe',
          sizeBytes: 20 * 1024 * 1024,
        },
      },
    });

    updateInstallMock.mockImplementation(async () => {
      for (const listener of listeners.updateProgress) {
        listener({
          version: '1.1.0',
          phase: 'error',
          bytesReceived: 0,
          totalBytes: null,
          percent: 0,
          downloadedFilePath: null,
          sha256Verified: false,
          message: '安装前二次 SHA256 校验失败，安装包可能已被篡改，已中止安装。',
        });
      }
      throw new Error('安装前二次 SHA256 校验失败，安装包可能已被篡改，已中止安装。');
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
    fireEvent.click(screen.getByRole('tab', { name: '软件更新' }));
    fireEvent.click(screen.getByText('检查更新'));

    await waitFor(() => {
      expect(screen.getByRole('button', { name: '重启更新' })).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '重启更新' }));

    await waitFor(() => {
      expect(screen.getByText(/安装前二次 SHA256 校验失败/)).toBeTruthy();
      expect(screen.getByRole('button', { name: '下载更新' })).toBeTruthy();
    });
    expect(screen.queryByRole('button', { name: '重启更新' })).toBeNull();
  });

  describe('Miller columns', () => {
    beforeEach(() => {
      if (!Element.prototype.scrollTo) {
        Element.prototype.scrollTo = vi.fn();
        return () => { Reflect.deleteProperty(Element.prototype, 'scrollTo'); };
      }
    });

    function renderColumns(path = '/', sortField: 'size' | 'modifiedAt' = 'size') {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig,
        ui: { ...defaultConfig.ui, viewMode: 'columns', sortField, sortDirection: 'desc' },
        session: { ...defaultConfig.session, tabs: [{ type: 'folder', volumeId: mockLocalVolume.id, path }] },
      });
      render(<App />);
    }

    function listing(path: string, entries: FileNode[]): DirectoryListing {
      return { address: { volumeId: mockLocalVolume.id, path }, entries, listedAtUtc: new Date().toISOString() };
    }

    it('keeps the parent visible, coalesces requests and caches late results by folder', async () => {
      const empty = { ...rootEntries[0], id: 'vol-local-c:/Empty', path: '/Empty', name: 'Empty' };
      let resolveProjects!: (listing: DirectoryListing) => void;
      const pending = new Promise<DirectoryListing>((resolve) => { resolveProjects = resolve; });
      listDirectoryMock.mockImplementation(async ({ path }) => {
        if (path === '/Projects') return pending;
        return listing(path, path === '/' ? [...rootEntries, empty] : []);
      });
      renderColumns();
      fireEvent.click(await screen.findByText('Projects'));
      expect(screen.getByText('正在加载子目录...')).toBeTruthy();
      expect(screen.queryByText('空文件夹')).toBeNull();
      fireEvent.click(screen.getByText('Projects'));
      fireEvent.click(screen.getByText('Empty'));
      await screen.findByText('空文件夹');
      await act(async () => resolveProjects(listing('/Projects', projectsEntries)));
      expect(screen.queryByText('filer-spec.txt')).toBeNull();
      expect(screen.getByText('空文件夹')).toBeTruthy();
      fireEvent.click(screen.getByText('Projects'));
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
      expect(listDirectoryMock.mock.calls.map(([a]) => a.path)).toEqual(['/', '/Projects', '/Empty']);
    });

    it('shows an inline permission error and retries only the failed column', async () => {
      renderColumns();
      const projects = await screen.findByText('Projects');
      listDirectoryMock.mockRejectedValueOnce(new BridgeRpcError({
        code: -32001,
        message: '无权限读取 Projects',
        data: { errorCode: 'PERMISSION_DENIED', rpcCode: -32001, message: '无权限读取 Projects' },
      }));
      fireEvent.click(projects);
      await screen.findByText('无权限读取 Projects');
      expect(screen.getByText('readme.md')).toBeTruthy();
      expect(screen.queryByText('空文件夹')).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '重试' }));
      await screen.findByText('filer-spec.txt');
      expect(screen.queryByText('无权限读取 Projects')).toBeNull();
      expect(listDirectoryMock.mock.calls.map(([a]) => a.path)).toEqual(['/', '/Projects', '/Projects']);
    });

    it('does not let an old preview replace the active listing after Enter', async () => {
      renderColumns();
      const projects = await screen.findByText('Projects');
      let finishPreview!: (value: DirectoryListing) => void;
      listDirectoryMock.mockReturnValueOnce(new Promise((resolve) => { finishPreview = resolve; }));
      fireEvent.click(projects);
      expect(screen.getByText('正在加载子目录...')).toBeTruthy();
      fireEvent.keyDown(window, { key: 'Enter' });
      await screen.findByText('filer-spec.txt');
      await act(async () => finishPreview(listing('/Projects', [])));
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
      expect(screen.queryByText('空文件夹')).toBeNull();
    });

    it.each([
      { field: 'size', expected: ['Projects', 'z', 'a', 'Docs', 'z', 'a', 'Notes', 'z', 'a'] },
      { field: 'modifiedAt', expected: ['a', 'z', 'Projects', 'a', 'z', 'Docs', 'a', 'z', 'Notes'] },
    ] as const)('sorts restored ancestors, current items and selected children by $field', async ({ field, expected }) => {
      const makeNode = (parent: string, name: string, sizeBytes: number, folder = false): FileNode => {
        const path = `${parent === '/' ? '' : parent}/${name}`;
        return {
          ...rootEntries[folder ? 0 : 1],
          id: `vol-local-c:${path}`, name, path, parentPath: parent, parentId: `vol-local-c:${parent}`, sizeBytes,
        };
      };
      listDirectoryMock.mockImplementation(async ({ path }) => {
        if (path === '/Projects/Docs/Notes') return listing(path, []);
        const folder = path === '/' ? 'Projects' : path === '/Projects' ? 'Docs' : 'Notes';
        return listing(path, [makeNode(path, 'a', 4), makeNode(path, 'z', 42), makeNode(path, folder, 0, true)]);
      });
      renderColumns('/Projects', field);
      fireEvent.click(await screen.findByText('Docs'));
      await screen.findByText('Notes');
      expect(Array.from(document.querySelectorAll('[data-file-id]'), (el) => el.textContent)).toEqual(expected);
      fireEvent.click(screen.getByText('Notes'));
      await screen.findByText('空文件夹');
      expect(document.querySelector('[data-file-id="vol-local-c:/Projects/Docs/Notes"]')).toBeTruthy();
    });

    it('renders the system recycle bin count and controls in an empty trash view', async () => {
      renderColumns();
      await screen.findByText('Projects');
      const explorerBtn = screen.getByRole('button', { name: '在系统资源管理器中打开' });
      expect((explorerBtn as HTMLButtonElement).disabled).toBe(false);
      fireEvent.click(explorerBtn);
      expect(filerApi.storage.openDirectoryInExplorer).toHaveBeenCalledWith({
        volumeId: 'vol-local-c',
        path: '/',
      });
      fireEvent.click(screen.getByText('Lab NFS'));
      await screen.findByText('此文件夹为空');
      expect((screen.getByRole('button', { name: '在系统资源管理器中打开' }) as HTMLButtonElement).disabled).toBe(true);
      expect((screen.getByRole('button', { name: '刷新' }) as HTMLButtonElement).disabled).toBe(false);
      vi.mocked(filerApi.storage.getRecycleBinInfo).mockResolvedValueOnce({
        supported: true, itemCount: 3, totalBytes: 2048,
      });
      vi.mocked(filerApi.storage.listRecycleBinItems).mockRejectedValueOnce(new Error('无法列出明细'));
      fireEvent.click(screen.getByText('废纸篓'));
      await screen.findByText('Windows 系统回收站中有 3 个项目');
      expect(screen.getByRole('alert').textContent).toContain('无法列出明细');
      expect(screen.getByRole('button', { name: '清空系统回收站' })).toBeTruthy();
      fireEvent.click(screen.getByRole('button', { name: '打开系统回收站' }));
      expect(filerApi.storage.openRecycleBin).toHaveBeenCalledOnce();
      fireEvent.click(screen.getByRole('button', { name: '刷新' }));
      await screen.findByText('Windows 系统回收站是空的');
      expect(screen.queryByText('清空系统回收站')).toBeNull();
    });

    it('shows the shared empty states for virtual locations, folders and search', async () => {
      renderColumns();
      await screen.findByText('Projects');
      fireEvent.click(screen.getByText('最近使用'));
      expect(screen.getByText('暂无最近使用记录')).toBeTruthy();
      fireEvent.click(screen.getByText('星标收藏'));
      expect(screen.getByText('暂无星标收藏项目')).toBeTruthy();
      fireEvent.click(screen.getByText('Lab NFS'));
      const emptyState = (await screen.findByText('此文件夹为空')).parentElement!;
      expect(within(emptyState).getByRole('button', { name: '新建文件夹' })).toBeTruthy();
      vi.mocked(filerApi.storage.search).mockResolvedValueOnce({
        query: 'missing', entries: [], truncated: false, scannedDirectories: 1, durationMs: 1,
      });
      fireEvent.keyDown(window, { key: 'f', ctrlKey: true });
      fireEvent.change(screen.getByRole('textbox', { name: '搜索文件' }), { target: { value: 'missing' } });
      await screen.findByText('未找到与「missing」匹配的项目');
      fireEvent.click(screen.getByRole('button', { name: '清除搜索条件' }));
      expect(screen.getByText('此文件夹为空')).toBeTruthy();
    });
  });

  describe.each(['icons', 'list', 'columns', 'gallery'] as const)('inline rename in %s', (viewMode) => {
    beforeEach(async () => {
      // jsdom does not implement the column container's horizontal scrolling.
      const stubScroll = viewMode === 'columns' && !Element.prototype.scrollTo;
      if (stubScroll) Element.prototype.scrollTo = vi.fn();
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...defaultConfig,
        ui: { ...defaultConfig.ui, viewMode },
      });
      render(<App />);
      await screen.findByText('readme.md');
      return () => {
        if (stubScroll) Reflect.deleteProperty(Element.prototype, 'scrollTo');
      };
    });

    it('focuses the F2 editor and commits the selected file with Enter', async () => {
      vi.mocked(filerApi.storage.move).mockResolvedValueOnce({
        ...rootEntries[1], id: 'vol-local-c:/notes.md', path: '/notes.md', name: 'notes.md',
      });
      fireEvent.click(screen.getByText('readme.md'));
      fireEvent.keyDown(window, { key: 'F2' });
      const editor = await screen.findByDisplayValue('readme.md');
      await waitFor(() => expect(document.activeElement).toBe(editor));
      expect(editor.closest('button')).toBeNull();
      fireEvent.doubleClick(editor);
      fireEvent.contextMenu(editor);
      expect(screen.queryByText('重命名')).toBeNull();
      fireEvent.change(editor, { target: { value: 'notes.md' } });
      fireEvent.keyDown(editor, { key: 'Enter' });

      await screen.findAllByText('notes.md');
      expect(filerApi.storage.move).toHaveBeenCalledTimes(1);
      expect(filerApi.storage.move).toHaveBeenCalledWith(
        { volumeId: mockLocalVolume.id, path: '/readme.md' },
        { volumeId: mockLocalVolume.id, path: '/notes.md' },
        'fail'
      );
      expect(filerApi.storage.openWithDefaultApp).not.toHaveBeenCalled();
    });

    it('targets the right-clicked item and restores Enter to open after Escape', async () => {
      fireEvent.contextMenu(screen.getByText('readme.md'));
      fireEvent.click(screen.getByText('重命名'));
      const editor = await screen.findByDisplayValue('readme.md');
      fireEvent.change(editor, { target: { value: 'discard.md' } });
      fireEvent.keyDown(editor, { key: 'Escape' });
      expect(screen.queryByDisplayValue('discard.md')).toBeNull();
      expect(filerApi.storage.move).not.toHaveBeenCalled();

      fireEvent.keyDown(window, { key: 'Enter' });
      expect(filerApi.storage.openWithDefaultApp).toHaveBeenCalledWith({
        volumeId: mockLocalVolume.id, path: '/readme.md',
      });
    });

    it('starts editing a newly created folder and commits on blur', async () => {
      createDirectoryMock.mockResolvedValueOnce({
        ...rootEntries[0], id: 'vol-local-c:/新建文件夹', path: '/新建文件夹', name: '新建文件夹',
      });
      vi.mocked(filerApi.storage.move).mockResolvedValueOnce({
        ...rootEntries[0], id: 'vol-local-c:/Photos', path: '/Photos', name: 'Photos',
      });
      fireEvent.click(screen.getByRole('button', { name: '新建' }));
      fireEvent.click(screen.getByRole('menuitem', { name: /新建文件夹/ }));
      const editor = await screen.findByDisplayValue('新建文件夹');
      fireEvent.change(editor, { target: { value: 'Photos' } });
      fireEvent.blur(editor);

      await screen.findAllByText('Photos');
      expect(filerApi.storage.move).toHaveBeenCalledTimes(1);
      expect(filerApi.storage.move).toHaveBeenCalledWith(
        { volumeId: mockLocalVolume.id, path: '/新建文件夹' },
        { volumeId: mockLocalVolume.id, path: '/Photos' },
        'fail'
      );
    });
  });

  it('lazily loads children on first list-view expand, supports nested & empty folders, and caches results', async () => {
    let resolveProjects!: (listing: DirectoryListing) => void;
    const projectsPromise = new Promise<DirectoryListing>((resolve) => {
      resolveProjects = resolve;
    });

    const nestedEmptyFolder: FileNode = {
      id: 'vol-local-c:/Projects/EmptySub',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/EmptySub',
      parentPath: '/Projects',
      name: 'EmptySub',
      kind: 'folder',
      kindLabel: '文件夹',
      sizeBytes: 0,
      modifiedAt: '2026-12-03T10:00:00Z',
      createdAt: '2026-12-03T10:00:00Z',
    };

    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.path === '/Projects') {
        return projectsPromise;
      }
      if (address.path === '/Projects/EmptySub') {
        return {
          address,
          entries: [],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Clicking expand arrow triggers listDirectory('/Projects') and shows loading state
    const expandProjectsBtn = screen.getByRole('button', { name: '展开 Projects' });
    fireEvent.click(expandProjectsBtn);

    await waitFor(() => {
      expect(screen.getByText('正在加载子目录...')).toBeTruthy();
    });
    expect(listDirectoryMock).toHaveBeenCalledWith({
      volumeId: 'vol-local-c',
      path: '/Projects',
    });

    // Resolve the listing with a file and a nested subfolder
    await act(async () => {
      resolveProjects({
        address: { volumeId: 'vol-local-c', path: '/Projects' },
        entries: [...projectsEntries, nestedEmptyFolder],
        listedAtUtc: new Date().toISOString(),
      });
    });

    await waitFor(() => {
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
      expect(screen.getByText('EmptySub')).toBeTruthy();
    });

    // Collapse and re-expand Projects: should hit cache and not re-fetch
    const callsBeforeToggle = listDirectoryMock.mock.calls.filter(
      ([addr]) => addr.path === '/Projects'
    ).length;
    fireEvent.click(screen.getByRole('button', { name: '收起 Projects' }));
    expect(screen.queryByText('filer-spec.txt')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
    await waitFor(() => {
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
    });
    const callsAfterToggle = listDirectoryMock.mock.calls.filter(
      ([addr]) => addr.path === '/Projects'
    ).length;
    expect(callsAfterToggle).toBe(callsBeforeToggle);

    // Expanding nested empty folder triggers listDirectory and shows empty placeholder
    fireEvent.click(screen.getByRole('button', { name: '展开 EmptySub' }));
    await waitFor(() => {
      expect(screen.getByText('空文件夹')).toBeTruthy();
    });
    expect(listDirectoryMock).toHaveBeenCalledWith({
      volumeId: 'vol-local-c',
      path: '/Projects/EmptySub',
    });
  });

  it('shows inline error row with retry when expanding a protected folder in list view', async () => {
    let attempts = 0;
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.path === '/Projects') {
        attempts += 1;
        if (attempts === 1) {
          throw new BridgeRpcError({
            code: -32001,
            message: '访问被拒绝：无权限读取该目录',
            data: {
              errorCode: 'PERMISSION_DENIED',
              rpcCode: -32001,
              message: '访问被拒绝：无权限读取该目录',
              retryable: false,
            },
          });
        }
        return {
          address,
          entries: projectsEntries,
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));

    await waitFor(() => {
      expect(screen.getByText('访问被拒绝：无权限读取该目录')).toBeTruthy();
    });

    // Clicking Retry re-fetches and renders children
    fireEvent.click(screen.getByRole('button', { name: '重试' }));

    await waitFor(() => {
      expect(screen.getByText('filer-spec.txt')).toBeTruthy();
    });
    expect(screen.queryByText('访问被拒绝：无权限读取该目录')).toBeNull();
  });

  it('ignores a slow superseded expansion response after navigating into the same folder', async () => {
    let resolveSlowExpand!: (listing: DirectoryListing) => void;
    const slowExpandPromise = new Promise<DirectoryListing>((resolve) => {
      resolveSlowExpand = resolve;
    });

    const staleFile: FileNode = {
      id: 'vol-local-c:/Projects/stale.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/stale.txt',
      parentPath: '/Projects',
      name: 'stale.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 64,
      modifiedAt: '2026-12-01T10:00:00Z',
      createdAt: '2026-12-01T10:00:00Z',
    };

    const freshFile: FileNode = {
      id: 'vol-local-c:/Projects/fresh.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/fresh.txt',
      parentPath: '/Projects',
      name: 'fresh.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 128,
      modifiedAt: '2026-12-04T10:00:00Z',
      createdAt: '2026-12-04T10:00:00Z',
    };

    let projectsCallCount = 0;
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.path === '/Projects') {
        projectsCallCount += 1;
        if (projectsCallCount === 1) {
          return slowExpandPromise;
        }
        return {
          address,
          entries: [freshFile],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // 1. Trigger slow expand request (#1) on Projects
    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
    await waitFor(() => {
      expect(projectsCallCount).toBe(1);
    });

    // 2. Before #1 finishes, double-click Projects to navigate into it (#2 resolves immediately with fresh.txt)
    fireEvent.doubleClick(screen.getByText('Projects'));
    await waitFor(() => {
      expect(screen.getByText('fresh.txt')).toBeTruthy();
    });

    // 3. Now the stale expand response (#1) resolves with stale.txt
    await act(async () => {
      resolveSlowExpand({
        address: { volumeId: 'vol-local-c', path: '/Projects' },
        entries: [staleFile],
        listedAtUtc: new Date().toISOString(),
      });
      await Promise.resolve();
    });

    // 4. fresh.txt must remain and stale.txt must be rejected
    expect(screen.getByText('fresh.txt')).toBeTruthy();
    expect(screen.queryByText('stale.txt')).toBeNull();

    // 5. Navigating back to parent must not show a stuck expansion spinner
    const backBtn = Array.from(document.querySelectorAll('button')).find(
      (btn) => btn.querySelector('.lucide-chevron-left') !== null
    );
    expect(backBtn).toBeTruthy();
    fireEvent.click(backBtn!);
    await waitFor(() => {
      expect(screen.getByText('readme.md')).toBeTruthy();
      expect(screen.getByText('fresh.txt')).toBeTruthy();
    });
    expect(screen.queryByText('正在加载子目录...')).toBeNull();
  });

  it('invalidates a pending expansion response when the folder is deleted before it resolves', async () => {
    let resolveSlowExpand!: (listing: DirectoryListing) => void;
    const slowExpandPromise = new Promise<DirectoryListing>((resolve) => {
      resolveSlowExpand = resolve;
    });

    const staleDeletedChild: FileNode = {
      id: 'vol-local-c:/Projects/deleted-child.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/deleted-child.txt',
      parentPath: '/Projects',
      name: 'deleted-child.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 32,
      modifiedAt: '2026-12-01T10:00:00Z',
      createdAt: '2026-12-01T10:00:00Z',
    };

    const recreatedChild: FileNode = {
      id: 'vol-local-c:/Projects/recreated-child.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/recreated-child.txt',
      parentPath: '/Projects',
      name: 'recreated-child.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 64,
      modifiedAt: '2026-12-05T10:00:00Z',
      createdAt: '2026-12-05T10:00:00Z',
    };

    let rootDeleted = false;
    let projectsCalls = 0;
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.path === '/Projects') {
        projectsCalls += 1;
        if (projectsCalls === 1) {
          return slowExpandPromise;
        }
        return {
          address,
          entries: [recreatedChild],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootDeleted ? rootEntries.filter((e) => e.name !== 'Projects') : rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // 1. Start slow expand on Projects
    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
    await waitFor(() => {
      expect(projectsCalls).toBe(1);
    });

    // 2. Delete Projects via context menu while expansion is pending
    rootDeleted = true;
    fireEvent.contextMenu(screen.getByText('Projects'));
    await waitFor(() => {
      expect(screen.getByText('移到废纸篓')).toBeTruthy();
    });
    fireEvent.click(screen.getByText('移到废纸篓'));

    await waitFor(() => {
      expect(screen.queryByText('Projects')).toBeNull();
    });

    // 3. Late expansion response resolves after deletion: must be ignored
    await act(async () => {
      resolveSlowExpand({
        address: { volumeId: 'vol-local-c', path: '/Projects' },
        entries: [staleDeletedChild],
        listedAtUtc: new Date().toISOString(),
      });
      await Promise.resolve();
    });

    expect(screen.queryByText('deleted-child.txt')).toBeNull();

    // 4. Recreate Projects (simulated via directory change event) and verify expanding fetches fresh listing
    rootDeleted = false;
    await act(async () => {
      for (const listener of listeners.directoryChanged) {
        listener({ volumeId: 'vol-local-c', path: '/', folderId: 'vol-local-c:/' });
      }
    });

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Collapse & re-expand Projects (was previously expanded before deletion)
    const toggleBtn = screen.getByRole('button', { name: /(收起|展开) Projects/ });
    if (toggleBtn.getAttribute('aria-expanded') === 'true') {
      fireEvent.click(toggleBtn);
    }
    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));

    await waitFor(() => {
      expect(screen.getByText('recreated-child.txt')).toBeTruthy();
    });
    expect(screen.queryByText('deleted-child.txt')).toBeNull();
    expect(projectsCalls).toBe(2);
  });

  it('invalidates expansion cache on rename so a new folder at the original path fetches fresh contents', async () => {
    const nfsProjects: FileNode = {
      id: 'vol-nfs-lab:/Projects',
      volumeId: 'vol-nfs-lab',
      parentId: 'vol-nfs-lab:/',
      path: '/Projects',
      parentPath: '/',
      name: 'Projects',
      kind: 'folder',
      kindLabel: '文件夹',
      sizeBytes: 0,
      modifiedAt: '2026-12-01T10:00:00Z',
      createdAt: '2026-12-01T10:00:00Z',
    };

    const nfsOldChild: FileNode = {
      id: 'vol-nfs-lab:/Projects/old.txt',
      volumeId: 'vol-nfs-lab',
      parentId: 'vol-nfs-lab:/Projects',
      path: '/Projects/old.txt',
      parentPath: '/Projects',
      name: 'old.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 100,
      modifiedAt: '2026-12-01T10:00:00Z',
      createdAt: '2026-12-01T10:00:00Z',
    };

    const nfsNewChild: FileNode = {
      id: 'vol-nfs-lab:/Projects/new.txt',
      volumeId: 'vol-nfs-lab',
      parentId: 'vol-nfs-lab:/Projects',
      path: '/Projects/new.txt',
      parentPath: '/Projects',
      name: 'new.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 200,
      modifiedAt: '2026-12-06T10:00:00Z',
      createdAt: '2026-12-06T10:00:00Z',
    };

    let renamed = false;
    let recreated = false;
    let nfsProjectsCalls = 0;

    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.volumeId === 'vol-nfs-lab' && address.path === '/') {
        const entries: FileNode[] = [];
        if (renamed) {
          entries.push({
            ...nfsProjects,
            id: 'vol-nfs-lab:/Projects-Old',
            path: '/Projects-Old',
            name: 'Projects-Old',
          });
        }
        if (!renamed || recreated) {
          entries.push(nfsProjects);
        }
        return { address, entries, listedAtUtc: new Date().toISOString() };
      }
      if (address.volumeId === 'vol-nfs-lab' && address.path === '/Projects') {
        nfsProjectsCalls += 1;
        return {
          address,
          entries: recreated ? [nfsNewChild] : [nfsOldChild],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    const { filerApi } = await import('./services/filerApi');
    vi.mocked(filerApi.storage.move).mockImplementation(async () => {
      renamed = true;
      return {
        ...nfsProjects,
        id: 'vol-nfs-lab:/Projects-Old',
        path: '/Projects-Old',
        name: 'Projects-Old',
      };
    });
    createDirectoryMock.mockImplementation(async () => {
      recreated = true;
      return nfsProjects;
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    // Switch to NFS volume and expand /Projects
    fireEvent.click(screen.getByText('Lab NFS'));
    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
    await waitFor(() => {
      expect(screen.getByText('old.txt')).toBeTruthy();
    });
    expect(nfsProjectsCalls).toBe(1);

    // Rename Projects -> Projects-Old
    fireEvent.contextMenu(screen.getByText('Projects'));
    await waitFor(() => {
      expect(screen.getByText('重命名')).toBeTruthy();
    });
    fireEvent.click(screen.getByText('重命名'));

    const renameInput = await waitFor(() => {
      const input = document.querySelector('input[type="text"]') as HTMLInputElement | null;
      expect(input).toBeTruthy();
      return input!;
    });
    fireEvent.change(renameInput, { target: { value: 'Projects-Old' } });
    fireEvent.keyDown(renameInput, { key: 'Enter' });

    await waitFor(() => {
      expect(screen.getByText('Projects-Old')).toBeTruthy();
    });

    // Create a new folder at /Projects (mocked via createDirectory) and expand it
    fireEvent.click(screen.getByRole('button', { name: '新建' }));
    fireEvent.click(screen.getByRole('menuitem', { name: /新建文件夹/ }));

    // Cancel inline rename on newly created folder so its row renders normally
    const createdRenameInput = await waitFor(() => {
      const input = document.querySelector('input[type="text"]') as HTMLInputElement | null;
      expect(input).toBeTruthy();
      return input!;
    });
    fireEvent.keyDown(createdRenameInput, { key: 'Escape' });

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // Collapse if still expanded from prior node id, then expand to trigger fresh listDirectory
    const toggleBtn = screen.getByRole('button', { name: /^(收起|展开) Projects$/ });
    if (toggleBtn.getAttribute('aria-expanded') === 'true') {
      fireEvent.click(toggleBtn);
    }
    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));

    await waitFor(() => {
      expect(screen.getByText('new.txt')).toBeTruthy();
    });
    expect(nfsProjectsCalls).toBe(2);
  });

  it('refreshes an expanded destination folder after a transfer completes into it', async () => {
    const droppedFile: FileNode = {
      id: 'vol-local-c:/Projects/dropped.txt',
      volumeId: 'vol-local-c',
      parentId: 'vol-local-c:/Projects',
      path: '/Projects/dropped.txt',
      parentPath: '/Projects',
      name: 'dropped.txt',
      kind: 'document',
      kindLabel: '文本文档',
      extension: 'txt',
      sizeBytes: 42,
      modifiedAt: '2026-12-07T10:00:00Z',
      createdAt: '2026-12-07T10:00:00Z',
    };

    let transferred = false;
    listDirectoryMock.mockImplementation(async (address: StorageAddress) => {
      if (address.path === '/Projects') {
        return {
          address,
          entries: transferred ? [droppedFile] : [],
          listedAtUtc: new Date().toISOString(),
        };
      }
      return {
        address,
        entries: rootEntries,
        listedAtUtc: new Date().toISOString(),
      };
    });

    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Projects')).toBeTruthy();
    });

    // 1. Expand initially empty Projects folder
    fireEvent.click(screen.getByRole('button', { name: '展开 Projects' }));
    await waitFor(() => {
      expect(screen.getByText('空文件夹')).toBeTruthy();
    });

    // 2. Simulate completed copy transfer into /Projects/dropped.txt
    transferred = true;
    await act(async () => {
      for (const listener of listeners.transferUpdated) {
        listener({
          id: 'tx-1',
          operation: 'copy',
          title: 'dropped.txt',
          sourceLabel: 'readme.md',
          targetLabel: 'Projects',
          source: { volumeId: 'vol-local-c', path: '/readme.md' },
          target: { volumeId: 'vol-local-c', path: '/Projects/dropped.txt' },
          transferredBytes: 42,
          totalBytes: 42,
          speedLabel: '1 KB/s',
          protocolHint: '本地磁盘',
          status: 'completed',
        });
      }
    });

    // 3. Expanded Projects folder must refresh and display dropped.txt instead of staying "空文件夹"
    await waitFor(() => {
      expect(screen.getByText('dropped.txt')).toBeTruthy();
    });
    expect(screen.queryByText('空文件夹')).toBeNull();
  });
  describe('Windows Recycle Bin', () => {
    const first = {
      id: 'A'.repeat(64), name: 'summary.txt', originalPath: 'C:\\Work\\summary.txt',
      deletedAtUtc: '2026-01-01T00:00:00Z', isFolder: false, sizeBytes: 1024, typeName: '文本文档',
    };
    const second = {
      ...first, id: 'B'.repeat(64), name: 'archive', originalPath: 'C:\\Work\\archive',
      isFolder: true, sizeBytes: 2048, typeName: '文件夹',
    };

    const openTrash = async () => {
      render(<App />);
      await screen.findByText('Projects');
      expect(filerApi.storage.listRecycleBinItems).not.toHaveBeenCalled();
      vi.mocked(filerApi.storage.listRecycleBinItems).mockResolvedValueOnce([first, second]);
      fireEvent.click(screen.getByText('废纸篓'));
      await screen.findByText(first.originalPath);
      expect(screen.getByText('Windows 系统回收站中有 2 个项目')).toBeTruthy();
    };

    it.each(['menu', 'keyboard'])('recycles live local search results from the trash tab via %s', async (action) => {
      await openTrash();
      vi.mocked(filerApi.storage.search).mockResolvedValueOnce({
        query: 'readme', entries: [rootEntries[1]], truncated: false, scannedDirectories: 1, durationMs: 1,
      });
      fireEvent.keyDown(window, { key: 'f', ctrlKey: true });
      const search = screen.getByRole('textbox', { name: '搜索文件' });
      fireEvent.change(search, { target: { value: 'readme' } });
      const result = await screen.findByText('readme.md');
      search.blur();
      if (action === 'menu') {
        fireEvent.contextMenu(result);
        await act(async () => { fireEvent.click(screen.getByText('移到废纸篓')); });
      } else {
        fireEvent.click(result);
        fireEvent.keyDown(window, { key: ' ' });
        fireEvent.click(await screen.findByRole('button', { name: '关闭预览' }));
        fireEvent.keyDown(window, { key: 'Delete', shiftKey: true });
        expect(screen.getByRole('alertdialog').textContent).toContain('永久删除 1 个项目');
        fireEvent.click(screen.getByRole('button', { name: '取消' }));
        await act(async () => { fireEvent.keyDown(window, { key: 'Delete' }); });
      }
      expect(screen.queryByRole('alertdialog')).toBeNull();
      expect(filerApi.storage.delete).toHaveBeenCalledWith(
        { volumeId: mockLocalVolume.id, path: '/readme.md' },
        { recursive: true, useRecycleBin: true }
      );
      expect(filerApi.storage.deleteRecycleBinItems).not.toHaveBeenCalled();
    });

    it('inspects a Shell row and confirms a single restore before refreshing', async () => {
      await openTrash();
      fireEvent.contextMenu(screen.getByText(first.name));
      expect(screen.queryByText('快速预览')).toBeNull();
      fireEvent.click(screen.getByText('显示简介'));
      const inspector = await screen.findByTestId('inspector-panel');
      expect(inspector.textContent).toContain(first.originalPath);
      expect(inspector.textContent).toContain('删除时间');
      fireEvent.contextMenu(screen.getByText(first.originalPath));
      fireEvent.click(screen.getByText('放回原处'));
      expect(screen.getByRole('alertdialog').textContent).toContain(first.originalPath);
      expect(filerApi.storage.restoreRecycleBinItems).not.toHaveBeenCalled();
      vi.mocked(filerApi.storage.listRecycleBinItems).mockResolvedValueOnce([second]);
      fireEvent.click(screen.getByRole('button', { name: '放回原处' }));
      await screen.findByText('Windows 系统回收站中有 1 个项目');
      expect(filerApi.storage.restoreRecycleBinItems).toHaveBeenCalledWith([first.id]);
      expect(screen.queryByText(first.name)).toBeNull();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
    });

    it('cancels and confirms batch deletion by ID only, never by path or emptying the bin', async () => {
      await openTrash();
      fireEvent.click(screen.getByLabelText('全选回收站项目'));
      fireEvent.keyDown(window, { key: 'Delete' });
      expect(screen.getByRole('alertdialog').textContent).toContain('永久删除 2 个项目');
      fireEvent.click(screen.getByRole('button', { name: '取消' }));
      expect(filerApi.storage.deleteRecycleBinItems).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '永久删除所选' }));
      fireEvent.click(screen.getByRole('button', { name: '永久删除' }));
      await screen.findByText('Windows 系统回收站是空的');
      expect(filerApi.storage.deleteRecycleBinItems).toHaveBeenCalledOnce();
      expect(new Set(vi.mocked(filerApi.storage.deleteRecycleBinItems).mock.calls[0][0]))
        .toEqual(new Set([first.id, second.id]));
      expect(filerApi.storage.emptyRecycleBin).not.toHaveBeenCalled();
      expect(filerApi.storage.delete).not.toHaveBeenCalled();
    });

    it('refreshes after a partial Shell failure and separately confirms emptying the bin', async () => {
      await openTrash();
      fireEvent.click(screen.getByText(first.name));
      fireEvent.click(screen.getByText(second.name), { ctrlKey: true });
      fireEvent.click(screen.getByRole('button', { name: '还原所选' }));
      vi.mocked(filerApi.storage.restoreRecycleBinItems).mockRejectedValueOnce(new Error('存在同名项目'));
      vi.mocked(filerApi.storage.listRecycleBinItems).mockResolvedValueOnce([second]);
      fireEvent.click(screen.getByRole('button', { name: '放回原处' }));
      await screen.findByText('存在同名项目');
      await screen.findByText('Windows 系统回收站中有 1 个项目');
      expect(screen.queryByText(first.name)).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '清空系统回收站' }));
      expect(filerApi.storage.emptyRecycleBin).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '清空废纸篓' }));
      await screen.findByText('Windows 系统回收站是空的');
      expect(filerApi.storage.emptyRecycleBin).toHaveBeenCalledOnce();
    });
  });

  describe('NFSv3 drive mapping', () => {
    const readOnly = {
      ...mockNfsVolume, readOnly: true,
      nfsConfig: { ...mockNfsVolume.nfsConfig!, readOnly: true },
    };
    const mapped = { ...readOnly, driveLetter: 'W:' };

    it('asks separately for a session drive and keeps the app mount on driver failure', async () => {
      vi.mocked(filerApi.nfs.mount).mockResolvedValueOnce(readOnly);
      vi.mocked(filerApi.nfs.setDrive).mockRejectedValueOnce(new Error('未安装 Dokany'));
      render(<App />);
      await screen.findByText('Lab NFS');
      expect(screen.queryByLabelText('选择盘符：Lab NFS')).toBeNull();
      fireEvent.click(screen.getByRole('button', { name: '挂载 NFS 导出' }));
      expect(screen.queryByLabelText('Windows 盘符')).toBeNull();
      fireEvent.change(screen.getByLabelText('NFS 服务端主机 / IP'), { target: { value: 'test.invalid' } });
      fireEvent.change(screen.getByLabelText('导出路径 (Export Path)'), { target: { value: '/data' } });
      fireEvent.click(screen.getByLabelText('只读挂载'));
      const drive = screen.getByLabelText('Windows 盘符') as HTMLSelectElement;
      expect(drive.value).toBe('');
      fireEvent.change(drive, { target: { value: 'W:' } });
      fireEvent.click(screen.getByText('挂载 NFS'));
      await screen.findByText('映射失败，已保留应用内挂载：未安装 Dokany');
      expect(vi.mocked(filerApi.nfs.mount).mock.calls[0][0].config.driveLetter).toBeUndefined();
      expect(filerApi.nfs.setDrive).toHaveBeenCalledWith(readOnly.id, 'W:', true);
      expect(filerApi.nfs.unmount).not.toHaveBeenCalled();
    });

    it('does not inherit writable drive consent when switching modes and disables the directory cache', async () => {
      const uncached = { ...mockNfsVolume, nfsConfig: { ...mockNfsVolume.nfsConfig!, directoryCache: false } };
      vi.mocked(filerApi.nfs.mount).mockResolvedValueOnce(uncached);
      vi.mocked(filerApi.nfs.setDrive).mockResolvedValueOnce({ ...uncached, driveLetter: 'V:' });
      render(<App />);
      await screen.findByText('Lab NFS');
      fireEvent.click(screen.getByRole('button', { name: '挂载 NFS 导出' }));
      fireEvent.change(screen.getByLabelText('NFS 服务端主机 / IP'), { target: { value: 'test.invalid' } });
      fireEvent.change(screen.getByLabelText('导出路径 (Export Path)'), { target: { value: '/data' } });
      fireEvent.click(screen.getByLabelText(/允许读写盘符/));
      fireEvent.change(screen.getByLabelText('Windows 盘符'), { target: { value: 'T:' } });
      fireEvent.click(screen.getByLabelText('只读挂载'));
      expect((screen.getByLabelText('Windows 盘符') as HTMLSelectElement).value).toBe('');
      fireEvent.click(screen.getByLabelText('只读挂载'));
      expect(screen.queryByLabelText('Windows 盘符')).toBeNull();
      fireEvent.click(screen.getByLabelText(/允许读写盘符/));
      fireEvent.change(screen.getByLabelText('Windows 盘符'), { target: { value: 'V:' } });
      fireEvent.click(screen.getByText('挂载 NFS'));
      await waitFor(() => expect(filerApi.nfs.setDrive).toHaveBeenCalledWith(uncached.id, 'V:', true, true));
      const config = vi.mocked(filerApi.nfs.mount).mock.calls[0][0].config;
      expect(config).toMatchObject({ readOnly: false, directoryCache: false });
      expect(config.driveLetter).toBeUndefined();
    });

    it('requires writable confirmation again when the sidebar letter changes', async () => {
      const uncached = { ...mockNfsVolume, nfsConfig: { ...mockNfsVolume.nfsConfig!, directoryCache: false } };
      const mapped = { ...uncached, driveLetter: 'V:' };
      vi.mocked(filerApi.storage.listVolumes)
        .mockResolvedValueOnce([mockLocalVolume, uncached])
        .mockResolvedValueOnce([mockLocalVolume, mapped]);
      vi.mocked(filerApi.nfs.setDrive).mockResolvedValueOnce(mapped);
      render(<App />);
      const drive = await screen.findByLabelText('选择盘符：Lab NFS');
      fireEvent.change(drive, { target: { value: 'W:' } });
      const button = screen.getByRole('button', { name: '映射盘符' }) as HTMLButtonElement;
      expect(button.disabled).toBe(true);
      fireEvent.click(screen.getByLabelText(/允许读写盘符/));
      expect(button.disabled).toBe(false);
      fireEvent.change(drive, { target: { value: 'V:' } });
      expect(button.disabled).toBe(true);
      expect(filerApi.nfs.setDrive).not.toHaveBeenCalled();
      fireEvent.click(screen.getByLabelText(/允许读写盘符/));
      fireEvent.click(button);
      await screen.findByText('V: · 读写');
      expect(filerApi.nfs.setDrive).toHaveBeenCalledWith(uncached.id, 'V:', true, true);
    });

    it('shows the live letter only after explicit confirmation and can unmap without ejecting', async () => {
      vi.mocked(filerApi.storage.listVolumes)
        .mockResolvedValueOnce([mockLocalVolume, readOnly])
        .mockResolvedValueOnce([mockLocalVolume, mapped])
        .mockResolvedValueOnce([mockLocalVolume, readOnly]);
      vi.mocked(filerApi.nfs.setDrive).mockResolvedValueOnce(mapped).mockResolvedValueOnce(readOnly);
      render(<App />);
      const drive = await screen.findByLabelText('选择盘符：Lab NFS');
      fireEvent.change(drive, { target: { value: 'W:' } });
      expect(filerApi.nfs.setDrive).not.toHaveBeenCalled();
      fireEvent.click(screen.getByRole('button', { name: '映射盘符' }));
      await screen.findByText('W: · 只读');
      expect(filerApi.nfs.setDrive).toHaveBeenCalledWith(readOnly.id, 'W:', true);
      fireEvent.click(screen.getByRole('button', { name: '取消映射' }));
      await screen.findByLabelText('选择盘符：Lab NFS');
      expect(filerApi.nfs.setDrive).toHaveBeenLastCalledWith(readOnly.id, 'W:', false);
      expect(filerApi.nfs.unmount).not.toHaveBeenCalled();
    });
  });

  describe('system tray, right-click menu & post-update close prompt', () => {
    const postUpdateConfig: AppConfigSnapshot = {
      ...defaultConfig,
      ui: {
        ...defaultConfig.ui,
        tray: {
          showTrayIcon: true,
          closeAction: 'minimize_to_tray',
          minimizeToTrayOnMinimize: false,
          startMinimizedToTray: false,
          launchAtStartup: false,
          trayClickAction: 'toggle_window',
          showTrayBalloonNotifications: true,
          keepMountsAliveInTray: true,
          promptOnFirstCloseAfterUpdate: true,
          lastPromptedVersion: null,
        },
      },
    };

    it('shows the post-update first-close prompt, remembers minimize-to-tray, and skips prompting on subsequent closes', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce(postUpdateConfig);
      render(<App />);
      await screen.findByText('Projects');

      // First close triggers the post-update prompt
      fireEvent.click(screen.getByRole('button', { name: '关闭' }));
      const dialog = await screen.findByRole('dialog');
      expect(within(dialog).getByText(/更新后首次关闭/)).toBeTruthy();
      expect(within(dialog).getByRole('radio', { name: /最小化到系统托盘/ }).getAttribute('aria-checked')).toBe('true');

      // Confirm minimizing to tray with "remember" checked
      fireEvent.click(within(dialog).getByRole('button', { name: '最小化到托盘' }));

      await waitFor(() => {
        expect(filerApi.windowControls.hideToTray).toHaveBeenCalledTimes(1);
      });
      expect(filerApi.config.updateUi).toHaveBeenCalledWith(
        expect.objectContaining({
          tray: expect.objectContaining({
            closeAction: 'minimize_to_tray',
            lastPromptedVersion: '1.0.1',
          }),
        })
      );
      expect(filerApi.windowControls.close).not.toHaveBeenCalled();

      // Restore from tray, then close again: should hide directly without prompting
      act(() => {
        listeners.windowHiddenToTrayChanged.forEach((fn) => fn({ hidden: false }));
      });
      fireEvent.click(screen.getByRole('button', { name: '关闭' }));
      await waitFor(() => {
        expect(filerApi.windowControls.hideToTray).toHaveBeenCalledTimes(2);
      });
      expect(screen.queryByText(/更新后首次关闭/)).toBeNull();
    });

    it.each([
      ['open_tray_settings', '系统托盘'],
      ['open_settings', '常规'],
    ] as const)('restores an ordinarily minimized desktop window for %s', async (action, category) => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce(postUpdateConfig);
      render(<App />);
      await screen.findByText('Projects');

      fireEvent.click(screen.getByRole('button', { name: '最小化' }));
      expect(filerApi.windowControls.minimize).toHaveBeenCalledOnce();
      expect(filerApi.windowControls.hideToTray).not.toHaveBeenCalled();

      act(() => { listeners.trayAction.forEach((fn) => fn({ action })); });

      expect(filerApi.windowControls.showFromTray).toHaveBeenCalledOnce();
      const dialog = await screen.findByRole('dialog');
      expect(within(dialog).getByRole('tab', { name: category }).getAttribute('aria-selected')).toBe('true');
    });

    it('checks explicit recovery evidence after a tray cloud reconnect failure without starting consent', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce(postUpdateConfig);
      const managedId = 'cloud-managed-42';
      vi.mocked(filerApi.cloud.reconnect).mockRejectedValueOnce(new Error('读取目录失败：本机网关认证失败。'));
      vi.mocked(filerApi.cloud.googleDriveStatus).mockResolvedValueOnce({ status: 'NeedsSignIn' });
      render(<App />);
      await screen.findByText('Projects');

      act(() => {
        listeners.trayAction.forEach(fn => fn({ action: 'reconnect_volume', payload: { volumeId: managedId, category: 'cloud' } }));
      });
      await waitFor(() => expect(filerApi.cloud.googleDriveStatus).toHaveBeenCalledWith(managedId, false));
      expect(filerApi.cloud.signInAgain).not.toHaveBeenCalled();
    });

    it('opens the tray right-click menu from host event and supports quick actions, settings jump, and quitting', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce(postUpdateConfig);
      render(<App />);
      await screen.findByText('Projects');

      act(() => {
        listeners.trayContextMenuRequested.forEach((fn) => fn({ x: 640, y: 480 }));
      });

      const menu = await screen.findByRole('menu', { name: '系统托盘右键菜单' });
      expect(within(menu).getByRole('menuitem', { name: /隐藏到系统托盘/ })).toBeTruthy();
      expect(within(menu).getByRole('menuitem', { name: /新建标签页/ })).toBeTruthy();
      expect(within(menu).getByRole('menuitem', { name: /快速访问/ })).toBeTruthy();
      expect(within(menu).getByRole('menuitem', { name: /挂载与存储卷/ })).toBeTruthy();
      expect(within(menu).getByRole('menuitem', { name: /退出 Filer/ })).toBeTruthy();

      // Open tray settings directly from tray right-click menu
      fireEvent.click(within(menu).getByRole('menuitem', { name: /托盘与偏好设置/ }));
      const settingsDialog = await screen.findByRole('dialog');
      expect(within(settingsDialog).getByRole('tab', { name: '系统托盘' }).getAttribute('aria-selected')).toBe('true');

      // Close settings, re-open tray menu, and click Quit Filer
      fireEvent.click(within(settingsDialog).getByRole('button', { name: '关闭设置窗口' }));
      act(() => {
        listeners.trayContextMenuRequested.forEach((fn) => fn({ x: 640, y: 480 }));
      });
      const menuAgain = await screen.findByRole('menu', { name: '系统托盘右键菜单' });
      fireEvent.click(within(menuAgain).getByRole('menuitem', { name: /退出 Filer/ }));

      await waitFor(() => {
        expect(filerApi.windowControls.quit).toHaveBeenCalledTimes(1);
      });
    });

    it('re-arms the post-update close prompt from the System Tray settings page', async () => {
      vi.mocked(filerApi.config.get).mockResolvedValueOnce({
        ...postUpdateConfig,
        ui: {
          ...postUpdateConfig.ui,
          tray: {
            ...postUpdateConfig.ui.tray!,
            lastPromptedVersion: '1.0.1',
          },
        },
      });
      render(<App />);
      await screen.findByText('Projects');

      fireEvent.click(screen.getByRole('button', { name: '偏好设置与诊断' }));
      fireEvent.click(screen.getByRole('tab', { name: '系统托盘' }));
      fireEvent.click(screen.getByRole('button', { name: '重置提示' }));
      fireEvent.click(screen.getByRole('button', { name: '关闭设置窗口' }));

      // Now closing the window shows the post-update prompt again
      act(() => {
        listeners.windowCloseRequested.forEach((fn) => fn({ source: 'caption' }));
      });
      const promptDialog = await screen.findByRole('dialog');
      expect(within(promptDialog).getByText(/更新后首次关闭/)).toBeTruthy();
    });
  });

});
