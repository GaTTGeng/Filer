import {
  BridgeRpcError,
  DirectoryChangedEvent,
  hostBridge,
  NfsConnectionStateChangedEvent,
  PingResult,
  StorageVolumesChangedEvent,
  WindowStateSnapshot,
} from '../bridge/hostBridge';
import { createCloudPresets } from '../data/cloudPresets';
import { INITIAL_FILES, INITIAL_VOLUMES, PREVIEW_IMAGES } from '../data/initialFileSystem';
import {
  AppConfigSnapshot,
  ClientErrorReport,
  CloudGatewayProgressEvent,
  CloudGatewayStatus,
  CloudMountConfig,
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
  DirectoryErrorState,
  DirectoryListing,
  DirectoryWatchResult,
  FileNode,
  FilePreview,
  FileThumbnail,
  InvalidPersistedPath,
  ListDirectoryOptions,
  LogDiagnosticsInfo,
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
  StorageErrorCode,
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
  UpdateDownloadProgressEvent,
  UpdateDownloadResult,
  UpdateInstallResult,
  UpdatePreferences,
  UpdatePreferencesPatch,
  UpdateStatusSnapshot,
  WindowBounds,
  WindowCloseRequestedEvent,
} from '../types';
import { DEFAULT_TRAY_PREFERENCES, normalizeTrayPreferences } from '../utils/tray';
import {
  STORAGE_ROOT_PATH,
  combinePosixStoragePath,
  combineStoragePath,
  getParentStoragePath,
  getStorageAddressKey,
  getStorageFileName,
  isPosixVolume,
  normalizeStoragePath,
  syncVolumeCategories,
  toStorageNodeId,
} from '../utils/storagePath';

export type FilerApiMode = 'host' | 'demo';

export function isDemoModeRequested(): boolean {
  if (typeof window === 'undefined') {
    return false;
  }
  try {
    const params = new URLSearchParams(window.location.search);
    const demo = params.get('demo')?.trim().toLowerCase();
    return demo === '1' || demo === 'true';
  } catch {
    return false;
  }
}

export function isAbortError(error: unknown): boolean {
  if (!error) return false;
  if (error instanceof DOMException && error.name === 'AbortError') {
    return true;
  }
  if (error instanceof BridgeRpcError && (error.code === -32025 || error.storageError?.errorCode === 'CANCELLED')) {
    return true;
  }
  if (error instanceof Error && error.name === 'AbortError') {
    return true;
  }
  return false;
}

export function extractDirectoryError(
  error: unknown,
  fallbackMessage = '无法读取目录内容'
): DirectoryErrorState {
  if (error instanceof BridgeRpcError) {
    const storageErr = error.storageError;
    if (storageErr) {
      return {
        code: storageErr.errorCode,
        message: storageErr.message || fallbackMessage,
        retryable: storageErr.retryable,
        details: storageErr.details,
      };
    }
    return {
      code: mapRpcCodeToErrorCode(error.code),
      message: error.message || fallbackMessage,
      retryable: true,
    };
  }

  if (error instanceof TypeError) {
    return {
      code: 'NETWORK_UNREACHABLE',
      message: '与后端服务的连接已断开，请确认 Filer 桌面宿主正在运行后重试。',
      retryable: true,
      details: error.message,
    };
  }

  if (error instanceof Error) {
    const lower = error.message.toLowerCase();
    const isBridgeUnavailable =
      lower.includes('desktop host bridge is unavailable') ||
      lower.includes('failed to fetch') ||
      lower.includes('networkerror');
    const isTimeout = lower.includes('timed out') || lower.includes('timeout');

    return {
      code: isBridgeUnavailable
        ? 'NETWORK_UNREACHABLE'
        : isTimeout
          ? 'NETWORK_TIMEOUT'
          : 'UNKNOWN',
      message: isBridgeUnavailable
        ? '当前未连接到 Filer 桌面后端服务（如需在纯浏览器中体验，可在地址栏追加 ?demo=1）。'
        : error.message || fallbackMessage,
      retryable: true,
    };
  }

  return {
    code: 'UNKNOWN',
    message: fallbackMessage,
    retryable: true,
  };
}

function mapRpcCodeToErrorCode(code: number): StorageErrorCode {
  switch (code) {
    case -32010:
      return 'VOLUME_NOT_FOUND';
    case -32011:
      return 'VOLUME_ALREADY_REGISTERED';
    case -32012:
      return 'VOLUME_NOT_MOUNTED';
    case -32013:
      return 'PATH_NOT_FOUND';
    case -32014:
      return 'PERMISSION_DENIED';
    case -32015:
      return 'READ_ONLY_VOLUME';
    case -32016:
      return 'ALREADY_EXISTS';
    case -32017:
      return 'NOT_A_DIRECTORY';
    case -32018:
      return 'IS_A_DIRECTORY';
    case -32019:
      return 'DIRECTORY_NOT_EMPTY';
    case -32020:
      return 'INVALID_OPERATION';
    case -32021:
      return 'UNSUPPORTED_OPERATION';
    case -32022:
      return 'INSUFFICIENT_SPACE';
    case -32023:
      return 'NETWORK_TIMEOUT';
    case -32024:
      return 'NETWORK_UNREACHABLE';
    case -32025:
      return 'CANCELLED';
    case -32026:
      return 'IO_ERROR';
    default:
      return 'UNKNOWN';
  }
}

// ============================================================================
// Optional ?demo=1 In-Memory Backend Adapter (never used unless ?demo=1)
// ============================================================================

class DemoBackendStore {
  private volumes: StorageVolume[] = [];
  private nodes = new Map<string, FileNode>();
  private systemFolders: SystemFolder[] = [];
  private transfers: TransferTask[] = [];
  private readonly volumeListeners = new Set<(evt: StorageVolumesChangedEvent) => void>();
  private readonly transferListeners = new Set<(task: TransferTask) => void>();

  constructor() {
    this.seedFromFixtures();
  }

  private seedFromFixtures(): void {
    const rawById = new Map<string, FileNode>(INITIAL_FILES.map((n) => [n.id, n]));
    const volumeById = new Map<string, StorageVolume>();

    this.volumes = INITIAL_VOLUMES.map((vol) => {
      const normalizedVol: StorageVolume = {
        ...vol,
        rootPath: STORAGE_ROOT_PATH,
        rootFolderId: toStorageNodeId(
          { volumeId: vol.id, path: STORAGE_ROOT_PATH },
          vol.category === 'nfs'
        ),
      };
      volumeById.set(normalizedVol.id, normalizedVol);
      return normalizedVol;
    });

    const resolvedPaths = new Map<string, string>();
    const resolvePath = (node: FileNode): string => {
      const cached = resolvedPaths.get(node.id);
      if (cached !== undefined) return cached;

      if (!node.parentId) {
        resolvedPaths.set(node.id, STORAGE_ROOT_PATH);
        return STORAGE_ROOT_PATH;
      }

      const parent = rawById.get(node.parentId);
      const parentPath = parent ? resolvePath(parent) : STORAGE_ROOT_PATH;
      const isNfs = volumeById.get(node.volumeId)?.category === 'nfs';
      const nextPath = isNfs
        ? combinePosixStoragePath(parentPath, node.name)
        : combineStoragePath(parentPath, node.name);
      resolvedPaths.set(node.id, nextPath);
      return nextPath;
    };

    const oldIdToNewId = new Map<string, string>();
    for (const raw of INITIAL_FILES) {
      const path = resolvePath(raw);
      const isNfs = volumeById.get(raw.volumeId)?.category === 'nfs';
      const newId = toStorageNodeId({ volumeId: raw.volumeId, path }, isNfs);
      oldIdToNewId.set(raw.id, newId);
    }

    for (const raw of INITIAL_FILES) {
      const path = resolvedPaths.get(raw.id) ?? STORAGE_ROOT_PATH;
      const isNfs = volumeById.get(raw.volumeId)?.category === 'nfs';
      const id = toStorageNodeId({ volumeId: raw.volumeId, path }, isNfs);
      const parentPath = getParentStoragePath(path, isNfs);
      const parentId =
        parentPath !== null
          ? toStorageNodeId({ volumeId: raw.volumeId, path: parentPath }, isNfs)
          : null;

      this.nodes.set(id, {
        ...raw,
        id,
        path,
        parentPath,
        parentId,
        originalParentId: raw.originalParentId
          ? oldIdToNewId.get(raw.originalParentId) ?? raw.originalParentId
          : undefined,
      });
    }

    const desktopNode = this.nodes.get(oldIdToNewId.get('c-desktop') ?? '');
    const documentsNode = this.nodes.get(oldIdToNewId.get('c-documents') ?? '');
    const downloadsNode = this.nodes.get(oldIdToNewId.get('c-downloads') ?? '');

    this.systemFolders = [
      {
        key: 'desktop',
        name: '桌面',
        nativePath: 'C:\\Users\\Demo\\Desktop',
        address: {
          volumeId: desktopNode?.volumeId ?? 'vol-local-c',
          path: desktopNode?.path ?? '/桌面',
        },
        nodeId: desktopNode?.id ?? 'vol-local-c:/桌面',
        exists: true,
      },
      {
        key: 'documents',
        name: '文稿',
        nativePath: 'C:\\Users\\Demo\\Documents',
        address: {
          volumeId: documentsNode?.volumeId ?? 'vol-local-c',
          path: documentsNode?.path ?? '/文稿',
        },
        nodeId: documentsNode?.id ?? 'vol-local-c:/文稿',
        exists: true,
      },
      {
        key: 'downloads',
        name: '下载',
        nativePath: 'C:\\Users\\Demo\\Downloads',
        address: {
          volumeId: downloadsNode?.volumeId ?? 'vol-local-c',
          path: downloadsNode?.path ?? '/下载',
        },
        nodeId: downloadsNode?.id ?? 'vol-local-c:/下载',
        exists: true,
      },
    ];
  }

