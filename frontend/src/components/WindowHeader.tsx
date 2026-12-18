import React, { useState, useRef, useEffect } from 'react';
import {
  ChevronLeft,
  ChevronRight,
  ChevronDown,
  LayoutGrid,
  List,
  Columns3,
  GalleryHorizontal,
  ArrowUpDown,
  FolderPlus,
  FileText,
  FileCode2,
  FileSpreadsheet,
  FileJson,
  Presentation,
  Table,
  Search,
  PanelLeft,
  PanelRight,
  Settings,
  Plus,
  X,
  Minus,
  Square,
  Copy,
  ArrowDownUp,
  Eye,
  Check,
  HardDrive,
  Cloud,
  Server,
  Clock,
  Star,
  Trash2,
  Loader2,
  RefreshCw,
  ExternalLink,
  RotateCcw,
  Eraser,
} from 'lucide-react';
import {
  BreadcrumbItem,
  FinderTab,
  RecycleBinInfo,
  SortDirection,
  SortField,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  TransferTask,
  ViewMode,
} from '../types';
import { Tooltip } from './Tooltip';
import { formatUpdateVersionForDisplay } from '../utils/updates';
import { AddressInput } from './AddressInput';
import { NEW_FILE_TEMPLATES, NewFileTemplate } from '../utils/newFileTemplates';

interface WindowHeaderProps {
  title: string;
  breadcrumbs: BreadcrumbItem[];
  activeLocation: SpecialLocation;
  addressEditing: boolean;
  addressValue: string;
  onAddressEditingChange: (open: boolean) => void;
  onResolveAddress: (value: string) => Promise<StorageAddress>;
  hasRecents: boolean;
  onClearRecents: () => void;
  volume?: StorageVolume;
  canGoBack: boolean;
  canGoForward: boolean;
  viewMode: ViewMode;
  sortField: SortField;
  sortDirection: SortDirection;
  searchQuery: string;
  searchOpen: boolean;
  searchLoading?: boolean;
  searchScope?: 'current' | 'all';
  sidebarCollapsed?: boolean;
  inspectorOpen: boolean;
  settingsOpen?: boolean;
  updateAvailableVersion?: string | null;
  isDesktopHost: boolean;
  isDemoMode?: boolean;
  isMaximized: boolean;
  hasSelection: boolean;
  canCreateFolder: boolean;
  refreshing?: boolean;
  explorerDisabledReason?: string;
  trashCount?: number;
  recycleBinInfo?: RecycleBinInfo | null;
  trashLoading?: boolean;
  trashError?: string | null;
  hasTrashSelection?: boolean;
  onRestoreFromTrash?: () => void;
  onDeleteFromTrash?: () => void;
  onEmptyTrash?: () => void;
  tabs: FinderTab[];
  activeTabId: string;
  getTabTitle: (tab: FinderTab) => string;
  transfers: TransferTask[];
  transferPopoverOpen: boolean;
  draggingIds: string[];
  onGoBack: () => void;
  onGoForward: () => void;
  onNavigateFolder: (address: StorageAddress) => void;
  onDropOnFolder: (targetAddress: StorageAddress, draggedIds: string[]) => void;
  onViewModeChange: (mode: ViewMode) => void;
  onSortChange: (field: SortField) => void;
  onSearchChange: (q: string) => void;
  onSearchOpenChange: (open: boolean) => void;
  onSearchScopeChange?: (scope: 'current' | 'all') => void;
  onRefresh: () => void;
  onOpenInSystemExplorer: () => void;
  onNewFolder: () => void;
  onNewFile: (template?: NewFileTemplate) => void;
  onQuickLook: () => void;
  onToggleSidebar?: () => void;
  onToggleInspector: () => void;
  onOpenSettings?: () => void;
  minimizeButtonTooltip?: string;
  closeButtonTooltip?: string;
  onMinimizeWindow: () => void;
  onToggleMaximize: () => void;
  onCloseWindow: () => void;
  onStartWindowDrag: () => void;
  onSelectTab: (id: string) => void;
  onCloseTab: (id: string) => void;
  onNewTab: () => void;
  onToggleTransferPopover: () => void;
}

function renderTemplateIcon(id: string) {
  switch (id) {
    case 'docx':
      return <FileText className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />;
    case 'xlsx':
      return <FileSpreadsheet className="w-3.5 h-3.5 shrink-0 text-emerald-600 dark:text-emerald-400 group-hover/item:text-white" />;
    case 'pptx':
      return <Presentation className="w-3.5 h-3.5 shrink-0 text-orange-500 dark:text-orange-400 group-hover/item:text-white" />;
    case 'json':
      return <FileJson className="w-3.5 h-3.5 shrink-0 text-amber-600 dark:text-amber-400 group-hover/item:text-white" />;
    case 'csv':
      return <Table className="w-3.5 h-3.5 shrink-0 text-teal-600 dark:text-teal-400 group-hover/item:text-white" />;
    case 'html':
    case 'yaml':
    case 'py':
      return <FileCode2 className="w-3.5 h-3.5 shrink-0 text-indigo-500 dark:text-indigo-400 group-hover/item:text-white" />;
    default:
      return <FileText className="w-3.5 h-3.5 shrink-0 text-neutral-500 dark:text-neutral-400 group-hover/item:text-white" />;
  }
}

