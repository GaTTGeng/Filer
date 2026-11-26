import React, { useState, useMemo, useEffect, useCallback, useRef } from 'react';
import {
  ClipboardState,
  CloudMountConfig,
  ContextMenuState,
  FileNode,
  FinderTab,
  NfsMountConfig,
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
import {
  DirectoryChangedEvent,
  hostBridge,
  StorageVolumesChangedEvent,
  WindowStateSnapshot,
} from './bridge/hostBridge';
import {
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

function parseStorageNodeId(nodeId: string): StorageAddress | null {
  const idx = nodeId.indexOf(':');
  if (idx <= 0) return null;
  const volumeId = nodeId.slice(0, idx);
  const rawPath = nodeId.slice(idx + 1);
  try {
    return {
      volumeId,
      path: normalizeStoragePath(rawPath),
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

function buildAncestorFolderNodes(
  address: StorageAddress,
  vol: StorageVolume | undefined
): FileNode[] {
  const segments = getStoragePathSegments(address.path);
  const nodes: FileNode[] = [];
  const now = new Date().toISOString();

  if (vol) {
    nodes.push(buildLocalVolumeRootNode(vol));
  }

  let currentPath = '/';
  for (const segment of segments) {
    const parentPath = currentPath;
    currentPath = currentPath === '/' ? `/${segment}` : `${currentPath}/${segment}`;
    const nodeId = toStorageNodeId({ volumeId: address.volumeId, path: currentPath });
    const parentId = toStorageNodeId({ volumeId: address.volumeId, path: parentPath });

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

  const showToast = useCallback((msg: string) => {
    setToastMessage(msg);
  }, []);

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
      () => {
        if (active) {
          void syncLocalVolumes(false);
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

    return () => {
      active = false;
      unsubscribeWindow();
      unsubscribeVolumes();
    };
  }, [isDesktopHost, syncLocalVolumes]);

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
            const message = err instanceof Error ? err.message : '无法读取本地目录';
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

  // Load directory contents and manage active FileSystemWatcher handle for the current local folder.
  useEffect(() => {
    if (!isDesktopHost) return;

    localNavGenerationRef.current += 1;
    pendingLocalRefreshRef.current = null;

    if (activeTab.location.type !== 'folder') {
      activeLocalTargetRef.current = null;
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
      return;
    }

    const folderId = activeTab.location.folderId;
    const parsed = parseStorageNodeId(folderId);
    if (!parsed || !realLocalVolumeIds.has(parsed.volumeId)) {
      activeLocalTargetRef.current = null;
      void hostBridge.storage.unwatchDirectory('active').catch(() => {});
      return;
    }

    activeLocalTargetRef.current = { folderId, address: parsed };
    void refreshLocalDirectory(parsed, folderId, { silentError: false });
    void hostBridge.storage.watchDirectory(parsed, 'active').catch(() => {
      // Directory listing already reports permission/not-found errors to the user.
    });

    return () => {
      localNavGenerationRef.current += 1;
      pendingLocalRefreshRef.current = null;
    };
  }, [isDesktopHost, activeTab.location, realLocalVolumeIds, refreshLocalDirectory]);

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

  const trashCount = useMemo(() => files.filter((f) => f.trashed).length, [files]);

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

  // File Operations
  const handleNewFolder = useCallback(() => {
    if (activeTab.location.type !== 'folder') {
      showToast('请先进入具体磁盘或共享目录后再新建文件夹');
      return;
    }
    const parentId = activeTab.location.folderId;
    const parentNode = files.find((f) => f.id === parentId);
    if (!parentNode) return;
    if (isRealLocalVolume(parentNode.volumeId)) {
      showToast('本地磁盘写操作将在后续版本接入真实文件系统，当前暂不支持新建文件夹');
      return;
    }
    const vol = volumes.find((v) => v.id === parentNode.volumeId);
    if (vol?.nfsConfig?.readOnly) {
      showToast('当前 NFS 共享卷为只读挂载，无法创建文件夹');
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
  }, [activeTab.location, files, volumes, isRealLocalVolume, handleSelectIds, showToast]);

  const handleStartRename = useCallback(
    (id: string) => {
      const target = files.find((f) => f.id === id);
      if (isRealLocalVolume(target?.volumeId)) {
        showToast('本地磁盘写操作将在后续版本接入真实文件系统，当前暂不支持重命名');
        return;
      }
      setRenamingId(id);
    },
    [files, isRealLocalVolume, showToast]
  );

  const handleCommitRename = useCallback(
    (id: string, newName: string) => {
      const target = files.find((f) => f.id === id);
      if (isRealLocalVolume(target?.volumeId)) {
        setRenamingId(null);
        showToast('本地磁盘写操作将在后续版本接入真实文件系统，当前暂不支持重命名');
        return;
      }
      setFiles((prev) =>
        prev.map((f) =>
          f.id === id
            ? { ...f, name: newName, modifiedAt: new Date().toISOString() }
            : f
        )
      );
      setRenamingId(null);
    },
    [files, isRealLocalVolume, showToast]
  );

  const handleCopy = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.some((f) => isRealLocalVolume(f.volumeId))) {
      showToast('本地磁盘文件复制将在后续版本接入真实传输引擎，当前暂不支持');
      return;
    }
    const first = selected[0];
    setClipboard({
      mode: 'copy',
      itemIds: activeTab.selectedIds,
      sourceVolumeId: first?.volumeId ?? '',
    });
    showToast(`已拷贝 ${activeTab.selectedIds.length} 个项目`);
  }, [activeTab.selectedIds, files, isRealLocalVolume, showToast]);

  const handleCut = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.some((f) => isRealLocalVolume(f.volumeId))) {
      showToast('本地磁盘文件移动将在后续版本接入真实文件系统，当前暂不支持');
      return;
    }
    const first = selected[0];
    setClipboard({
      mode: 'cut',
      itemIds: activeTab.selectedIds,
      sourceVolumeId: first?.volumeId ?? '',
    });
    showToast(`已剪切 ${activeTab.selectedIds.length} 个项目`);
  }, [activeTab.selectedIds, files, isRealLocalVolume, showToast]);

  const performTransferToFolder = useCallback(
    (itemIds: string[], targetFolderId: string, mode: 'copy' | 'cut') => {
      const targetFolder = files.find((f) => f.id === targetFolderId);
      if (!targetFolder) return;
      const targetVol = volumes.find((v) => v.id === targetFolder.volumeId);
      if (isRealLocalVolume(targetFolder.volumeId)) {
        showToast('本地磁盘文件写入将在后续版本接入真实传输引擎，当前暂不支持');
        return;
      }
      if (targetVol?.nfsConfig?.readOnly) {
        showToast('目标 NFS 共享卷为只读挂载，操作已取消');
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
      if (sourceNodes.some((n) => isRealLocalVolume(n.volumeId))) {
        showToast('本地磁盘文件传输将在后续版本接入真实传输引擎，当前暂不支持');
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
    [files, volumes, isRealLocalVolume, enqueueTransfer, showToast, handleSelectIds]
  );

  const handlePaste = useCallback(() => {
    if (!clipboard || activeTab.location.type !== 'folder') return;
    performTransferToFolder(clipboard.itemIds, activeTab.location.folderId, clipboard.mode);
  }, [clipboard, activeTab.location, performTransferToFolder]);

  const handleDeleteSelected = useCallback(() => {
    if (activeTab.selectedIds.length === 0) return;
    const selected = files.filter((f) => activeTab.selectedIds.includes(f.id));
    if (selected.some((f) => isRealLocalVolume(f.volumeId))) {
      showToast('本地磁盘删除与回收站集成将在后续版本接入，当前暂不支持');
      return;
    }
    if (activeTab.location.type === 'trash') {
      setFiles((prev) => prev.filter((f) => !activeTab.selectedIds.includes(f.id)));
      handleSelectIds([]);
      showToast('已永久删除所选项目');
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
  }, [activeTab.selectedIds, activeTab.location.type, files, isRealLocalVolume, handleSelectIds, showToast]);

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
    setFiles((prev) => prev.filter((f) => !f.trashed));
    handleSelectIds([]);
    showToast('已清倒废纸篓');
  }, [handleSelectIds, showToast]);

  const handleOpenNode = useCallback(
    (node: FileNode) => {
      if (node.trashed) {
        setQuickLookId(node.id);
        return;
      }
      if (node.kind === 'folder') {
        navigateTo({ type: 'folder', folderId: node.id });
      } else if (node.kind === 'symlink' && node.id === 'nfs-media-symlink') {
        navigateTo({ type: 'folder', folderId: 'nfs-media-photos' });
      } else {
        setQuickLookId(node.id);
      }
    },
    [navigateTo]
  );

  const handleToggleStar = useCallback((nodeId: string) => {
    setFiles((prev) =>
      prev.map((f) => (f.id === nodeId ? { ...f, starred: !f.starred } : f))
    );
  }, []);

  const handleUpdatePosixBit = useCallback((nodeId: string, bitMask: number) => {
    setFiles((prev) =>
      prev.map((f) => {
        if (f.id !== nodeId) return f;
        const current = f.posixMode ?? 0o644;
        return { ...f, posixMode: current ^ bitMask };
      })
    );
    showToast('已通过 NFS SETATTR 更新 POSIX 权限');
  }, [showToast]);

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
    (volumeId: string) => {
      const target = volumes.find((v) => v.id === volumeId);
      if (!target) return;
      const nextMounted = !target.mounted;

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
    [volumes, files, navigateTo, showToast]
  );

  const handleMountNewNfs = useCallback(
    (displayName: string, config: NfsMountConfig) => {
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
    [navigateTo, showToast]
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

      if (inInput || mountModal.open) return;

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
        handleDeleteSelected();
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
    clipboard,
    handleCopy,
    handleCut,
    handlePaste,
    handleStartRename,
    handleDeleteSelected,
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
                onClose={() => setInspectorOpen(false)}
                onToggleStar={handleToggleStar}
                onUpdatePosixBit={handleUpdatePosixBit}
                onToggleCloudShare={handleToggleCloudShare}
                onQuickLook={(node) => setQuickLookId(node.id)}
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
          !isRealLocalVolume(locationInfo.volume?.id)
        }
        isTrashView={activeTab.location.type === 'trash'}
        canCreateFolder={
          activeTab.location.type === 'folder' &&
          !isRealLocalVolume(locationInfo.volume?.id)
        }
        onClose={() => setContextMenu(null)}
        onOpen={handleOpenNode}
        onOpenInNewTab={(folderId) => handleNewTab({ type: 'folder', folderId })}
        onQuickLook={(node) => setQuickLookId(node.id)}
        onStartRename={handleStartRename}
        onCopy={handleCopy}
        onCut={handleCut}
        onPaste={handlePaste}
        onDelete={handleDeleteSelected}
        onRestore={() => handleRestoreFromTrash(activeTab.selectedIds)}
        onShowInfo={() => setInspectorOpen(true)}
        onNewFolder={handleNewFolder}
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
