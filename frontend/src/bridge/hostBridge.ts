import {
  AppConfigSnapshot,
  ClientErrorReport,
  CloudGatewayStatus,
  CloudMountRequest,
  CloudPresetsResponse,
  CloudTestConnectionRequest,
  CloudTestConnectionResult,
  CloudWebLoginRequest,
  CloudWebLoginResult,
  ConflictResolution,
  CreateDirectoryOptions,
  CreateFileOptions,
  CredentialSummary,
  DeleteOptions,
  DirectoryChangedEvent,
  DirectoryListing,
  DirectoryWatchResult,
  FileNode,
  FilePreview,
  FileThumbnail,
  ListDirectoryOptions,
  LogDiagnosticsInfo,
  NfsConnectionStateChangedEvent,
  NfsDiscoverExportsRequest,
  NfsDiscoverExportsResult,
  NfsMountRequest,
  NfsResolvedSymlink,
  NfsAcl,
  NfsSetPosixModeRequest,
  NfsVolumeStat,
  PersistedPathEntry,
  RecycleBinInfo,
  RecycleBinItem,
  ResolvePersistedPathsResult,
  SavedCloudMount,
  SavedNfsMount,
  SessionState,
  StorageAddress,
  StorageCategory,
  StorageErrorPayload,
  StorageSearchRequest,
  StorageSearchResult,
  StorageVolume,
  SystemFolder,
  TransferEnqueueRequest,
  TransferTask,
  TrayActionEvent,
  TrayContextMenuRequestedEvent,
  TrayMenuSnapshot,
  TrayPreferences,
  UiPreferences,
  UiPreferencesPatch,
  UpdateCheckResult,
  UpdateDownloadResult,
  UpdateInstallResult,
  UpdatePreferences,
  UpdatePreferencesPatch,
  UpdateStatusSnapshot,
  WindowBounds,
  WindowCloseRequestedEvent,
} from '../types';

export type {
  DirectoryChangedEvent,
  NfsConnectionStateChangedEvent,
  TrayActionEvent,
  TrayContextMenuRequestedEvent,
  WindowCloseRequestedEvent,
};

export interface StorageVolumesChangedEvent {
  volumeId: string;
  action: 'registered' | 'updated' | 'unregistered';
}

export interface HostBootstrapConfig {
  transport: 'webview2' | 'loopback';
  backgroundUpdateTrial?: boolean;
  platform: string;
  mode: 'development' | 'production';
  loopbackBaseUrl: string;
  wsUrl: string;
  token: string;
}

export interface WindowStateSnapshot {
  isMaximized: boolean;
  isMinimized: boolean;
  isFocused: boolean;
}

export interface PingResult {
  pong: boolean;
  serverTimeUtc: string;
  runtime: string;
  hostPlatform: string;
  nfsClientVersion: string;
  bridgeVersion: string;
  capabilities: string[];
}

export interface RpcErrorPayload {
  code: number;
  message: string;
  data?: unknown;
}

interface RpcResponseEnvelope<T = unknown> {
  jsonrpc: '2.0';
  id?: string | number | null;
  result?: T;
  error?: RpcErrorPayload;
}

interface RpcEventEnvelope<T = unknown> {
  jsonrpc: '2.0';
  event: string;
  payload: T;
  timestampUtc: string;
}

interface WebView2MessageEvent {
  data: unknown;
}

interface WebView2Bridge {
  postMessage: (message: unknown) => void;
  addEventListener: (type: 'message', listener: (event: WebView2MessageEvent) => void) => void;
  removeEventListener: (type: 'message', listener: (event: WebView2MessageEvent) => void) => void;
}

declare global {
  interface Window {
    __FILER_HOST__?: HostBootstrapConfig;
    chrome?: {
      webview?: WebView2Bridge;
    };
  }
}

