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
  FilePlus,
  Search,
  PanelLeft,
  PanelRight,
  Settings,
  Sun,
  Moon,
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
  Sparkles,
  RefreshCw,
  ExternalLink,
  MessageSquareText,
  FlaskConical,
} from 'lucide-react';
import {
  BreadcrumbItem,
  FinderTab,
  SortDirection,
  SortField,
  SpecialLocation,
  StorageAddress,
  StorageVolume,
  TransferTask,
  ViewMode,
} from '../types';
import { Tooltip } from './Tooltip';
import { formatUpdateVersionForDisplay, getUpdateVersionDisplay } from '../utils/updates';
import { AddressInput } from './AddressInput';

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
  darkMode: boolean;
  restoreTabsOnStartup?: boolean;
  rememberWindowBounds?: boolean;
  showJunctions?: boolean;
  showHiddenFiles?: boolean;
  autoCheckUpdates?: boolean;
  previewUpdatesEnabled?: boolean;
  pendingStableReturn?: boolean;
  appVersion?: string;
  checkingForUpdates?: boolean;
  updateAvailableVersion?: string | null;
  isDesktopHost: boolean;
  isDemoMode?: boolean;
  isMaximized: boolean;
  hasSelection: boolean;
  canCreateFolder: boolean;
  refreshing?: boolean;
  explorerDisabledReason?: string;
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
  onNewFile: () => void;
  onQuickLook: () => void;
  onToggleSidebar?: () => void;
  onToggleInspector: () => void;
  onToggleDarkMode: () => void;
  onToggleRestoreTabs?: () => void;
  onToggleRememberWindowBounds?: () => void;
  onToggleShowJunctions?: () => void;
  onToggleShowHiddenFiles?: () => void;
  onToggleAutoCheckUpdates?: () => void;
  onTogglePreviewUpdates?: () => void;
  onCheckForUpdates?: () => void;
  onOpenFeedback?: () => void;
  onMinimizeWindow: () => void;
  onToggleMaximize: () => void;
  onCloseWindow: () => void;
  onStartWindowDrag: () => void;
  onSelectTab: (id: string) => void;
  onCloseTab: (id: string) => void;
  onNewTab: () => void;
  onToggleTransferPopover: () => void;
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
  darkMode,
  restoreTabsOnStartup = true,
  rememberWindowBounds = true,
  showJunctions = false,
  showHiddenFiles = false,
  autoCheckUpdates = true,
  previewUpdatesEnabled = false,
  pendingStableReturn = false,
  appVersion,
  checkingForUpdates = false,
  updateAvailableVersion = null,
  isDesktopHost,
  isDemoMode = false,
  isMaximized,
  hasSelection,
  canCreateFolder,
  refreshing = false,
  explorerDisabledReason,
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
  onToggleDarkMode,
  onToggleRestoreTabs,
  onToggleRememberWindowBounds,
  onToggleShowJunctions,
  onToggleShowHiddenFiles,
  onToggleAutoCheckUpdates,
  onTogglePreviewUpdates,
  onCheckForUpdates,
  onOpenFeedback,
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
  const [settingsMenuOpen, setSettingsMenuOpen] = useState(false);
  const [dragOverCrumbId, setDragOverCrumbId] = useState<string | null>(null);
  const viewMenuRef = useRef<HTMLDivElement>(null);
  const sortRef = useRef<HTMLDivElement>(null);
  const settingsRef = useRef<HTMLDivElement>(null);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const springTimerRef = useRef<number | null>(null);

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
    const handleClickOutside = (e: MouseEvent) => {
      if (viewMenuRef.current && !viewMenuRef.current.contains(e.target as Node)) {
        setViewMenuOpen(false);
      }
      if (sortRef.current && !sortRef.current.contains(e.target as Node)) {
        setSortMenuOpen(false);
      }
      if (settingsRef.current && !settingsRef.current.contains(e.target as Node)) {
        setSettingsMenuOpen(false);
      }
    };
    document.addEventListener('mousedown', handleClickOutside);
    return () => document.removeEventListener('mousedown', handleClickOutside);
  }, []);

  useEffect(() => {
    if (searchOpen && !addressEditing) {
      const timer = window.setTimeout(() => searchInputRef.current?.focus(), 20);
      return () => window.clearTimeout(timer);
    }
  }, [searchOpen, addressEditing]);

  useEffect(() => {
    if (!viewMenuOpen && !sortMenuOpen && !settingsMenuOpen) return;
    // Keep menu shortcuts and Escape from falling through to the file selection.
    const handleMenuKey = (event: KeyboardEvent) => {
      event.stopPropagation();
      if (event.key === 'Escape') {
        setViewMenuOpen(false);
        setSortMenuOpen(false);
        setSettingsMenuOpen(false);
      }
    };
    document.addEventListener('keydown', handleMenuKey);
    return () => document.removeEventListener('keydown', handleMenuKey);
  }, [viewMenuOpen, sortMenuOpen, settingsMenuOpen]);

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

  return (
    <header className="relative z-40 shrink-0 bg-[#F8F9FA]/95 dark:bg-[#232428]/95 backdrop-blur-xl border-b border-neutral-200/90 dark:border-white/[0.08] select-none">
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
        className="h-[38px] pl-2 pr-1.5 bg-[#ECEEF1]/90 dark:bg-[#191A1D]/95 border-b border-neutral-200/80 dark:border-white/[0.06] flex items-center justify-between gap-2"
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
                  if (e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    onSelectTab(tab.id);
                  }
                }}
                className={`group flex-1 min-w-[124px] max-w-[228px] h-[28px] px-2.5 rounded-[7px] flex items-center justify-between gap-2 text-[12px] transition-all cursor-pointer ${
                  isActive
                    ? 'bg-white dark:bg-[#2B2D32] text-neutral-900 dark:text-white font-medium shadow-[0_1px_2px_rgba(0,0,0,0.06)]'
                    : 'text-neutral-600 dark:text-neutral-400 hover:bg-black/[0.045] dark:hover:bg-white/[0.05]'
                }`}
              >
                <span className="truncate flex-1">{tabTitle}</span>
                {tabs.length > 1 && (
                  <Tooltip label="关闭标签页" shortcut="Ctrl+W">
                    <button
                      type="button"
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
              onClick={onNewTab}
              className="w-7 h-[28px] shrink-0 flex items-center justify-center rounded-[7px] text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] hover:text-neutral-900 dark:hover:text-white transition-colors cursor-pointer"
            >
              <Plus className="w-3.5 h-3.5" />
            </button>
          </Tooltip>
        </div>

        {/* Native Windows 11 Window Controls */}
        <div
          data-no-drag="true"
          className={`${isDesktopHost ? 'flex' : 'hidden md:flex'} items-center shrink-0 pl-2 border-l border-neutral-200/80 dark:border-white/[0.08]`}
        >
          <Tooltip label={isDesktopHost ? '最小化' : '最小化预览'}>
            <button
              type="button"
              aria-label={isDesktopHost ? '最小化' : '最小化预览'}
              onClick={onMinimizeWindow}
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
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
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
            >
              {isMaximized ? (
                <Copy className="w-3 h-3" />
              ) : (
                <Square className="w-3 h-3" />
              )}
            </button>
          </Tooltip>
          <Tooltip label={isDesktopHost ? '关闭' : '切换窗口模式'}>
            <button
              type="button"
              aria-label={isDesktopHost ? '关闭' : '切换窗口模式'}
              onClick={onCloseWindow}
              className="w-9 h-7 flex items-center justify-center rounded-md text-neutral-500 dark:text-neutral-400 hover:bg-[#E81123] hover:text-white transition-colors cursor-pointer"
            >
              <X className="w-3.5 h-3.5" />
            </button>
          </Tooltip>
        </div>
      </div>

      {/* Row 2 (Toolbar): Sidebar Toggle + Back/Forward + Primary Clickable Breadcrumb Bar + Compact Actions */}
      <div className="h-[46px] px-3 flex items-center gap-2.5">
        {/* Sidebar Toggle + Back / Forward */}
        <div className="flex items-center gap-0.5 shrink-0">
          {onToggleSidebar && (
            <Tooltip label={sidebarCollapsed ? '展开侧边栏' : '折叠侧边栏'} shortcut="Ctrl+B">
              <button
                type="button"
                onClick={onToggleSidebar}
                className={`p-1.5 rounded-[7px] transition-colors cursor-pointer mr-0.5 ${
                  !sidebarCollapsed
                    ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                    : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
                }`}
              >
                <PanelLeft className="w-4 h-4" />
              </button>
            </Tooltip>
          )}
          <Tooltip label="返回" disabled={!canGoBack}>
            <button
              type="button"
              onClick={onGoBack}
              disabled={!canGoBack}
              className="p-1.5 rounded-[7px] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-30 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <ChevronLeft className="w-4 h-4" />
            </button>
          </Tooltip>
          <Tooltip label="前进" disabled={!canGoForward}>
            <button
              type="button"
              onClick={onGoForward}
              disabled={!canGoForward}
              className="p-1.5 rounded-[7px] text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-30 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <ChevronRight className="w-4 h-4" />
            </button>
          </Tooltip>
        </div>

        {/* Center Primary Area: Full Clickable Breadcrumb Path Bar (or Expanded Search Input) */}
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
          ) : searchOpen ? (
            <div className="h-[32px] w-full flex items-center gap-2 px-3 rounded-[8px] bg-white dark:bg-[#16171A] border border-[#007AFF]/70 shadow-[0_0_0_2px_rgba(0,122,255,0.12)]">
              {searchLoading ? (
                <Loader2 className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF] animate-spin" />
              ) : (
                <Search className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />
              )}
              <input
                ref={searchInputRef}
                type="text"
                value={searchQuery}
                onChange={(e) => onSearchChange(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Escape') {
                    onSearchChange('');
                    onSearchOpenChange(false);
                  }
                }}
                placeholder={
                  searchScope === 'current' && activeLocation.type === 'folder'
                    ? `在「${title}」中异步搜索文件...`
                    : '在全部已挂载磁盘与 NFS 共享中异步搜索...'
                }
                className="flex-1 min-w-0 bg-transparent text-[13px] text-neutral-900 dark:text-neutral-100 placeholder:text-neutral-400 dark:placeholder:text-neutral-500 focus:outline-none"
              />
              {onSearchScopeChange && activeLocation.type === 'folder' && (
                <div className="flex items-center rounded-[6px] bg-black/[0.05] dark:bg-white/[0.07] p-0.5 text-[11px] shrink-0">
                  <button
                    type="button"
                    onClick={() => onSearchScopeChange('current')}
                    className={`px-1.5 py-0.5 rounded-[4px] transition-colors cursor-pointer ${
                      searchScope === 'current'
                        ? 'bg-white dark:bg-[#2B2D32] text-neutral-900 dark:text-white shadow-xs font-medium'
                        : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
                    }`}
                  >
                    当前目录
                  </button>
                  <button
                    type="button"
                    onClick={() => onSearchScopeChange('all')}
                    className={`px-1.5 py-0.5 rounded-[4px] transition-colors cursor-pointer ${
                      searchScope === 'all'
                        ? 'bg-white dark:bg-[#2B2D32] text-neutral-900 dark:text-white shadow-xs font-medium'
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
                  onClick={() => {
                    onSearchChange('');
                    onSearchOpenChange(false);
                  }}
                  className="p-0.5 rounded text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-100 cursor-pointer"
                >
                  <X className="w-3.5 h-3.5" />
                </button>
              </Tooltip>
            </div>
          ) : (
            <nav
              aria-label="面包屑路径栏"
              aria-keyshortcuts="Control+L Alt+D"
              onClick={(event) => {
                if (!(event.target as Element).closest('button')) onAddressEditingChange(true);
              }}
              className="h-[32px] w-full px-2.5 rounded-[8px] bg-white/90 dark:bg-[#16171A]/90 border border-neutral-200/90 dark:border-white/[0.09] flex items-center justify-between gap-3 overflow-hidden"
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
                                : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-white hover:bg-black/[0.05] dark:hover:bg-white/[0.07]'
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

        {/* Right Compact Action Cluster */}
        <div className="flex items-center gap-1 shrink-0">
          {/* Search Trigger Button */}
          <Tooltip label="搜索文件" shortcut="Ctrl+F">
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
              className={`flex items-center justify-center p-1.5 rounded-[7px] transition-colors cursor-pointer ${
                searchOpen || searchQuery
                  ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                  : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
              }`}
            >
              <Search className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* Compact Single-Button View Mode Switcher */}
          <div className="relative flex items-center" ref={viewMenuRef}>
            <Tooltip label={`显示方式：${currentViewOption.label}`} disabled={viewMenuOpen}>
              <button
                type="button"
                onClick={() => {
                  setSortMenuOpen(false);
                  setViewMenuOpen((o) => !o);
                }}
                className={`flex items-center gap-1 px-2 py-1.5 rounded-[7px] text-[12px] font-medium transition-colors cursor-pointer whitespace-nowrap shrink-0 ${
                  viewMenuOpen
                    ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                    : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
                }`}
              >
                {currentViewOption.icon}
                <ChevronDown className="w-3 h-3 opacity-70" />
              </button>
            </Tooltip>

            {viewMenuOpen && (
              <div className="absolute right-0 top-full mt-1.5 w-36 p-1 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50">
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

          {/* Sort dropdown */}
          <div className="relative flex items-center" ref={sortRef}>
            <Tooltip label="排序方式" disabled={sortMenuOpen}>
              <button
                type="button"
                onClick={() => {
                  setViewMenuOpen(false);
                  setSortMenuOpen((o) => !o);
                }}
                className={`flex items-center justify-center p-1.5 rounded-[7px] transition-colors cursor-pointer ${
                  sortMenuOpen
                    ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                    : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
                }`}
              >
                <ArrowUpDown className="w-4 h-4" />
              </button>
            </Tooltip>
            {sortMenuOpen && (
              <div className="absolute right-0 top-full mt-1.5 w-44 p-1 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50">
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

          <div className="h-4 w-px mx-0.5 bg-neutral-200 dark:bg-white/[0.1]" />

          {/* Refresh Current Location */}
          <Tooltip label="刷新" shortcut="F5" disabled={refreshing}>
            <button
              type="button"
              aria-label="刷新"
              onClick={onRefresh}
              disabled={refreshing}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-40 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <RefreshCw className={`w-4 h-4 ${refreshing ? 'animate-spin' : ''}`} />
            </button>
          </Tooltip>

          {/* Open in System Explorer / Recycle Bin */}
          <Tooltip
            label={explorerDisabledReason ?? (activeLocation.type === 'trash' ? '打开系统回收站' : '在系统资源管理器中打开')}
          >
            <button
              type="button"
              aria-label={activeLocation.type === 'trash' ? '打开系统回收站' : '在系统资源管理器中打开'}
              onClick={onOpenInSystemExplorer}
              aria-description={explorerDisabledReason}
              disabled={Boolean(explorerDisabledReason)}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <ExternalLink className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* New Folder */}
          <Tooltip label="新建文件夹" disabled={!canCreateFolder}>
            <button
              type="button"
              aria-label="新建文件夹"
              onClick={onNewFolder}
              disabled={!canCreateFolder}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <FolderPlus className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* New File */}
          <Tooltip label="新建文件" disabled={!canCreateFolder}>
            <button
              type="button"
              aria-label="新建文件"
              onClick={onNewFile}
              disabled={!canCreateFolder}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <FilePlus className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* Quick Look */}
          <Tooltip label="快速预览" shortcut="Space" disabled={!hasSelection}>
            <button
              type="button"
              aria-label="快速预览"
              onClick={onQuickLook}
              disabled={!hasSelection}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] disabled:opacity-35 disabled:pointer-events-none transition-colors cursor-pointer"
            >
              <Eye className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* Transfer Queue */}
          <Tooltip label="传输任务队列">
            <button
              type="button"
              aria-label="传输任务队列"
              aria-controls="transfer-queue"
              aria-expanded={transferPopoverOpen}
              onClick={onToggleTransferPopover}
              className={`relative flex items-center gap-1 p-1.5 rounded-[7px] text-[12px] font-medium transition-colors cursor-pointer whitespace-nowrap shrink-0 ${
                transferPopoverOpen
                  ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                  : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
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
          <Tooltip label={inspectorOpen ? '隐藏简介面板' : '显示简介面板'} shortcut="Ctrl+I">
            <button
              type="button"
              onClick={onToggleInspector}
              className={`flex items-center justify-center p-1.5 rounded-[7px] transition-colors cursor-pointer ${
                inspectorOpen
                  ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                  : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
              }`}
            >
              <PanelRight className="w-4 h-4" />
            </button>
          </Tooltip>

          {/* Light / Dark Theme Toggle */}
          <Tooltip label={darkMode ? '切换浅色外观' : '切换深色外观'}>
            <button
              type="button"
              onClick={onToggleDarkMode}
              className="flex items-center justify-center p-1.5 rounded-[7px] text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
            >
              {darkMode ? <Sun className="w-4 h-4" /> : <Moon className="w-4 h-4" />}
            </button>
          </Tooltip>

          {/* Preferences & Diagnostics Popover */}
          {(onToggleRestoreTabs ||
            onToggleRememberWindowBounds ||
            onToggleShowJunctions ||
            onToggleShowHiddenFiles ||
            onToggleAutoCheckUpdates ||
            onCheckForUpdates ||
            onOpenFeedback) && (
            <div className="relative flex items-center" ref={settingsRef}>
              <Tooltip
                label={
                  updateAvailableVersion
                    ? `偏好设置与更新（有新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}）`
                    : '偏好设置与诊断'
                }
                disabled={settingsMenuOpen}
              >
                <button
                  type="button"
                  aria-label="偏好设置与诊断"
                  onClick={() => {
                    setViewMenuOpen(false);
                    setSortMenuOpen(false);
                    setSettingsMenuOpen((o) => !o);
                  }}
                  className={`relative flex items-center justify-center p-1.5 rounded-[7px] transition-colors cursor-pointer ${
                    settingsMenuOpen
                      ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]'
                      : 'text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08]'
                  }`}
                >
                  <Settings className="w-4 h-4" />
                  {updateAvailableVersion && (
                    <span
                      aria-label={`有新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}`}
                      className="absolute top-1 right-1 w-2 h-2 rounded-full bg-[#007AFF] ring-2 ring-white dark:ring-[#1E2024]"
                    />
                  )}
                </button>
              </Tooltip>

              {settingsMenuOpen && (
                <div className="absolute right-0 top-full mt-1.5 w-72 max-h-[calc(100vh-110px)] overflow-y-auto p-2 rounded-[10px] bg-white/98 dark:bg-[#2A2C30]/98 backdrop-blur-xl border border-neutral-200/90 dark:border-white/[0.12] shadow-xl z-50">
                  <div className="px-2 py-1 text-[11px] font-semibold tracking-wide text-neutral-500 dark:text-neutral-400">
                    浏览与会话偏好
                  </div>
                  {onToggleRestoreTabs && (
                    <button
                      type="button"
                      onClick={onToggleRestoreTabs}
                      className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                    >
                      <span>启动时恢复上次标签页</span>
                      <span
                        className={`w-7 h-4 rounded-full p-0.5 transition-colors flex items-center ${
                          restoreTabsOnStartup
                            ? 'bg-[#007AFF] justify-end'
                            : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                        }`}
                      >
                        <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                      </span>
                    </button>
                  )}
                  {onToggleRememberWindowBounds && (
                    <button
                      type="button"
                      onClick={onToggleRememberWindowBounds}
                      className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                    >
                      <span>记住上次窗口位置与尺寸</span>
                      <span
                        className={`w-7 h-4 rounded-full p-0.5 transition-colors flex items-center ${
                          rememberWindowBounds
                            ? 'bg-[#007AFF] justify-end'
                            : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                        }`}
                      >
                        <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                      </span>
                    </button>
                  )}
                  {onToggleShowJunctions && (
                    <button
                      type="button"
                      role="switch"
                      aria-checked={showJunctions}
                      onClick={onToggleShowJunctions}
                      className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                    >
                      <span>显示目录联接（Junction）</span>
                      <span
                        className={`w-7 h-4 rounded-full p-0.5 transition-colors flex items-center ${
                          showJunctions
                            ? 'bg-[#007AFF] justify-end'
                            : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                        }`}
                      >
                        <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                      </span>
                    </button>
                  )}
                  {onToggleShowHiddenFiles && (
                    <button
                      type="button"
                      role="switch"
                      aria-keyshortcuts="Control+h Control+Shift+."
                      title="Ctrl+H / Ctrl+Shift+."
                      aria-checked={showHiddenFiles}
                      onClick={onToggleShowHiddenFiles}
                      className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                    >
                      <span>显示隐藏文件</span>
                      <span
                        className={`w-7 h-4 rounded-full p-0.5 transition-colors flex items-center ${
                          showHiddenFiles
                            ? 'bg-[#007AFF] justify-end'
                            : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                        }`}
                      >
                        <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                      </span>
                    </button>
                  )}
                  {(onToggleAutoCheckUpdates || onTogglePreviewUpdates || onCheckForUpdates) && (
                    <>
                      <div className="my-1.5 h-px bg-neutral-200/80 dark:bg-white/[0.08]" />
                      <div className="px-2 py-1 space-y-0.5">
                        <div className="flex items-center justify-between gap-2">
                          <span className="text-[11px] font-semibold tracking-wide text-neutral-500 dark:text-neutral-400 whitespace-nowrap shrink-0">
                            应用更新
                          </span>
                          {previewUpdatesEnabled ? (
                            <span className="px-1.5 py-0.5 rounded-[4px] text-[10px] font-semibold leading-none whitespace-nowrap shrink-0 bg-amber-500/15 text-amber-700 dark:text-amber-300">
                              预览版
                            </span>
                          ) : pendingStableReturn ? (
                            <span className="px-1.5 py-0.5 rounded-[4px] text-[10px] font-medium leading-none whitespace-nowrap shrink-0 bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF]">
                              待切回正式版
                            </span>
                          ) : null}
                        </div>
                        {appVersion && (
                          <div
                            title={`v${appVersion}`}
                            className="text-[10.5px] font-mono tabular-nums text-neutral-400 dark:text-neutral-500 truncate"
                          >
                            当前版本 v{formatUpdateVersionForDisplay(appVersion)}
                          </div>
                        )}
                        {appVersion && getUpdateVersionDisplay(appVersion).shortCommit && (
                          <div className="text-[10.5px] font-mono text-neutral-400 dark:text-neutral-500">
                            提交 {getUpdateVersionDisplay(appVersion).shortCommit}
                          </div>
                        )}
                      </div>
                      {onToggleAutoCheckUpdates && (
                        <button
                          type="button"
                          onClick={onToggleAutoCheckUpdates}
                          className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                        >
                          <span>启动时自动检查更新</span>
                          <span
                            className={`w-7 h-4 rounded-full p-0.5 transition-colors flex items-center shrink-0 ${
                              autoCheckUpdates
                                ? 'bg-[#007AFF] justify-end'
                                : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                            }`}
                          >
                            <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                          </span>
                        </button>
                      )}
                      {onTogglePreviewUpdates && (
                        <button
                          type="button"
                          role="switch"
                          aria-checked={previewUpdatesEnabled}
                          onClick={() => {
                            if (!previewUpdatesEnabled) {
                              setSettingsMenuOpen(false);
                            }
                            onTogglePreviewUpdates();
                          }}
                          className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-start justify-between gap-2.5 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                        >
                          <div className="min-w-0 flex-1">
                            <div className="flex items-center gap-1.5">
                              <FlaskConical
                                className={`w-3.5 h-3.5 shrink-0 ${
                                  previewUpdatesEnabled
                                    ? 'text-amber-500 dark:text-amber-400'
                                    : 'text-neutral-400 dark:text-neutral-500'
                                }`}
                              />
                              <span>预览版更新</span>
                            </div>
                            <div className="text-[10.5px] leading-snug text-neutral-400 dark:text-neutral-500 mt-0.5">
                              {previewUpdatesEnabled
                                ? '优先获取最新预览版，关闭后将于下个正式版恢复稳定通道'
                                : pendingStableReturn
                                  ? '已切回正式版通道，将在下一次正式版发布时检查更新'
                                  : '开启后检查并下载预览版，不会自动重启'}
                            </div>
                          </div>
                          <span
                            className={`mt-0.5 w-7 h-4 rounded-full p-0.5 transition-colors flex items-center shrink-0 ${
                              previewUpdatesEnabled
                                ? 'bg-amber-500 justify-end'
                                : 'bg-neutral-300 dark:bg-neutral-600 justify-start'
                            }`}
                          >
                            <span className="w-3 h-3 rounded-full bg-white shadow-xs" />
                          </span>
                        </button>
                      )}
                      {onCheckForUpdates && (
                        <button
                          type="button"
                          onClick={() => {
                            setSettingsMenuOpen(false);
                            onCheckForUpdates();
                          }}
                          className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center justify-between gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                        >
                          <span className="flex items-center gap-2 min-w-0">
                            {checkingForUpdates ? (
                              <Loader2 className="w-3.5 h-3.5 shrink-0 animate-spin text-[#007AFF] dark:text-[#409CFF]" />
                            ) : (
                              <Sparkles className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />
                            )}
                            <span
                              className="truncate"
                              title={
                                updateAvailableVersion
                                  ? `查看新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}`
                                  : undefined
                              }
                            >
                              {updateAvailableVersion
                                ? `查看新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}`
                                : '检查更新'}
                            </span>
                          </span>
                          {updateAvailableVersion && (
                            <span
                              className={`px-1.5 py-0.5 rounded-[4px] text-[10px] font-semibold whitespace-nowrap shrink-0 ${
                                /-release(?:\.g[0-9a-f]{12})?$/i.test(updateAvailableVersion)
                                  ? 'bg-amber-500/15 text-amber-700 dark:text-amber-300'
                                  : 'bg-[#007AFF]/15 text-[#007AFF] dark:text-[#409CFF]'
                              }`}
                            >
                              {/-release(?:\.g[0-9a-f]{12})?$/i.test(updateAvailableVersion)
                                ? 'PREVIEW'
                                : 'NEW'}
                            </span>
                          )}
                        </button>
                      )}
                    </>
                  )}
                  {onOpenFeedback && (
                    <>
                      <div className="my-1.5 h-px bg-neutral-200/80 dark:bg-white/[0.08]" />
                      <div className="px-2 py-1 text-[11px] font-semibold tracking-wide text-neutral-500 dark:text-neutral-400">
                        反馈与支持
                      </div>
                      <button
                        type="button"
                        onClick={() => {
                          setSettingsMenuOpen(false);
                          onOpenFeedback();
                        }}
                        className="w-full px-2 py-2 rounded-[6px] text-left text-[12.5px] flex items-center gap-2 text-neutral-700 dark:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.07] transition-colors cursor-pointer"
                      >
                        <MessageSquareText className="w-3.5 h-3.5 shrink-0 text-[#007AFF] dark:text-[#409CFF]" />
                        <div className="min-w-0 flex-1">
                          <div>意见反馈</div>
                          <div className="text-[10.5px] text-neutral-400 dark:text-neutral-500 truncate">
                            填写反馈与附件，可选附带诊断日志摘要
                          </div>
                        </div>
                      </button>
                    </>
                  )}
                </div>
              )}
            </div>
          )}
        </div>
      </div>
    </header>
  );
};
