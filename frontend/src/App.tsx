import React, { useState, useMemo, useEffect, useCallback, useRef } from 'react';
import {
  ClipboardState,
  CloudMountConfig,
  ConflictResolution,
  ContextMenuState,
  FileNode,
  FinderTab,
  NfsMountConfig,
  RecycleBinInfo,
  SortDirection,
  SortField,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  SystemFolder,
  TransferTask,
  ViewMode,
} from './types';
import { INITIAL_FILES, INITIAL_VOLUMES, PREVIEW_IMAGES } from './data/initialFileSystem';
import { Sidebar } from './components/Sidebar';
import { WindowHeader } from './components/WindowHeader';
import { FileViews } from './components/FileViews';
import { InspectorPanel } from './components/InspectorPanel';
import { QuickLookModal } from './components/QuickLookModal';
import { MountModal } from './components/MountModal';
import { ContextMenu } from './components/ContextMenu';
import { TransferPopover } from './components/TransferPopover';
import { PathStatusBar } from './components/PathStatusBar';
import { ConfirmDialog } from './components/ConfirmDialog';
import { ConflictDialog } from './components/ConflictDialog';
import {
  BridgeRpcError,
  DirectoryChangedEvent,
  hostBridge,
  StorageVolumesChangedEvent,
  WindowStateSnapshot,
} from './bridge/hostBridge';
import {
  STORAGE_ROOT_PATH,
  combinePosixStoragePath,
  combineStoragePath,
  getParentStoragePath,
  getStoragePathSegments,
  normalizeStoragePath,
  toStorageNodeId,
} from './utils/storagePath';

const INITIAL_TABS: FinderTab[] = [
  {
    id: 'tab-1',
    location: { type: 'folder', folderId: 'd-nfs-src-protocol' },
    history: [
      { type: 'folder', folderId: 'root-local-d' },
      { type: 'folder', folderId: 'd-folder-nfssharp' },
      { type: 'folder', folderId: 'd-nfs-src' },
      { type: 'folder', folderId: 'd-nfs-src-client' },
      { type: 'folder', folderId: 'd-nfs-src-protocol' },
    ],
    historyIndex: 4,
    selectedIds: ['d-nfs-src-v3'],
  },
  {
    id: 'tab-2',
    location: { type: 'folder', folderId: 'nfs-media-2026-11' },
    history: [
      { type: 'folder', folderId: 'root-nfs-media' },
      { type: 'folder', folderId: 'nfs-media-photos' },
      { type: 'folder', folderId: 'nfs-media-2026' },
      { type: 'folder', folderId: 'nfs-media-2026-11' },
    ],
    historyIndex: 3,
    selectedIds: ['nfs-media-2026-11-raw'],
  },
  {
    id: 'tab-3',
    location: { type: 'folder', folderId: 'od-arch-win' },
    history: [
      { type: 'folder', folderId: 'root-cloud-onedrive' },
      { type: 'folder', folderId: 'od-folder-team' },
      { type: 'folder', folderId: 'od-arch-review' },
      { type: 'folder', folderId: 'od-arch-q4' },
      { type: 'folder', folderId: 'od-arch-win' },
    ],
    historyIndex: 4,
    selectedIds: ['od-arch-ui-final'],
  },
];

const MOCK_SYSTEM_FOLDERS: SystemFolder[] = [
  {
    key: 'desktop',
    name: '桌面',
    nativePath: 'C:\\Users\\Demo\\Desktop',
    address: { volumeId: 'vol-local-c', path: '/Users/Demo/Desktop' },
    nodeId: 'c-desktop',
    exists: true,
  },
  {
    key: 'documents',
    name: '文稿',
    nativePath: 'C:\\Users\\Demo\\Documents',
    address: { volumeId: 'vol-local-c', path: '/Users/Demo/Documents' },
    nodeId: 'c-documents',
    exists: true,
  },
  {
    key: 'downloads',
    name: '下载',
    nativePath: 'C:\\Users\\Demo\\Downloads',
    address: { volumeId: 'vol-local-c', path: '/Users/Demo/Downloads' },
    nodeId: 'c-downloads',
    exists: true,
  },
];

const MOCK_LOCAL_VOLUME_IDS = new Set(
  INITIAL_VOLUMES.filter((v) => v.category === 'local').map((v) => v.id)
);

function parseStorageNodeId(
  nodeId: string,
  preserveBackslashes?: boolean
): StorageAddress | null {
  const idx = nodeId.indexOf(':');
  if (idx <= 0) return null;
  const volumeId = nodeId.slice(0, idx);
  const rawPath = nodeId.slice(idx + 1);
  const shouldPreserveBackslashes = preserveBackslashes ?? volumeId.startsWith('vol-nfs-');
  try {
    return {
      volumeId,
      path: normalizeStoragePath(rawPath, shouldPreserveBackslashes),
    };
  } catch {
    return null;
  }
}

function buildLocalVolumeRootNode(vol: StorageVolume): FileNode {
  const now = new Date().toISOString();
  return {
    id: vol.rootFolderId,
    parentId: null,
    volumeId: vol.id,
    path: '/',
    parentPath: null,
    name: vol.name,
    kind: 'folder',
    kindLabel: '磁盘卷',
    sizeBytes: 0,
    modifiedAt: now,
    createdAt: now,
  };
}

function buildNfsVolumeRootNode(vol: StorageVolume): FileNode {
  const now = new Date().toISOString();
  return {
    id: vol.rootFolderId,
    parentId: null,
    volumeId: vol.id,
    path: '/',
    parentPath: null,
    name: vol.name,
    kind: 'folder',
    kindLabel: `${vol.fileSystem || 'NFSv3'} 挂载点`,
    sizeBytes: 0,
    modifiedAt: now,
    createdAt: now,
    isReadOnly: vol.readOnly ?? vol.nfsConfig?.readOnly,
    posixMode: 0o755,
    uid: vol.nfsConfig?.uid,
    gid: vol.nfsConfig?.gid,
  };
}

function buildAncestorFolderNodes(
  address: StorageAddress,
  vol: StorageVolume | undefined
): FileNode[] {
  const preserveBackslashes = vol?.category === 'nfs' || address.volumeId.startsWith('vol-nfs-');
  const segments = getStoragePathSegments(address.path, preserveBackslashes);
  const nodes: FileNode[] = [];
  const now = new Date().toISOString();

  if (vol) {
    nodes.push(
      vol.category === 'nfs' ? buildNfsVolumeRootNode(vol) : buildLocalVolumeRootNode(vol)
    );
  }

  let currentPath = '/';
  for (const segment of segments) {
    const parentPath = currentPath;
    currentPath = currentPath === '/' ? `/${segment}` : `${currentPath}/${segment}`;
    const nodeId = toStorageNodeId(
      { volumeId: address.volumeId, path: currentPath },
      preserveBackslashes
    );
    const parentId = toStorageNodeId(
      { volumeId: address.volumeId, path: parentPath },
      preserveBackslashes
    );

    nodes.push({
      id: nodeId,
      parentId,
      volumeId: address.volumeId,
      path: currentPath,
      parentPath,
      name: segment,
      kind: 'folder',
      kindLabel: '文件夹',
      sizeBytes: 0,
      modifiedAt: now,
      createdAt: now,
    });
  }

  return nodes;
}

function locationsEqual(a: SpecialLocation, b: SpecialLocation): boolean {
  if (a.type !== b.type) return false;
  if (a.type === 'folder' && b.type === 'folder') return a.folderId === b.folderId;
  return true;
}