export function isStorageErrorPayload(value: unknown): value is StorageErrorPayload {
  if (!value || typeof value !== 'object') {
    return false;
  }

  const candidate = value as Record<string, unknown>;
  return (
    typeof candidate.errorCode === 'string' &&
    typeof candidate.rpcCode === 'number' &&
    typeof candidate.message === 'string' &&
    typeof candidate.retryable === 'boolean'
  );
}

export class BridgeRpcError extends Error {
  readonly code: number;
  readonly data?: unknown;
  readonly storageError?: StorageErrorPayload;

  constructor(payload: RpcErrorPayload) {
    super(payload.message);
    this.name = 'BridgeRpcError';
    this.code = payload.code;
    this.data = payload.data;
    if (isStorageErrorPayload(payload.data)) {
      this.storageError = payload.data;
    }
  }
}

type EventHandler<T = unknown> = (payload: T) => void;

interface PendingRequest {
  resolve: (value: unknown) => void;
  reject: (reason?: unknown) => void;
  timer?: number;
}

const DEFAULT_RPC_TIMEOUT_MS = 15_000;
const LONG_RUNNING_RPC_TIMEOUT_MS = 0; // Disable premature timeout for large local copy/move/delete/recycle-bin operations.

export class HostBridgeClient {
  private nextRequestId = 1;
  private readonly pending = new Map<string, PendingRequest>();
  private readonly listeners = new Map<string, Set<EventHandler>>();
  private webViewAttached = false;
  private socket: WebSocket | null = null;
  private readonly boundWebViewListener = (event: WebView2MessageEvent) => {
    this.handleIncomingMessage(event.data);
  };

  get config(): HostBootstrapConfig | undefined {
    return typeof window !== 'undefined' ? window.__FILER_HOST__ : undefined;
  }

  get isDesktopHost(): boolean {
    if (typeof window === 'undefined') return false;
    return Boolean(window.chrome?.webview || window.__FILER_HOST__);
  }

  private get webView(): WebView2Bridge | undefined {
    return typeof window !== 'undefined' ? window.chrome?.webview : undefined;
  }

  private ensureTransportInitialized(): void {
    const wv = this.webView;
    if (wv && !this.webViewAttached) {
      wv.addEventListener('message', this.boundWebViewListener);
      this.webViewAttached = true;
      return;
    }

    const cfg = this.config;
    if (!wv && cfg?.wsUrl && !this.socket && typeof WebSocket !== 'undefined') {
      const wsUrl = `${cfg.wsUrl}?token=${encodeURIComponent(cfg.token)}`;
      const ws = new WebSocket(wsUrl);
      ws.onmessage = (evt) => this.handleIncomingMessage(evt.data);
      ws.onclose = () => {
        if (this.socket === ws) {
          this.socket = null;
        }
      };
      this.socket = ws;
    }
  }

  private handleIncomingMessage(raw: unknown): void {
    let parsed: unknown = raw;
    if (typeof raw === 'string') {
      try {
        parsed = JSON.parse(raw);
      } catch {
        return;
      }
    }

    if (!parsed || typeof parsed !== 'object') {
      return;
    }

    const envelope = parsed as Partial<RpcResponseEnvelope & RpcEventEnvelope>;

    if (typeof envelope.event === 'string') {
      const handlers = this.listeners.get(envelope.event);
      if (handlers) {
        handlers.forEach((handler) => {
          try {
            handler(envelope.payload);
          } catch {
            // Isolate listener errors so other subscribers still receive events.
          }
        });
      }
      return;
    }

    if (envelope.id !== undefined && envelope.id !== null) {
      const key = String(envelope.id);
      const pending = this.pending.get(key);
      if (!pending) {
        return;
      }

      this.pending.delete(key);
      if (pending.timer !== undefined) {
        window.clearTimeout(pending.timer);
      }

      if (envelope.error) {
        pending.reject(new BridgeRpcError(envelope.error));
      } else {
        pending.resolve(envelope.result);
      }
    }
  }