  private emitVolumeChanged(evt: StorageVolumesChangedEvent): void {
    this.volumeListeners.forEach((fn) => fn(evt));
  }

  private emitTransferUpdated(task: TransferTask): void {
    this.transferListeners.forEach((fn) => fn(task));
  }

  onVolumesChanged(handler: (evt: StorageVolumesChangedEvent) => void): () => void {
    this.volumeListeners.add(handler);
    return () => this.volumeListeners.delete(handler);
  }

  onTransferUpdated(handler: (task: TransferTask) => void): () => void {
    this.transferListeners.add(handler);
    return () => this.transferListeners.delete(handler);
  }

  listVolumes(category?: StorageCategory): StorageVolume[] {
    const list = category
      ? this.volumes.filter((v) => v.category === category)
      : this.volumes;
    return list.map((v) => ({ ...v }));
  }

  getVolume(volumeId: string): StorageVolume {
    const vol = this.volumes.find((v) => v.id === volumeId);
    if (!vol) {
      throw new BridgeRpcError({
        code: -32002,
        message: `找不到存储卷 ${volumeId}`,
        data: {
          errorCode: 'VOLUME_NOT_FOUND',
          rpcCode: -32002,
          message: `找不到存储卷 ${volumeId}`,
          volumeId,
          retryable: false,
        },
      });
    }
    return { ...vol };
  }

  listSystemFolders(): SystemFolder[] {
    return this.systemFolders.map((f) => ({ ...f, address: { ...f.address } }));
  }

  listDirectory(address: StorageAddress, options?: ListDirectoryOptions): DirectoryListing {
    const vol = this.getVolume(address.volumeId);
    if (!vol.mounted) {
      throw new BridgeRpcError({
        code: -32003,
        message: `存储卷「${vol.name}」尚未挂载`,
        data: {
          errorCode: 'VOLUME_NOT_MOUNTED',
          rpcCode: -32003,
          message: `存储卷「${vol.name}」尚未挂载`,
          volumeId: vol.id,
          path: address.path,
          retryable: true,
        },
      });
    }

    const preserveBackslashes = vol.category === 'nfs';
    const normalizedPath = normalizeStoragePath(address.path, preserveBackslashes);
    const parentId = toStorageNodeId({ volumeId: vol.id, path: normalizedPath }, preserveBackslashes);

    if (!this.nodes.has(parentId)) {
      throw new BridgeRpcError({
        code: -32004,
        message: `找不到目录：${normalizedPath}`,
        data: {
          errorCode: 'PATH_NOT_FOUND',
          rpcCode: -32004,
          message: `找不到目录：${normalizedPath}`,
          volumeId: vol.id,
          path: normalizedPath,
          retryable: false,
        },
      });
    }

    const entries = Array.from(this.nodes.values())
      .filter((n) => n.parentId === parentId && !n.trashed)
      .filter((n) => options?.includeHidden !== false || !(n.isHidden || n.name.startsWith('.')))
      .map((n) => ({ ...n }));

    return {
      address: { volumeId: vol.id, path: normalizedPath },
      entries,
      listedAtUtc: new Date().toISOString(),
    };
  }

  getNode(address: StorageAddress): FileNode {
    const key = getStorageAddressKey(address);
    const node = this.nodes.get(key);
    if (!node) {
      throw new BridgeRpcError({
        code: -32004,
        message: `找不到项目：${address.path}`,
        data: {
          errorCode: 'PATH_NOT_FOUND',
          rpcCode: -32004,
          message: `找不到项目：${address.path}`,
          volumeId: address.volumeId,
          path: address.path,
          retryable: false,
        },
      });
    }
    return { ...node };
  }

  createEntry(
    address: StorageAddress,
    folder: boolean,
    options?: CreateDirectoryOptions | CreateFileOptions
  ): FileNode {
    const vol = this.getVolume(address.volumeId);
    const isNfs = vol.category === 'nfs';
    const normalizedPath = normalizeStoragePath(address.path, isNfs);
    const id = toStorageNodeId({ volumeId: vol.id, path: normalizedPath }, isNfs);

    if (this.nodes.has(id)) {
      throw new BridgeRpcError({
        code: -32007,
        message: `目标项目「${getStorageFileName(normalizedPath, isNfs)}」已存在`,
        data: {
          errorCode: 'ALREADY_EXISTS',
          rpcCode: -32007,
          message: `目标项目已存在`,
          volumeId: vol.id,
          path: normalizedPath,
          retryable: false,
        },
      });
    }

    const parentPath = getParentStoragePath(normalizedPath, isNfs) ?? STORAGE_ROOT_PATH;
    const parentId = toStorageNodeId({ volumeId: vol.id, path: parentPath }, isNfs);
    const now = new Date().toISOString();

    const created: FileNode = {
      id,
      parentId,
      volumeId: vol.id,
      path: normalizedPath,
      parentPath,
      name: getStorageFileName(normalizedPath, isNfs),
      kind: folder ? 'folder' : 'document',
      kindLabel: folder ? (isNfs ? 'NFS 目录' : '文件夹') : '文本文档',
      sizeBytes: 0,
      modifiedAt: now,
      createdAt: now,
      posixMode: isNfs ? options?.posixMode ?? (folder ? 0o755 : 0o644) : undefined,
      uid: vol.nfsConfig?.uid,
      gid: vol.nfsConfig?.gid,
    };

    this.nodes.set(id, created);
    return { ...created };
  }

  move(
    source: StorageAddress,
    destination: StorageAddress,
    conflictResolution: ConflictResolution = 'fail'
  ): FileNode {
    return this.copyOrMove(source, destination, 'move', conflictResolution);
  }

  copy(
    source: StorageAddress,
    destination: StorageAddress,
    conflictResolution: ConflictResolution = 'fail'
  ): FileNode {
    return this.copyOrMove(source, destination, 'copy', conflictResolution);
  }

  private copyOrMove(
    source: StorageAddress,
    destination: StorageAddress,
    mode: 'copy' | 'move',
    conflictResolution: ConflictResolution
  ): FileNode {
    const srcNode = this.getNode(source);
    const dstVol = this.getVolume(destination.volumeId);
    const dstIsNfs = dstVol.category === 'nfs';
    let targetPath = normalizeStoragePath(destination.path, dstIsNfs);
    let targetId = toStorageNodeId({ volumeId: dstVol.id, path: targetPath }, dstIsNfs);

    if (this.nodes.has(targetId) && targetId !== srcNode.id) {
      if (conflictResolution === 'fail') {
        throw new BridgeRpcError({
          code: -32007,
          message: `目标位置已存在同名项目「${getStorageFileName(targetPath, dstIsNfs)}」`,
          data: {
            errorCode: 'ALREADY_EXISTS',
            rpcCode: -32007,
            message: `目标位置已存在同名项目`,
            volumeId: dstVol.id,
            path: targetPath,
            retryable: false,
          },
        });
      }
      if (conflictResolution === 'skip') {
        return { ...this.nodes.get(targetId)! };
      }
      if (conflictResolution === 'keepBoth') {
        const parentPath = getParentStoragePath(targetPath, dstIsNfs) ?? STORAGE_ROOT_PATH;
        const baseName = getStorageFileName(targetPath, dstIsNfs);
        let counter = 2;
        while (this.nodes.has(targetId)) {
          const candidateName = `${baseName} (${counter++})`;
          targetPath = dstIsNfs
            ? combinePosixStoragePath(parentPath, candidateName)
            : combineStoragePath(parentPath, candidateName);
          targetId = toStorageNodeId({ volumeId: dstVol.id, path: targetPath }, dstIsNfs);
        }
      } else if (conflictResolution === 'overwrite') {
        this.deleteSubtree(targetId);
      }
    }

    const parentPath = getParentStoragePath(targetPath, dstIsNfs) ?? STORAGE_ROOT_PATH;
    const parentId = toStorageNodeId({ volumeId: dstVol.id, path: parentPath }, dstIsNfs);
    const now = new Date().toISOString();

    const updatedRoot: FileNode = {
      ...srcNode,
      id: targetId,
      volumeId: dstVol.id,
      path: targetPath,
      parentPath,
      parentId,
      name: getStorageFileName(targetPath, dstIsNfs),
      modifiedAt: now,
    };

    const descendants = this.collectDescendants(srcNode.id);
    if (mode === 'move') {
      this.nodes.delete(srcNode.id);
      for (const desc of descendants) {
        this.nodes.delete(desc.id);
      }
    }

    this.nodes.set(updatedRoot.id, updatedRoot);
    const oldPrefix = srcNode.path ?? STORAGE_ROOT_PATH;
    for (const desc of descendants) {
      const rel = (desc.path ?? '').slice(oldPrefix.length);
      const nextDescPath = normalizeStoragePath(`${targetPath}${rel}`, dstIsNfs);
      const nextDescParentPath = getParentStoragePath(nextDescPath, dstIsNfs) ?? STORAGE_ROOT_PATH;
      const nextDescId = toStorageNodeId({ volumeId: dstVol.id, path: nextDescPath }, dstIsNfs);
      const nextDescParentId = toStorageNodeId(
        { volumeId: dstVol.id, path: nextDescParentPath },
        dstIsNfs
      );
      this.nodes.set(nextDescId, {
        ...desc,
        id: nextDescId,
        volumeId: dstVol.id,
        path: nextDescPath,
        parentPath: nextDescParentPath,
        parentId: nextDescParentId,
      });
    }

    return { ...updatedRoot };
  }

