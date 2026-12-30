import React, { useState, useMemo, useEffect, useLayoutEffect, useCallback, useRef } from 'react';
import {
  AppearanceTheme,
  BreadcrumbItem,
  ClipboardState,
  CloudMountRequest,
  CloseWindowAction,
  ConflictResolution,
  ContextMenuState,
  DirectoryErrorState,
  FileNode,
  FinderTab,
  NfsMountConfig,
  PersistedPathEntry,
  PersistedTab,
  RecycleBinInfo,
  RecycleBinItem,
  SavedCloudMount,
  SavedNfsMount,
  SidebarSectionCollapsed,
  SortDirection,
  SortField,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  SystemFolder,
  TransferTask,
  TrayActionEvent,
  TrayBalloonNotification,
  TrayPreferences,
  TrayPreferencesPatch,
  UiDensity,
  UpdateCheckResult,
  UpdateDownloadProgressEvent,
  ViewMode,
  VolumeConnectionState,
} from './types';
import { isVolumeReadOnly, findNonManageableSource, canManageEntries, entryRestriction, managedAccessHint } from './utils/volumeAccess';
import { formatAddress, parseAddress } from './utils/addressBar';
import { formatPosixOctal } from './utils/format';
import { Sidebar } from './components/Sidebar';
import { WindowHeader } from './components/WindowHeader';
import { FileViews } from './components/FileViews';
import type { FileSelectionHandle } from './components/useFileSelection';
import { compareFiles } from './utils/fileSort';
import type { NewFileTemplate } from './utils/newFileTemplates';
import { InspectorPanel } from './components/InspectorPanel';
import { QuickLookModal } from './components/QuickLookModal';
import { MountModal } from './components/MountModal';
import { GoogleDriveRecovery, useGoogleDriveRecovery } from './components/GoogleDriveRecovery';
import { ContextMenu } from './components/ContextMenu';
import { TransferPopover } from './components/TransferPopover';
import { PathStatusBar } from './components/PathStatusBar';
import { ConfirmDialog } from './components/ConfirmDialog';
import { ConflictDialog } from './components/ConflictDialog';
import { UpdateModal } from './components/UpdateModal';
import { canRestartUpdate, formatUpdateVersionForDisplay, withVerifiedDownload } from './utils/updates';
import { capturePageScreenshot } from './utils/pageScreenshot';
import { FeedbackModal } from './components/FeedbackModal';
import { SettingsCategory, SettingsModal } from './components/SettingsModal';
import {
  ResolvedCloseChoice,
  TrayClosePromptModal,
} from './components/TrayClosePromptModal';
import {
  TrayContextMenu,
  TrayContextMenuPosition,
} from './components/TrayContextMenu';
import { SystemTrayWidget } from './components/SystemTrayWidget';
import {
  ClosePromptReason,
  loadCachedTrayPreferences,
  normalizeTrayPreferences,
  saveCachedTrayPreferences,
  shouldShowClosePrompt,
} from './utils/tray';
import {
  BridgeRpcError,
  DirectoryChangedEvent,
  NfsConnectionStateChangedEvent,
  StorageVolumesChangedEvent,
  WindowStateSnapshot,
} from './bridge/hostBridge';
import {
  extractDirectoryError,
  filerApi,
  isAbortError,
} from './services/filerApi';
import {
  STORAGE_ROOT_PATH,
  combinePosixStoragePath,
  combineStoragePath,
  getParentStoragePath,
  getStorageAddressKey,
  getStorageFileName,
  getStoragePathSegments,
  isPosixVolume,
  normalizeStoragePath,
  parseStorageNodeId,
  storageAddressesEqual,
  syncVolumeCategories,
  toStorageNodeId,
} from './utils/storagePath';

const DEFAULT_INITIAL_TAB: FinderTab = {
  id: 'tab-1',
  location: { type: 'recents' },
  history: [{ type: 'recents' }],
  historyIndex: 0,
  selectedAddresses: [],
};

function locationsEqual(a: SpecialLocation, b: SpecialLocation): boolean {
  if (a.type !== b.type) return false;
  if (a.type === 'folder' && b.type === 'folder') {
    return storageAddressesEqual(a.address, b.address);
  }
  return true;
}

function getNodeAddress(node: FileNode): StorageAddress {
  return {
    volumeId: node.volumeId,
    path: node.path ?? STORAGE_ROOT_PATH,
  };
}

function isHiddenNode(node: FileNode): boolean {
  return !node.trashed && Boolean(node.isHidden || node.isSystem || node.name.startsWith('.'));
}

function matchesDropAddress(id: string, address: StorageAddress): boolean {
  const parsed = parseStorageNodeId(id);
  return parsed?.volumeId === address.volumeId &&
    parsed.path === address.path && id === `${address.volumeId}:${address.path}`;
}

function getVolumeRootAddress(vol: StorageVolume): StorageAddress {
  return {
    volumeId: vol.id,
    path: vol.rootPath ?? STORAGE_ROOT_PATH,
  };
}

function combineForVolume(
  basePath: string,
  segment: string,
  isNfs: boolean
): string {
  return isNfs
    ? combinePosixStoragePath(basePath, segment)
    : combineStoragePath(basePath, segment);
}

function isValidEntryNameForVolume(name: string, isNfs: boolean): boolean {
  if (!name || name === '.' || name === '..') return false;
  if (name.includes('/') || name.includes('\0')) return false;
  if (!isNfs && name.includes('\\')) return false;
  return true;
}

function isAddressWithinSubtree(
  candidate: StorageAddress,
  root: StorageAddress,
  isNfs: boolean
): boolean {
  if (candidate.volumeId !== root.volumeId) return false;
  const candPath = normalizeStoragePath(candidate.path, isNfs);
  const rootPath = normalizeStoragePath(root.path, isNfs);
  if (candPath === rootPath) return true;
  if (rootPath === STORAGE_ROOT_PATH) return true;
  return candPath.startsWith(`${rootPath}/`);
}

function rewriteAddressPrefix(
  candidate: StorageAddress,
  oldRoot: StorageAddress,
  newRoot: StorageAddress,
  oldIsNfs: boolean,
  newIsNfs: boolean
): StorageAddress {
  const candPath = normalizeStoragePath(candidate.path, oldIsNfs);
  const oldPath = normalizeStoragePath(oldRoot.path, oldIsNfs);
  const suffix = candPath.slice(oldPath.length);
  const nextPath =
    suffix.length === 0
      ? normalizeStoragePath(newRoot.path, newIsNfs)
      : normalizeStoragePath(
          newRoot.path === STORAGE_ROOT_PATH ? suffix : `${newRoot.path}${suffix}`,
          newIsNfs
        );
  return {
    volumeId: newRoot.volumeId,
    path: nextPath,
  };
}

function toPersistedPathEntry(node: FileNode): PersistedPathEntry {
  return {
    volumeId: node.volumeId,
    path: node.path ?? STORAGE_ROOT_PATH,
    displayName: node.name,
    kind: node.kind,
    updatedAtUtc: new Date().toISOString(),
  };
}

function getPersistedEntryKey(entry: Pick<PersistedPathEntry, 'volumeId' | 'path'>): string {
  return getStorageAddressKey({ volumeId: entry.volumeId, path: entry.path });
}

function toPersistedTab(location: SpecialLocation): PersistedTab {
  if (location.type === 'folder') {
    return {
      type: 'folder',
      volumeId: location.address.volumeId,
      path: location.address.path,
    };
  }
  return { type: location.type };
}

function fromPersistedTab(tab: PersistedTab): SpecialLocation {
  if (tab.type === 'folder' && tab.volumeId) {
    return {
      type: 'folder',
      address: {
        volumeId: tab.volumeId,
        path: tab.path || STORAGE_ROOT_PATH,
      },
    };
  }
  if (tab.type === 'favorites' || tab.type === 'trash' || tab.type === 'recents') {
    return { type: tab.type };
  }
  return { type: 'recents' };
}

function savedNfsToPlaceholderVolume(saved: SavedNfsMount): StorageVolume {
  const cleanName = saved.displayName.replace(/\s*\(未挂载\)$/, '');
  return {
    id: saved.volumeId,
    name: `${cleanName} (未挂载)`,
    subtitle: `${saved.config.host}:${saved.config.exportPath}`,
    category: 'nfs',
    rootFolderId: toStorageNodeId({ volumeId: saved.volumeId, path: STORAGE_ROOT_PATH }, true),
    rootPath: STORAGE_ROOT_PATH,
    mounted: false,
    readOnly: saved.config.readOnly,
    usedBytes: 0,
    totalBytes: 0,
    fileSystem: saved.config.protocol || 'NFSv3 (TCP)',
    nfsConfig: saved.config,
  };
}

function savedCloudToPlaceholderVolume(saved: SavedCloudMount): StorageVolume {
  const cleanName = saved.displayName.replace(/\s*\(未挂载\)$/, '');
  const managed = saved.credentialKey === 'cloud:gateway:admin';
  return {
    id: saved.volumeId,
    name: `${cleanName} (未挂载)`,
    subtitle: managed ? saved.config.syncMode : saved.config.account || saved.config.endpoint,
    category: 'cloud',
    rootFolderId: toStorageNodeId({ volumeId: saved.volumeId, path: STORAGE_ROOT_PATH }, false),
    rootPath: STORAGE_ROOT_PATH,
    mounted: false,
    readOnly: saved.config.readOnly,
    usedBytes: 0,
    totalBytes: 0,
    fileSystem: managed ? '云盘' : 'WebDAV',
    cloudConfig: saved.config,
  };
}

// Synthetic addresses are for selection only. Shell operations receive the
// opaque ID, never the original path or an address usable by storage.delete.
function recycleBinNode(item: RecycleBinItem): FileNode {
  const address = { volumeId: 'system-recycle-bin', path: '/' + item.id };
  const deleted = item.deletedAtUtc ?? '1970-01-01T00:00:00Z';
  return {
    ...address,
    id: toStorageNodeId(address),
    parentId: null,
    name: item.name,
    kind: item.isFolder ? 'folder' : 'binary',
    kindLabel: item.typeName || (item.isFolder ? '文件夹' : '文件'),
    sizeBytes: item.sizeBytes ?? 0,
    createdAt: deleted,
    modifiedAt: deleted,
    trashed: true,
    recycleBinItem: item,
  };
}