  async call<TResult = unknown>(
    method: string,
    params?: unknown,
    timeoutMs: number = DEFAULT_RPC_TIMEOUT_MS,
    signal?: AbortSignal
  ): Promise<TResult> {
    this.ensureTransportInitialized();

    if (signal?.aborted) {
      throw new DOMException(`RPC call '${method}' was aborted.`, 'AbortError');
    }

    const id = `rpc-${this.nextRequestId++}`;
    const requestPayload = {
      jsonrpc: '2.0' as const,
      id,
      method,
      ...(params !== undefined ? { params } : {}),
    };

    const wv = this.webView;
    if (wv) {
      return new Promise<TResult>((resolve, reject) => {
        const onAbort = () => {
          const entry = this.pending.get(id);
          if (!entry) return;
          this.pending.delete(id);
          if (entry.timer !== undefined) {
            window.clearTimeout(entry.timer);
          }
          reject(new DOMException(`RPC call '${method}' was aborted.`, 'AbortError'));
        };

        const cleanupAbort = () => {
          signal?.removeEventListener('abort', onAbort);
        };

        const timer =
          Number.isFinite(timeoutMs) && timeoutMs > 0
            ? window.setTimeout(() => {
                this.pending.delete(id);
                cleanupAbort();
                reject(new Error(`RPC call '${method}' timed out after ${timeoutMs}ms.`));
              }, timeoutMs)
            : undefined;

        if (signal) {
          signal.addEventListener('abort', onAbort, { once: true });
        }

        this.pending.set(id, {
          resolve: (value: unknown) => {
            cleanupAbort();
            resolve(value as TResult);
          },
          reject: (reason?: unknown) => {
            cleanupAbort();
            reject(reason);
          },
          timer,
        });

        wv.postMessage(requestPayload);
      });
    }

    const cfg = this.config;
    if (cfg?.loopbackBaseUrl) {
      const response = await fetch(`${cfg.loopbackBaseUrl}/rpc`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'X-Filer-Token': cfg.token,
        },
        body: JSON.stringify(requestPayload),
        signal,
      });

      const envelope = (await response.json()) as RpcResponseEnvelope<TResult>;
      if (envelope.error) {
        throw new BridgeRpcError(envelope.error);
      }