  private collectDescendants(rootId: string): FileNode[] {
    const result: FileNode[] = [];
    const queue = [rootId];
    while (queue.length > 0) {
      const current = queue.shift()!;
      for (const node of this.nodes.values()) {
        if (node.parentId === current) {
          result.push(node);
          queue.push(node.id);
        }
      }
    }
    return result;
  }

  private deleteSubtree(rootId: string): void {
    const descendants = this.collectDescendants(rootId);
    this.nodes.delete(rootId);
    for (const desc of descendants) {
      this.nodes.delete(desc.id);
    }
  }

  delete(address: StorageAddress, options?: DeleteOptions): { deleted: boolean } {
    const key = getStorageAddressKey(address);
    const existing = this.nodes.get(key);
    if (!existing) {
      return { deleted: false };
    }

    if (options?.useRecycleBin) {
      existing.trashed = true;
      existing.originalParentId = existing.parentId;
      this.nodes.set(key, existing);
    } else {
      this.deleteSubtree(key);
    }
    return { deleted: true };
  }

  listTrashed(): FileNode[] {
    return Array.from(this.nodes.values())
      .filter((n) => n.trashed)
      .map((n) => ({ ...n }));
  }

  restoreTrashed(addresses: StorageAddress[]): void {
    for (const addr of addresses) {
      const key = getStorageAddressKey(addr);
      const node = this.nodes.get(key);
      if (node && node.trashed) {
        node.trashed = false;
        this.nodes.set(key, node);
      }
    }
  }

  emptyTrash(): void {
    for (const [id, node] of Array.from(this.nodes.entries())) {
      if (node.trashed) {
        this.nodes.delete(id);
      }
    }
  }

  async search(request: StorageSearchRequest, signal?: AbortSignal): Promise<StorageSearchResult> {
    const started = performance.now();
    await new Promise<void>((resolve, reject) => {
      const timer = window.setTimeout(() => {
        signal?.removeEventListener('abort', onAbort);
        resolve();
      }, 90);
      const onAbort = () => {
        window.clearTimeout(timer);
        reject(new DOMException('Search aborted', 'AbortError'));
      };
      if (signal?.aborted) {
        onAbort();
      } else {
        signal?.addEventListener('abort', onAbort, { once: true });
      }
    });

    const query = request.query.trim().toLowerCase();
    const maxResults = request.maxResults ?? 120;
    const mountedIds = new Set(this.volumes.filter((v) => v.mounted).map((v) => v.id));
    const scopedVol = request.volumeId
      ? this.volumes.find((v) => v.id === request.volumeId)
      : undefined;
    const basePath = request.volumeId
      ? normalizeStoragePath(
          request.path ?? STORAGE_ROOT_PATH,
          scopedVol ? scopedVol.category === 'nfs' : isPosixVolume(request.volumeId)
        )
      : undefined;

    if (!query) {
      return {
        query: '',
        volumeId: request.volumeId,
        basePath,
        entries: [],
        truncated: false,
        scannedDirectories: 0,
        durationMs: Math.round(performance.now() - started),
      };
    }

    const matches: FileNode[] = [];
    let truncated = false;

    for (const node of this.nodes.values()) {
      if (node.parentId === null || node.trashed || !mountedIds.has(node.volumeId)) {
        continue;
      }
      if (!request.includeHidden && (node.isHidden || node.path?.split('/').some((part) => part.startsWith('.')))) {
        continue;
      }
      if (request.volumeId) {
        if (node.volumeId !== request.volumeId) continue;
        const nodePath = node.path ?? STORAGE_ROOT_PATH;
        if (
          basePath &&
          basePath !== STORAGE_ROOT_PATH &&
          !nodePath.startsWith(`${basePath}/`)
        ) {
          continue;
        }
      }

      if (
        node.name.toLowerCase().includes(query) ||
        node.kindLabel.toLowerCase().includes(query)
      ) {
        matches.push({ ...node });
        if (matches.length >= maxResults) {
          truncated = true;
          break;
        }
      }
    }

    return {
      query: request.query.trim(),
      volumeId: request.volumeId,
      basePath,
      entries: matches,
      truncated,
      scannedDirectories: 1,
      durationMs: Math.round(performance.now() - started),
    };
  }

  getPreview(address: StorageAddress): FilePreview {
    const node = this.getNode(address);
    if (node.imageUrl) {
      return {
        kind: 'image',
        mimeType: 'image/jpeg',
        sizeBytes: node.sizeBytes,
        truncated: false,
        bytesRead: node.sizeBytes,
      };
    }
    if (node.textContent !== undefined) {
      return {
        kind: 'text',
        mimeType: 'text/plain',
        sizeBytes: node.sizeBytes,
        textContent: node.textContent,
        encoding: 'utf-8',
        truncated: false,
        bytesRead: node.textContent.length,
        language: node.language,
      };
    }
    return {
      kind: 'unsupported',
      mimeType: 'application/octet-stream',
      sizeBytes: node.sizeBytes,
      truncated: false,
      bytesRead: 0,
      reason: '演示模式暂不支持该文件类型的流式预览',
    };
  }

  mountNfs(request: NfsMountRequest): StorageVolume {
    const ts = Date.now();
    const volId = request.volumeId ?? `vol-nfs-${ts}`;
    const existing = this.volumes.find((v) => v.id === volId);
    if (existing) {
      existing.mounted = true;
      existing.name = request.displayName?.trim() || `${request.config.host}:${request.config.exportPath}`;
      existing.subtitle = `${request.config.host}:${request.config.exportPath}`;
      existing.nfsConfig = request.config;
      existing.readOnly = request.config.readOnly;
      this.emitVolumeChanged({ volumeId: volId, action: 'updated' });
      return { ...existing };
    }

    const rootId = toStorageNodeId({ volumeId: volId, path: STORAGE_ROOT_PATH }, true);
    const TB = 1024 ** 4;
    const GB = 1024 ** 3;
    const newVol: StorageVolume = {
      id: volId,
      name: request.displayName?.trim() || `${request.config.host}:${request.config.exportPath}`,
      subtitle: `${request.config.host}:${request.config.exportPath}`,
      category: 'nfs',
      rootFolderId: rootId,
      rootPath: STORAGE_ROOT_PATH,
      mounted: true,
      readOnly: request.config.readOnly,
      usedBytes: 640 * GB,
      totalBytes: 12 * TB,
      fileSystem: request.config.protocol.startsWith('NFSv4') ? 'NFSv4.1' : 'NFSv3',
      nfsConfig: request.config,
    };

    const now = new Date().toISOString();
    this.volumes.push(newVol);
    this.nodes.set(rootId, {
      id: rootId,
      parentId: null,
      volumeId: volId,
      path: STORAGE_ROOT_PATH,
      parentPath: null,
      name: newVol.name,
      kind: 'folder',
      kindLabel: `${newVol.fileSystem} 挂载点`,
      sizeBytes: 0,
      modifiedAt: now,
      createdAt: now,
      posixMode: 0o755,
      uid: request.config.uid,
      gid: request.config.gid,
      inode: 2,
    });

    const readmePath = '/MOUNT_SESSION.txt';
    const readmeId = toStorageNodeId({ volumeId: volId, path: readmePath }, true);
    this.nodes.set(readmeId, {
      id: readmeId,
      parentId: rootId,
      volumeId: volId,
      path: readmePath,
      parentPath: STORAGE_ROOT_PATH,
      name: 'MOUNT_SESSION.txt',
      kind: 'document',
      kindLabel: '纯文本文档',
      extension: 'txt',
      sizeBytes: 1024,
      modifiedAt: now,
      createdAt: now,
      posixMode: request.config.readOnly ? 0o444 : 0o644,
      uid: request.config.uid,
      gid: request.config.gid,
      textContent: `NfsSharp 演示挂载会话\n主机: ${request.config.host}:${request.config.port}\n导出: ${request.config.exportPath}`,
    });

    const imgPath = '/Storage_Rack_Inspect.jpg';
    const imgId = toStorageNodeId({ volumeId: volId, path: imgPath }, true);
    this.nodes.set(imgId, {
      id: imgId,
      parentId: rootId,
      volumeId: volId,
      path: imgPath,
      parentPath: STORAGE_ROOT_PATH,
      name: 'Storage_Rack_Inspect.jpg',
      kind: 'image',
      kindLabel: 'JPEG 图像',
      extension: 'jpg',
      sizeBytes: 4_120_000,
      modifiedAt: now,
      createdAt: now,
      imageUrl: PREVIEW_IMAGES.nas,
      imageDimensions: '3200 × 2400',
      posixMode: 0o644,
    });

    this.emitVolumeChanged({ volumeId: volId, action: 'registered' });
    return { ...newVol };
  }

