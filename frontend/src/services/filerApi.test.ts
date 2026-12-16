import { afterEach, describe, expect, it, vi } from 'vitest';
import { BridgeRpcError, hostBridge } from '../bridge/hostBridge';
import {
  FilerApiService,
  extractDirectoryError,
  isAbortError,
  isDemoModeRequested,
} from './filerApi';
import { isPosixVolume } from '../utils/storagePath';
import type { StorageVolume } from '../types';

describe('filerApi error and helper utilities', () => {
  afterEach(() => {
    window.history.replaceState({}, '', '/');
    vi.restoreAllMocks();
  });

  it('requests the verified installer by version only and does not reveal packages in demo mode', async () => {
    vi.spyOn(hostBridge, 'isDesktopHost', 'get').mockReturnValue(true);
    const call = vi.spyOn(hostBridge, 'call').mockResolvedValue({ revealed: true });
    await expect(new FilerApiService('host').updates.reveal('1.3.0')).resolves.toEqual({ revealed: true });
    expect(call).toHaveBeenCalledWith('app.revealDownloadedUpdate', { version: '1.3.0' }, expect.any(Number));
    await expect(new FilerApiService('demo').updates.reveal('1.3.0')).rejects.toThrow('演示模式');
    expect(call).toHaveBeenCalledOnce();
  });

  it('keeps Explorer directory opens distinct from reveal and never sends a caller-supplied native path', async () => {
    const client = new FilerApiService('host');
    const address = { volumeId: 'vol-nfs-lab', path: '/docs', nativePath: 'ignored' };
    vi.spyOn(hostBridge, 'isDesktopHost', 'get').mockReturnValue(true);
    const call = vi.spyOn(hostBridge, 'call').mockResolvedValue({ opened: true });
    await expect(client.storage.openDirectoryInExplorer(address)).resolves.toEqual({ opened: true });
    expect(call).toHaveBeenCalledWith('storage.openDirectoryInExplorer', {
      volumeId: address.volumeId, path: address.path,
    });
    await expect(new FilerApiService('demo').storage.openDirectoryInExplorer(address)).rejects.toThrow('Windows');
    expect(call).toHaveBeenCalledOnce();
  });

  it('detects ?demo=1 and ?demo=true query parameters', () => {
    window.history.replaceState({}, '', '/');
    expect(isDemoModeRequested()).toBe(false);

    window.history.replaceState({}, '', '/?demo=1');
    expect(isDemoModeRequested()).toBe(true);

    window.history.replaceState({}, '', '/?demo=TRUE');
    expect(isDemoModeRequested()).toBe(true);

    window.history.replaceState({}, '', '/?demo=0');
    expect(isDemoModeRequested()).toBe(false);
  });

  it('recognizes AbortError across DOMException, BridgeRpcError(-32025/CANCELLED), and Error', () => {
    expect(isAbortError(new DOMException('Aborted', 'AbortError'))).toBe(true);
    expect(isAbortError(new BridgeRpcError({ code: -32025, message: 'Cancelled' }))).toBe(true);
    expect(
      isAbortError(
        new BridgeRpcError({
          code: -32000,
          message: 'Cancelled',
          data: { errorCode: 'CANCELLED', rpcCode: -32025, message: 'Cancelled', retryable: false },
        })
      )
    ).toBe(true);
    const err = new Error('aborted');
    err.name = 'AbortError';
    expect(isAbortError(err)).toBe(true);
    expect(isAbortError(new Error('other'))).toBe(false);
    expect(isAbortError(null)).toBe(false);
  });

  it('extracts structured DirectoryErrorState from BridgeRpcError, TypeError, timeout, and unknown errors', () => {
    const structured = extractDirectoryError(
      new BridgeRpcError({
        code: -32014,
        message: 'Denied',
        data: {
          errorCode: 'PERMISSION_DENIED',
          rpcCode: -32014,
          message: '无权访问该目录',
          retryable: false,
          details: 'EACCES',
        },
      })
    );
    expect(structured).toEqual({
      code: 'PERMISSION_DENIED',
      message: '无权访问该目录',
      retryable: false,
      details: 'EACCES',
    });

    // Fallback mapping by RPC error code when storageError payload is absent
    const fallbackRpc = extractDirectoryError(new BridgeRpcError({ code: -32023, message: 'Timeout' }));
    expect(fallbackRpc.code).toBe('NETWORK_TIMEOUT');
    expect(fallbackRpc.retryable).toBe(true);

    const netErr = extractDirectoryError(new TypeError('Failed to fetch'));
    expect(netErr.code).toBe('NETWORK_UNREACHABLE');
    expect(netErr.retryable).toBe(true);

    const bridgeUnavailable = extractDirectoryError(new Error('Desktop host bridge is unavailable'));
    expect(bridgeUnavailable.code).toBe('NETWORK_UNREACHABLE');
    expect(bridgeUnavailable.message).toContain('?demo=1');

    const timeoutErr = extractDirectoryError(new Error('RPC call timed out after 15000ms'));
    expect(timeoutErr.code).toBe('NETWORK_TIMEOUT');

    const unknownErr = extractDirectoryError('unexpected-string', '自定义兜底提示');
    expect(unknownErr).toEqual({
      code: 'UNKNOWN',
      message: '自定义兜底提示',
      retryable: true,
    });
  });
});