export const App: React.FC = () => {
  const isDesktopHost = filerApi.isDesktopHost;
  const isDemoMode = filerApi.isDemoMode;

  const [volumes, setVolumes] = useState<StorageVolume[]>([]);
  const [systemFolders, setSystemFolders] = useState<SystemFolder[]>([]);
  const [volumesLoading, setVolumesLoading] = useState<boolean>(true);
  const [refreshingDisks, setRefreshingDisks] = useState(false);
  const [checkingNfsId, setCheckingNfsId] = useState<string | null>(null);
  const checkingNfsRef = useRef<string | null>(null);
  const [bootstrapError, setBootstrapError] = useState<DirectoryErrorState | null>(null);

  const [files, setFiles] = useState<FileNode[]>([]);
  const filesRef = useRef(files);
  filesRef.current = files;
  const [starredNodes, setStarredNodes] = useState<Map<string, FileNode>>(() => new Map());
  const starredNodesRef = useRef<Map<string, FileNode>>(starredNodes);
  starredNodesRef.current = starredNodes;
  const [recentNodes, setRecentNodes] = useState<FileNode[]>([]);
  const [trashNodes, setTrashNodes] = useState<FileNode[]>([]);
  const [trashLoading, setTrashLoading] = useState(false);
  const [trashError, setTrashError] = useState<string | null>(null);
  const trashVisible = useRef(false);
  const trashGeneration = useRef(0);

  const [tabs, setTabs] = useState<FinderTab[]>([DEFAULT_INITIAL_TAB]);
  const [activeTabId, setActiveTabId] = useState<string>(DEFAULT_INITIAL_TAB.id);

  const [directoryLoading, setDirectoryLoading] = useState<boolean>(false);
  const [directoryRefreshing, setDirectoryRefreshing] = useState(false);
  const [directoryError, setDirectoryError] = useState<DirectoryErrorState | null>(null);
  const loadedFolderKeysRef = useRef<Set<string>>(new Set());
  const [loadedFolderKeys, setLoadedFolderKeys] = useState<Record<string, boolean>>({});
  const [expandedFolderLoading, setExpandedFolderLoading] = useState<Record<string, boolean>>({});
  const [expandedFolderErrors, setExpandedFolderErrors] = useState<
    Record<string, DirectoryErrorState>
  >({});
  const expandingFolderKeysRef = useRef<Map<string, number>>(new Map());
  const folderRequestGenerationRef = useRef<Map<string, number>>(new Map());
  const hasInitializedTabRef = useRef<boolean>(false);

  const [configHydrated, setConfigHydrated] = useState<boolean>(false);
  const [autoMountInProgress, setAutoMountInProgress] = useState<boolean>(false);
  const persistedFavoritesRef = useRef<PersistedPathEntry[]>([]);
  const persistedRecentsRef = useRef<PersistedPathEntry[]>([]);
  const favoritesRevisionRef = useRef<number>(0);
  const recentsRevisionRef = useRef<number>(0);
  const savedNfsMountsRef = useRef<SavedNfsMount[]>([]);
  const savedCloudMountsRef = useRef<SavedCloudMount[]>([]);
  const { driveIssue, checkDrive, clearDrive } = useGoogleDriveRecovery();
  const pendingAutoMountIdsRef = useRef<Set<string>>(new Set());
  const reconnectingVolumeIdsRef = useRef<Set<string>>(new Set());
  const nfsConnectionStatesRef = useRef<Map<string, VolumeConnectionState>>(new Map());
  const hasAutoMountedRef = useRef<boolean>(false);
  const [logDirectoryPath, setLogDirectoryPath] = useState<string | undefined>(undefined);

  const [posixUpdatingNodeId, setPosixUpdatingNodeId] = useState<string | null>(null);
  const [viewMode, setViewMode] = useState<ViewMode>('list');
  const [sortConfig, setSortConfig] = useState<{ field: SortField; direction: SortDirection }>({
    field: 'name',
    direction: 'asc',
  });
  const sortField = sortConfig.field;
  const sortDirection = sortConfig.direction;

  // Async backend search state
  const [searchQuery, setSearchQuery] = useState('');
  const [searchOpen, setSearchOpen] = useState(false);
  const [addressEditing, setAddressEditing] = useState(false);
  const [searchScope, setSearchScope] = useState<'current' | 'all'>('current');
  const [searchResults, setSearchResults] = useState<FileNode[]>([]);
  const [searchLoading, setSearchLoading] = useState(false);
  const [searchTruncated, setSearchTruncated] = useState(false);
  const [searchError, setSearchError] = useState<DirectoryErrorState | null>(null);
  const [searchRetryNonce, setSearchRetryNonce] = useState(0);

  const [sidebarCollapsed, setSidebarCollapsed] = useState(false);
  const [sidebarSections, setSidebarSections] = useState<SidebarSectionCollapsed>({
    favorites: false,
    local: false,
    cloud: false,
    nfs: false,
  });
  const [inspectorOpen, setInspectorOpen] = useState(true);
  const [showJunctions, setShowJunctions] = useState(false);
  const [showHiddenFiles, setShowHiddenFiles] = useState(false);
  const showHiddenRef = useRef(showHiddenFiles);
  showHiddenRef.current = showHiddenFiles;
  const [isCompactInspectorViewport, setIsCompactInspectorViewport] = useState(
    () => typeof window !== 'undefined' && window.innerWidth < 1080
  );
  const [appearanceTheme, setAppearanceTheme] = useState<AppearanceTheme>(() => {
    try {
      const saved = window.localStorage.getItem('filer:appearance-theme');
      if (saved === 'light' || saved === 'dark' || saved === 'glass') return saved;
    } catch {
      // Ignore storage access restrictions
    }
    return 'light';
  });
  const darkMode = appearanceTheme === 'dark';
  const [uiDensity, setUiDensity] = useState<UiDensity>(() => {
    try {
      const saved = window.localStorage.getItem('filer:ui-density');
      if (saved === 'comfortable' || saved === 'compact') return saved;
    } catch {
      // Ignore storage access restrictions
    }
    return 'comfortable';
  });
  const [settingsModalOpen, setSettingsModalOpen] = useState(false);
  const [settingsInitialCategory, setSettingsInitialCategory] = useState<SettingsCategory>('general');
  const [restoreTabsOnStartup, setRestoreTabsOnStartup] = useState(true);
  const [rememberWindowBounds, setRememberWindowBounds] = useState(true);
  const [trayPreferences, setTrayPreferences] = useState<TrayPreferences>(() =>
    loadCachedTrayPreferences()
  );
  const trayPreferencesRef = useRef<TrayPreferences>(trayPreferences);
  trayPreferencesRef.current = trayPreferences;
  const [windowHiddenToTray, setWindowHiddenToTray] = useState(false);
  const windowHiddenToTrayRef = useRef(windowHiddenToTray);
  windowHiddenToTrayRef.current = windowHiddenToTray;
  const [appExitedInBrowser, setAppExitedInBrowser] = useState(false);
  const [trayClosePrompt, setTrayClosePrompt] = useState<{
    reason: ClosePromptReason;
  } | null>(null);
  const [trayContextMenu, setTrayContextMenu] = useState<TrayContextMenuPosition | null>(null);
  const [trayBalloons, setTrayBalloons] = useState<TrayBalloonNotification[]>([]);
  const trayBalloonTimersRef = useRef<Map<string, number>>(new Map());
  const [autoCheckUpdates, setAutoCheckUpdates] = useState(true);
  const [previewUpdatesEnabled, setPreviewUpdatesEnabled] = useState(false);
  const [pendingStableReturn, setPendingStableReturn] = useState(false);
  const updateGeneration = useRef(0);
  const updateBusy = useRef(false);
  const channelWrites = useRef<Promise<void>>(Promise.resolve());
  const [appVersion, setAppVersion] = useState('1.0.1');
  const appVersionRef = useRef(appVersion);
  appVersionRef.current = appVersion;
  const [updateModalOpen, setUpdateModalOpen] = useState(false);
  const [feedbackModalOpen, setFeedbackModalOpen] = useState(false);
  const [feedbackInitialAttachments, setFeedbackInitialAttachments] = useState<File[]>([]);
  const [feedbackInitialError, setFeedbackInitialError] = useState('');
  const capturingFeedbackScreenshotRef = useRef(false);
  const [checkingForUpdates, setCheckingForUpdates] = useState(false);
  const [updateCheckResult, setUpdateCheckResult] = useState<UpdateCheckResult | null>(null);
  const [updateProgress, setUpdateProgress] = useState<UpdateDownloadProgressEvent | null>(null);
  const [updateActionError, setUpdateActionError] = useState<string | null>(null);
  const hasRunStartupUpdateCheckRef = useRef(false);
  const [isMaximized, setIsMaximized] = useState(false);

  useEffect(() => {
    const handleResize = () => {
      setIsCompactInspectorViewport(window.innerWidth < 1080);
    };
    handleResize();
    window.addEventListener('resize', handleResize);
    return () => window.removeEventListener('resize', handleResize);
  }, []);

  const [renamingId, setRenamingId] = useState<string | null>(null);
  const [draggingIds, setDraggingIds] = useState<string[]>([]);
  const [clipboard, setClipboard] = useState<ClipboardState | null>(null);
  const [quickLookId, setQuickLookId] = useState<string | null>(null);
  const [contextMenu, setContextMenu] = useState<ContextMenuState | null>(null);
  const [mountModal, setMountModal] = useState<{
    tab: 'nfs' | 'cloud';
    editingNfs?: SavedNfsMount;
  } | null>(null);
  const mountModalOpen = mountModal !== null;
  const editingNfs = mountModal?.editingNfs;
  const [transfers, setTransfers] = useState<TransferTask[]>([]);
  const [transferPopoverOpen, setTransferPopoverOpen] = useState(false);
  const [toastMessage, setToastMessage] = useState<string | null>(null);
  const [recycleBinInfo, setRecycleBinInfo] = useState<RecycleBinInfo | null>(null);
  const [confirmDialog, setConfirmDialog] = useState<{
    title: string;
    description: string;
    details?: string[];
    confirmLabel: string;
    destructive?: boolean;
    onConfirm: () => Promise<void> | void;
  } | null>(null);
  const [confirmBusy, setConfirmBusy] = useState(false);
  const [conflictPrompt, setConflictPrompt] = useState<{
    mode: 'copy' | 'cut';
    itemName: string;
    targetFolderName: string;
    remainingCount: number;
    resolve: (
      choice: { resolution: Exclude<ConflictResolution, 'fail'>; applyToAll: boolean } | null
    ) => void;
  } | null>(null);

  const volumesRef = useRef<StorageVolume[]>(volumes);
  volumesRef.current = volumes;
  syncVolumeCategories(volumes);

  const showToast = useCallback((msg: string) => {
    setToastMessage(msg);
  }, []);

  const recordRecentNode = useCallback((node: FileNode) => {
    if (node.kind === 'folder' || node.trashed) return;
    setRecentNodes((prev) => {
      const filtered = prev.filter((item) => item.id !== node.id);
      return [node, ...filtered].slice(0, 24);
    });

    const entry = toPersistedPathEntry(node);
    const entryKey = getPersistedEntryKey(entry);
    const nextPersisted = [
      entry,
      ...persistedRecentsRef.current.filter((item) => getPersistedEntryKey(item) !== entryKey),
    ].slice(0, 24);
    persistedRecentsRef.current = nextPersisted;
    recentsRevisionRef.current += 1;
    void filerApi.config.setRecents(nextPersisted).catch(() => {});
  }, []);

  const clearVirtualSelection = useCallback((type: 'favorites' | 'recents', id?: string) => {
    setTabs((prev) => prev.map((tab) => {
      if (tab.location.type !== type) return tab;
      const selectedAddresses = id
        ? tab.selectedAddresses.filter((addr) => getStorageAddressKey(addr) !== id)
        : [];
      return { ...tab, selectedAddresses };
    }));
  }, []);

  const removeRecent = useCallback((node?: FileNode) => {
    const previous = persistedRecentsRef.current;
    const next = node ? previous.filter((entry) => getPersistedEntryKey(entry) !== node.id) : [];
    const revision = ++recentsRevisionRef.current;
    persistedRecentsRef.current = next;
    setRecentNodes((prev) => node ? prev.filter((item) => item.id !== node.id) : []);
    clearVirtualSelection('recents', node?.id);
    void filerApi.config.setRecents(next).catch(() => {
      if (recentsRevisionRef.current !== revision) return;
      persistedRecentsRef.current = previous;
      recentsRevisionRef.current++;
      setRecentNodes(recentNodes);
      showToast('未能保存最近使用记录，请重试。');
    });
  }, [clearVirtualSelection, recentNodes, showToast]);

  const isNfsVolume = useCallback((volumeId?: string | null): boolean => {
    if (!volumeId) return false;
    const vol = volumesRef.current.find((v) => v.id === volumeId);
    if (vol) return vol.category === 'nfs';
    return isPosixVolume(volumeId);
  }, []);

  const isLocalVolume = useCallback((volumeId?: string | null): boolean => {
    if (!volumeId) return false;
    const vol = volumesRef.current.find((v) => v.id === volumeId);
    if (vol) return vol.category === 'local';
    return volumeId.startsWith('vol-local-');
  }, []);

  const isCloudVolume = useCallback((volumeId?: string | null): boolean => {
    if (!volumeId) return false;
    const vol = volumesRef.current.find((v) => v.id === volumeId);
    if (vol) return vol.category === 'cloud';
    return volumeId.startsWith('vol-cloud-');
  }, []);

  const refreshRecycleBinInfo = useCallback(async () => {
    const generation = ++trashGeneration.current;
    const loadItems = isDesktopHost && trashVisible.current;
    setTrashLoading(loadItems);
    setTrashError(null);
    try {
      const info = await filerApi.storage.getRecycleBinInfo();
      if (generation !== trashGeneration.current) return;
      setRecycleBinInfo(info);
      if (isDemoMode) {
        setTrashNodes(filerApi.storage.listDemoTrash());
      } else if (loadItems && info.supported) {
        const entries = await filerApi.storage.listRecycleBinItems();
        if (generation !== trashGeneration.current) return;
        const nodes = entries.map(recycleBinNode);
        setTrashNodes(nodes);
        setRecycleBinInfo({ ...info, itemCount: entries.length });
        const valid = new Set(nodes.map((node) => node.id));
        setTabs((prev) => prev.map((tab) => {
          if (tab.location.type !== 'trash') return tab;
          const remaining = tab.selectedAddresses.filter((a) => valid.has(getStorageAddressKey(a)));
          return remaining.length === tab.selectedAddresses.length ? tab : { ...tab, selectedAddresses: remaining };
        }));
      } else if (loadItems) {
        setTrashNodes([]);
        setTrashError('当前系统不支持查看回收站明细。');
      }
    } catch (err) {
      if (generation === trashGeneration.current && loadItems) {
        setTrashNodes([]);
        setTrashError(err instanceof Error ? err.message : '无法读取回收站明细，请刷新或打开系统回收站。');
      }
    } finally {
      if (generation === trashGeneration.current) setTrashLoading(false);
    }
  }, [isDesktopHost, isDemoMode]);

  useEffect(() => {
    if (!toastMessage) return;
    const t = setTimeout(() => setToastMessage(null), 2600);
    return () => clearTimeout(t);
  }, [toastMessage]);

  useEffect(() => {
    document.documentElement.classList.toggle('dark', appearanceTheme === 'dark');
    document.documentElement.classList.toggle('glass', appearanceTheme === 'glass');
    document.documentElement.classList.toggle('desktop-host', isDesktopHost);
    try {
      window.localStorage.setItem('filer:appearance-theme', appearanceTheme);
    } catch {
      // Ignore storage access restrictions
    }
  }, [appearanceTheme, isDesktopHost]);

  useEffect(() => {
    try {
      window.localStorage.setItem('filer:ui-density', uiDensity);
    } catch {
      // Ignore storage access restrictions
    }
  }, [uiDensity]);

  const resolvePersistedIndexes = useCallback(
    async (notifyPruned: boolean) => {
      const favEntries = persistedFavoritesRef.current;
      const favRevAtStart = favoritesRevisionRef.current;
      const recentEntries = persistedRecentsRef.current;
      const recentsRevAtStart = recentsRevisionRef.current;

      let prunedCount = 0;

      if (favEntries.length > 0) {
        try {
          const favResult = await filerApi.config.resolvePaths(favEntries);
          // Reject stale responses if favorites changed (star/unstar/rename/move/delete) while awaiting resolution.
          if (favoritesRevisionRef.current === favRevAtStart) {
            const nextMap = new Map<string, FileNode>();
            for (const node of favResult.valid) {
              nextMap.set(node.id, { ...node, starred: true });
            }
            setStarredNodes(nextMap);

            const starredIds = new Set(nextMap.keys());
            setFiles((prev) =>
              prev.map((f) =>
                starredIds.has(f.id) ? (f.starred ? f : { ...f, starred: true }) : f
              )
            );

            const notFoundKeys = new Set(
              favResult.invalid
                .filter((item) => item.reason === 'not_found')
                .map((item) => getPersistedEntryKey(item.entry))
            );
            if (notFoundKeys.size > 0) {
              prunedCount += notFoundKeys.size;
              const cleaned = persistedFavoritesRef.current.filter(
                (entry) => !notFoundKeys.has(getPersistedEntryKey(entry))
              );
              persistedFavoritesRef.current = cleaned;
              favoritesRevisionRef.current += 1;
              void filerApi.config.setFavorites(cleaned).catch(() => {});
            }
          }
        } catch {
          // Gracefully ignore transient resolution failures.
        }
      }

      if (recentEntries.length > 0) {
        try {
          const recentResult = await filerApi.config.resolvePaths(recentEntries);
          // Reject stale responses if recents changed while awaiting resolution.
          if (recentsRevisionRef.current === recentsRevAtStart) {
            const starredMap = starredNodesRef.current;
            setRecentNodes(
              recentResult.valid.map((node) => ({
                ...node,
                starred: starredMap.has(node.id) ? true : node.starred,
              }))
            );

            const notFoundKeys = new Set(
              recentResult.invalid
                .filter((item) => item.reason === 'not_found')
                .map((item) => getPersistedEntryKey(item.entry))
            );
            if (notFoundKeys.size > 0) {
              prunedCount += notFoundKeys.size;
              const cleaned = persistedRecentsRef.current.filter(
                (entry) => !notFoundKeys.has(getPersistedEntryKey(entry))
              );
              persistedRecentsRef.current = cleaned;
              recentsRevisionRef.current += 1;
              void filerApi.config.setRecents(cleaned).catch(() => {});
            }
          }
        } catch {
          // Gracefully ignore transient resolution failures.
        }
      }

      if (notifyPruned && prunedCount > 0) {
        showToast(`已跳过并清理 ${prunedCount} 条已失效的收藏/最近路径`);
      }
    },
    [showToast]
  );

  const syncAllVolumes = useCallback(
    async (isInitialLoad: boolean, { refreshLocal = false }: { refreshLocal?: boolean } = {}) => {
      if (isInitialLoad) {
        setVolumesLoading(true);
      }

      try {
        const [listed, folders, loadedConfig] = await Promise.all([
          refreshLocal ? filerApi.storage.refreshLocalVolumes() : filerApi.storage.listVolumes(),
          filerApi.storage.listSystemFolders(),
          isInitialLoad ? filerApi.config.get().catch(() => null) : Promise.resolve(null),
        ]);

        // Disk discovery returns only locals. Keep live remote mounts and saved
        // placeholders, then use the normal tab, cache and selection reconciliation.
        const allVolumes = refreshLocal
          ? [...listed, ...volumesRef.current.filter((v) => v.category !== 'local')]
          : listed;

        setBootstrapError(null);
        setSystemFolders(folders);

        if (isInitialLoad && loadedConfig) {
          const ui = loadedConfig.ui;
          setViewMode(ui.viewMode);
          setSortConfig({ field: ui.sortField, direction: ui.sortDirection });
          // Older snapshots stored only darkMode; keep their WebView-only glass/density choices.
          setAppearanceTheme((prev) => ui.appearanceTheme ?? (ui.darkMode ? 'dark' : prev === 'glass' ? 'glass' : 'light'));
          setUiDensity((prev) => ui.uiDensity ?? prev);
          setSidebarCollapsed(ui.sidebarCollapsed);
          setSidebarSections(ui.sidebarSections);
          setInspectorOpen(ui.inspectorOpen);
          setShowJunctions(ui.showJunctions ?? false);
          setShowHiddenFiles(ui.showHiddenFiles ?? false);
          setRestoreTabsOnStartup(ui.restoreTabsOnStartup);
          setRememberWindowBounds(ui.rememberWindowBounds);
          if (ui.tray) {
            const hydratedTray = normalizeTrayPreferences(ui.tray);
            trayPreferencesRef.current = hydratedTray;
            setTrayPreferences(hydratedTray);
            saveCachedTrayPreferences(hydratedTray);
          }
          if (loadedConfig.updates) {
            setAutoCheckUpdates(loadedConfig.updates.autoCheckOnStartup);
            if (updateGeneration.current === 0) {
              setPreviewUpdatesEnabled(Boolean(loadedConfig.updates.previewEnabled));
              setPendingStableReturn(Boolean(loadedConfig.updates.stableReturnAfterUtc));
            }
          }

          persistedFavoritesRef.current = loadedConfig.favorites ?? [];
          persistedRecentsRef.current = loadedConfig.recents ?? [];
          savedNfsMountsRef.current = loadedConfig.savedNfsMounts ?? [];
          savedCloudMountsRef.current = loadedConfig.savedCloudMounts ?? [];

          if (loadedConfig.recoveredFromCorruption && loadedConfig.warningMessage) {
            showToast(loadedConfig.warningMessage);
          }
        }

        const activeIds = new Set(allVolumes.map((v) => v.id));
        const savedNfsList = savedNfsMountsRef.current;
        const savedCloudList = savedCloudMountsRef.current;

        for (const vol of allVolumes) {
          if (vol.category === 'nfs' && !reconnectingVolumeIdsRef.current.has(vol.id)) {
            nfsConnectionStatesRef.current.set(
              vol.id,
              vol.connectionState ?? (vol.mounted ? 'connected' : 'disconnected')
            );
          }
        }
        for (const trackedId of Array.from(nfsConnectionStatesRef.current.keys())) {
          if (!activeIds.has(trackedId) && !reconnectingVolumeIdsRef.current.has(trackedId)) {
            nfsConnectionStatesRef.current.delete(trackedId);
          }
        }

        setVolumes((prev) => {
          // Keep unmounted NFS & Cloud placeholders (both from previous runtime state and persisted config)
          // so the user can one-click remount them.
          const placeholderById = new Map<string, StorageVolume>();
          for (const saved of savedNfsList) {
            if (!activeIds.has(saved.volumeId)) {
              placeholderById.set(saved.volumeId, savedNfsToPlaceholderVolume(saved));
            }
          }
          for (const saved of savedCloudList) {
            if (!activeIds.has(saved.volumeId)) {
              placeholderById.set(saved.volumeId, savedCloudToPlaceholderVolume(saved));
            }
          }
          for (const v of prev) {
            if (
              (v.category === 'nfs' || v.category === 'cloud') &&
              !activeIds.has(v.id) &&
              !placeholderById.has(v.id)
            ) {
              placeholderById.set(v.id, {
                ...v,
                mounted: false,
                name: v.name.endsWith(' (未挂载)') ? v.name : `${v.name} (未挂载)`,
              });
            }
          }
          // Demo mode can return unmounted volumes alongside live providers.
          const listed = allVolumes.map((v) => {
            if (v.category !== 'nfs' || v.mounted || v.traySuspended) return v;
            const saved = savedNfsList.find((m) => m.volumeId === v.id);
            return saved ? savedNfsToPlaceholderVolume(saved) : v;
          });
          return [...listed, ...placeholderById.values()];
        });

        // Drop cached nodes and selections belonging to volumes that are no longer registered.
        const droppedKeys: string[] = [];
        for (const cachedKey of Array.from(loadedFolderKeysRef.current)) {
          const parsed = parseStorageNodeId(cachedKey);
          if (parsed && !activeIds.has(parsed.volumeId)) {
            loadedFolderKeysRef.current.delete(cachedKey);
            droppedKeys.push(cachedKey);
          }
        }
        const droppedPendingKeys: string[] = [];
        for (const pendingKey of Array.from(folderRequestGenerationRef.current.keys())) {
          const parsed = parseStorageNodeId(pendingKey);
          if (parsed && !activeIds.has(parsed.volumeId)) {
            folderRequestGenerationRef.current.set(
              pendingKey,
              (folderRequestGenerationRef.current.get(pendingKey) ?? 0) + 1
            );
            expandingFolderKeysRef.current.delete(pendingKey);
            droppedPendingKeys.push(pendingKey);
          }
        }
        if (droppedPendingKeys.length > 0) {
          setExpandedFolderLoading((prev) => {
            const next = { ...prev };
            let changed = false;
            for (const key of droppedPendingKeys) {
              if (key in next) {
                delete next[key];
                changed = true;
              }
            }
            return changed ? next : prev;
          });
        }
        if (droppedKeys.length > 0) {
          setLoadedFolderKeys((prev) => {
            const next = { ...prev };
            let changed = false;
            for (const key of droppedKeys) {
              if (key in next) {
                delete next[key];
                changed = true;
              }
            }
            return changed ? next : prev;
          });
        }
        setExpandedFolderErrors((prev) => {
          const entries = Object.entries(prev);
          if (entries.length === 0) return prev;
          const next: Record<string, DirectoryErrorState> = {};
          let changed = false;
          for (const [key, err] of entries) {
            const parsed = parseStorageNodeId(key);
            if (parsed && !activeIds.has(parsed.volumeId)) {
              changed = true;
            } else {
              next[key] = err;
            }
          }
          return changed ? next : prev;
        });

        setFiles((prev) => prev.filter((n) => activeIds.has(n.volumeId)));
        setSearchResults((prev) => {
          const filtered = prev.filter((n) => activeIds.has(n.volumeId));
          return filtered.length === prev.length ? prev : filtered;
        });
        setRecentNodes((prev) => {
          const filtered = prev.filter((n) => activeIds.has(n.volumeId));
          return filtered.length === prev.length ? prev : filtered;
        });
        setStarredNodes((prev) => {
          if (prev.size === 0) return prev;
          let changed = false;
          const next = new Map<string, FileNode>();
          for (const [key, node] of prev.entries()) {
            if (activeIds.has(node.volumeId)) {
              next.set(key, node);
            } else {
              changed = true;
            }
          }
          return changed ? next : prev;
        });
        setQuickLookId((prev) => {
          if (!prev) return prev;
          const parsed = parseStorageNodeId(prev);
          return parsed && !activeIds.has(parsed.volumeId) ? null : prev;
        });
        setClipboard((prev) => {
          if (!prev) return prev;
          const remaining = prev.items.filter((addr) => activeIds.has(addr.volumeId));
          if (remaining.length === prev.items.length) return prev;
          return remaining.length > 0
            ? { ...prev, items: remaining, sourceVolumeId: remaining[0].volumeId }
            : null;
        });

        const firstMounted =
          allVolumes.find((v) => v.category === 'local' && v.mounted) ??
          allVolumes.find((v) => v.mounted) ??
          allVolumes[0];

        const defaultLocation: SpecialLocation | null = firstMounted
          ? {
              type: 'folder',
              address: getVolumeRootAddress(firstMounted),
            }
          : null;

        const initialAutoMountTargets =
          isInitialLoad && !hasAutoMountedRef.current && savedNfsList.length > 0
            ? savedNfsList.filter((m) => m.autoMount && !activeIds.has(m.volumeId))
            : [];
        const initialCloudAutoMountTargets =
          isInitialLoad && !hasAutoMountedRef.current && savedCloudList.length > 0
            ? savedCloudList.filter((m) => m.autoMount && !activeIds.has(m.volumeId))
            : [];

        if (initialAutoMountTargets.length > 0 || initialCloudAutoMountTargets.length > 0) {
          for (const saved of initialAutoMountTargets) {
            pendingAutoMountIdsRef.current.add(saved.volumeId);
          }
          for (const saved of initialCloudAutoMountTargets) {
            pendingAutoMountIdsRef.current.add(saved.volumeId);
          }
          setAutoMountInProgress(true);
        }

        if (!hasInitializedTabRef.current) {
          const savedTabs = loadedConfig?.ui.restoreTabsOnStartup
            ? loadedConfig.session.tabs
            : [];

          if (savedTabs && savedTabs.length > 0) {
            const knownVolumeIds = new Set([
              ...activeIds,
              ...savedNfsList.map((m) => m.volumeId),
              ...savedCloudList.map((m) => m.volumeId),
            ]);
            const restoredTabs: FinderTab[] = savedTabs.map((savedTab, idx) => {
              let loc = fromPersistedTab(savedTab);
              if (
                loc.type === 'folder' &&
                !knownVolumeIds.has(loc.address.volumeId) &&
                defaultLocation
              ) {
                loc = defaultLocation;
              }
              return {
                id: `tab-${idx + 1}`,
                location: loc,
                history: [loc],
                historyIndex: 0,
                selectedAddresses: [],
              };
            });

            const activeIdx = Math.min(
              Math.max(loadedConfig?.session.activeTabIndex ?? 0, 0),
              restoredTabs.length - 1
            );
            hasInitializedTabRef.current = true;
            setTabs(restoredTabs);
            setActiveTabId(restoredTabs[activeIdx].id);
          } else if (defaultLocation) {
            hasInitializedTabRef.current = true;
            setTabs([
              {
                id: 'tab-1',
                location: defaultLocation,
                history: [defaultLocation],
                historyIndex: 0,
                selectedAddresses: [],
              },
            ]);
            setActiveTabId('tab-1');
          }
        } else if (defaultLocation) {
          // Redirect tabs pointing to a removed volume and prune removed-volume selections.
          setTabs((prev) =>
            prev.map((tab) => {
              const remainingSelected = tab.selectedAddresses.filter((addr) =>
                activeIds.has(addr.volumeId)
              );
              if (tab.location.type !== 'folder') {
                return remainingSelected.length === tab.selectedAddresses.length
                  ? tab
                  : { ...tab, selectedAddresses: remainingSelected };
              }
              const volId = tab.location.address.volumeId;
              const stillMountedOrPending =
                allVolumes.some((v) => v.id === volId && (v.mounted || v.traySuspended || v.category === 'nfs')) ||
                pendingAutoMountIdsRef.current.has(volId) ||
                reconnectingVolumeIdsRef.current.has(volId);
              if (stillMountedOrPending) {
                return remainingSelected.length === tab.selectedAddresses.length
                  ? tab
                  : { ...tab, selectedAddresses: remainingSelected };
              }
              return {
                ...tab,
                location: defaultLocation,
                history: [defaultLocation],
                historyIndex: 0,
                selectedAddresses: [],
              };
            })
          );
        } else {
          setTabs((prev) =>
            prev.map((tab) => {
              const remainingSelected = tab.selectedAddresses.filter((addr) =>
                activeIds.has(addr.volumeId)
              );
              return remainingSelected.length === tab.selectedAddresses.length
                ? tab
                : { ...tab, selectedAddresses: remainingSelected };
            })
          );
        }

        if (isInitialLoad) {
          setConfigHydrated(true);
        }

        if (!refreshLocal && (
          persistedFavoritesRef.current.length > 0 ||
          persistedRecentsRef.current.length > 0
        )) {
          void resolvePersistedIndexes(isInitialLoad);
        }

        // Auto-mount saved NFS shares in the background on initial startup without blocking UI.
        if (
          isInitialLoad &&
          !hasAutoMountedRef.current &&
          (savedNfsList.length > 0 || savedCloudList.length > 0)
        ) {
          hasAutoMountedRef.current = true;
          if (initialAutoMountTargets.length > 0 || initialCloudAutoMountTargets.length > 0) {
            void (async () => {
              let failedCount = 0;
              try {
                for (const saved of initialAutoMountTargets) {
                  try {
                    await filerApi.nfs.mount({
                      volumeId: saved.volumeId,
                      displayName: saved.displayName.replace(/\s*\(未挂载\)$/, ''),
                      config: saved.config,
                    });
                  } catch {
                    failedCount++;
                  } finally {
                    pendingAutoMountIdsRef.current.delete(saved.volumeId);
                  }
                }
                for (const saved of initialCloudAutoMountTargets) {
                  try {
                    await filerApi.cloud.reconnect(saved.volumeId);
                  } catch {
                    failedCount++;
                    checkDrive(saved.volumeId, false);
                  } finally {
                    pendingAutoMountIdsRef.current.delete(saved.volumeId);
                  }
                }
              } finally {
                pendingAutoMountIdsRef.current.clear();
                setAutoMountInProgress(false);
              }

              await syncAllVolumes(false);
              if (failedCount > 0) {
                showToast(`${failedCount} 个已保存的挂载暂不可达，可在侧边栏手动重新挂载`);
              }
            })();
          }
        }
        return allVolumes;
      } catch (err: unknown) {
        if (refreshLocal) showToast(extractDirectoryError(err, '刷新磁盘失败').message);
        if (isInitialLoad) {
          setBootstrapError(extractDirectoryError(err, '无法连接到后端存储服务'));
        }
      } finally {
        if (isInitialLoad) {
          setVolumesLoading(false);
        }
      }
    },
    [resolvePersistedIndexes, showToast, checkDrive]
  );

  // Closing (or restarting) can happen before the debounce timer fires.
  const flushUiPreferences = useRef<(() => Promise<unknown>) | null>(null);
  useEffect(() => {
    if (!configHydrated) return;
    let pending: Promise<unknown> | undefined;
    const save = () => {
      window.clearTimeout(timer);
      if (!pending) {
        pending = filerApi.config.updateUi({
          viewMode,
          sortField,
          sortDirection,
          darkMode,
          appearanceTheme,
          uiDensity,
          sidebarCollapsed,
          sidebarSections,
          inspectorOpen,
          showJunctions,
          showHiddenFiles,
          restoreTabsOnStartup,
          rememberWindowBounds,
          tray: trayPreferencesRef.current,
        });
        void pending.then(
          () => { if (flushUiPreferences.current === save) flushUiPreferences.current = null; },
          () => { pending = undefined; }
        );
      }
      return pending;
    };
    const timer = window.setTimeout(save, 150);
    flushUiPreferences.current = save;
    return () => {
      window.clearTimeout(timer);
      flushUiPreferences.current = null;
    };
  }, [
    configHydrated,
    viewMode,
    sortField,
    sortDirection,
    darkMode,
    appearanceTheme,
    uiDensity,
    sidebarCollapsed,
    sidebarSections,
    inspectorOpen,
    showJunctions,
    showHiddenFiles,
    restoreTabsOnStartup,
    rememberWindowBounds,
    trayPreferences,
  ]);

  // Keep the latest hydrated session available even while a download is in flight.
  const backgroundUpdateTrial = window.__FILER_HOST__?.backgroundUpdateTrial === true;
  const waitingToRestart = updateProgress?.phase === 'waiting';
  const flushUpdateSession = useRef<(() => Promise<unknown>) | null>(null);
  useEffect(() => {
    if (backgroundUpdateTrial || !configHydrated || !hasInitializedTabRef.current || autoMountInProgress) return;
    let pending: Promise<unknown> | undefined;
    const save = () => {
      window.clearTimeout(timer);
      pending ??= filerApi.config.updateSession({
        tabs: tabs.map((t) => toPersistedTab(t.location)),
        activeTabIndex: Math.max(0, tabs.findIndex((t) => t.id === activeTabId)),
      }).finally(() => { pending = undefined; });
      return pending;
    };
    flushUpdateSession.current = save;
    const timer = window.setTimeout(() => { void save().catch(() => {}); },
      waitingToRestart ? 0 : 250);
    return () => {
      window.clearTimeout(timer);
      flushUpdateSession.current = null;
    };
  }, [backgroundUpdateTrial, configHydrated, autoMountInProgress, tabs, activeTabId, waitingToRestart]);

  // Bootstrap host bridge / demo API and subscribe to push events.
  useEffect(() => {
    let active = true;

    const unsubscribeWindow = filerApi.events.onWindowStateChanged((state: WindowStateSnapshot) => {
      if (active && typeof state?.isMaximized === 'boolean') {
        setIsMaximized(state.isMaximized);
      }
    });

    const unsubscribeVolumes = filerApi.events.onVolumesChanged((evt: StorageVolumesChangedEvent) => {
      if (!active) return;
      if (evt.action === 'unregistered' && checkingNfsRef.current === evt.volumeId) {
        checkingNfsRef.current = null;
      }
      void syncAllVolumes(false);
    });

    const unsubscribeNfsState = filerApi.events.onNfsConnectionStateChanged(
      (evt: NfsConnectionStateChangedEvent) => {
        if (!active || !evt?.volumeId) return;

        const currentVol = volumesRef.current.find((vol) => vol.id === evt.volumeId);
        const prevState =
          nfsConnectionStatesRef.current.get(evt.volumeId) ??
          currentVol?.connectionState;
        nfsConnectionStatesRef.current.set(evt.volumeId, evt.state);

        const disconnectedVolName =
          evt.state === 'disconnected' &&
          prevState !== 'disconnected' &&
          !reconnectingVolumeIdsRef.current.has(evt.volumeId)
            ? currentVol?.name ?? null
            : null;

        setVolumes((prev) =>
          prev.map((vol) => {
            if (vol.id !== evt.volumeId) return vol;
            return {
              ...vol,
              connectionState: evt.state,
              connectionError: evt.state === 'connected' ? undefined : evt.message,
              lastCheckedAtUtc: evt.updatedAtUtc,
            };
          })
        );

        if (disconnectedVolName) {
          showToast(`NFS「${disconnectedVolName}」连接已断开，可在侧边栏一键重连`);
        }
      }
    );

    if (isDesktopHost) {
      filerApi.windowControls
        .getState()
        .then((state) => {
          if (active) setIsMaximized(state.isMaximized);
        })
        .catch(() => {});

      filerApi.diagnostics
        .getLogInfo()
        .then((info) => {
          if (active && info.logDirectory) {
            setLogDirectoryPath(info.logDirectory);
          }
        })
        .catch(() => {});

      filerApi.ping().catch(() => {});
    }

    void syncAllVolumes(true);
    void refreshRecycleBinInfo();

    return () => {
      active = false;
      unsubscribeWindow();
      unsubscribeVolumes();
      unsubscribeNfsState();
    };
  }, [isDesktopHost, syncAllVolumes, refreshRecycleBinInfo, showToast]);

  const dismissTrayBalloon = useCallback((id: string) => {
    const timer = trayBalloonTimersRef.current.get(id);
    if (timer !== undefined) {
      window.clearTimeout(timer);
      trayBalloonTimersRef.current.delete(id);
    }
    setTrayBalloons((prev) => prev.filter((item) => item.id !== id));
  }, []);

  useEffect(() => {
    const timers = trayBalloonTimersRef.current;
    return () => {
      timers.forEach((t) => window.clearTimeout(t));
      timers.clear();
    };
  }, []);

  const pushTrayBalloon = useCallback(
    (
      title: string,
      message: string,
      options?: { tone?: 'info' | 'success' | 'warning'; allowSuppress?: boolean }
    ) => {
      if (!trayPreferencesRef.current.showTrayBalloonNotifications) {
        return;
      }
      const id = `balloon-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`;
      const entry: TrayBalloonNotification = {
        id,
        title,
        message,
        tone: options?.tone ?? 'info',
        createdAt: Date.now(),
        allowSuppress: options?.allowSuppress,
      };
      setTrayBalloons((prev) => [...prev.slice(-2), entry]);
      const timer = window.setTimeout(() => {
        trayBalloonTimersRef.current.delete(id);
        setTrayBalloons((prev) => prev.filter((item) => item.id !== id));
      }, 5200);
      trayBalloonTimersRef.current.set(id, timer);

      if (isDesktopHost) {
        void filerApi.tray
          ?.showBalloon?.({ title, message, tone: entry.tone })
          .catch(() => {});
      }
    },
    [isDesktopHost]
  );

  const handleUpdateTrayPreferences = useCallback(
    (patch: TrayPreferencesPatch) => {
      const next = normalizeTrayPreferences(patch, trayPreferencesRef.current);
      trayPreferencesRef.current = next;
      setTrayPreferences(next);
      saveCachedTrayPreferences(next);

      if (!next.showTrayIcon && windowHiddenToTrayRef.current) {
        setWindowHiddenToTray(false);
        setTrayContextMenu(null);
      }

      if (isDesktopHost && patch.launchAtStartup !== undefined) {
        const requested = patch.launchAtStartup;
        const restore = (enabled: boolean) => {
          if (trayPreferencesRef.current.launchAtStartup !== requested) return;
          const corrected = { ...trayPreferencesRef.current, launchAtStartup: enabled };
          trayPreferencesRef.current = corrected;
          setTrayPreferences(corrected);
          saveCachedTrayPreferences(corrected);
          showToast('未能设置 Windows 开机自动启动，请重试。');
        };
        void filerApi.tray?.setAutoStart?.(requested).then(
          (result) => { if (result.enabled !== requested) restore(result.enabled); },
          () => restore(!requested)
        );
      }
      if (isDesktopHost) {
        void filerApi.tray?.syncConfig?.(next).catch(() => {});
      }
    },
    [isDesktopHost, showToast]
  );

  useEffect(() => {
    if (!configHydrated || !isDesktopHost) return;
    void filerApi.tray?.syncConfig?.(trayPreferences).catch(() => {});
  }, [configHydrated, isDesktopHost, trayPreferences]);

  const executeHideToTray = useCallback(
    async (showBalloon = true) => {
      setTrayContextMenu(null);
      setTrayClosePrompt(null);
      let deadline: number | undefined;
      try {
        await Promise.race([
          Promise.allSettled([flushUiPreferences.current?.(), flushUpdateSession.current?.()]),
          new Promise<void>((resolve) => {
            deadline = window.setTimeout(resolve, 600);
          }),
        ]);
      } finally {
        window.clearTimeout(deadline);
      }
      if (isDesktopHost) {
        try {
          if (!(await filerApi.windowControls.hideToTray()).hidden) {
            showToast('系统托盘不可用，窗口未隐藏。');
            return;
          }
        } catch {
          showToast('无法隐藏到系统托盘，请重试。');
          return;
        }
      }
      setWindowHiddenToTray(true);
      if (showBalloon) {
        pushTrayBalloon(
          'Filer 已最小化到系统托盘',
          '主窗口已隐藏，点击右下角托盘图标可随时恢复，右键可打开完整托盘菜单。',
          { tone: 'info', allowSuppress: true }
        );
      }
    },
    [isDesktopHost, pushTrayBalloon, showToast]
  );

  const handleRestoreFromTray = useCallback(
    (openNewTab = false) => {
      setAppExitedInBrowser(false);
      setWindowHiddenToTray(false);
      setTrayContextMenu(null);
      if (isDesktopHost) {
        void filerApi.windowControls.showFromTray?.().catch(() => {});
      }
      if (openNewTab) {
        setTabs((prev) => {
          const nextTab: FinderTab = {
            id: `tab-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
            location: { type: 'recents' },
            history: [{ type: 'recents' }],
            historyIndex: 0,
            selectedAddresses: [],
          };
          setActiveTabId(nextTab.id);
          return [...prev, nextTab];
        });
      }
    },
    [isDesktopHost]
  );

  const handleMinimizeWindow = useCallback(() => {
    if (
      trayPreferencesRef.current.showTrayIcon &&
      trayPreferencesRef.current.minimizeToTrayOnMinimize
    ) {
      void executeHideToTray(true);
      return;
    }
    if (isDesktopHost) {
      void filerApi.windowControls.minimize().catch(() => {});
    } else {
      setIsMaximized((m) => !m);
    }
  }, [executeHideToTray, isDesktopHost]);

  const handleToggleMaximize = useCallback(() => {
    if (isDesktopHost) {
      void filerApi.windowControls
        .toggleMaximize()
        .then((state) => setIsMaximized(state.isMaximized))
        .catch(() => {});
    } else {
      setIsMaximized((m) => !m);
    }
  }, [isDesktopHost]);

  const closingWindow = useRef(false);
  const executeExitApp = useCallback(
    async (mode: 'close' | 'quit' = 'close') => {
      setTrayContextMenu(null);
      setTrayClosePrompt(null);
      if (!isDesktopHost) {
        setWindowHiddenToTray(false);
        setAppExitedInBrowser(true);
        return;
      }
      if (closingWindow.current) return;
      closingWindow.current = true;
      let deadline: number | undefined;
      try {
        // WPF reads the window preference during Closing. Don't let the caption
        // button overtake deferred saves or leave the window stuck on a stalled RPC.
        await Promise.race([
          Promise.allSettled([flushUiPreferences.current?.(), flushUpdateSession.current?.()]),
          new Promise<void>((resolve) => {
            deadline = window.setTimeout(resolve, 1000);
          }),
        ]);
        if (mode === 'quit' && filerApi.windowControls.quit) {
          await filerApi.windowControls.quit();
        } else {
          await filerApi.windowControls.close();
        }
      } catch {
        showToast('无法关闭窗口，请重试。');
      } finally {
        window.clearTimeout(deadline);
        closingWindow.current = false;
      }
    },
    [isDesktopHost, showToast]
  );

  const handleCloseWindow = useCallback(async () => {
    const promptState = shouldShowClosePrompt(
      trayPreferencesRef.current,
      appVersionRef.current
    );
    if (promptState.show && promptState.reason) {
      setTrayContextMenu(null);
      setTrayClosePrompt({ reason: promptState.reason });
      return;
    }

    if (
      trayPreferencesRef.current.showTrayIcon &&
      trayPreferencesRef.current.closeAction === 'minimize_to_tray'
    ) {
      await executeHideToTray(true);
      return;
    }

    await executeExitApp('close');
  }, [executeExitApp, executeHideToTray]);

  const handleConfirmClosePrompt = useCallback(
    async (choice: ResolvedCloseChoice, remember: boolean) => {
      const nextTray: TrayPreferences = {
        ...trayPreferencesRef.current,
        lastPromptedVersion: appVersionRef.current,
        closeAction: remember ? choice : 'ask',
      };
      trayPreferencesRef.current = nextTray;
      setTrayPreferences(nextTray);
      saveCachedTrayPreferences(nextTray);
      setTrayClosePrompt(null);

      if (isDesktopHost) {
        void filerApi.tray?.syncConfig?.(nextTray).catch(() => {});
      }

      if (configHydrated) {
        try {
          if (flushUiPreferences.current) {
            await flushUiPreferences.current();
          } else {
            await filerApi.config.updateUi({ tray: nextTray });
          }
        } catch {
          // Best-effort persistence before hiding or closing.
        }
      }

      if (choice === 'minimize_to_tray') {
        await executeHideToTray(true);
      } else {
        await executeExitApp('close');
      }
    },
    [configHydrated, executeExitApp, executeHideToTray, isDesktopHost]
  );

  const handleTrayIconClick = useCallback(() => {
    const action = trayPreferencesRef.current.trayClickAction;
    if (action === 'toggle_window') {
      if (windowHiddenToTrayRef.current) {
        handleRestoreFromTray(false);
      } else if (isDesktopHost) {
        void filerApi.windowControls.getState().then((state) => {
          if (state.isMinimized) handleRestoreFromTray(false);
          else void executeHideToTray(false);
        }).catch(() => {});
      } else {
        void executeHideToTray(false);
      }
      return;
    }
    if (action === 'new_tab') {
      handleRestoreFromTray(true);
      return;
    }
    handleRestoreFromTray(false);
  }, [executeHideToTray, handleRestoreFromTray, isDesktopHost]);

  const handleStartWindowDrag = useCallback(() => {
    if (isDesktopHost) {
      void filerApi.windowControls.startDrag().catch(() => {});
    }
  }, [isDesktopHost]);

  useEffect(() => {
    const clearDrag = () => setDraggingIds([]);
    window.addEventListener('dragend', clearDrag);
    return () => window.removeEventListener('dragend', clearDrag);
  }, []);

  const activeTab = useMemo(
    () => tabs.find((t) => t.id === activeTabId) ?? tabs[0],
    [tabs, activeTabId]
  );

  trashVisible.current = activeTab.location.type === 'trash';

  // Re-validate persisted favorites/recents paths when user opens those views so externally deleted paths are handled gracefully.
  useEffect(() => {
    if (!configHydrated) return;
    if (activeTab.location.type === 'favorites' || activeTab.location.type === 'recents') {
      if (
        persistedFavoritesRef.current.length > 0 ||
        persistedRecentsRef.current.length > 0
      ) {
        void resolvePersistedIndexes(true);
      }
    }
  }, [configHydrated, activeTab.location.type, resolvePersistedIndexes]);

  const selectedIds = useMemo(
    () => activeTab.selectedAddresses.map((addr) => getStorageAddressKey(addr)),
    [activeTab.selectedAddresses]
  );

  // Directory loading & coalesced refresh manager
  const navGenerationRef = useRef(0);
  const inFlightGenerationRef = useRef<number | null>(null);
  const pendingRefreshRef = useRef<{
    address: StorageAddress;
    silentError: boolean;
    forceLoading: boolean;
    bypassCache: boolean;
  } | null>(null);
  const activeFolderRef = useRef<{ folderKey: string; address: StorageAddress } | null>(null);

  const mergeDirectoryListing = useCallback(
    (address: StorageAddress, entries: FileNode[], includeHidden: boolean) => {
      const folderKey = getStorageAddressKey(address);
      const nextEntryIds = new Set(entries.map((entry) => entry.id));
      // An ancestor column may omit the active path when the user is inside
      // a hidden directory. Its absence is not evidence that it was deleted.
      const active = activeFolderRef.current?.address;
      if (!includeHidden && active?.volumeId === address.volumeId) {
        const posix = isNfsVolume(address.volumeId);
        const path = normalizeStoragePath(address.path, posix);
        const prefix = path === '/' ? '/' : `${path}/`;
        if (active.path.startsWith(prefix) && active.path !== path) {
          const child = active.path.slice(prefix.length).split('/')[0];
          nextEntryIds.add(getStorageAddressKey({ volumeId: address.volumeId, path: prefix + child }, posix));
        }
      }

      // A filtered listing can account only for previously visible children.
      // A hidden or unknown child may own ordinary-named descendants in the
      // clipboard, favorites and other indexes. Defer pruning that whole branch
      // until a complete listing or an explicit deletion confirms its removal.
      const missingVisible = new Set<string>();
      if (!includeHidden) {
        for (const node of filesRef.current) {
          if (node.parentId === folderKey && !nextEntryIds.has(node.id) && !isHiddenNode(node)) {
            missingVisible.add(node.id);
          }
        }
      }
      const isDeletedChild = (id: string) =>
        includeHidden ? !nextEntryIds.has(id) : missingVisible.has(id);

      loadedFolderKeysRef.current.add(folderKey);
      setLoadedFolderKeys((prev) => (prev[folderKey] ? prev : { ...prev, [folderKey]: true }));
      setExpandedFolderErrors((prev) => {
        if (!prev[folderKey]) return prev;
        const next = { ...prev };
        delete next[folderKey];
        return next;
      });

      setFiles((prev) => {
        const previousById = new Map(prev.map((n) => [n.id, n]));

        // Evict removed direct children AND their cached descendants.
        const childrenByParent = new Map<string, string[]>();
        for (const node of prev) {
          if (!node.parentId) continue;
          const list = childrenByParent.get(node.parentId);
          if (list) list.push(node.id);
          else childrenByParent.set(node.parentId, [node.id]);
        }

        const evictedIds = new Set<string>();
        const queue: string[] = [];
        for (const node of prev) {
          if (node.parentId === folderKey && isDeletedChild(node.id)) {
            evictedIds.add(node.id);
            queue.push(node.id);
          }
        }
        while (queue.length > 0) {
          const currentId = queue.pop()!;
          const childIds = childrenByParent.get(currentId);
          if (!childIds) continue;
          for (const childId of childIds) {
            if (!evictedIds.has(childId)) {
              evictedIds.add(childId);
              queue.push(childId);
            }
          }
        }

        const retained = prev.filter((node) => !evictedIds.has(node.id) &&
          (node.parentId !== folderKey || (!includeHidden && isHiddenNode(node)))
        );
        const byId = new Map(retained.map((n) => [n.id, n]));
        for (const entry of entries) {
          const previousEntry = previousById.get(entry.id);
          byId.set(
            entry.id,
            previousEntry?.starred !== undefined && entry.starred === undefined
              ? { ...entry, starred: previousEntry.starred }
              : entry
          );
        }
        return Array.from(byId.values());
      });

      const dirIsNfs = isNfsVolume(address.volumeId);
      const normalizedDirPath = normalizeStoragePath(address.path, dirIsNfs);
      const isExternallyDeletedAddress = (candidate: StorageAddress): boolean => {
        if (candidate.volumeId !== address.volumeId) return false;
        const candPath = normalizeStoragePath(candidate.path, dirIsNfs);
        if (candPath === normalizedDirPath) return false;

        let rel: string;
        if (normalizedDirPath === STORAGE_ROOT_PATH) {
          rel = candPath.slice(1);
        } else if (candPath.startsWith(`${normalizedDirPath}/`)) {
          rel = candPath.slice(normalizedDirPath.length + 1);
        } else {
          return false;
        }

        const slashIdx = rel.indexOf('/');
        const directSegment = slashIdx === -1 ? rel : rel.slice(0, slashIdx);
        if (!directSegment) return false;

        const directChildPath =
          normalizedDirPath === STORAGE_ROOT_PATH
            ? `/${directSegment}`
            : `${normalizedDirPath}/${directSegment}`;
        const directChildId = toStorageNodeId(
          { volumeId: address.volumeId, path: directChildPath },
          dirIsNfs
        );
        return isDeletedChild(directChildId);
      };

      const isExternallyDeletedNode = (node: FileNode): boolean =>
        isExternallyDeletedAddress(getNodeAddress(node));

      const evictedLoadedKeys: string[] = [];
      for (const cachedKey of Array.from(loadedFolderKeysRef.current)) {
        const parsed = parseStorageNodeId(cachedKey);
        if (parsed && isExternallyDeletedAddress(parsed)) {
          loadedFolderKeysRef.current.delete(cachedKey);
          evictedLoadedKeys.push(cachedKey);
        }
      }
      const evictedPendingKeys: string[] = [];
      for (const pendingKey of Array.from(folderRequestGenerationRef.current.keys())) {
        const parsed = parseStorageNodeId(pendingKey);
        if (parsed && isExternallyDeletedAddress(parsed)) {
          folderRequestGenerationRef.current.set(
            pendingKey,
            (folderRequestGenerationRef.current.get(pendingKey) ?? 0) + 1
          );
          expandingFolderKeysRef.current.delete(pendingKey);
          evictedPendingKeys.push(pendingKey);
        }
      }
      if (evictedPendingKeys.length > 0) {
        setExpandedFolderLoading((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of evictedPendingKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          return changed ? next : prev;
        });
        setExpandedFolderErrors((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of evictedPendingKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }
      if (evictedLoadedKeys.length > 0) {
        setLoadedFolderKeys((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of evictedLoadedKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }

      setStarredNodes((prev) => {
        if (prev.size === 0) return prev;
        let changed = false;
        const next = new Map<string, FileNode>();
        for (const [key, node] of prev.entries()) {
          if (isExternallyDeletedNode(node)) {
            changed = true;
          } else {
            next.set(key, node);
          }
        }
        return changed ? next : prev;
      });

      setRecentNodes((prev) => {
        const filtered = prev.filter((n) => !isExternallyDeletedNode(n));
        return filtered.length === prev.length ? prev : filtered;
      });

      setSearchResults((prev) => {
        const filtered = prev.filter((n) => !isExternallyDeletedNode(n));
        return filtered.length === prev.length ? prev : filtered;
      });

      setQuickLookId((prev) => {
        if (!prev) return prev;
        const parsed = parseStorageNodeId(prev);
        return parsed && isExternallyDeletedAddress(parsed) ? null : prev;
      });

      setClipboard((prev) => {
        if (!prev) return prev;
        const remaining = prev.items.filter((addr) => !isExternallyDeletedAddress(addr));
        if (remaining.length === prev.items.length) return prev;
        return remaining.length > 0 ? { ...prev, items: remaining } : null;
      });

      // Drop deleted items from selection in tabs viewing this folder or holding deleted descendants.
      setTabs((prev) =>
        prev.map((tab) => {
          if (tab.selectedAddresses.length === 0) return tab;
          const remaining = tab.selectedAddresses.filter(
            (addr) => !isExternallyDeletedAddress(addr)
          );
          return remaining.length === tab.selectedAddresses.length
            ? tab
            : { ...tab, selectedAddresses: remaining };
        })
      );
    },
    [isNfsVolume]
  );

  const refreshDirectory = useCallback(
    async (
      address: StorageAddress,
      options?: { silentError?: boolean; forceLoading?: boolean; bypassCache?: boolean }
    ) => {
      const generation = navGenerationRef.current;
      const silentError = options?.silentError ?? false;
      const forceLoading = options?.forceLoading ?? false;
      const bypassCache = options?.bypassCache ?? false;

      if (inFlightGenerationRef.current === generation) {
        const existingPending = pendingRefreshRef.current;
        pendingRefreshRef.current = {
          address,
          silentError: existingPending ? existingPending.silentError && silentError : silentError,
          forceLoading: existingPending ? existingPending.forceLoading || forceLoading : forceLoading,
          bypassCache: bypassCache || Boolean(existingPending?.bypassCache),
        };
        return;
      }

      inFlightGenerationRef.current = generation;
      setDirectoryRefreshing(true);
      let currentTarget = { address, silentError, forceLoading, bypassCache };

      while (true) {
        const folderKey = getStorageAddressKey(currentTarget.address);
        const folderRequestGen = (folderRequestGenerationRef.current.get(folderKey) ?? 0) + 1;
        folderRequestGenerationRef.current.set(folderKey, folderRequestGen);
        if (expandingFolderKeysRef.current.delete(folderKey)) {
          setExpandedFolderLoading((prev) => {
            if (!prev[folderKey]) return prev;
            const next = { ...prev };
            delete next[folderKey];
            return next;
          });
        }
        const shouldShowLoading =
          currentTarget.forceLoading || !loadedFolderKeysRef.current.has(folderKey);

        if (shouldShowLoading) {
          setDirectoryLoading(true);
        }
        if (!currentTarget.silentError) {
          setDirectoryError(null);
        }

        try {
          const includeHidden = showHiddenRef.current;
          const listing = await filerApi.storage.listDirectory(currentTarget.address, {
            includeHidden,
            ...(currentTarget.bypassCache ? { bypassCache: true } : {}),
          });
          if (navGenerationRef.current !== generation) {
            return;
          }

          if (folderRequestGenerationRef.current.get(folderKey) === folderRequestGen) {
            mergeDirectoryListing(currentTarget.address, listing.entries, includeHidden);
            clearDrive(currentTarget.address.volumeId);
            setDirectoryError(null);
          }
          setDirectoryLoading(false);
        } catch (err: unknown) {
          if (navGenerationRef.current !== generation) {
            return;
          }
          setDirectoryLoading(false);
          if (folderRequestGenerationRef.current.get(folderKey) === folderRequestGen) {
            const dirErr = extractDirectoryError(err, '无法读取目录内容');
            if (!currentTarget.silentError) {
              setDirectoryError(dirErr);
              checkDrive(currentTarget.address.volumeId, dirErr.code === 'IO_ERROR');
              showToast(dirErr.message);
            }
          }
        }

        if (navGenerationRef.current !== generation) {
          return;
        }

        const nextPending = pendingRefreshRef.current;
        if (!nextPending) {
          if (inFlightGenerationRef.current === generation) {
            inFlightGenerationRef.current = null;
            setDirectoryRefreshing(false);
          }
          return;
        }

        pendingRefreshRef.current = null;
        currentTarget = nextPending;
      }
    },
    [mergeDirectoryListing, showToast, checkDrive, clearDrive]
  );

  const handleExpandFolder = useCallback(
    async (address: StorageAddress, options?: { force?: boolean }) => {
      const preserveBackslashes = isNfsVolume(address.volumeId);
      const folderKey = getStorageAddressKey(address, preserveBackslashes);
      const force = options?.force ?? false;

      if (!force && loadedFolderKeysRef.current.has(folderKey)) {
        setExpandedFolderErrors((prev) => {
          if (!prev[folderKey]) return prev;
          const next = { ...prev };
          delete next[folderKey];
          return next;
        });
        return;
      }

      if (expandingFolderKeysRef.current.has(folderKey)) {
        return;
      }

      const folderRequestGen = (folderRequestGenerationRef.current.get(folderKey) ?? 0) + 1;
      folderRequestGenerationRef.current.set(folderKey, folderRequestGen);
      expandingFolderKeysRef.current.set(folderKey, folderRequestGen);
      setExpandedFolderLoading((prev) => ({ ...prev, [folderKey]: true }));
      setExpandedFolderErrors((prev) => {
        if (!prev[folderKey]) return prev;
        const next = { ...prev };
        delete next[folderKey];
        return next;
      });

      try {
        const includeHidden = showHiddenRef.current;
        const listing = await filerApi.storage.listDirectory(address, { includeHidden });
        if (folderRequestGenerationRef.current.get(folderKey) !== folderRequestGen) {
          return;
        }
        mergeDirectoryListing(address, listing.entries, includeHidden);
      } catch (err: unknown) {
        if (folderRequestGenerationRef.current.get(folderKey) !== folderRequestGen) {
          return;
        }
        const dirErr = extractDirectoryError(err, '无法读取子目录内容');
        setExpandedFolderErrors((prev) => ({ ...prev, [folderKey]: dirErr }));
      } finally {
        if (expandingFolderKeysRef.current.get(folderKey) === folderRequestGen) {
          expandingFolderKeysRef.current.delete(folderKey);
          setExpandedFolderLoading((prev) => {
            if (!prev[folderKey]) return prev;
            const next = { ...prev };
            delete next[folderKey];
            return next;
          });
        }
      }
    },
    [isNfsVolume, mergeDirectoryListing]
  );

  // Subscribe to debounced FileSystemWatcher directory change events from host.
  useEffect(() => {
    const unsubscribe = filerApi.events.onDirectoryChanged((evt: DirectoryChangedEvent) => {
      const target = activeFolderRef.current;
      if (!target || evt.folderId !== target.folderKey) {
        return;
      }
      void refreshDirectory(target.address, { silentError: true });
    });

    return () => {
      unsubscribe();
      void filerApi.storage.unwatchDirectory('active').catch(() => {});
    };
  }, [refreshDirectory]);

  // Transfer queue state & real-time updates
  const transferStatusMapRef = useRef<Map<string, TransferTask['status']>>(new Map());
  const transferSnapshotMapRef = useRef<Map<string, TransferTask>>(new Map());
  const reconcileMovedSubtreeRef = useRef<
    ((oldAddress: StorageAddress, movedNode: FileNode, selectInTabId?: string) => void) | null
  >(null);

  const upsertTransferTask = useCallback(
    (incoming: TransferTask, options?: { fromRpcResponse?: boolean }): boolean => {
      const statusRank = (status: TransferTask['status']): number => {
        switch (status) {
          case 'pending':
            return 0;
          case 'running':
            return 1;
          default:
            return 2;
        }
      };

      const existing = transferSnapshotMapRef.current.get(incoming.id);
      if (existing) {
        const existingCreated = existing.createdAtUtc ? Date.parse(existing.createdAtUtc) : 0;
        const incomingCreated = incoming.createdAtUtc ? Date.parse(incoming.createdAtUtc) : 0;

        if (incomingCreated < existingCreated) return false;

        if (incomingCreated === existingCreated) {
          const existingRank = statusRank(existing.status);
          const incomingRank = statusRank(incoming.status);
          if (incomingRank < existingRank) return false;
          if (options?.fromRpcResponse && existingRank >= incomingRank) return false;
          if (
            existing.status === 'running' &&
            incoming.status === 'running' &&
            incoming.transferredBytes < existing.transferredBytes
          ) {
            return false;
          }
        }
      }

      transferSnapshotMapRef.current.set(incoming.id, incoming);
      transferStatusMapRef.current.set(incoming.id, incoming.status);

      setTransfers((prev) => {
        const idx = prev.findIndex((t) => t.id === incoming.id);
        if (idx === -1) return [incoming, ...prev];
        const next = [...prev];
        next[idx] = incoming;
        return next;
      });
      return true;
    },
    []
  );

  // Hydrate transfer queue and subscribe to transfer.updated events.
  useEffect(() => {
    let cancelled = false;

    void filerApi.transfer
      .list()
      .then((list) => {
        if (cancelled) return;
        for (const task of list) {
          upsertTransferTask(task, { fromRpcResponse: true });
        }
      })
      .catch(() => {});

    const unsubscribe = filerApi.events.onTransferUpdated((task) => {
      const prevStatus = transferStatusMapRef.current.get(task.id);
      if (!upsertTransferTask(task)) return;

      if (prevStatus !== 'completed' && task.status === 'completed') {
        void (async () => {
          if (
            task.operation === 'move' &&
            task.source &&
            task.target &&
            task.totalItems !== 0
          ) {
            try {
              const movedNode = await filerApi.storage.getNode(task.target);
              let sourceStillExists = false;
              try {
                await filerApi.storage.getNode(task.source);
                sourceStillExists = true;
              } catch {
                sourceStillExists = false;
              }
              if (!sourceStillExists) {
                reconcileMovedSubtreeRef.current?.(task.source, movedNode);
              }
            } catch {
              // Fall back to active directory refresh.
            }
          }

          const activeTarget = activeFolderRef.current;
          const touchedFolders = new Map<string, StorageAddress>();
          if (task.source) {
            const srcIsNfs = isNfsVolume(task.source.volumeId);
            const srcParent =
              getParentStoragePath(task.source.path, srcIsNfs) ?? STORAGE_ROOT_PATH;
            const srcAddr: StorageAddress = { volumeId: task.source.volumeId, path: srcParent };
            touchedFolders.set(toStorageNodeId(srcAddr, srcIsNfs), srcAddr);
          }
          if (task.target) {
            const dstIsNfs = isNfsVolume(task.target.volumeId);
            const dstParent =
              getParentStoragePath(task.target.path, dstIsNfs) ?? STORAGE_ROOT_PATH;
            const dstAddr: StorageAddress = { volumeId: task.target.volumeId, path: dstParent };
            touchedFolders.set(toStorageNodeId(dstAddr, dstIsNfs), dstAddr);
          }

          if (activeTarget && touchedFolders.has(activeTarget.folderKey)) {
            void refreshDirectory(activeTarget.address, { silentError: true });
          }

          const invalidatedKeys: string[] = [];
          for (const [folderKey, folderAddr] of touchedFolders.entries()) {
            if (activeTarget && folderKey === activeTarget.folderKey) continue;
            const wasLoaded = loadedFolderKeysRef.current.delete(folderKey);
            const wasExpanding = expandingFolderKeysRef.current.delete(folderKey);
            if (wasLoaded || wasExpanding) {
              invalidatedKeys.push(folderKey);
              folderRequestGenerationRef.current.set(
                folderKey,
                (folderRequestGenerationRef.current.get(folderKey) ?? 0) + 1
              );
              void handleExpandFolder(folderAddr, { force: true });
            }
          }
          if (invalidatedKeys.length > 0) {
            setLoadedFolderKeys((prev) => {
              const next = { ...prev };
              let changed = false;
              for (const key of invalidatedKeys) {
                if (key in next) {
                  delete next[key];
                  changed = true;
                }
              }
              return changed ? next : prev;
            });
          }
        })();
      } else if (prevStatus !== 'failed' && task.status === 'failed' && task.error?.message) {
        showToast(`传输「${task.title}」失败：${task.error.message}`);
      }
    });

    return () => {
      cancelled = true;
      unsubscribe();
    };
  }, [handleExpandFolder, isNfsVolume, refreshDirectory, showToast, upsertTransferTask]);

  const activeFolderVolumeMounted = useMemo(() => {
    if (activeTab.location.type !== 'folder') return false;
    const volId = activeTab.location.address.volumeId;
    return volumes.some((v) => v.id === volId && v.mounted);
  }, [activeTab.location, volumes]);

  const activeFolderVolumeId = activeTab.location.type === 'folder' ? activeTab.location.address.volumeId : null;
  const traySuspendedActiveVolume = volumes.some((v) => v.id === activeFolderVolumeId && v.traySuspended);
  const trayResumeError = volumes.find((v) => v.id === activeFolderVolumeId && v.traySuspended)?.connectionError;

  // Load directory contents whenever active tab location changes or its volume finishes mounting.
  useEffect(() => {
    navGenerationRef.current += 1;
    pendingRefreshRef.current = null;
    inFlightGenerationRef.current = null;
    setDirectoryRefreshing(false);

    if (activeTab.location.type !== 'folder') {
      activeFolderRef.current = null;
      setDirectoryLoading(false);
      setDirectoryError(null);
      void filerApi.storage.unwatchDirectory('active').catch(() => {});
      if (activeTab.location.type === 'trash') {
        void refreshRecycleBinInfo();
      }
      return;
    }

    const address = activeTab.location.address;
    const folderKey = getStorageAddressKey(address);
    activeFolderRef.current = { folderKey, address };

    // Keep the current folder and cached selection while the tray mount is offline.
    if (traySuspendedActiveVolume) {
      setDirectoryLoading(false);
      setDirectoryError(trayResumeError ? { code: 'VOLUME_NOT_MOUNTED', message: trayResumeError } : null);
      return;
    }

    // Defer initial directory listing while a restored NFS share is still auto-mounting on startup.
    if (!activeFolderVolumeMounted && pendingAutoMountIdsRef.current.has(address.volumeId)) {
      setDirectoryLoading(true);
      setDirectoryError(null);
      return;
    }

    void refreshDirectory(address, { silentError: false });

    if (isLocalVolume(address.volumeId)) {
      void filerApi.storage.watchDirectory(address, 'active').catch(() => {});
    } else {
      void filerApi.storage.unwatchDirectory('active').catch(() => {});
    }

    return () => {
      navGenerationRef.current += 1;
      pendingRefreshRef.current = null;
    };
  }, [
    activeTab.location,
    activeFolderVolumeMounted,
    traySuspendedActiveVolume,
    trayResumeError,
    showHiddenFiles,
    autoMountInProgress,
    isLocalVolume,
    refreshDirectory,
    refreshRecycleBinInfo,
  ]);

  // Debounced async backend search with AbortController + server-side cancelSearch.
  useEffect(() => {
    const trimmed = searchQuery.trim();
    if (!trimmed) {
      setSearchLoading(false);
      setSearchResults([]);
      setSearchTruncated(false);
      setSearchError(null);
      return;
    }

    const controller = new AbortController();
    setSearchLoading(true);
    setSearchError(null);

    const debounceTimer = window.setTimeout(() => {
      const scopedAddress =
        searchScope === 'current' && activeTab.location.type === 'folder'
          ? activeTab.location.address
          : null;

      void filerApi.storage
        .search(
          {
            query: trimmed,
            includeHidden: showHiddenFiles,
            ...(scopedAddress
              ? { volumeId: scopedAddress.volumeId, path: scopedAddress.path }
              : {}),
            maxResults: 150,
          },
          controller.signal
        )
        .then((res) => {
          if (controller.signal.aborted) return;
          const starredMap = starredNodesRef.current;
          setSearchResults(
            res.entries.map((entry) =>
              starredMap.has(entry.id) ? { ...entry, starred: true } : entry
            )
          );
          setSearchTruncated(res.truncated);
          setSearchError(null);
          setSearchLoading(false);
        })
        .catch((err: unknown) => {
          if (controller.signal.aborted || isAbortError(err)) return;
          setSearchResults([]);
          setSearchTruncated(false);
          setSearchError(extractDirectoryError(err, '异步搜索失败'));
          setSearchLoading(false);
        });
    }, 240);

    return () => {
      window.clearTimeout(debounceTimer);
      controller.abort();
    };
  }, [searchQuery, searchScope, activeTab.location, searchRetryNonce, showHiddenFiles]);

  const updateActiveTab = useCallback(
    (updater: (tab: FinderTab) => FinderTab) => {
      setTabs((prev) => prev.map((t) => (t.id === activeTab.id ? updater(t) : t)));
    },
    [activeTab.id]
  );

  const navigateTo = useCallback(
    (loc: SpecialLocation) => {
      setSearchQuery('');
      setSearchOpen(false);
      setRenamingId(null);
      updateActiveTab((tab) => {
        if (locationsEqual(tab.location, loc)) return tab;
        const sliced = tab.history.slice(0, tab.historyIndex + 1);
        return {
          ...tab,
          location: loc,
          history: [...sliced, loc],
          historyIndex: sliced.length,
          selectedAddresses: [],
        };
      });
    },
    [updateActiveTab]
  );

  const handleGoBack = useCallback(() => {
    updateActiveTab((tab) => {
      if (tab.historyIndex <= 0) return tab;
      const nextIdx = tab.historyIndex - 1;
      return {
        ...tab,
        location: tab.history[nextIdx],
        historyIndex: nextIdx,
        selectedAddresses: [],
      };
    });
  }, [updateActiveTab]);

  const handleGoForward = useCallback(() => {
    updateActiveTab((tab) => {
      if (tab.historyIndex >= tab.history.length - 1) return tab;
      const nextIdx = tab.historyIndex + 1;
      return {
        ...tab,
        location: tab.history[nextIdx],
        historyIndex: nextIdx,
        selectedAddresses: [],
      };
    });
  }, [updateActiveTab]);

  // Unified lookup map covering cached directory nodes, search results, recents, starred, and trash.
  const allKnownNodesMap = useMemo(() => {
    const map = new Map<string, FileNode>();
    const put = (n: FileNode) => {
      const isStarred = starredNodes.has(n.id);
      map.set(n.id, Boolean(n.starred) === isStarred ? n : { ...n, starred: isStarred });
    };
    for (const n of recentNodes) put(n);
    for (const n of starredNodes.values()) put(n);
    for (const n of trashNodes) put(n);
    for (const n of files) put(n);
    for (const n of searchResults) put(n);
    return map;
  }, [files, searchResults, recentNodes, starredNodes, trashNodes]);

  const handleSelectIds = useCallback(
    (ids: string[]) => {
      const addresses: StorageAddress[] = [];
      for (const id of ids) {
        const node = allKnownNodesMap.get(id);
        if (node) {
          addresses.push(getNodeAddress(node));
        } else {
          const parsed = parseStorageNodeId(id);
          if (parsed) addresses.push(parsed);
        }
      }
      updateActiveTab((tab) => ({ ...tab, selectedAddresses: addresses }));
    },
    [allKnownNodesMap, updateActiveTab]
  );

  // Current location metadata & breadcrumbs derived directly from { volumeId, path }.
  const locationInfo = useMemo(() => {
    const loc = activeTab.location;
    if (loc.type === 'recents') {
      return {
        title: '最近使用',
        subtitle: '跨本地磁盘与 NFS 共享的最近访问记录',
        volume: undefined,
        breadcrumbs: [] as BreadcrumbItem[],
      };
    }
    if (loc.type === 'favorites') {
      return {
        title: '星标收藏',
        subtitle: '已固定项目',
        volume: undefined,
        breadcrumbs: [] as BreadcrumbItem[],
      };
    }
    if (loc.type === 'trash') {
      return {
        title: '废纸篓',
        subtitle: '已删除项目',
        volume: undefined,
        breadcrumbs: [] as BreadcrumbItem[],
      };
    }

    const addr = loc.address;
    const vol = volumes.find((v) => v.id === addr.volumeId);
    const preserveBackslashes = vol ? vol.category === 'nfs' : isNfsVolume(addr.volumeId);
    const segments = getStoragePathSegments(addr.path, preserveBackslashes);

    const crumbs: BreadcrumbItem[] = [
      {
        id: toStorageNodeId({ volumeId: addr.volumeId, path: STORAGE_ROOT_PATH }, preserveBackslashes),
        address: { volumeId: addr.volumeId, path: STORAGE_ROOT_PATH },
        name: vol?.name ?? addr.volumeId,
      },
    ];

    let runningPath = STORAGE_ROOT_PATH;
    for (const seg of segments) {
      runningPath = runningPath === STORAGE_ROOT_PATH ? `/${seg}` : `${runningPath}/${seg}`;
      const segAddr: StorageAddress = { volumeId: addr.volumeId, path: runningPath };
      crumbs.push({
        id: toStorageNodeId(segAddr, preserveBackslashes),
        address: segAddr,
        name: seg,
      });
    }

    let subtitle: string | undefined;
    if (vol?.category === 'nfs' && vol.nfsConfig) {
      subtitle = `${vol.nfsConfig.host}:${vol.nfsConfig.exportPath} · ${vol.nfsConfig.protocol}`;
    } else if (vol?.category === 'cloud' && vol.cloudConfig) {
      subtitle = vol.fileSystem === '云盘' ? vol.cloudConfig.syncMode : `${vol.cloudConfig.provider} · ${vol.cloudConfig.syncMode}`;
    } else if (vol?.driveLetter) {
      subtitle = `${vol.driveLetter}\\ · ${vol.fileSystem}`;
    }

    return {
      title: crumbs[crumbs.length - 1]?.name ?? '访达中心',
      subtitle,
      volume: vol,
      breadcrumbs: crumbs,
    };
  }, [activeTab.location, volumes, isNfsVolume]);

  const getTabTitle = useCallback(
    (tab: FinderTab) => {
      const loc = tab.location;
      if (loc.type === 'recents') return '最近使用';
      if (loc.type === 'favorites') return '星标收藏';
      if (loc.type === 'trash') return '废纸篓';
      const addr = loc.address;
      const vol = volumes.find((v) => v.id === addr.volumeId);
      const preserveBackslashes = vol ? vol.category === 'nfs' : isNfsVolume(addr.volumeId);
      const leaf = getStorageFileName(addr.path, preserveBackslashes);
      if (leaf) return leaf;
      return vol?.name ?? addr.volumeId;
    },
    [volumes, isNfsVolume]
  );

  const isSearching = searchQuery.trim().length > 0;
  // A search opened from Trash lists live files, not Shell recycle-bin items.
  const isTrashView = !isSearching && activeTab.location.type === 'trash';

  // Also filter cached rows and explicit indexes while live listings refresh.
  const isVisibleNode = useCallback(
    (node: FileNode) => (showJunctions || !node.isJunction) &&
      (showHiddenFiles || !isHiddenNode(node)),
    [showJunctions, showHiddenFiles]
  );
  const visibleFiles = useMemo(
    () => files.filter(isVisibleNode),
    [files, isVisibleNode]
  );

  const handleToggleHidden = useCallback(() => {
    // Old expanded requests must not repopulate a freshly filtered cache.
    for (const [key, generation] of expandingFolderKeysRef.current) {
      folderRequestGenerationRef.current.set(key, generation + 1);
    }
    expandingFolderKeysRef.current.clear();
    loadedFolderKeysRef.current.clear();
    setLoadedFolderKeys({});
    setExpandedFolderLoading({});
    setExpandedFolderErrors({});
    setSearchResults([]);
    setContextMenu(null);
    if (showHiddenFiles) {
      // Hidden descendants (including search matches) must not remain actionable.
      const hidden = Array.from(allKnownNodesMap.values()).filter(isHiddenNode).map(getNodeAddress);
      setTabs((prev) => prev.map((tab) => {
        if (!tab.selectedAddresses.length || tab.location.type === 'trash') return tab;
        const selectedAddresses = isSearching && tab.id === activeTab.id ? [] : tab.selectedAddresses.filter(
          (addr) => !hidden.some((root) => isAddressWithinSubtree(addr, root, isNfsVolume(addr.volumeId)))
        );
        return selectedAddresses.length === tab.selectedAddresses.length ? tab : { ...tab, selectedAddresses };
      }));
    }
    setShowHiddenFiles(!showHiddenFiles);
  }, [showHiddenFiles, allKnownNodesMap, isSearching, activeTab.id, isNfsVolume]);

  const handleToggleShowJunctions = () => {
    setShowJunctions(!showJunctions);
    if (!showJunctions || !tabs.some((tab) => tab.selectedAddresses.length)) return;

    // Don't leave hidden rows (including expanded children) targeted by keyboard actions.
    const junctions = Array.from(allKnownNodesMap.values())
      .filter((node) => node.isJunction)
      .map(getNodeAddress);
    if (!junctions.length) return;
    setTabs((prev) =>
      prev.map((tab) => {
        const selectedAddresses = tab.selectedAddresses.filter(
          (addr) => !junctions.some((root) => isAddressWithinSubtree(addr, root, false))
        );
        return selectedAddresses.length === tab.selectedAddresses.length
          ? tab
          : { ...tab, selectedAddresses };
      })
    );
  };

  // Compute displayed items (real backend search results or active location items).
  const displayedItems = useMemo(() => {
    const loc = activeTab.location;
    let list: FileNode[] = [];

    if (isSearching) {
      list = searchResults;
    } else if (loc.type === 'recents') {
      list = recentNodes;
    } else if (loc.type === 'favorites') {
      list = Array.from(starredNodes.values());
    } else if (loc.type === 'trash') {
      list = trashNodes;
    } else {
      const folderKey = getStorageAddressKey(loc.address);
      list = files.filter((f) => f.parentId === folderKey && !f.trashed);
    }

    return list.filter(isVisibleNode).sort(compareFiles(sortField, sortDirection));
  }, [
    activeTab.location,
    isSearching,
    isVisibleNode,
    searchResults,
    recentNodes,
    starredNodes,
    trashNodes,
    files,
    sortField,
    sortDirection,
  ]);

  // Only the active directory uses refreshDirectory. Adjacent columns share the
  // lazy expansion cache, in-flight deduplication and per-folder request generations.
  const showDirectoryColumns = viewMode === 'columns' && !isSearching && activeFolderVolumeMounted;
  useEffect(() => {
    if (!showDirectoryColumns) return;
    for (const ancestor of locationInfo.breadcrumbs.slice(0, -1)) {
      void handleExpandFolder(ancestor.address);
    }
  }, [showDirectoryColumns, locationInfo.breadcrumbs, handleExpandFolder, showHiddenFiles]);

  const selectedColumnFolder =
    showDirectoryColumns && selectedIds.length === 1
      ? displayedItems.find((node) => node.id === selectedIds[0] && node.kind === 'folder')
      : undefined;
  useEffect(() => {
    if (selectedColumnFolder) void handleExpandFolder(getNodeAddress(selectedColumnFolder));
  }, [selectedColumnFolder, handleExpandFolder, showHiddenFiles]);

  const selectedNodes = useMemo(
    () =>
      selectedIds
        .map((id) => allKnownNodesMap.get(id))
        .filter((n): n is FileNode => Boolean(n)),
    [selectedIds, allKnownNodesMap]
  );

  const updateNodeAcrossStores = useCallback((id: string, authoritativeNode: FileNode) => {
    const applyUpdate = (f: FileNode): FileNode =>
      f.id === id ? { ...authoritativeNode, starred: f.starred } : f;

    setFiles((prev) => prev.map(applyUpdate));
    setSearchResults((prev) => prev.map(applyUpdate));
    setRecentNodes((prev) => prev.map(applyUpdate));
    setStarredNodes((prev) => {
      const existing = prev.get(id);
      if (!existing) return prev;
      const next = new Map(prev);
      next.set(id, { ...authoritativeNode, starred: existing.starred });
      return next;
    });
  }, []);

  // An NFSv4 server may omit MODE even from GETATTR. Updating ownership
  // rebuilds the selected node; that alone must not issue another request.
  const inspected = inspectorOpen && selectedNodes.length === 1 ? selectedNodes[0] : undefined;
  const inspectedId = inspected?.id;
  const inspectedVolume = inspected?.volumeId;
  const inspectedPath = inspected?.path;
  const inspectedMode = inspected?.posixMode;
  useEffect(() => {
    if (!inspectedId || !inspectedVolume || inspectedMode !== undefined || !isNfsVolume(inspectedVolume)) return;

    let cancelled = false;
    void filerApi.storage
      .getNode({ volumeId: inspectedVolume, path: inspectedPath ?? STORAGE_ROOT_PATH })
      .then((node) => {
        if (cancelled || node.id !== inspectedId || node.volumeId !== inspectedVolume) return;
        updateNodeAcrossStores(inspectedId, node);
      })
      .catch(() => {});

    return () => {
      cancelled = true;
    };
  }, [inspectedId, inspectedVolume, inspectedPath, inspectedMode, isNfsVolume, updateNodeAcrossStores]);

  const trashCount = useMemo(
    () =>
      isDemoMode
        ? trashNodes.length
        : recycleBinInfo?.supported
          ? recycleBinInfo.itemCount
          : 0,
    [isDemoMode, trashNodes.length, recycleBinInfo]
  );

  // Transfer popover actions
  const handleCancelTransfer = useCallback(
    (taskId: string) => {
      void filerApi.transfer
        .cancel(taskId)
        .then((updated) => {
          upsertTransferTask(updated, { fromRpcResponse: true });
        })
        .catch((err: unknown) => {
          showToast(err instanceof Error ? err.message : '取消传输任务失败');
        });
    },
    [upsertTransferTask, showToast]
  );

  const handleRetryTransfer = useCallback(
    (taskId: string) => {
      void filerApi.transfer
        .retry(taskId)
        .then((updated) => {
          upsertTransferTask(updated, { fromRpcResponse: true });
        })
        .catch((err: unknown) => {
          showToast(err instanceof Error ? err.message : '重试传输任务失败');
        });
    },
    [upsertTransferTask, showToast]
  );

  const handleClearCompletedTransfers = useCallback(() => {
    setTransfers((prev) => {
      const kept = prev.filter((t) => t.status === 'pending' || t.status === 'running');
      const keptIds = new Set(kept.map((t) => t.id));
      for (const id of Array.from(transferSnapshotMapRef.current.keys())) {
        if (!keptIds.has(id)) {
          transferSnapshotMapRef.current.delete(id);
          transferStatusMapRef.current.delete(id);
        }
      }
      return kept;
    });
    void filerApi.transfer.clearCompleted(true).catch(() => {});
  }, []);

  const askConflictResolution = useCallback(
    (
      mode: 'copy' | 'cut',
      itemName: string,
      targetFolderName: string,
      remainingCount: number
    ): Promise<{ resolution: Exclude<ConflictResolution, 'fail'>; applyToAll: boolean } | null> =>
      new Promise((resolve) => {
        setConflictPrompt({
          mode,
          itemName,
          targetFolderName,
          remainingCount,
          resolve: (choice) => {
            setConflictPrompt(null);
            resolve(choice);
          },
        });
      }),
    []
  );

  // Reconcile cached nodes, search/recent/starred stores, tabs, history, and selection when a folder/file moves or renames.
  const reconcileMovedSubtree = useCallback(
    (oldAddress: StorageAddress, movedNode: FileNode, selectInTabId?: string) => {
      const oldIsNfs = isNfsVolume(oldAddress.volumeId);
      const newIsNfs = isNfsVolume(movedNode.volumeId);
      const newAddress = getNodeAddress(movedNode);
      const oldId = toStorageNodeId(oldAddress, oldIsNfs);

      const rewriteNode = (node: FileNode): FileNode => {
        if (node.id === oldId) {
          return { ...movedNode, starred: node.starred };
        }
        const nodeAddr = getNodeAddress(node);
        if (isAddressWithinSubtree(nodeAddr, oldAddress, oldIsNfs)) {
          const rewritten = rewriteAddressPrefix(
            nodeAddr,
            oldAddress,
            newAddress,
            oldIsNfs,
            newIsNfs
          );
          const nextParentPath =
            getParentStoragePath(rewritten.path, newIsNfs) ?? STORAGE_ROOT_PATH;
          return {
            ...node,
            id: toStorageNodeId(rewritten, newIsNfs),
            volumeId: rewritten.volumeId,
            path: rewritten.path,
            parentPath: nextParentPath,
            parentId: toStorageNodeId(
              { volumeId: rewritten.volumeId, path: nextParentPath },
              newIsNfs
            ),
          };
        }
        return node;
      };

      const isOverwrittenDestination = (node: FileNode): boolean => {
        const nodeAddr = getNodeAddress(node);
        return (
          !isAddressWithinSubtree(nodeAddr, oldAddress, oldIsNfs) &&
          isAddressWithinSubtree(nodeAddr, newAddress, newIsNfs)
        );
      };

      const reconcileList = (prev: FileNode[]): FileNode[] => {
        const byId = new Map<string, FileNode>();
        for (const node of prev) {
          if (isOverwrittenDestination(node)) continue;
          const updated = rewriteNode(node);
          byId.set(updated.id, updated);
        }
        return Array.from(byId.values());
      };

      setFiles(reconcileList);
      setSearchResults(reconcileList);
      setRecentNodes(reconcileList);

      // Reconcile cached loaded folder keys and invalidate pending expansion requests for moved/overwritten subtrees.
      const removedLoadedKeys: string[] = [];
      const addedLoadedKeys: string[] = [];
      for (const cachedKey of Array.from(loadedFolderKeysRef.current)) {
        const parsed = parseStorageNodeId(cachedKey);
        if (!parsed) continue;
        if (isAddressWithinSubtree(parsed, oldAddress, oldIsNfs)) {
          loadedFolderKeysRef.current.delete(cachedKey);
          removedLoadedKeys.push(cachedKey);
          const rewritten = rewriteAddressPrefix(
            parsed,
            oldAddress,
            newAddress,
            oldIsNfs,
            newIsNfs
          );
          const rewrittenKey = toStorageNodeId(rewritten, newIsNfs);
          loadedFolderKeysRef.current.add(rewrittenKey);
          addedLoadedKeys.push(rewrittenKey);
        } else if (isAddressWithinSubtree(parsed, newAddress, newIsNfs)) {
          loadedFolderKeysRef.current.delete(cachedKey);
          removedLoadedKeys.push(cachedKey);
        }
      }
      if (removedLoadedKeys.length > 0 || addedLoadedKeys.length > 0) {
        setLoadedFolderKeys((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of removedLoadedKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          for (const key of addedLoadedKeys) {
            if (!next[key]) {
              next[key] = true;
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }

      const invalidatedMovedKeys: string[] = [];
      for (const pendingKey of Array.from(folderRequestGenerationRef.current.keys())) {
        const parsed = parseStorageNodeId(pendingKey);
        if (
          parsed &&
          (isAddressWithinSubtree(parsed, oldAddress, oldIsNfs) ||
            isAddressWithinSubtree(parsed, newAddress, newIsNfs))
        ) {
          folderRequestGenerationRef.current.set(
            pendingKey,
            (folderRequestGenerationRef.current.get(pendingKey) ?? 0) + 1
          );
          expandingFolderKeysRef.current.delete(pendingKey);
          invalidatedMovedKeys.push(pendingKey);
        }
      }
      if (invalidatedMovedKeys.length > 0) {
        setExpandedFolderLoading((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of invalidatedMovedKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          return changed ? next : prev;
        });
        setExpandedFolderErrors((prev) => {
          const next = { ...prev };
          let changed = false;
          for (const key of invalidatedMovedKeys) {
            if (key in next) {
              delete next[key];
              changed = true;
            }
          }
          return changed ? next : prev;
        });
      }

      setStarredNodes((prev) => {
        if (prev.size === 0) return prev;
        let changed = false;
        const next = new Map<string, FileNode>();
        for (const node of prev.values()) {
          if (isOverwrittenDestination(node)) {
            changed = true;
            continue;
          }
          const updated = rewriteNode(node);
          if (updated !== node) changed = true;
          next.set(updated.id, updated);
        }
        return changed ? next : prev;
      });

      const reconcilePersistedEntries = (
        entries: PersistedPathEntry[]
      ): { entries: PersistedPathEntry[]; changed: boolean } => {
        if (entries.length === 0) return { entries, changed: false };
        let changed = false;
        const byKey = new Map<string, PersistedPathEntry>();
        for (const entry of entries) {
          const entryAddr: StorageAddress = { volumeId: entry.volumeId, path: entry.path };
          const isOverwritten =
            !isAddressWithinSubtree(entryAddr, oldAddress, oldIsNfs) &&
            isAddressWithinSubtree(entryAddr, newAddress, newIsNfs);
          if (isOverwritten) {
            changed = true;
            continue;
          }

          let nextEntry = entry;
          if (isAddressWithinSubtree(entryAddr, oldAddress, oldIsNfs)) {
            const rewritten = rewriteAddressPrefix(
              entryAddr,
              oldAddress,
              newAddress,
              oldIsNfs,
              newIsNfs
            );
            const isExactTarget =
              toStorageNodeId(entryAddr, oldIsNfs) === oldId;
            nextEntry = {
              ...entry,
              volumeId: rewritten.volumeId,
              path: rewritten.path,
              displayName: isExactTarget ? movedNode.name : entry.displayName,
              updatedAtUtc: new Date().toISOString(),
            };
            changed = true;
          }

          byKey.set(getPersistedEntryKey(nextEntry), nextEntry);
        }
        return changed ? { entries: Array.from(byKey.values()), changed: true } : { entries, changed: false };
      };

      const nextFavs = reconcilePersistedEntries(persistedFavoritesRef.current);
      if (nextFavs.changed) {
        persistedFavoritesRef.current = nextFavs.entries;
        favoritesRevisionRef.current += 1;
        void filerApi.config.setFavorites(nextFavs.entries).catch(() => {});
      }

      const nextRecents = reconcilePersistedEntries(persistedRecentsRef.current);
      if (nextRecents.changed) {
        persistedRecentsRef.current = nextRecents.entries;
        recentsRevisionRef.current += 1;
        void filerApi.config.setRecents(nextRecents.entries).catch(() => {});
      }
      setQuickLookId((prev) => {
        if (!prev) return prev;
        if (prev === oldId) return movedNode.id;
        const parsed = parseStorageNodeId(prev, oldIsNfs);
        if (parsed && isAddressWithinSubtree(parsed, oldAddress, oldIsNfs)) {
          const rewritten = rewriteAddressPrefix(
            parsed,
            oldAddress,
            newAddress,
            oldIsNfs,
            newIsNfs
          );
          return toStorageNodeId(rewritten, newIsNfs);
        }
        return prev;
      });
      setClipboard((prev) => {
        if (!prev) return prev;
        let changed = false;
        const nextItems = prev.items.map((itemAddr) => {
          if (isAddressWithinSubtree(itemAddr, oldAddress, oldIsNfs)) {
            changed = true;
            return rewriteAddressPrefix(itemAddr, oldAddress, newAddress, oldIsNfs, newIsNfs);
          }
          return itemAddr;
        });
        return changed
          ? {
              ...prev,
              items: nextItems,
              sourceVolumeId: nextItems[0]?.volumeId ?? prev.sourceVolumeId,
            }
          : prev;
      });

      const rewriteLoc = (loc: SpecialLocation): SpecialLocation => {
        if (loc.type !== 'folder') return loc;
        if (!isAddressWithinSubtree(loc.address, oldAddress, oldIsNfs)) return loc;
        return {
          type: 'folder',
          address: rewriteAddressPrefix(loc.address, oldAddress, newAddress, oldIsNfs, newIsNfs),
        };
      };

      const hiddenAfterMove = !showHiddenRef.current && isHiddenNode(movedNode);
      setTabs((prev) =>
        prev.map((tab) => ({
          ...tab,
          location: rewriteLoc(tab.location),
          history: tab.history.map(rewriteLoc),
          selectedAddresses:
            selectInTabId && tab.id === selectInTabId
              ? (hiddenAfterMove ? [] : [newAddress])
              : tab.selectedAddresses.flatMap((sel) => {
                  if (!isAddressWithinSubtree(sel, oldAddress, oldIsNfs)) return [sel];
                  return hiddenAfterMove ? [] : [rewriteAddressPrefix(sel, oldAddress, newAddress, oldIsNfs, newIsNfs)];
                }),
        }))
      );
    },
    [isNfsVolume]
  );

  reconcileMovedSubtreeRef.current = reconcileMovedSubtree;

  // File Operations
  const cloudAccessHint = managedAccessHint(locationInfo.volume);
  const selectedRestrictedVolume = useMemo(
    () => findNonManageableSource(volumes, selectedNodes),
    [volumes, selectedNodes]
  );

  const writableFolder = activeTab.location.type === 'folder' && !isSearching &&
    locationInfo.volume?.mounted && !isVolumeReadOnly(locationInfo.volume) &&
    (!locationInfo.volume.connectionState || locationInfo.volume.connectionState === 'connected');
  const [creatingEntry, setCreatingEntry] = useState(false);
  const creationTabRef = useRef<string | null>(null);
  creationTabRef.current = writableFolder ? activeTab.id : null;

  const handleNewEntry = async (
    folder: boolean,
    template?: NewFileTemplate
  ) => {
    if (!writableFolder || creatingEntry || activeTab.location.type !== 'folder') return;
    const targetDir = activeTab.location.address;
    const isNfs = isNfsVolume(targetDir.volumeId);
    const folderKey = getStorageAddressKey(targetDir, isNfs);
    const existingNames = new Set(
      files.filter((f) => f.parentId === folderKey && !f.trashed).map((f) => f.name)
    );
    const baseName = folder ? '新建文件夹' : (template?.baseName ?? '新建文件');
    const extension = folder ? '' : (template?.extension ?? '.txt');
    let candidate = baseName + extension;
    let counter = 2;
    while (existingNames.has(candidate)) {
      candidate = `${baseName} ${counter++}${extension}`;
    }

    const destination = {
      volumeId: targetDir.volumeId,
      path: combineForVolume(targetDir.path, candidate, isNfs),
    };
    const generation = navGenerationRef.current;
    setCreatingEntry(true);
    try {
      const created = folder
        ? await filerApi.storage.createDirectory(destination)
        : await filerApi.storage.createFile(destination, { overwrite: false, templateId: template?.id });
      showToast(`已创建${folder ? '文件夹' : '文件'}「${created.name}」`);
      if (generation !== navGenerationRef.current || creationTabRef.current !== activeTab.id) return;
      setFiles((prev) => [...prev.filter((n) => n.id !== created.id), created]);
      updateActiveTab((tab) => ({ ...tab, selectedAddresses: [getNodeAddress(created)] }));
      setRenamingId(created.id);
    } catch (err: unknown) {
      showToast(extractDirectoryError(err, `${baseName}失败`).message);
    } finally {
      setCreatingEntry(false);
    }
  };

  const handleNewFolder = () => void handleNewEntry(true);
  const handleNewFile = (template?: NewFileTemplate) =>
    void handleNewEntry(false, template);

  const handleStartRename = useCallback(
    (nodeId: string) => {
      const target = allKnownNodesMap.get(nodeId);
      if (!target || target.trashed) return;
      const vol = volumes.find((v) => v.id === target.volumeId);
      if (vol && !canManageEntries(vol)) {
        showToast(`存储卷「${vol.name}」${entryRestriction(vol)}，无法重命名`);
        return;
      }
      setRenamingId(nodeId);
    },
    [allKnownNodesMap, volumes, showToast]
  );

  const handleCommitRename = useCallback(
    (id: string, newName: string) => {
      const trimmed = newName.trim();
      setRenamingId(null);
      if (!trimmed) return;

      const target = allKnownNodesMap.get(id);
      if (!target || target.name === trimmed) return;

      const isNfs = isNfsVolume(target.volumeId);
      if (
        trimmed === '.' ||
        trimmed === '..' ||
        trimmed.includes('/') ||
        trimmed.includes('\0') ||
        (!isNfs && trimmed.includes('\\'))
      ) {
        showToast(
          isNfs
            ? '文件名不能包含 /、空字符，且不能为 . 或 ..'
            : '文件名不能包含 /、\\、空字符，且不能为 . 或 ..'
        );
        return;
      }

      const sourceAddr = getNodeAddress(target);
      const parentPath = getParentStoragePath(sourceAddr.path, isNfs) ?? STORAGE_ROOT_PATH;
      const destAddr: StorageAddress = {
        volumeId: target.volumeId,
        path: combineForVolume(parentPath, trimmed, isNfs),
      };

      void (async () => {
        try {
          const renamed = await filerApi.storage.move(sourceAddr, destAddr, 'fail');
          reconcileMovedSubtree(sourceAddr, renamed, activeTab.id);
          showToast(`已重命名为「${renamed.name}」`);
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : '重命名失败');
        }
      })();
    },
    [allKnownNodesMap, isNfsVolume, reconcileMovedSubtree, activeTab.id, showToast]
  );

  // A range may include a folder and its expanded descendants. Recursive
  // operations must not process children separately, even if a root is skipped.
  const recursiveRoots = useCallback((nodes: FileNode[]) => {
    const folders = new Set(nodes.filter((node) => node.kind === 'folder').map((node) => node.id));
    if (!folders.size || nodes.length < 2) return nodes;
    return nodes.filter((node) => {
      const addr = getNodeAddress(node);
      const posix = isNfsVolume(addr.volumeId);
      let parent = getParentStoragePath(addr.path, posix);
      while (parent !== null) {
        if (folders.has(getStorageAddressKey({ ...addr, path: parent }, posix))) return false;
        parent = getParentStoragePath(parent, posix);
      }
      return true;
    });
  }, [isNfsVolume]);

  const handleCopy = useCallback(() => {
    if (selectedNodes.length === 0 || selectedNodes.some((node) => node.trashed)) return;
    const roots = recursiveRoots(selectedNodes);
    setClipboard({
      mode: 'copy',
      items: roots.map(getNodeAddress),
      sourceVolumeId: roots[0].volumeId,
    });
    showToast(`已复制 ${roots.length} 个项目`);
  }, [recursiveRoots, selectedNodes, showToast]);

  const handleCut = useCallback(() => {
    if (selectedNodes.length === 0 || selectedNodes.some((node) => node.trashed)) return;
    if (selectedRestrictedVolume) {
      showToast(`存储卷「${selectedRestrictedVolume.name}」${entryRestriction(selectedRestrictedVolume)}，无法剪切移动`);
      return;
    }
    const roots = recursiveRoots(selectedNodes);
    setClipboard({
      mode: 'cut',
      items: roots.map(getNodeAddress),
      sourceVolumeId: roots[0].volumeId,
    });
    showToast(`已剪切 ${roots.length} 个项目`);
  }, [recursiveRoots, selectedNodes, selectedRestrictedVolume, showToast]);

  // Unified transfer handler (drag-drop & paste) routed through filerApi.transfer.enqueue
  const performTransferToFolder = useCallback(
    (sourceIds: string[], targetAddress: StorageAddress, mode: 'copy' | 'cut') => {
      const targetVol = volumes.find((v) => v.id === targetAddress.volumeId);
      if (!targetVol || !targetVol.mounted) {
        showToast('目标存储卷未挂载，无法执行传输');
        return;
      }
      if (isVolumeReadOnly(targetVol)) {
        showToast(`存储卷「${targetVol.name}」为只读挂载，无法写入`);
        return;
      }

      const targetIsNfs = targetVol.category === 'nfs';
      const targetFolderName =
        getStorageFileName(targetAddress.path, targetIsNfs) || targetVol.name;

      if (sourceIds.length === 0) return;

      const submit = async () => {
        const resolvedSources: FileNode[] = [];
        for (const id of sourceIds) {
          const cached = allKnownNodesMap.get(id);
          if (cached) {
            if (!cached.trashed) resolvedSources.push(cached);
            continue;
          }
          const parsedAddr = parseStorageNodeId(id);
          if (!parsedAddr) continue;
          try {
            const resolved = await filerApi.storage.getNode(parsedAddr);
            if (!resolved.trashed) {
              resolvedSources.push(resolved);
            }
          } catch (err: unknown) {
            const fallbackName =
              getStorageFileName(parsedAddr.path, isNfsVolume(parsedAddr.volumeId)) ||
              parsedAddr.path;
            showToast(err instanceof Error ? err.message : `找不到源项目「${fallbackName}」`);
          }
        }

        const itemsToTransfer = recursiveRoots(resolvedSources);
        if (itemsToTransfer.length === 0) return;
        const readOnlySource = mode === 'cut' && findNonManageableSource(volumes, itemsToTransfer);
        if (readOnlySource) {
          showToast(`存储卷「${readOnlySource.name}」${entryRestriction(readOnlySource)}，无法剪切移动`);
          return;
        }

        let rememberedResolution: Exclude<ConflictResolution, 'fail'> | null = null;
        let enqueuedCount = 0;
        const acceptedCutSources: StorageAddress[] = [];
        let userCancelled = false;

        for (let idx = 0; idx < itemsToTransfer.length && !userCancelled; idx++) {
          const item = itemsToTransfer[idx];
          const srcAddr = getNodeAddress(item);
          const srcIsNfs = isNfsVolume(item.volumeId);
          const srcVol = volumes.find((v) => v.id === item.volumeId);

          // Prevent dropping a folder into itself or one of its descendants.
          if (
            item.kind === 'folder' &&
            isAddressWithinSubtree(targetAddress, srcAddr, srcIsNfs)
          ) {
            showToast(`无法将文件夹「${item.name}」移动到自身或子目录中`);
            continue;
          }

          if (!isValidEntryNameForVolume(item.name, targetIsNfs)) {
            showToast(
              targetIsNfs
                ? `无法传输「${item.name}」：目标文件名包含非法字符`
                : `无法传输「${item.name}」：目标磁盘不支持文件名包含路径分隔符（/ 或 \\）或保留名称`
            );
            continue;
          }

          const normalizedTargetDir = normalizeStoragePath(targetAddress.path, targetIsNfs);
          let destPath: string;
          try {
            destPath = combineForVolume(normalizedTargetDir, item.name, targetIsNfs);
          } catch {
            showToast(`无法传输「${item.name}」：目标路径无效`);
            continue;
          }

          if (
            getParentStoragePath(destPath, targetIsNfs) !== normalizedTargetDir ||
            getStorageFileName(destPath, targetIsNfs) !== item.name
          ) {
            showToast(`无法传输「${item.name}」：目标路径超出所选目录范围`);
            continue;
          }

          const destAddr: StorageAddress = {
            volumeId: targetAddress.volumeId,
            path: destPath,
          };

          if (mode === 'cut' && storageAddressesEqual(srcAddr, destAddr)) {
            continue;
          }

          let resolution: ConflictResolution =
            rememberedResolution && rememberedResolution !== 'skip'
              ? rememberedResolution
              : 'fail';

          while (true) {
            try {
              const task = await filerApi.transfer.enqueue({
                source: srcAddr,
                destination: destAddr,
                operation: mode === 'cut' ? 'move' : 'copy',
                conflictResolution: resolution,
                title: item.name,
                sourceLabel: srcVol?.name ?? srcAddr.volumeId,
                targetLabel: targetFolderName,
              });
              upsertTransferTask(task, { fromRpcResponse: true });
              enqueuedCount++;
              if (mode === 'cut' && task.totalItems !== 0) {
                acceptedCutSources.push(srcAddr);
              }
              break;
            } catch (err: unknown) {
              const isConflict =
                err instanceof BridgeRpcError &&
                (err.storageError?.errorCode === 'ALREADY_EXISTS' || err.code === -32007);

              if (isConflict && resolution === 'fail') {
                if (rememberedResolution === 'skip') {
                  break;
                }
                const choice = await askConflictResolution(
                  mode,
                  item.name,
                  targetFolderName,
                  itemsToTransfer.length - idx - 1
                );
                if (!choice) {
                  userCancelled = true;
                  break;
                }
                if (choice.applyToAll) {
                  rememberedResolution = choice.resolution;
                }
                if (choice.resolution === 'skip') {
                  break;
                }
                resolution = choice.resolution;
                continue;
              }

              showToast(err instanceof Error ? err.message : `传输「${item.name}」失败`);
              break;
            }
          }
        }

        if (mode === 'cut' && acceptedCutSources.length > 0) {
          setClipboard((prev) => {
            if (!prev || prev.mode !== 'cut') return prev;
            const remaining = prev.items.filter(
              (addr) => !acceptedCutSources.some((moved) => storageAddressesEqual(addr, moved))
            );
            if (remaining.length === prev.items.length) return prev;
            return remaining.length > 0
              ? { ...prev, items: remaining, sourceVolumeId: remaining[0].volumeId }
              : null;
          });
        }

        if (enqueuedCount > 0) {
          if (activeFolderRef.current) {
            void refreshDirectory(activeFolderRef.current.address, { silentError: true });
          }
          showToast(
            `已加入传输队列：${mode === 'cut' ? '移动' : '复制'} ${enqueuedCount} 个项目至「${targetFolderName}」`
          );
        }
      };
      // The host's task list can be idle between items or while the conflict prompt is open.
      // Keep a submission lease across the whole operation, including source lookup and preflight.
      void (async () => {
        const submissionId = await filerApi.transfer.beginSubmission();
        try {
          await submit();
        } finally {
          if (submissionId) await filerApi.transfer.endSubmission(submissionId);
        }
      })().catch((err: unknown) => {
        showToast(err instanceof Error ? err.message : '无法提交传输任务');
      });
    },
    [
      volumes,
      allKnownNodesMap,
      isNfsVolume,
      recursiveRoots,
      upsertTransferTask,
      askConflictResolution,
      refreshDirectory,
      showToast,
    ]
  );

  const handlePaste = useCallback(() => {
    if (!clipboard || activeTab.location.type !== 'folder') return;
    const ids = clipboard.items.map((addr) => getStorageAddressKey(addr));
    performTransferToFolder(ids, activeTab.location.address, clipboard.mode);
  }, [clipboard, activeTab.location, performTransferToFolder]);

  const volumeSupportsRecycleBin = useCallback(
    (volumeId?: string | null): boolean => {
      if (!volumeId) return false;
      const vol = volumesRef.current.find((v) => v.id === volumeId);
      // A mapped share is a local provider, but never a local Recycle Bin target.
      if (vol?.driveType === 'network') return false;
      if (vol?.capabilities) {
        return vol.capabilities.supportsRecycleBin;
      }
      return isLocalVolume(volumeId);
    },
    [isLocalVolume]
  );

  const confirmRecycleBinItems = useCallback(
    (ids: string[], restore: boolean) => {
      const wanted = new Set(ids);
      const items = trashNodes.filter((n) => wanted.has(n.id) && n.recycleBinItem);
      if (trashLoading || !ids.length || items.length !== ids.length) {
        showToast('回收站项目已变化，请刷新后重新选择');
        return;
      }

      const shellIds = items.map((n) => n.recycleBinItem!.id);
      setConfirmDialog({
        title: restore ? `将 ${items.length} 个项目放回原处？` : `永久删除 ${items.length} 个项目？`,
        description: restore
          ? '这些项目将恢复到各自的原位置。遇到同名项目时不会自动覆盖。'
          : '将从系统回收站永久删除所选项目，此操作无法撤销。',
        details: items.slice(0, 5).map((n) => n.recycleBinItem!.originalPath || n.name),
        confirmLabel: restore ? '放回原处' : '永久删除',
        destructive: !restore,
        onConfirm: async () => {
          try {
            if (restore) await filerApi.storage.restoreRecycleBinItems(shellIds);
            else await filerApi.storage.deleteRecycleBinItems(shellIds);
            showToast(restore ? `已还原 ${items.length} 个项目` : `已永久删除 ${items.length} 个项目`);
          } catch (err) {
            showToast(err instanceof Error ? err.message : '回收站操作未完成，请刷新后重试');
          } finally {
            // A Shell batch can be partially completed on cancellation or error.
            await refreshRecycleBinInfo();
          }
        },
      });
    },
    [trashNodes, trashLoading, showToast, refreshRecycleBinInfo]
  );

  const systemTrashView = !isDemoMode && isTrashView;

  const executeDeleteNodes = useCallback(
    async (nodes: FileNode[], permanent: boolean) => {
      let deletedCount = 0;
      const deletedRoots: Array<{ address: StorageAddress; isNfs: boolean }> = [];

      // A refresh during a batch must not turn a recycle request into an
      // unconfirmed permanent delete. The provider rejects stale requests.
      const useRecycleBin = !permanent;
      for (const node of recursiveRoots(nodes)) {
        const addr = getNodeAddress(node);
        try {
          await filerApi.storage.delete(addr, {
            recursive: true,
            useRecycleBin,
          });
          deletedCount++;
          deletedRoots.push({ address: addr, isNfs: isNfsVolume(node.volumeId) });
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : `删除「${node.name}」失败`);
        }
      }

      if (deletedCount > 0) {
        const isDeletedAddress = (addr: StorageAddress): boolean =>
          deletedRoots.some((root) => isAddressWithinSubtree(addr, root.address, root.isNfs));
        const isDeletedNode = (node: FileNode): boolean =>
          isDeletedAddress(getNodeAddress(node));

        const deletedLoadedKeys: string[] = [];
        for (const cachedKey of Array.from(loadedFolderKeysRef.current)) {
          const parsed = parseStorageNodeId(cachedKey);
          if (parsed && isDeletedAddress(parsed)) {
            loadedFolderKeysRef.current.delete(cachedKey);
            deletedLoadedKeys.push(cachedKey);
          }
        }
        const invalidatedPendingKeys: string[] = [];
        for (const pendingKey of Array.from(folderRequestGenerationRef.current.keys())) {
          const parsed = parseStorageNodeId(pendingKey);
          if (parsed && isDeletedAddress(parsed)) {
            folderRequestGenerationRef.current.set(
              pendingKey,
              (folderRequestGenerationRef.current.get(pendingKey) ?? 0) + 1
            );
            expandingFolderKeysRef.current.delete(pendingKey);
            invalidatedPendingKeys.push(pendingKey);
          }
        }
        if (invalidatedPendingKeys.length > 0) {
          setExpandedFolderLoading((prev) => {
            const next = { ...prev };
            let changed = false;
            for (const key of invalidatedPendingKeys) {
              if (key in next) {
                delete next[key];
                changed = true;
              }
            }
            return changed ? next : prev;
          });
          setExpandedFolderErrors((prev) => {
            const next = { ...prev };
            let changed = false;
            for (const key of invalidatedPendingKeys) {
              if (key in next) {
                delete next[key];
                changed = true;
              }
            }
            return changed ? next : prev;
          });
        }
        if (deletedLoadedKeys.length > 0) {
          setLoadedFolderKeys((prev) => {
            const next = { ...prev };
            let changed = false;
            for (const key of deletedLoadedKeys) {
              if (key in next) {
                delete next[key];
                changed = true;
              }
            }
            return changed ? next : prev;
          });
        }

        setFiles((prev) => prev.filter((n) => !isDeletedNode(n)));
        setSearchResults((prev) => prev.filter((n) => !isDeletedNode(n)));
        setRecentNodes((prev) => prev.filter((n) => !isDeletedNode(n)));
        setStarredNodes((prev) => {
          if (prev.size === 0) return prev;
          let changed = false;
          const next = new Map<string, FileNode>();
          for (const [key, node] of prev.entries()) {
            if (isDeletedNode(node)) {
              changed = true;
            } else {
              next.set(key, node);
            }
          }
          return changed ? next : prev;
        });

        const nextPersistedFavs = persistedFavoritesRef.current.filter(
          (entry) => !isDeletedAddress({ volumeId: entry.volumeId, path: entry.path })
        );
        if (nextPersistedFavs.length !== persistedFavoritesRef.current.length) {
          persistedFavoritesRef.current = nextPersistedFavs;
          favoritesRevisionRef.current += 1;
          void filerApi.config.setFavorites(nextPersistedFavs).catch(() => {});
        }

        const nextPersistedRecents = persistedRecentsRef.current.filter(
          (entry) => !isDeletedAddress({ volumeId: entry.volumeId, path: entry.path })
        );
        if (nextPersistedRecents.length !== persistedRecentsRef.current.length) {
          persistedRecentsRef.current = nextPersistedRecents;
          recentsRevisionRef.current += 1;
          void filerApi.config.setRecents(nextPersistedRecents).catch(() => {});
        }
        setQuickLookId((prev) => {
          if (!prev) return prev;
          const parsed = parseStorageNodeId(prev);
          return parsed && isDeletedAddress(parsed) ? null : prev;
        });
        setClipboard((prev) => {
          if (!prev) return prev;
          const remaining = prev.items.filter((addr) => !isDeletedAddress(addr));
          if (remaining.length === prev.items.length) return prev;
          return remaining.length > 0 ? { ...prev, items: remaining } : null;
        });
        setTabs((prev) =>
          prev.map((tab) => {
            const remaining = tab.selectedAddresses.filter((addr) => !isDeletedAddress(addr));
            return remaining.length === tab.selectedAddresses.length
              ? tab
              : { ...tab, selectedAddresses: remaining };
          })
        );

        void refreshRecycleBinInfo();
        if (activeFolderRef.current) {
          void refreshDirectory(activeFolderRef.current.address, { silentError: true });
        }
        showToast(
          permanent
            ? `已永久删除 ${deletedCount} 个项目`
            : `已将 ${deletedCount} 个项目移至回收站`
        );
      }
    },
    [isNfsVolume, recursiveRoots, refreshRecycleBinInfo, refreshDirectory, showToast]
  );

  const handleShortcutDrop = (target: SystemFolder | 'trash', mode: 'cut' | 'copy' = 'cut') => {
    setDraggingIds([]);
    const nodes: FileNode[] = [];
    for (const id of draggingIds) {
      const node = allKnownNodesMap.get(id);
      const volume = volumes.find((item) => item.id === node?.volumeId);
      if (
        !volume?.mounted || !node?.path || node.trashed || node.path === STORAGE_ROOT_PATH ||
        !matchesDropAddress(id, getNodeAddress(node))
      ) {
        showToast('拖动的项目已不可用，请重新选择。');
        return;
      }
      if (target === 'trash' && (
        volume.category !== 'local' || isVolumeReadOnly(volume) || !volumeSupportsRecycleBin(volume.id)
      )) {
        showToast('所选项目无法全部移到废纸篓，未删除任何项目。');
        return;
      }
      nodes.push(node);
    }
    if (!nodes.length) return;
    if (target !== 'trash') {
      if (!target.exists || !matchesDropAddress(target.nodeId, target.address)) {
        showToast('目标系统目录不可用。');
        return;
      }
      performTransferToFolder(draggingIds, target.address, mode);
    } else {
      // Never turn a drop onto the Recycle Bin into a permanent delete.
      void executeDeleteNodes(nodes, false);
    }
  };

  const handlePermanentDeleteSelected = useCallback(() => {
    if (systemTrashView || selectedNodes.some((n) => n.recycleBinItem)) {
      confirmRecycleBinItems(selectedIds, false);
      return;
    }
    if (selectedNodes.length === 0) return;
    if (selectedRestrictedVolume) {
      showToast(`存储卷「${selectedRestrictedVolume.name}」${entryRestriction(selectedRestrictedVolume)}，无法删除`);
      return;
    }

    setConfirmDialog({
      title: `永久删除 ${selectedNodes.length} 个项目？`,
      description: '永久删除后无法从回收站还原，请确认是否继续。',
      details: selectedNodes.slice(0, 5).map((n) => n.name),
      confirmLabel: '永久删除',
      destructive: true,
      onConfirm: () => executeDeleteNodes(selectedNodes, true),
    });
  }, [systemTrashView, selectedIds, confirmRecycleBinItems, selectedNodes, selectedRestrictedVolume, executeDeleteNodes, showToast]);

  const handleDeleteSelected = useCallback(() => {
    if (systemTrashView || selectedNodes.some((n) => n.recycleBinItem)) {
      confirmRecycleBinItems(selectedIds, false);
      return;
    }
    if (selectedNodes.length === 0) return;
    if (selectedRestrictedVolume) {
      showToast(`存储卷「${selectedRestrictedVolume.name}」${entryRestriction(selectedRestrictedVolume)}，无法删除`);
      return;
    }

    const allSupportRecycleBin = selectedNodes.every((n) => volumeSupportsRecycleBin(n.volumeId));
    if (allSupportRecycleBin && !isTrashView) {
      void executeDeleteNodes(selectedNodes, false);
      return;
    }

    const hasRemoteNfs = selectedNodes.some((n) => isNfsVolume(n.volumeId));
    setConfirmDialog({
      title: hasRemoteNfs
        ? `删除 ${selectedNodes.length} 个远程项目？`
        : `永久删除 ${selectedNodes.length} 个项目？`,
      description: hasRemoteNfs
        ? 'NFS 共享目录不支持系统回收站，删除操作将立即从服务器移除文件且无法恢复。'
        : '当前存储卷不支持系统回收站，删除操作将永久移除文件且无法恢复。',
      details: selectedNodes.slice(0, 5).map((n) => n.name),
      confirmLabel: hasRemoteNfs ? '确认删除' : '永久删除',
      destructive: true,
      onConfirm: () => executeDeleteNodes(selectedNodes, true),
    });
  }, [
    systemTrashView,
    selectedIds,
    confirmRecycleBinItems,
    selectedNodes,
    selectedRestrictedVolume,
    volumeSupportsRecycleBin,
    isNfsVolume,
    isTrashView,
    executeDeleteNodes,
    showToast,
  ]);

  const handleRestoreFromTrash = useCallback(
    (ids: string[]) => {
      if (!isDemoMode) {
        confirmRecycleBinItems(ids, true);
        return;
      }
      if (ids.length === 0) return;
      const addresses = ids
        .map((id) => parseStorageNodeId(id))
        .filter((a): a is StorageAddress => Boolean(a));
      filerApi.storage.restoreDemoTrash(addresses);
      setTrashNodes(filerApi.storage.listDemoTrash());
      void refreshRecycleBinInfo();
      showToast(`已还原 ${addresses.length} 个项目`);
    },
    [isDemoMode, confirmRecycleBinItems, refreshRecycleBinInfo, showToast]
  );

  const handleEmptyTrash = useCallback(() => {
    setConfirmDialog({
      title: '清空废纸篓？',
      description: '将永久移除废纸篓中的所有项目，此操作无法撤销。',
      confirmLabel: '清空废纸篓',
      destructive: true,
      onConfirm: async () => {
        try {
          await filerApi.storage.emptyRecycleBin();
          if (isDemoMode) {
            setTrashNodes([]);
          }
          showToast('已清空废纸篓');
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : '清空废纸篓失败');
        } finally {
          await refreshRecycleBinInfo();
        }
      },
    });
  }, [isDemoMode, refreshRecycleBinInfo, showToast]);

  const handleOpenSystemRecycleBin = useCallback(() => {
    void filerApi.storage
      .openRecycleBin()
      .then((res) => {
        if (!res.opened) {
          showToast('当前环境不支持直接打开 Windows 系统回收站');
        }
      })
      .catch((err: unknown) => {
        showToast(err instanceof Error ? err.message : '打开系统回收站失败');
      });
  }, [showToast]);

  const handleOpenExternal = useCallback(
    async (node: FileNode) => {
      if (!isLocalVolume(node.volumeId) || !isDesktopHost) {
        showToast('仅本地磁盘文件支持调用 Windows 默认程序打开');
        return;
      }
      try {
        await filerApi.storage.openWithDefaultApp(getNodeAddress(node));
        recordRecentNode(node);
      } catch (err: unknown) {
        showToast(err instanceof Error ? err.message : '无法使用默认程序打开文件');
      }
    },
    [isLocalVolume, isDesktopHost, recordRecentNode, showToast]
  );

  const handleFollowSymlink = useCallback(
    async (node: FileNode) => {
      if (isNfsVolume(node.volumeId)) {
        try {
          const resolved = await filerApi.nfs.resolveSymlink(getNodeAddress(node));
          const targetNode = resolved.targetNode;
          const targetAddr = getNodeAddress(targetNode);
          setFiles((prev) => [...prev.filter((n) => n.id !== targetNode.id), targetNode]);
          if (targetNode.kind === 'folder') {
            navigateTo({ type: 'folder', address: targetAddr });
          } else {
            const parentPath = getParentStoragePath(targetAddr.path, true) ?? STORAGE_ROOT_PATH;
            navigateTo({
              type: 'folder',
              address: { volumeId: targetAddr.volumeId, path: parentPath },
            });
            updateActiveTab((tab) => ({ ...tab, selectedAddresses: [targetAddr] }));
          }
          showToast(`已跳转至符号链接目标：${resolved.targetPath}`);
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : '解析符号链接目标失败');
        }
      } else {
        showToast('当前仅 NFS 共享卷支持符号链接目标追踪');
      }
    },
    [isNfsVolume, navigateTo, updateActiveTab, showToast]
  );

  const handleOpenNode = useCallback(
    (node: FileNode) => {
      if (node.trashed) {
        showToast('请先从废纸篓还原后再打开此项目');
        return;
      }
      if (node.kind === 'folder') {
        navigateTo({ type: 'folder', address: getNodeAddress(node) });
        return;
      }
      if ((node.kind === 'symlink' || node.isSymlink) && isNfsVolume(node.volumeId)) {
        void handleFollowSymlink(node);
        return;
      }
      recordRecentNode(node);
      if (isLocalVolume(node.volumeId) && isDesktopHost) {
        void handleOpenExternal(node);
      } else {
        setQuickLookId(node.id);
      }
    },
    [navigateTo, isNfsVolume, handleFollowSymlink, recordRecentNode, isLocalVolume, isDesktopHost, handleOpenExternal, showToast]
  );

  const handleRevealInExplorer = useCallback(
    async (targetNode: FileNode | null) => {
      const targetAddress = targetNode
        ? getNodeAddress(targetNode)
        : activeTab.location.type === 'folder'
          ? activeTab.location.address
          : null;

      if (!targetAddress || !isLocalVolume(targetAddress.volumeId) || !isDesktopHost) {
        showToast('仅本地磁盘项目支持在资源管理器中显示');
        return;
      }

      try {
        await filerApi.storage.revealInExplorer(targetAddress);
      } catch (err: unknown) {
        showToast(err instanceof Error ? err.message : '无法打开 Windows 资源管理器');
      }
    },
    [activeTab.location, isLocalVolume, isDesktopHost, showToast]
  );

  const handleCopyFullPath = useCallback(
    async (targetNode: FileNode | null) => {
      const targetAddress = targetNode
        ? getNodeAddress(targetNode)
        : activeTab.location.type === 'folder'
          ? activeTab.location.address
          : null;

      if (!targetAddress) return;

      let pathToCopy = `${targetAddress.volumeId}:${targetAddress.path}`;
      if (isLocalVolume(targetAddress.volumeId) && isDesktopHost) {
        try {
          const resolved = await filerApi.storage.resolveNativePath(targetAddress);
          pathToCopy = resolved.nativePath;
        } catch {
          // Fall back to virtual path.
        }
      } else {
        pathToCopy = formatAddress(targetAddress, volumes);
      }

      try {
        await navigator.clipboard?.writeText(pathToCopy);
        showToast(`已复制路径：${pathToCopy}`);
      } catch {
        showToast(`路径：${pathToCopy}`);
      }
    },
    [activeTab.location, isLocalVolume, isDesktopHost, volumes, showToast]
  );

  const handleToggleStar = useCallback(
    (id: string) => {
      const target = allKnownNodesMap.get(id);
      if (!target || target.trashed) return;
      const nextStarred = !starredNodesRef.current.has(id);
      if (!nextStarred) clearVirtualSelection('favorites', id);

      setFiles((prev) =>
        prev.map((f) => (f.id === id ? { ...f, starred: nextStarred } : f))
      );
      setSearchResults((prev) =>
        prev.map((f) => (f.id === id ? { ...f, starred: nextStarred } : f))
      );
      setRecentNodes((prev) =>
        prev.map((f) => (f.id === id ? { ...f, starred: nextStarred } : f))
      );
      setStarredNodes((prev) => {
        const next = new Map(prev);
        if (nextStarred) {
          next.set(id, { ...target, starred: true });
        } else {
          next.delete(id);
        }
        return next;
      });

      const entry = toPersistedPathEntry(target);
      const entryKey = getPersistedEntryKey(entry);
      const nextPersisted = nextStarred
        ? [
            entry,
            ...persistedFavoritesRef.current.filter(
              (item) => getPersistedEntryKey(item) !== entryKey
            ),
          ]
        : persistedFavoritesRef.current.filter(
            (item) => getPersistedEntryKey(item) !== entryKey
          );
      persistedFavoritesRef.current = nextPersisted;
      favoritesRevisionRef.current += 1;
      void filerApi.config.setFavorites(nextPersisted).catch(() => {});
    },
    [allKnownNodesMap, clearVirtualSelection]
  );

  const handleUpdatePosixBit = useCallback(
    (id: string, bit: number) => {
      const targetNode = allKnownNodesMap.get(id);
      if (!targetNode || !isNfsVolume(targetNode.volumeId)) return;

      const vol = volumes.find((v) => v.id === targetNode.volumeId);
      if (vol && isVolumeReadOnly(vol)) {
        showToast(`存储卷「${vol.name}」为只读挂载，无法修改权限`);
        return;
      }

      setPosixUpdatingNodeId(id);
      void (async () => {
        try {
          let currentMode = targetNode.posixMode;
          if (currentMode === undefined) {
            const fresh = await filerApi.storage.getNode(getNodeAddress(targetNode));
            currentMode = fresh.posixMode;
          }
          if (currentMode === undefined) {
            showToast('无法获取该项目的 POSIX 权限位');
            return;
          }
          const nextMode = (currentMode ^ bit) & 0o7777;
          const updatedNode = await filerApi.nfs.setPosixMode({
            volumeId: targetNode.volumeId,
            path: targetNode.path ?? STORAGE_ROOT_PATH,
            posixMode: nextMode,
          });
          updateNodeAcrossStores(id, updatedNode);
          showToast(updatedNode.posixMode === undefined
            ? '已提交权限变更，服务端未返回权限位'
            : `已更新权限为 ${formatPosixOctal(updatedNode.posixMode)}`);
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : '修改 POSIX 权限失败');
        } finally {
          setPosixUpdatingNodeId(null);
        }
      })();
    },
    [allKnownNodesMap, isNfsVolume, volumes, updateNodeAcrossStores, showToast]
  );

  const handleRefreshDisks = async () => {
    if (refreshingDisks || volumesLoading || bootstrapError) return;
    setRefreshingDisks(true);
    try {
      const updated = await syncAllVolumes(false, { refreshLocal: true });
      if (!updated) return;
      const active = activeFolderRef.current?.address;
      if (active && updated.some((v) => v.id === active.volumeId && v.category === 'local' && v.mounted)) {
        void refreshDirectory(active);
      }
      showToast('已刷新本地磁盘');
    } finally {
      setRefreshingDisks(false);
    }
  };

  const handleCheckNfs = async (volumeId: string) => {
    const isMounted = (v: StorageVolume) => v.id === volumeId && v.category === 'nfs' &&
      v.mounted && v.connectionState !== 'reconnecting';
    const target = volumesRef.current.find(isMounted);
    if (!target || checkingNfsId || reconnectingVolumeIdsRef.current.has(volumeId)) return;
    const stillMounted = () => checkingNfsRef.current === volumeId &&
      !reconnectingVolumeIdsRef.current.has(volumeId) && volumesRef.current.some(isMounted);

    checkingNfsRef.current = volumeId;
    setCheckingNfsId(volumeId);
    try {
      const results = await filerApi.nfs.checkHealth(volumeId);
      if (!stillMounted()) return;
      const health = results.find((v) => v.id === volumeId && v.category === 'nfs');
      if (!health) throw new Error('未找到此 NFS 挂载，请重新连接');
      const state = health.mounted ? health.connectionState ?? 'connected' : 'disconnected';
      nfsConnectionStatesRef.current.set(volumeId, state);
      setVolumes((prev) => prev.map((v) => isMounted(v) ? {
        ...v,
        connectionState: state,
        connectionError: health.connectionError,
        lastCheckedAtUtc: health.lastCheckedAtUtc,
      } : v));
      if (state !== 'connected') {
        showToast(health.connectionError || `NFS「${target.name}」未连接，无法刷新容量`);
        return;
      }

      const stat = await filerApi.nfs.getVolumeStat(volumeId);
      if (!stillMounted() || nfsConnectionStatesRef.current.get(volumeId) !== 'connected') return;
      if (stat.volumeId !== volumeId) throw new Error('NFS 容量信息与当前挂载不匹配');
      setVolumes((prev) => prev.map((v) => isMounted(v)
        ? { ...v, totalBytes: stat.totalBytes, usedBytes: stat.usedBytes }
        : v
      ));
      showToast(`NFS「${target.name}」连接正常，已刷新容量`);
    } catch (err: unknown) {
      if (stillMounted()) showToast(extractDirectoryError(err, '检查 NFS 连接或刷新容量失败').message);
    } finally {
      checkingNfsRef.current = null;
      setCheckingNfsId(null);
    }
  };

  const handleToggleMount = useCallback(
    (volumeId: string) => {
      const target = volumes.find((v) => v.id === volumeId);
      if (!target || target.category === 'local') return;

      if (target.category === 'nfs') {
        if (checkingNfsRef.current === volumeId) checkingNfsRef.current = null;
        void (async () => {
          try {
            if (!target.mounted && target.nfsConfig) {
              const cleanName = target.name.replace(/\s*\(未挂载\)$/, '');
              const remounted = await filerApi.nfs.mount({
                volumeId: target.id,
                displayName: cleanName,
                config: target.nfsConfig,
              });
              savedNfsMountsRef.current = [
                ...savedNfsMountsRef.current.filter((m) => m.volumeId !== remounted.id),
                {
                  volumeId: remounted.id,
                  displayName: remounted.name,
                  config: remounted.nfsConfig ?? target.nfsConfig,
                  autoMount: true,
                  lastMountedAtUtc: new Date().toISOString(),
                },
              ];
              await syncAllVolumes(false);
              navigateTo({ type: 'folder', address: getVolumeRootAddress(remounted) });
              showToast(`已重新挂载「${remounted.name}」`);
            } else {
              await filerApi.nfs.unmount(volumeId);
              savedNfsMountsRef.current = savedNfsMountsRef.current.map((m) =>
                m.volumeId === volumeId ? { ...m, autoMount: false } : m
              );
              await syncAllVolumes(false);
              showToast(`已卸载「${target.name}」`);
            }
          } catch (err: unknown) {
            showToast(err instanceof Error ? err.message : '切换挂载状态失败');
          }
        })();
        return;
      }

      if (target.category === 'cloud') {
        void (async () => {
          try {
            if (!target.mounted) {
              const reconnected = await filerApi.cloud.reconnect(volumeId);
              savedCloudMountsRef.current = savedCloudMountsRef.current.map((m) =>
                m.volumeId === reconnected.id
                  ? { ...m, autoMount: true, lastMountedAtUtc: new Date().toISOString() }
                  : m
              );
              await syncAllVolumes(false);
              navigateTo({ type: 'folder', address: getVolumeRootAddress(reconnected) });
              showToast(`已重新连接「${reconnected.name}」`);
            } else {
              await filerApi.cloud.unmount(volumeId, false);
              savedCloudMountsRef.current = savedCloudMountsRef.current.map((m) =>
                m.volumeId === volumeId ? { ...m, autoMount: false } : m
              );
              await syncAllVolumes(false);
              showToast(`已断开「${target.name}」`);
            }
          } catch (err: unknown) {
            if (!target.mounted) checkDrive(volumeId, false);
            showToast(err instanceof Error ? err.message : '切换云盘连接状态失败');
          }
        })();
      }
    },
    [volumes, syncAllVolumes, navigateTo, showToast, checkDrive]
  );

  const handleReconnectNfs = useCallback(
    (volumeId: string) => {
      const target = volumesRef.current.find((v) => v.id === volumeId);
      if (!target || target.category !== 'nfs') return;
      if (reconnectingVolumeIdsRef.current.has(volumeId)) return;

      const startNavGeneration = navGenerationRef.current;
      if (checkingNfsRef.current === volumeId) checkingNfsRef.current = null;
      reconnectingVolumeIdsRef.current.add(volumeId);
      nfsConnectionStatesRef.current.set(volumeId, 'reconnecting');
      setVolumes((prev) =>
        prev.map((v) =>
          v.id === volumeId
            ? {
                ...v,
                connectionState: 'reconnecting',
                connectionError: undefined,
              }
            : v
        )
      );

      void (async () => {
        try {
          let reconnected: StorageVolume;
          if (target.mounted) {
            reconnected = await filerApi.nfs.reconnect(volumeId);
          } else if (target.nfsConfig) {
            const cleanName = target.name.replace(/\s*\(未挂载\)$/, '');
            reconnected = await filerApi.nfs.mount({
              volumeId: target.id,
              displayName: cleanName,
              config: target.nfsConfig,
            });
          } else {
            reconnected = await filerApi.nfs.reconnect(volumeId);
          }

          nfsConnectionStatesRef.current.set(reconnected.id, 'connected');
          // A reconnect reuses the live session's config; edits apply only on remount.
          const saved = savedNfsMountsRef.current.find((m) => m.volumeId === reconnected.id);
          savedNfsMountsRef.current = [
            ...savedNfsMountsRef.current.filter((m) => m.volumeId !== reconnected.id),
            {
              volumeId: reconnected.id,
              displayName: reconnected.name,
              config: reconnected.nfsConfig ?? target.nfsConfig!,
              ...saved,
              autoMount: true,
              lastMountedAtUtc: new Date().toISOString(),
            },
          ];

          await syncAllVolumes(false);
          const currentActiveFolder = activeFolderRef.current;
          if (currentActiveFolder && currentActiveFolder.address.volumeId === volumeId) {
            setDirectoryError(null);
            await refreshDirectory(currentActiveFolder.address, {
              silentError: false,
              forceLoading: true,
            });
          } else if (!target.mounted && navGenerationRef.current === startNavGeneration) {
            navigateTo({ type: 'folder', address: getVolumeRootAddress(reconnected) });
          }
          showToast(`已重新连接 NFS「${reconnected.name}」`);
        } catch (err: unknown) {
          const errState = extractDirectoryError(err, '重连 NFS 共享失败');
          nfsConnectionStatesRef.current.set(volumeId, 'disconnected');
          setVolumes((prev) =>
            prev.map((v) =>
              v.id === volumeId
                ? {
                    ...v,
                    connectionState: 'disconnected',
                    connectionError: errState.message,
                  }
                : v
            )
          );
          const currentActiveFolder = activeFolderRef.current;
          if (currentActiveFolder && currentActiveFolder.address.volumeId === volumeId) {
            setDirectoryError(errState);
          }
          showToast(errState.message);
        } finally {
          reconnectingVolumeIdsRef.current.delete(volumeId);
        }
      })();
    },
    [navigateTo, refreshDirectory, showToast, syncAllVolumes]
  );

  const handleOpenFeedbackFromError = useCallback((errorText?: string) => {
    if (capturingFeedbackScreenshotRef.current) return;
    capturingFeedbackScreenshotRef.current = true;
    void (async () => {
      try {
        const screenshot = await capturePageScreenshot({ filename: '当前页面截图.png' });
        setFeedbackInitialAttachments(screenshot ? [screenshot] : []);
        setFeedbackInitialError(errorText ?? '');
        setFeedbackModalOpen(true);
      } finally {
        capturingFeedbackScreenshotRef.current = false;
      }
    })();
  }, []);

  // Subscribe to update progress events and fetch initial updater status.
  useEffect(() => {
    const unsubscribe = filerApi.events.onUpdateProgress((evt) => {
      if (evt.version && /-release\.g[0-9a-f]{12}$/.test(evt.version) !== previewUpdatesEnabled) return;
      setUpdateProgress(evt);
      if (evt.phase === 'error') {
        if (evt.message) {
          setUpdateActionError(evt.message);
        }
        if (!evt.downloadedFilePath) {
          setUpdateCheckResult((prev) =>
            prev && (!evt.version || prev.release?.version === evt.version)
              ? { ...prev, downloadedFilePath: null }
              : prev
          );
        }
      } else if (evt.phase === 'waiting') {
        setUpdateModalOpen(true);
      } else if (evt.phase === 'cancelled') {
        setUpdateCheckResult((prev) =>
          prev && (!evt.version || prev.release?.version === evt.version)
            ? { ...prev, downloadedFilePath: null }
            : prev
        );
      } else if (evt.phase === 'ready' || evt.phase === 'downloading') {
        setUpdateActionError(null);
      }
    });

    if (!isDemoMode && updateGeneration.current === 0) {
      void filerApi.updates
        .getStatus()
        .then((status) => {
          if (updateGeneration.current !== 0) return;
          if (status.currentVersion) {
            setAppVersion(status.currentVersion);
          }
          if (status.lastCheck) {
            setUpdateCheckResult(status.lastCheck);
          }
          if (status.progress && status.progress.phase !== 'idle') {
            setUpdateProgress(status.progress);
          }
        })
        .catch(() => {
          // Silently ignore if host does not support updater yet.
        });
    }

    return unsubscribe;
  }, [isDemoMode, previewUpdatesEnabled]);

  // Navigating WebView2 alone is not a successful restart. Wait until the actual UI
  // has restored the configuration, volumes and tabs before committing the slot.
  useEffect(() => {
    if (!configHydrated || isDemoMode) return;
    void filerApi.updates.confirmStartup().then(preferences => {
      if (updateGeneration.current === 0) {
        setPendingStableReturn(Boolean(preferences.stableReturnAfterUtc));
      }
    }).catch(() => showToast('未能确认更新，原版本仍可从快捷方式启动。'));
  }, [configHydrated, isDemoMode, showToast]);

  const restartForUpdate = useCallback(async (version: string, generation: number) => {
    if (!flushUpdateSession.current) throw new Error('请等待标签页恢复完成后重试更新。');
    await Promise.all([flushUiPreferences.current?.(), flushUpdateSession.current()]);
    if (generation !== updateGeneration.current) return;
    const installed = await filerApi.updates.install(version);
    if (generation === updateGeneration.current && installed.message) showToast(installed.message);
  }, [showToast]);

  // A channel switch invalidates earlier checks, queued callbacks and downloaded results.
  const checkUpdates = useCallback(async (
    generation: number, preview: boolean, returning: boolean, silent: boolean
  ) => {
    if (generation !== updateGeneration.current || updateBusy.current) return;
    if (!silent) hasRunStartupUpdateCheckRef.current = true;
    updateBusy.current = true;
    if (!silent) {
      setUpdateModalOpen(true);
      setUpdateActionError(null);
      setCheckingForUpdates(true);
    }
    try {
      const result = await filerApi.updates.check({ includeSkipped: !silent });
      if (generation !== updateGeneration.current) return;
      setAppVersion(result.currentVersion);
      setCheckingForUpdates(false);
      if (silent && result.error) return;
      setUpdateCheckResult(result);
      const version = result.release?.version;
      setUpdateProgress(prev => prev?.version === version ? prev : null);
      if (result.error || !result.updateAvailable || !version) return;
      const automaticDownload = preview || returning;
      if (!automaticDownload && !silent) return; // Manual checks keep the download button.

      if (preview !== /^\d+\.\d+\.\d+-release\.g[0-9a-f]{12}$/.test(version) ||
          (returning && !/^\d+\.\d+\.\d+$/.test(version))) {
        setUpdateCheckResult(null);
        throw new Error('更新源返回了不属于当前通道的版本，已停止安装。');
      }
      if (result.installKind !== 'installed' || result.restartInterrupted) return;

      const downloaded = await filerApi.updates.download(version);
      if (generation !== updateGeneration.current) return;
      const prepared = withVerifiedDownload(result, downloaded);
      setUpdateCheckResult(prepared);
    } catch (err: unknown) {
      if (generation === updateGeneration.current && !isAbortError(err)) {
        setUpdateActionError(err instanceof Error ? err.message : '更新失败，请重试。');
      }
    } finally {
      if (generation === updateGeneration.current) {
        updateBusy.current = false;
        setCheckingForUpdates(false);
      }
    }
  }, []);

  useEffect(() => {
    if (backgroundUpdateTrial || !configHydrated || isDemoMode || (!autoCheckUpdates && !pendingStableReturn) ||
        hasRunStartupUpdateCheckRef.current) return;
    const generation = updateGeneration.current;
    const timer = window.setTimeout(() => {
      if (hasRunStartupUpdateCheckRef.current) return;
      hasRunStartupUpdateCheckRef.current = true;
      void checkUpdates(generation, previewUpdatesEnabled, pendingStableReturn, true);
    }, 1500);
    return () => window.clearTimeout(timer);
  }, [backgroundUpdateTrial, configHydrated, autoCheckUpdates, isDemoMode, pendingStableReturn, previewUpdatesEnabled, checkUpdates]);

  useEffect(() => {
    if (backgroundUpdateTrial || !pendingStableReturn || isDemoMode || !configHydrated) return;
    const id = window.setInterval(() => {
      if (!updateModalOpen) void checkUpdates(updateGeneration.current, false, true, true);
    }, 30 * 60 * 1000);
    return () => window.clearInterval(id);
  }, [backgroundUpdateTrial, configHydrated, isDemoMode, pendingStableReturn, updateModalOpen, checkUpdates]);

  const handleToggleAutoCheckUpdates = useCallback(() => {
    setAutoCheckUpdates((prev) => {
      const next = !prev;
      void filerApi.config.updateUpdates({ autoCheckOnStartup: next }).catch(() => {});
      return next;
    });
  }, []);

  const handleTogglePreviewUpdates = useCallback(() => {
    if (isDemoMode) {
      showToast('演示模式不支持切换在线更新通道。');
      return;
    }

    const next = !previewUpdatesEnabled;
    const generation = ++updateGeneration.current;
    hasRunStartupUpdateCheckRef.current = true;
    updateBusy.current = true;
    setPreviewUpdatesEnabled(next);
    setPendingStableReturn(!next);
    setUpdateActionError(null);
    setUpdateCheckResult(null);
    setUpdateProgress(null);
    setCheckingForUpdates(next);
    if (next) setUpdateModalOpen(true);

    // Only serialize the short config writes. Never queue OFF behind a long download.
    channelWrites.current = channelWrites.current.then(async () => {
      try {
        const saved = await filerApi.config.updateUpdates({ previewEnabled: next });
        if (generation !== updateGeneration.current) return;
        if (saved.previewEnabled !== next || (!next && !saved.stableReturnAfterUtc)) {
          throw new Error('当前宿主不支持切换更新通道。');
        }
        updateBusy.current = false;
        if (next) {
          void checkUpdates(generation, true, false, false);
        } else {
          showToast('已停止预览版更新，等待下一次正式版发布。');
        }
      } catch (error) {
        const status = await filerApi.updates.getStatus().catch(() => null);
        if (generation !== updateGeneration.current) return;
        updateBusy.current = false;
        setPreviewUpdatesEnabled(status ? Boolean(status.preferences.previewEnabled) : previewUpdatesEnabled);
        setPendingStableReturn(status ? Boolean(status.preferences.stableReturnAfterUtc) : pendingStableReturn);
        setCheckingForUpdates(false);
        setSettingsModalOpen(false);
        setUpdateModalOpen(true);
        setUpdateActionError(error instanceof Error ? error.message : '切换更新通道失败，请重试。');
      }
    });
  }, [checkUpdates, isDemoMode, pendingStableReturn, previewUpdatesEnabled, showToast]);

  const handleCheckForUpdates = useCallback(() => {
    setUpdateModalOpen(true);
    void checkUpdates(updateGeneration.current, previewUpdatesEnabled, pendingStableReturn, false);
  }, [checkUpdates, previewUpdatesEnabled, pendingStableReturn]);

  const handleDownloadUpdate = useCallback(async () => {
    const version = updateCheckResult?.release?.version;
    if (!version || updateBusy.current) return;
    const generation = updateGeneration.current;
    setUpdateActionError(null);
    try {
      const downloaded = await filerApi.updates.download(version);
      if (generation !== updateGeneration.current) return;
      const prepared = withVerifiedDownload(updateCheckResult, downloaded);
      setUpdateCheckResult(prev => prev?.release?.version === version
        ? { ...prev, downloadedFilePath: prepared.downloadedFilePath,
            manualUpdateReason: prepared.manualUpdateReason || prev.manualUpdateReason,
            applyOnExitSupported: prepared.applyOnExitSupported } : prev);
    } catch (err: unknown) {
      if (generation === updateGeneration.current && !isAbortError(err)) {
        setUpdateActionError(err instanceof Error ? err.message : '下载或校验更新安装包失败。');
      }

    }
  }, [updateCheckResult]);

  const handleCancelUpdateDownload = useCallback(() => {
    ++updateGeneration.current;
    updateBusy.current = false;
    setCheckingForUpdates(false);
    setUpdateProgress(null);
    setUpdateCheckResult(prev => prev ? { ...prev, downloadedFilePath: null } : prev);
    void filerApi.updates.cancelDownload().catch(() => showToast('未能取消本次更新，请重试。'));
  }, [showToast]);

  const handleRevealUpdate = useCallback(async () => {
    const version = updateCheckResult?.release?.version;
    if (!version || !updateCheckResult.downloadedFilePath || updateBusy.current) return;
    const generation = updateGeneration.current;
    updateBusy.current = true;
    setUpdateActionError(null);
    try {
      const result = await filerApi.updates.reveal(version);
      if (!result.revealed) throw new Error('未能在资源管理器中显示安装包，请重试。');
    } catch (err: unknown) {
      if (generation === updateGeneration.current && !isAbortError(err)) {
        setUpdateProgress(null);
        setUpdateCheckResult(prev => prev ? { ...prev, downloadedFilePath: null } : prev);
        setUpdateActionError(err instanceof Error ? err.message : '无法显示更新安装包，请重新下载。');
      }
    } finally {
      if (generation === updateGeneration.current) updateBusy.current = false;
    }
  }, [updateCheckResult]);

  const handleInstallUpdate = useCallback(async () => {
    const version = updateCheckResult?.release?.version;
    if (!version || updateBusy.current || !canRestartUpdate(updateCheckResult)) return;
    const generation = updateGeneration.current;
    updateBusy.current = true;
    setUpdateActionError(null);
    try {
      await restartForUpdate(version, generation);
    } catch (err: unknown) {
      if (generation === updateGeneration.current && !isAbortError(err)) {
        setUpdateActionError(err instanceof Error ? err.message : '启动安装程序失败。');
      }
    } finally {
      if (generation === updateGeneration.current) updateBusy.current = false;
    }
  }, [updateCheckResult, restartForUpdate]);

  const handleSkipUpdateVersion = useCallback(
    (version: string) => {
      void filerApi.config
        .updateUpdates({ skippedVersion: version })
        .then(() => {
          setUpdateCheckResult((prev) =>
            prev ? { ...prev, updateAvailable: false, isSkipped: true } : prev
          );
          setUpdateModalOpen(false);
          showToast(`已跳过版本 v${formatUpdateVersionForDisplay(version)}`);
        })
        .catch(() => {
          showToast('保存跳过版本设置失败');
        });
    },
    [showToast]
  );

  const handleOpenReleasePage = useCallback(
    (url?: string) => {
      void filerApi.updates.openReleasePage(url).catch((err: unknown) => {
        showToast(err instanceof Error ? err.message : '打开 Release 页面失败');
      });
    },
    [showToast]
  );

  const handleRemoveSavedVolume = useCallback(
    (volumeId: string) => {
      const target = volumesRef.current.find((v) => v.id === volumeId);
      void (async () => {
        try {
          if (target?.category === 'cloud') {
            await filerApi.config.removeCloudMount(volumeId);
            savedCloudMountsRef.current = savedCloudMountsRef.current.filter(
              (m) => m.volumeId !== volumeId
            );
            setVolumes((prev) => prev.filter((v) => v.id !== volumeId));
            showToast('已移除保存的云盘记录');
            return;
          }

          await filerApi.config.removeNfsMount(volumeId);
          savedNfsMountsRef.current = savedNfsMountsRef.current.filter(
            (m) => m.volumeId !== volumeId
          );
          setVolumes((prev) => prev.filter((v) => v.id !== volumeId));
          showToast('已移除保存的 NFS 挂载记录');
        } catch (err: unknown) {
          showToast(err instanceof Error ? err.message : '移除挂载记录失败');
        }
      })();
    },
    [showToast]
  );

  const handleNfsDrive = useCallback(
    async (volume: StorageVolume, letter: string, map: boolean) => {
      try {
        if (map && volume.readOnly === false) {
          await filerApi.nfs.setDrive(volume.id, letter, true, true);
        } else {
          await filerApi.nfs.setDrive(volume.id, letter, map);
        }
        showToast(map ? `已${volume.readOnly ? '只读' : '读写'}映射到 ${letter}` : `已取消 ${letter} 映射，应用内仍可访问`);
      } catch (err) {
        const detail = err instanceof Error ? err.message : '请检查驱动和盘符';
        showToast(`${map ? '映射失败，已保留应用内挂载' : '取消映射失败'}：${detail}`);
      }
      await syncAllVolumes(false);
    },
    [syncAllVolumes, showToast]
  );

  const handleSubmitNfs = useCallback(
    async (displayName: string, config: NfsMountConfig, driveLetter?: string) => {
      if (editingNfs) {
        const { volumeId } = editingNfs;
        const current = savedNfsMountsRef.current.find((m) => m.volumeId === volumeId);
        const records = await filerApi.config.saveNfsMount({
          ...(current ?? editingNfs),
          displayName,
          config,
        });
        const saved = records.find((m) => m.volumeId === volumeId);
        if (!saved) throw new Error('未能保存 NFS 配置，请重试。');

        savedNfsMountsRef.current = [
          ...savedNfsMountsRef.current.filter((m) => m.volumeId !== volumeId),
          saved,
        ];
        // Keep the running provider, including its read-only flag, until explicit remount.
        setVolumes((prev) => prev.map((v) =>
          v.id === volumeId && !v.mounted ? savedNfsToPlaceholderVolume(saved) : v
        ));
        showToast(volumesRef.current.find((v) => v.id === volumeId)?.mounted
          ? '配置已保存，请卸载并重新挂载后生效'
          : '已保存 NFS 配置');
        return;
      }

      const mountedVol = await filerApi.nfs.mount({ displayName, config });
      savedNfsMountsRef.current = [
        ...savedNfsMountsRef.current.filter((m) => m.volumeId !== mountedVol.id),
        {
          volumeId: mountedVol.id,
          displayName: mountedVol.name,
          config: mountedVol.nfsConfig ?? config,
          autoMount: true,
          lastMountedAtUtc: new Date().toISOString(),
        },
      ];
      if (isDemoMode) {
        void filerApi.config
          .saveNfsMount({
            volumeId: mountedVol.id,
            displayName: mountedVol.name,
            config: mountedVol.nfsConfig ?? config,
            autoMount: true,
            lastMountedAtUtc: new Date().toISOString(),
          })
          .catch(() => {});
      }
      if (driveLetter && config.readOnly !== mountedVol.readOnly) {
        await syncAllVolumes(false);
        showToast('挂载的读写权限已变化，未映射盘符，请在侧边栏重新确认。');
      } else if (driveLetter) {
        await handleNfsDrive(mountedVol, driveLetter, true);
      } else {
        await syncAllVolumes(false);
        showToast(`已挂载 ${config.host}:${config.exportPath}`);
      }
      navigateTo({ type: 'folder', address: getVolumeRootAddress(mountedVol) });
    },
    [editingNfs, isDemoMode, syncAllVolumes, navigateTo, showToast, handleNfsDrive]
  );

  const finishCloudMount = useCallback(
    async (mountedVol: StorageVolume, config: CloudMountRequest['config'], credentialKey?: string) => {
      const savedRecord: SavedCloudMount = {
        volumeId: mountedVol.id,
        displayName: mountedVol.name,
        config: mountedVol.cloudConfig ?? config,
        autoMount: true,
        credentialKey,
        lastMountedAtUtc: new Date().toISOString(),
      };
      savedCloudMountsRef.current = [
        ...savedCloudMountsRef.current.filter((m) => m.volumeId !== mountedVol.id),
        savedRecord,
      ];
      if (isDemoMode) {
        void filerApi.config.saveCloudMount(savedRecord).catch(() => {});
      }
      await syncAllVolumes(false);
      navigateTo({ type: 'folder', address: getVolumeRootAddress(mountedVol) });
      showToast(`已连接「${mountedVol.name}」`);
    },
    [isDemoMode, syncAllVolumes, navigateTo, showToast]
  );

  const handleMountNewCloud = async (request: CloudMountRequest) => {
    const volume = await filerApi.cloud.mount(request);
    await finishCloudMount(volume, request.config, request.credentialKey);
  };

  const handleSignInCloud = async (presetId: string) => {
    const { volume } = await filerApi.cloud.signInAndMount(presetId);
    if (!volume?.cloudConfig) return false;
    await finishCloudMount(volume, volume.cloudConfig, isDemoMode ? undefined : 'cloud:gateway:admin');
    return true;
  };

  // Tab Actions
  const handleNewTab = useCallback(
    (initialLoc?: SpecialLocation) => {
      const loc = initialLoc ?? activeTab.location;
      const newId = `tab-${Date.now()}`;
      setTabs((prev) => [
        ...prev,
        {
          id: newId,
          location: loc,
          history: [loc],
          historyIndex: 0,
          selectedAddresses: [],
        },
      ]);
      setActiveTabId(newId);
    },
    [activeTab.location]
  );

  const handleCloseTab = useCallback(
    (id: string) => {
      setTabs((prev) => {
        if (prev.length <= 1) return prev;
        const idx = prev.findIndex((t) => t.id === id);
        const next = prev.filter((t) => t.id !== id);
        if (id === activeTabId) {
          const fallback = next[Math.max(0, idx - 1)] ?? next[0];
          setActiveTabId(fallback.id);
        }
        return next;
      });
    },
    [activeTabId]
  );

  const handleSortChange = useCallback((field: SortField) => {
    setSortConfig((prev) =>
      prev.field === field
        ? { field, direction: prev.direction === 'asc' ? 'desc' : 'asc' }
        : { field, direction: 'asc' }
    );
  }, []);

  const quickLookNode = quickLookId ? allKnownNodesMap.get(quickLookId) ?? null : null;

  const selectionRef = useRef<FileSelectionHandle>(null);

  // Use the latest directory, history and rendered rows, including changes
  // between repeats of a held arrow key.
  const handleNavigationKey = React.useEffectEvent((e: KeyboardEvent) => {
    const selection = selectionRef.current;
    if (!selection) return false;
    const command = (e.ctrlKey || e.metaKey) && !e.altKey;
    const plain = !command && !e.altKey;
    const key = e.key.toLowerCase();
    const unshifted = !e.shiftKey;
    const alt = e.altKey && !e.ctrlKey && !e.metaKey && unshifted;
    const parent = (restoreSelection = false) => {
      if (!activeParentAddress || activeTab.location.type !== 'folder') return;
      navigateTo({ type: 'folder', address: activeParentAddress });
      if (restoreSelection) selection.select([getStorageAddressKey(activeTab.location.address)]);
    };

    if (command && unshifted && key === 'w') {
      if (!e.repeat) handleCloseTab(activeTab.id);
    } else if (alt && e.key === 'ArrowLeft') {
      handleGoBack();
    } else if (alt && e.key === 'ArrowRight') {
      handleGoForward();
    } else if ((plain && unshifted && e.key === 'Backspace') || (alt && e.key === 'ArrowUp')) {
      parent();
    } else if (unshifted && ((plain && e.key === 'F5') || (command && key === 'r'))) {
      if (!e.repeat) handleRetryActiveView();
    } else if (command && e.shiftKey && key === 'n') {
      if (!e.repeat && canCreateFolderInActiveDir && !isSearching && !activeLoading && !activeError) {
        handleNewFolder();
      }
    } else if (plain && unshifted && e.key === 'Escape') {
      selection.select([]);
    } else if (command && unshifted && key === 'a') {
      // Direct entries only: never select a parent and its cached descendants.
      if (selection.root.current) selection.select(displayedItems.map((node) => node.id));
    } else if (plain && ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'].includes(e.key)) {
      const columns = unshifted && showDirectoryColumns && selection.root.current;
      const folder = columns && selectedIds.length === 1 && selectedColumnFolder;
      if (columns && e.key === 'ArrowLeft' && activeParentAddress) parent(true);
      else if (folder && e.key === 'ArrowRight') handleOpenNode(folder);
      else selection.move(e.key, e.shiftKey);
    } else {
      return false;
    }
    e.preventDefault();
    return true;
  });

  // Global keyboard shortcuts must track the committed selection before input resumes.
  useLayoutEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      // Leave native selection, clipboard and player shortcuts to the preview.
      if (e.defaultPrevented || e.isComposing || quickLookNode || mountModalOpen ||
        confirmDialog || conflictPrompt || updateModalOpen || feedbackModalOpen || settingsModalOpen ||
        contextMenu || transferPopoverOpen || trayClosePrompt || trayContextMenu || windowHiddenToTray || appExitedInBrowser) return;

      const target = e.target instanceof Element ? e.target : document.activeElement;
      const inInput = target?.closest('input, textarea, select, [contenteditable]:not([contenteditable="false"]), [role="textbox"], video, audio');
      if (
        !renamingId && !e.shiftKey &&
        ((e.ctrlKey && !e.altKey && e.key.toLowerCase() === 'l') ||
          (e.altKey && !e.ctrlKey && e.key.toLowerCase() === 'd'))
      ) {
        e.preventDefault();
        setContextMenu(null);
        if (addressEditing && target instanceof HTMLInputElement) target.select();
        setAddressEditing(true);
        return;
      }
      if (inInput || addressEditing || renamingId) return;

      const onInteractiveControl = !target?.closest('[data-file-item="true"]') &&
        target?.closest('button, a, [role="button"], [role="tab"], [role="menuitem"]');
      const fileKey = ['Delete', 'F2', 'Enter', ' '].includes(e.key);
      if (onInteractiveControl && (fileKey || (!e.altKey && (e.key.startsWith('Arrow') || e.key === 'Backspace')))) return;
      if (handleNavigationKey(e)) return;
      const clipboardKey = (e.ctrlKey || e.metaKey) && ['c', 'x'].includes(e.key.toLowerCase());
      if ((fileKey || clipboardKey) && selectedIds.length && !selectionRef.current?.isVisible()) return;

      if (e.key === 'Enter' && selectedIds.length === 1) {
        const targetNode = allKnownNodesMap.get(selectedIds[0]);
        if (targetNode) {
          e.preventDefault();
          handleOpenNode(targetNode);
        }
      } else if (e.key === ' ') {
        if (selectedIds.length > 0 && !isTrashView) {
          const first = allKnownNodesMap.get(selectedIds[0]);
          if (first?.recycleBinItem || first?.trashed) return;
          e.preventDefault();
          if (first) recordRecentNode(first);
          setQuickLookId(selectedIds[0]);
        }
      } else if (e.key === 'F2' && selectedIds.length === 1) {
        e.preventDefault();
        handleStartRename(selectedIds[0]);
      } else if (e.key === 'Delete' && selectedIds.length > 0) {
        if (e.ctrlKey || e.metaKey || e.altKey || e.repeat || draggingIds.length) return;
        e.preventDefault();
        if (e.shiftKey) {
          handlePermanentDeleteSelected();
        } else {
          handleDeleteSelected();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'i') {
        e.preventDefault();
        setInspectorOpen((v) => !v);
      } else if (
        e.ctrlKey && !e.altKey && !e.metaKey && !renamingId &&
        ((!e.shiftKey && e.key.toLowerCase() === 'h') ||
          (e.shiftKey && (e.code === 'Period' || e.key === '.' || e.key === '>')))
      ) {
        e.preventDefault();
        if (!e.repeat) handleToggleHidden();
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'b') {
        e.preventDefault();
        setSidebarCollapsed((v) => !v);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'c') {
        if (selectedIds.length > 0) {
          e.preventDefault();
          handleCopy();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'x') {
        if (selectedIds.length > 0) {
          e.preventDefault();
          handleCut();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'v') {
        if (clipboard) {
          e.preventDefault();
          handlePaste();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
        e.preventDefault();
        setSearchOpen(true);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 't') {
        e.preventDefault();
        handleNewTab();
      } else if ((e.ctrlKey || e.metaKey) && e.key === ',') {
        e.preventDefault();
        setSettingsInitialCategory('general');
        setSettingsModalOpen(true);
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [
    isTrashView,
    selectedIds,
    allKnownNodesMap,
    quickLookNode,
    contextMenu,
    transferPopoverOpen,
    draggingIds,
    addressEditing,
    updateModalOpen,
    feedbackModalOpen,
    settingsModalOpen,
    renamingId,
    mountModalOpen,
    confirmDialog,
    conflictPrompt,
    trayClosePrompt,
    trayContextMenu,
    windowHiddenToTray,
    appExitedInBrowser,
    clipboard,
    recordRecentNode,
    handleOpenNode,
    handleCopy,
    handleCut,
    handlePaste,
    handleStartRename,
    handleDeleteSelected,
    handleToggleHidden,
    handlePermanentDeleteSelected,
    handleNewTab,
  ]);

  const quickLookIndex = quickLookNode
    ? displayedItems.findIndex((i) => i.id === quickLookNode.id)
    : -1;

  const contextMenuTargetNode = contextMenu?.targetNodeId
    ? allKnownNodesMap.get(contextMenu.targetNodeId) ?? null
    : null;

  const activeParentAddress = useMemo<StorageAddress | null>(() => {
    if (activeTab.location.type !== 'folder') return null;
    const addr = activeTab.location.address;
    const parentPath = getParentStoragePath(addr.path, isNfsVolume(addr.volumeId));
    if (parentPath === null) return null;
    return { volumeId: addr.volumeId, path: parentPath };
  }, [activeTab.location, isNfsVolume]);

  const activeError = bootstrapError ?? (isSearching ? searchError : directoryError);
  const activeLoading =
    volumesLoading || (isSearching ? searchLoading : directoryLoading);

  const resolveEnteredAddress = async (value: string): Promise<StorageAddress> => {
    const generation = navGenerationRef.current;
    const address = parseAddress(value, volumes, locationInfo.volume);
    const node = await filerApi.storage.getNode(address);
    const current = parseAddress(value, volumesRef.current, locationInfo.volume);
    if (
      generation !== navGenerationRef.current || !storageAddressesEqual(address, current) ||
      node.volumeId !== address.volumeId || node.path !== address.path || node.trashed
    ) {
      throw new Error('目录不可用或挂载已变化，请重新输入路径。');
    }
    if (node.kind !== 'folder') throw new Error('该路径指向文件，请输入目录路径。');
    return address;
  };

  // Toolbar, keyboard and context menu share a guard. Keep automatic watcher
  // notifications coalesced separately, even when cached rows stay on screen.
  const refreshing = activeLoading || (!isSearching && (
    activeTab.location.type === 'trash' ? trashLoading : directoryRefreshing
  ));
  const handleRetryActiveView = useCallback(() => {
    if (refreshing) return;
    if (bootstrapError) {
      void syncAllVolumes(true);
      return;
    }
    if (isSearching) {
      setSearchRetryNonce((n) => n + 1);
      return;
    }
    if (activeTab.location.type === 'folder') {
      void refreshDirectory(activeTab.location.address, {
        silentError: false,
        forceLoading: true,
        bypassCache: true,
      });
    } else if (activeTab.location.type === 'trash') {
      void refreshRecycleBinInfo();
    } else {
      void resolvePersistedIndexes(false);
    }
  }, [
    refreshing, bootstrapError, isSearching, activeTab.location, syncAllVolumes,
    refreshDirectory, refreshRecycleBinInfo, resolvePersistedIndexes,
  ]);

  const handleEnterDemoMode = useCallback(() => {
    const url = new URL(window.location.href);
    url.searchParams.set('demo', '1');
    window.location.href = url.toString();
  }, []);

  const activeNfsVolume =
    activeTab.location.type === 'folder' && locationInfo.volume?.category === 'nfs'
      ? locationInfo.volume
      : undefined;
  const canReconnectActiveNfs = Boolean(
    activeNfsVolume &&
      (!activeNfsVolume.mounted ||
        activeNfsVolume.connectionState === 'disconnected' ||
        activeError?.code === 'NETWORK_UNREACHABLE' ||
        activeError?.code === 'NETWORK_TIMEOUT' ||
        activeError?.code === 'VOLUME_NOT_MOUNTED')
  );
  const reconnectingActiveNfs = activeNfsVolume?.connectionState === 'reconnecting';

  const canCreateFolderInActiveDir = Boolean(writableFolder && !creatingEntry);
  const explorerDisabledReason = (() => {
    if (!isDesktopHost || isDemoMode) return '仅 Windows 桌面端支持此操作';
    if (isSearching) return '请先退出搜索再打开当前目录';
    if (activeTab.location.type === 'trash') {
      return recycleBinInfo?.supported ? undefined : '当前系统回收站不可用';
    }
    if (activeTab.location.type !== 'folder') return '请先打开一个目录';
    const volume = locationInfo.volume;
    if (!volume?.mounted) return '当前卷尚未挂载';
    if (volume.category === 'local') return undefined;
    if (volume.category !== 'nfs' || volume.connectionState !== 'connected' ||
        !/^[T-W]:$/.test(volume.driveLetter ?? '')) {
      return '当前远程卷没有可用的 Windows 盘符映射';
    }
    if (getStoragePathSegments(activeTab.location.address.path, true).some(
      (name) => /[\\<>:"|?*\x00-\x1f]|[ .]$/.test(name) || name.length > 255
    )) return '此目录名不支持 Windows 盘符映射';
    return undefined;
  })();

  const handleOpenInSystemExplorer = useCallback(async () => {
    if (explorerDisabledReason) return;
    if (activeTab.location.type === 'trash') {
      handleOpenSystemRecycleBin();
    } else if (activeTab.location.type === 'folder') {
      try {
        const result = await filerApi.storage.openDirectoryInExplorer(activeTab.location.address);
        if (!result.opened) showToast('无法打开当前目录');
      } catch (err) {
        showToast(err instanceof Error ? err.message : '无法打开 Windows 资源管理器');
      }
    }
  }, [activeTab.location, explorerDisabledReason, handleOpenSystemRecycleBin, showToast]);

  const useSimulatedBrowserFrame = !isDesktopHost && !isMaximized;
  const useDesktopInnerFrame = isDesktopHost && !isMaximized;

  const handleResetPreferences = useCallback(() => {
    setAppearanceTheme('light');
    setUiDensity('comfortable');
    setViewMode('list');
    setSortConfig({ field: 'name', direction: 'asc' });
    setSidebarCollapsed(false);
    setInspectorOpen(true);
    setSidebarSections({ favorites: false, local: false, cloud: false, nfs: false });
    showToast('已恢复默认界面偏好');
  }, [showToast]);

  const updateAvailableVersion =
    updateCheckResult?.updateAvailable && !updateCheckResult.isSkipped
      ? (updateCheckResult.release?.version ?? null)
      : null;

  const activeTransferCount = useMemo(
    () => transfers.filter((t) => t.status === 'running' || t.status === 'pending').length,
    [transfers]
  );

  const mountedRemoteCount = useMemo(
    () =>
      volumes.filter(
        (v) =>
          (v.category === 'nfs' || v.category === 'cloud') &&
          v.mounted &&
          v.connectionState !== 'disconnected'
      ).length,
    [volumes]
  );

  const favoriteNodeList = useMemo(
    () => Array.from(starredNodes.values()),
    [starredNodes]
  );

  const handleRequestQuitFromTray = useCallback(() => {
    setTrayContextMenu(null);
    if (activeTransferCount > 0) {
      handleRestoreFromTray(false);
      setConfirmDialog({
        title: '确定退出 Filer 吗？',
        description: `当前仍有 ${activeTransferCount} 项文件传输正在进行。立即退出将中断这些传输任务，建议等待传输完成或继续在系统托盘中运行。`,
        confirmLabel: '仍然退出',
        destructive: true,
        onConfirm: async () => {
          await executeExitApp('quit');
        },
      });
      return;
    }
    void executeExitApp('quit');
  }, [activeTransferCount, executeExitApp, handleRestoreFromTray]);

  const openSettingsCategory = useCallback(
    (category: SettingsCategory = 'general', restoreWindow = false) => {
      // Native tray actions are also available while the window is minimized to the taskbar.
      if (restoreWindow || windowHiddenToTrayRef.current) {
        handleRestoreFromTray(false);
      }
      setSettingsInitialCategory(category);
      setSettingsModalOpen(true);
    },
    [handleRestoreFromTray]
  );

  // Keep native host tray menu snapshot synced with latest live state.
  useEffect(() => {
    if (!configHydrated || !isDesktopHost) return;
    void filerApi.tray
      ?.syncMenu?.({
        appVersion,
        windowVisible: !windowHiddenToTray,
        launchAtStartup: trayPreferences.launchAtStartup,
        closeAction: trayPreferences.closeAction,
        activeTransferCount,
        mountedRemoteVolumes: volumes
          .filter((v) => v.category === 'nfs' || v.category === 'cloud')
          .map((v) => ({
            id: v.id,
            name: v.name,
            category: v.category,
            mounted: v.mounted,
            connectionState: v.connectionState,
          })),
        updateAvailableVersion,
      })
      .catch(() => {});
  }, [
    configHydrated,
    isDesktopHost,
    appVersion,
    windowHiddenToTray,
    trayPreferences.launchAtStartup,
    trayPreferences.closeAction,
    activeTransferCount,
    volumes,
    updateAvailableVersion,
  ]);

  // Subscribe to native desktop host tray & close events (when desktop host implements tray IPC).
  useEffect(() => {
    const unsubCloseReq = filerApi.events.onWindowCloseRequested?.(() => {
      void handleCloseWindow();
    });
    const unsubHidden = filerApi.events.onWindowHiddenToTrayChanged?.((evt) => {
      if (typeof evt?.hidden === 'boolean') {
        setWindowHiddenToTray(evt.hidden);
      }
    });
    const unsubMenuReq = filerApi.events.onTrayContextMenuRequested?.((evt) => {
      setTrayContextMenu({
        x: evt?.x ?? window.innerWidth - 260,
        y: evt?.y ?? window.innerHeight - 54,
        anchorBottom: true,
      });
    });
    const unsubTrayAction = filerApi.events.onTrayAction?.((evt: TrayActionEvent) => {
      switch (evt.action) {
        case 'toggle_window':
          handleTrayIconClick();
          break;
        case 'show_window':
          handleRestoreFromTray(false);
          break;
        case 'hide_to_tray':
          void executeHideToTray(false);
          break;
        case 'new_tab':
          handleRestoreFromTray(true);
          break;
        case 'open_location':
          handleRestoreFromTray(false);
          if (evt.payload?.locationType) {
            navigateTo({ type: evt.payload.locationType });
          } else if (evt.payload?.volumeId) {
            navigateTo({
              type: 'folder',
              address: {
                volumeId: evt.payload.volumeId,
                path: evt.payload.path ?? STORAGE_ROOT_PATH,
              },
            });
          }
          break;
        case 'open_volume':
          handleRestoreFromTray(false);
          if (evt.payload?.volumeId) {
            navigateTo({
              type: 'folder',
              address: {
                volumeId: evt.payload.volumeId,
                path: evt.payload.path ?? STORAGE_ROOT_PATH,
              },
            });
          }
          break;
        case 'reconnect_volume':
          handleRestoreFromTray(false);
          if (evt.payload?.volumeId) {
            const id = evt.payload.volumeId;
            if (evt.payload.category === 'cloud' || volumesRef.current.find((v) => v.id === id)?.category === 'cloud') {
              void filerApi.cloud.reconnect(id).then(
                async (volume) => {
                  clearDrive(id);
                  await syncAllVolumes(false);
                  navigateTo({ type: 'folder', address: getVolumeRootAddress(volume) });
                },
                (error: unknown) => {
                  // Check explicit provider recovery evidence, not the WebDAV error text.
                  checkDrive(id, false);
                  showToast(error instanceof Error ? error.message : '无法重新连接云盘。');
                }
              );
            } else {
              void handleReconnectNfs(id);
            }
          }
          break;
        case 'open_mount_nfs':
          handleRestoreFromTray(false);
          setMountModal({ tab: 'nfs' });
          break;
        case 'open_mount_cloud':
          handleRestoreFromTray(false);
          setMountModal({ tab: 'cloud' });
          break;
        case 'open_transfers':
          handleRestoreFromTray(false);
          setTransferPopoverOpen(true);
          break;
        case 'toggle_launch_at_startup':
          handleUpdateTrayPreferences({
            launchAtStartup: !trayPreferencesRef.current.launchAtStartup,
          });
          break;
        case 'set_close_action':
          if (evt.payload?.closeAction) {
            handleUpdateTrayPreferences({
              closeAction: evt.payload.closeAction,
              lastPromptedVersion: appVersionRef.current,
            });
          }
          break;
        case 'check_updates':
          handleRestoreFromTray(false);
          void handleCheckForUpdates();
          break;
        case 'open_settings':
          openSettingsCategory('general', true);
          break;
        case 'open_tray_settings':
          openSettingsCategory('tray', true);
          break;
        case 'open_feedback':
          handleRestoreFromTray(false);
          setFeedbackInitialAttachments([]);
          setFeedbackInitialError('');
          setFeedbackModalOpen(true);
          break;
        case 'quit':
          handleRequestQuitFromTray();
          break;
      }
    });

    return () => {
      unsubCloseReq?.();
      unsubHidden?.();
      unsubMenuReq?.();
      unsubTrayAction?.();
    };
  }, [
    checkDrive,
    clearDrive,
    executeHideToTray,
    handleCheckForUpdates,
    handleCloseWindow,
    handleReconnectNfs,
    handleRequestQuitFromTray,
    handleRestoreFromTray,
    handleTrayIconClick,
    handleUpdateTrayPreferences,
    navigateTo,
    openSettingsCategory,
    showToast,
    syncAllVolumes,
  ]);

  const closeButtonTooltip = !trayPreferences.showTrayIcon
    ? '关闭'
    : trayPreferences.closeAction === 'minimize_to_tray' &&
        (!trayPreferences.promptOnFirstCloseAfterUpdate ||
          trayPreferences.lastPromptedVersion === appVersion)
      ? '最小化到系统托盘'
      : '关闭';

  const minimizeButtonTooltip =
    trayPreferences.showTrayIcon && trayPreferences.minimizeToTrayOnMinimize
      ? '最小化到系统托盘'
      : isDesktopHost
        ? '最小化'
        : '最小化预览';

  return (
    <div
      className={`h-screen w-screen overflow-hidden transition-colors duration-200 ${
        isDesktopHost ? 'glass:bg-transparent' : 'glass-canvas'
      } ${
        useSimulatedBrowserFrame
          ? 'p-3 sm:p-5 bg-[#DCE3EC] dark:bg-[#0D0F13]'
          : useDesktopInnerFrame
            ? 'bg-[#F8F9FA] dark:bg-[#141517] glass:bg-transparent'
            : 'bg-white dark:bg-[#141517] glass:bg-transparent'
      }`}
    >
      {/* Main Desktop Application Window */}
      <div
        inert={Boolean(quickLookNode || windowHiddenToTray || appExitedInBrowser)}
        className={`w-full h-full flex overflow-hidden bg-white dark:bg-[#141517] glass:bg-transparent text-neutral-900 dark:text-neutral-100 transition-all duration-200 ${
          useSimulatedBrowserFrame
            ? 'rounded-[14px] border border-black/[0.13] dark:border-white/[0.15] glass:border-slate-900/[0.13] shadow-[0_22px_60px_-12px_rgba(15,23,42,0.26),0_4px_16px_-2px_rgba(15,23,42,0.10)] dark:shadow-[0_26px_70px_-12px_rgba(0,0,0,0.72),0_4px_18px_-2px_rgba(0,0,0,0.45)] glass:shadow-[0_24px_64px_-12px_rgba(15,23,42,0.18),inset_0_1px_0_rgba(255,255,255,0.58)]'
            : useDesktopInnerFrame
              ? 'dark:rounded-[6px] dark:ring-1 dark:ring-white/[0.08]'
              : ''
        }`}
      >
        {/* Left Frosted Finder Sidebar */}
        {!sidebarCollapsed && (
          <Sidebar
            volumes={volumes}
            systemFolders={systemFolders}
            volumesLoading={volumesLoading || Boolean(bootstrapError)}
            refreshingDisks={refreshingDisks}
            checkingNfsId={checkingNfsId}
            onRefreshDisks={handleRefreshDisks}
            onCheckNfs={handleCheckNfs}
            onNfsDrive={isDesktopHost && !isDemoMode ? handleNfsDrive : undefined}
            activeLocation={activeTab.location}
            trashCount={trashCount}
            collapsedSections={sidebarSections}
            onToggleSection={(key) =>
              setSidebarSections((prev) => ({ ...prev, [key]: !prev[key] }))
            }
            onNavigate={navigateTo}
            draggingIds={draggingIds}
            onDropOnSystemFolder={handleShortcutDrop}
            onDropOnTrash={() => handleShortcutDrop('trash')}
            onToggleMount={handleToggleMount}
            onReconnectVolume={handleReconnectNfs}
            onRemoveSavedVolume={handleRemoveSavedVolume}
            onOpenMountModal={(tab, target) => {
              const saved = savedNfsMountsRef.current.find((m) => m.volumeId === target?.id);
              setMountModal({
                tab,
                editingNfs: saved ?? (target?.nfsConfig ? {
                  volumeId: target.id,
                  displayName: target.name.replace(/\s*\(未挂载\)$/, ''),
                  config: target.nfsConfig,
                  autoMount: target.mounted,
                } : undefined),
              });
            }}
            onDropOnVolume={(targetVolId, draggedIds) => {
              const vol = volumes.find((v) => v.id === targetVolId);
              if (vol) performTransferToFolder(draggedIds, getVolumeRootAddress(vol), 'copy');
              setDraggingIds([]);
            }}
          />
        )}

        {/* Right Primary Workspace */}
        <div className="flex-1 min-w-0 h-full flex flex-col">
          {/* Top Tab Strip + Breadcrumb Address Toolbar */}
          <WindowHeader
            title={locationInfo.title}
            addressEditing={addressEditing}
            addressValue={
              addressEditing && activeTab.location.type === 'folder'
                ? formatAddress(activeTab.location.address, volumes)
                : ''
            }
            onAddressEditingChange={setAddressEditing}
            onResolveAddress={resolveEnteredAddress}
            hasRecents={recentNodes.length > 0 || persistedRecentsRef.current.length > 0}
            onClearRecents={() => removeRecent()}
            breadcrumbs={locationInfo.breadcrumbs}
            activeLocation={activeTab.location}
            volume={locationInfo.volume}
            canGoBack={activeTab.historyIndex > 0}
            canGoForward={activeTab.historyIndex < activeTab.history.length - 1}
            viewMode={viewMode}
            sortField={sortField}
            sortDirection={sortDirection}
            searchQuery={searchQuery}
            searchOpen={searchOpen}
            searchLoading={searchLoading}
            searchScope={searchScope}
            sidebarCollapsed={sidebarCollapsed}
            inspectorOpen={inspectorOpen}
            settingsOpen={settingsModalOpen}
            updateAvailableVersion={updateAvailableVersion}
            isDesktopHost={isDesktopHost}
            isDemoMode={isDemoMode}
            isMaximized={isMaximized}
            hasSelection={
              !isTrashView &&
              selectedIds.length > 0 &&
              (() => {
                const first = allKnownNodesMap.get(selectedIds[0]);
                return !first?.recycleBinItem && !first?.trashed;
              })()
            }
            canCreateFolder={canCreateFolderInActiveDir}
            refreshing={refreshing}
            explorerDisabledReason={explorerDisabledReason}
            trashCount={trashCount}
            recycleBinInfo={recycleBinInfo}
            trashLoading={trashLoading}
            trashError={trashError}
            hasTrashSelection={selectedIds.length > 0}
            onRestoreFromTrash={() => handleRestoreFromTrash(selectedIds)}
            onDeleteFromTrash={handlePermanentDeleteSelected}
            onEmptyTrash={handleEmptyTrash}
            tabs={tabs}
            activeTabId={activeTab.id}
            getTabTitle={getTabTitle}
            transfers={transfers}
            transferPopoverOpen={transferPopoverOpen}
            draggingIds={draggingIds}
            onGoBack={handleGoBack}
            onGoForward={handleGoForward}
            onNavigateFolder={(address) => navigateTo({ type: 'folder', address })}
            onDropOnFolder={(targetAddress, draggedIds) => {
              performTransferToFolder(draggedIds, targetAddress, 'cut');
              setDraggingIds([]);
            }}
            onViewModeChange={setViewMode}
            onSortChange={handleSortChange}
            onSearchChange={setSearchQuery}
            onSearchOpenChange={setSearchOpen}
            onSearchScopeChange={setSearchScope}
            onRefresh={handleRetryActiveView}
            onOpenInSystemExplorer={handleOpenInSystemExplorer}
            onNewFolder={handleNewFolder}
            onNewFile={handleNewFile}
            onQuickLook={() => {
              if (isTrashView) return;
              if (selectedIds[0]) {
                const first = allKnownNodesMap.get(selectedIds[0]);
                if (first?.recycleBinItem || first?.trashed) return;
                if (first) recordRecentNode(first);
                setQuickLookId(selectedIds[0]);
              }
            }}
            onToggleSidebar={() => setSidebarCollapsed((v) => !v)}
            onToggleInspector={() => setInspectorOpen((v) => !v)}
            onOpenSettings={() => openSettingsCategory('general')}
            minimizeButtonTooltip={minimizeButtonTooltip}
            closeButtonTooltip={closeButtonTooltip}
            onMinimizeWindow={handleMinimizeWindow}
            onToggleMaximize={handleToggleMaximize}
            onCloseWindow={handleCloseWindow}
            onStartWindowDrag={handleStartWindowDrag}
            onSelectTab={setActiveTabId}
            onCloseTab={handleCloseTab}
            onNewTab={() => handleNewTab()}
            onToggleTransferPopover={() => setTransferPopoverOpen((v) => !v)}
          />

          {cloudAccessHint && (
            <p className="shrink-0 px-4 py-1 text-xs text-neutral-600 dark:text-neutral-300">
              云盘权限：{cloudAccessHint}
            </p>
          )}

          {/* Content Area + Optional Right Inspector */}
          <div className="relative flex-1 min-h-0 flex overflow-hidden">
            <FileViews
              viewMode={viewMode}
              density={uiDensity}
              items={displayedItems}
              allFiles={visibleFiles}
              volumes={volumes}
              activeLocation={activeTab.location}
              selectedIds={selectedIds}
              draggingIds={draggingIds}
              renamingId={renamingId}
              sortField={sortField}
              sortDirection={sortDirection}
              isTrashView={isTrashView}
              loading={activeLoading}
              isSearching={isSearching}
              searchQuery={searchQuery}
              error={activeError}
              canGoParent={Boolean(activeParentAddress)}
              canCreateFolder={canCreateFolderInActiveDir}
              canEnterDemoMode={!isDesktopHost && !isDemoMode && Boolean(bootstrapError)}
              canReconnectNfs={canReconnectActiveNfs}
              reconnectingNfs={reconnectingActiveNfs}
              onRetry={handleRetryActiveView}
              onReconnectNfs={
                activeNfsVolume
                  ? () => handleReconnectNfs(activeNfsVolume.id)
                  : undefined
              }
              onOpenFeedback={() =>
                handleOpenFeedbackFromError(activeError?.message ?? '')
              }
              onGoParent={() => {
                if (activeParentAddress) {
                  navigateTo({ type: 'folder', address: activeParentAddress });
                }
              }}
              onClearSearch={() => {
                setSearchQuery('');
                setSearchOpen(false);
              }}
              onEnterDemoMode={handleEnterDemoMode}
              onSelect={handleSelectIds}
              selectionRef={selectionRef}
              onOpenNode={handleOpenNode}
              onNavigateFolder={(address) => navigateTo({ type: 'folder', address })}
              isDemoMode={isDemoMode}
              loadedFolderKeys={loadedFolderKeys}
              expandedFolderLoading={expandedFolderLoading}
              expandedFolderErrors={expandedFolderErrors}
              onExpandFolder={handleExpandFolder}
              onSortChange={handleSortChange}
              onContextMenu={(e, nodeId) => {
                e.preventDefault();
                setContextMenu({ x: e.clientX, y: e.clientY, targetNodeId: nodeId });
              }}
              onCommitRename={handleCommitRename}
              onCancelRename={() => setRenamingId(null)}
              onNewFolder={handleNewFolder}
              onRestoreFromTrash={handleRestoreFromTrash}
              onDeleteFromTrash={handlePermanentDeleteSelected}
              trashLoading={trashLoading}
              trashError={trashError}
              onEmptyTrash={handleEmptyTrash}
              recycleBinInfo={recycleBinInfo}
              onEmptySystemRecycleBin={handleEmptyTrash}
              onQuickLook={(node) => {
                if (isTrashView || node.recycleBinItem || node.trashed) return;
                recordRecentNode(node);
                setQuickLookId(node.id);
              }}
              onDropOnFolder={(targetAddress, draggedIds) =>
                performTransferToFolder(draggedIds, targetAddress, 'cut')
              }
              onDragStartIds={setDraggingIds}
              onDragEndIds={() => setDraggingIds([])}
            />

            {inspectorOpen && (
              <InspectorPanel
                selectedNodes={selectedNodes}
                currentVolume={locationInfo.volume}
                allVolumes={volumes}
                posixUpdating={Boolean(
                  selectedNodes.length === 1 && posixUpdatingNodeId === selectedNodes[0].id
                )}
                overlay={isCompactInspectorViewport}
                onClose={() => setInspectorOpen(false)}
                onToggleStar={handleToggleStar}
                onUpdatePosixBit={handleUpdatePosixBit}
                onQuickLook={(node) => {
                  if (isTrashView || node.recycleBinItem || node.trashed) return;
                  recordRecentNode(node);
                  setQuickLookId(node.id);
                }}
                onFollowSymlink={(node) => void handleFollowSymlink(node)}
              />
            )}

            <TransferPopover
              open={transferPopoverOpen}
              tasks={transfers}
              onClose={() => setTransferPopoverOpen(false)}
              onClearCompleted={handleClearCompletedTransfers}
              onCancelTask={handleCancelTransfer}
              onRetryTask={handleRetryTransfer}
            />
          </div>

          {/* Bottom Status Bar */}
          <PathStatusBar
            subtitle={
              isSearching
                ? searchLoading
                  ? `正在异步搜索「${searchQuery.trim()}」...`
                  : `异步搜索「${searchQuery.trim()}」· 共 ${displayedItems.length} 项匹配${
                      searchTruncated ? '（已达结果上限）' : ''
                    }`
                : locationInfo.subtitle
            }
            volume={locationInfo.volume}
            itemCount={displayedItems.length}
            selectedCount={selectedIds.length}
          />
        </div>
      </div>

      {/* Overlays & Modals */}
      <QuickLookModal
        node={quickLookNode}
        volume={
          quickLookNode
            ? volumes.find((v) => v.id === quickLookNode.volumeId)
            : undefined
        }
        isRealLocal={Boolean(quickLookNode && isLocalVolume(quickLookNode.volumeId))}
        isRealNfs={Boolean(quickLookNode && isNfsVolume(quickLookNode.volumeId))}
        isRealCloud={Boolean(quickLookNode && isCloudVolume(quickLookNode.volumeId))}
        canPrev={quickLookIndex > 0}
        canNext={quickLookIndex !== -1 && quickLookIndex < displayedItems.length - 1}
        onClose={() => setQuickLookId(null)}
        onPrev={() => {
          if (quickLookIndex > 0) {
            const prevNode = displayedItems[quickLookIndex - 1];
            setQuickLookId(prevNode.id);
            handleSelectIds([prevNode.id]);
          }
        }}
        onNext={() => {
          if (quickLookIndex !== -1 && quickLookIndex < displayedItems.length - 1) {
            const nextNode = displayedItems[quickLookIndex + 1];
            setQuickLookId(nextNode.id);
            handleSelectIds([nextNode.id]);
          }
        }}
        onOpenNode={handleOpenNode}
        onOpenExternal={(node) => {
          void handleOpenExternal(node);
        }}
      />

      {driveIssue && !quickLookNode && !mountModalOpen && volumes.some(v => v.id === driveIssue.volumeId) && (
        <GoogleDriveRecovery
          key={driveIssue.volumeId}
          issue={driveIssue}
          name={volumes.find(v => v.id === driveIssue.volumeId)?.name ?? 'Google Drive'}
          onDismiss={() => clearDrive(driveIssue.volumeId)}
          onRetryFailed={() => checkDrive(driveIssue.volumeId, false)}
          onConnected={async () => {
            clearDrive(driveIssue.volumeId);
            await syncAllVolumes(false);
            const active = activeFolderRef.current?.address;
            if (active?.volumeId === driveIssue.volumeId) {
              await refreshDirectory(active, { silentError: false, forceLoading: true });
            }
          }}
        />
      )}

      <MountModal
        open={mountModalOpen}
        defaultTab={mountModal?.tab}
        editingNfs={editingNfs}
        editingMounted={editingNfs && volumes.find((v) => v.id === editingNfs.volumeId)?.mounted}
        onClose={() => setMountModal(null)}
        onMountNfs={handleSubmitNfs}
        onMountCloud={handleMountNewCloud}
        onSignInCloud={handleSignInCloud}
      />

      <ContextMenu
        menu={contextMenu}
        onToggleStar={handleToggleStar}
        onRemoveRecent={!isSearching && activeTab.location.type === 'recents' ? removeRecent : undefined}
        onRefresh={handleRetryActiveView}
        targetNode={contextMenuTargetNode}
        canPaste={Boolean(clipboard) && canCreateFolderInActiveDir}
        canModifySelection={
          !selectedRestrictedVolume &&
          (!contextMenuTargetNode || !findNonManageableSource(volumes, [contextMenuTargetNode]))
        }
        isTrashView={isTrashView}
        canCreateFolder={canCreateFolderInActiveDir}
        canRevealInExplorer={Boolean(
          isDesktopHost &&
            (contextMenuTargetNode
              ? isLocalVolume(contextMenuTargetNode.volumeId)
              : activeTab.location.type === 'folder' &&
                isLocalVolume(locationInfo.volume?.id))
        )}
        canCopyPath={Boolean(
          contextMenuTargetNode || activeTab.location.type === 'folder'
        )}
        canMoveToTrash={Boolean(
          contextMenuTargetNode &&
            volumeSupportsRecycleBin(contextMenuTargetNode.volumeId) &&
            selectedNodes.every((node) => volumeSupportsRecycleBin(node.volumeId))
        )}
        onClose={() => setContextMenu(null)}
        onOpen={handleOpenNode}
        onOpenInNewTab={(address) => handleNewTab({ type: 'folder', address })}
        onQuickLook={(node) => {
          if (isTrashView || node.recycleBinItem || node.trashed) return;
          recordRecentNode(node);
          setQuickLookId(node.id);
        }}
        onRevealInExplorer={() => {
          void handleRevealInExplorer(contextMenuTargetNode);
        }}
        onCopyFullPath={() => {
          void handleCopyFullPath(contextMenuTargetNode);
        }}
        onStartRename={handleStartRename}
        onCopy={handleCopy}
        onCut={handleCut}
        onPaste={handlePaste}
        onDelete={handleDeleteSelected}
        onPermanentDelete={handlePermanentDeleteSelected}
        onRestore={() => handleRestoreFromTrash(selectedIds)}
        onShowInfo={() => setInspectorOpen(true)}
        onNewFolder={handleNewFolder}
        onNewFile={handleNewFile}
      />

      <ConfirmDialog
        open={Boolean(confirmDialog)}
        title={confirmDialog?.title ?? ''}
        description={confirmDialog?.description ?? ''}
        details={confirmDialog?.details}
        confirmLabel={confirmDialog?.confirmLabel}
        destructive={confirmDialog?.destructive ?? true}
        busy={confirmBusy}
        onCancel={() => {
          if (!confirmBusy) setConfirmDialog(null);
        }}
        onConfirm={() => {
          if (!confirmDialog || confirmBusy) return;
          const action = confirmDialog.onConfirm;
          setConfirmBusy(true);
          void Promise.resolve(action()).finally(() => {
            setConfirmBusy(false);
            setConfirmDialog(null);
          });
        }}
      />

      <ConflictDialog
        open={Boolean(conflictPrompt)}
        mode={conflictPrompt?.mode ?? 'copy'}
        itemName={conflictPrompt?.itemName ?? ''}
        targetFolderName={conflictPrompt?.targetFolderName ?? ''}
        remainingCount={conflictPrompt?.remainingCount ?? 0}
        onResolve={(resolution, applyToAll) => {
          conflictPrompt?.resolve({ resolution, applyToAll });
        }}
        onCancel={() => {
          conflictPrompt?.resolve(null);
        }}
      />

      <SettingsModal
        open={settingsModalOpen}
        initialCategory={settingsInitialCategory}
        onClose={() => setSettingsModalOpen(false)}
        appearanceTheme={appearanceTheme}
        onChangeAppearanceTheme={setAppearanceTheme}
        uiDensity={uiDensity}
        onChangeUiDensity={setUiDensity}
        sidebarCollapsed={sidebarCollapsed}
        onToggleSidebar={() => setSidebarCollapsed((v) => !v)}
        inspectorOpen={inspectorOpen}
        onToggleInspector={() => setInspectorOpen((v) => !v)}
        sidebarSections={sidebarSections}
        onToggleSidebarSection={(key) =>
          setSidebarSections((prev) => ({ ...prev, [key]: !prev[key] }))
        }
        viewMode={viewMode}
        onViewModeChange={setViewMode}
        sortField={sortField}
        sortDirection={sortDirection}
        onSortFieldChange={(field) =>
          setSortConfig((prev) => ({ ...prev, field }))
        }
        onSortDirectionChange={(direction) =>
          setSortConfig((prev) => ({ ...prev, direction }))
        }
        restoreTabsOnStartup={restoreTabsOnStartup}
        onToggleRestoreTabs={() => setRestoreTabsOnStartup((v) => !v)}
        rememberWindowBounds={rememberWindowBounds}
        onToggleRememberWindowBounds={() => setRememberWindowBounds((v) => !v)}
        showHiddenFiles={showHiddenFiles}
        onToggleShowHiddenFiles={handleToggleHidden}
        showJunctions={showJunctions}
        onToggleShowJunctions={handleToggleShowJunctions}
        appVersion={appVersion}
        autoCheckUpdates={autoCheckUpdates}
        onToggleAutoCheckUpdates={handleToggleAutoCheckUpdates}
        previewUpdatesEnabled={previewUpdatesEnabled}
        pendingStableReturn={pendingStableReturn}
        onTogglePreviewUpdates={handleTogglePreviewUpdates}
        checkingForUpdates={checkingForUpdates}
        updateAvailableVersion={updateAvailableVersion}
        onCheckForUpdates={handleCheckForUpdates}
        trayPreferences={trayPreferences}
        onUpdateTrayPreferences={handleUpdateTrayPreferences}
        onResetFirstClosePrompt={() => {
          handleUpdateTrayPreferences({ lastPromptedVersion: null });
          showToast('已重置「更新后首次关闭提示」，下次点击关闭按钮将重新提示');
        }}
        onOpenFeedback={() => {
          setFeedbackInitialAttachments([]);
          setFeedbackInitialError('');
          setFeedbackModalOpen(true);
        }}
        onResetPreferences={handleResetPreferences}
      />

      <TrayClosePromptModal
        open={Boolean(trayClosePrompt)}
        reason={trayClosePrompt?.reason ?? 'post_update'}
        appVersion={appVersion}
        initialChoice={
          trayPreferences.closeAction === 'exit' ? 'exit' : 'minimize_to_tray'
        }
        activeTransferCount={activeTransferCount}
        mountedRemoteCount={mountedRemoteCount}
        onConfirm={(choice, remember) => {
          void handleConfirmClosePrompt(choice, remember);
        }}
        onOpenTraySettings={() => {
          setTrayClosePrompt(null);
          openSettingsCategory('tray');
        }}
        onCancel={() => setTrayClosePrompt(null)}
      />

      <TrayContextMenu
        open={Boolean(trayContextMenu)}
        position={trayContextMenu}
        appVersion={appVersion}
        windowVisible={!windowHiddenToTray}
        trayPreferences={trayPreferences}
        volumes={volumes}
        systemFolders={systemFolders}
        favoriteNodes={favoriteNodeList}
        activeTransferCount={activeTransferCount}
        updateAvailableVersion={updateAvailableVersion}
        onClose={() => setTrayContextMenu(null)}
        onToggleWindow={() => {
          if (windowHiddenToTray) {
            handleRestoreFromTray(false);
          } else {
            void executeHideToTray(true);
          }
        }}
        onNewTab={() => handleRestoreFromTray(true)}
        onNavigate={(location) => {
          handleRestoreFromTray(false);
          navigateTo(location);
        }}
        onOpenVolume={(address) => {
          handleRestoreFromTray(false);
          navigateTo({ type: 'folder', address });
        }}
        onReconnectVolume={(volumeId) => {
          handleRestoreFromTray(false);
          void handleReconnectNfs(volumeId);
        }}
        onOpenMountModal={(tab) => {
          handleRestoreFromTray(false);
          setMountModal({ tab });
        }}
        onOpenTransfers={() => {
          handleRestoreFromTray(false);
          setTransferPopoverOpen(true);
        }}
        onToggleLaunchAtStartup={() => {
          const nextVal = !trayPreferences.launchAtStartup;
          handleUpdateTrayPreferences({ launchAtStartup: nextVal });
          showToast(nextVal ? '已开启开机自动启动' : '已关闭开机自动启动');
        }}
        onChangeCloseAction={(action: CloseWindowAction) => {
          handleUpdateTrayPreferences({
            closeAction: action,
            lastPromptedVersion: appVersion,
          });
          showToast(
            action === 'minimize_to_tray'
              ? '关闭按钮已设为「最小化到系统托盘」'
              : action === 'exit'
                ? '关闭按钮已设为「直接退出 Filer」'
                : '关闭按钮已设为「每次关闭时询问」'
          );
        }}
        onCheckUpdates={() => {
          handleRestoreFromTray(false);
          void handleCheckForUpdates();
        }}
        onOpenSettings={(cat) => openSettingsCategory(cat ?? 'tray')}
        onOpenFeedback={() => {
          handleRestoreFromTray(false);
          setFeedbackInitialAttachments([]);
          setFeedbackInitialError('');
          setFeedbackModalOpen(true);
        }}
        onQuit={handleRequestQuitFromTray}
      />

      <SystemTrayWidget
        isDesktopHost={isDesktopHost}
        appVersion={appVersion}
        trayPreferences={trayPreferences}
        windowHiddenToTray={windowHiddenToTray}
        appExitedInBrowser={appExitedInBrowser}
        activeTransferCount={activeTransferCount}
        mountedRemoteCount={mountedRemoteCount}
        updateAvailableVersion={updateAvailableVersion}
        balloons={trayBalloons}
        onDismissBalloon={dismissTrayBalloon}
        onDisableBalloons={() => {
          handleUpdateTrayPreferences({ showTrayBalloonNotifications: false });
          showToast('已关闭托盘气泡通知');
        }}
        onTrayIconClick={handleTrayIconClick}
        onTrayIconContextMenu={(pos) => setTrayContextMenu(pos)}
        onRestoreWindow={() => handleRestoreFromTray(false)}
        onOpenTraySettings={() => openSettingsCategory('tray')}
        onRelaunchInBrowser={() => {
          setAppExitedInBrowser(false);
          setWindowHiddenToTray(false);
        }}
      />

      <UpdateModal
        open={updateModalOpen}
        checking={checkingForUpdates}
        currentVersion={appVersion}
        checkResult={updateCheckResult}
        progress={updateProgress}
        actionError={updateActionError}
        previewUpdatesEnabled={previewUpdatesEnabled}
        pendingStableReturn={pendingStableReturn}
        onTogglePreviewUpdates={handleTogglePreviewUpdates}
        onClose={() => setUpdateModalOpen(false)}
        onCheckAgain={handleCheckForUpdates}
        onDownload={handleDownloadUpdate}
        onCancelDownload={handleCancelUpdateDownload}
        onInstall={handleInstallUpdate}
        onReveal={handleRevealUpdate}
        onOpenReleasePage={handleOpenReleasePage}
        onSkipVersion={handleSkipUpdateVersion}
      />

      <FeedbackModal
        open={feedbackModalOpen}
        appVersion={appVersion}
        logDirectoryPath={logDirectoryPath}
        initialAttachments={feedbackInitialAttachments}
        initialErrorMessage={feedbackInitialError}
        onClose={() => {
          setFeedbackModalOpen(false);
          setFeedbackInitialAttachments([]);
          setFeedbackInitialError('');
        }}
        onSubmitted={() => showToast('反馈已收到')}
      />

      {/* Subtle Floating Action Toast */}
      {toastMessage && (
        <div
          role="status"
          aria-live="polite"
          className="fixed bottom-11 left-1/2 -translate-x-1/2 z-50 px-4 py-2 rounded-[9px] bg-neutral-900/92 dark:bg-neutral-100/94 text-white dark:text-neutral-900 text-[12.5px] font-medium shadow-lg backdrop-blur-md pointer-events-none"
        >
          {toastMessage}
        </div>
      )}
    </div>
  );
};

export default App;