  unmountVolume(volumeId: string): { unmounted: boolean; volumeId: string } {
    const vol = this.volumes.find((v) => v.id === volumeId);
    if (!vol) return { unmounted: false, volumeId };
    vol.mounted = false;
    if (!vol.name.endsWith(' (未挂载)')) {
      vol.name = `${vol.name} (未挂载)`;
    }
    this.emitVolumeChanged({ volumeId, action: 'updated' });
    return { unmounted: true, volumeId };
  }

  mountCloud(displayName: string, config: CloudMountConfig, managedAccess?: 'uploadOnly' | 'readOnly'): StorageVolume {
    const ts = Date.now();
    const volId = `vol-cloud-${ts}`;
    const rootId = toStorageNodeId({ volumeId: volId, path: STORAGE_ROOT_PATH });
    const TB = 1024 ** 4;
    const GB = 1024 ** 3;
    const newVol: StorageVolume = {
      id: volId,
      name: displayName,
      subtitle: `${config.provider} · ${config.syncMode}`,
      category: 'cloud',
      rootFolderId: rootId,
      rootPath: STORAGE_ROOT_PATH,
      mounted: true,
      usedBytes: 180 * GB,
      totalBytes: 2 * TB,
      fileSystem: managedAccess ? '云盘' : config.provider,
      readOnly: managedAccess === 'readOnly' || config.readOnly,
      ...(managedAccess && { capabilities: {
        managedDavAccess: managedAccess, supportsPosixMode: false, supportsRecycleBin: false,
        supportsSymlinks: false, supportsDirectoryWatch: false, supportsStreamingRead: true,
        supportsStreamingWrite: managedAccess === 'uploadOnly', supportsCaseSensitiveNames: true,
        isReadOnly: managedAccess === 'readOnly',
      } }),
      cloudConfig: config,
    };
    const now = new Date().toISOString();
    this.volumes.push(newVol);
    this.nodes.set(rootId, {
      id: rootId,
      parentId: null,
      volumeId: volId,
      path: STORAGE_ROOT_PATH,
      parentPath: null,
      name: displayName,
      kind: 'folder',
      kindLabel: '云盘卷',
      sizeBytes: 0,
      modifiedAt: now,
      createdAt: now,
    });
    this.emitVolumeChanged({ volumeId: volId, action: 'registered' });
    return { ...newVol };
  }

  setPosixMode(request: NfsSetPosixModeRequest): FileNode {
    const key = getStorageAddressKey({ volumeId: request.volumeId, path: request.path }, true);
    const node = this.nodes.get(key);
    if (!node) {
      throw new Error('找不到目标节点');
    }
    node.posixMode = request.posixMode;
    this.nodes.set(key, node);
    return { ...node };
  }

