import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type {
  AppConfigSnapshot,
  DirectoryListing,
  FileNode,
  NfsConnectionStateChangedEvent,
  StorageAddress,
  StorageVolume,
  TransferTask,
} from './types';
import { BridgeRpcError } from './bridge/hostBridge';

const {
  listeners,
  mockLocalVolume,
  mockNfsVolume,
  rootEntries,
  projectsEntries,
  defaultConfig,
  listDirectoryMock,
  createDirectoryMock,
} = vi.hoisted(() => {
  const hoistedListeners = {
    volumesChanged: new Set<(evt: { volumeId: string; action: 'registered' | 'updated' | 'unregistered' }) => void>(),
    directoryChanged: new Set<(evt: unknown) => void>(),
    transferUpdated: new Set<(task: TransferTask) => void>(),
    nfsStateChanged: new Set<(evt: NfsConnectionStateChangedEvent) => void>(),
    windowStateChanged: new Set<(state: unknown) => void>(),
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
      restoreTabsOnStartup: true,
      rememberWindowBounds: true,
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
      },
      windowControls: {
        getState: vi.fn().mockResolvedValue({ isMaximized: false, isMinimized: false, isFocused: true }),
        minimize: vi.fn().mockResolvedValue({ isMaximized: false, isMinimized: true, isFocused: false }),
        toggleMaximize: vi.fn().mockResolvedValue({ isMaximized: true, isMinimized: false, isFocused: true }),
        close: vi.fn().mockResolvedValue({ closing: true }),
        startDrag: vi.fn().mockResolvedValue({ dragging: false }),
      },
      storage: {
        listVolumes: vi.fn().mockResolvedValue([mockLocalVolume, mockNfsVolume]),
        refreshLocalVolumes: vi.fn().mockResolvedValue([mockLocalVolume]),
        listSystemFolders: vi.fn().mockResolvedValue([]),
        getVolume: vi.fn().mockResolvedValue(mockLocalVolume),
        listDirectory: (addr: StorageAddress) => listDirectoryMock(addr),
        getNode: vi.fn().mockResolvedValue(rootEntries[0]),
        createDirectory: (...args: unknown[]) => createDirectoryMock(...args),
        createFile: vi.fn(),
        move: vi.fn(),
        copy: vi.fn(),
        delete: vi.fn().mockResolvedValue({ deleted: true }),
        search: vi.fn().mockResolvedValue({ searchId: 's1', query: '', matches: [], truncated: false }),
        cancelSearch: vi.fn().mockResolvedValue({ cancelled: true, searchId: 's1' }),
        getRecycleBinInfo: vi.fn().mockResolvedValue({ supported: true, itemCount: 0, totalBytes: 0 }),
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
        revealInExplorer: vi.fn().mockResolvedValue({ revealed: true, nativePath: 'C:\\readme.md' }),
        resolveNativePath: vi.fn().mockResolvedValue({ nativePath: 'C:\\' }),
      },
      nfs: {
        discoverExports: vi.fn().mockResolvedValue({ host: '10.0.0.8', protocol: 'NFSv3 (TCP)', exports: [] }),
        mount: vi.fn().mockResolvedValue(mockNfsVolume),
        unmount: vi.fn().mockResolvedValue({ unmounted: true, volumeId: 'vol-nfs-lab' }),
        getVolumeStat: vi.fn(),
        setPosixMode: vi.fn(),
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
        mountDemo: vi.fn(),
        unmountDemo: vi.fn(),
      },
      transfer: {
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
        saveNfsMount: vi.fn().mockResolvedValue([]),
        removeNfsMount: vi.fn().mockResolvedValue({ removed: true, volumeId: 'vol-nfs-lab' }),
        setFavorites: vi.fn().mockResolvedValue([]),
        setRecents: vi.fn().mockResolvedValue([]),
        updateSession: vi.fn().mockResolvedValue(defaultConfig.session),
        updateWindowBounds: vi.fn().mockResolvedValue(null),
        resolvePaths: vi.fn().mockResolvedValue({ valid: [], invalid: [] }),
        setCredential: vi.fn(),
        hasCredential: vi.fn().mockResolvedValue({ key: '', exists: false }),
        deleteCredential: vi.fn().mockResolvedValue({ key: '', deleted: false }),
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

  it('hides unimplemented cloud storage and drive-letter placeholders in v1.0 UI', async () => {
    render(<App />);

    await waitFor(() => {
      expect(screen.getByText('Lab NFS')).toBeTruthy();
    });

    // Cloud storage section is hidden when no cloud volumes exist
    expect(screen.queryByText('云盘存储')).toBeNull();

    // Bottom sidebar mount button is scoped to NFS
    const mountButton = screen.getByRole('button', { name: '挂载 NFS 共享盘' });
    fireEvent.click(mountButton);

    await waitFor(() => {
      expect(screen.getByText('挂载 NFS')).toBeTruthy();
    });

    // Unimplemented cloud tab and drive-letter dropdown are absent in v1.0
    expect(screen.queryByText('云盘 / 对象存储')).toBeNull();
    expect(screen.queryByText('映射盘符')).toBeNull();
    expect(screen.queryByText('W:\\ (规划中)')).toBeNull();
    expect(screen.queryByText('NfsSharp')).toBeNull();
    expect(screen.queryByText(/查看对应 NfsSharp C# 调用代码/)).toBeNull();

    // Pressing Escape closes the modal
    fireEvent.keyDown(window, { key: 'Escape' });
    await waitFor(() => {
      expect(screen.queryByText('挂载 NFS')).toBeNull();
    });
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
});
