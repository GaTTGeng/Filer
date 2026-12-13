import React, { useState, useRef, useEffect } from 'react';
import {
  ChevronRight,
  ChevronDown,
  ArrowUp,
  ArrowDown,
  FolderPlus,
  RotateCcw,
  Eye,
  CornerUpRight,
  Cloud,
  ExternalLink,
  RefreshCw,
  Trash2,
  ShieldAlert,
  WifiOff,
  FolderX,
  AlertCircle,
  Loader2,
  Search,
  ArrowUpLeft,
  FolderOpen,
} from 'lucide-react';
import {
  DirectoryErrorState,
  FileNode,
  RecycleBinInfo,
  SortDirection,
  SortField,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  ViewMode,
} from '../types';
import {
  formatBytes,
  formatDateTime,
  formatPosixMode,
  getVolumeCategoryLabel,
} from '../utils/format';
import {
  STORAGE_ROOT_PATH,
  getStorageAddressKey,
  getStorageFileName,
  getStoragePathSegments,
  isPosixVolume,
} from '../utils/storagePath';
import { FileIcon } from './FileIcon';
import { useFileSelection, type FileSelectionHandle } from './useFileSelection';
import { InlinePreview } from './InlinePreview';
import { compareFiles } from '../utils/fileSort';

interface FileViewsProps {
  viewMode: ViewMode;
  items: FileNode[];
  allFiles: FileNode[];
  volumes: StorageVolume[];
  activeLocation: SpecialLocation;
  selectedIds: string[];
  draggingIds: string[];
  renamingId: string | null;
  sortField: SortField;
  sortDirection: SortDirection;
  isTrashView: boolean;
  loading?: boolean;
  isSearching?: boolean;
  searchQuery?: string;
  error?: DirectoryErrorState | null;
  canGoParent?: boolean;
  canCreateFolder?: boolean;
  canEnterDemoMode?: boolean;
  canReconnectNfs?: boolean;
  reconnectingNfs?: boolean;
  onRetry?: () => void;
  onReconnectNfs?: () => void;
  onOpenLogDirectory?: () => void;
  onGoParent?: () => void;
  onClearSearch?: () => void;
  onEnterDemoMode?: () => void;
  onSelect: (ids: string[]) => void;
  selectionRef?: React.Ref<FileSelectionHandle>;
  onOpenNode: (node: FileNode) => void;
  onNavigateFolder: (address: StorageAddress) => void;
  isDemoMode?: boolean;
  loadedFolderKeys?: Record<string, boolean>;
  expandedFolderLoading?: Record<string, boolean>;
  expandedFolderErrors?: Record<string, DirectoryErrorState>;
  onExpandFolder?: (address: StorageAddress, options?: { force?: boolean }) => void;
  onSortChange: (field: SortField) => void;
  onContextMenu: (e: React.MouseEvent, nodeId: string | null) => void;
  onCommitRename: (id: string, newName: string) => void;
  onCancelRename: () => void;
  onNewFolder: () => void;
  onRestoreFromTrash: (ids: string[]) => void;
  onDeleteFromTrash?: () => void;
  trashLoading?: boolean;
  trashError?: string | null;
  onEmptyTrash: () => void;
  recycleBinInfo?: RecycleBinInfo | null;
  onOpenSystemRecycleBin?: () => void;
  onEmptySystemRecycleBin?: () => void;
  onRefreshRecycleBin?: () => void;
  onQuickLook: (node: FileNode) => void;
  onDropOnFolder: (targetAddress: StorageAddress, draggedIds: string[]) => void;
  onDragStartIds: (ids: string[]) => void;
  onDragEndIds: () => void;
}

interface MarqueeBox {
  left: number;
  top: number;
  width: number;
  height: number;
}

function getNodeAddress(node: FileNode): StorageAddress {
  return {
    volumeId: node.volumeId,
    path: node.path ?? STORAGE_ROOT_PATH,
  };
}