  enqueueTransfer(request: TransferEnqueueRequest): TransferTask {
    const srcNode = this.getNode(request.source);
    const result = this.copyOrMove(
      request.source,
      request.destination,
      request.operation,
      request.conflictResolution ?? 'fail'
    );
    const now = new Date().toISOString();
    const task: TransferTask = {
      id: `demo-tx-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
      title: request.title || result.name,
      sourceLabel: request.sourceLabel || request.source.volumeId,
      targetLabel: request.targetLabel || request.destination.volumeId,
      source: request.source,
      target: { volumeId: result.volumeId, path: result.path ?? request.destination.path },
      operation: request.operation,
      conflictResolution: request.conflictResolution ?? 'fail',
      totalBytes: Math.max(srcNode.sizeBytes, 1),
      transferredBytes: Math.max(srcNode.sizeBytes, 1),
      speedLabel: '已完成',
      status: 'completed',
      protocolHint: 'Demo 内存传输',
      totalItems: 1,
      completedItems: 1,
      createdAtUtc: now,
      completedAtUtc: now,
    };
    this.transfers = [task, ...this.transfers];
    this.emitTransferUpdated(task);
    return task;
  }

  listTransfers(): TransferTask[] {
    return this.transfers.map((t) => ({ ...t }));
  }

  clearCompletedTransfers(): { cleared: number } {
    const before = this.transfers.length;
    this.transfers = this.transfers.filter((t) => t.status === 'pending' || t.status === 'running');
    return { cleared: before - this.transfers.length };
  }
}

// ============================================================================
// Unified Frontend API Service Layer (Host RPC + Optional ?demo=1 Fallback)
// ============================================================================

export class FilerApiService {
  readonly mode: FilerApiMode;
  private demoStoreInstance: DemoBackendStore | null = null;
  private nextSearchSeq = 1;

  constructor(modeOverride?: FilerApiMode) {
    this.mode = modeOverride ?? (isDemoModeRequested() ? 'demo' : 'host');
  }

  get isDemoMode(): boolean {
    return this.mode === 'demo';
  }

  get isDesktopHost(): boolean {
    return !this.isDemoMode && hostBridge.isDesktopHost;
  }

  private get demo(): DemoBackendStore {
    if (!this.demoStoreInstance) {
      this.demoStoreInstance = new DemoBackendStore();
    }
    return this.demoStoreInstance;
  }

  ping(): Promise<PingResult> {
    if (this.isDemoMode) {
      return Promise.resolve({
        pong: true,
        serverTimeUtc: new Date().toISOString(),
        runtime: 'Browser Demo Mode',
        hostPlatform: 'web',
        nfsClientVersion: 'demo',
        bridgeVersion: 'demo',
        capabilities: ['demo'],
      });
    }
    return hostBridge.ping();
  }

  getPreviewStreamUrl(streamId: string): string | null {
    if (this.isDemoMode) {
      return null;
    }
    return hostBridge.getStreamUrl(streamId);
  }

  readonly events = {
    onWindowStateChanged: (handler: (state: WindowStateSnapshot) => void): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<WindowStateSnapshot>('window.stateChanged', handler);
    },
    onVolumesChanged: (handler: (evt: StorageVolumesChangedEvent) => void): (() => void) => {
      if (this.isDemoMode) return this.demo.onVolumesChanged(handler);
      return hostBridge.onEvent<StorageVolumesChangedEvent>('storage.volumesChanged', handler);
    },
    onDirectoryChanged: (handler: (evt: DirectoryChangedEvent) => void): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<DirectoryChangedEvent>('storage.directoryChanged', handler);
    },
    onTransferUpdated: (handler: (task: TransferTask) => void): (() => void) => {
      if (this.isDemoMode) return this.demo.onTransferUpdated(handler);
      return hostBridge.onEvent<TransferTask>('transfer.updated', handler);
    },
    onNfsConnectionStateChanged: (
      handler: (evt: NfsConnectionStateChangedEvent) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<NfsConnectionStateChangedEvent>(
        'nfs.connectionStateChanged',
        handler
      );
    },
    onUpdateProgress: (
      handler: (evt: UpdateDownloadProgressEvent) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<UpdateDownloadProgressEvent>('app.updateProgress', handler);
    },
    onCloudGatewayStateChanged: (
      handler: (status: CloudGatewayStatus) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<CloudGatewayStatus>('cloud.gateway.stateChanged', handler);
    },
    onCloudGatewayProgress: (
      handler: (progress: CloudGatewayProgressEvent) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<CloudGatewayProgressEvent>('cloud.gateway.progress', handler);
    },
    onTrayAction: (handler: (evt: TrayActionEvent) => void): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<TrayActionEvent>('tray.action', handler);
    },
    onTrayContextMenuRequested: (
      handler: (evt: TrayContextMenuRequestedEvent) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<TrayContextMenuRequestedEvent>('tray.contextMenuRequested', handler);
    },
    onWindowCloseRequested: (
      handler: (evt: WindowCloseRequestedEvent) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<WindowCloseRequestedEvent>('window.closeRequested', handler);
    },
    onWindowHiddenToTrayChanged: (
      handler: (evt: { hidden: boolean }) => void
    ): (() => void) => {
      if (this.isDemoMode) return () => {};
      return hostBridge.onEvent<{ hidden: boolean }>('window.hiddenToTrayChanged', handler);
    },
  };

  readonly windowControls = {
    getState: (): Promise<WindowStateSnapshot> => {
      if (this.isDemoMode) {
        return Promise.resolve({ isMaximized: true, isMinimized: false, isFocused: true });
      }
      return hostBridge.windowControls.getState();
    },
    minimize: (): Promise<WindowStateSnapshot> => {
      if (this.isDemoMode) {
        return Promise.resolve({ isMaximized: false, isMinimized: true, isFocused: false });
      }
      return hostBridge.windowControls.minimize();
    },
    toggleMaximize: (): Promise<WindowStateSnapshot> => {
      if (this.isDemoMode) {
        return Promise.resolve({ isMaximized: true, isMinimized: false, isFocused: true });
      }
      return hostBridge.windowControls.toggleMaximize();
    },
    close: (): Promise<{ closing: boolean }> => {
      if (this.isDemoMode) {
        return Promise.resolve({ closing: false });
      }
      return hostBridge.windowControls.close();
    },
    hideToTray: async (): Promise<{ hidden: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { hidden: true };
      }
      return await hostBridge.windowControls.hideToTray();
    },
    showFromTray: async (): Promise<WindowStateSnapshot> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { isMaximized: false, isMinimized: false, isFocused: true };
      }
      try {
        return await hostBridge.windowControls.showFromTray();
      } catch {
        return { isMaximized: false, isMinimized: false, isFocused: true };
      }
    },
    quit: async (): Promise<{ closing: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { closing: true };
      }
      try {
        return await hostBridge.windowControls.quit();
      } catch {
        return hostBridge.windowControls.close();
      }
    },
    startDrag: (): Promise<{ dragging: boolean }> => {
      if (this.isDemoMode) {
        return Promise.resolve({ dragging: false });
      }
      return hostBridge.windowControls.startDrag();
    },
  };

  readonly tray = {
    syncConfig: async (preferences: TrayPreferences): Promise<{ synced: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { synced: false };
      }
      try {
        return await hostBridge.tray.syncConfig(preferences);
      } catch {
        return { synced: false };
      }
    },
    syncMenu: async (snapshot: TrayMenuSnapshot): Promise<{ synced: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { synced: false };
      }
      try {
        return await hostBridge.tray.syncMenu(snapshot);
      } catch {
        return { synced: false };
      }
    },
    showBalloon: async (payload: {
      title: string;
      message: string;
      tone?: 'info' | 'success' | 'warning';
    }): Promise<{ shown: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { shown: false };
      }
      try {
        return await hostBridge.tray.showBalloon(payload);
      } catch {
        return { shown: false };
      }
    },
    setAutoStart: async (enabled: boolean): Promise<{ enabled: boolean }> => {
      if (this.isDemoMode || !this.isDesktopHost) {
        return { enabled };
      }
      return await hostBridge.tray.setAutoStart(enabled);
    },
  };

  readonly storage = {
    listVolumes: async (category?: StorageCategory): Promise<StorageVolume[]> => {
      const result = this.isDemoMode
        ? this.demo.listVolumes(category)
        : await hostBridge.storage.listVolumes(category);
      syncVolumeCategories(result);
      return result;
    },
    refreshLocalVolumes: async (): Promise<StorageVolume[]> => {
      const result = this.isDemoMode
        ? this.demo.listVolumes('local')
        : await hostBridge.storage.refreshLocalVolumes();
      syncVolumeCategories(result);
      return result;
    },
    listSystemFolders: async (): Promise<SystemFolder[]> => {
      if (this.isDemoMode) return this.demo.listSystemFolders();
      return hostBridge.storage.listSystemFolders();
    },
    getVolume: async (volumeId: string): Promise<StorageVolume> => {
      const result = this.isDemoMode
        ? this.demo.getVolume(volumeId)
        : await hostBridge.storage.getVolume(volumeId);
      syncVolumeCategories([result]);
      return result;
    },
    listDirectory: async (
      address: StorageAddress,
      options?: ListDirectoryOptions
    ): Promise<DirectoryListing> => {
      if (this.isDemoMode) return this.demo.listDirectory(address, options);
      return hostBridge.storage.listDirectory(address, options);
    },
    getNode: async (address: StorageAddress): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.getNode(address);
      return hostBridge.storage.getNode(address);
    },
    createDirectory: async (
      address: StorageAddress,
      options?: CreateDirectoryOptions
    ): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.createEntry(address, true, options);
      return hostBridge.storage.createDirectory(address, options);
    },
    createFile: async (
      address: StorageAddress,
      options?: CreateFileOptions
    ): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.createEntry(address, false, options);
      return hostBridge.storage.createFile(address, options);
    },
    move: async (
      source: StorageAddress,
      destination: StorageAddress,
      conflictResolution: ConflictResolution = 'fail'
    ): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.move(source, destination, conflictResolution);
      return hostBridge.storage.move(source, destination, conflictResolution);
    },
    copy: async (
      source: StorageAddress,
      destination: StorageAddress,
      conflictResolution: ConflictResolution = 'fail'
    ): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.copy(source, destination, conflictResolution);
      return hostBridge.storage.copy(source, destination, conflictResolution);
    },
    delete: async (
      address: StorageAddress,
      options?: DeleteOptions
    ): Promise<{ deleted: boolean }> => {
      if (this.isDemoMode) return this.demo.delete(address, options);
      return hostBridge.storage.delete(address, options);
    },
    search: async (
      request: StorageSearchRequest,
      signal?: AbortSignal
    ): Promise<StorageSearchResult> => {
      if (this.isDemoMode) {
        return this.demo.search(request, signal);
      }

      const searchId = request.searchId ?? `search-${Date.now()}-${this.nextSearchSeq++}`;
      const onAbort = () => {
        void hostBridge.storage.cancelSearch(searchId).catch(() => {});
      };

      if (signal) {
        if (signal.aborted) {
          throw new DOMException('Search aborted', 'AbortError');
        }
        signal.addEventListener('abort', onAbort, { once: true });
      }

      try {
        return await hostBridge.storage.search({ ...request, searchId }, signal);
      } finally {
        signal?.removeEventListener('abort', onAbort);
      }
    },
    cancelSearch: async (
      searchId: string
    ): Promise<{ cancelled: boolean; searchId: string }> => {
      if (this.isDemoMode) return { cancelled: true, searchId };
      return hostBridge.storage.cancelSearch(searchId);
    },
    listRecycleBinItems: (): Promise<RecycleBinItem[]> => hostBridge.storage.listRecycleBinItems(),
    restoreRecycleBinItems: (ids: string[]) => hostBridge.storage.restoreRecycleBinItems(ids),
    deleteRecycleBinItems: (ids: string[]) => hostBridge.storage.deleteRecycleBinItems(ids),
    getRecycleBinInfo: async (): Promise<RecycleBinInfo> => {
      if (this.isDemoMode) {
        const trashed = this.demo.listTrashed();
        return {
          supported: true,
          itemCount: trashed.length,
          totalBytes: trashed.reduce((sum, n) => sum + n.sizeBytes, 0),
        };
      }
      return hostBridge.storage.getRecycleBinInfo();
    },
    openRecycleBin: async (): Promise<{ opened: boolean }> => {
      if (this.isDemoMode) return { opened: false };
      return hostBridge.storage.openRecycleBin();
    },
    emptyRecycleBin: async (): Promise<{ emptied: boolean }> => {
      if (this.isDemoMode) {
        this.demo.emptyTrash();
        return { emptied: true };
      }
      return hostBridge.storage.emptyRecycleBin();
    },
    listDemoTrash: (): FileNode[] => {
      if (!this.isDemoMode) return [];
      return this.demo.listTrashed();
    },
    restoreDemoTrash: (addresses: StorageAddress[]): void => {
      if (!this.isDemoMode) return;
      this.demo.restoreTrashed(addresses);
    },
    watchDirectory: async (
      address: StorageAddress,
      watchKey?: string
    ): Promise<DirectoryWatchResult> => {
      if (this.isDemoMode) {
        return {
          watching: false,
          watchKey: watchKey ?? 'active',
          volumeId: address.volumeId,
          path: address.path,
          folderId: getStorageAddressKey(address),
        };
      }
      return hostBridge.storage.watchDirectory(address, watchKey);
    },
    unwatchDirectory: async (
      watchKey?: string
    ): Promise<{ unwatched: boolean; watchKey: string }> => {
      if (this.isDemoMode) {
        return { unwatched: true, watchKey: watchKey ?? 'active' };
      }
      return hostBridge.storage.unwatchDirectory(watchKey);
    },
    getPreview: async (
      address: StorageAddress,
      maxTextBytes?: number,
      signal?: AbortSignal
    ): Promise<FilePreview> => {
      if (this.isDemoMode) return this.demo.getPreview(address);
      return hostBridge.storage.getPreview(address, maxTextBytes, signal);
    },
    getThumbnail: async (address: StorageAddress, signal: AbortSignal): Promise<FileThumbnail | null> =>
      this.isDemoMode ? null : hostBridge.storage.getThumbnail(address, signal),
    releasePreview: async (streamId: string): Promise<{ released: boolean }> => {
      if (this.isDemoMode) return { released: true };
      return hostBridge.storage.releasePreview(streamId);
    },
    openWithDefaultApp: async (
      address: StorageAddress
    ): Promise<{ opened: boolean; nativePath: string }> => {
      if (this.isDemoMode) {
        throw new Error('演示模式无法调用本地默认程序打开文件');
      }
      return hostBridge.storage.openWithDefaultApp(address);
    },
    openDirectoryInExplorer: async (address: StorageAddress): Promise<{ opened: boolean }> => {
      if (!this.isDesktopHost) throw new Error('仅 Windows 桌面端支持打开资源管理器');
      return hostBridge.storage.openDirectoryInExplorer(address);
    },
    revealInExplorer: async (
      address: StorageAddress
    ): Promise<{ revealed: boolean; nativePath: string }> => {
      if (this.isDemoMode) {
        throw new Error('演示模式无法调用 Windows 资源管理器');
      }
      return hostBridge.storage.revealInExplorer(address);
    },
    resolveNativePath: async (
      address: StorageAddress
    ): Promise<{ nativePath: string }> => {
      if (this.isDemoMode) {
        return { nativePath: `${address.volumeId}:${address.path}` };
      }
      return hostBridge.storage.resolveNativePath(address);
    },
  };

  readonly nfs = {
    discoverExports: async (
      request: NfsDiscoverExportsRequest
    ): Promise<NfsDiscoverExportsResult> => {
      if (this.isDemoMode) {
        if (request.protocol === 'NFSv4.1 (实验)') {
          const directory = request.pseudoPath ?? '/';
          const paths = directory === '/' ? ['/srv', '/volume1']
            : directory === '/srv' ? ['/srv/datasets']
            : directory === '/volume1' ? ['/volume1/media'] : [];
          return {
            host: request.host, protocol: request.protocol,
            exports: paths.map((path) => ({ path, groups: [] })),
          };
        }
        return {
          host: request.host,
          protocol: request.protocol ?? 'NFSv3 (TCP)',
          exports: [
            { path: '/srv/datasets', groups: ['192.168.10.0/24'] },
            { path: '/volume1/media', groups: ['*'] },
          ],
        };
      }
      return hostBridge.nfs.discoverExports(request);
    },
    mount: async (request: NfsMountRequest): Promise<StorageVolume> => {
      const result = this.isDemoMode
        ? this.demo.mountNfs(request)
        : await hostBridge.nfs.mount(request);
      syncVolumeCategories([result]);
      return result;
    },
    unmount: async (
      volumeId: string
    ): Promise<{ unmounted: boolean; volumeId: string }> => {
      if (this.isDemoMode) return this.demo.unmountVolume(volumeId);
      return hostBridge.nfs.unmount(volumeId);
    },
    setDrive: async (volumeId: string, driveLetter: string, map: boolean, allowWrite = false): Promise<StorageVolume> => {
      if (!this.isDesktopHost || this.isDemoMode) throw new Error('仅 Windows 桌面端支持映射盘符');
      return hostBridge.nfs.setDrive(volumeId, driveLetter, map, allowWrite);
    },
    getVolumeStat: async (volumeId: string): Promise<NfsVolumeStat> => {
      if (this.isDemoMode) {
        const vol = this.demo.getVolume(volumeId);
        const free = Math.max(0, vol.totalBytes - vol.usedBytes);
        return {
          volumeId,
          totalBytes: vol.totalBytes,
          freeBytes: free,
          availableBytes: free,
          usedBytes: vol.usedBytes,
          totalFiles: 100_000,
          freeFiles: 80_000,
          availableFiles: 80_000,
        };
      }
      return hostBridge.nfs.getVolumeStat(volumeId);
    },
    getAcl: async (address: StorageAddress): Promise<NfsAcl> => {
      if (this.isDemoMode) return {};
      return hostBridge.nfs.getAcl(address);
    },
    setPosixMode: async (request: NfsSetPosixModeRequest): Promise<FileNode> => {
      if (this.isDemoMode) return this.demo.setPosixMode(request);
      return hostBridge.nfs.setPosixMode(request);
    },
    resolveSymlink: async (address: StorageAddress): Promise<NfsResolvedSymlink> => {
      if (this.isDemoMode) {
        const node = this.demo.getNode(address);
        return {
          volumeId: address.volumeId,
          linkPath: address.path,
          rawTarget: node.symlinkTarget ?? STORAGE_ROOT_PATH,
          targetPath: STORAGE_ROOT_PATH,
          targetNode: this.demo.getNode({ volumeId: address.volumeId, path: STORAGE_ROOT_PATH }),
        };
      }
      return hostBridge.nfs.resolveSymlink(address);
    },
    reconnect: async (volumeId: string): Promise<StorageVolume> => {
      if (this.isDemoMode) {
        const vol = this.demo.getVolume(volumeId);
        const remounted = this.demo.mountNfs({
          volumeId: vol.id,
          displayName: vol.name.replace(/\s*\(未挂载\)$/, ''),
          config: vol.nfsConfig ?? {
            host: '192.168.10.88',
            port: 2049,
            exportPath: '/srv/datasets',
            protocol: 'NFSv3 (TCP)',
            uid: 1000,
            gid: 1000,
            privilegedSourcePort: false,
            directoryCache: true,
            readOnly: false,
            authMode: 'AUTH_SYS',
          },
        });
        return { ...remounted, connectionState: 'connected', connectionError: undefined };
      }
      const result = await hostBridge.nfs.reconnect(volumeId);
      syncVolumeCategories([result]);
      return result;
    },
    checkHealth: async (volumeId?: string): Promise<StorageVolume[]> => {
      if (this.isDemoMode) {
        const list = this.demo.listVolumes('nfs');
        return volumeId ? list.filter((v) => v.id === volumeId) : list;
      }
      const result = await hostBridge.nfs.checkHealth(volumeId);
      syncVolumeCategories(result);
      return result;
    },
  };

  readonly diagnostics = {
    getLogInfo: async (): Promise<LogDiagnosticsInfo> => {
      if (this.isDemoMode || !hostBridge.isDesktopHost) {
        return {
          logDirectory: '%LOCALAPPDATA%\\Filer\\logs',
          retainedFileCount: 0,
          totalSizeBytes: 0,
          loggingEnabled: false,
        };
      }
      return hostBridge.diagnostics.getLogInfo();
    },
    openLogDirectory: async (): Promise<{ opened: boolean; logDirectory: string }> => {
      if (this.isDemoMode || !hostBridge.isDesktopHost) {
        throw new Error('仅 Windows 桌面客户端支持直接打开本地日志目录（%LOCALAPPDATA%\\Filer\\logs）');
      }
      return hostBridge.diagnostics.openLogDirectory();
    },
    reportClientError: async (report: ClientErrorReport): Promise<{ logged: boolean }> => {
      if (this.isDemoMode || !hostBridge.isDesktopHost) {
        return { logged: false };
      }
      try {
        return await hostBridge.diagnostics.reportClientError(report);
      } catch {
        return { logged: false };
      }
    },
  };

  readonly cloud = {
    googleDriveStatus: (volumeId: string, probe: boolean) =>
      this.isDemoMode ? Promise.resolve({ status: null }) : hostBridge.cloud.googleDriveStatus(volumeId, probe),
    signInAgain: (volumeId: string) =>
      this.isDemoMode ? Promise.resolve({ updated: false }) : hostBridge.cloud.signInAgain(volumeId),
    signInAndMount: async (presetId: string): Promise<{ volume?: StorageVolume | null }> => {
      if (this.isDemoMode) {
        const { presets } = await this.cloud.getPresets();
        const preset = presets.find((item) => item.id === presetId && item.usesBuiltInGateway);
        if (!preset) throw new Error('请选择要登录的云盘');
        if (preset.unavailableReason) throw new Error(preset.unavailableReason);
        return {
          volume: this.demo.mountCloud(preset.defaultDisplayName, {
            provider: 'WebDAV',
            endpoint: '',
            bucketOrRoot: `/${preset.id}`,
            account: '',
            syncMode: '直连挂载',
            readOnly: false,
            allowInsecureTls: false,
          }, preset.id === 'googledrive' ? 'uploadOnly' : 'readOnly'),
        };
      }
      return hostBridge.cloud.signInAndMount(presetId);
    },
    getPresets: async (): Promise<CloudPresetsResponse> => {
      if (this.isDemoMode) {
        return {
          webLoginSupported: true,
          presets: createCloudPresets(),
        };
      }
      return hostBridge.cloud.getPresets();
    },
    startWebLogin: async (request: CloudWebLoginRequest): Promise<CloudWebLoginResult> => {
      if (this.isDemoMode) {
        return {
          captured: true,
          cancelled: false,
          credentialKey: `demo-cred-${request.presetId || 'webdav'}`,
          accountHint: 'demo@cloud.local',
          hasBearerToken: true,
          hasCookie: true,
          cookieCount: 2,
          finalUrl: request.loginUrl,
          message: '登录成功',
        };
      }
      return hostBridge.cloud.startWebLogin(request);
    },
    testConnection: async (
      request: CloudTestConnectionRequest
    ): Promise<CloudTestConnectionResult> => {
      if (this.isDemoMode) {
        return {
          reachable: true,
          provider: request.config.provider || 'WebDAV',
          endpoint: request.config.endpoint,
          rootPath: request.config.bucketOrRoot || '/',
          totalBytes: 2 * 1024 * 1024 * 1024 * 1024,
          usedBytes: 320 * 1024 * 1024 * 1024,
          message: '连接测试通过',
        };
      }
      return hostBridge.cloud.testConnection(request);
    },
    mount: async (request: CloudMountRequest): Promise<StorageVolume> => {
      if (this.isDemoMode) {
        return this.demo.mountCloud(
          request.displayName || request.config.provider || '云盘',
          request.config
        );
      }
      return hostBridge.cloud.mount(request);
    },
    unmount: async (
      volumeId: string,
      removeSaved: boolean = false
    ): Promise<{ unmounted: boolean; volumeId: string }> => {
      if (this.isDemoMode) {
        return this.demo.unmountVolume(volumeId);
      }
      return hostBridge.cloud.unmount(volumeId, removeSaved);
    },
    reconnect: async (volumeId: string): Promise<StorageVolume> => {
      if (this.isDemoMode) {
        const vol = this.demo.getVolume(volumeId);
        return { ...vol, mounted: true, connectionState: 'connected' };
      }
      return hostBridge.cloud.reconnect(volumeId);
    },
    refreshQuota: async (volumeId: string): Promise<StorageVolume> => {
      if (this.isDemoMode) {
        return this.demo.getVolume(volumeId);
      }
      return hostBridge.cloud.refreshQuota(volumeId);
    },
    gateway: {
      getStatus: async (): Promise<CloudGatewayStatus> => {
        if (this.isDemoMode) {
          return {
            state: 'running',
            installed: true,
            running: true,
            engineName: 'OpenList',
            version: 'v4.2.10',
            binaryPath: 'gateway/openlist.exe',
            dataDirectory: 'gateway/data',
            port: 15244,
            endpoint: 'http://127.0.0.1:15244/dav',
            webUiUrl: 'http://127.0.0.1:15244/@manage/storages',
            managedCredentialKey: 'cloud:gateway:admin',
            autoStart: true,
            processId: 4242,
            errorMessage: null,
            updatedAtUtc: new Date().toISOString(),
          };
        }
        return hostBridge.cloud.gateway.getStatus();
      },
      install: async (): Promise<CloudGatewayStatus> => {
        if (this.isDemoMode) {
          return this.cloud.gateway.getStatus();
        }
        return hostBridge.cloud.gateway.install();
      },
      start: async (): Promise<CloudGatewayStatus> => {
        if (this.isDemoMode) {
          return this.cloud.gateway.getStatus();
        }
        return hostBridge.cloud.gateway.start();
      },
      stop: async (): Promise<CloudGatewayStatus> => {
        if (this.isDemoMode) {
          const current = await this.cloud.gateway.getStatus();
          return { ...current, state: 'stopped', running: false, processId: null };
        }
        return hostBridge.cloud.gateway.stop();
      },
      ensureRunning: async (autoInstall: boolean = true): Promise<CloudGatewayStatus> => {
        if (this.isDemoMode) {
          return this.cloud.gateway.getStatus();
        }
        return hostBridge.cloud.gateway.ensureRunning(autoInstall);
      },
    },
    mountDemo: (displayName: string, config: CloudMountConfig): StorageVolume => {
      return this.demo.mountCloud(displayName, config);
    },
    unmountDemo: (volumeId: string): { unmounted: boolean; volumeId: string } => {
      return this.demo.unmountVolume(volumeId);
    },
  };

  readonly transfer = {
    beginSubmission: async (): Promise<string | null> =>
      this.isDemoMode ? null : (await hostBridge.transfer.beginSubmission()).submissionId,
    endSubmission: async (submissionId: string): Promise<void> => {
      if (!this.isDemoMode) await hostBridge.transfer.endSubmission(submissionId);
    },
    enqueue: async (request: TransferEnqueueRequest): Promise<TransferTask> => {
      if (this.isDemoMode) return this.demo.enqueueTransfer(request);
      return hostBridge.transfer.enqueue(request);
    },
    list: async (): Promise<TransferTask[]> => {
      if (this.isDemoMode) return this.demo.listTransfers();
      return hostBridge.transfer.list();
    },
    get: async (taskId: string): Promise<TransferTask> => {
      if (this.isDemoMode) {
        const found = this.demo.listTransfers().find((t) => t.id === taskId);
        if (!found) throw new Error('找不到传输任务');
        return found;
      }
      return hostBridge.transfer.get(taskId);
    },
    cancel: async (taskId: string): Promise<TransferTask> => {
      if (this.isDemoMode) {
        const found = this.demo.listTransfers().find((t) => t.id === taskId);
        if (!found) throw new Error('找不到传输任务');
        return { ...found, status: 'cancelled', speedLabel: '已取消' };
      }
      return hostBridge.transfer.cancel(taskId);
    },
    retry: async (
      taskId: string,
      conflictResolution?: ConflictResolution
    ): Promise<TransferTask> => {
      if (this.isDemoMode) {
        const found = this.demo.listTransfers().find((t) => t.id === taskId);
        if (!found) throw new Error('找不到传输任务');
        return found;
      }
      return hostBridge.transfer.retry(taskId, conflictResolution);
    },
    clearCompleted: async (
      includeFailedAndCancelled: boolean = false
    ): Promise<{ cleared: number }> => {
      if (this.isDemoMode) return this.demo.clearCompletedTransfers();
      return hostBridge.transfer.clearCompleted(includeFailedAndCancelled);
    },
  };

  private getDemoConfig(): AppConfigSnapshot {
    const fallback: AppConfigSnapshot = {
      schemaVersion: 1,
      ui: {
        viewMode: 'list',
        sortField: 'name',
        sortDirection: 'asc',
        darkMode: false,
        sidebarCollapsed: false,
        sidebarSections: { favorites: false, local: false, cloud: false, nfs: false },
        inspectorOpen: true,
        showJunctions: false,
        showHiddenFiles: false,
        restoreTabsOnStartup: true,
        rememberWindowBounds: true,
        tray: { ...DEFAULT_TRAY_PREFERENCES },
      },
      savedNfsMounts: [],
      savedCloudMounts: [],
      favorites: [],
      recents: [],
      session: { tabs: [], activeTabIndex: 0 },
      credentials: [],
      recoveredFromCorruption: false,
    };

    if (typeof window === 'undefined') return fallback;
    try {
      const raw = window.localStorage.getItem('filer.demo.config.v1');
      if (!raw) return fallback;
      const parsed = JSON.parse(raw) as Partial<AppConfigSnapshot>;
      return {
        ...fallback,
        ...parsed,
        ui: {
          ...fallback.ui,
          ...(parsed.ui ?? {}),
          sidebarSections: {
            ...fallback.ui.sidebarSections,
            ...(parsed.ui?.sidebarSections ?? {}),
          },
          tray: normalizeTrayPreferences(parsed.ui?.tray, DEFAULT_TRAY_PREFERENCES),
        },
        session: {
          ...fallback.session,
          ...(parsed.session ?? {}),
        },
      };
    } catch {
      return fallback;
    }
  }

  private saveDemoConfig(next: AppConfigSnapshot): void {
    if (typeof window === 'undefined') return;
    try {
      window.localStorage.setItem('filer.demo.config.v1', JSON.stringify(next));
    } catch {
      // Ignore storage quota errors in demo mode.
    }
  }

  readonly config = {
    get: async (): Promise<AppConfigSnapshot> => {
      if (this.isDemoMode) return this.getDemoConfig();
      return hostBridge.appConfig.get();
    },
    updateUi: async (patch: UiPreferencesPatch): Promise<UiPreferences> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const appearanceTheme = patch.appearanceTheme ??
          (patch.darkMode === undefined ? current.ui.appearanceTheme : patch.darkMode ? 'dark' : 'light');
        const nextUi: UiPreferences = {
          ...current.ui,
          ...patch,
          appearanceTheme,
          darkMode: appearanceTheme ? appearanceTheme === 'dark' : current.ui.darkMode,
          sidebarSections: {
            ...current.ui.sidebarSections,
            ...(patch.sidebarSections ?? {}),
          },
          tray: patch.tray
            ? normalizeTrayPreferences(patch.tray, current.ui.tray ?? DEFAULT_TRAY_PREFERENCES)
            : current.ui.tray ?? { ...DEFAULT_TRAY_PREFERENCES },
        };
        this.saveDemoConfig({ ...current, ui: nextUi });
        return nextUi;
      }
      return hostBridge.appConfig.updateUi(patch);
    },
    updateUpdates: async (patch: UpdatePreferencesPatch): Promise<UpdatePreferences> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const prev = current.updates ?? { autoCheckOnStartup: true };
        const nextUpdates: UpdatePreferences = {
          autoCheckOnStartup: patch.autoCheckOnStartup ?? prev.autoCheckOnStartup,
          lastCheckedAtUtc: patch.lastCheckedAtUtc ?? prev.lastCheckedAtUtc,
          skippedVersion: patch.clearSkippedVersion
            ? null
            : patch.skippedVersion !== undefined
              ? patch.skippedVersion
              : prev.skippedVersion,
        };
        this.saveDemoConfig({ ...current, updates: nextUpdates });
        return nextUpdates;
      }
      return hostBridge.appConfig.updateUpdates(patch);
    },
    saveNfsMount: async (mount: SavedNfsMount): Promise<SavedNfsMount[]> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const filtered = current.savedNfsMounts.filter((m) => m.volumeId !== mount.volumeId);
        const nextMounts = [...filtered, mount];
        this.saveDemoConfig({ ...current, savedNfsMounts: nextMounts });
        return nextMounts;
      }
      return hostBridge.appConfig.saveNfsMount(mount);
    },
    removeNfsMount: async (
      volumeId: string
    ): Promise<{ removed: boolean; volumeId: string }> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const nextMounts = current.savedNfsMounts.filter((m) => m.volumeId !== volumeId);
        const removed = nextMounts.length !== current.savedNfsMounts.length;
        this.saveDemoConfig({ ...current, savedNfsMounts: nextMounts });
        return { removed, volumeId };
      }
      return hostBridge.appConfig.removeNfsMount(volumeId);
    },
    saveCloudMount: async (mount: SavedCloudMount): Promise<SavedCloudMount[]> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const existing = current.savedCloudMounts ?? [];
        const filtered = existing.filter((m) => m.volumeId !== mount.volumeId);
        const nextMounts = [...filtered, mount];
        this.saveDemoConfig({ ...current, savedCloudMounts: nextMounts });
        return nextMounts;
      }
      return hostBridge.appConfig.saveCloudMount(mount);
    },
    removeCloudMount: async (
      volumeId: string
    ): Promise<{ removed: boolean; volumeId: string }> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        const existing = current.savedCloudMounts ?? [];
        const nextMounts = existing.filter((m) => m.volumeId !== volumeId);
        const removed = nextMounts.length !== existing.length;
        this.saveDemoConfig({ ...current, savedCloudMounts: nextMounts });
        return { removed, volumeId };
      }
      return hostBridge.appConfig.removeCloudMount(volumeId);
    },
    setFavorites: async (entries: PersistedPathEntry[]): Promise<PersistedPathEntry[]> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        this.saveDemoConfig({ ...current, favorites: entries });
        return entries;
      }
      return hostBridge.appConfig.setFavorites(entries);
    },
    setRecents: async (entries: PersistedPathEntry[]): Promise<PersistedPathEntry[]> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        this.saveDemoConfig({ ...current, recents: entries.slice(0, 24) });
        return entries.slice(0, 24);
      }
      return hostBridge.appConfig.setRecents(entries);
    },
    updateSession: async (session: SessionState): Promise<SessionState> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        this.saveDemoConfig({ ...current, session });
        return session;
      }
      return hostBridge.appConfig.updateSession(session);
    },
    updateWindowBounds: async (bounds: WindowBounds | null): Promise<WindowBounds | null> => {
      if (this.isDemoMode) {
        const current = this.getDemoConfig();
        this.saveDemoConfig({ ...current, windowBounds: bounds ?? undefined });
        return bounds;
      }
      return hostBridge.appConfig.updateWindowBounds(bounds);
    },
    resolvePaths: async (entries: PersistedPathEntry[]): Promise<ResolvePersistedPathsResult> => {
      if (this.isDemoMode) {
        const valid: FileNode[] = [];
        const invalid: InvalidPersistedPath[] = [];
        for (const entry of entries) {
          try {
            const node = this.demo.getNode({ volumeId: entry.volumeId, path: entry.path });
            valid.push(node);
          } catch {
            invalid.push({
              entry,
              reason: 'not_found',
              message: '演示模式下找不到该路径',
            });
          }
        }
        return { valid, invalid };
      }
      return hostBridge.appConfig.resolvePaths(entries);
    },
    setCredential: async (
      key: string,
      secret: string,
      label?: string
    ): Promise<CredentialSummary> => {
      if (this.isDemoMode) {
        return {
          key,
          label,
          scheme: 'demo',
          updatedAtUtc: new Date().toISOString(),
        };
      }
      return hostBridge.appConfig.setCredential(key, secret, label);
    },
    hasCredential: async (key: string): Promise<{ key: string; exists: boolean }> => {
      if (this.isDemoMode) return { key, exists: false };
      return hostBridge.appConfig.hasCredential(key);
    },
    deleteCredential: async (key: string): Promise<{ key: string; deleted: boolean }> => {
      if (this.isDemoMode) return { key, deleted: false };
      return hostBridge.appConfig.deleteCredential(key);
    },
  };

  readonly updates = {
    confirmStartup: async (): Promise<UpdatePreferences> =>
      this.isDemoMode ? { autoCheckOnStartup: false } : hostBridge.updates.confirmStartup(),
    getStatus: async (): Promise<UpdateStatusSnapshot> => {
      if (this.isDemoMode) {
        const cfg = this.getDemoConfig();
        return {
          currentVersion: '1.0.1',
          installKind: 'portable',
          installScope: 'portable',
          preferences: cfg.updates ?? { autoCheckOnStartup: true },
          lastCheck: null,
          progress: {
            version: '',
            phase: 'idle',
            bytesReceived: 0,
            totalBytes: null,
            percent: 0,
            sha256Verified: false,
          },
        };
      }
      return hostBridge.updates.getStatus();
    },
    check: async (options?: { includeSkipped?: boolean }): Promise<UpdateCheckResult> => {
      if (this.isDemoMode) {
        return {
          currentVersion: '1.0.1',
          installKind: 'portable',
          installScope: 'portable',
          updateAvailable: false,
          isSkipped: false,
          checkedAtUtc: new Date().toISOString(),
          release: null,
          error: '演示模式下不支持检查在线更新。',
        };
      }
      return hostBridge.updates.check(options);
    },
    download: async (version?: string): Promise<UpdateDownloadResult> => {
      if (this.isDemoMode) {
        throw new Error('演示模式下不支持下载更新。');
      }
      return hostBridge.updates.download(version);
    },
    cancelDownload: async (): Promise<{ cancelled: boolean }> => {
      if (this.isDemoMode) return { cancelled: false };
      return hostBridge.updates.cancelDownload();
    },
    reveal: async (version: string): Promise<{ revealed: boolean }> => {
      if (this.isDemoMode) {
        throw new Error('演示模式下不支持显示更新安装包。');
      }
      return hostBridge.updates.reveal(version);
    },
    install: async (version?: string): Promise<UpdateInstallResult> => {
      if (this.isDemoMode) {
        throw new Error('演示模式下不支持安装更新。');
      }
      return hostBridge.updates.install(version);
    },
    openReleasePage: async (url?: string): Promise<{ opened: boolean; url: string }> => {
      const target = url || 'https://github.com/GaTTGeng/Filer/releases';
      if (this.isDemoMode) {
        window.open(target, '_blank', 'noopener,noreferrer');
        return { opened: true, url: target };
      }
      return hostBridge.updates.openReleasePage(url);
    },
  };
}

export const filerApi = new FilerApiService();