export const WindowHeader: React.FC<WindowHeaderProps> = ({
  title,
  breadcrumbs,
  activeLocation,
  addressEditing,
  addressValue,
  onAddressEditingChange,
  onResolveAddress,
  hasRecents,
  onClearRecents,
  volume,
  canGoBack,
  canGoForward,
  viewMode,
  sortField,
  sortDirection,
  searchQuery,
  searchOpen,
  searchLoading = false,
  searchScope = 'current',
  sidebarCollapsed = false,
  inspectorOpen,
  settingsOpen = false,
  updateAvailableVersion = null,
  isDesktopHost,
  isDemoMode = false,
  isMaximized,
  hasSelection,
  canCreateFolder,
  refreshing = false,
  explorerDisabledReason,
  trashCount = 0,
  recycleBinInfo = null,
  trashLoading = false,
  trashError = null,
  hasTrashSelection = false,
  onRestoreFromTrash,
  onDeleteFromTrash,
  onEmptyTrash,
  tabs,
  activeTabId,
  getTabTitle,
  transfers,
  transferPopoverOpen,
  draggingIds,
  onGoBack,
  onGoForward,
  onNavigateFolder,
  onDropOnFolder,
  onViewModeChange,
  onSortChange,
  onSearchChange,
  onSearchOpenChange,
  onSearchScopeChange,
  onRefresh,
  onOpenInSystemExplorer,
  onNewFolder,
  onNewFile,
  onQuickLook,
  onToggleSidebar,
  onToggleInspector,
  onOpenSettings,
  minimizeButtonTooltip,
  closeButtonTooltip,
  onMinimizeWindow,
  onToggleMaximize,
  onCloseWindow,
  onStartWindowDrag,
  onSelectTab,
  onCloseTab,
  onNewTab,
  onToggleTransferPopover,
}) => {
  const [viewMenuOpen, setViewMenuOpen] = useState(false);
  const [sortMenuOpen, setSortMenuOpen] = useState(false);
  const [newMenuOpen, setNewMenuOpen] = useState(false);
  const [dragOverCrumbId, setDragOverCrumbId] = useState<string | null>(null);
  const viewMenuRef = useRef<HTMLDivElement>(null);
  const sortRef = useRef<HTMLDivElement>(null);
  const newMenuRef = useRef<HTMLDivElement>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const springTimerRef = useRef<number | null>(null);

  const isTrashLocation = activeLocation.type === 'trash' && !searchQuery.trim();
  const isDesktopTrash = isTrashLocation && !isDemoMode;
  const trashSelectionDisabled = Boolean(trashLoading || trashError || !hasTrashSelection);
  const effectiveTrashCount = isDemoMode ? trashCount : (recycleBinInfo?.itemCount ?? 0);
  const canEmptyTrash = effectiveTrashCount > 0 && Boolean(onEmptyTrash);

  const clearSpringTimer = () => {
    if (springTimerRef.current !== null) {
      window.clearTimeout(springTimerRef.current);
      springTimerRef.current = null;
    }
  };

  useEffect(() => {
    if (draggingIds.length === 0) {
      clearSpringTimer();
      setDragOverCrumbId(null);
    }
  }, [draggingIds]);

  useEffect(() => {
    return () => clearSpringTimer();
  }, []);

  useEffect(() => {
    if (!canCreateFolder) {
      setNewMenuOpen(false);
    }
  }, [canCreateFolder]);

  useEffect(() => {
    const handleClickOutside = (e: MouseEvent) => {
      if (viewMenuRef.current && !viewMenuRef.current.contains(e.target as Node)) {
        setViewMenuOpen(false);
      }
      if (sortRef.current && !sortRef.current.contains(e.target as Node)) {
        setSortMenuOpen(false);
      }
      if (newMenuRef.current && !newMenuRef.current.contains(e.target as Node)) {
        setNewMenuOpen(false);
      }
    };
    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, []);

  const isSearchExpanded = searchOpen && !addressEditing;

  useEffect(() => {
    if (isSearchExpanded) {
      setViewMenuOpen(false);
      setSortMenuOpen(false);
      setNewMenuOpen(false);
      const timer = window.setTimeout(() => searchInputRef.current?.focus(), 20);
      return () => window.clearTimeout(timer);
    }
  }, [isSearchExpanded]);

  useEffect(() => {
    if (!viewMenuOpen && !sortMenuOpen && !newMenuOpen) return;
    // Keep menu shortcuts and Escape from falling through to the file selection.
    const handleMenuKey = (event: KeyboardEvent) => {
      event.stopPropagation();
      if (event.key === 'Escape') {
        setViewMenuOpen(false);
        setSortMenuOpen(false);
        setNewMenuOpen(false);
      }
    };
    document.addEventListener('keydown', handleMenuKey);
    return () => document.removeEventListener('keydown', handleMenuKey);
  }, [viewMenuOpen, sortMenuOpen, newMenuOpen]);

  const runningTransfers = transfers.filter((t) => t.status === 'running').length;

  const viewOptions: { mode: ViewMode; label: string; icon: React.ReactNode }[] = [
    { mode: 'icons', label: '图标', icon: <LayoutGrid className="w-3.5 h-3.5" /> },
    { mode: 'list', label: '列表', icon: <List className="w-3.5 h-3.5" /> },
    { mode: 'columns', label: '分栏', icon: <Columns3 className="w-3.5 h-3.5" /> },
    { mode: 'gallery', label: '画廊', icon: <GalleryHorizontal className="w-3.5 h-3.5" /> },
  ];

  const currentViewOption =
    viewOptions.find((v) => v.mode === viewMode) ?? viewOptions[1];

  const sortOptions: { field: SortField; label: string }[] = [
    { field: 'name', label: '名称' },
    { field: 'modifiedAt', label: '修改日期' },
    { field: 'size', label: '大小' },
    { field: 'kind', label: '种类' },
  ];

  const docTemplates = NEW_FILE_TEMPLATES.filter((t) => t.group === 'document');
  const codeTemplates = NEW_FILE_TEMPLATES.filter((t) => t.group === 'code');

  const renderLocationLeadingIcon = () => {
    if (activeLocation.type === 'recents') {
      return <Clock className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />;
    }
    if (activeLocation.type === 'favorites') {
      return <Star className="w-3.5 h-3.5 shrink-0 text-amber-500" />;
    }
    if (activeLocation.type === 'trash') {
      return <Trash2 className="w-3.5 h-3.5 shrink-0 text-neutral-500" />;
    }
    if (volume?.category === 'nfs') {
      return <Server className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />;
    }
    if (volume?.category === 'cloud') {
      return <Cloud className="w-3.5 h-3.5 shrink-0 text-sky-500 dark:text-sky-400" />;
    }
    return <HardDrive className="w-3.5 h-3.5 shrink-0 text-neutral-500 dark:text-neutral-400" />;
  };

  const trashStatusLabel = isTrashLocation
    ? isDemoMode
      ? trashCount > 0
        ? `废纸篓中有 ${trashCount} 个项目`
        : '废纸篓是空的'
      : trashLoading
        ? '正在读取回收站…'
        : !recycleBinInfo?.supported
          ? null
          : effectiveTrashCount > 0
            ? `Windows 系统回收站中有 ${effectiveTrashCount} 个项目`
            : 'Windows 系统回收站是空的'
    : null;

  return (
    <header className="relative z-40 shrink-0 bg-[#F8F9FA]/95 dark:bg-[#232428]/95 glass:bg-white/[0.15] glass:backdrop-blur-2xl glass:backdrop-saturate-200 backdrop-blur-xl border-b border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] select-none">
      {/* Row 1 (Top): Multi-Tab Strip + Native Windows 11 Window Caption Controls */}
      <div
        onMouseDown={(e) => {
          if (e.button !== 0 || e.detail > 1) return;
          const target = e.target as HTMLElement | null;
          if (target?.closest('button, [role="tab"], input, a, [data-no-drag="true"]')) {
            return;
          }
          onStartWindowDrag();
        }}
        onDoubleClick={(e) => {
          const target = e.target as HTMLElement | null;
          if (target?.closest('button, [role="tab"], input, a, [data-no-drag="true"]')) {
            return;
          }
          onToggleMaximize();
        }}
        className="h-[38px] pl-2 pr-1.5 bg-[#ECEEF1]/90 dark:bg-[#191A1D]/95 glass:bg-slate-900/[0.03] border-b border-neutral-200/80 dark:border-white/[0.06] glass:border-slate-900/[0.08] flex items-center justify-between gap-2"
      >
        <div className="flex-1 min-w-0 flex items-center gap-1 overflow-x-auto no-scrollbar">
          {tabs.map((tab) => {
            const isActive = tab.id === activeTabId;
            const tabTitle = getTabTitle(tab);
            return (
              <div
                key={tab.id}
                onClick={() => onSelectTab(tab.id)}
                onMouseDown={(e) => { if (e.button === 1) e.preventDefault(); }}
                onAuxClick={(e) => {
                  if (e.button !== 1) return;
                  e.preventDefault();
                  onCloseTab(tab.id);
                }}
                role="tab"
                aria-selected={isActive}
                tabIndex={0}
                onKeyDown={(e) => {
                  if (e.target !== e.currentTarget) return;
                  if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    onSelectTab(tab.id);
                  }
                }}
                className={`group flex-1 min-w-[124px] max-w-[228px] h-[28px] px-2.5 rounded-[7px] flex items-center justify-between gap-2 text-[12px] transition-all cursor-pointer ${
                  isActive
                    ? 'bg-white dark:bg-[#2B2D32] glass-active-tab text-neutral-900 dark:text-white font-medium shadow-[0_1px_2px_rgba(0,0,0,0.06)]'
                    : 'text-neutral-600 dark:text-neutral-400 hover:bg-black/[0.045] dark:hover:bg-white/[0.05] glass:hover:bg-slate-900/[0.06]'
                }`}
              >
                <span className="truncate flex-1">{tabTitle}</span>
                {tabs.length > 1 && (
                  <Tooltip label="关闭标签页" shortcut="Ctrl+W">
                    <button
                      type="button"
                      aria-label="关闭标签页"
                      onClick={(e) => {
                        e.stopPropagation();
                        onCloseTab(tab.id);
                      }}
                      className="opacity-0 group-hover:opacity-100 focus:opacity-100 p-0.5 rounded hover:bg-black/[0.08] dark:hover:bg-white/[0.12] transition-opacity cursor-pointer"
                    >
                      <X className="w-3 h-3" />
                    </button>
                  </Tooltip>
                )}
              </div>
            );
          })}

          <Tooltip label="新建标签页" shortcut="Ctrl+T">
            <button
              type="button"
              aria-label="新建标签页"
              onClick={onNewTab}
              className="w-7 h-[28px] shrink-0 flex items-center justify-center rounded-[7px] text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] hover:text-neutral-900 dark:hover:text-white transition-colors cursor-pointer"
            >
              <Plus className="w-3.5 h-3.5" />
            </button>
          </Tooltip>
        </div>

        {/* Native Windows 11 Window Controls */}
        <div
          data-no-drag="true"
          className="flex items-center shrink-0 pl-2 border-l border-neutral-200/80 dark:border-white/[0.08] glass:border-slate-900/[0.09]"
        >
          <Tooltip label={minimizeButtonTooltip ?? (isDesktopHost ? '最小化' : '最小化预览')}>
            <button
              type="button"
              aria-label={isDesktopHost ? '最小化' : '最小化预览'}
              onClick={onMinimizeWindow}
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] transition-colors cursor-pointer"
            >
              <Minus className="w-3.5 h-3.5" />
            </button>
          </Tooltip>
          <Tooltip
            label={
              isMaximized
                ? isDesktopHost
                  ? '向下还原'
                  : '还原窗口边距'
                : '最大化'
            }
          >
            <button
              type="button"
              aria-label={isMaximized ? '向下还原' : '最大化'}
              onClick={onToggleMaximize}
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] transition-colors cursor-pointer"
            >
              {isMaximized ? (
                <Copy className="w-3 h-3" />
              ) : (
                <Square className="w-3 h-3" />
              )}
            </button>
          </Tooltip>
          <Tooltip label={closeButtonTooltip ?? '关闭'}>
            <button
              type="button"
              aria-label="关闭"
              onClick={onCloseWindow}
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-[#E81123] hover:text-white transition-colors cursor-pointer"
            >
              <X className="w-3.5 h-3.5" />
            </button>
          </Tooltip>
        </div>
      </div>

      {/* Row 2 (Toolbar): Fixed Left Sidebar Toggle + Dynamic Center Stage (Normal Toolbar / Full-Width Animated Search) + Fixed Right Settings */}
      <div className="h-[46px] px-3 flex items-center gap-2">
        {/* Fixed Left Anchor: Sidebar Toggle */}
        {onToggleSidebar && (
          <div className="flex items-center shrink-0">
            <Tooltip label={sidebarCollapsed ? '展开侧边栏' : '折叠侧边栏'} shortcut="Ctrl+B">
              <button
                type="button"
                onClick={onToggleSidebar}
                className={`p-1.5 rounded-[7px] transition-all cursor-pointer ${
                  !sidebarCollapsed
                    ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                    : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                }`}
              >
                <PanelLeft className="w-4 h-4" />
              </button>
            </Tooltip>
          </div>
        )}

        {/* Dynamic Center Stage: Normal Toolbar (covered smoothly when search is active) + Full-Width Search Overlay */}
        <div className="relative flex-1 min-w-0 h-[34px] flex items-center">
          {/* Normal Toolbar Layer */}
          <div
            aria-hidden={isSearchExpanded}
            inert={isSearchExpanded}
            className={`w-full flex items-center gap-2 transition-all duration-200 ease-[cubic-bezier(0.16,1,0.3,1)] ${
              isSearchExpanded
                ? 'opacity-0 scale-[0.985] pointer-events-none select-none'
                : 'opacity-100 scale-100'
            }`}
          >
            {/* Back / Forward */}
            <div className="flex items-center gap-0.5 shrink-0">
              <Tooltip label="返回" disabled={!canGoBack || isSearchExpanded}>
                <button
                  type="button"
                  onClick={onGoBack}
                  disabled={!canGoBack}
                  className="p-1.5 rounded-[7px] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-30 disabled:pointer-events-none transition-colors cursor-pointer"
                >
                  <ChevronLeft className="w-4 h-4" />
                </button>
              </Tooltip>
              <Tooltip label="前进" disabled={!canGoForward || isSearchExpanded}>
                <button
                  type="button"
                  onClick={onGoForward}
                  disabled={!canGoForward}
                  className="p-1.5 rounded-[7px] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-30 disabled:pointer-events-none transition-colors cursor-pointer"
                >
                  <ChevronRight className="w-4 h-4" />
                </button>
              </Tooltip>
            </div>

            {/* Center Primary Area: Full Clickable Breadcrumb Path Bar / Address Input */}
            <div className="flex-1 min-w-0">
              {addressEditing ? (
                <AddressInput
                  key={activeTabId}
                  initialValue={addressValue}
                  onResolve={onResolveAddress}
                  onNavigate={(address) => {
                    onAddressEditingChange(false);
                    onNavigateFolder(address);
                  }}
                  onCancel={() => onAddressEditingChange(false)}
                />
              ) : (
                <nav
                  aria-label="面包屑路径栏"
                  aria-keyshortcuts="Control+L Alt+D"
                  onClick={(event) => {
                    if (!(event.target as Element).closest('button')) onAddressEditingChange(true);
                  }}
                  className="h-[32px] w-full px-2.5 rounded-[8px] bg-white/90 dark:bg-[#16171A]/90 glass-surface-control border border-neutral-200/90 dark:border-white/[0.09] flex items-center justify-between gap-3 overflow-hidden"
                >
                  <div className="flex items-center gap-1 min-w-0 overflow-x-auto no-scrollbar">
                    {breadcrumbs.length > 0 ? (
                      breadcrumbs.map((crumb, idx) => {
                        const isFirst = idx === 0;
                        const isLast = idx === breadcrumbs.length - 1;
                        const isDragOver = dragOverCrumbId === crumb.id;
                        return (
                          <React.Fragment key={crumb.id}>
                            {!isFirst && (
                              <ChevronRight className="w-3.5 h-3.5 shrink-0 text-neutral-400/80 dark:text-neutral-500" />
                            )}
                            <button
                              type="button"
                              onClick={() => onNavigateFolder(crumb.address)}
                              onDragEnter={(e) => {
                                e.preventDefault();
                                if (dragOverCrumbId !== crumb.id) {
                                  setDragOverCrumbId(crumb.id);
                                  clearSpringTimer();
                                  // Spring-loaded folder: auto-switch to hovered breadcrumb after 550ms
                                  if (!isLast) {
                                    springTimerRef.current = window.setTimeout(() => {
                                      onNavigateFolder(crumb.address);
                                      springTimerRef.current = null;
                                    }, 550);
                                  }
                                }
                              }}
                              onDragOver={(e) => {
                                e.preventDefault();
                                e.dataTransfer.dropEffect = 'move';
                                if (dragOverCrumbId !== crumb.id) {
                                  setDragOverCrumbId(crumb.id);
                                }
                              }}
                              onDragLeave={(e) => {
                                if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                                  clearSpringTimer();
                                  setDragOverCrumbId((prev) => (prev === crumb.id ? null : prev));
                                }
                              }}
                              onDrop={(e) => {
                                e.preventDefault();
                                e.stopPropagation();
                                clearSpringTimer();
                                setDragOverCrumbId(null);
                                const raw = e.dataTransfer.getData('application/x-findawin-ids');
                                let ids: string[] = draggingIds;
                                if (raw) {
                                  try {
                                    ids = JSON.parse(raw) as string[];
                                  } catch {
                                    // fallback to draggingIds
                                  }
                                }
                                if (ids.length > 0) {
                                  onDropOnFolder(crumb.address, ids);
                                }
                              }}
                              className={`flex items-center gap-1.5 px-1.5 py-0.5 rounded-[5px] text-[13px] transition-colors cursor-pointer whitespace-nowrap shrink-0 ${
                                isDragOver
                                  ? 'bg-[#007AFF]/18 text-[#0051B3] dark:text-[#66B2FF] ring-1 ring-[#007AFF]/60 font-medium'
                                  : isLast
                                    ? 'text-neutral-900 dark:text-white font-semibold'
                                    : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-white hover:bg-black/[0.05] dark:hover:bg-white/[0.07] glass:hover:bg-slate-900/[0.06]'
                              }`}
                            >
                              {isFirst && renderLocationLeadingIcon()}
                              <span>{crumb.name}</span>
                            </button>
                          </React.Fragment>
                        );
                      })
                    ) : (
                      <div className="flex items-center gap-2 px-1 text-[13px] font-semibold text-neutral-900 dark:text-white whitespace-nowrap">
                        {renderLocationLeadingIcon()}
                        <span>{title}</span>
                      </div>
                    )}
                  </div>

                  {activeLocation.type === 'recents' && (
                    <button
                      type="button"
                      disabled={!hasRecents}
                      onClick={onClearRecents}
                      className="ml-auto shrink-0 rounded px-1.5 py-0.5 text-xs text-[#007AFF] dark:text-[#409CFF] hover:bg-[#007AFF]/10 cursor-pointer disabled:opacity-40 disabled:cursor-default"
                    >
                      清空最近记录
                    </button>
                  )}

                  {trashStatusLabel && (
                    <span className="ml-auto shrink-0 text-[11.5px] text-neutral-500 dark:text-neutral-400 glass:text-slate-600 whitespace-nowrap truncate">
                      {trashStatusLabel}
                    </span>
                  )}

                  {/* Quiet protocol context on the right edge of the address bar */}
                  <div className="hidden lg:flex items-center gap-2 shrink-0">
                    {isDemoMode && (
                      <span className="px-1.5 py-0.5 rounded bg-amber-500/12 text-amber-700 dark:text-amber-300 text-[10.5px] font-medium whitespace-nowrap">
                        Demo 模式
                      </span>
                    )}
                    {volume && (
                      <span className="flex items-center gap-1.5 text-[11.5px] font-mono text-neutral-400 dark:text-neutral-500 whitespace-nowrap">
                        {volume.category === 'nfs' && (
                          <span
                            className={`w-2 h-2 rounded-full shrink-0 ${
                              volume.connectionState === 'reconnecting'
                                ? 'bg-amber-500 animate-pulse'
                                : volume.connectionState === 'disconnected'
                                  ? 'bg-rose-500'
                                  : volume.mounted
                                    ? 'bg-emerald-500'
                                    : 'bg-neutral-400'
                            }`}
                            title={
                              volume.connectionState === 'reconnecting'
                                ? 'NFS 重连中...'
                                : volume.connectionState === 'disconnected'
                                  ? volume.connectionError || 'NFS 连接已断开'
                                  : volume.mounted
                                    ? 'NFS 已连接'
                                    : 'NFS 未挂载'
                            }
                          />
                        )}
                        <span>
                          {volume.category === 'nfs' && volume.nfsConfig
                            ? `${volume.nfsConfig.host}:${volume.nfsConfig.exportPath}`
                            : volume.category === 'cloud' && volume.cloudConfig && volume.fileSystem !== '云盘'
                              ? volume.cloudConfig.provider
                              : volume.fileSystem}
                        </span>
                      </span>
                    )}
                  </div>
                </nav>
              )}
            </div>

            {/* Right Compact Action Cluster (all covered when search is active) */}
            <div className="flex items-center gap-1 shrink-0">
              {/* Search Trigger Button */}
              <Tooltip label="搜索文件" shortcut="Ctrl+F" disabled={isSearchExpanded}>
                <button
                  type="button"
                  onClick={() => {
                    if (searchOpen) {
                      onSearchChange('');
                      onSearchOpenChange(false);
                    } else {
                      onSearchOpenChange(true);
                    }
                  }}
                  className={`flex items-center justify-center p-1.5 rounded-[7px] transition-all cursor-pointer ${
                    searchOpen || searchQuery
                      ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                      : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                  }`}
                >
                  <Search className="w-4 h-4" />
                </button>
              </Tooltip>

              {/* Compact Single-Button View Mode Switcher (hidden in desktop Recycle Bin) */}
              {!isDesktopTrash && (
                <div className="relative flex items-center" ref={viewMenuRef}>
                  <Tooltip label={`显示方式：${currentViewOption.label}`} disabled={viewMenuOpen || isSearchExpanded}>
                    <button
                      type="button"
                      onClick={() => {
                        setSortMenuOpen(false);
                        setNewMenuOpen(false);
                        setViewMenuOpen((o) => !o);
                      }}
                      className={`flex items-center gap-1 px-2 py-1.5 rounded-[7px] text-[12px] font-medium transition-all cursor-pointer whitespace-nowrap shrink-0 ${
                        viewMenuOpen
                          ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                          : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                      }`}
                    >
                      {currentViewOption.icon}
                      <ChevronDown className="w-3 h-3 opacity-70" />
                    </button>
                  </Tooltip>

                  {viewMenuOpen && (
                    <div className="absolute right-0 top-full mt-1.5 w-36 p-1 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 glass-popover backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50">
                      {viewOptions.map((opt) => {
                        const selected = viewMode === opt.mode;
                        return (
                          <button
                            key={opt.mode}
                            type="button"
                            onClick={() => {
                              onViewModeChange(opt.mode);
                              setViewMenuOpen(false);
                            }}
                            className="w-full px-2.5 py-1.5 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer"
                          >
                            <span className="flex items-center gap-2">
                              {opt.icon}
                              <span>{opt.label}</span>
                            </span>
                            {selected && <Check className="w-3.5 h-3.5" />}
                          </button>
                        );
                      })}
                    </div>
                  )}
                </div>
              )}

              {/* Sort dropdown (hidden in desktop Recycle Bin) */}
              {!isDesktopTrash && (
                <div className="relative flex items-center" ref={sortRef}>
                  <Tooltip label="排序方式" disabled={sortMenuOpen || isSearchExpanded}>
                    <button
                      type="button"
                      onClick={() => {
                        setViewMenuOpen(false);
                        setNewMenuOpen(false);
                        setSortMenuOpen((o) => !o);
                      }}
                      className={`flex items-center justify-center p-1.5 rounded-[7px] transition-all cursor-pointer ${
                        sortMenuOpen
                          ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                          : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                      }`}
                    >
                      <ArrowUpDown className="w-4 h-4" />
                    </button>
                  </Tooltip>
                  {sortMenuOpen && (
                    <div className="absolute right-0 top-full mt-1.5 w-44 p-1 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 glass-popover backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50">
                      {sortOptions.map((opt) => {
                        const selected = sortField === opt.field;
                        return (
                          <button
                            key={opt.field}
                            type="button"
                            onClick={() => {
                              onSortChange(opt.field);
                              setSortMenuOpen(false);
                            }}
                            className="w-full px-2.5 py-1.5 rounded-[6px] text-left text-[12.5px] flex items-center justify-between text-neutral-700 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer"
                          >
                            <span>{opt.label}</span>
                            {selected && (
                              <span className="text-[11px] opacity-85">
                                {sortDirection === 'asc' ? '升序 ↑' : '降序 ↓'}
                              </span>
                            )}
                          </button>
                        );
                      })}
                    </div>
                  )}
                </div>
              )}

              <div className="h-4 w-px mx-0.5 bg-neutral-200 dark:bg-white/[0.1] glass:bg-slate-900/[0.11]" />

              {/* Refresh Current Location */}
              <Tooltip label="刷新" shortcut="F5" disabled={refreshing || isSearchExpanded}>
                <button
                  type="button"
                  aria-label="刷新"
                  onClick={onRefresh}
                  disabled={refreshing}
                  className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-40 disabled:pointer-events-none transition-colors cursor-pointer"
                >
                  <RefreshCw className={`w-4 h-4 ${refreshing ? 'animate-spin' : ''}`} />
                </button>
              </Tooltip>

              {/* Open in System Explorer / Recycle Bin */}
              <Tooltip
                label={explorerDisabledReason ?? (activeLocation.type === 'trash' ? '打开系统回收站' : '在系统资源管理器中打开')}
                disabled={isSearchExpanded}
              >
                <button
                  type="button"
                  aria-label={activeLocation.type === 'trash' ? '打开系统回收站' : '在系统资源管理器中打开'}
                  onClick={onOpenInSystemExplorer}
                  aria-description={explorerDisabledReason}
                  disabled={Boolean(explorerDisabledReason)}
                  className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
                >
                  <ExternalLink className="w-4 h-4" />
                </button>
              </Tooltip>

              {isTrashLocation ? (
                /* Trash Top-Bar Actions: Restore, Permanent Delete, Empty Trash */
                <>
                  <div className="h-4 w-px mx-0.5 bg-neutral-200 dark:bg-white/[0.1] glass:bg-slate-900/[0.11]" />
                  <Tooltip label="还原所选" disabled={trashSelectionDisabled || isSearchExpanded}>
                    <button
                      type="button"
                      aria-label="还原所选"
                      onClick={onRestoreFromTrash}
                      disabled={trashSelectionDisabled}
                      className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-[7px] text-[12px] font-medium text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer whitespace-nowrap shrink-0"
                    >
                      <RotateCcw className="w-3.5 h-3.5" />
                      <span>还原</span>
                    </button>
                  </Tooltip>

                  <Tooltip label="永久删除所选" shortcut="Shift+Del" disabled={trashSelectionDisabled || isSearchExpanded}>
                    <button
                      type="button"
                      aria-label="永久删除所选"
                      onClick={onDeleteFromTrash}
                      disabled={trashSelectionDisabled}
                      className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-[7px] text-[12px] font-medium text-rose-600 dark:text-rose-400 hover:bg-rose-500/12 disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer whitespace-nowrap shrink-0"
                    >
                      <Trash2 className="w-3.5 h-3.5" />
                      <span>永久删除</span>
                    </button>
                  </Tooltip>

                  {canEmptyTrash && (
                    <Tooltip label={isDemoMode ? '清空废纸篓' : '清空系统回收站'} disabled={trashLoading || isSearchExpanded}>
                      <button
                        type="button"
                        aria-label={isDemoMode ? '清空废纸篓' : '清空系统回收站'}
                        onClick={onEmptyTrash}
                        disabled={trashLoading}
                        className="flex items-center gap-1.5 px-2.5 py-1.5 rounded-[7px] text-[12px] font-medium text-rose-600 dark:text-rose-400 hover:bg-rose-500/12 disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer whitespace-nowrap shrink-0"
                      >
                        <Eraser className="w-3.5 h-3.5" />
                        <span>清空</span>
                      </button>
                    </Tooltip>
                  )}
                </>
              ) : (
                /* Regular Directory Actions: Unified New Dropdown + Quick Look */
                <>
                  <div className="relative flex items-center" ref={newMenuRef}>
                    <Tooltip label="新建" disabled={!canCreateFolder || newMenuOpen || isSearchExpanded}>
                      <button
                        type="button"
                        aria-label="新建"
                        aria-haspopup="menu"
                        aria-expanded={newMenuOpen}
                        disabled={!canCreateFolder}
                        onClick={() => {
                          setViewMenuOpen(false);
                          setSortMenuOpen(false);
                          setNewMenuOpen((o) => !o);
                        }}
                        className={`flex items-center gap-1 px-2 py-1.5 rounded-[7px] text-[12px] font-medium transition-all cursor-pointer whitespace-nowrap shrink-0 disabled:opacity-35 disabled:pointer-events-none ${
                          newMenuOpen
                            ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                            : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                        }`}
                      >
                        <Plus className="w-4 h-4" />
                        <ChevronDown className="w-3 h-3 opacity-70" />
                      </button>
                    </Tooltip>

                    {newMenuOpen && (
                      <div
                        role="menu"
                        aria-label="新建菜单"
                        className="absolute right-0 top-full mt-1.5 w-56 max-h-[calc(100vh-110px)] overflow-y-auto p-1.5 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 glass-popover backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50"
                      >
                        <button
                          type="button"
                          role="menuitem"
                          onClick={() => {
                            setNewMenuOpen(false);
                            onNewFolder();
                          }}
                          className="group/item w-full px-2.5 py-1.5 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-800 dark:text-neutral-100 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer"
                        >
                          <span className="flex items-center gap-2">
                            <FolderPlus className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] group-hover/item:text-white" />
                            <span>新建文件夹</span>
                          </span>
                          <span className="text-[10.5px] opacity-60 font-mono">Ctrl+Shift+N</span>
                        </button>

                        <div className="my-1.5 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

                        {docTemplates.map((tpl) => (
                          <button
                            key={tpl.id}
                            type="button"
                            role="menuitem"
                            onClick={() => {
                              setNewMenuOpen(false);
                              onNewFile(tpl);
                            }}
                            className="group/item w-full px-2.5 py-1.5 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer"
                          >
                            <span className="flex items-center gap-2 min-w-0">
                              {renderTemplateIcon(tpl.id)}
                              <span className="truncate">{tpl.label}</span>
                            </span>
                            <span className="text-[11px] font-mono opacity-60 shrink-0">{tpl.extension}</span>
                          </button>
                        ))}

                        <div className="my-1.5 h-px bg-neutral-200/80 dark:bg-white/[0.08] glass:bg-slate-900/[0.09]" />

                        {codeTemplates.map((tpl) => (
                          <button
                            key={tpl.id}
                            type="button"
                            role="menuitem"
                            onClick={() => {
                              setNewMenuOpen(false);
                              onNewFile(tpl);
                            }}
                            className="group/item w-full px-2.5 py-1.5 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-[#007AFF] hover:text-white transition-colors cursor-pointer"
                          >
                            <span className="flex items-center gap-2 min-w-0">
                              {renderTemplateIcon(tpl.id)}
                              <span className="truncate">{tpl.label}</span>
                            </span>
                            <span className="text-[11px] font-mono opacity-60 shrink-0">{tpl.extension}</span>
                          </button>
                        ))}
                      </div>
                    )}
                  </div>

                  {/* Quick Look */}
                  <Tooltip label="快速预览" shortcut="Space" disabled={!hasSelection || isSearchExpanded}>
                    <button
                      type="button"
                      aria-label="快速预览"
                      onClick={onQuickLook}
                      disabled={!hasSelection}
                      className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
                    >
                      <Eye className="w-4 h-4" />
                    </button>
                  </Tooltip>
                </>
              )}

              {/* Transfer Queue */}
              <Tooltip label="传输任务队列" disabled={isSearchExpanded}>
                <button
                  type="button"
                  aria-label="传输任务队列"
                  aria-controls="transfer-queue"
                  aria-expanded={transferPopoverOpen}
                  onClick={onToggleTransferPopover}
                  className={`relative flex items-center gap-1 p-1.5 rounded-[7px] text-[12px] font-medium transition-all cursor-pointer whitespace-nowrap shrink-0 ${
                    transferPopoverOpen
                      ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                      : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                  }`}
                >
                  <ArrowDownUp className="w-4 h-4" />
                  {runningTransfers > 0 && (
                    <span className="text-[11px] font-mono tabular-nums text-[#007AFF] dark:text-[#409CFF]">
                      {runningTransfers}
                    </span>
                  )}
                </button>
              </Tooltip>

              {/* Inspector Toggle */}
              <Tooltip label={inspectorOpen ? '隐藏简介面板' : '显示简介面板'} shortcut="Ctrl+I" disabled={isSearchExpanded}>
                <button
                  type="button"
                  onClick={onToggleInspector}
                  className={`flex items-center justify-center p-1.5 rounded-[7px] transition-all cursor-pointer ${
                    inspectorOpen
                      ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                      : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                  }`}
                >
                  <PanelRight className="w-4 h-4" />
                </button>
              </Tooltip>
            </div>
          </div>

          {/* Expanded Full-Width Search Overlay (covers everything between Sidebar Toggle and Settings) */}
          {isSearchExpanded && (
            <div className="absolute inset-0 z-10 flex items-center animate-search-bar-in">
              <div className="h-[34px] w-full flex items-center gap-2.5 px-3 rounded-[9px] bg-white dark:bg-[#16171A] glass-input-active border border-[#007AFF]/70 shadow-[0_0_0_2.5px_rgba(0,122,255,0.13)]">
                {searchLoading ? (
                  <Loader2 className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] animate-spin" />
                ) : (
                  <Search className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />
                )}
                <input
                  ref={searchInputRef}
                  type="text"
                  aria-label="搜索文件"
                  value={searchQuery}
                  onChange={(e) => onSearchChange(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Escape') {
                      onSearchChange('');
                      onSearchOpenChange(false);
                    }
                  }}
                  className="flex-1 min-w-0 bg-transparent text-[13px] text-neutral-900 dark:text-neutral-100 focus:outline-none"
                />
                {onSearchScopeChange && activeLocation.type === 'folder' && (
                  <div className="flex items-center rounded-[6px] bg-black/[0.05] dark:bg-white/[0.07] glass-segmented-track border border-transparent p-0.5 text-[11px] shrink-0">
                    <button
                      type="button"
                      onClick={() => onSearchScopeChange('current')}
                      className={`px-2 py-0.5 rounded-[4px] transition-all cursor-pointer ${
                        searchScope === 'current'
                          ? 'bg-white dark:bg-[#2B2D32] glass-active-pill text-neutral-900 dark:text-white shadow-xs font-medium'
                          : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
                      }`}
                    >
                      当前目录
                    </button>
                    <button
                      type="button"
                      onClick={() => onSearchScopeChange('all')}
                      className={`px-2 py-0.5 rounded-[4px] transition-all cursor-pointer ${
                        searchScope === 'all'
                          ? 'bg-white dark:bg-[#2B2D32] glass-active-pill text-neutral-900 dark:text-white shadow-xs font-medium'
                          : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
                      }`}
                    >
                      全部卷
                    </button>
                  </div>
                )}
                <Tooltip label="关闭搜索" shortcut="Esc">
                  <button
                    type="button"
                    aria-label="关闭搜索"
                    onClick={() => {
                      onSearchChange('');
                      onSearchOpenChange(false);
                    }}
                    className="p-0.5 rounded text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-100 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] transition-colors cursor-pointer"
                  >
                    <X className="w-3.5 h-3.5" />
                  </button>
                </Tooltip>
              </div>
            </div>
          )}
        </div>

        {/* Fixed Right Anchor: Settings Modal Trigger */}
        {onOpenSettings && (
          <div className="flex items-center shrink-0">
            <Tooltip
              label={
                updateAvailableVersion
                  ? `设置（有新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}）`
                  : '设置'
              }
              shortcut="Ctrl+,"
              disabled={settingsOpen}
            >
              <button
                type="button"
                aria-label="偏好设置与诊断"
                onClick={() => {
                  setViewMenuOpen(false);
                  setSortMenuOpen(false);
                  setNewMenuOpen(false);
                  onOpenSettings();
                }}
                className={`relative flex items-center justify-center p-1.5 rounded-[7px] transition-all cursor-pointer ${
                  settingsOpen
                    ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-icon'
                    : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06]'
                }`}
              >
                <Settings className="w-4 h-4" />
                {updateAvailableVersion && (
                  <span
                    aria-label={`有新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}`}
                    className="absolute top-1 right-1 w-2 h-2 rounded-full bg-[#007AFF] ring-2 ring-white dark:ring-[#1E2024] glass:ring-sky-100"
                  />
                )}
              </button>
            </Tooltip>
          </div>
        )}
      </div>
    </header>
  );
};