describe('FilerApiService (host mode)', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('delegates volume listing to hostBridge and syncs POSIX volume categories', async () => {
    const api = new FilerApiService('host');
    const mockVolumes: StorageVolume[] = [
      {
        id: 'nas-prod-share',
        name: 'Prod Share',
        subtitle: '10.0.0.5:/data',
        category: 'nfs',
        rootFolderId: 'nas-prod-share:/',
        rootPath: '/',
        mounted: true,
        readOnly: false,
        usedBytes: 100,
        totalBytes: 1000,
        fileSystem: 'NFSv3 (TCP)',
      },
    ];

    const listSpy = vi.spyOn(hostBridge.storage, 'listVolumes').mockResolvedValue(mockVolumes);
    const volumes = await api.storage.listVolumes();

    expect(listSpy).toHaveBeenCalledOnce();
    expect(volumes).toEqual(mockVolumes);
    expect(isPosixVolume('nas-prod-share')).toBe(true);
  });

  it('forwards search abort signal to hostBridge.storage.cancelSearch', async () => {
    const api = new FilerApiService('host');
    const cancelSpy = vi
      .spyOn(hostBridge.storage, 'cancelSearch')
      .mockResolvedValue({ cancelled: true, searchId: 'req-42' });

    vi.spyOn(hostBridge.storage, 'search').mockImplementation(
      (_req, signal) =>
        new Promise((_resolve, reject) => {
          signal?.addEventListener('abort', () => {
            reject(new DOMException('Search aborted', 'AbortError'));
          });
        })
    );

    const ac = new AbortController();
    const pending = api.storage.search({ query: 'report', searchId: 'req-42' }, ac.signal);
    ac.abort();

    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
    expect(cancelSpy).toHaveBeenCalledWith('req-42');
  });

  it('safely degrades diagnostics when desktop host is not connected', async () => {
    const api = new FilerApiService('host');
    vi.spyOn(hostBridge, 'isDesktopHost', 'get').mockReturnValue(false);

    const logInfo = await api.diagnostics.getLogInfo();
    expect(logInfo.loggingEnabled).toBe(false);

    const reported = await api.diagnostics.reportClientError({
      source: 'unit-test',
      message: 'test error',
    });
    expect(reported).toEqual({ logged: false });

    await expect(api.diagnostics.openLogDirectory()).rejects.toThrow(/Windows/);
  });
});