export const FileViews: React.FC<FileViewsProps> = ({
  viewMode,
  items,
  allFiles,
  volumes,
  activeLocation,
  selectedIds,
  draggingIds,
  renamingId,
  sortField,
  sortDirection,
  isTrashView,
  loading = false,
  isSearching = false,
  searchQuery = '',
  error = null,
  canGoParent = false,
  canCreateFolder = true,
  canEnterDemoMode = false,
  canReconnectNfs = false,
  reconnectingNfs = false,
  onRetry,
  onReconnectNfs,
  onOpenLogDirectory,
  onGoParent,
  onClearSearch,
  onEnterDemoMode,
  onSelect: commitSelection,
  selectionRef,
  onOpenNode,
  onNavigateFolder,
  isDemoMode,
  loadedFolderKeys,
  expandedFolderLoading,
  expandedFolderErrors,
  onExpandFolder,
  onSortChange,
  onContextMenu,
  onCommitRename,
  onCancelRename,
  onNewFolder,
  onRestoreFromTrash,
  onDeleteFromTrash,
  trashLoading,
  trashError,
  onEmptyTrash,
  recycleBinInfo,
  onOpenSystemRecycleBin,
  onEmptySystemRecycleBin,
  onRefreshRecycleBin,
  onQuickLook,
  onDropOnFolder,
  onDragStartIds,
  onDragEndIds,
}) => {
  const [expandedFolderIds, setExpandedFolderIds] = useState<Record<string, boolean>>({});
  const [renameDraft, setRenameDraft] = useState('');
  const [dragOverFolderId, setDragOverFolderId] = useState<string | null>(null);
  const [dragOverCanvas, setDragOverCanvas] = useState(false);
  const [dragOverColumnId, setDragOverColumnId] = useState<string | null>(null);
  const [listColumnCount, setListColumnCount] = useState(2);

  // A visibility change invalidates listings, not the user's expanded rows.
  // Reload only visible branches, never every cached directory or inactive share.
  useEffect(() => {
    if (viewMode !== 'list' || isTrashView || !onExpandFolder || !loadedFolderKeys) return;
    const refreshExpanded = (nodes: FileNode[]) => {
      for (const node of nodes) {
        if (node.kind !== 'folder' || !expandedFolderIds[node.id]) continue;
        if (loadedFolderKeys[node.id]) {
          refreshExpanded(allFiles.filter((child) => child.parentId === node.id && !child.trashed));
        } else if (!expandedFolderLoading?.[node.id] && !expandedFolderErrors?.[node.id]) {
          onExpandFolder(getNodeAddress(node));
        }
      }
    };
    refreshExpanded(items);
  }, [viewMode, isTrashView, items, allFiles, expandedFolderIds, loadedFolderKeys,
    expandedFolderLoading, expandedFolderErrors, onExpandFolder]);

  // A span wider than the visible header creates phantom columns in a fixed-layout table.
  // Read the container queries' result instead of duplicating their breakpoints in JS.
  const observeListTable = React.useCallback((table: HTMLTableElement | null) => {
    if (!table?.parentElement || !table.tHead) return;
    const headers = table.tHead.rows[0].cells;
    const syncColumns = () => {
      setListColumnCount(Array.from(headers).filter((cell) => getComputedStyle(cell).display !== 'none').length);
    };
    syncColumns();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(syncColumns);
    observer.observe(table.parentElement);
    return () => observer.disconnect();
  }, []);

  // Rubber-band marquee selection state
  const [marqueeBox, setMarqueeBox] = useState<MarqueeBox | null>(null);
  const selectedSet = React.useMemo(() => new Set(selectedIds), [selectedIds]);
  const selection = useFileSelection(viewMode, selectedIds, commitSelection);
  React.useImperativeHandle(selectionRef, () => selection);
  const { root: selectionRoot, click: handleRowClick, select: onSelect } = selection;
  const [marqueeColumn, setMarqueeColumn] = useState<string | null>(null);
  const suppressNextClickRef = useRef(false);
  const marqueeCleanup = useRef<(() => void) | null>(null);
  useEffect(() => () => marqueeCleanup.current?.(), []);

  const renameInputRef = useRef<HTMLInputElement>(null);
  const columnsContainerRef = useRef<HTMLDivElement>(null);
  const itemsRef = useRef<FileNode[]>(items);
  itemsRef.current = items;
  const allFilesRef = useRef<FileNode[]>(allFiles);
  allFilesRef.current = allFiles;

  useEffect(() => {
    if (renamingId) {
      const target =
        itemsRef.current.find((f) => f.id === renamingId) ??
        allFilesRef.current.find((f) => f.id === renamingId);
      setRenameDraft(target?.name ?? '');
      setTimeout(() => {
        renameInputRef.current?.focus();
        renameInputRef.current?.select();
      }, 20);
    }
  }, [renamingId]);

  useEffect(() => {
    if (draggingIds.length === 0) {
      setDragOverFolderId(null);
      setDragOverCanvas(false);
      setDragOverColumnId(null);
    }
  }, [draggingIds]);

  useEffect(() => {
    if (viewMode === 'columns' && columnsContainerRef.current) {
      columnsContainerRef.current.scrollTo?.({
        left: columnsContainerRef.current.scrollWidth,
        behavior: 'smooth',
      });
    }
  }, [viewMode, activeLocation, selectedIds]);

  const isVolumePosix = (volumeId: string): boolean => {
    const vol = volumes.find((v) => v.id === volumeId);
    return vol ? vol.category === 'nfs' : isPosixVolume(volumeId);
  };

  const activeFolderKey =
    activeLocation.type === 'folder'
      ? getStorageAddressKey(
          activeLocation.address,
          isVolumePosix(activeLocation.address.volumeId)
        )
      : null;

  const currentFolderName =
    activeLocation.type === 'folder'
      ? getStorageFileName(
          activeLocation.address.path,
          isVolumePosix(activeLocation.address.volumeId)
        ) ||
        volumes.find((v) => v.id === activeLocation.address.volumeId)?.name ||
        activeLocation.address.volumeId
      : undefined;

  const extractDraggedIds = (e: React.DragEvent): string[] => {
    const raw = e.dataTransfer.getData('application/x-findawin-ids');
    if (raw) {
      try {
        const parsed = JSON.parse(raw) as string[];
        if (parsed.length > 0) return parsed;
      } catch {
        // fallback to React drag state
      }
    }
    return draggingIds;
  };

  // Start rubber-band marquee selection on canvas mousedown
  const handleCanvasMouseDown = (e: React.MouseEvent<HTMLDivElement>, adjacent?: StorageAddress | null) => {
    if (e.button !== 0 || renamingId) return;
    const target = e.target as HTMLElement;
    // Do not start marquee when pressing directly on a file item, header, input, or button
    if (
      target.closest('[data-file-id]') ||
      target.closest('thead') ||
      target.closest('button') ||
      target.closest('input')
    ) {
      return;
    }

    marqueeCleanup.current?.();
    const container = e.currentTarget;
    setMarqueeColumn(container.dataset.columnId ?? null);

    const startClientX = e.clientX;
    const startClientY = e.clientY;
    const additive = e.ctrlKey || e.metaKey || e.shiftKey;
    const initialSelection = additive && !adjacent ? [...selectedIds] : [];
    let hasMoved = false;

    const handleMouseMove = (moveEvt: MouseEvent) => {
      const dx = moveEvt.clientX - startClientX;
      const dy = moveEvt.clientY - startClientY;
      if (!hasMoved && Math.hypot(dx, dy) < 4) return;
      if (!container.isConnected) return;
      if (!hasMoved && adjacent) onNavigateFolder(adjacent);
      hasMoved = true;

      const rect = container.getBoundingClientRect();
      const clampedStartX = Math.max(rect.left, Math.min(rect.right, startClientX));
      const clampedStartY = Math.max(rect.top, Math.min(rect.bottom, startClientY));
      const clampedCurX = Math.max(rect.left, Math.min(rect.right, moveEvt.clientX));
      const clampedCurY = Math.max(rect.top, Math.min(rect.bottom, moveEvt.clientY));

      const boxLeftViewport = Math.min(clampedStartX, clampedCurX);
      const boxTopViewport = Math.min(clampedStartY, clampedCurY);
      const boxRightViewport = Math.max(clampedStartX, clampedCurX);
      const boxBottomViewport = Math.max(clampedStartY, clampedCurY);

      setMarqueeBox({
        left: boxLeftViewport - rect.left + container.scrollLeft,
        top: boxTopViewport - rect.top + container.scrollTop,
        width: boxRightViewport - boxLeftViewport,
        height: boxBottomViewport - boxTopViewport,
      });

      const hitIds: string[] = [];
      const elements = container.querySelectorAll<HTMLElement>('[data-file-id]');
      elements.forEach((el) => {
        const elRect = el.getBoundingClientRect();
        const intersects =
          elRect.left <= boxRightViewport &&
          elRect.right >= boxLeftViewport &&
          elRect.top <= boxBottomViewport &&
          elRect.bottom >= boxTopViewport;
        if (intersects) {
          const id = el.dataset.fileId;
          if (id) hitIds.push(id);
        }
      });

      if (additive) {
        const merged = Array.from(new Set([...initialSelection, ...hitIds]));
        onSelect(merged);
      } else {
        onSelect(hitIds);
      }
    };

    const handleMouseUp = () => {
      marqueeCleanup.current?.();
      setMarqueeBox(null);
      if (hasMoved) {
        suppressNextClickRef.current = true;
        setTimeout(() => {
          suppressNextClickRef.current = false;
        }, 0);
      }
    };

    window.addEventListener('mousemove', handleMouseMove);
    window.addEventListener('mouseup', handleMouseUp);
    window.addEventListener('blur', handleMouseUp);
    marqueeCleanup.current = () => {
      window.removeEventListener('mousemove', handleMouseMove);
      window.removeEventListener('mouseup', handleMouseUp);
      window.removeEventListener('blur', handleMouseUp);
      marqueeCleanup.current = null;
    };
  };

  const handleCanvasClick = () => {
    if (suppressNextClickRef.current) return;
    onSelect([]);
  };

  const handleCanvasDragOver = (e: React.DragEvent) => {
    if (activeLocation.type !== 'folder' || isTrashView) return;
    e.preventDefault();
    e.dataTransfer.dropEffect = 'move';
    if (!dragOverFolderId) {
      setDragOverCanvas(true);
    }
  };

  const handleCanvasDragLeave = (e: React.DragEvent<HTMLDivElement>) => {
    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
      setDragOverCanvas(false);
    }
  };

  const handleCanvasDrop = (e: React.DragEvent) => {
    if (activeLocation.type !== 'folder' || isTrashView) return;
    e.preventDefault();
    setDragOverCanvas(false);
    setDragOverFolderId(null);
    const ids = extractDraggedIds(e);
    if (ids.length > 0) {
      onDropOnFolder(activeLocation.address, ids);
    }
    onDragEndIds();
  };

  // A collapse, filter or view switch must not leave hidden rows targeted
  // by a subsequent context action or file shortcut.
  React.useLayoutEffect(() => {
    if (!selectedIds.length || loading || trashLoading || error || renamingId) return;
    const visible = new Set(Array.from(
      selectionRoot.current?.querySelectorAll<HTMLElement>('[data-file-id]') ?? [],
      (row) => row.dataset.fileId
    ));
    const next = selectedIds.filter((id) => visible.has(id));
    if (next.length !== selectedIds.length) commitSelection(next);
  }, [
    items, allFiles, viewMode, expandedFolderIds, loading, trashLoading,
    error, renamingId, selectedIds, selectionRoot, commitSelection,
  ]);

  const openItemMenu = (e: React.MouseEvent, id: string) => {
    e.stopPropagation();
    if (!selectedSet.has(id)) onSelect([id]);
    onContextMenu(e, id);
  };

  const handleDragStart = (e: React.DragEvent, node: FileNode) => {
    const ids = selectedSet.has(node.id) ? selectedIds : [node.id];
    if (!selectedSet.has(node.id)) {
      onSelect(ids);
    }
    e.dataTransfer.setData('application/x-findawin-ids', JSON.stringify(ids));
    e.dataTransfer.effectAllowed = 'copyMove';
    onDragStartIds(ids);
  };

  const handleDragEnd = () => {
    setDragOverFolderId(null);
    setDragOverCanvas(false);
    setDragOverColumnId(null);
    onDragEndIds();
  };

  const renderRenameInput = (node: FileNode) => (
    <input
      ref={renameInputRef}
      type="text"
      aria-label={`重命名 ${node.name}`}
      value={renameDraft}
      onChange={(e) => setRenameDraft(e.target.value)}
      onClick={(e) => e.stopPropagation()}
      onDoubleClick={(e) => e.stopPropagation()}
      onContextMenu={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
        e.stopPropagation();
        if (e.key === 'Enter') {
          const trimmed = renameDraft.trim();
          if (trimmed) onCommitRename(node.id, trimmed);
          else onCancelRename();
        } else if (e.key === 'Escape') {
          onCancelRename();
        }
      }}
      onBlur={() => {
        const trimmed = renameDraft.trim();
        if (trimmed && trimmed !== node.name) {
          onCommitRename(node.id, trimmed);
        } else {
          onCancelRename();
        }
      }}
      className="w-full min-w-0 max-w-[240px] px-1.5 py-0.5 text-[13px] rounded bg-white dark:bg-neutral-900 text-neutral-900 dark:text-white border border-[#007AFF] outline-none shadow-xs"
    />
  );

  const marquee = marqueeBox && (
    <div style={marqueeBox} className="absolute z-20 pointer-events-none bg-[#007AFF]/14 border border-[#007AFF]/70 rounded-[3px]" />
  );

  // Subtle floating hint when dragging onto the current directory canvas
  const CanvasDropIndicator =
    dragOverCanvas && !dragOverFolderId && currentFolderName ? (
      <div className="pointer-events-none fixed bottom-10 left-1/2 -translate-x-1/2 z-40 px-3.5 py-1.5 rounded-[8px] bg-[#007AFF] text-white text-[12px] font-medium shadow-lg">
        松开鼠标以移动到「{currentFolderName}」
      </div>
    ) : null;

  // Shell items are not browsable storage addresses. Never attach file-opening,
  // transfer or thumbnail handlers to these rows, regardless of directory view mode.
  if (isTrashView && !isDemoMode) {
    const count = recycleBinInfo?.itemCount ?? 0;
    const button = 'px-2.5 py-1.5 rounded-md hover:bg-black/[0.06] dark:hover:bg-white/10 disabled:opacity-40 disabled:pointer-events-none cursor-pointer';
    const selectionDisabled = Boolean(trashLoading || trashError || !selectedSet.size);
    return (
      <section className="flex-1 min-w-0 flex flex-col text-neutral-800 dark:text-neutral-100" aria-busy={trashLoading}>
        <div className="flex flex-wrap gap-1 items-center px-3 py-2 bg-neutral-50 dark:bg-white/[0.03] border-b border-neutral-200 dark:border-white/10 text-[12px]">
          <span className="mr-auto font-medium px-1">
            {trashLoading ? '正在读取回收站…' : !recycleBinInfo?.supported ? '废纸篓'
              : count ? `Windows 系统回收站中有 ${count} 个项目` : 'Windows 系统回收站是空的'}
          </span>
          <button type="button" className={button} onClick={onRefreshRecycleBin} disabled={trashLoading}>刷新状态</button>
          <button type="button" className={button} onClick={onOpenSystemRecycleBin}>打开系统回收站</button>
          {items.length > 0 && (
            <>
              <button type="button" className={button} disabled={selectionDisabled} onClick={() => onRestoreFromTrash(selectedIds)}>还原所选</button>
              <button type="button" className={button + ' text-rose-600 dark:text-rose-400'} disabled={selectionDisabled} onClick={onDeleteFromTrash}>永久删除所选…</button>
            </>
          )}
          {count > 0 && (
            <button type="button" className={button + ' text-rose-600 dark:text-rose-400'} disabled={trashLoading} onClick={onEmptySystemRecycleBin}>清空系统回收站</button>
          )}
        </div>
        {trashError ? (
          <p role="alert" className="m-auto p-6 text-sm text-amber-700 dark:text-amber-300">
            {trashError} 可在系统回收站中查看并管理项目。
          </p>
        ) : !items.length ? (
          <div className="m-auto flex flex-col items-center gap-3 p-6 text-sm text-neutral-500">
            {trashLoading ? <Loader2 className="animate-spin" /> : <><Trash2 className="w-10 h-10" />废纸篓是空的</>}
          </div>
        ) : (
          <div ref={selectionRoot} className="flex-1 overflow-auto" onClick={handleCanvasClick}>
            <table className="w-full min-w-[660px] table-fixed text-left text-[12.5px]">
              <thead className="sticky top-0 bg-neutral-100 dark:bg-[#242529] text-neutral-500 dark:text-neutral-400">
                <tr>
                  <th className="w-9 p-2"><input type="checkbox" aria-label="全选回收站项目" checked={selectedIds.length === items.length}
                    onClick={(e) => e.stopPropagation()} onChange={(e) => onSelect(e.target.checked ? items.map((n) => n.id) : [])} /></th>
                  <th className="p-2 w-[26%]">名称</th>
                  <th className="p-2">原路径</th>
                  <th className="p-2 w-40">删除时间</th>
                  <th className="p-2 w-24 text-right">大小</th>
                </tr>
              </thead>
              <tbody>
                {items.map((node) => {
                  const entry = node.recycleBinItem!;
                  const selected = selectedSet.has(node.id);
                  return (
                    <tr key={node.id} data-file-item="true" data-file-id={node.id} tabIndex={-1} aria-selected={selected}
                      className={selected ? 'bg-blue-500/15' : 'hover:bg-black/[0.03] dark:hover:bg-white/[0.05]'}
                      onClick={(e) => handleRowClick(e, node)}
                      onContextMenu={(e) => {
                        if (!selected) onSelect([node.id]);
                        onContextMenu(e, node.id);
                      }}>
                      <td className="p-2">
                        <input type="checkbox" checked={selected} aria-label={'选择 ' + node.name}
                          onClick={(e) => e.stopPropagation()}
                          onChange={() => onSelect(selected ? selectedIds.filter((id) => id !== node.id) : [...selectedIds, node.id])} />
                      </td>
                      <td className="p-2"><div className="flex items-center gap-2">
                        <FileIcon node={node} size="sm" showThumbnail={false} />
                        <span className="truncate" title={node.name}>{node.name}</span>
                      </div></td>
                      <td className="p-2 truncate" title={entry.originalPath ?? undefined}>{entry.originalPath || '未知'}</td>
                      <td className="p-2">{entry.deletedAtUtc ? formatDateTime(entry.deletedAtUtc) : '未知'}</td>
                      <td className="p-2 text-right">{entry.sizeBytes == null ? '—' : formatBytes(entry.sizeBytes)}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </section>
    );
  }

  // 1. Error state (Permission Denied / Network Disconnected / Path Not Found / Generic)
  if (error && items.length === 0) {
    const isPermission = error.code === 'PERMISSION_DENIED';
    const isNetwork =
      error.code === 'NETWORK_UNREACHABLE' ||
      error.code === 'NETWORK_TIMEOUT' ||
      error.code === 'VOLUME_NOT_MOUNTED';
    const isNotFound = error.code === 'PATH_NOT_FOUND' || error.code === 'VOLUME_NOT_FOUND';

    const ErrorIcon = isPermission
      ? ShieldAlert
      : isNetwork
        ? WifiOff
        : isNotFound
          ? FolderX
          : AlertCircle;

    const errorTitle = isPermission
      ? '无权访问此目录'
      : error.code === 'VOLUME_NOT_MOUNTED'
        ? '存储卷尚未挂载'
        : isNetwork
          ? '网络连接已断开或超时'
          : isNotFound
            ? '找不到该目录'
            : isSearching
              ? '异步搜索失败'
              : '无法加载目录内容';

    return (
      <div className="flex-1 min-w-0 flex flex-col items-center justify-center p-10 text-center select-none bg-white dark:bg-[#141517]">
        <div
          className={`w-14 h-14 rounded-2xl flex items-center justify-center mb-4 ${
            isPermission
              ? 'bg-amber-500/12 text-amber-600 dark:text-amber-400'
              : 'bg-rose-500/12 text-rose-600 dark:text-rose-400'
          }`}
        >
          <ErrorIcon className="w-6 h-6" strokeWidth={1.7} />
        </div>
        <p className="text-[14.5px] font-semibold text-neutral-900 dark:text-neutral-100">
          {errorTitle}
        </p>
        <p className="mt-1.5 text-[12.5px] text-neutral-500 dark:text-neutral-400 max-w-md leading-relaxed">
          {error.message}
        </p>
        {error.details && (
          <p className="mt-1 text-[11px] font-mono text-neutral-400 dark:text-neutral-500 max-w-md break-all">
            {error.details}
          </p>
        )}
        <div className="mt-5 flex flex-wrap items-center justify-center gap-2">
          {canReconnectNfs && onReconnectNfs && (
            <button
              type="button"
              disabled={reconnectingNfs}
              onClick={onReconnectNfs}
              className="flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] disabled:opacity-60 text-white transition-colors cursor-pointer"
            >
              {reconnectingNfs ? (
                <Loader2 className="w-3.5 h-3.5 animate-spin" />
              ) : (
                <RefreshCw className="w-3.5 h-3.5" />
              )}
              <span>{reconnectingNfs ? '正在重连 NFS...' : '一键重连 NFS'}</span>
            </button>
          )}
          {onRetry && (
            <button
              type="button"
              onClick={onRetry}
              className={`flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-colors cursor-pointer ${
                canReconnectNfs && onReconnectNfs
                  ? 'bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14]'
                  : 'bg-[#007AFF] hover:bg-[#0066D6] text-white'
              }`}
            >
              <RefreshCw className="w-3.5 h-3.5" />
              <span>重试</span>
            </button>
          )}
          {canGoParent && onGoParent && !isSearching && (
            <button
              type="button"
              onClick={onGoParent}
              className="flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              <ArrowUpLeft className="w-3.5 h-3.5" />
              <span>返回上一级</span>
            </button>
          )}
          {onOpenLogDirectory && (
            <button
              type="button"
              onClick={onOpenLogDirectory}
              className="flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              <FolderOpen className="w-3.5 h-3.5" />
              <span>打开日志目录</span>
            </button>
          )}
          {isSearching && onClearSearch && (
            <button
              type="button"
              onClick={onClearSearch}
              className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
            >
              退出搜索
            </button>
          )}
          {canEnterDemoMode && onEnterDemoMode && (
            <button
              type="button"
              onClick={onEnterDemoMode}
              className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-amber-500/12 hover:bg-amber-500/20 text-amber-700 dark:text-amber-300 transition-colors cursor-pointer"
            >
              启用浏览器演示模式 (?demo=1)
            </button>
          )}
        </div>
      </div>
    );
  }

  // 2. Loading skeleton / spinner state (when no items are cached yet)
  if (loading && items.length === 0) {
    if (isSearching) {
      return (
        <div className="flex-1 min-w-0 flex flex-col items-center justify-center p-10 text-center select-none bg-white dark:bg-[#141517]">
          <Loader2 className="w-7 h-7 text-[#007AFF] dark:text-[#409CFF] animate-spin mb-3" />
          <p className="text-[13.5px] font-medium text-neutral-800 dark:text-neutral-200">
            正在异步搜索「{searchQuery.trim()}」...
          </p>
          <p className="mt-1 text-[12px] text-neutral-500 dark:text-neutral-400">
            正在遍历目录树并匹配名称与文件类型
          </p>
        </div>
      );
    }

    if (viewMode === 'icons') {
      return (
        <div className="flex-1 min-w-0 p-5 bg-white dark:bg-[#141517] overflow-hidden select-none">
          <div className="grid grid-cols-[repeat(auto-fill,minmax(122px,1fr))] gap-x-3 gap-y-4">
            {Array.from({ length: 12 }).map((_, i) => (
              <div key={i} className="flex flex-col items-center gap-2 p-2.5">
                <div className="w-12 h-12 rounded-xl bg-neutral-200/70 dark:bg-white/[0.06] animate-pulse" />
                <div className="w-16 h-3 rounded bg-neutral-200/70 dark:bg-white/[0.06] animate-pulse" />
              </div>
            ))}
          </div>
        </div>
      );
    }

    return (
      <div className="flex-1 min-w-0 bg-white dark:bg-[#141517] overflow-hidden select-none">
        <div className="px-4 py-2.5 border-b border-neutral-200/80 dark:border-white/[0.07] flex items-center gap-2 text-[12px] text-neutral-400 dark:text-neutral-500">
          <Loader2 className="w-3.5 h-3.5 animate-spin text-[#007AFF] dark:text-[#409CFF]" />
          <span>正在加载目录内容...</span>
        </div>
        <div className="divide-y divide-neutral-100 dark:divide-white/[0.04] px-4">
          {Array.from({ length: 10 }).map((_, i) => (
            <div key={i} className="h-[36px] flex items-center gap-4">
              <div className="w-5 h-5 rounded bg-neutral-200/75 dark:bg-white/[0.06] animate-pulse shrink-0" />
              <div
                className="h-3 rounded bg-neutral-200/75 dark:bg-white/[0.06] animate-pulse"
                style={{ width: `${140 + ((i * 37) % 160)}px` }}
              />
              <div className="ml-auto w-20 h-3 rounded bg-neutral-200/60 dark:bg-white/[0.05] animate-pulse" />
              <div className="w-14 h-3 rounded bg-neutral-200/60 dark:bg-white/[0.05] animate-pulse" />
            </div>
          ))}
        </div>
      </div>
    );
  }

  // 3. Empty state (also accepts drops directly into current directory!)
  if (items.length === 0) {
    const isRecents = !isSearching && activeLocation.type === 'recents';
    const isFavorites = !isSearching && activeLocation.type === 'favorites';

    return (
      <div
        onClick={handleCanvasClick}
        onContextMenu={(e) => onContextMenu(e, null)}
        onDragOver={handleCanvasDragOver}
        onDragLeave={handleCanvasDragLeave}
        onDrop={handleCanvasDrop}
        className={`flex-1 min-w-0 flex flex-col items-center justify-center p-10 text-center select-none transition-colors ${
          dragOverCanvas
            ? 'bg-[#007AFF]/[0.05] ring-2 ring-inset ring-[#007AFF]/50'
            : 'bg-white dark:bg-[#141517]'
        }`}
      >
        <div className="w-14 h-14 rounded-2xl bg-neutral-100 dark:bg-white/[0.05] flex items-center justify-center mb-4 text-neutral-400 dark:text-neutral-500">
          {isSearching ? (
            <Search className="w-6 h-6" strokeWidth={1.6} />
          ) : isTrashView ? (
            <Trash2 className="w-6 h-6" strokeWidth={1.6} />
          ) : (
            <FolderPlus className="w-6 h-6" strokeWidth={1.6} />
          )}
        </div>
        <p className="text-[14px] font-medium text-neutral-800 dark:text-neutral-200">
          {isSearching
            ? `未找到与「${searchQuery.trim()}」匹配的项目`
            : isTrashView
              ? recycleBinInfo?.supported
                ? recycleBinInfo.itemCount > 0
                  ? `Windows 系统回收站中有 ${recycleBinInfo.itemCount} 个项目`
                  : 'Windows 系统回收站是空的'
                : '废纸篓是空的'
              : isRecents
                ? '暂无最近使用记录'
                : isFavorites
                  ? '暂无星标收藏项目'
                  : '此文件夹为空'}
        </p>
        <p className="mt-1 text-[12.5px] text-neutral-500 dark:text-neutral-400 max-w-md">
          {isSearching
            ? '尝试更换关键词，或在搜索栏切换为「全部卷」范围进行搜索。'
            : isTrashView
              ? recycleBinInfo?.supported
                ? recycleBinInfo.itemCount > 0
                  ? `共占用 ${formatBytes(recycleBinInfo.totalBytes)}。从本地磁盘删除的文件已安全移入 Windows 系统回收站，可直接打开系统回收站查看并还原。`
                  : '本地磁盘执行普通删除后，文件会安全移入 Windows 系统回收站并支持随时还原。'
                : '从本地磁盘删除的文件会移入系统回收站并可随时还原；NFS 共享目录不支持回收站，删除操作将直接从服务端移除。'
              : isRecents
                ? '打开或预览文件后，它们会自动出现在「最近使用」列表中。'
                : isFavorites
                  ? '在右侧简介面板中点击星标按钮，即可将常用文件或目录固定到此列表。'
                  : '您可以新建文件夹，或将其他目录的文件直接拖拽到此空白区域。'}
        </p>
        {isSearching && onClearSearch && (
          <button
            type="button"
            onClick={onClearSearch}
            className="mt-4 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
          >
            清除搜索条件
          </button>
        )}
        {!isSearching && isTrashView && recycleBinInfo?.supported && (
          <div className="mt-4 flex flex-wrap items-center justify-center gap-2">
            {onOpenSystemRecycleBin && (
              <button
                type="button"
                onClick={onOpenSystemRecycleBin}
                className="flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
              >
                <ExternalLink className="w-3.5 h-3.5" />
                <span>打开系统回收站</span>
              </button>
            )}
            {onRefreshRecycleBin && (
              <button
                type="button"
                onClick={onRefreshRecycleBin}
                className="flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
              >
                <RefreshCw className="w-3.5 h-3.5" />
                <span>刷新状态</span>
              </button>
            )}
            {onEmptySystemRecycleBin && recycleBinInfo.itemCount > 0 && (
              <button
                type="button"
                onClick={onEmptySystemRecycleBin}
                className="px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-rose-600 hover:bg-rose-700 text-white transition-colors cursor-pointer"
              >
                清空系统回收站
              </button>
            )}
          </div>
        )}
        {!isSearching && !isTrashView && activeLocation.type === 'folder' && canCreateFolder && (
          <button
            type="button"
            onClick={onNewFolder}
            className="mt-4 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] text-white transition-colors cursor-pointer"
          >
            新建文件夹
          </button>
        )}
        {CanvasDropIndicator}
      </div>
    );
  }

  // Trash banner if in trash view
  const TrashBanner =
    isTrashView && (items.length > 0 || recycleBinInfo?.supported) ? (
      <div className="shrink-0 px-4 py-2 bg-neutral-50 dark:bg-[#1A1B1E] border-b border-neutral-200/80 dark:border-white/[0.07] flex flex-wrap items-center justify-between gap-3 text-[12.5px]">
        <span className="text-neutral-600 dark:text-neutral-400">
          {recycleBinInfo?.supported
            ? `Windows 系统回收站：${recycleBinInfo.itemCount} 个项目（${formatBytes(recycleBinInfo.totalBytes)}）${
                items.length > 0 ? ` · 应用内虚拟废纸篓：${items.length} 个项目` : ''
              }`
            : `废纸篓中包含 ${items.length} 个项目，支持跨协议一键还原。`}
        </span>
        <div className="flex items-center gap-2 shrink-0">
          {recycleBinInfo?.supported && onOpenSystemRecycleBin && (
            <button
              type="button"
              onClick={onOpenSystemRecycleBin}
              className="flex items-center gap-1.5 px-3 py-1 rounded-[6px] bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-800 dark:text-neutral-100 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer whitespace-nowrap"
            >
              <ExternalLink className="w-3.5 h-3.5" />
              <span>打开系统回收站</span>
            </button>
          )}
          {recycleBinInfo?.supported && onEmptySystemRecycleBin && recycleBinInfo.itemCount > 0 && (
            <button
              type="button"
              onClick={onEmptySystemRecycleBin}
              className="px-3 py-1 rounded-[6px] bg-rose-600 hover:bg-rose-700 text-white font-medium transition-colors cursor-pointer whitespace-nowrap"
            >
              清空系统回收站
            </button>
          )}
          {selectedIds.length > 0 && (
            <button
              type="button"
              onClick={() => onRestoreFromTrash(selectedIds)}
              className="flex items-center gap-1.5 px-3 py-1 rounded-[6px] bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-800 dark:text-neutral-100 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer whitespace-nowrap"
            >
              <RotateCcw className="w-3.5 h-3.5" />
              <span>还原所选</span>
            </button>
          )}
          {items.length > 0 && (
            <button
              type="button"
              onClick={onEmptyTrash}
              className="px-3 py-1 rounded-[6px] bg-rose-600 hover:bg-rose-700 text-white font-medium transition-colors cursor-pointer whitespace-nowrap"
            >
              清倒废纸篓
            </button>
          )}
        </div>
      </div>
    ) : null;

  // ================= 1. LIST VIEW =================
  if (viewMode === 'list') {
    const SortArrow = ({ field }: { field: SortField }) => {
      if (sortField !== field) return null;
      return sortDirection === 'asc' ? (
        <ArrowUp className="w-3 h-3 inline ml-1 opacity-75" />
      ) : (
        <ArrowDown className="w-3 h-3 inline ml-1 opacity-75" />
      );
    };

    const renderListRow = (node: FileNode, depth = 0) => {
      const selected = selectedSet.has(node.id);
      const isExpanded = !!expandedFolderIds[node.id];
      const vol = volumes.find((v) => v.id === node.volumeId);
      const folderAddress = getNodeAddress(node);
      const folderKey = getStorageAddressKey(folderAddress, isVolumePosix(node.volumeId));
      const isFolderLoading = Boolean(expandedFolderLoading?.[folderKey]);
      const folderError = expandedFolderErrors?.[folderKey];
      const isFolderLoaded = Boolean(isDemoMode || loadedFolderKeys?.[folderKey]);
      const children =
        node.kind === 'folder' && isExpanded && !isTrashView
          ? allFiles
              .filter((f) => f.parentId === node.id && !f.trashed)
              .sort((a, b) => {
                if (a.kind === 'folder' && b.kind !== 'folder') return -1;
                if (a.kind !== 'folder' && b.kind === 'folder') return 1;
                return a.name.localeCompare(b.name, 'zh-CN');
              })
          : [];

      const isDragOver = dragOverFolderId === node.id;

      const protocolCell =
        vol?.category === 'nfs'
          ? `${formatPosixMode(node.posixMode, node.kind === 'folder', node.kind === 'symlink')} · ${node.uid ?? '--'}:${node.gid ?? '--'}`
          : vol?.category === 'cloud'
            ? `${vol.fileSystem === '云盘' ? vol.fileSystem : (vol.cloudConfig?.provider ?? '云盘')} · ${node.cloudStatus ?? '已同步'}`
            : getVolumeCategoryLabel(vol);

      return (
        <React.Fragment key={node.id}>
          <tr
            data-file-id={node.id}
            tabIndex={-1}
            aria-selected={selected}
            draggable={!isTrashView && renamingId !== node.id}
            onDragStart={(e) => handleDragStart(e, node)}
            onDragEnd={handleDragEnd}
            onDragOver={(e) => {
              if (node.kind === 'folder' && !isTrashView) {
                e.preventDefault();
                e.stopPropagation();
                setDragOverCanvas(false);
                setDragOverFolderId(node.id);
              }
            }}
            onDragLeave={(e) => {
              if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                setDragOverFolderId((prev) => (prev === node.id ? null : prev));
              }
            }}
            onDrop={(e) => {
              if (node.kind !== 'folder' || isTrashView) return;
              e.preventDefault();
              e.stopPropagation();
              setDragOverFolderId(null);
              setDragOverCanvas(false);
              const ids = extractDraggedIds(e);
              if (ids.length > 0) onDropOnFolder(folderAddress, ids);
              onDragEndIds();
            }}
            onClick={(e) => handleRowClick(e, node)}
            onDoubleClick={(e) => {
              e.stopPropagation();
              onOpenNode(node);
            }}
            onContextMenu={(e) => openItemMenu(e, node.id)}
            className={`h-[36px] text-[13px] transition-colors cursor-default select-none ${
              isDragOver
                ? 'bg-[#007AFF]/18 ring-1 ring-inset ring-[#007AFF]'
                : selected
                  ? 'bg-[#007AFF] dark:bg-[#0A84FF] text-white'
                  : 'odd:bg-white even:bg-[#F9FAFB] dark:odd:bg-[#141517] dark:even:bg-[#18191C] text-neutral-800 dark:text-neutral-200 hover:bg-neutral-100/90 dark:hover:bg-white/[0.05]'
            }`}
          >
            {/* Name */}
            <td className="pl-3 pr-3 py-1 overflow-hidden">
              <div
                className="flex items-center gap-2 min-w-0"
                style={{ paddingLeft: `${depth * 18}px` }}
              >
                {node.kind === 'folder' && !isTrashView ? (
                  <button
                    type="button"
                    aria-label={isExpanded ? `收起 ${node.name}` : `展开 ${node.name}`}
                    aria-expanded={isExpanded}
                    onClick={(e) => {
                      e.stopPropagation();
                      const nextExpanded = !isExpanded;
                      setExpandedFolderIds((prev) => ({
                        ...prev,
                        [node.id]: nextExpanded,
                      }));
                      if (nextExpanded) {
                        onExpandFolder?.(folderAddress);
                      }
                    }}
                    className={`w-4 h-4 shrink-0 flex items-center justify-center rounded cursor-pointer ${
                      selected
                        ? 'text-white/90 hover:bg-white/20'
                        : 'text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200'
                    }`}
                  >
                    {isExpanded && isFolderLoading ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : isExpanded ? (
                      <ChevronDown className="w-3.5 h-3.5" />
                    ) : (
                      <ChevronRight className="w-3.5 h-3.5" />
                    )}
                  </button>
                ) : (
                  <span className="w-4 shrink-0" />
                )}

                <FileIcon node={node} size="sm" showThumbnail={false} />

                {renamingId === node.id ? (
                  renderRenameInput(node)
                ) : (
                  <span className="truncate font-normal" title={node.name}>
                    {node.name}
                  </span>
                )}

                {node.kind === 'symlink' && node.symlinkTarget && (
                  <span
                    className={`text-[11px] font-mono truncate hidden xl:inline ${
                      selected ? 'text-white/80' : 'text-neutral-400 dark:text-neutral-500'
                    }`}
                  >
                    → {node.symlinkTarget}
                  </span>
                )}
              </div>
            </td>

            {/* Modified */}
            <td
              className={`px-3 py-1 whitespace-nowrap truncate font-mono-tabular text-[12px] hidden @[500px]:table-cell ${
                selected ? 'text-white/90' : 'text-neutral-500 dark:text-neutral-400'
              }`}
            >
              {formatDateTime(node.modifiedAt)}
            </td>

            {/* Size */}
            <td
              className={`px-3 py-1 whitespace-nowrap truncate text-right font-mono-tabular text-[12px] ${
                selected ? 'text-white/90' : 'text-neutral-500 dark:text-neutral-400'
              }`}
            >
              {node.kind === 'folder' ? '--' : formatBytes(node.sizeBytes)}
            </td>

            {/* Kind */}
            <td
              className={`px-3 py-1 whitespace-nowrap truncate text-[12px] hidden @[640px]:table-cell ${
                selected ? 'text-white/90' : 'text-neutral-500 dark:text-neutral-400'
              }`}
            >
              {node.kindLabel}
            </td>

            {/* Storage / POSIX */}
            <td
              className={`pl-3 pr-4 py-1 whitespace-nowrap truncate text-[12px] font-mono-tabular hidden @[840px]:table-cell ${
                selected ? 'text-white/90' : 'text-neutral-500 dark:text-neutral-400'
              }`}
            >
              {protocolCell}
            </td>
          </tr>

          {node.kind === 'folder' && isExpanded && !isTrashView && (
            <>
              {isFolderLoading && children.length === 0 ? (
                <tr
                  onClick={(e) => e.stopPropagation()}
                  className="h-[32px] text-[12px] text-neutral-400 dark:text-neutral-500 select-none"
                >
                  <td colSpan={listColumnCount} className="pl-3 pr-3 py-1">
                    <div
                      className="flex items-center gap-2"
                      style={{ paddingLeft: `${(depth + 1) * 18 + 20}px` }}
                    >
                      <Loader2 className="w-3.5 h-3.5 animate-spin shrink-0" />
                      <span>正在加载子目录...</span>
                    </div>
                  </td>
                </tr>
              ) : folderError ? (
                <tr
                  onClick={(e) => e.stopPropagation()}
                  className="h-[34px] text-[12px] text-rose-600 dark:text-rose-400 bg-rose-50/60 dark:bg-rose-500/[0.06] select-none"
                >
                  <td colSpan={listColumnCount} className="pl-3 pr-3 py-1">
                    <div
                      className="flex items-center gap-2 min-w-0"
                      style={{ paddingLeft: `${(depth + 1) * 18 + 20}px` }}
                    >
                      {folderError.code === 'PERMISSION_DENIED' ? (
                        <ShieldAlert className="w-3.5 h-3.5 shrink-0" />
                      ) : folderError.code === 'VOLUME_NOT_MOUNTED' ||
                        folderError.code === 'NETWORK_UNREACHABLE' ||
                        folderError.code === 'NETWORK_TIMEOUT' ? (
                        <WifiOff className="w-3.5 h-3.5 shrink-0" />
                      ) : (
                        <AlertCircle className="w-3.5 h-3.5 shrink-0" />
                      )}
                      <span className="truncate">{folderError.message}</span>
                      {onExpandFolder && (
                        <button
                          type="button"
                          onClick={(e) => {
                            e.stopPropagation();
                            onExpandFolder(folderAddress, { force: true });
                          }}
                          className="ml-1 inline-flex items-center gap-1 px-2 py-0.5 rounded bg-white dark:bg-white/[0.08] border border-rose-200 dark:border-rose-400/30 text-[11.5px] font-medium text-rose-700 dark:text-rose-300 hover:bg-rose-50 dark:hover:bg-rose-500/20 transition-colors cursor-pointer shrink-0"
                        >
                          <RefreshCw className="w-3 h-3" />
                          <span>重试</span>
                        </button>
                      )}
                    </div>
                  </td>
                </tr>
              ) : children.length > 0 ? (
                children.map((child) => renderListRow(child, depth + 1))
              ) : isFolderLoaded ? (
                <tr
                  onClick={(e) => e.stopPropagation()}
                  className="h-[32px] text-[12px] text-neutral-400 dark:text-neutral-500 italic select-none"
                >
                  <td colSpan={listColumnCount} className="pl-3 pr-3 py-1">
                    <div
                      className="flex items-center gap-2"
                      style={{ paddingLeft: `${(depth + 1) * 18 + 20}px` }}
                    >
                      <span>空文件夹</span>
                    </div>
                  </td>
                </tr>
              ) : null}
            </>
          )}
        </React.Fragment>
      );
    };

    return (
      <div className="flex-1 min-w-0 flex flex-col min-h-0 bg-white dark:bg-[#141517]">
        {TrashBanner}
        <div
          ref={selectionRoot}
          onMouseDown={handleCanvasMouseDown}
          onClick={handleCanvasClick}
          onContextMenu={(e) => onContextMenu(e, null)}
          onDragOver={handleCanvasDragOver}
          onDragLeave={handleCanvasDragLeave}
          onDrop={handleCanvasDrop}
          className={`@container relative flex-1 min-w-0 overflow-auto pb-28 transition-colors ${
            dragOverCanvas && !dragOverFolderId
              ? 'bg-[#007AFF]/[0.035] ring-2 ring-inset ring-[#007AFF]/45'
              : ''
          }`}
        >
          <table ref={observeListTable} className="w-full min-w-[340px] table-fixed border-collapse text-left">
            <thead
              onClick={(e) => e.stopPropagation()}
              className="sticky top-0 z-10 bg-[#F8F9FA]/95 dark:bg-[#1B1C20]/95 backdrop-blur-md border-b border-neutral-200/90 dark:border-white/[0.08] text-[11.5px] font-medium text-neutral-500 dark:text-neutral-400 select-none"
            >
              <tr>
                <th
                  onClick={() => onSortChange('name')}
                  className={`pl-10 pr-3 py-2 font-medium cursor-pointer hover:text-neutral-900 dark:hover:text-white transition-colors ${
                    sortField === 'name' ? 'text-neutral-900 dark:text-white' : ''
                  }`}
                >
                  <span className="inline-flex items-center">
                    名称
                    <SortArrow field="name" />
                  </span>
                </th>
                <th
                  onClick={() => onSortChange('modifiedAt')}
                  className={`px-3 py-2 font-medium hidden @[500px]:table-cell w-[148px] cursor-pointer hover:text-neutral-900 dark:hover:text-white transition-colors ${
                    sortField === 'modifiedAt' ? 'text-neutral-900 dark:text-white' : ''
                  }`}
                >
                  <span className="inline-flex items-center">
                    修改日期
                    <SortArrow field="modifiedAt" />
                  </span>
                </th>
                <th
                  onClick={() => onSortChange('size')}
                  className={`px-3 py-2 font-medium text-right w-[92px] cursor-pointer hover:text-neutral-900 dark:hover:text-white transition-colors ${
                    sortField === 'size' ? 'text-neutral-900 dark:text-white' : ''
                  }`}
                >
                  <span className="inline-flex items-center justify-end">
                    大小
                    <SortArrow field="size" />
                  </span>
                </th>
                <th
                  onClick={() => onSortChange('kind')}
                  className={`px-3 py-2 font-medium hidden @[640px]:table-cell w-[124px] cursor-pointer hover:text-neutral-900 dark:hover:text-white transition-colors ${
                    sortField === 'kind' ? 'text-neutral-900 dark:text-white' : ''
                  }`}
                >
                  <span className="inline-flex items-center">
                    种类
                    <SortArrow field="kind" />
                  </span>
                </th>
                <th className="pl-3 pr-4 py-2 font-medium hidden @[840px]:table-cell w-[196px]">
                  存储 / 权限
                </th>
              </tr>
            </thead>
            <tbody>{items.map((node) => renderListRow(node, 0))}</tbody>
          </table>

          {marquee}
          {CanvasDropIndicator}
        </div>
      </div>
    );
  }

  // ================= 2. ICON GRID VIEW =================
  if (viewMode === 'icons') {
    return (
      <div className="flex-1 min-w-0 flex flex-col min-h-0 bg-white dark:bg-[#141517]">
        {TrashBanner}
        <div
          ref={selectionRoot}
          onMouseDown={handleCanvasMouseDown}
          onClick={handleCanvasClick}
          onContextMenu={(e) => onContextMenu(e, null)}
          onDragOver={handleCanvasDragOver}
          onDragLeave={handleCanvasDragLeave}
          onDrop={handleCanvasDrop}
          className={`relative flex-1 overflow-auto p-5 pb-28 transition-colors ${
            dragOverCanvas && !dragOverFolderId
              ? 'bg-[#007AFF]/[0.035] ring-2 ring-inset ring-[#007AFF]/45'
              : ''
          }`}
        >
          <div role="listbox" aria-label="图标" aria-multiselectable="true" className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 xl:grid-cols-6 2xl:grid-cols-7 gap-3">
            {items.map((node) => {
              const selected = selectedSet.has(node.id);
              const isDragOver = dragOverFolderId === node.id;
              return (
                <div
                  key={node.id}
                  data-file-id={node.id}
                  tabIndex={-1}
                  role="option"
                  aria-selected={selected}
                  draggable={!isTrashView && renamingId !== node.id}
                  onDragStart={(e) => handleDragStart(e, node)}
                  onDragEnd={handleDragEnd}
                  onDragOver={(e) => {
                    if (node.kind === 'folder' && !isTrashView) {
                      e.preventDefault();
                      e.stopPropagation();
                      setDragOverCanvas(false);
                      setDragOverFolderId(node.id);
                    }
                  }}
                  onDragLeave={(e) => {
                    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                      setDragOverFolderId((prev) => (prev === node.id ? null : prev));
                    }
                  }}
                  onDrop={(e) => {
                    if (node.kind !== 'folder' || isTrashView) return;
                    e.preventDefault();
                    e.stopPropagation();
                    setDragOverFolderId(null);
                    setDragOverCanvas(false);
                    const ids = extractDraggedIds(e);
                    if (ids.length > 0) onDropOnFolder(getNodeAddress(node), ids);
                    onDragEndIds();
                  }}
                  onClick={(e) => handleRowClick(e, node)}
                  onDoubleClick={(e) => {
                    e.stopPropagation();
                    onOpenNode(node);
                  }}
                  onContextMenu={(e) => openItemMenu(e, node.id)}
                  className={`group flex flex-col items-center p-3 rounded-[10px] transition-colors cursor-default select-none ${
                    isDragOver
                      ? 'bg-[#007AFF]/15 ring-1 ring-[#007AFF]'
                      : selected
                        ? 'bg-black/[0.06] dark:bg-white/[0.09]'
                        : 'hover:bg-black/[0.03] dark:hover:bg-white/[0.04]'
                  }`}
                >
                  <div className="h-[74px] flex items-center justify-center mb-2">
                    <FileIcon node={node} size="lg" volume={volumes.find((v) => v.id === node.volumeId)} />
                  </div>

                  {renamingId === node.id ? (
                    renderRenameInput(node)
                  ) : (
                    <div
                      className={`max-w-full px-1.5 py-0.5 rounded-[5px] text-[12.5px] leading-snug text-center line-clamp-2 break-all ${
                        selected
                          ? 'bg-[#007AFF] dark:bg-[#0A84FF] text-white font-medium'
                          : 'text-neutral-800 dark:text-neutral-200'
                      }`}
                    >
                      {node.name}
                    </div>
                  )}

                  <div className="mt-1 flex items-center justify-center gap-1.5 text-[11px] text-neutral-400 dark:text-neutral-500 tabular-nums">
                    <span>
                      {node.kind === 'folder' ? node.kindLabel : formatBytes(node.sizeBytes)}
                    </span>
                  </div>
                </div>
              );
            })}
          </div>

          {marquee}
          {CanvasDropIndicator}
        </div>
      </div>
    );
  }

  // ================= 3. MILLER COLUMNS VIEW =================
  if (viewMode === 'columns') {
    type ColumnSpec = {
      id: string;
      address: StorageAddress | null;
      entries: FileNode[];
      activeId: string | null;
    };

    const columns: ColumnSpec[] = [];

    if (activeLocation.type === 'folder' && !isSearching) {
      const compare = compareFiles(sortField, sortDirection);
      const childrenOf = (parentId: string) =>
        allFiles.filter((f) => f.parentId === parentId && !f.trashed).sort(compare);
      const addr = activeLocation.address;
      const preserveBackslashes = isVolumePosix(addr.volumeId);
      const segments = getStoragePathSegments(addr.path, preserveBackslashes);
      const chainAddresses: StorageAddress[] = [{ volumeId: addr.volumeId, path: STORAGE_ROOT_PATH }];
      let runningPath = STORAGE_ROOT_PATH;
      for (const seg of segments) {
        runningPath = runningPath === STORAGE_ROOT_PATH ? `/${seg}` : `${runningPath}/${seg}`;
        chainAddresses.push({ volumeId: addr.volumeId, path: runningPath });
      }

      chainAddresses.forEach((colAddr, idx) => {
        const colKey = getStorageAddressKey(colAddr, preserveBackslashes);
        const nextColKey =
          idx + 1 < chainAddresses.length
            ? getStorageAddressKey(chainAddresses[idx + 1], preserveBackslashes)
            : null;
        const isLastCol = idx === chainAddresses.length - 1;
        columns.push({
          id: colKey,
          address: colAddr,
          entries: isLastCol ? items : childrenOf(colKey),
          activeId: isLastCol ? selectedIds[0] ?? null : nextColKey,
        });
      });

      const selNode = selectedIds.length === 1 ? items.find((f) => f.id === selectedIds[0]) : undefined;
      if (selNode?.kind === 'folder') {
        columns.push({
          id: selNode.id,
          address: getNodeAddress(selNode),
          entries: childrenOf(selNode.id),
          activeId: null,
        });
      }
    } else {
      columns.push({
        id: 'virtual-col',
        address: null,
        entries: items,
        activeId: selectedIds[0] ?? null,
      });
    }

    const previewNode =
      selectedIds.length === 1
        ? items.find((f) => f.id === selectedIds[0] && f.kind !== 'folder') ??
          allFiles.find((f) => f.id === selectedIds[0] && f.kind !== 'folder')
        : undefined;

    return (
      <div className="flex-1 min-w-0 flex flex-col min-h-0 bg-white dark:bg-[#141517]">
        {TrashBanner}
        <div
          ref={columnsContainerRef}
          className="flex-1 min-w-0 flex overflow-x-auto overflow-y-hidden divide-x divide-neutral-200/85 dark:divide-white/[0.08]"
          onContextMenu={(e) => onContextMenu(e, null)}
        >
          {columns.map((col, colIdx) => {
            const isColDragOver = col.address !== null && dragOverColumnId === col.id;
            const adjacentAddress = col.id !== activeFolderKey ? col.address : null;
            const columnError = adjacentAddress ? expandedFolderErrors?.[col.id] : undefined;
            const columnLoading = adjacentAddress && (
              expandedFolderLoading?.[col.id] ||
              (!columnError && loadedFolderKeys && !loadedFolderKeys[col.id])
            );
            return (
              <div
                key={`${col.id}-${colIdx}`}
                data-column-id={col.id}
                ref={adjacentAddress ? undefined : selectionRoot}
                onMouseDown={(e) => handleCanvasMouseDown(e, adjacentAddress)}
                onClick={(e) => {
                  if (!(e.target as Element).closest('button')) handleCanvasClick();
                }}
                onContextMenu={(e) => {
                  e.stopPropagation();
                  if (adjacentAddress) onNavigateFolder(adjacentAddress);
                  onContextMenu(e, null);
                }}
                onDragOver={(e) => {
                  if (!col.address || isTrashView) return;
                  e.preventDefault();
                  e.dataTransfer.dropEffect = 'move';
                  if (!dragOverFolderId) setDragOverColumnId(col.id);
                }}
                onDragLeave={(e) => {
                  if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                    setDragOverColumnId((prev) => (prev === col.id ? null : prev));
                  }
                }}
                onDrop={(e) => {
                  if (!col.address || isTrashView) return;
                  e.preventDefault();
                  e.stopPropagation();
                  setDragOverColumnId(null);
                  setDragOverFolderId(null);
                  const ids = extractDraggedIds(e);
                  if (ids.length > 0) onDropOnFolder(col.address, ids);
                  onDragEndIds();
                }}
                className={`relative w-[248px] shrink-0 h-full overflow-y-auto py-1.5 px-1.5 transition-colors ${
                  isColDragOver && !dragOverFolderId
                    ? 'bg-[#007AFF]/[0.05] ring-2 ring-inset ring-[#007AFF]/45'
                    : 'bg-white dark:bg-[#141517]'
                }`}
              >
                {marqueeColumn === col.id && marquee}
                {columnLoading ? (
                  <div role="status" className="flex items-center justify-center gap-2 p-4 text-[12px] text-neutral-500 dark:text-neutral-400">
                    <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    正在加载子目录...
                  </div>
                ) : columnError ? (
                  <div role="alert" className="flex flex-col items-center gap-2 p-4 text-center text-[12px] text-rose-600 dark:text-rose-400">
                    {columnError.code === 'PERMISSION_DENIED' ? <ShieldAlert size={18} /> : <AlertCircle size={18} />}
                    <span className="max-w-full break-words">{columnError.message}</span>
                    {onExpandFolder && adjacentAddress && (
                      <button
                        type="button"
                        onClick={() => onExpandFolder(adjacentAddress, { force: true })}
                        className="inline-flex items-center gap-1 px-2 py-1 rounded border border-current cursor-pointer"
                      >
                        <RefreshCw className="w-3 h-3" />
                        重试
                      </button>
                    )}
                  </div>
                ) : col.entries.length === 0 ? (
                  <div className="h-full flex items-center justify-center text-[12px] text-neutral-400 dark:text-neutral-500">
                    空文件夹
                  </div>
                ) : (
                  <div role="listbox" aria-label="分栏" aria-multiselectable="true" className="space-y-0.5 pb-16">
                    {col.entries.map((entry) => {
                      const isActive = col.activeId === entry.id;
                      const isPrimarySelected = selectedSet.has(entry.id);
                      const isEntryDragOver = dragOverFolderId === entry.id;
                      return (
                        <div
                          key={entry.id}
                          data-file-id={entry.id}
                          tabIndex={-1}
                          role="option"
                          aria-selected={isPrimarySelected}
                          draggable={!isTrashView && renamingId !== entry.id}
                          onDragStart={(e) => handleDragStart(e, entry)}
                          onDragEnd={handleDragEnd}
                          onDragOver={(e) => {
                            if (entry.kind === 'folder' && !isTrashView) {
                              e.preventDefault();
                              e.stopPropagation();
                              setDragOverColumnId(null);
                              setDragOverFolderId(entry.id);
                            }
                          }}
                          onDragLeave={(e) => {
                            if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                              setDragOverFolderId((prev) => (prev === entry.id ? null : prev));
                            }
                          }}
                          onDrop={(e) => {
                            if (entry.kind !== 'folder' || isTrashView) return;
                            e.preventDefault();
                            e.stopPropagation();
                            setDragOverFolderId(null);
                            setDragOverColumnId(null);
                            const ids = extractDraggedIds(e);
                            if (ids.length > 0) onDropOnFolder(getNodeAddress(entry), ids);
                            onDragEndIds();
                          }}
                          onClick={(e) => {
                            e.stopPropagation();
                            if (adjacentAddress) {
                              // Promote only the containing directory. Never combine
                              // entries from an ancestor with the active selection.
                              onNavigateFolder(adjacentAddress);
                              onSelect([entry.id]);
                            } else if (isSearching && entry.kind === 'folder' && activeLocation.type === 'folder' &&
                              !e.ctrlKey && !e.metaKey && !e.shiftKey) {
                              onNavigateFolder(getNodeAddress(entry));
                            } else {
                              handleRowClick(e, entry);
                            }
                          }}
                          onDoubleClick={(e) => {
                            e.stopPropagation();
                            onOpenNode(entry);
                          }}
                          onContextMenu={(e) => {
                            if (adjacentAddress) onNavigateFolder(adjacentAddress);
                            openItemMenu(e, entry.id);
                          }}
                          className={`flex items-center gap-2 px-2 py-[6px] rounded-[6px] text-[13px] transition-colors cursor-default select-none ${
                            isEntryDragOver
                              ? 'bg-[#007AFF]/18 ring-1 ring-[#007AFF]'
                              : isPrimarySelected
                                ? 'bg-[#007AFF] dark:bg-[#0A84FF] text-white'
                                : isActive
                                  ? 'bg-black/[0.08] dark:bg-white/[0.12] text-neutral-900 dark:text-white font-medium'
                                  : 'text-neutral-800 dark:text-neutral-200 hover:bg-black/[0.04] dark:hover:bg-white/[0.05]'
                          }`}
                        >
                          <FileIcon node={entry} size="sm" showThumbnail={false} />
                          {renamingId === entry.id ? (
                            renderRenameInput(entry)
                          ) : (
                            <span className="truncate flex-1">{entry.name}</span>
                          )}
                          {entry.kind === 'folder' && (
                            <ChevronRight
                              className={`w-3.5 h-3.5 shrink-0 ${
                                isPrimarySelected ? 'text-white/85' : 'text-neutral-400'
                              }`}
                            />
                          )}
                        </div>
                      );
                    })}
                  </div>
                )}
              </div>
            );
          })}

          {/* Rightmost Preview Column in Miller Columns View */}
          {previewNode && (
            <div className="w-[310px] shrink-0 h-full overflow-y-auto p-5 bg-[#FAFAFB] dark:bg-[#18191D] flex flex-col">
              <div className="flex flex-col items-center text-center pb-4 border-b border-neutral-200/80 dark:border-white/[0.08]">
                <InlinePreview node={previewNode} volume={volumes.find((v) => v.id === previewNode.volumeId)} />

                <h3 className="text-[14px] font-semibold text-neutral-900 dark:text-white break-all">
                  {previewNode.name}
                </h3>
                <p className="mt-1 text-[12px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                  {previewNode.kindLabel} · {formatBytes(previewNode.sizeBytes)}
                </p>

                <button
                  type="button"
                  onClick={() => onQuickLook(previewNode)}
                  className="mt-3 flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12px] font-medium bg-white dark:bg-white/[0.08] border border-neutral-200 dark:border-white/[0.12] text-neutral-800 dark:text-neutral-100 hover:bg-neutral-100 dark:hover:bg-white/[0.14] transition-colors cursor-pointer"
                >
                  <Eye className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF]" />
                  <span>快速预览</span>
                </button>
              </div>

              <dl className="mt-4 space-y-2.5 text-[12px]">
                <div className="flex justify-between gap-3">
                  <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">修改日期</dt>
                  <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                    {formatDateTime(previewNode.modifiedAt)}
                  </dd>
                </div>
                <div className="flex justify-between gap-3">
                  <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">创建日期</dt>
                  <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                    {formatDateTime(previewNode.createdAt)}
                  </dd>
                </div>
                {previewNode.posixMode !== undefined && (
                  <div className="flex justify-between gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">NFS 权限</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                      {formatPosixMode(previewNode.posixMode, false, previewNode.kind === 'symlink')}
                    </dd>
                  </div>
                )}
                {previewNode.symlinkTarget && (
                  <div className="flex justify-between gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">链接目标</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200 font-mono text-right truncate">
                      {previewNode.symlinkTarget}
                    </dd>
                  </div>
                )}
              </dl>

            </div>
          )}
        </div>
      </div>
    );
  }

  // ================= 4. GALLERY VIEW =================
  const isPreviewContent = (target: EventTarget) =>
    target instanceof Element && target.closest('figure, pre, audio, video, img, svg, h2, input');
  const activeGalleryNode = items.find((i) => i.id === selection.focus) ?? items[0];

  return (
    <div className="flex-1 min-w-0 flex flex-col min-h-0 bg-white dark:bg-[#141517]">
      {TrashBanner}
      <div
        onDragOver={handleCanvasDragOver}
        onDragLeave={handleCanvasDragLeave}
        onDrop={handleCanvasDrop}
        className={`flex-1 min-w-0 min-h-0 flex flex-col items-center justify-center p-6 overflow-hidden transition-colors ${
          dragOverCanvas
            ? 'bg-[#007AFF]/[0.04] ring-2 ring-inset ring-[#007AFF]/45'
            : 'bg-[#F8F9FA] dark:bg-[#111214]'
        }`}
        onClick={(e) => {
          if (!isPreviewContent(e.target)) handleCanvasClick();
        }}
        onContextMenu={(e) => {
          if (activeGalleryNode && isPreviewContent(e.target)) {
            openItemMenu(e, activeGalleryNode.id);
          } else {
            onContextMenu(e, null);
          }
        }}
      >
        {activeGalleryNode && (
          <div className="w-full max-w-3xl h-full min-w-0 flex flex-col items-center justify-center">
            <InlinePreview node={activeGalleryNode} volume={volumes.find((v) => v.id === activeGalleryNode.volumeId)} gallery />

            <div className="mt-4 max-w-full flex flex-col items-center text-center">
              <div className="flex items-center gap-2 max-w-full">
                {renamingId === activeGalleryNode.id ? (
                  renderRenameInput(activeGalleryNode)
                ) : (
                  <h2 className="text-[15px] font-semibold text-neutral-900 dark:text-white break-all">
                    {activeGalleryNode.name}
                  </h2>
                )}
              </div>
              <div className="mt-1 flex items-center gap-2 text-[12px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                <span>{activeGalleryNode.kindLabel}</span>
                <span aria-hidden="true">·</span>
                <span>{formatBytes(activeGalleryNode.sizeBytes)}</span>
                <span aria-hidden="true">·</span>
                <span className="font-mono-tabular">
                  {formatDateTime(activeGalleryNode.modifiedAt)}
                </span>
                {activeGalleryNode.cloudStatus && (
                  <>
                    <span aria-hidden="true">·</span>
                    <span className="inline-flex items-center gap-1">
                      <Cloud className="w-3 h-3" />
                      {activeGalleryNode.cloudStatus}
                    </span>
                  </>
                )}
                {activeGalleryNode.symlinkTarget && (
                  <>
                    <span aria-hidden="true">·</span>
                    <span className="inline-flex items-center gap-1 font-mono">
                      <CornerUpRight className="w-3 h-3" />
                      {activeGalleryNode.symlinkTarget}
                    </span>
                  </>
                )}
              </div>
            </div>
          </div>
        )}
        {CanvasDropIndicator}
      </div>

      {/* Bottom Filmstrip */}
      <div ref={selectionRoot} onClick={handleCanvasClick} onContextMenu={(e) => onContextMenu(e, null)}
        className="h-[112px] shrink-0 px-4 py-2.5 bg-white dark:bg-[#18191D] border-t border-neutral-200/90 dark:border-white/[0.08] flex items-center gap-2.5 overflow-x-auto">
        {items.map((node) => {
          const selected = selectedSet.has(node.id);
          const dropTarget = node.kind === 'folder' && !isTrashView &&
            draggingIds.length > 0 && !draggingIds.includes(node.id);
          return (
            <button
              key={node.id}
              type="button"
              data-file-item="true"
              data-file-id={node.id}
              aria-pressed={selected}
              draggable={!isTrashView && renamingId !== node.id}
              onDragStart={(e) => handleDragStart(e, node)}
              onDragEnd={handleDragEnd}
              onDragOver={(e) => {
                if (!dropTarget) return;
                e.preventDefault();
                e.dataTransfer.dropEffect = 'move';
                setDragOverFolderId(node.id);
              }}
              onDragLeave={(e) => {
                if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setDragOverFolderId(null);
              }}
              onDrop={(e) => {
                e.preventDefault();
                if (!dropTarget) return;
                // Only transfer files from this window's current drag.
                onDropOnFolder(getNodeAddress(node), draggingIds);
                handleDragEnd();
              }}
              onClick={(e) => handleRowClick(e, node)}
              onDoubleClick={() => onOpenNode(node)}
              onContextMenu={(e) => openItemMenu(e, node.id)}
              className={`w-[96px] h-[88px] shrink-0 rounded-[9px] p-2 flex flex-col items-center justify-center gap-1.5 transition-all cursor-pointer ${
                dragOverFolderId === node.id
                  ? 'bg-[#007AFF]/20 ring-2 ring-inset ring-[#007AFF]'
                  : selected
                    ? 'bg-[#007AFF]/12 ring-2 ring-[#007AFF] dark:ring-[#0A84FF]'
                    : 'hover:bg-black/[0.04] dark:hover:bg-white/[0.06]'
              }`}
            >
              <div className="h-11 flex items-center justify-center">
                <FileIcon node={node} size="md" volume={volumes.find((v) => v.id === node.volumeId)} />
              </div>
              <span className="w-full text-[11px] truncate text-center text-neutral-700 dark:text-neutral-300">
                {node.name}
              </span>
            </button>
          );
        })}
      </div>
    </div>
  );
};