export const App: React.FC = () => {
  const [volumes, setVolumes] = useState<StorageVolume[]>(INITIAL_VOLUMES);
  const [systemFolders, setSystemFolders] = useState<SystemFolder[]>(MOCK_SYSTEM_FOLDERS);
  const [realLocalVolumeIds, setRealLocalVolumeIds] = useState<Set<string>>(() => new Set());
  const [realNfsVolumeIds, setRealNfsVolumeIds] = useState<Set<string>>(() => new Set());
  const realNfsVolumeIdsRef = useRef<Set<string>>(realNfsVolumeIds);
  realNfsVolumeIdsRef.current = realNfsVolumeIds;
  const [posixUpdatingNodeId, setPosixUpdatingNodeId] = useState<string | null>(null);
  const [files, setFiles] = useState<FileNode[]>(INITIAL_FILES);
  const [tabs, setTabs] = useState<FinderTab[]>(INITIAL_TABS);
  const [activeTabId, setActiveTabId] = useState<string>('tab-1');
  const hasSyncedInitialLocalVolumes = useRef(false);

  const [viewMode, setViewMode] = useState<ViewMode>('list');
  const [sortConfig, setSortConfig] = useState<{ field: SortField; direction: SortDirection }>({
    field: 'name',
    direction: 'asc',
  });
  const sortField = sortConfig.field;
  const sortDirection = sortConfig.direction;
  const [searchQuery, setSearchQuery] = useState('');
  const [searchOpen, setSearchOpen] = useState(false);
  const [inspectorOpen, setInspectorOpen] = useState(true);
  const isDesktopHost = hostBridge.isDesktopHost;
  const [darkMode, setDarkMode] = useState(false);
  const [isMaximized, setIsMaximized] = useState(!isDesktopHost);

  const [renamingId, setRenamingId] = useState<string | null>(null);
  const [draggingIds, setDraggingIds] = useState<string[]>([]);
  const [clipboard, setClipboard] = useState<ClipboardState | null>(null);
  const [quickLookId, setQuickLookId] = useState<string | null>(null);
  const [contextMenu, setContextMenu] = useState<ContextMenuState | null>(null);
  const [mountModal, setMountModal] = useState<{ open: boolean; tab: 'nfs' | 'cloud' }>({
    open: false,
    tab: 'nfs',
  });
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

  const showToast = useCallback((msg: string) => {
    setToastMessage(msg);
  }, []);

  const refreshRecycleBinInfo = useCallback(async () => {
    if (!isDesktopHost) return;
    try {
      const info = await hostBridge.storage.getRecycleBinInfo();
      setRecycleBinInfo(info);
    } catch {
      // Ignore transient errors querying system Recycle Bin.
    }
  }, [isDesktopHost]);

  useEffect(() => {
    if (!toastMessage) return;
    const t = setTimeout(() => setToastMessage(null), 2600);
    return () => clearTimeout(t);
  }, [toastMessage]);

  useEffect(() => {
    document.documentElement.classList.toggle('dark', darkMode);
  }, [darkMode]);

  const syncLocalVolumes = useCallback(async (isInitialLoad: boolean) => {
    try {
      const [localVolumes, folders] = await Promise.all([
        hostBridge.storage.listVolumes('local'),
        hostBridge.storage.listSystemFolders(),
      ]);

      const nextLocalIds = new Set(localVolumes.map((v) => v.id));
      const volumeById = new Map(localVolumes.map((v) => [v.id, v]));

      setRealLocalVolumeIds(nextLocalIds);
      setSystemFolders(folders);
      setVolumes((prev) => [
        ...localVolumes,
        ...prev.filter((v) => v.category !== 'local'),
      ]);

      const structuralNodes = new Map<string, FileNode>();
      for (const vol of localVolumes) {
        const rootNode = buildLocalVolumeRootNode(vol);
        structuralNodes.set(rootNode.id, rootNode);
      }
      for (const folder of folders) {
        const ancestors = buildAncestorFolderNodes(
          folder.address,
          volumeById.get(folder.address.volumeId)
        );
        for (const node of ancestors) {
          if (!structuralNodes.has(node.id)) {
            structuralNodes.set(node.id, node);
          }
        }
      }

      setFiles((prev) => {
        const kept = prev.filter((node) => {
          // Drop mock local nodes and nodes from unplugged local volumes.
          if (MOCK_LOCAL_VOLUME_IDS.has(node.volumeId) && !node.id.includes(':')) {
            return false;
          }
          const parsed = parseStorageNodeId(node.id);
          if (parsed && !nextLocalIds.has(parsed.volumeId) && node.volumeId.startsWith('vol-local-')) {
            return false;
          }
          return true;
        });

        const byId = new Map(kept.map((n) => [n.id, n]));
        for (const [id, node] of structuralNodes) {
          const existing = byId.get(id);
          byId.set(id, existing ? { ...existing, name: node.name } : node);
        }
        return Array.from(byId.values());
      });

      const shouldResetInitialLocalTab =
        isInitialLoad && !hasSyncedInitialLocalVolumes.current;
      hasSyncedInitialLocalVolumes.current = true;

      const firstMountedLocal = localVolumes.find((v) => v.mounted) ?? localVolumes[0];
      if (firstMountedLocal) {
        const defaultLoc: SpecialLocation = {
          type: 'folder',
          folderId: firstMountedLocal.rootFolderId,
        };

        setTabs((prev) =>
          prev.map((tab) => {
            if (tab.location.type !== 'folder') return tab;
            const folderId = tab.location.folderId;
            const parsed = parseStorageNodeId(folderId);
            const isMockLocalTab = shouldResetInitialLocalTab && tab.id === 'tab-1';
            const isRemovedLocalVolume =
              parsed !== null &&
              parsed.volumeId.startsWith('vol-local-') &&
              !nextLocalIds.has(parsed.volumeId);

            if (isMockLocalTab || isRemovedLocalVolume) {
              return {
                ...tab,
                location: defaultLoc,
                history: [defaultLoc],
                historyIndex: 0,
                selectedIds: [],
              };
            }
            return tab;
          })
        );
      }
    } catch {
      // Fall back to existing state if host bridge is temporarily unavailable.
    }
  }, []);

  const syncNfsVolumes = useCallback(async () => {
    try {
      const nfsVolumes = await hostBridge.storage.listVolumes('nfs');
      const nextMountedNfsIds = new Set(nfsVolumes.map((v) => v.id));

      setRealNfsVolumeIds((prev) => {
        const merged = new Set(prev);
        for (const id of nextMountedNfsIds) {
          merged.add(id);
        }
        return merged;
      });

      setVolumes((prev) => {
        const reconciled = prev
          .filter((v) => !(v.category === 'nfs' && nextMountedNfsIds.has(v.id)))
          .map((v) => {
            if (
              v.category === 'nfs' &&
              v.mounted &&
              realNfsVolumeIdsRef.current.has(v.id) &&
              !nextMountedNfsIds.has(v.id)
            ) {
              const cleanName = v.name.replace(' (未挂载)', '');
              return {
                ...v,
                mounted: false,
                name: `${cleanName} (未挂载)`,
              };
            }
            return v;
          });
        return [...reconciled, ...nfsVolumes];
      });

      if (nfsVolumes.length > 0) {
        setFiles((prev) => {
          const byId = new Map(prev.map((n) => [n.id, n]));
          for (const vol of nfsVolumes) {
            const rootNode = buildNfsVolumeRootNode(vol);
            const existing = byId.get(rootNode.id);
            byId.set(rootNode.id, existing ? { ...existing, name: rootNode.name } : rootNode);
          }
          return Array.from(byId.values());
        });
      }
    } catch {
      // Isolate NFS query timeouts/errors so local volume synchronization is never affected.
    }
  }, []);

  useEffect(() => {
    if (!isDesktopHost) return;

    let active = true;
    const unsubscribeWindow = hostBridge.onEvent<WindowStateSnapshot>(
      'window.stateChanged',
      (state) => {
        if (active && typeof state?.isMaximized === 'boolean') {
          setIsMaximized(state.isMaximized);
        }
      }
    );

    const unsubscribeVolumes = hostBridge.onEvent<StorageVolumesChangedEvent>(
      'storage.volumesChanged',
      (evt) => {
        if (!active) return;
        const volumeId = evt?.volumeId ?? '';
        if (volumeId.startsWith('vol-local-')) {
          void syncLocalVolumes(false);
        } else if (volumeId.startsWith('vol-nfs-')) {
          void syncNfsVolumes();
        } else {
          void syncLocalVolumes(false);
          void syncNfsVolumes();
        }
      }
    );

    hostBridge.windowControls
      .getState()
      .then((state) => {
        if (active) setIsMaximized(state.isMaximized);
      })
      .catch(() => {
        // Ignore bridge errors if host is shutting down.
      });

    hostBridge.ping().catch(() => {
      // Initial handshake check; errors are surfaced on subsequent RPCs.
    });

    void syncLocalVolumes(true);
    void syncNfsVolumes();
    void refreshRecycleBinInfo();

    return () => {
      active = false;
      unsubscribeWindow();
      unsubscribeVolumes();
    };
  }, [isDesktopHost, syncLocalVolumes, syncNfsVolumes, refreshRecycleBinInfo]);

  const handleMinimizeWindow = useCallback(() => {
    if (isDesktopHost) {
      void hostBridge.windowControls.minimize().catch(() => {});
    } else {
      setIsMaximized((m) => !m);
    }
  }, [isDesktopHost]);

  const handleToggleMaximize = useCallback(() => {
    if (isDesktopHost) {
      void hostBridge.windowControls
        .toggleMaximize()
        .then((state) => setIsMaximized(state.isMaximized))
        .catch(() => {});
    } else {
      setIsMaximized((m) => !m);
    }
  }, [isDesktopHost]);

  const handleCloseWindow = useCallback(() => {
    if (isDesktopHost) {
      void hostBridge.windowControls.close().catch(() => {});
    } else {
      setIsMaximized((m) => !m);
    }
  }, [isDesktopHost]);

  const handleStartWindowDrag = useCallback(() => {
    if (isDesktopHost) {
      void hostBridge.windowControls.startDrag().catch(() => {});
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

  const volumesRef = useRef<StorageVolume[]>(volumes);
  volumesRef.current = volumes;

  const localNavGenerationRef = useRef(0);
  const inFlightGenerationRef = useRef<number | null>(null);
  const pendingLocalRefreshRef = useRef<{
    address: StorageAddress;
    folderId: string;
    silentError: boolean;
  } | null>(null);
  const activeLocalTargetRef = useRef<{ folderId: string; address: StorageAddress } | null>(null);

  const refreshLocalDirectory = useCallback(
    async (
      parsed: StorageAddress,
      folderId: string,
      options?: { silentError?: boolean }
    ) => {
      const generation = localNavGenerationRef.current;
      const silentError = options?.silentError ?? false;

      // Coalesce overlapping refreshes for the same active folder into a single trailing refresh
      // so slow directories still render completed listings instead of starving under continuous changes.
      if (inFlightGenerationRef.current === generation) {
        const existingPending = pendingLocalRefreshRef.current;
        pendingLocalRefreshRef.current = {
          address: parsed,
          folderId,
          silentError: existingPending ? existingPending.silentError && silentError : silentError,
        };
        return;
      }

      inFlightGenerationRef.current = generation;
      let currentTarget = { address: parsed, folderId, silentError };

      while (true) {
        try {
          const listing = await hostBridge.storage.listDirectory(currentTarget.address);
          if (localNavGenerationRef.current !== generation) {
            return;
          }

          const targetVol = volumesRef.current.find((v) => v.id === currentTarget.address.volumeId);
          const ancestors = buildAncestorFolderNodes(currentTarget.address, targetVol);
          const nextEntryIds = new Set(listing.entries.map((entry) => entry.id));

          setFiles((prev) => {
            const previousById = new Map(prev.map((n) => [n.id, n]));

            // Evict removed direct children AND all of their cached descendants so deleted subtrees
            // do not linger in global search, Recents, or Favorites.
            const childrenByParent = new Map<string, string[]>();
            for (const node of prev) {
              if (!node.parentId) continue;
              const list = childrenByParent.get(node.parentId);
              if (list) {
                list.push(node.id);
              } else {
                childrenByParent.set(node.parentId, [node.id]);
              }
            }

            const evictedIds = new Set<string>();
            const queue: string[] = [];
            for (const node of prev) {
              if (node.parentId === currentTarget.folderId && !nextEntryIds.has(node.id)) {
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

            // Replace direct children of the listed folder while preserving ancestor nodes and other folders.
            const withoutOldChildren = prev.filter(
              (n) => n.parentId !== currentTarget.folderId && !evictedIds.has(n.id)
            );
            const byId = new Map(withoutOldChildren.map((n) => [n.id, n]));
            for (const ancestor of ancestors) {
              if (!byId.has(ancestor.id)) {
                const previousAncestor = previousById.get(ancestor.id);
                byId.set(
                  ancestor.id,
                  previousAncestor?.starred !== undefined
                    ? { ...ancestor, starred: previousAncestor.starred }
                    : ancestor
                );
              }
            }
            for (const entry of listing.entries) {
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

          // Drop deleted items from selection in tabs currently viewing this folder.
          setTabs((prev) =>
            prev.map((tab) => {
              if (tab.location.type !== 'folder' || tab.location.folderId !== currentTarget.folderId) {
                return tab;
              }
              if (tab.selectedIds.length === 0) return tab;
              const remaining = tab.selectedIds.filter((id) => nextEntryIds.has(id));
              return remaining.length === tab.selectedIds.length
                ? tab
                : { ...tab, selectedIds: remaining };
            })
          );
        } catch (err: unknown) {
          if (localNavGenerationRef.current !== generation) {
            return;
          }
          if (!currentTarget.silentError) {
            const message = err instanceof Error ? err.message : '无法读取目录内容';
            showToast(message);
          }
        }

        if (localNavGenerationRef.current !== generation) {
          return;
        }

        const nextPending = pendingLocalRefreshRef.current;
        if (!nextPending) {
          if (inFlightGenerationRef.current === generation) {
            inFlightGenerationRef.current = null;
          }
          return;
        }

        pendingLocalRefreshRef.current = null;
        currentTarget = nextPending;
      }
    },
    [showToast]
  );

  // Subscribe to debounced FileSystemWatcher directory change events from the desktop host.
  useEffect(() => {
    if (!isDesktopHost) return;

    const unsubscribe = hostBridge.onEvent<DirectoryChangedEvent>(
      'storage.directoryChanged',
      (evt) => {
        const target = activeLocalTargetRef.current;
        if (!target || evt.folderId !== target.folderId) {
          return;
        }
        void refreshLocalDirectory(target.address, target.folderId, { silentError: true });
      }
    );

    return () => {
      unsubscribe();
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
    };
  }, [isDesktopHost, refreshLocalDirectory]);

  // Load directory contents for mounted Local & NFS volumes and manage FileSystemWatcher for local folders.
  useEffect(() => {
    if (!isDesktopHost) return;

    localNavGenerationRef.current += 1;
    pendingLocalRefreshRef.current = null;

    if (activeTab.location.type !== 'folder') {
      activeLocalTargetRef.current = null;
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
      if (activeTab.location.type === 'trash') {
        void refreshRecycleBinInfo();
      }
      return;
    }

    const folderId = activeTab.location.folderId;
    const parsed = parseStorageNodeId(folderId);
    const isRealLocal = Boolean(parsed && realLocalVolumeIds.has(parsed.volumeId));
    const isRealNfs = Boolean(parsed && realNfsVolumeIds.has(parsed.volumeId));

    if (!parsed || (!isRealLocal && !isRealNfs)) {
      activeLocalTargetRef.current = null;
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
      return;
    }

    if (isRealLocal) {
      activeLocalTargetRef.current = { folderId, address: parsed };
      void refreshLocalDirectory(parsed, folderId, { silentError: false });
      void hostBridge.storage.watchDirectory(parsed, 'active').catch(() => {
        // Directory listing already reports permission/not-found errors to the user.
      });
    } else {
      // NFSv3 does not push directory watch events; unwatch any previous local handle and list remotely.
      activeLocalTargetRef.current = { folderId, address: parsed };
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
      void refreshLocalDirectory(parsed, folderId, { silentError: false });
    }

    return () => {
      localNavGenerationRef.current += 1;
      pendingLocalRefreshRef.current = null;
    };
  }, [
    isDesktopHost,
    activeTab.location,
    realLocalVolumeIds,
    realNfsVolumeIds,
    refreshLocalDirectory,
    refreshRecycleBinInfo,
  ]);

  const updateActiveTab = useCallback(
    (updater: (tab: FinderTab) => FinderTab) => {
      setTabs((prev) =>
        prev.map((t) => (t.id === activeTab.id ? updater(t) : t))
      );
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
          selectedIds: [],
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
        selectedIds: [],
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
        selectedIds: [],
      };
    });
  }, [updateActiveTab]);

  const handleSelectIds = useCallback(
    (ids: string[]) => {
      updateActiveTab((tab) => ({ ...tab, selectedIds: ids }));
    },
    [updateActiveTab]
  );

  const mountedVolumeIds = useMemo(
    () => new Set(volumes.filter((v) => v.mounted).map((v) => v.id)),
    [volumes]
  );

  // Current location metadata (title, subtitle, volume, breadcrumbs)
  const locationInfo = useMemo(() => {
    const loc = activeTab.location;
    if (loc.type === 'recents') {
      return { title: '最近使用', subtitle: '跨本地、云盘与 NFS 共享', volume: undefined, breadcrumbs: [] as FileNode[] };
    }
    if (loc.type === 'favorites') {
      return { title: '星标收藏', subtitle: '已固定项目', volume: undefined, breadcrumbs: [] as FileNode[] };
    }
    if (loc.type === 'trash') {
      return { title: '废纸篓', subtitle: '已删除项目', volume: undefined, breadcrumbs: [] as FileNode[] };
    }

    const folder = files.find((f) => f.id === loc.folderId);
    const vol = folder ? volumes.find((v) => v.id === folder.volumeId) : undefined;
    const crumbs: FileNode[] = [];
    let cursor = folder;
    while (cursor) {
      crumbs.unshift(cursor);
      cursor = cursor.parentId
        ? files.find((f) => f.id === cursor!.parentId)
        : undefined;
    }

    let subtitle: string | undefined;
    if (vol?.category === 'nfs' && vol.nfsConfig) {
      subtitle = `${vol.nfsConfig.host}:${vol.nfsConfig.exportPath} · ${vol.nfsConfig.protocol}`;
    } else if (vol?.category === 'cloud' && vol.cloudConfig) {
      subtitle = `${vol.cloudConfig.provider} · ${vol.cloudConfig.syncMode}`;
    } else if (vol?.driveLetter) {
      subtitle = `${vol.driveLetter}\\ · ${vol.fileSystem}`;
    }

    return {
      title: folder?.name ?? '访达中心',
      subtitle,
      volume: vol,
      breadcrumbs: crumbs,
    };
  }, [activeTab.location, files, volumes]);

  const getTabTitle = useCallback(
    (tab: FinderTab) => {
      const loc = tab.location;
      if (loc.type === 'recents') return '最近使用';
      if (loc.type === 'favorites') return '星标收藏';
      if (loc.type === 'trash') return '废纸篓';
      return files.find((f) => f.id === loc.folderId)?.name ?? '文件夹';
    },
    [files]
  );

  // Compute displayed items
  const displayedItems = useMemo(() => {
    const loc = activeTab.location;
    const q = searchQuery.trim().toLowerCase();

    let list: FileNode[] = [];

    if (q) {
      // Global spotlight search across all mounted volumes
      list = files.filter(
        (f) =>
          f.parentId !== null &&
          !f.trashed &&
          mountedVolumeIds.has(f.volumeId) &&
          (f.name.toLowerCase().includes(q) ||
            f.kindLabel.toLowerCase().includes(q) ||
            (f.textContent && f.textContent.toLowerCase().includes(q)))
      );
    } else if (loc.type === 'recents') {
      list = files
        .filter(
          (f) =>
            f.parentId !== null &&
            !f.trashed &&
            f.kind !== 'folder' &&
            mountedVolumeIds.has(f.volumeId)
        )
        .sort((a, b) => b.modifiedAt.localeCompare(a.modifiedAt))
        .slice(0, 18);
    } else if (loc.type === 'favorites') {
      list = files.filter(
        (f) => !f.trashed && f.starred && mountedVolumeIds.has(f.volumeId)
      );
    } else if (loc.type === 'trash') {
      list = files.filter((f) => f.trashed);
    } else {
      list = files.filter((f) => f.parentId === loc.folderId && !f.trashed);
    }

    // Apply sort (keep recents default unless user explicitly changes)
    const sorted = [...list].sort((a, b) => {
      if (sortField !== 'modifiedAt' || loc.type !== 'recents') {
        if (a.kind === 'folder' && b.kind !== 'folder') return -1;
        if (a.kind !== 'folder' && b.kind === 'folder') return 1;
      }
      let cmp = 0;
      if (sortField === 'name') {
        cmp = a.name.localeCompare(b.name, 'zh-CN');
      } else if (sortField === 'modifiedAt') {
        const ta = Date.parse(a.modifiedAt);
        const tb = Date.parse(b.modifiedAt);
        cmp = Number.isNaN(ta) || Number.isNaN(tb)
          ? a.modifiedAt.localeCompare(b.modifiedAt)
          : ta - tb;
      } else if (sortField === 'size') {
        cmp = a.sizeBytes - b.sizeBytes;
      } else if (sortField === 'kind') {
        cmp = a.kindLabel.localeCompare(b.kindLabel, 'zh-CN');
      }
      return sortDirection === 'asc' ? cmp : -cmp;
    });

    return sorted;
  }, [activeTab.location, files, searchQuery, mountedVolumeIds, sortField, sortDirection]);

  const selectedNodes = useMemo(
    () => files.filter((f) => activeTab.selectedIds.includes(f.id)),
    [files, activeTab.selectedIds]
  );

  // Hydrate authoritative server metadata when inspecting a synthetic NFS node (e.g., ancestor
  // folder created by symlink navigation) that does not yet have a real posixMode.
  useEffect(() => {
    if (!isDesktopHost || !inspectorOpen || selectedNodes.length !== 1) return;
    const node = selectedNodes[0];
    if (node.posixMode !== undefined || !realNfsVolumeIds.has(node.volumeId)) {
      return;
    }

    let cancelled = false;
    void hostBridge.storage
      .getNode({
        volumeId: node.volumeId,
        path: node.path ?? STORAGE_ROOT_PATH,
      })
      .then((authoritativeNode) => {
        if (cancelled) return;
        setFiles((prev) =>
          prev.map((f) =>
            f.id === node.id
              ? {
                  ...authoritativeNode,
                  starred: f.starred,
                }
              : f
          )
        );
      })
      .catch(() => {
        // Leave posixMode undefined so Inspector keeps permission editing disabled on failure.
      });

    return () => {
      cancelled = true;
    };
  }, [isDesktopHost, inspectorOpen, selectedNodes, realNfsVolumeIds]);

  const trashCount = useMemo(
    () =>
      files.filter((f) => f.trashed).length +
      (recycleBinInfo?.supported ? recycleBinInfo.itemCount : 0),
    [files, recycleBinInfo]
  );

  // Trigger simulated smooth cross-storage transfer progress
  const enqueueTransfer = useCallback(
    (
      title: string,
      sourceVol: StorageVolume | undefined,
      targetVol: StorageVolume | undefined,
      totalBytes: number
    ) => {
      const id = `tx-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`;
      const bytes = Math.max(totalBytes, 240_000);
      const isTargetNfs = targetVol?.category === 'nfs';
      const isTargetCloud = targetVol?.category === 'cloud';

      const protocolHint = isTargetNfs
        ? 'NfsSharp 流式写入 (WRITE + COMMIT)'
        : isTargetCloud
          ? `${targetVol?.cloudConfig?.provider ?? '云盘'} 分片上传`
          : '本地 NTFS 零拷贝写入';

      const speedLabel = isTargetNfs
        ? '418 MB/s'
        : isTargetCloud
          ? '86 MB/s'
          : '1.2 GB/s';

      const newTask: TransferTask = {
        id,
        title,
        sourceLabel: sourceVol?.name ?? '本地磁盘',
        targetLabel: targetVol?.name ?? '目标目录',
        totalBytes: bytes,
        transferredBytes: Math.round(bytes * 0.25),
        speedLabel,
        status: 'running',
        protocolHint,
      };

      setTransfers((prev) => [newTask, ...prev]);
      setTransferPopoverOpen(true);

      setTimeout(() => {
        setTransfers((prev) =>
          prev.map((t) =>
            t.id === id ? { ...t, transferredBytes: Math.round(bytes * 0.72) } : t
          )
        );
      }, 360);

      setTimeout(() => {
        setTransfers((prev) =>
          prev.map((t) =>
            t.id === id
              ? { ...t, transferredBytes: bytes, status: 'completed' }
              : t
          )
        );
      }, 820);
    },
    []
  );

  const isRealLocalVolume = useCallback(
    (volumeId?: string | null) => Boolean(volumeId && realLocalVolumeIds.has(volumeId)),
    [realLocalVolumeIds]
  );

  const isRealNfsVolume = useCallback(
    (volumeId?: string | null) => Boolean(volumeId && realNfsVolumeIds.has(volumeId)),
    [realNfsVolumeIds]
  );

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

  const refreshActiveLocalIfMatching = useCallback(
    async (folderIds: Array<string | null | undefined>) => {
      const target = activeLocalTargetRef.current;
      if (!target) return;
      if (folderIds.length === 0 || folderIds.includes(target.folderId)) {
        await refreshLocalDirectory(target.address, target.folderId, { silentError: true });
      }
    },
    [refreshLocalDirectory]
  );

  const evictLocalNodesFromState = useCallback((deletedIds: string[]) => {
    if (deletedIds.length === 0) return;
    const deletedSet = new Set(deletedIds);
    const prefixes = deletedIds.map((id) => `${id}/`);
    const isDeletedOrDescendant = (candidateId: string): boolean =>
      deletedSet.has(candidateId) || prefixes.some((prefix) => candidateId.startsWith(prefix));

    setFiles((prev) => prev.filter((node) => !isDeletedOrDescendant(node.id)));
    setTabs((prev) =>
      prev.map((tab) => {
        if (tab.selectedIds.length === 0) return tab;
        const remaining = tab.selectedIds.filter((id) => !isDeletedOrDescendant(id));
        return remaining.length === tab.selectedIds.length
          ? tab
          : { ...tab, selectedIds: remaining };
      })
    );
    setClipboard((prev) => {
      if (!prev) return prev;
      const remaining = prev.itemIds.filter((id) => !isDeletedOrDescendant(id));
      return remaining.length === 0 ? null : { ...prev, itemIds: remaining };
    });
  }, []);

  const reconcileMovedLocalSubtree = useCallback(
    (
      oldId: string,
      oldPath: string,
      movedNode: FileNode,
      options?: { selectInActiveTabId?: string }
    ) => {
      const newId = movedNode.id;
      const newPath = movedNode.path ?? parseStorageNodeId(newId)?.path ?? oldPath;
      const oldIdPrefix = `${oldId}/`;
      const newIdPrefix = `${newId}/`;
      const oldPathPrefix = oldPath === '/' ? '/' : `${oldPath}/`;

      const remapId = (candidateId: string): string => {
        if (candidateId === oldId) return newId;
        if (candidateId.startsWith(oldIdPrefix)) {
          return `${newId}${candidateId.slice(oldId.length)}`;
        }
        return candidateId;
      };

      const remapLocation = (loc: SpecialLocation): SpecialLocation =>
        loc.type === 'folder' ? { type: 'folder', folderId: remapId(loc.folderId) } : loc;

      setFiles((prev) => {
        const withoutOverwrittenDest = prev.filter(
          (f) =>
            f.id === oldId ||
            f.id.startsWith(oldIdPrefix) ||
            (f.id !== newId && !f.id.startsWith(newIdPrefix))
        );

        let replacedRoot = false;
        const remapped = withoutOverwrittenDest.map((f) => {
          if (f.id === oldId) {
            replacedRoot = true;
            return { ...movedNode, starred: f.starred };
          }
          if (f.id.startsWith(oldIdPrefix)) {
            const nextId = remapId(f.id);
            const nextParentId = f.parentId ? remapId(f.parentId) : f.parentId;
            const nextPath =
              f.path && f.path.startsWith(oldPathPrefix)
                ? `${newPath}${f.path.slice(oldPath.length)}`
                : f.path;
            const nextParentPath =
              f.parentPath === oldPath
                ? newPath
                : f.parentPath && f.parentPath.startsWith(oldPathPrefix)
                  ? `${newPath}${f.parentPath.slice(oldPath.length)}`
                  : f.parentPath;
            return {
              ...f,
              id: nextId,
              parentId: nextParentId,
              path: nextPath,
              parentPath: nextParentPath,
            };
          }
          return f;
        });

        return replacedRoot ? remapped : [...remapped, movedNode];
      });

      setTabs((prev) =>
        prev.map((tab) => ({
          ...tab,
          location: remapLocation(tab.location),
          history: tab.history.map(remapLocation),
          selectedIds:
            options?.selectInActiveTabId && tab.id === options.selectInActiveTabId
              ? [newId]
              : tab.selectedIds.map(remapId),
        }))
      );

      setClipboard((prev) =>
        prev
          ? {
              ...prev,
              itemIds: prev.itemIds.map(remapId),
            }
          : prev
      );
    },
    []
  );

  const reconcileCopiedLocalOverwrite = useCallback(
    (copiedNode: FileNode) => {
      const destId = copiedNode.id;
      const destPrefix = `${destId}/`;
      const isRegularCopiedDir =
        copiedNode.kind === 'folder' && !copiedNode.isSymlink && !copiedNode.isJunction;
      const currentDest = files.find((f) => f.id === destId);
      const wasLinkDest = Boolean(currentDest?.isSymlink || currentDest?.isJunction);
      const evictDescendants = !isRegularCopiedDir || wasLinkDest;

      const cachedDescendants = evictDescendants
        ? []
        : files.filter((f) => f.id.startsWith(destPrefix));

      setFiles((prev) => {
        const previousDest = prev.find((f) => f.id === destId);
        const shouldEvict =
          !isRegularCopiedDir || Boolean(previousDest?.isSymlink || previousDest?.isJunction);
        const filtered = prev.filter(
          (f) => f.id !== destId && (!shouldEvict || !f.id.startsWith(destPrefix))
        );
        const updatedNode =
          previousDest?.starred !== undefined && copiedNode.starred === undefined
            ? { ...copiedNode, starred: previousDest.starred }
            : copiedNode;
        return [...filtered, updatedNode];
      });

      if (evictDescendants) {
        setTabs((prev) =>
          prev.map((tab) => {
            if (tab.selectedIds.length === 0) return tab;
            const remaining = tab.selectedIds.filter((id) => !id.startsWith(destPrefix));
            return remaining.length === tab.selectedIds.length
              ? tab
              : { ...tab, selectedIds: remaining };
          })
        );

        setClipboard((prev) => {
          if (!prev) return prev;
          const remaining = prev.itemIds.filter((id) => !id.startsWith(destPrefix));
          return remaining.length === 0 ? null : { ...prev, itemIds: remaining };
        });
        return;
      }

      if (cachedDescendants.length === 0) {
        return;
      }

      // Reconcile previously browsed folders inside the merged destination tree so any
      // nested directory replaced by a symlink/file has its stale descendants evicted while
      // surviving files keep their starred metadata.
      const cachedParentIds = Array.from(
        new Set(
          cachedDescendants
            .map((node) => node.parentId)
            .filter((parentId): parentId is string =>
              Boolean(parentId && (parentId === destId || parentId.startsWith(destPrefix)))
            )
        )
      ).sort((a, b) => a.length - b.length);

      const previousByIdSnapshot = new Map(files.map((node) => [node.id, node]));

      void (async () => {
        const invalidatedSubtreePrefixes: string[] = [];
        const isUnderInvalidated = (candidateId: string): boolean =>
          invalidatedSubtreePrefixes.some(
            (prefix) => candidateId === prefix.slice(0, -1) || candidateId.startsWith(prefix)
          );

        for (const parentId of cachedParentIds) {
          if (isUnderInvalidated(parentId)) {
            continue;
          }

          const parentAddr = parseStorageNodeId(parentId);
          if (!parentAddr) continue;

          try {
            const listing = await hostBridge.storage.listDirectory(parentAddr);
            const nextEntryIds = new Set(listing.entries.map((entry) => entry.id));
            const replacedLinkSubtreeIds: string[] = [];

            for (const entry of listing.entries) {
              const prevEntry = previousByIdSnapshot.get(entry.id);
              const becameLink = Boolean(entry.isSymlink || entry.isJunction);
              const wasLink = Boolean(prevEntry?.isSymlink || prevEntry?.isJunction);
              if (becameLink && !wasLink) {
                replacedLinkSubtreeIds.push(entry.id);
                invalidatedSubtreePrefixes.push(`${entry.id}/`);
              }
            }

            const removedDirectChildIds = cachedDescendants
              .filter((node) => node.parentId === parentId && !nextEntryIds.has(node.id))
              .map((node) => node.id);

            for (const removedId of removedDirectChildIds) {
              invalidatedSubtreePrefixes.push(`${removedId}/`);
            }

            const removedSet = new Set(removedDirectChildIds);
            const evictedPrefixes = [
              ...removedDirectChildIds.map((id) => `${id}/`),
              ...replacedLinkSubtreeIds.map((id) => `${id}/`),
            ];
            const isEvictedDescendant = (candidateId: string): boolean =>
              removedSet.has(candidateId) ||
              evictedPrefixes.some((prefix) => candidateId.startsWith(prefix));

            setFiles((prev) => {
              const prevMap = new Map(prev.map((n) => [n.id, n]));
              const kept = prev.filter(
                (n) => n.parentId !== parentId && !isEvictedDescendant(n.id)
              );
              const merged = new Map(kept.map((n) => [n.id, n]));
              for (const entry of listing.entries) {
                const prevEntry = prevMap.get(entry.id);
                merged.set(
                  entry.id,
                  prevEntry?.starred !== undefined && entry.starred === undefined
                    ? { ...entry, starred: prevEntry.starred }
                    : entry
                );
              }
              return Array.from(merged.values());
            });

            if (removedDirectChildIds.length > 0 || replacedLinkSubtreeIds.length > 0) {
              setTabs((prev) =>
                prev.map((tab) => {
                  if (tab.selectedIds.length === 0) return tab;
                  const remaining = tab.selectedIds.filter((id) => !isEvictedDescendant(id));
                  return remaining.length === tab.selectedIds.length
                    ? tab
                    : { ...tab, selectedIds: remaining };
                })
              );
              setClipboard((prev) => {
                if (!prev) return prev;
                const remaining = prev.itemIds.filter((id) => !isEvictedDescendant(id));
                return remaining.length === 0 ? null : { ...prev, itemIds: remaining };
              });
            }
          } catch {
            invalidatedSubtreePrefixes.push(`${parentId}/`);
            evictLocalNodesFromState([parentId]);
          }
        }
      })();
    },
    [files, evictLocalNodesFromState]
  );

  // File Operations
  const handleNewFolder = useCallback(() => {
    if (activeTab.location.type !== 'folder') {
      showToast('请先进入具体磁盘或共享目录后再新建文件夹');
      return;
    }
    const parentId = activeTab.location.folderId;
    const parentNode = files.find((f) => f.id === parentId);
    if (!parentNode) return;
    const vol = volumes.find((v) => v.id === parentNode.volumeId);
    if (vol?.readOnly || vol?.nfsConfig?.readOnly) {
      showToast('当前卷为只读挂载，无法创建文件夹');
      return;
    }

    const existingNames = new Set(
      files.filter((f) => f.parentId === parentId && !f.trashed).map((f) => f.name)
    );
    let baseName = '未命名文件夹';
    let idx = 2;
    while (existingNames.has(baseName)) {
      baseName = `未命名文件夹 ${idx++}`;
    }

    if (isRealLocalVolume(parentNode.volumeId) || isRealNfsVolume(parentNode.volumeId)) {
      const isNfs = isRealNfsVolume(parentNode.volumeId);
      const parentAddr = parseStorageNodeId(parentId, isNfs);
      if (!parentAddr) return;

      void (async () => {
        let candidateName = baseName;
        let attemptIdx = idx;
        for (let attempt = 0; attempt < 20; attempt++) {
          const targetAddress: StorageAddress = {
            volumeId: parentAddr.volumeId,
            path: isNfs
              ? combinePosixStoragePath(parentAddr.path, candidateName)
              : combineStoragePath(parentAddr.path, candidateName),
          };
          try {
            const created = await hostBridge.storage.createDirectory(targetAddress);
            setFiles((prev) => {
              const filtered = prev.filter((n) => n.id !== created.id);
              return [...filtered, created];
            });
            handleSelectIds([created.id]);
            setRenamingId(created.id);
            void refreshActiveLocalIfMatching([parentId]);
            return;
          } catch (err: unknown) {
            if (err instanceof BridgeRpcError && err.storageError?.errorCode === 'ALREADY_EXISTS') {
              candidateName = `未命名文件夹 ${attemptIdx++}`;
              continue;
            }
            const message = err instanceof Error ? err.message : '新建文件夹失败';
            showToast(message);
            return;
          }
        }
        showToast('新建文件夹失败：未能找到可用的文件夹名称');
      })();
      return;
    }

    const now = new Date().toISOString();
    const newId = `folder-${Date.now()}`;
    const newFolder: FileNode = {
      id: newId,
      parentId,
      volumeId: parentNode.volumeId,
      name: baseName,
      kind: 'folder',
      kindLabel: vol?.category === 'nfs' ? 'NFS 目录' : vol?.category === 'cloud' ? '云端文件夹' : '文件夹',
      sizeBytes: 0,
      modifiedAt: now,
      createdAt: now,
      posixMode: vol?.category === 'nfs' ? 0o755 : undefined,
      uid: vol?.nfsConfig?.uid,
      gid: vol?.nfsConfig?.gid,
      inode: vol?.category === 'nfs' ? Math.floor(2100000 + Math.random() * 50000) : undefined,
      cloudStatus: vol?.category === 'cloud' ? '已同步' : undefined,
    };

    setFiles((prev) => [...prev, newFolder]);
    handleSelectIds([newId]);
    setRenamingId(newId);
  }, [
    activeTab.location,
    files,
    volumes,
    isRealLocalVolume,
    isRealNfsVolume,
    handleSelectIds,
    refreshActiveLocalIfMatching,
    showToast,
  ]);

  const handleStartRename = useCallback(
    (id: string) => {
      const target = files.find((f) => f.id === id);
      if (!target) return;
      const vol = volumes.find((v) => v.id === target.volumeId);
      if (vol?.readOnly || vol?.nfsConfig?.readOnly) {
        showToast('当前卷为只读挂载，无法重命名');
        return;
      }
      setRenamingId(id);
    },
    [files, volumes, showToast]
  );

  const handleCommitRename = useCallback(
    (id: string, newName: string) => {
      const target = files.find((f) => f.id === id);
      const trimmed = newName.trim();
      setRenamingId(null);

      if (!target || !trimmed || trimmed === target.name) {
        return;
      }

      const isNfs = isRealNfsVolume(target.volumeId);
      if (
        trimmed === '.' ||
        trimmed === '..' ||
        trimmed.includes('/') ||
        (!isNfs && trimmed.includes('\\')) ||
        trimmed.includes('\0')
      ) {
        showToast(
          isNfs
            ? '名称不能包含路径分隔符（/）或为保留路径（. / ..）'
            : '名称不能包含路径分隔符（/、\\）或为保留路径（. / ..）'
        );
        return;
      }

      if (isRealLocalVolume(target.volumeId) || isNfs) {
        const sourceAddr = parseStorageNodeId(target.id, isNfs);
        if (!sourceAddr) return;
        const parentPath = getParentStoragePath(sourceAddr.path, isNfs);
        if (parentPath === null) {
          showToast('无法重命名磁盘根目录');
          return;
        }
        const destAddr: StorageAddress = {
          volumeId: sourceAddr.volumeId,
          path: isNfs
            ? combinePosixStoragePath(parentPath, trimmed)
            : combineStoragePath(parentPath, trimmed),
        };

        void (async () => {
          try {
            const renamed = await hostBridge.storage.move(sourceAddr, destAddr, 'fail');
            reconcileMovedLocalSubtree(target.id, sourceAddr.path, renamed, {
              selectInActiveTabId: activeTab.id,
            });
            await refreshActiveLocalIfMatching([target.parentId]);
          } catch (err: unknown) {
            const message = err instanceof Error ? err.message : '重命名失败';
            showToast(message);
          }
        })();
        return;
      }

      setFiles((prev) =>
        prev.map((f) =>
          f.id === id
            ? { ...f, name: trimmed, modifiedAt: new Date().toISOString() }
            : f
        )
      );
    },
    [
      activeTab.id,
      files,
      isRealLocalVolume,
      isRealNfsVolume,
      reconcileMovedLocalSubtree,
      refreshActiveLocalIfMatching,
      showToast,
    ]
  );

  const handleCopy = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.length === 0) return;
    const first = selected[0];
    setClipboard({
      mode: 'copy',
      itemIds: selected.map((f) => f.id),
      sourceVolumeId: first.volumeId,
    });
    showToast(`已拷贝 ${selected.length} 个项目`);
  }, [activeTab.selectedIds, files, showToast]);

  const handleCut = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.length === 0) return;
    const first = selected[0];
    const vol = volumes.find((v) => v.id === first.volumeId);
    if (vol?.readOnly || vol?.nfsConfig?.readOnly) {
      showToast('当前卷为只读挂载，无法剪切');
      return;
    }
    setClipboard({
      mode: 'cut',
      itemIds: selected.map((f) => f.id),
      sourceVolumeId: first.volumeId,
    });
    showToast(`已剪切 ${selected.length} 个项目`);
  }, [activeTab.selectedIds, files, volumes, showToast]);

  const performTransferToFolder = useCallback(
    (itemIds: string[], targetFolderId: string, mode: 'copy' | 'cut') => {
      const targetFolder = files.find((f) => f.id === targetFolderId);
      if (!targetFolder) return;
      const targetVol = volumes.find((v) => v.id === targetFolder.volumeId);
      if (targetVol?.readOnly || targetVol?.nfsConfig?.readOnly) {
        showToast('目标卷为只读挂载，操作已取消');
        return;
      }

      const isDescendantOrSelf = (candidateFolderId: string, ancestorId: string): boolean => {
        let cursor = files.find((f) => f.id === candidateFolderId);
        while (cursor) {
          if (cursor.id === ancestorId) return true;
          cursor = cursor.parentId
            ? files.find((f) => f.id === cursor!.parentId)
            : undefined;
        }
        return false;
      };

      const sourceNodes = files.filter(
        (f) =>
          itemIds.includes(f.id) &&
          f.id !== targetFolderId &&
          !isDescendantOrSelf(targetFolderId, f.id) &&
          !(mode === 'cut' && f.parentId === targetFolderId)
      );
      if (sourceNodes.length === 0) return;

      const targetIsRealNfs = isRealNfsVolume(targetFolder.volumeId);
      const anySourceIsRealNfs = sourceNodes.some((n) => isRealNfsVolume(n.volumeId));
      const targetIsRealLocal = isRealLocalVolume(targetFolder.volumeId);
      const anySourceIsRealLocal = sourceNodes.some((n) => isRealLocalVolume(n.volumeId));

      if (targetIsRealNfs || anySourceIsRealNfs || targetIsRealLocal || anySourceIsRealLocal) {
        const allSameRealLocalVolume =
          targetIsRealLocal &&
          sourceNodes.every((n) => n.volumeId === targetFolder.volumeId);
        const allSameRealNfsVolume =
          targetIsRealNfs &&
          sourceNodes.every((n) => n.volumeId === targetFolder.volumeId);

        if (targetIsRealNfs || anySourceIsRealNfs) {
          if (!allSameRealNfsVolume || mode !== 'cut') {
            showToast('NFS 复制与跨卷传输将在后续 M4 异步传输引擎 (#12) 中接入，当前支持同卷移动与重命名');
            return;
          }
        } else if (!allSameRealLocalVolume) {
          showToast('跨卷传输将在后续版本（M4 异步传输引擎）接入，当前支持同卷移动与复制');
          return;
        }

        const isNfsTransfer = targetIsRealNfs;
        const targetAddr = parseStorageNodeId(targetFolderId, isNfsTransfer);
        if (!targetAddr) return;

        void (async () => {
          let applyAllResolution: Exclude<ConflictResolution, 'fail'> | null = null;
          let succeededCount = 0;
          let skippedCount = 0;
          const touchedParentIds = new Set<string>([targetFolderId]);
          const movedIds: string[] = [];
          const movedClipboardIds = new Set<string>();

          for (let i = 0; i < sourceNodes.length; i++) {
            const src = sourceNodes[i];
            const sourceAddr = parseStorageNodeId(src.id, isNfsTransfer);
            if (!sourceAddr) continue;
            if (src.parentId) touchedParentIds.add(src.parentId);

            const destAddr: StorageAddress = {
              volumeId: targetAddr.volumeId,
              path: isNfsTransfer
                ? combinePosixStoragePath(targetAddr.path, src.name)
                : combineStoragePath(targetAddr.path, src.name),
            };
            const isSameFolderDuplicate =
              mode === 'copy' && src.parentId === targetFolderId;

            const executeOp = (resolution: ConflictResolution) =>
              mode === 'cut'
                ? hostBridge.storage.move(sourceAddr, destAddr, resolution)
                : hostBridge.storage.copy(sourceAddr, destAddr, resolution);

            const initialResolution: ConflictResolution = isSameFolderDuplicate
              ? 'keepBoth'
              : applyAllResolution && applyAllResolution !== 'skip'
                ? applyAllResolution
                : 'fail';

            try {
              const result = await executeOp(initialResolution);
              if (mode === 'cut') {
                reconcileMovedLocalSubtree(src.id, sourceAddr.path, result);
                movedClipboardIds.add(src.id);
                movedClipboardIds.add(result.id);
              } else if (initialResolution === 'overwrite') {
                reconcileCopiedLocalOverwrite(result);
              }
              succeededCount += 1;
              movedIds.push(result.id);
            } catch (err: unknown) {
              if (
                err instanceof BridgeRpcError &&
                err.storageError?.errorCode === 'ALREADY_EXISTS'
              ) {
                if (applyAllResolution === 'skip') {
                  skippedCount += 1;
                  continue;
                }

                const choice = await askConflictResolution(
                  mode,
                  src.name,
                  targetFolder.name,
                  sourceNodes.length - i - 1
                );
                if (!choice) {
                  showToast('已取消剩余操作');
                  break;
                }
                if (choice.applyToAll) {
                  applyAllResolution = choice.resolution;
                }
                if (choice.resolution === 'skip') {
                  skippedCount += 1;
                  continue;
                }
                try {
                  const retried = await executeOp(choice.resolution);
                  if (mode === 'cut') {
                    reconcileMovedLocalSubtree(src.id, sourceAddr.path, retried);
                    movedClipboardIds.add(src.id);
                    movedClipboardIds.add(retried.id);
                  } else if (choice.resolution === 'overwrite') {
                    reconcileCopiedLocalOverwrite(retried);
                  }
                  succeededCount += 1;
                  movedIds.push(retried.id);
                } catch (retryErr: unknown) {
                  const message = retryErr instanceof Error ? retryErr.message : '操作失败';
                  showToast(message);
                }
              } else {
                const message = err instanceof Error ? err.message : '文件操作失败';
                showToast(message);
              }
            }
          }

          await refreshActiveLocalIfMatching(Array.from(touchedParentIds));
          if (mode === 'cut' && succeededCount > 0) {
            handleSelectIds(
              activeTab.location.type === 'folder' && activeTab.location.folderId === targetFolderId
                ? movedIds
                : []
            );
            setClipboard((prev) => {
              if (!prev || prev.mode !== 'cut') return prev;
              const remaining = prev.itemIds.filter((id) => !movedClipboardIds.has(id));
              return remaining.length === 0 ? null : { ...prev, itemIds: remaining };
            });
          } else if (mode === 'copy' && succeededCount > 0) {
            if (
              activeTab.location.type === 'folder' &&
              activeTab.location.folderId === targetFolderId
            ) {
              handleSelectIds(movedIds);
            }
          }

          if (succeededCount > 0) {
            const verb = mode === 'cut' ? '移动' : '复制';
            const skipNote = skippedCount > 0 ? `，已跳过 ${skippedCount} 项` : '';
            showToast(`已${verb} ${succeededCount} 个项目到「${targetFolder.name}」${skipNote}`);
          } else if (skippedCount > 0) {
            showToast(`已跳过 ${skippedCount} 个同名项目`);
          }
        })();
        return;
      }

      const validIds = new Set(sourceNodes.map((n) => n.id));
      const sourceVol = volumes.find((v) => v.id === sourceNodes[0].volumeId);
      const totalBytes = sourceNodes.reduce((sum, n) => sum + n.sizeBytes, 0);
      const crossVolume = sourceVol?.id !== targetVol?.id;

      if (mode === 'cut' && !crossVolume) {
        setFiles((prev) =>
          prev.map((f) =>
            validIds.has(f.id)
              ? { ...f, parentId: targetFolderId, modifiedAt: new Date().toISOString() }
              : f
          )
        );
        handleSelectIds([]);
        showToast(`已移动 ${sourceNodes.length} 个项目到「${targetFolder.name}」`);
      } else {
        const now = new Date().toISOString();
        const clones: FileNode[] = sourceNodes.map((src, idx) => ({
          ...src,
          id: `copy-${Date.now()}-${idx}`,
          parentId: targetFolderId,
          volumeId: targetFolder.volumeId,
          name:
            src.parentId === targetFolderId
              ? `${src.name.replace(/(\.[^.]+)?$/, '')} 副本${src.extension ? '.' + src.extension : ''}`
              : src.name,
          modifiedAt: now,
          posixMode:
            targetVol?.category === 'nfs'
              ? src.posixMode ?? (src.kind === 'folder' ? 0o755 : 0o644)
              : undefined,
          uid: targetVol?.nfsConfig?.uid,
          gid: targetVol?.nfsConfig?.gid,
          cloudStatus: targetVol?.category === 'cloud' ? '已同步' : undefined,
        }));

        setFiles((prev) => {
          const base =
            mode === 'cut'
              ? prev.filter((f) => !validIds.has(f.id))
              : prev;
          return [...base, ...clones];
        });

        enqueueTransfer(
          sourceNodes.length === 1
            ? sourceNodes[0].name
            : `${sourceNodes[0].name} 等 ${sourceNodes.length} 项`,
          sourceVol,
          targetVol,
          totalBytes
        );
      }

      if (mode === 'cut') setClipboard(null);
    },
    [
      activeTab.location,
      files,
      volumes,
      isRealLocalVolume,
      isRealNfsVolume,
      askConflictResolution,
      reconcileMovedLocalSubtree,
      reconcileCopiedLocalOverwrite,
      refreshActiveLocalIfMatching,
      enqueueTransfer,
      showToast,
      handleSelectIds,
    ]
  );

  const handlePaste = useCallback(() => {
    if (!clipboard || activeTab.location.type !== 'folder') return;
    performTransferToFolder(clipboard.itemIds, activeTab.location.folderId, clipboard.mode);
  }, [clipboard, activeTab.location, performTransferToFolder]);

  const executePermanentDelete = useCallback(
    async (targets: FileNode[]) => {
      const realTargets = targets.filter(
        (f) => isRealLocalVolume(f.volumeId) || isRealNfsVolume(f.volumeId)
      );
      const mockTargets = targets.filter(
        (f) => !isRealLocalVolume(f.volumeId) && !isRealNfsVolume(f.volumeId)
      );

      let deletedCount = 0;
      const deletedRealIds: string[] = [];
      const touchedParentIds = new Set<string>();

      for (const node of realTargets) {
        const addr = parseStorageNodeId(node.id, isRealNfsVolume(node.volumeId));
        if (!addr) continue;
        if (node.parentId) touchedParentIds.add(node.parentId);
        try {
          await hostBridge.storage.delete(addr, { recursive: true, useRecycleBin: false });
          deletedRealIds.push(node.id);
          deletedCount += 1;
        } catch (err: unknown) {
          const message = err instanceof Error ? err.message : `永久删除「${node.name}」失败`;
          showToast(message);
        }
      }

      if (deletedRealIds.length > 0) {
        evictLocalNodesFromState(deletedRealIds);
      }

      if (mockTargets.length > 0) {
        const mockIds = new Set(mockTargets.map((f) => f.id));
        setFiles((prev) => prev.filter((f) => !mockIds.has(f.id)));
        deletedCount += mockTargets.length;
      }

      if (realTargets.length > 0) {
        await refreshActiveLocalIfMatching(Array.from(touchedParentIds));
      }

      if (deletedCount > 0) {
        handleSelectIds([]);
        showToast(`已永久删除 ${deletedCount} 个项目`);
      }
    },
    [
      isRealLocalVolume,
      isRealNfsVolume,
      evictLocalNodesFromState,
      refreshActiveLocalIfMatching,
      handleSelectIds,
      showToast,
    ]
  );

  const handlePermanentDeleteSelected = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.length === 0) return;

    const readOnlyNode = selected.find((f) => {
      const vol = volumes.find((v) => v.id === f.volumeId);
      return Boolean(vol?.readOnly || vol?.nfsConfig?.readOnly);
    });
    if (readOnlyNode) {
      showToast('当前卷为只读挂载，无法删除');
      return;
    }

    const includesNfs = selected.some((f) => isRealNfsVolume(f.volumeId));
    const names = selected.map((f) => f.name);
    const title =
      selected.length === 1
        ? `永久删除「${selected[0].name}」？`
        : `永久删除所选的 ${selected.length} 个项目？`;

    setConfirmDialog({
      title,
      description: includesNfs
        ? 'NFS 远程存储不支持回收站，删除将递归清除所选文件与目录且无法撤销，请确认是否继续。'
        : '永久删除将跳过回收站且无法撤销，请确认是否继续。',
      details: names,
      confirmLabel: '永久删除',
      destructive: true,
      onConfirm: async () => {
        await executePermanentDelete(selected);
      },
    });
  }, [activeTab.selectedIds, files, volumes, isRealNfsVolume, showToast, executePermanentDelete]);

  const handleDeleteSelected = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.length === 0) return;

    if (activeTab.location.type === 'trash') {
      handlePermanentDeleteSelected();
      return;
    }

    const readOnlyNode = selected.find((f) => {
      const vol = volumes.find((v) => v.id === f.volumeId);
      return Boolean(vol?.readOnly || vol?.nfsConfig?.readOnly);
    });
    if (readOnlyNode) {
      showToast('当前卷为只读挂载，无法删除');
      return;
    }

    if (selected.some((f) => isRealNfsVolume(f.volumeId))) {
      // NFS volumes do not support Windows Recycle Bin; always confirm before recursive permanent delete.
      handlePermanentDeleteSelected();
      return;
    }

    const localTargets = selected.filter((f) => isRealLocalVolume(f.volumeId));
    const mockTargets = selected.filter((f) => !isRealLocalVolume(f.volumeId));

    if (localTargets.length > 0) {
      const targetVol = volumes.find((v) => v.id === localTargets[0].volumeId);
      if (targetVol?.capabilities && !targetVol.capabilities.supportsRecycleBin) {
        // On non-Windows hosts where Recycle Bin is unavailable, ask before permanent deletion.
        handlePermanentDeleteSelected();
        return;
      }

      void (async () => {
        let recycledCount = 0;
        const recycledLocalIds: string[] = [];
        const touchedParentIds = new Set<string>();

        for (const node of localTargets) {
          const addr = parseStorageNodeId(node.id);
          if (!addr) continue;
          if (node.parentId) touchedParentIds.add(node.parentId);
          try {
            await hostBridge.storage.delete(addr, { recursive: true, useRecycleBin: true });
            recycledLocalIds.push(node.id);
            recycledCount += 1;
          } catch (err: unknown) {
            const message = err instanceof Error ? err.message : `移至回收站失败：${node.name}`;
            showToast(message);
          }
        }

        if (recycledLocalIds.length > 0) {
          evictLocalNodesFromState(recycledLocalIds);
        }

        if (mockTargets.length > 0) {
          const mockIds = new Set(mockTargets.map((f) => f.id));
          setFiles((prev) =>
            prev.map((f) =>
              mockIds.has(f.id)
                ? { ...f, trashed: true, originalParentId: f.parentId }
                : f
            )
          );
        }

        await refreshActiveLocalIfMatching(Array.from(touchedParentIds));
        void refreshRecycleBinInfo();

        if (recycledCount > 0) {
          handleSelectIds([]);
          showToast(`已将 ${recycledCount} 个项目移至系统回收站`);
        }
      })();
      return;
    }

    setFiles((prev) =>
      prev.map((f) =>
        activeTab.selectedIds.includes(f.id)
          ? { ...f, trashed: true, originalParentId: f.parentId }
          : f
      )
    );
    handleSelectIds([]);
    showToast(`已将 ${activeTab.selectedIds.length} 个项目移到废纸篓`);
  }, [
    activeTab.selectedIds,
    activeTab.location.type,
    files,
    volumes,
    isRealLocalVolume,
    isRealNfsVolume,
    evictLocalNodesFromState,
    handlePermanentDeleteSelected,
    refreshActiveLocalIfMatching,
    refreshRecycleBinInfo,
    handleSelectIds,
    showToast,
  ]);

  const handleRestoreFromTrash = useCallback(
    (ids: string[]) => {
      setFiles((prev) =>
        prev.map((f) =>
          ids.includes(f.id)
            ? { ...f, trashed: false, parentId: f.originalParentId ?? f.parentId }
            : f
        )
      );
      handleSelectIds([]);
      showToast(`已还原 ${ids.length} 个项目`);
    },
    [handleSelectIds, showToast]
  );

  const handleEmptyTrash = useCallback(() => {
    const trashedCount = files.filter((f) => f.trashed).length;
    if (trashedCount === 0) return;
    setConfirmDialog({
      title: `清倒废纸篓中的 ${trashedCount} 个项目？`,
      description: '清倒后这些项目将被永久删除且无法恢复。',
      confirmLabel: '清倒废纸篓',
      destructive: true,
      onConfirm: () => {
        setFiles((prev) => prev.filter((f) => !f.trashed));
        handleSelectIds([]);
        showToast('已清倒废纸篓');
      },
    });
  }, [files, handleSelectIds, showToast]);

  const handleOpenSystemRecycleBin = useCallback(() => {
    void hostBridge.storage
      .openRecycleBin()
      .catch((err: unknown) => {
        const message = err instanceof Error ? err.message : '无法打开 Windows 系统回收站';
        showToast(message);
      });
  }, [showToast]);

  const handleEmptySystemRecycleBin = useCallback(() => {
    const count = recycleBinInfo?.itemCount ?? 0;
    setConfirmDialog({
      title: '清空 Windows 系统回收站？',
      description:
        count > 0
          ? `即将永久清空 Windows 系统回收站中的 ${count} 个项目，此操作无法撤销。`
          : '即将永久清空 Windows 系统回收站中的所有项目，此操作无法撤销。',
      confirmLabel: '清空系统回收站',
      destructive: true,
      onConfirm: async () => {
        try {
          await hostBridge.storage.emptyRecycleBin();
          await refreshRecycleBinInfo();
          showToast('已清空 Windows 系统回收站');
        } catch (err: unknown) {
          const message = err instanceof Error ? err.message : '清空系统回收站失败';
          showToast(message);
        }
      },
    });
  }, [recycleBinInfo, refreshRecycleBinInfo, showToast]);

  const copyTextToClipboard = useCallback(async (text: string): Promise<boolean> => {
    try {
      if (navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch {
      // Fall through to execCommand fallback.
    }

    try {
      const textarea = document.createElement('textarea');
      textarea.value = text;
      textarea.style.position = 'fixed';
      textarea.style.opacity = '0';
      document.body.appendChild(textarea);
      textarea.select();
      const copied = document.execCommand('copy');
      document.body.removeChild(textarea);
      return copied;
    } catch {
      return false;
    }
  }, []);

  const handleOpenExternal = useCallback(
    async (node: FileNode) => {
      if (!isRealLocalVolume(node.volumeId) || !hostBridge.isDesktopHost) {
        setQuickLookId(node.id);
        return;
      }

      try {
        await hostBridge.storage.openWithDefaultApp({
          volumeId: node.volumeId,
          path: node.path ?? STORAGE_ROOT_PATH,
        });
      } catch (err: unknown) {
        const message = err instanceof Error ? err.message : '无法调用系统默认程序打开此文件';
        showToast(message);
      }
    },
    [isRealLocalVolume, showToast]
  );

  const handleFollowSymlink = useCallback(
    async (node: FileNode) => {
      if (isRealNfsVolume(node.volumeId) && hostBridge.isDesktopHost) {
        try {
          const resolved = await hostBridge.nfs.resolveSymlink({
            volumeId: node.volumeId,
            path: node.path ?? STORAGE_ROOT_PATH,
          });
          const targetVol = volumesRef.current.find((v) => v.id === resolved.volumeId);
          const targetNode = resolved.targetNode;
          const ancestorAddress: StorageAddress = {
            volumeId: resolved.volumeId,
            path:
              targetNode.kind === 'folder'
                ? resolved.targetPath
                : targetNode.parentPath ?? STORAGE_ROOT_PATH,
          };
          const ancestors = buildAncestorFolderNodes(ancestorAddress, targetVol);

          setFiles((prev) => {
            const byId = new Map(prev.map((n) => [n.id, n]));
            for (const ancestor of ancestors) {
              if (!byId.has(ancestor.id)) {
                byId.set(ancestor.id, ancestor);
              }
            }
            const existingTarget = byId.get(targetNode.id);
            byId.set(
              targetNode.id,
              existingTarget?.starred !== undefined && targetNode.starred === undefined
                ? { ...targetNode, starred: existingTarget.starred }
                : targetNode
            );
            return Array.from(byId.values());
          });

          if (targetNode.kind === 'folder') {
            navigateTo({ type: 'folder', folderId: targetNode.id });
            showToast(`已跳转到符号链接目录：${resolved.targetPath}`);
          } else {
            const parentFolderId =
              targetNode.parentId ??
              toStorageNodeId({ volumeId: resolved.volumeId, path: STORAGE_ROOT_PATH });
            const parentLoc: SpecialLocation = { type: 'folder', folderId: parentFolderId };
            setSearchQuery('');
            setSearchOpen(false);
            setRenamingId(null);
            updateActiveTab((tab) => {
              if (locationsEqual(tab.location, parentLoc)) {
                return { ...tab, selectedIds: [targetNode.id] };
              }
              const sliced = tab.history.slice(0, tab.historyIndex + 1);
              return {
                ...tab,
                location: parentLoc,
                history: [...sliced, parentLoc],
                historyIndex: sliced.length,
                selectedIds: [targetNode.id],
              };
            });
            showToast(`已跳转到符号链接目标：${resolved.targetPath}`);
          }
        } catch (err: unknown) {
          const message = err instanceof Error ? err.message : '无法解析符号链接目标';
          showToast(message);
        }
        return;
      }

      if (node.id === 'nfs-media-symlink') {
        navigateTo({ type: 'folder', folderId: 'nfs-media-photos' });
      }
    },
    [isRealNfsVolume, navigateTo, showToast, updateActiveTab]
  );

  const handleOpenNode = useCallback(
    (node: FileNode) => {
      if (node.trashed) {
        setQuickLookId(node.id);
        return;
      }
      if (node.kind === 'folder') {
        navigateTo({ type: 'folder', folderId: node.id });
      } else if (
        node.kind === 'symlink' &&
        ((isRealNfsVolume(node.volumeId) && hostBridge.isDesktopHost) ||
          node.id === 'nfs-media-symlink')
      ) {
        void handleFollowSymlink(node);
      } else if (isRealLocalVolume(node.volumeId) && hostBridge.isDesktopHost) {
        void handleOpenExternal(node);
      } else {
        setQuickLookId(node.id);
      }
    },
    [handleFollowSymlink, handleOpenExternal, isRealLocalVolume, isRealNfsVolume, navigateTo]
  );

  const resolveContextTargetAddress = useCallback(
    (targetNode: FileNode | null): { volumeId: string; path: string; volume?: StorageVolume } | null => {
      if (targetNode) {
        const volume = volumes.find((v) => v.id === targetNode.volumeId);
        return {
          volumeId: targetNode.volumeId,
          path: targetNode.path ?? STORAGE_ROOT_PATH,
          volume,
        };
      }

      if (activeTab.location.type === 'folder') {
        const currentFolderId = activeTab.location.folderId;
        const folderNode = files.find((f) => f.id === currentFolderId);
        if (folderNode) {
          const volume = volumes.find((v) => v.id === folderNode.volumeId);
          return {
            volumeId: folderNode.volumeId,
            path: folderNode.path ?? STORAGE_ROOT_PATH,
            volume,
          };
        }
      }

      return null;
    },
    [activeTab.location, files, volumes]
  );

  const handleRevealInExplorer = useCallback(
    async (targetNode: FileNode | null) => {
      const target = resolveContextTargetAddress(targetNode);
      if (!target || !isRealLocalVolume(target.volumeId) || !hostBridge.isDesktopHost) {
        showToast('仅支持在本地磁盘中打开 Windows 资源管理器');
        return;
      }

      try {
        await hostBridge.storage.revealInExplorer({
          volumeId: target.volumeId,
          path: target.path,
        });
      } catch (err: unknown) {
        const message = err instanceof Error ? err.message : '在资源管理器中显示失败';
        showToast(message);
      }
    },
    [isRealLocalVolume, resolveContextTargetAddress, showToast]
  );

  const handleCopyFullPath = useCallback(
    async (targetNode: FileNode | null) => {
      const target = resolveContextTargetAddress(targetNode);
      if (!target) {
        return;
      }

      let fullPath: string | null = null;
      if (isRealLocalVolume(target.volumeId) && hostBridge.isDesktopHost) {
        try {
          const resolved = await hostBridge.storage.resolveNativePath({
            volumeId: target.volumeId,
            path: target.path,
          });
          fullPath = resolved.nativePath;
        } catch {
          // Fall back to client-side path formatting below.
        }
      }

      if (!fullPath) {
        const vol = target.volume;
        const normalizedPath = target.path || STORAGE_ROOT_PATH;
        if (vol?.driveLetter) {
          const driveRoot = vol.driveLetter.endsWith('\\') ? vol.driveLetter : `${vol.driveLetter}\\`;
          const relative = normalizedPath === STORAGE_ROOT_PATH
            ? ''
            : normalizedPath.replace(/^\/+/, '').replace(/\//g, '\\');
          fullPath = `${driveRoot}${relative}`;
        } else if (vol?.nfsConfig) {
          const exportRoot = vol.nfsConfig.exportPath.replace(/\/+$/, '');
          fullPath = `${vol.nfsConfig.host}:${exportRoot}${normalizedPath === STORAGE_ROOT_PATH ? '' : normalizedPath}`;
        } else {
          fullPath = `${target.volumeId}:${normalizedPath}`;
        }
      }

      const copied = await copyTextToClipboard(fullPath);
      showToast(copied ? `已复制路径：${fullPath}` : '复制路径失败，请检查剪贴板权限');
    },
    [copyTextToClipboard, isRealLocalVolume, resolveContextTargetAddress, showToast]
  );

  const handleToggleStar = useCallback((nodeId: string) => {
    setFiles((prev) =>
      prev.map((f) => (f.id === nodeId ? { ...f, starred: !f.starred } : f))
    );
  }, []);

  const handleUpdatePosixBit = useCallback(
    async (nodeId: string, bitMask: number) => {
      const targetNode = files.find((f) => f.id === nodeId);
      if (!targetNode) {
        return;
      }

      const targetVol = volumesRef.current.find((v) => v.id === targetNode.volumeId);
      if (targetVol?.readOnly || targetVol?.nfsConfig?.readOnly) {
        showToast('当前 NFS 存储卷以只读模式挂载，无法修改 POSIX 权限');
        return;
      }

      if (isRealNfsVolume(targetNode.volumeId) && hostBridge.isDesktopHost) {
        if (posixUpdatingNodeId === nodeId) {
          return;
        }

        if (targetNode.posixMode === undefined) {
          setPosixUpdatingNodeId(nodeId);
          try {
            const authoritativeNode = await hostBridge.storage.getNode({
              volumeId: targetNode.volumeId,
              path: targetNode.path ?? STORAGE_ROOT_PATH,
            });
            setFiles((prev) =>
              prev.map((f) =>
                f.id === nodeId
                  ? {
                      ...authoritativeNode,
                      starred: f.starred,
                    }
                  : f
              )
            );
            showToast('已从 NFS 服务端同步真实 POSIX 权限，请确认后再修改');
          } catch (err: unknown) {
            const message = err instanceof Error ? err.message : '无法读取 NFS 服务端真实权限属性';
            showToast(message);
          } finally {
            setPosixUpdatingNodeId((prev) => (prev === nodeId ? null : prev));
          }
          return;
        }

        const nextMode = (targetNode.posixMode ^ bitMask) & 0o7777;
        setPosixUpdatingNodeId(nodeId);
        try {
          const updatedNode = await hostBridge.nfs.setPosixMode({
            volumeId: targetNode.volumeId,
            path: targetNode.path ?? STORAGE_ROOT_PATH,
            posixMode: nextMode,
          });

          setFiles((prev) =>
            prev.map((f) =>
              f.id === nodeId
                ? {
                    ...updatedNode,
                    starred: f.starred,
                  }
                : f
            )
          );

          const appliedOctal =
            '0' + ((updatedNode.posixMode ?? nextMode) & 0o777).toString(8).padStart(3, '0');
          showToast(`已通过 NFS SETATTR 更新权限为 ${appliedOctal}`);
        } catch (err: unknown) {
          const message = err instanceof Error ? err.message : 'NFS POSIX 权限修改失败';
          showToast(message);
        } finally {
          setPosixUpdatingNodeId((prev) => (prev === nodeId ? null : prev));
        }
        return;
      }

      setFiles((prev) =>
        prev.map((f) => {
          if (f.id !== nodeId) return f;
          const current = f.posixMode ?? 0o644;
          return { ...f, posixMode: (current ^ bitMask) & 0o7777 };
        })
      );
      showToast('已通过 NFS SETATTR 更新 POSIX 权限');
    },
    [files, isRealNfsVolume, posixUpdatingNodeId, showToast]
  );

  const handleToggleCloudShare = useCallback(
    (nodeId: string) => {
      setFiles((prev) =>
        prev.map((f) =>
          f.id === nodeId ? { ...f, cloudShareEnabled: !f.cloudShareEnabled } : f
        )
      );
      showToast('已更新云端外链共享状态');
    },
    [showToast]
  );

  const handleToggleMount = useCallback(
    async (volumeId: string) => {
      const target = volumes.find((v) => v.id === volumeId);
      if (!target) return;
      const nextMounted = !target.mounted;

      if (isDesktopHost && target.category === 'nfs' && realNfsVolumeIds.has(volumeId)) {
        if (nextMounted) {
          if (!target.nfsConfig) {
            showToast('缺少 NFS 挂载配置，无法重新挂载');
            return;
          }
          try {
            const cleanName = target.name.replace(' (未挂载)', '');
            const remounted = await hostBridge.nfs.mount({
              volumeId: target.id,
              displayName: cleanName,
              config: target.nfsConfig,
            });
            setVolumes((prev) =>
              prev.map((v) => (v.id === volumeId ? remounted : v))
            );
            setFiles((prev) => {
              const rootNode = buildNfsVolumeRootNode(remounted);
              const byId = new Map(prev.map((n) => [n.id, n]));
              byId.set(rootNode.id, rootNode);
              return Array.from(byId.values());
            });
            showToast(`已通过 NfsSharp 重新挂载 ${cleanName}`);
            navigateTo({ type: 'folder', folderId: remounted.rootFolderId });
          } catch (err: unknown) {
            const message = err instanceof Error ? err.message : '重新挂载 NFS 卷失败';
            showToast(message);
          }
          return;
        }

        try {
          await hostBridge.nfs.unmount(volumeId);
        } catch (err: unknown) {
          const message = err instanceof Error ? err.message : '卸载 NFS 卷失败';
          showToast(message);
          void syncNfsVolumes();
          return;
        }

        const cleanName = target.name.replace(' (未挂载)', '');
        setVolumes((prev) =>
          prev.map((v) =>
            v.id === volumeId
              ? {
                  ...v,
                  mounted: false,
                  name: `${cleanName} (未挂载)`,
                }
              : v
          )
        );
        showToast(`已安全卸载 ${cleanName} 并释放底层连接`);

        const fallbackVol =
          volumes.find((v) => v.category === 'local' && v.mounted && v.id !== volumeId) ??
          volumes.find((v) => v.mounted && v.id !== volumeId);
        const fallback: SpecialLocation = fallbackVol
          ? { type: 'folder', folderId: fallbackVol.rootFolderId }
          : { type: 'recents' };

        setTabs((prev) =>
          prev.map((t) => {
            if (t.location.type === 'folder') {
              const currentFolderId = t.location.folderId;
              const parsed = parseStorageNodeId(currentFolderId);
              const f = files.find((n) => n.id === currentFolderId);
              if (parsed?.volumeId === volumeId || f?.volumeId === volumeId) {
                return {
                  ...t,
                  location: fallback,
                  history: [fallback],
                  historyIndex: 0,
                  selectedIds: [],
                };
              }
            }
            return t;
          })
        );
        return;
      }

      setVolumes((prev) =>
        prev.map((v) =>
          v.id === volumeId
            ? {
                ...v,
                mounted: nextMounted,
                name: v.name.replace(' (未挂载)', '') + (nextMounted ? '' : ' (未挂载)'),
              }
            : v
        )
      );

      if (nextMounted) {
        showToast(`已挂载 ${target.name.replace(' (未挂载)', '')}`);
        navigateTo({ type: 'folder', folderId: target.rootFolderId });
      } else {
        showToast(`已安全推出 ${target.name}`);
        const fallbackVol =
          volumes.find((v) => v.category === 'local' && v.mounted && v.id !== volumeId) ??
          volumes.find((v) => v.mounted && v.id !== volumeId);
        const fallback: SpecialLocation = fallbackVol
          ? { type: 'folder', folderId: fallbackVol.rootFolderId }
          : { type: 'recents' };

        // Redirect tabs that were inside the unmounted volume
        setTabs((prev) =>
          prev.map((t) => {
            if (t.location.type === 'folder') {
              const currentFolderId = t.location.folderId;
              const f = files.find((n) => n.id === currentFolderId);
              if (f?.volumeId === volumeId) {
                return {
                  ...t,
                  location: fallback,
                  history: [fallback],
                  historyIndex: 0,
                  selectedIds: [],
                };
              }
            }
            return t;
          })
        );
      }
    },
    [volumes, files, isDesktopHost, realNfsVolumeIds, syncNfsVolumes, navigateTo, showToast]
  );

  const handleMountNewNfs = useCallback(
    async (displayName: string, config: NfsMountConfig) => {
      if (isDesktopHost) {
        const mountedVol = await hostBridge.nfs.mount({
          displayName,
          config,
        });

        setRealNfsVolumeIds((prev) => {
          const next = new Set(prev);
          next.add(mountedVol.id);
          return next;
        });

        setVolumes((prev) => {
          const exists = prev.some((v) => v.id === mountedVol.id);
          return exists
            ? prev.map((v) => (v.id === mountedVol.id ? mountedVol : v))
            : [...prev, mountedVol];
        });

        setFiles((prev) => {
          const rootNode = buildNfsVolumeRootNode(mountedVol);
          const byId = new Map(prev.map((n) => [n.id, n]));
          byId.set(rootNode.id, rootNode);
          return Array.from(byId.values());
        });

        navigateTo({ type: 'folder', folderId: mountedVol.rootFolderId });
        showToast(`已通过 NfsSharp 挂载 ${config.host}:${config.exportPath}`);
        return;
      }

      const ts = Date.now();
      const volId = `vol-nfs-${ts}`;
      const rootId = `root-nfs-${ts}`;
      const TB = 1024 ** 4;
      const GB = 1024 ** 3;

      const newVol: StorageVolume = {
        id: volId,
        name: displayName,
        subtitle: `${config.host}:${config.exportPath}`,
        category: 'nfs',
        rootFolderId: rootId,
        mounted: true,
        usedBytes: 620 * GB,
        totalBytes: 4 * TB,
        fileSystem: config.protocol.startsWith('NFSv4') ? 'NFSv4.1' : 'NFSv3',
        driveLetter: config.driveLetter,
        nfsConfig: config,
      };

      const now = new Date().toISOString();
      const seededNodes: FileNode[] = [
        {
          id: rootId,
          parentId: null,
          volumeId: volId,
          name: displayName,
          kind: 'folder',
          kindLabel: `${newVol.fileSystem} 挂载点`,
          sizeBytes: 0,
          modifiedAt: now,
          createdAt: now,
          posixMode: 0o755,
          uid: config.uid,
          gid: config.gid,
          inode: 2,
        },
        {
          id: `nfs-seed-dir-${ts}`,
          parentId: rootId,
          volumeId: volId,
          name: 'shared-workspace',
          kind: 'folder',
          kindLabel: 'NFS 目录',
          sizeBytes: 0,
          modifiedAt: now,
          createdAt: now,
          posixMode: 0o755,
          uid: config.uid,
          gid: config.gid,
          inode: 400102,
        },
        {
          id: `nfs-seed-readme-${ts}`,
          parentId: rootId,
          volumeId: volId,
          name: 'MOUNT_SESSION.txt',
          kind: 'document',
          kindLabel: '纯文本文档',
          extension: 'txt',
          sizeBytes: 1_024,
          modifiedAt: now,
          createdAt: now,
          posixMode: config.readOnly ? 0o444 : 0o644,
          uid: config.uid,
          gid: config.gid,
          inode: 400105,
          textContent: `NfsSharp 挂载会话信息
主机地址: ${config.host}:${config.port}
导出目录: ${config.exportPath}
协议版本: ${config.protocol}
身份凭据: AUTH_SYS (uid=${config.uid}, gid=${config.gid})
目录缓存: ${config.directoryCache ? 'READDIRPLUS 已启用' : '关闭'}
写入模式: ${config.readOnly ? '只读' : '读写 (STABLE COMMIT)'}`,
        },
        {
          id: `nfs-seed-img-${ts}`,
          parentId: rootId,
          volumeId: volId,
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
          uid: config.uid,
          gid: config.gid,
          inode: 400108,
        },
      ];

      setVolumes((prev) => [...prev, newVol]);
      setFiles((prev) => [...prev, ...seededNodes]);
      navigateTo({ type: 'folder', folderId: rootId });
      showToast(`已通过 NfsSharp 挂载 ${config.host}:${config.exportPath}`);
    },
    [isDesktopHost, navigateTo, showToast]
  );

  const handleMountNewCloud = useCallback(
    (displayName: string, config: CloudMountConfig) => {
      const ts = Date.now();
      const volId = `vol-cloud-${ts}`;
      const rootId = `root-cloud-${ts}`;
      const TB = 1024 ** 4;
      const GB = 1024 ** 3;

      const newVol: StorageVolume = {
        id: volId,
        name: displayName,
        subtitle: `${config.provider} · ${config.syncMode}`,
        category: 'cloud',
        rootFolderId: rootId,
        mounted: true,
        usedBytes: 180 * GB,
        totalBytes: 2 * TB,
        fileSystem: config.provider,
        cloudConfig: config,
      };

      const now = new Date().toISOString();
      const seededNodes: FileNode[] = [
        {
          id: rootId,
          parentId: null,
          volumeId: volId,
          name: displayName,
          kind: 'folder',
          kindLabel: '云盘卷',
          sizeBytes: 0,
          modifiedAt: now,
          createdAt: now,
        },
        {
          id: `cloud-seed-doc-${ts}`,
          parentId: rootId,
          volumeId: volId,
          name: '云盘连接配置.json',
          kind: 'config',
          kindLabel: 'JSON 配置',
          extension: 'json',
          sizeBytes: 640,
          modifiedAt: now,
          createdAt: now,
          cloudStatus: '已同步',
          textContent: JSON.stringify(config, null, 2),
        },
      ];

      setVolumes((prev) => [...prev, newVol]);
      setFiles((prev) => [...prev, ...seededNodes]);
      navigateTo({ type: 'folder', folderId: rootId });
      showToast(`已连接云盘「${displayName}」`);
    },
    [navigateTo, showToast]
  );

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
          selectedIds: [],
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

  // Global keyboard shortcuts (Spacebar QuickLook, F2 Rename, Ctrl+C/X/V/I/T, Delete)
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      const inInput =
        target &&
        (target.tagName === 'INPUT' ||
          target.tagName === 'TEXTAREA' ||
          target.tagName === 'SELECT' ||
          target.isContentEditable);

      if (inInput || mountModal.open || confirmDialog || conflictPrompt) return;

      if (e.key === ' ' && !quickLookId) {
        if (activeTab.selectedIds.length > 0) {
          e.preventDefault();
          setQuickLookId(activeTab.selectedIds[0]);
        }
      } else if (e.key === 'F2' && activeTab.selectedIds.length === 1) {
        e.preventDefault();
        handleStartRename(activeTab.selectedIds[0]);
      } else if (e.key === 'Delete' && activeTab.selectedIds.length > 0) {
        e.preventDefault();
        if (e.shiftKey) {
          handlePermanentDeleteSelected();
        } else {
          handleDeleteSelected();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'i') {
        e.preventDefault();
        setInspectorOpen((v) => !v);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'c') {
        if (activeTab.selectedIds.length > 0) {
          e.preventDefault();
          handleCopy();
        }
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'x') {
        if (activeTab.selectedIds.length > 0) {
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
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [
    activeTab.selectedIds,
    quickLookId,
    mountModal.open,
    confirmDialog,
    conflictPrompt,
    clipboard,
    handleCopy,
    handleCut,
    handlePaste,
    handleStartRename,
    handleDeleteSelected,
    handlePermanentDeleteSelected,
    handleNewTab,
  ]);

  // QuickLook navigation
  const quickLookNode = quickLookId
    ? files.find((f) => f.id === quickLookId) ?? null
    : null;
  const quickLookIndex = quickLookNode
    ? displayedItems.findIndex((i) => i.id === quickLookNode.id)
    : -1;

  const contextMenuTargetNode = contextMenu?.targetNodeId
    ? files.find((f) => f.id === contextMenu.targetNodeId) ?? null
    : null;

  const useSimulatedBrowserFrame = !isDesktopHost && !isMaximized;

  return (
    <div
      className={`h-screen w-screen overflow-hidden transition-colors duration-200 ${
        useSimulatedBrowserFrame
          ? 'p-4 sm:p-6 bg-[#DCE3EC] dark:bg-[#0D0F13]'
          : 'bg-white dark:bg-[#141517]'
      }`}
    >
      {/* Main Desktop Application Window */}
      <div
        className={`w-full h-full flex overflow-hidden bg-white dark:bg-[#141517] text-neutral-900 dark:text-neutral-100 transition-all duration-200 ${
          useSimulatedBrowserFrame
            ? 'rounded-[14px] shadow-[0_24px_70px_rgba(0,0,0,0.22)] ring-1 ring-black/12 dark:ring-white/12'
            : ''
        }`}
      >
        {/* Left Frosted Finder Sidebar */}
        <Sidebar
          volumes={volumes}
          systemFolders={systemFolders}
          activeLocation={activeTab.location}
          trashCount={trashCount}
          onNavigate={navigateTo}
          onToggleMount={handleToggleMount}
          onOpenMountModal={(tab) => setMountModal({ open: true, tab })}
          onDropOnVolume={(targetVolId, draggedIds) => {
            const vol = volumes.find((v) => v.id === targetVolId);
            if (vol) performTransferToFolder(draggedIds, vol.rootFolderId, 'copy');
            setDraggingIds([]);
          }}
        />

        {/* Right Primary Workspace */}
        <div className="flex-1 min-w-0 h-full flex flex-col">
          {/* Top Tab Strip + Breadcrumb Address Toolbar */}
          <WindowHeader
            title={locationInfo.title}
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
            inspectorOpen={inspectorOpen}
            darkMode={darkMode}
            isDesktopHost={isDesktopHost}
            isMaximized={isMaximized}
            hasSelection={activeTab.selectedIds.length > 0}
            tabs={tabs}
            activeTabId={activeTab.id}
            getTabTitle={getTabTitle}
            transfers={transfers}
            transferPopoverOpen={transferPopoverOpen}
            draggingIds={draggingIds}
            onGoBack={handleGoBack}
            onGoForward={handleGoForward}
            onNavigateFolder={(folderId) => navigateTo({ type: 'folder', folderId })}
            onDropOnFolder={(targetFolderId, draggedIds) => {
              performTransferToFolder(draggedIds, targetFolderId, 'cut');
              setDraggingIds([]);
            }}
            onViewModeChange={setViewMode}
            onSortChange={handleSortChange}
            onSearchChange={setSearchQuery}
            onSearchOpenChange={setSearchOpen}
            onNewFolder={handleNewFolder}
            onQuickLook={() => {
              if (activeTab.selectedIds[0]) setQuickLookId(activeTab.selectedIds[0]);
            }}
            onToggleInspector={() => setInspectorOpen((v) => !v)}
            onToggleDarkMode={() => setDarkMode((d) => !d)}
            onMinimizeWindow={handleMinimizeWindow}
            onToggleMaximize={handleToggleMaximize}
            onCloseWindow={handleCloseWindow}
            onStartWindowDrag={handleStartWindowDrag}
            onSelectTab={setActiveTabId}
            onCloseTab={handleCloseTab}
            onNewTab={() => handleNewTab()}
            onToggleTransferPopover={() => setTransferPopoverOpen((v) => !v)}
          />

          {/* Content Area + Optional Right Inspector */}
          <div className="flex-1 min-h-0 flex overflow-hidden">
            <FileViews
              viewMode={viewMode}
              items={displayedItems}
              allFiles={files}
              volumes={volumes}
              activeLocation={activeTab.location}
              selectedIds={activeTab.selectedIds}
              draggingIds={draggingIds}
              renamingId={renamingId}
              sortField={sortField}
              sortDirection={sortDirection}
              isTrashView={activeTab.location.type === 'trash'}
              onSelect={handleSelectIds}
              onOpenNode={handleOpenNode}
              onNavigateFolder={(folderId) => navigateTo({ type: 'folder', folderId })}
              onSortChange={handleSortChange}
              onContextMenu={(e, nodeId) => {
                e.preventDefault();
                setContextMenu({ x: e.clientX, y: e.clientY, targetNodeId: nodeId });
              }}
              onCommitRename={handleCommitRename}
              onCancelRename={() => setRenamingId(null)}
              onNewFolder={handleNewFolder}
              onRestoreFromTrash={handleRestoreFromTrash}
              onEmptyTrash={handleEmptyTrash}
              recycleBinInfo={recycleBinInfo}
              onOpenSystemRecycleBin={handleOpenSystemRecycleBin}
              onEmptySystemRecycleBin={handleEmptySystemRecycleBin}
              onRefreshRecycleBin={() => void refreshRecycleBinInfo()}
              onQuickLook={(node) => setQuickLookId(node.id)}
              onDropOnFolder={(targetFolderId, draggedIds) =>
                performTransferToFolder(draggedIds, targetFolderId, 'cut')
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
                onClose={() => setInspectorOpen(false)}
                onToggleStar={handleToggleStar}
                onUpdatePosixBit={handleUpdatePosixBit}
                onToggleCloudShare={handleToggleCloudShare}
                onQuickLook={(node) => setQuickLookId(node.id)}
                onFollowSymlink={(node) => void handleFollowSymlink(node)}
              />
            )}
          </div>

          {/* Bottom Status Bar */}
          <PathStatusBar
            subtitle={
              searchQuery
                ? `全存储搜索「${searchQuery}」· 共 ${displayedItems.length} 项匹配`
                : locationInfo.subtitle
            }
            volume={locationInfo.volume}
            itemCount={displayedItems.length}
            selectedCount={activeTab.selectedIds.length}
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
        isRealLocal={Boolean(quickLookNode && isRealLocalVolume(quickLookNode.volumeId))}
        isRealNfs={Boolean(quickLookNode && isRealNfsVolume(quickLookNode.volumeId))}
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

      <MountModal
        open={mountModal.open}
        initialTab={mountModal.tab}
        onClose={() => setMountModal((m) => ({ ...m, open: false }))}
        onMountNfs={handleMountNewNfs}
        onMountCloud={handleMountNewCloud}
      />

      <ContextMenu
        menu={contextMenu}
        targetNode={contextMenuTargetNode}
        canPaste={
          !!clipboard &&
          activeTab.location.type === 'folder' &&
          !locationInfo.volume?.readOnly &&
          !locationInfo.volume?.nfsConfig?.readOnly &&
          (!isRealLocalVolume(locationInfo.volume?.id) ||
            clipboard.sourceVolumeId === locationInfo.volume?.id) &&
          (!isRealNfsVolume(locationInfo.volume?.id) ||
            (clipboard.mode === 'cut' &&
              clipboard.sourceVolumeId === locationInfo.volume?.id))
        }
        isTrashView={activeTab.location.type === 'trash'}
        canCreateFolder={
          activeTab.location.type === 'folder' &&
          !locationInfo.volume?.readOnly &&
          !locationInfo.volume?.nfsConfig?.readOnly
        }
        canRevealInExplorer={Boolean(
          isDesktopHost &&
          (contextMenuTargetNode
            ? isRealLocalVolume(contextMenuTargetNode.volumeId)
            : activeTab.location.type === 'folder' &&
              isRealLocalVolume(locationInfo.volume?.id))
        )}
        canCopyPath={Boolean(
          contextMenuTargetNode || activeTab.location.type === 'folder'
        )}
        onClose={() => setContextMenu(null)}
        onOpen={handleOpenNode}
        onOpenInNewTab={(folderId) => handleNewTab({ type: 'folder', folderId })}
        onQuickLook={(node) => setQuickLookId(node.id)}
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
        onRestore={() => handleRestoreFromTrash(activeTab.selectedIds)}
        onShowInfo={() => setInspectorOpen(true)}
        onNewFolder={handleNewFolder}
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

      <TransferPopover
        open={transferPopoverOpen}
        tasks={transfers}
        onClose={() => setTransferPopoverOpen(false)}
        onClearCompleted={() =>
          setTransfers((prev) => prev.filter((t) => t.status !== 'completed'))
        }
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