      return envelope.result as TResult;
    }

    throw new Error(`Desktop host bridge is unavailable for RPC method '${method}'.`);
  }

  onEvent<TPayload = unknown>(eventName: string, handler: EventHandler<TPayload>): () => void {
    this.ensureTransportInitialized();

    let set = this.listeners.get(eventName);
    if (!set) {
      set = new Set<EventHandler>();
      this.listeners.set(eventName, set);
    }

    const wrapped = handler as EventHandler;
    set.add(wrapped);

    return () => {
      set?.delete(wrapped);
      if (set && set.size === 0) {
        this.listeners.delete(eventName);
      }
    };
  }

  ping(): Promise<PingResult> {
    return this.call<PingResult>('system.ping');
  }

  echoEvent<T = unknown>(payload?: T): Promise<{ published: boolean; event: string }> {
    return this.call<{ published: boolean; event: string }>('system.echoEvent', payload);
  }

  getStreamUrl(streamId: string): string | null {
    const cfg = this.config;
    if (!cfg?.loopbackBaseUrl || !cfg.token) {
      return null;
    }

    return `${cfg.loopbackBaseUrl}/stream/${encodeURIComponent(streamId)}?token=${encodeURIComponent(cfg.token)}`;
  }

  readonly windowControls = {
    setModalBackdrop: (visible: boolean): Promise<{ applied: boolean }> =>
      this.call('window.setModalBackdrop', { visible }),
    getState: (): Promise<WindowStateSnapshot> =>
      this.call<WindowStateSnapshot>('window.getState'),
    minimize: (): Promise<WindowStateSnapshot> =>
      this.call<WindowStateSnapshot>('window.minimize'),
    toggleMaximize: (): Promise<WindowStateSnapshot> =>
      this.call<WindowStateSnapshot>('window.toggleMaximize'),
    close: (): Promise<{ closing: boolean }> =>
      this.call<{ closing: boolean }>('window.close'),
    hideToTray: (): Promise<{ hidden: boolean }> =>
      this.call<{ hidden: boolean }>('window.hideToTray'),
    showFromTray: (): Promise<WindowStateSnapshot> =>
      this.call<WindowStateSnapshot>('window.showFromTray'),
    quit: (): Promise<{ closing: boolean }> =>
      this.call<{ closing: boolean }>('window.quit'),
    startDrag: (): Promise<{ dragging: boolean }> =>
      this.call<{ dragging: boolean }>('window.startDrag'),
  };

  readonly tray = {
    syncConfig: (preferences: TrayPreferences): Promise<{ synced: boolean }> =>
      this.call<{ synced: boolean }>('tray.syncConfig', preferences),
    syncMenu: (snapshot: TrayMenuSnapshot): Promise<{ synced: boolean }> =>
      this.call<{ synced: boolean }>('tray.syncMenu', snapshot),
    showBalloon: (payload: {
      title: string;
      message: string;
      tone?: 'info' | 'success' | 'warning';
    }): Promise<{ shown: boolean }> =>
      this.call<{ shown: boolean }>('tray.showBalloon', payload),
    setAutoStart: (enabled: boolean): Promise<{ enabled: boolean }> =>
      this.call<{ enabled: boolean }>('tray.setAutoStart', { enabled }),
  };

  private async callPreview<T>(
    method: 'storage.getPreview' | 'storage.getThumbnail',
    address: StorageAddress,
    signal: AbortSignal,
    maxTextBytes?: number
  ): Promise<T> {
    signal.throwIfAborted();
    const requestId = crypto.randomUUID();
    const cancel = () => {
      void this.call('storage.cancelPreview', { requestId }).catch(() => {});
    };
    signal.addEventListener('abort', cancel, { once: true });
    try {
      // Keep the reply listener: if cancellation races with stream registration
      // the preview owner still needs the returned id in order to release it.
      return await this.call<T>(method, { ...address, requestId, maxTextBytes, inline: true });
    } finally {
      signal.removeEventListener('abort', cancel);
    }
  }

  readonly storage = {
    listVolumes: (category?: StorageCategory): Promise<StorageVolume[]> =>
      this.call<StorageVolume[]>('storage.listVolumes', category ? { category } : undefined),
    refreshLocalVolumes: (): Promise<StorageVolume[]> =>
      this.call<StorageVolume[]>('storage.refreshLocalVolumes'),
    listSystemFolders: (): Promise<SystemFolder[]> =>
      this.call<SystemFolder[]>('storage.listSystemFolders'),
    getVolume: (volumeId: string): Promise<StorageVolume> =>
      this.call<StorageVolume>('storage.getVolume', { volumeId }),
    listDirectory: (
      address: StorageAddress,
      options?: ListDirectoryOptions
    ): Promise<DirectoryListing> =>
      this.call<DirectoryListing>('storage.listDirectory', {
        volumeId: address.volumeId,
        path: address.path,
        ...options,
      }),
    getNode: (address: StorageAddress): Promise<FileNode> =>
      this.call<FileNode>('storage.getNode', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    createDirectory: (
      address: StorageAddress,
      options?: CreateDirectoryOptions
    ): Promise<FileNode> =>
      this.call<FileNode>('storage.createDirectory', {
        volumeId: address.volumeId,
        path: address.path,
        ...options,
      }),
    createFile: (
      address: StorageAddress,
      options?: CreateFileOptions
    ): Promise<FileNode> =>
      this.call<FileNode>('storage.createFile', {
        volumeId: address.volumeId,
        path: address.path,
        ...options,
      }),
    move: (
      source: StorageAddress,
      destination: StorageAddress,
      conflictResolution: ConflictResolution = 'fail'
    ): Promise<FileNode> =>
      this.call<FileNode>(
        'storage.move',
        {
          source,
          destination,
          conflictResolution,
        },
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    copy: (
      source: StorageAddress,
      destination: StorageAddress,
      conflictResolution: ConflictResolution = 'fail'
    ): Promise<FileNode> =>
      this.call<FileNode>(
        'storage.copy',
        {
          source,
          destination,
          conflictResolution,
        },
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    delete: (
      address: StorageAddress,
      options?: DeleteOptions
    ): Promise<{ deleted: boolean }> =>
      this.call<{ deleted: boolean }>(
        'storage.delete',
        {
          volumeId: address.volumeId,
          path: address.path,
          ...options,
        },
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    listRecycleBinItems: (): Promise<RecycleBinItem[]> =>
      this.call<RecycleBinItem[]>('shell.listRecycleBinItems', undefined, LONG_RUNNING_RPC_TIMEOUT_MS),
    restoreRecycleBinItems: (ids: string[]): Promise<{ count: number }> =>
      this.call('shell.restoreRecycleBinItems', { ids, confirmed: true }, LONG_RUNNING_RPC_TIMEOUT_MS),
    deleteRecycleBinItems: (ids: string[]): Promise<{ count: number }> =>
      this.call('shell.deleteRecycleBinItems', { ids, confirmed: true }, LONG_RUNNING_RPC_TIMEOUT_MS),
    getRecycleBinInfo: (): Promise<RecycleBinInfo> =>
      this.call<RecycleBinInfo>('storage.getRecycleBinInfo'),
    openRecycleBin: (): Promise<{ opened: boolean }> =>
      this.call<{ opened: boolean }>('storage.openRecycleBin'),
    emptyRecycleBin: (): Promise<{ emptied: boolean }> =>
      this.call<{ emptied: boolean }>(
        'storage.emptyRecycleBin',
        undefined,
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    watchDirectory: (
      address: StorageAddress,
      watchKey?: string
    ): Promise<DirectoryWatchResult> =>
      this.call<DirectoryWatchResult>('storage.watchDirectory', {
        volumeId: address.volumeId,
        path: address.path,
        ...(watchKey ? { watchKey } : {}),
      }),
    unwatchDirectory: (
      watchKey?: string
    ): Promise<{ unwatched: boolean; watchKey: string }> =>
      this.call<{ unwatched: boolean; watchKey: string }>(
        'storage.unwatchDirectory',
        watchKey ? { watchKey } : undefined
      ),
    getPreview: (
      address: StorageAddress,
      maxTextBytes?: number,
      signal?: AbortSignal
    ): Promise<FilePreview> =>
      signal
        ? this.callPreview<FilePreview>('storage.getPreview', address, signal, maxTextBytes)
        : this.call<FilePreview>('storage.getPreview', {
            volumeId: address.volumeId,
            path: address.path,
            ...(maxTextBytes !== undefined ? { maxTextBytes } : {}),
          }),
    getThumbnail: (address: StorageAddress, signal: AbortSignal): Promise<FileThumbnail | null> =>
      this.callPreview('storage.getThumbnail', address, signal),
    releasePreview: (streamId: string): Promise<{ released: boolean }> =>
      this.call<{ released: boolean }>('storage.releasePreview', { streamId }),
    openWithDefaultApp: (
      address: StorageAddress
    ): Promise<{ opened: boolean; nativePath: string }> =>
      this.call<{ opened: boolean; nativePath: string }>('storage.openWithDefaultApp', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    openDirectoryInExplorer: (address: StorageAddress): Promise<{ opened: boolean }> =>
      this.call<{ opened: boolean }>('storage.openDirectoryInExplorer', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    revealInExplorer: (
      address: StorageAddress
    ): Promise<{ revealed: boolean; nativePath: string }> =>
      this.call<{ revealed: boolean; nativePath: string }>('storage.revealInExplorer', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    resolveNativePath: (
      address: StorageAddress
    ): Promise<{ nativePath: string }> =>
      this.call<{ nativePath: string }>('storage.resolveNativePath', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    search: (
      request: StorageSearchRequest,
      signal?: AbortSignal
    ): Promise<StorageSearchResult> =>
      this.call<StorageSearchResult>(
        'storage.search',
        request,
        LONG_RUNNING_RPC_TIMEOUT_MS,
        signal
      ),
    cancelSearch: (
      searchId: string
    ): Promise<{ cancelled: boolean; searchId: string }> =>
      this.call<{ cancelled: boolean; searchId: string }>('storage.cancelSearch', {
        searchId,
      }),
  };

  readonly nfs = {
    discoverExports: (
      request: NfsDiscoverExportsRequest
    ): Promise<NfsDiscoverExportsResult> =>
      this.call<NfsDiscoverExportsResult>(
        'nfs.discoverExports',
        request,
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    mount: (request: NfsMountRequest): Promise<StorageVolume> =>
      this.call<StorageVolume>('nfs.mount', request, LONG_RUNNING_RPC_TIMEOUT_MS),
    unmount: (
      volumeId: string
    ): Promise<{ unmounted: boolean; volumeId: string }> =>
      this.call<{ unmounted: boolean; volumeId: string }>(
        'nfs.unmount',
        { volumeId },
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    setDrive: (volumeId: string, driveLetter: string, map: boolean, allowWrite = false): Promise<StorageVolume> =>
      this.call<StorageVolume>(map ? 'nfs.mapDrive' : 'nfs.unmapDrive', { volumeId, driveLetter, allowWrite: map && allowWrite }, LONG_RUNNING_RPC_TIMEOUT_MS),
    getVolumeStat: (volumeId: string): Promise<NfsVolumeStat> =>
      this.call<NfsVolumeStat>('nfs.getVolumeStat', { volumeId }),
    getAcl: (address: StorageAddress): Promise<NfsAcl> =>
      this.call<NfsAcl>('nfs.getAcl', address),
    setPosixMode: (request: NfsSetPosixModeRequest): Promise<FileNode> =>
      this.call<FileNode>('nfs.setPosixMode', request),
    resolveSymlink: (address: StorageAddress): Promise<NfsResolvedSymlink> =>
      this.call<NfsResolvedSymlink>('nfs.resolveSymlink', {
        volumeId: address.volumeId,
        path: address.path,
      }),
    reconnect: (volumeId: string): Promise<StorageVolume> =>
      this.call<StorageVolume>('nfs.reconnect', { volumeId }, LONG_RUNNING_RPC_TIMEOUT_MS),
    checkHealth: (volumeId?: string): Promise<StorageVolume[]> =>
      this.call<StorageVolume[]>(
        'nfs.checkHealth',
        volumeId ? { volumeId } : undefined
      ),
  };

  readonly cloud = {
    getPresets: (): Promise<CloudPresetsResponse> =>
      this.call<CloudPresetsResponse>('cloud.getPresets'),
    startWebLogin: (request: CloudWebLoginRequest): Promise<CloudWebLoginResult> =>
      this.call<CloudWebLoginResult>('cloud.webLogin.start', request, 5 * 60 * 1000),
    signInAndMount: (presetId: string): Promise<{ volume?: StorageVolume | null }> =>
      this.call('cloud.signInAndMount', { presetId }, LONG_RUNNING_RPC_TIMEOUT_MS),
    googleDriveStatus: (volumeId: string, probe: boolean): Promise<{ status?: 'NeedsSignIn' | 'Retry' | 'Connected' | null }> =>
      this.call('cloud.googleDriveStatus', { volumeId, probe }),
    signInAgain: (volumeId: string): Promise<{ updated: boolean }> =>
      this.call('cloud.signInAgain', { volumeId }, LONG_RUNNING_RPC_TIMEOUT_MS),
    testConnection: (request: CloudTestConnectionRequest): Promise<CloudTestConnectionResult> =>
      this.call<CloudTestConnectionResult>(
        'cloud.testConnection',
        request,
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    mount: (request: CloudMountRequest): Promise<StorageVolume> =>
      this.call<StorageVolume>('cloud.mount', request, LONG_RUNNING_RPC_TIMEOUT_MS),
    unmount: (
      volumeId: string,
      removeSaved: boolean = false
    ): Promise<{ unmounted: boolean; volumeId: string }> =>
      this.call<{ unmounted: boolean; volumeId: string }>(
        'cloud.unmount',
        { volumeId, removeSaved },
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    reconnect: (volumeId: string): Promise<StorageVolume> =>
      this.call<StorageVolume>('cloud.reconnect', { volumeId }, LONG_RUNNING_RPC_TIMEOUT_MS),
    refreshQuota: (volumeId: string): Promise<StorageVolume> =>
      this.call<StorageVolume>('cloud.refreshQuota', { volumeId }),
    gateway: {
      getStatus: (): Promise<CloudGatewayStatus> =>
        this.call<CloudGatewayStatus>('cloud.gateway.status'),
      install: (): Promise<CloudGatewayStatus> =>
        this.call<CloudGatewayStatus>('cloud.gateway.install', undefined, 10 * 60 * 1000),
      start: (): Promise<CloudGatewayStatus> =>
        this.call<CloudGatewayStatus>('cloud.gateway.start', undefined, LONG_RUNNING_RPC_TIMEOUT_MS),
      stop: (): Promise<CloudGatewayStatus> =>
        this.call<CloudGatewayStatus>('cloud.gateway.stop', undefined, LONG_RUNNING_RPC_TIMEOUT_MS),
      ensureRunning: (autoInstall: boolean = true): Promise<CloudGatewayStatus> =>
        this.call<CloudGatewayStatus>(
          'cloud.gateway.ensureRunning',
          { autoInstall },
          10 * 60 * 1000
        ),
    },
  };

  readonly diagnostics = {
    getLogInfo: (): Promise<LogDiagnosticsInfo> =>
      this.call<LogDiagnosticsInfo>('diagnostics.getLogInfo'),
    openLogDirectory: (): Promise<{ opened: boolean; logDirectory: string }> =>
      this.call<{ opened: boolean; logDirectory: string }>('diagnostics.openLogDirectory'),
    reportClientError: (report: ClientErrorReport): Promise<{ logged: boolean }> =>
      this.call<{ logged: boolean }>('diagnostics.reportClientError', report),
  };

  readonly transfer = {
    beginSubmission: (): Promise<{ submissionId: string }> =>
      this.call<{ submissionId: string }>('transfer.beginSubmission', undefined, LONG_RUNNING_RPC_TIMEOUT_MS),
    endSubmission: (submissionId: string): Promise<{ released: boolean }> =>
      this.call<{ released: boolean }>('transfer.endSubmission', { submissionId }),
    enqueue: (request: TransferEnqueueRequest): Promise<TransferTask> =>
      this.call<TransferTask>('transfer.enqueue', request),
    list: (): Promise<TransferTask[]> =>
      this.call<TransferTask[]>('transfer.list'),
    get: (taskId: string): Promise<TransferTask> =>
      this.call<TransferTask>('transfer.get', { taskId }),
    cancel: (taskId: string): Promise<TransferTask> =>
      this.call<TransferTask>('transfer.cancel', { taskId }),
    retry: (
      taskId: string,
      conflictResolution?: ConflictResolution
    ): Promise<TransferTask> =>
      this.call<TransferTask>('transfer.retry', {
        taskId,
        ...(conflictResolution ? { conflictResolution } : {}),
      }),
    clearCompleted: (
      includeFailedAndCancelled: boolean = false
    ): Promise<{ cleared: number }> =>
      this.call<{ cleared: number }>('transfer.clearCompleted', {
        includeFailedAndCancelled,
      }),
  };

  readonly appConfig = {
    get: (): Promise<AppConfigSnapshot> =>
      this.call<AppConfigSnapshot>('config.get'),
    updateUi: (patch: UiPreferencesPatch): Promise<UiPreferences> =>
      this.call<UiPreferences>('config.updateUi', patch),
    updateUpdates: (patch: UpdatePreferencesPatch): Promise<UpdatePreferences> =>
      this.call<UpdatePreferences>('config.updateUpdates', patch),
    saveNfsMount: (mount: SavedNfsMount): Promise<SavedNfsMount[]> =>
      this.call<SavedNfsMount[]>('config.saveNfsMount', mount),
    removeNfsMount: (
      volumeId: string
    ): Promise<{ removed: boolean; volumeId: string }> =>
      this.call<{ removed: boolean; volumeId: string }>('config.removeNfsMount', {
        volumeId,
      }),
    saveCloudMount: (mount: SavedCloudMount): Promise<SavedCloudMount[]> =>
      this.call<SavedCloudMount[]>('config.saveCloudMount', mount),
    removeCloudMount: (
      volumeId: string
    ): Promise<{ removed: boolean; volumeId: string }> =>
      this.call<{ removed: boolean; volumeId: string }>('config.removeCloudMount', {
        volumeId,
      }, LONG_RUNNING_RPC_TIMEOUT_MS),
    setFavorites: (entries: PersistedPathEntry[]): Promise<PersistedPathEntry[]> =>
      this.call<PersistedPathEntry[]>('config.setFavorites', { entries }),
    setRecents: (entries: PersistedPathEntry[]): Promise<PersistedPathEntry[]> =>
      this.call<PersistedPathEntry[]>('config.setRecents', { entries }),
    updateSession: (session: SessionState): Promise<SessionState> =>
      this.call<SessionState>('config.updateSession', session),
    updateWindowBounds: (bounds: WindowBounds | null): Promise<WindowBounds | null> =>
      this.call<WindowBounds | null>('config.updateWindowBounds', bounds),
    resolvePaths: (entries: PersistedPathEntry[]): Promise<ResolvePersistedPathsResult> =>
      this.call<ResolvePersistedPathsResult>('config.resolvePaths', { entries }),
    setCredential: (
      key: string,
      secret: string,
      label?: string
    ): Promise<CredentialSummary> =>
      this.call<CredentialSummary>('config.setCredential', {
        key,
        secret,
        ...(label ? { label } : {}),
      }),
    hasCredential: (key: string): Promise<{ key: string; exists: boolean }> =>
      this.call<{ key: string; exists: boolean }>('config.hasCredential', { key }),
    deleteCredential: (key: string): Promise<{ key: string; deleted: boolean }> =>
      this.call<{ key: string; deleted: boolean }>('config.deleteCredential', { key }),
  };

  readonly updates = {
    confirmStartup: (): Promise<UpdatePreferences> =>
      this.call<UpdatePreferences>('app.confirmUpdateStartup'),
    getStatus: (): Promise<UpdateStatusSnapshot> =>
      this.call<UpdateStatusSnapshot>('app.getUpdateStatus'),
    check: (options?: { includeSkipped?: boolean }): Promise<UpdateCheckResult> =>
      this.call<UpdateCheckResult>(
        'app.checkForUpdates',
        options ?? {},
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    download: (version?: string): Promise<UpdateDownloadResult> =>
      this.call<UpdateDownloadResult>(
        'app.downloadUpdate',
        version ? { version } : {},
        10 * 60 * 1000
      ),
    cancelDownload: (): Promise<{ cancelled: boolean }> =>
      this.call<{ cancelled: boolean }>('app.cancelUpdateDownload'),
    reveal: (version: string): Promise<{ revealed: boolean }> =>
      this.call<{ revealed: boolean }>('app.revealDownloadedUpdate', { version }, LONG_RUNNING_RPC_TIMEOUT_MS),
    install: (version?: string): Promise<UpdateInstallResult> =>
      this.call<UpdateInstallResult>(
        'app.installUpdate',
        version ? { version } : {},
        LONG_RUNNING_RPC_TIMEOUT_MS
      ),
    openReleasePage: (url?: string): Promise<{ opened: boolean; url: string }> =>
      this.call<{ opened: boolean; url: string }>(
        'app.openReleasePage',
        url ? { url } : {}
      ),
  };
}

export const hostBridge = new HostBridgeClient();