describe('FilerApiService (demo mode)', () => {
  afterEach(() => {
    window.localStorage.clear();
  });

  it('supports directory listing, createDirectory, conflict strategies, delete, and trash restore', async () => {
    const api = new FilerApiService('demo');
    const volumes = await api.storage.listVolumes();
    expect(volumes.length).toBeGreaterThan(0);

    const localVol = volumes.find((v) => v.category === 'local')!;
    const created = await api.storage.createDirectory({
      volumeId: localVol.id,
      path: '/UnitTestFolder',
    });
    expect(created.name).toBe('UnitTestFolder');
    expect(created.kind).toBe('folder');

    // Duplicate createDirectory throws ALREADY_EXISTS
    await expect(
      api.storage.createDirectory({ volumeId: localVol.id, path: '/UnitTestFolder' })
    ).rejects.toMatchObject({
      storageError: { errorCode: 'ALREADY_EXISTS' },
    });

    // Rename via move
    const renamed = await api.storage.move(
      { volumeId: localVol.id, path: '/UnitTestFolder' },
      { volumeId: localVol.id, path: '/UnitTestRenamed' }
    );
    expect(renamed.name).toBe('UnitTestRenamed');

    // Soft-delete to demo trash & restore
    await api.storage.delete(
      { volumeId: localVol.id, path: '/UnitTestRenamed' },
      { useRecycleBin: true }
    );
    const trashItems = api.storage.listDemoTrash();
    expect(trashItems.some((n) => n.name === 'UnitTestRenamed')).toBe(true);

    api.storage.restoreDemoTrash([{ volumeId: localVol.id, path: '/UnitTestRenamed' }]);
    const restored = await api.storage.getNode({
      volumeId: localVol.id,
      path: '/UnitTestRenamed',
    });
    expect(restored.name).toBe('UnitTestRenamed');
  });

  it('creates blank files without replacing duplicates and filters demo dotfiles consistently', async () => {
    const api = new FilerApiService('demo');
    const volumeId = (await api.storage.listVolumes('local'))[0].id;
    const root = { volumeId, path: '/' };
    const dest = { volumeId, path: '/.demo-file.txt' };
    const file = await api.storage.createFile(dest, { overwrite: false });
    expect(file.sizeBytes).toBe(0);
    expect(file.kind).not.toBe('folder');
    await expect(api.storage.createFile(dest)).rejects.toMatchObject({
      storageError: { errorCode: 'ALREADY_EXISTS' },
    });
    for (const includeHidden of [false, true]) {
      const listing = await api.storage.listDirectory(root, { includeHidden });
      const search = await api.storage.search({ ...root, query: 'demo-file', includeHidden });
      expect(listing.entries.some((node) => node.id === file.id)).toBe(includeHidden);
      expect(search.entries.some((node) => node.id === file.id)).toBe(includeHidden);
    }
  });

  it('emits volume and transfer events and persists demo UI config', async () => {
    const api = new FilerApiService('demo');
    const volumeEvents: Array<{ volumeId: string; action: string }> = [];
    const transferEvents: string[] = [];

    const unsubVol = api.events.onVolumesChanged((evt) => volumeEvents.push(evt));
    const unsubTx = api.events.onTransferUpdated((task) => transferEvents.push(task.id));

    const mounted = await api.nfs.mount({
      displayName: 'Test NAS',
      config: {
        host: '192.168.1.50',
        port: 2049,
        exportPath: '/srv/test',
        protocol: 'NFSv3 (TCP)',
        uid: 1000,
        gid: 1000,
        privilegedSourcePort: false,
        directoryCache: true,
        readOnly: false,
        authMode: 'AUTH_SYS',
      },
    });
    expect(mounted.category).toBe('nfs');
    expect(volumeEvents.some((e) => e.volumeId === mounted.id && e.action === 'registered')).toBe(true);

    const localVol = (await api.storage.listVolumes('local'))[0];
    const listing = await api.storage.listDirectory({ volumeId: localVol.id, path: '/' });
    const firstEntry = listing.entries[0];

    const task = await api.transfer.enqueue({
      source: { volumeId: localVol.id, path: firstEntry.path! },
      destination: { volumeId: mounted.id, path: `/${firstEntry.name}` },
      operation: 'copy',
      conflictResolution: 'keepBoth',
    });
    expect(task.status).toBe('completed');
    expect(transferEvents).toContain(task.id);

    const cleared = await api.transfer.clearCompleted();
    expect(cleared.cleared).toBe(1);

    const updatedUi = await api.config.updateUi({ darkMode: true, viewMode: 'icons' });
    expect(updatedUi.darkMode).toBe(true);
    expect(updatedUi.viewMode).toBe('icons');

    const reloadedConfig = await api.config.get();
    expect(reloadedConfig.ui.darkMode).toBe(true);
    expect(reloadedConfig.ui.viewMode).toBe('icons');
    expect(reloadedConfig.ui.appearanceTheme).toBe('dark');
    await api.config.updateUi({ appearanceTheme: 'glass', uiDensity: 'compact' });
    expect((await api.config.get()).ui).toMatchObject({
      appearanceTheme: 'glass', uiDensity: 'compact', darkMode: false,
    });

    unsubVol();
    unsubTx();
  });
});
