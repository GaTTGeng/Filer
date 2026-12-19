import React, { useEffect, useState } from 'react';
import {
  SlidersHorizontal,
  Palette,
  Sparkles,
  Keyboard,
  Info,
  X,
  LayoutGrid,
  List,
  Columns3,
  GalleryHorizontal,
  ArrowUp,
  ArrowDown,
  FlaskConical,
  Loader2,
  MessageSquareText,
  RotateCcw,
  Check,
  PanelBottom,
  Bell,
  Menu,
  ArrowDownToLine,
} from 'lucide-react';
import {
  AppearanceTheme,
  CloseWindowAction,
  SidebarSectionCollapsed,
  SortDirection,
  SortField,
  TrayClickAction,
  TrayPreferences,
  TrayPreferencesPatch,
  UiDensity,
  ViewMode,
} from '../types';
import { DEFAULT_TRAY_PREFERENCES } from '../utils/tray';
import { formatUpdateVersionForDisplay, getUpdateVersionDisplay } from '../utils/updates';
import { ModalOverlay } from './ModalOverlay';
import { HelpTip } from './HelpTip';
import { FilerAppIcon } from './FilerAppIcon';
import { Select } from './Select';

export type SettingsCategory = 'general' | 'appearance' | 'tray' | 'updates' | 'shortcuts' | 'about';

interface SettingsModalProps {
  open: boolean;
  initialCategory?: SettingsCategory;
  onClose: () => void;
  // Appearance
  appearanceTheme: AppearanceTheme;
  onChangeAppearanceTheme: (theme: AppearanceTheme) => void;
  uiDensity: UiDensity;
  onChangeUiDensity: (density: UiDensity) => void;
  sidebarCollapsed: boolean;
  onToggleSidebar: () => void;
  inspectorOpen: boolean;
  onToggleInspector: () => void;
  sidebarSections: SidebarSectionCollapsed;
  onToggleSidebarSection: (key: keyof SidebarSectionCollapsed) => void;
  // General & browsing
  viewMode: ViewMode;
  onViewModeChange: (mode: ViewMode) => void;
  sortField: SortField;
  sortDirection: SortDirection;
  onSortFieldChange: (field: SortField) => void;
  onSortDirectionChange: (direction: SortDirection) => void;
  restoreTabsOnStartup: boolean;
  onToggleRestoreTabs: () => void;
  rememberWindowBounds: boolean;
  onToggleRememberWindowBounds: () => void;
  showHiddenFiles: boolean;
  onToggleShowHiddenFiles: () => void;
  showJunctions: boolean;
  onToggleShowJunctions: () => void;
  // Updates
  appVersion: string;
  autoCheckUpdates: boolean;
  onToggleAutoCheckUpdates: () => void;
  previewUpdatesEnabled: boolean;
  pendingStableReturn: boolean;
  onTogglePreviewUpdates: () => void;
  checkingForUpdates: boolean;
  updateAvailableVersion: string | null;
  onCheckForUpdates: () => void;
  // System Tray
  trayPreferences?: TrayPreferences;
  onUpdateTrayPreferences?: (patch: TrayPreferencesPatch) => void;
  onPreviewTrayMenu?: () => void;
  onPreviewClosePrompt?: () => void;
  onPreviewTrayBalloon?: () => void;
  onResetFirstClosePrompt?: () => void;
  // Feedback & maintenance
  onOpenFeedback: () => void;
  onResetPreferences: () => void;
}

const SwitchControl: React.FC<{
  checked: boolean;
  onToggle: () => void;
  ariaLabel: string;
  ariaKeyShortcuts?: string;
  accent?: 'blue' | 'amber';
  disabled?: boolean;
}> = ({ checked, onToggle, ariaLabel, ariaKeyShortcuts, accent = 'blue', disabled = false }) => (
  <button
    type="button"
    role="switch"
    aria-label={ariaLabel}
    aria-checked={checked}
    aria-keyshortcuts={ariaKeyShortcuts}
    disabled={disabled}
    onClick={onToggle}
    className={`w-9 h-[20px] rounded-full p-0.5 transition-all duration-180 flex items-center shrink-0 cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-[#007AFF]/50 ${
      checked
        ? accent === 'amber'
          ? 'bg-amber-500 glass:bg-amber-500/78 glass:backdrop-blur-md glass:shadow-[inset_1px_1px_3px_rgba(255,255,255,0.28),0_2px_10px_rgba(245,158,11,0.26)] justify-end'
          : 'bg-[#007AFF] glass:bg-[#007AFF]/78 glass:backdrop-blur-md glass:shadow-[inset_1px_1px_3px_rgba(255,255,255,0.28),0_2px_10px_rgba(0,122,255,0.26)] justify-end'
        : 'bg-neutral-300 dark:bg-neutral-600 glass:bg-slate-900/[0.11] glass:backdrop-blur-md glass:shadow-[inset_0_1px_3px_rgba(15,23,42,0.08),inset_0_0_6px_rgba(255,255,255,0.12)] justify-start'
    }`}
  >
    <span className="w-4 h-4 rounded-full bg-white glass:bg-white/92 shadow-xs glass:shadow-[0_1px_4px_rgba(15,23,42,0.18)] transition-transform" />
  </button>
);

const SettingRow: React.FC<{
  label: React.ReactNode;
  help?: string;
  control: React.ReactNode;
}> = ({ label, help, control }) => (
  <div className="flex items-center justify-between gap-4 py-2.5">
    <div className="flex items-center gap-1.5 min-w-0 text-[13px] text-neutral-800 dark:text-neutral-200">
      <span className="truncate">{label}</span>
      {help && <HelpTip text={help} />}
    </div>
    <div className="shrink-0">{control}</div>
  </div>
);

const SectionTitle: React.FC<{ children: React.ReactNode }> = ({ children }) => (
  <h3 className="text-[11.5px] font-semibold tracking-wide text-neutral-500 dark:text-neutral-400 uppercase mb-1.5">
    {children}
  </h3>
);

const SHORTCUT_GROUPS: Array<{
  title: string;
  items: Array<{ label: string; keys: string[] }>;
}> = [
  {
    title: '导航与标签页',
    items: [
      { label: '新建标签页', keys: ['Ctrl', 'T'] },
      { label: '编辑地址栏', keys: ['Ctrl', 'L'] },
      { label: '搜索文件', keys: ['Ctrl', 'F'] },
      { label: '后退 / 前进', keys: ['Alt', '← / →'] },
    ],
  },
  {
    title: '文件操作',
    items: [
      { label: '快速预览', keys: ['Space'] },
      { label: '重命名', keys: ['F2'] },
      { label: '复制 / 剪切 / 粘贴', keys: ['Ctrl', 'C / X / V'] },
      { label: '移至回收站 / 永久删除', keys: ['Del / Shift+Del'] },
    ],
  },
  {
    title: '视图与界面',
    items: [
      { label: '显示 / 隐藏文件', keys: ['Ctrl', 'H'] },
      { label: '切换左侧边栏', keys: ['Ctrl', 'B'] },
      { label: '切换简介面板', keys: ['Ctrl', 'I'] },
      { label: '打开偏好设置', keys: ['Ctrl', ','] },
    ],
  },
];

export const SettingsModal: React.FC<SettingsModalProps> = ({
  open,
  initialCategory = 'general',
  onClose,
  appearanceTheme,
  onChangeAppearanceTheme,
  uiDensity,
  onChangeUiDensity,
  sidebarCollapsed,
  onToggleSidebar,
  inspectorOpen,
  onToggleInspector,
  sidebarSections,
  onToggleSidebarSection,
  viewMode,
  onViewModeChange,
  sortField,
  sortDirection,
  onSortFieldChange,
  onSortDirectionChange,
  restoreTabsOnStartup,
  onToggleRestoreTabs,
  rememberWindowBounds,
  onToggleRememberWindowBounds,
  showHiddenFiles,
  onToggleShowHiddenFiles,
  showJunctions,
  onToggleShowJunctions,
  appVersion,
  autoCheckUpdates,
  onToggleAutoCheckUpdates,
  previewUpdatesEnabled,
  pendingStableReturn,
  onTogglePreviewUpdates,
  checkingForUpdates,
  updateAvailableVersion,
  onCheckForUpdates,
  trayPreferences = DEFAULT_TRAY_PREFERENCES,
  onUpdateTrayPreferences,
  onPreviewTrayMenu,
  onPreviewClosePrompt,
  onPreviewTrayBalloon,
  onResetFirstClosePrompt,
  onOpenFeedback,
  onResetPreferences,
}) => {
  const [activeCategory, setActiveCategory] = useState<SettingsCategory>(initialCategory);

  useEffect(() => {
    if (open) {
      setActiveCategory(initialCategory);
    }
  }, [open, initialCategory]);

  useEffect(() => {
    if (!open) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [open, onClose]);

  if (!open) return null;

  const versionDisplay = getUpdateVersionDisplay(appVersion);
  const isPreviewAvailable = Boolean(
    updateAvailableVersion && /-release(?:\.g[0-9a-f]{12})?$/i.test(updateAvailableVersion)
  );
  const updateTray = (patch: TrayPreferencesPatch) => {
    onUpdateTrayPreferences?.(patch);
  };
  const trayEnabled = trayPreferences.showTrayIcon;
  const isFirstCloseAcknowledged = trayPreferences.lastPromptedVersion === appVersion;

  const categories: Array<{
    id: SettingsCategory;
    label: string;
    icon: React.ReactNode;
    dot?: boolean;
  }> = [
    { id: 'general', label: '常规', icon: <SlidersHorizontal className="w-4 h-4" /> },
    { id: 'appearance', label: '外观', icon: <Palette className="w-4 h-4" /> },
    { id: 'tray', label: '系统托盘', icon: <PanelBottom className="w-4 h-4" /> },
    {
      id: 'updates',
      label: '软件更新',
      icon: <Sparkles className="w-4 h-4" />,
      dot: Boolean(updateAvailableVersion),
    },
    { id: 'shortcuts', label: '快捷键', icon: <Keyboard className="w-4 h-4" /> },
    { id: 'about', label: '反馈与关于', icon: <Info className="w-4 h-4" /> },
  ];

  const viewOptions: Array<{ mode: ViewMode; label: string; icon: React.ReactNode }> = [
    { mode: 'icons', label: '图标', icon: <LayoutGrid className="w-3.5 h-3.5" /> },
    { mode: 'list', label: '列表', icon: <List className="w-3.5 h-3.5" /> },
    { mode: 'columns', label: '分栏', icon: <Columns3 className="w-3.5 h-3.5" /> },
    { mode: 'gallery', label: '画廊', icon: <GalleryHorizontal className="w-3.5 h-3.5" /> },
  ];

  const sortOptions: Array<{ field: SortField; label: string }> = [
    { field: 'name', label: '名称' },
    { field: 'modifiedAt', label: '修改日期' },
    { field: 'size', label: '大小' },
    { field: 'kind', label: '种类' },
  ];

  const themeCards: Array<{
    id: AppearanceTheme;
    label: string;
    help?: string;
    preview: React.ReactNode;
  }> = [
    {
      id: 'light',
      label: '浅色',
      preview: (
        <div className="h-[72px] w-full rounded-[8px] border border-neutral-200 bg-[#F4F5F7] overflow-hidden flex">
          <div className="w-[30%] h-full bg-[#ECEEF1] border-r border-neutral-200/90 p-2 space-y-1.5">
            <div className="h-1.5 w-8 rounded-full bg-neutral-300" />
            <div className="h-2.5 w-full rounded-[3px] bg-[#007AFF]/18" />
            <div className="h-1.5 w-7 rounded-full bg-neutral-300/80" />
          </div>
          <div className="flex-1 bg-white p-2 flex flex-col gap-1.5">
            <div className="h-2 w-14 rounded-full bg-neutral-200" />
            <div className="grid grid-cols-3 gap-1.5 pt-1">
              <div className="h-5 rounded-[4px] bg-neutral-100 border border-neutral-200/70" />
              <div className="h-5 rounded-[4px] bg-neutral-100 border border-neutral-200/70" />
              <div className="h-5 rounded-[4px] bg-neutral-100 border border-neutral-200/70" />
            </div>
          </div>
        </div>
      ),
    },
    {
      id: 'dark',
      label: '深色',
      preview: (
        <div className="h-[72px] w-full rounded-[8px] border border-white/12 bg-[#141517] overflow-hidden flex">
          <div className="w-[30%] h-full bg-[#1C1D20] border-r border-white/[0.08] p-2 space-y-1.5">
            <div className="h-1.5 w-8 rounded-full bg-white/20" />
            <div className="h-2.5 w-full rounded-[3px] bg-[#0A84FF]/35" />
            <div className="h-1.5 w-7 rounded-full bg-white/15" />
          </div>
          <div className="flex-1 bg-[#141517] p-2 flex flex-col gap-1.5">
            <div className="h-2 w-14 rounded-full bg-white/20" />
            <div className="grid grid-cols-3 gap-1.5 pt-1">
              <div className="h-5 rounded-[4px] bg-white/[0.06] border border-white/[0.08]" />
              <div className="h-5 rounded-[4px] bg-white/[0.06] border border-white/[0.08]" />
              <div className="h-5 rounded-[4px] bg-white/[0.06] border border-white/[0.08]" />
            </div>
          </div>
        </div>
      ),
    },
    {
      id: 'glass',
      label: '液态玻璃',
      help: '通透折射玻璃层次与柔和光晕质感',
      preview: (
        <div
          className="h-[72px] w-full rounded-[8px] border border-slate-900/[0.09] overflow-hidden flex relative shadow-[inset_1px_1px_4px_rgba(255,255,255,0.32)]"
          style={{
            background:
              'radial-gradient(75% 75% at 15% 15%, rgba(80,174,255,0.52), transparent 70%), radial-gradient(70% 70% at 88% 20%, rgba(158,144,255,0.44), transparent 70%), linear-gradient(145deg, #cde0f4 0%, #dde6f4 50%, #cbdef0 100%)',
          }}
        >
          <div className="w-[32%] h-full bg-white/16 backdrop-blur-md border-r border-slate-900/[0.08] p-2 space-y-1.5 shadow-[inset_1px_1px_3px_rgba(255,255,255,0.24)]">
            <div className="h-1.5 w-8 rounded-full bg-slate-700/25" />
            <div className="h-2.5 w-full rounded-[3px] bg-[#007AFF]/18 border border-[#007AFF]/26 shadow-[inset_1px_1px_2px_rgba(255,255,255,0.26)]" />
            <div className="h-1.5 w-7 rounded-full bg-slate-700/20" />
          </div>
          <div className="flex-1 bg-white/12 backdrop-blur-md p-2 flex flex-col gap-1.5">
            <div className="h-2 w-14 rounded-full bg-slate-700/25" />
            <div className="grid grid-cols-3 gap-1.5 pt-1">
              <div className="h-5 rounded-[5px] bg-white/22 border border-slate-900/[0.08] shadow-[inset_1px_1px_2px_rgba(255,255,255,0.26)]" />
              <div className="h-5 rounded-[5px] bg-[#007AFF]/14 border border-[#007AFF]/28 shadow-[inset_1px_1px_2px_rgba(255,255,255,0.26)]" />
              <div className="h-5 rounded-[5px] bg-white/22 border border-slate-900/[0.08] shadow-[inset_1px_1px_2px_rgba(255,255,255,0.26)]" />
            </div>
          </div>
        </div>
      ),
    },
  ];

  const currentCategoryTitle =
    categories.find((c) => c.id === activeCategory)?.label ?? '常规';

  return (
    <ModalOverlay
      role="dialog"
      ariaModal
      ariaLabelledBy="settings-modal-title"
      onBackdropClick={onClose}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-[740px] h-[540px] max-h-[calc(100vh-36px)] flex rounded-[14px] bg-white dark:bg-[#1F2126] glass-modal-card border border-neutral-200/90 dark:border-white/[0.12] shadow-2xl overflow-hidden text-neutral-900 dark:text-neutral-100 select-none"
      >
        {/* Left Category Menu */}
        <aside className="w-[188px] shrink-0 h-full flex flex-col bg-[#F5F6F8] dark:bg-[#191B1F] glass:bg-slate-900/[0.03] border-r border-neutral-200/85 dark:border-white/[0.08] glass:border-slate-900/[0.09]">
          <div className="h-[52px] px-4 flex items-center shrink-0">
            <h2
              id="settings-modal-title"
              className="text-[14.5px] font-semibold tracking-tight text-neutral-900 dark:text-white"
            >
              设置
            </h2>
          </div>

          <nav
            role="tablist"
            aria-label="设置分类"
            aria-orientation="vertical"
            className="flex-1 px-2.5 pb-3 space-y-0.5 overflow-y-auto"
          >
            {categories.map((cat) => {
              const active = activeCategory === cat.id;
              return (
                <button
                  key={cat.id}
                  type="button"
                  role="tab"
                  aria-selected={active}
                  onClick={() => setActiveCategory(cat.id)}
                  className={`w-full flex items-center justify-between gap-2 px-2.5 py-2 rounded-[8px] text-[13px] transition-all cursor-pointer ${
                    active
                      ? 'bg-[#007AFF]/12 text-[#007AFF] dark:text-[#409CFF] glass-active-pill font-medium'
                      : 'text-neutral-700 dark:text-neutral-300 hover:bg-black/[0.045] dark:hover:bg-white/[0.06] glass:hover:bg-slate-900/[0.06]'
                  }`}
                >
                  <span className="flex items-center gap-2.5 min-w-0">
                    <span className="shrink-0 opacity-85">{cat.icon}</span>
                    <span className="truncate">{cat.label}</span>
                  </span>
                  {cat.dot && (
                    <span className="w-2 h-2 rounded-full bg-[#007AFF] shrink-0" />
                  )}
                </button>
              );
            })}
          </nav>

          <div className="px-4 py-3 border-t border-neutral-200/75 dark:border-white/[0.06] glass:border-slate-900/[0.08] text-[11px] font-mono tabular-nums text-neutral-400 dark:text-neutral-500 glass:text-slate-600/80">
            Filer v{versionDisplay.label}
          </div>
        </aside>

        {/* Right Content Area */}
        <section className="flex-1 min-w-0 h-full flex flex-col bg-white dark:bg-[#1F2126] glass:bg-transparent">
          {/* Top Header */}
          <div className="h-[52px] shrink-0 px-6 flex items-center justify-between border-b border-neutral-200/75 dark:border-white/[0.07] glass:border-slate-900/[0.08]">
            <h3 className="text-[14px] font-semibold text-neutral-900 dark:text-white">
              {currentCategoryTitle}
            </h3>
            <button
              type="button"
              aria-label="关闭设置窗口"
              onClick={onClose}
              className="p-1.5 rounded-[7px] text-neutral-400 hover:text-neutral-700 dark:hover:text-neutral-200 hover:bg-black/[0.05] dark:hover:bg-white/[0.08] glass:hover:bg-slate-900/[0.06] transition-colors cursor-pointer"
            >
              <X className="w-4 h-4" />
            </button>
          </div>

          {/* Scrollable Panel Body */}
          <div className="flex-1 min-h-0 overflow-y-auto px-6 py-5 space-y-6">
            {activeCategory === 'general' && (
              <>
                <div>
                  <SectionTitle>浏览</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="默认视图"
                      control={
                        <div className="inline-flex items-center p-0.5 rounded-[8px] bg-neutral-100 dark:bg-white/[0.06] glass-segmented-track border border-neutral-200/70 dark:border-white/[0.07]">
                          {viewOptions.map((opt) => {
                            const active = viewMode === opt.mode;
                            return (
                              <button
                                key={opt.mode}
                                type="button"
                                onClick={() => onViewModeChange(opt.mode)}
                                className={`inline-flex items-center gap-1 px-2.5 py-1 rounded-[6px] text-[12px] font-medium transition-all cursor-pointer ${
                                  active
                                    ? 'bg-white dark:bg-[#2F3239] glass-active-pill text-[#007AFF] dark:text-[#409CFF] shadow-xs'
                                    : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200 glass:hover:bg-white/25'
                                }`}
                              >
                                {opt.icon}
                                <span>{opt.label}</span>
                              </button>
                            );
                          })}
                        </div>
                      }
                    />
                    <SettingRow
                      label="排序方式"
                      control={
                        <div className="flex items-center gap-2">
                          <Select
                            ariaLabel="排序字段"
                            value={sortField}
                            options={sortOptions.map((opt) => ({
                              value: opt.field,
                              label: opt.label,
                            }))}
                            onChange={onSortFieldChange}
                          />
                          <button
                            type="button"
                            aria-label={sortDirection === 'asc' ? '当前升序，点击切换降序' : '当前降序，点击切换升序'}
                            onClick={() =>
                              onSortDirectionChange(sortDirection === 'asc' ? 'desc' : 'asc')
                            }
                            className="h-[32px] inline-flex items-center gap-1 px-3 rounded-[7px] text-[12px] font-medium bg-neutral-100/80 dark:bg-white/[0.07] glass-surface-control border border-neutral-200/80 dark:border-white/[0.1] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.12] transition-all cursor-pointer"
                          >
                            {sortDirection === 'asc' ? (
                              <>
                                <ArrowUp className="w-3.5 h-3.5" />
                                <span>升序</span>
                              </>
                            ) : (
                              <>
                                <ArrowDown className="w-3.5 h-3.5" />
                                <span>降序</span>
                              </>
                            )}
                          </button>
                        </div>
                      }
                    />
                  </div>
                </div>

                <div>
                  <SectionTitle>文件显示</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="显示隐藏文件"
                      help="显示以 . 开头或带有系统隐藏属性的文件（快捷键 Ctrl+H）"
                      control={
                        <SwitchControl
                          checked={showHiddenFiles}
                          onToggle={onToggleShowHiddenFiles}
                          ariaLabel="显示隐藏文件"
                          ariaKeyShortcuts="Control+h Control+Shift+."
                        />
                      }
                    />
                    <SettingRow
                      label="显示目录联接（Junction）"
                      help="在本地磁盘中显示 Windows 目录联接与重解析点"
                      control={
                        <SwitchControl
                          checked={showJunctions}
                          onToggle={onToggleShowJunctions}
                          ariaLabel="显示目录联接（Junction）"
                        />
                      }
                    />
                  </div>
                </div>

                <div>
                  <SectionTitle>会话与窗口</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="启动时恢复上次标签页"
                      control={
                        <SwitchControl
                          checked={restoreTabsOnStartup}
                          onToggle={onToggleRestoreTabs}
                          ariaLabel="启动时恢复上次标签页"
                        />
                      }
                    />
                    <SettingRow
                      label="记住上次窗口位置与尺寸"
                      control={
                        <SwitchControl
                          checked={rememberWindowBounds}
                          onToggle={onToggleRememberWindowBounds}
                          ariaLabel="记住上次窗口位置与尺寸"
                        />
                      }
                    />
                  </div>
                </div>
              </>
            )}

            {activeCategory === 'appearance' && (
              <>
                <div>
                  <SectionTitle>主题风格</SectionTitle>
                  <div
                    role="radiogroup"
                    aria-label="外观主题"
                    className="grid grid-cols-3 gap-3 pt-1"
                  >
                    {themeCards.map((card) => {
                      const active = appearanceTheme === card.id;
                      return (
                        <button
                          key={card.id}
                          type="button"
                          role="radio"
                          aria-checked={active}
                          onClick={() => onChangeAppearanceTheme(card.id)}
                          className={`group flex flex-col gap-2 p-2 rounded-[11px] border text-left transition-all cursor-pointer ${
                            active
                              ? 'border-[#007AFF] bg-[#007AFF]/[0.06] dark:bg-[#0A84FF]/[0.12] glass-active-card ring-1 ring-[#007AFF]/30'
                              : 'border-neutral-200/90 dark:border-white/[0.09] glass-surface-control hover:border-neutral-300 dark:hover:border-white/20'
                          }`}
                        >
                          {card.preview}
                          <div className="flex items-center justify-between px-0.5">
                            <span className="inline-flex items-center gap-1 text-[12.5px] font-medium text-neutral-800 dark:text-neutral-100">
                              <span>{card.label}</span>
                              {card.help && <HelpTip text={card.help} />}
                            </span>
                            {active && (
                              <span className="w-4 h-4 rounded-full bg-[#007AFF] text-white flex items-center justify-center shrink-0">
                                <Check className="w-2.5 h-2.5" strokeWidth={3} />
                              </span>
                            )}
                          </div>
                        </button>
                      );
                    })}
                  </div>
                </div>

                <div>
                  <SectionTitle>界面布局</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="列表密度"
                      control={
                        <div className="inline-flex items-center p-0.5 rounded-[8px] bg-neutral-100 dark:bg-white/[0.06] glass-segmented-track border border-neutral-200/70 dark:border-white/[0.07]">
                          {(
                            [
                              { id: 'comfortable', label: '标准' },
                              { id: 'compact', label: '紧凑' },
                            ] as const
                          ).map((opt) => {
                            const active = uiDensity === opt.id;
                            return (
                              <button
                                key={opt.id}
                                type="button"
                                onClick={() => onChangeUiDensity(opt.id)}
                                className={`px-3 py-1 rounded-[6px] text-[12px] font-medium transition-all cursor-pointer ${
                                  active
                                    ? 'bg-white dark:bg-[#2F3239] glass-active-pill text-[#007AFF] dark:text-[#409CFF] shadow-xs'
                                    : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200 glass:hover:bg-white/25'
                                }`}
                              >
                                {opt.label}
                              </button>
                            );
                          })}
                        </div>
                      }
                    />
                    <SettingRow
                      label="显示左侧边栏"
                      control={
                        <SwitchControl
                          checked={!sidebarCollapsed}
                          onToggle={onToggleSidebar}
                          ariaLabel="显示左侧边栏"
                        />
                      }
                    />
                    <SettingRow
                      label="显示右侧简介面板"
                      control={
                        <SwitchControl
                          checked={inspectorOpen}
                          onToggle={onToggleInspector}
                          ariaLabel="显示右侧简介面板"
                        />
                      }
                    />
                  </div>
                </div>

                <div>
                  <SectionTitle>侧边栏分组展开</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    {(
                      [
                        { key: 'favorites', label: '个人收藏' },
                        { key: 'local', label: '本地磁盘' },
                        { key: 'cloud', label: '云盘存储' },
                        { key: 'nfs', label: 'NFS 共享盘' },
                      ] as const
                    ).map((sec) => (
                      <SettingRow
                        key={sec.key}
                        label={sec.label}
                        control={
                          <SwitchControl
                            checked={!sidebarSections[sec.key]}
                            onToggle={() => onToggleSidebarSection(sec.key)}
                            ariaLabel={`展开${sec.label}`}
                          />
                        }
                      />
                    ))}
                  </div>
                </div>
              </>
            )}

            {activeCategory === 'tray' && (
              <>
                <div>
                  <SectionTitle>托盘与关闭行为</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="显示托盘图标"
                      control={
                        <SwitchControl
                          checked={trayEnabled}
                          onToggle={() => updateTray({ showTrayIcon: !trayEnabled })}
                          ariaLabel="显示托盘图标"
                        />
                      }
                    />
                    <SettingRow
                      label="关闭按钮行为"
                      control={
                        <div
                          className={`inline-flex items-center p-0.5 rounded-[8px] bg-neutral-100 dark:bg-white/[0.06] glass-segmented-track border border-neutral-200/70 dark:border-white/[0.07] ${
                            !trayEnabled ? 'opacity-45 pointer-events-none' : ''
                          }`}
                        >
                          {(
                            [
                              { id: 'minimize_to_tray', label: '最小化到托盘' },
                              { id: 'exit', label: '直接退出' },
                              { id: 'ask', label: '每次询问' },
                            ] as Array<{ id: CloseWindowAction; label: string }>
                          ).map((opt) => {
                            const active = trayPreferences.closeAction === opt.id;
                            return (
                              <button
                                key={opt.id}
                                type="button"
                                disabled={!trayEnabled}
                                onClick={() => updateTray({ closeAction: opt.id })}
                                className={`px-2.5 py-1 rounded-[6px] text-[12px] font-medium transition-all cursor-pointer whitespace-nowrap ${
                                  active
                                    ? 'bg-white dark:bg-[#2F3239] glass-active-pill text-[#007AFF] dark:text-[#409CFF] shadow-xs'
                                    : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200 glass:hover:bg-white/25'
                                }`}
                              >
                                {opt.label}
                              </button>
                            );
                          })}
                        </div>
                      }
                    />
                    <SettingRow
                      label="更新后首次关闭提示"
                      help="更新到新版本后，首次关闭窗口时提示选择行为。"
                      control={
                        <div className="flex items-center gap-2.5">
                          {trayEnabled &&
                            trayPreferences.promptOnFirstCloseAfterUpdate &&
                            isFirstCloseAcknowledged &&
                            onResetFirstClosePrompt && (
                              <button
                                type="button"
                                onClick={onResetFirstClosePrompt}
                                className="text-[11.5px] text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer"
                              >
                                重置提示
                              </button>
                            )}
                          <SwitchControl
                            checked={trayPreferences.promptOnFirstCloseAfterUpdate}
                            disabled={!trayEnabled}
                            onToggle={() =>
                              updateTray({
                                promptOnFirstCloseAfterUpdate:
                                  !trayPreferences.promptOnFirstCloseAfterUpdate,
                              })
                            }
                            ariaLabel="更新后首次关闭提示"
                          />
                        </div>
                      }
                    />
                    <SettingRow
                      label="最小化时隐藏到托盘"
                      control={
                        <SwitchControl
                          checked={trayPreferences.minimizeToTrayOnMinimize}
                          disabled={!trayEnabled}
                          onToggle={() =>
                            updateTray({
                              minimizeToTrayOnMinimize: !trayPreferences.minimizeToTrayOnMinimize,
                            })
                          }
                          ariaLabel="最小化时隐藏到托盘"
                        />
                      }
                    />
                    <SettingRow
                      label="单击托盘图标"
                      control={
                        <div className={!trayEnabled ? 'opacity-45 pointer-events-none' : ''}>
                          <Select<TrayClickAction>
                            ariaLabel="单击托盘图标"
                            value={trayPreferences.trayClickAction}
                            options={[
                              { value: 'toggle_window', label: '显示/隐藏窗口' },
                              { value: 'show_window', label: '显示主窗口' },
                              { value: 'new_tab', label: '新建标签页' },
                            ]}
                            onChange={(val) => updateTray({ trayClickAction: val })}
                          />
                        </div>
                      }
                    />
                    <SettingRow
                      label="托盘气泡通知"
                      control={
                        <SwitchControl
                          checked={trayPreferences.showTrayBalloonNotifications}
                          disabled={!trayEnabled}
                          onToggle={() =>
                            updateTray({
                              showTrayBalloonNotifications:
                                !trayPreferences.showTrayBalloonNotifications,
                            })
                          }
                          ariaLabel="托盘气泡通知"
                        />
                      }
                    />
                  </div>
                </div>

                <div>
                  <SectionTitle>启动与后台</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="开机自动启动"
                      control={
                        <SwitchControl
                          checked={trayPreferences.launchAtStartup}
                          onToggle={() =>
                            updateTray({ launchAtStartup: !trayPreferences.launchAtStartup })
                          }
                          ariaLabel="开机自动启动"
                        />
                      }
                    />
                    <SettingRow
                      label="启动时最小化到托盘"
                      control={
                        <SwitchControl
                          checked={trayPreferences.startMinimizedToTray}
                          disabled={!trayEnabled}
                          onToggle={() =>
                            updateTray({
                              startMinimizedToTray: !trayPreferences.startMinimizedToTray,
                            })
                          }
                          ariaLabel="启动时最小化到托盘"
                        />
                      }
                    />
                    <SettingRow
                      label="后台保持远程卷在线"
                      help="关闭后，驻留托盘且传输完成时会暂时断开远程卷，恢复窗口后重新连接。已映射 Windows 盘符的 NFS 卷仍保持在线。"
                      control={
                        <SwitchControl
                          checked={trayPreferences.keepMountsAliveInTray}
                          disabled={!trayEnabled}
                          onToggle={() =>
                            updateTray({
                              keepMountsAliveInTray: !trayPreferences.keepMountsAliveInTray,
                            })
                          }
                          ariaLabel="后台保持远程卷在线"
                        />
                      }
                    />
                    <SettingRow
                      label="预览交互"
                      control={
                        <div className="flex items-center gap-1.5 flex-wrap justify-end">
                          <button
                            type="button"
                            disabled={!trayEnabled || !onPreviewTrayMenu}
                            onClick={() => {
                              onClose();
                              onPreviewTrayMenu?.();
                            }}
                            className="inline-flex items-center gap-1 px-2.5 py-1 rounded-[7px] text-[12px] font-medium bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14] transition-all cursor-pointer disabled:opacity-40 disabled:pointer-events-none"
                          >
                            <Menu className="w-3.5 h-3.5" />
                            <span>托盘菜单</span>
                          </button>
                          <button
                            type="button"
                            disabled={!trayEnabled || !onPreviewClosePrompt}
                            onClick={() => {
                              onClose();
                              onPreviewClosePrompt?.();
                            }}
                            className="inline-flex items-center gap-1 px-2.5 py-1 rounded-[7px] text-[12px] font-medium bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14] transition-all cursor-pointer disabled:opacity-40 disabled:pointer-events-none"
                          >
                            <ArrowDownToLine className="w-3.5 h-3.5" />
                            <span>关闭提示</span>
                          </button>
                          <button
                            type="button"
                            disabled={!trayEnabled || !onPreviewTrayBalloon}
                            onClick={() => onPreviewTrayBalloon?.()}
                            className="inline-flex items-center gap-1 px-2.5 py-1 rounded-[7px] text-[12px] font-medium bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14] transition-all cursor-pointer disabled:opacity-40 disabled:pointer-events-none"
                          >
                            <Bell className="w-3.5 h-3.5" />
                            <span>测试通知</span>
                          </button>
                        </div>
                      }
                    />
                  </div>
                </div>
              </>
            )}

            {activeCategory === 'updates' && (
              <>
                <div className="flex items-center justify-between gap-4 pb-4 border-b border-neutral-200/75 dark:border-white/[0.07] glass:border-slate-900/[0.08]">
                  <div className="min-w-0">
                    <div className="flex items-center gap-2 flex-wrap">
                      <span
                        title={`v${appVersion}`}
                        className="text-[14px] font-semibold font-mono tabular-nums text-neutral-900 dark:text-white"
                      >
                        v{versionDisplay.label}
                      </span>
                      {previewUpdatesEnabled ? (
                        <span className="text-[11px] font-medium text-amber-600 dark:text-amber-300">
                          预览通道
                        </span>
                      ) : pendingStableReturn ? (
                        <span className="text-[11px] font-medium text-[#007AFF] dark:text-[#409CFF]">
                          待切回正式版
                        </span>
                      ) : (
                        <span className="text-[11px] text-neutral-500 dark:text-neutral-400">
                          正式通道
                        </span>
                      )}
                    </div>
                    {versionDisplay.shortCommit && (
                      <div className="mt-0.5 text-[11.5px] font-mono text-neutral-400 dark:text-neutral-500">
                        提交 {versionDisplay.shortCommit}
                      </div>
                    )}
                  </div>

                  <button
                    type="button"
                    onClick={() => {
                      onClose();
                      onCheckForUpdates();
                    }}
                    className={`inline-flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-all cursor-pointer shrink-0 ${
                      updateAvailableVersion
                        ? 'bg-[#007AFF] hover:bg-[#0066D6] glass-primary-btn text-white'
                        : 'bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-800 dark:text-neutral-100 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14]'
                    }`}
                  >
                    {checkingForUpdates ? (
                      <Loader2 className="w-3.5 h-3.5 animate-spin" />
                    ) : (
                      <Sparkles className="w-3.5 h-3.5" />
                    )}
                    <span>
                      {updateAvailableVersion
                        ? `查看新版本 v${formatUpdateVersionForDisplay(updateAvailableVersion)}`
                        : '检查更新'}
                    </span>
                    {updateAvailableVersion && (
                      <span
                        className={`ml-0.5 text-[10px] font-semibold uppercase ${
                          isPreviewAvailable ? 'text-amber-200' : 'text-white/90'
                        }`}
                      >
                        {isPreviewAvailable ? 'PREVIEW' : 'NEW'}
                      </span>
                    )}
                  </button>
                </div>

                <div>
                  <SectionTitle>更新通道与策略</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="启动时自动检查更新"
                      control={
                        <SwitchControl
                          checked={autoCheckUpdates}
                          onToggle={onToggleAutoCheckUpdates}
                          ariaLabel="启动时自动检查更新"
                        />
                      }
                    />
                    <SettingRow
                      label={
                        <span className="inline-flex items-center gap-1.5">
                          <FlaskConical
                            className={`w-3.5 h-3.5 shrink-0 ${
                              previewUpdatesEnabled
                                ? 'text-amber-500 dark:text-amber-400'
                                : 'text-neutral-400 dark:text-neutral-500'
                            }`}
                          />
                          <span>预览版更新</span>
                        </span>
                      }
                      help="开启后检查并下载最新预览版，不会自动重启；关闭后将在下一次正式版发布时切回正式通道。"
                      control={
                        <SwitchControl
                          checked={previewUpdatesEnabled}
                          onToggle={() => {
                            if (!previewUpdatesEnabled) {
                              onClose();
                            }
                            onTogglePreviewUpdates();
                          }}
                          ariaLabel="预览版更新"
                          accent="amber"
                        />
                      }
                    />
                  </div>
                </div>
              </>
            )}

            {activeCategory === 'shortcuts' && (
              <div className="space-y-5">
                {SHORTCUT_GROUPS.map((group) => (
                  <div key={group.title}>
                    <SectionTitle>{group.title}</SectionTitle>
                    <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                      {group.items.map((item) => (
                        <div
                          key={item.label}
                          className="flex items-center justify-between gap-4 py-2 text-[12.5px]"
                        >
                          <span className="text-neutral-700 dark:text-neutral-200">
                            {item.label}
                          </span>
                          <div className="flex items-center gap-1">
                            {item.keys.map((k) => (
                              <kbd
                                key={k}
                                className="px-1.5 py-0.5 rounded-[5px] text-[11px] font-mono bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-600 dark:text-neutral-300"
                              >
                                {k}
                              </kbd>
                            ))}
                          </div>
                        </div>
                      ))}
                    </div>
                  </div>
                ))}
              </div>
            )}

            {activeCategory === 'about' && (
              <div className="space-y-6">
                <div className="flex items-center gap-3.5 pb-4 border-b border-neutral-200/75 dark:border-white/[0.07] glass:border-slate-900/[0.08]">
                  <FilerAppIcon className="w-12 h-12 shrink-0 drop-shadow-xs" />
                  <div className="min-w-0">
                    <div className="text-[15px] font-semibold text-neutral-900 dark:text-white">
                      Filer
                    </div>
                    <div className="text-[12px] font-mono tabular-nums text-neutral-500 dark:text-neutral-400">
                      v{versionDisplay.label}
                      {versionDisplay.shortCommit ? ` · ${versionDisplay.shortCommit}` : ''}
                    </div>
                  </div>
                </div>

                <div>
                  <SectionTitle>支持与维护</SectionTitle>
                  <div className="divide-y divide-neutral-200/70 dark:divide-white/[0.06] glass:divide-slate-900/[0.08]">
                    <SettingRow
                      label="意见反馈"
                      help="提交问题或建议，支持附带截图与脱敏诊断摘要"
                      control={
                        <button
                          type="button"
                          onClick={() => {
                            onClose();
                            onOpenFeedback();
                          }}
                          className="inline-flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-[#007AFF] hover:bg-[#0066D6] glass-primary-btn text-white transition-all cursor-pointer"
                        >
                          <MessageSquareText className="w-3.5 h-3.5" />
                          <span>打开反馈</span>
                        </button>
                      }
                    />
                    <SettingRow
                      label="恢复默认界面偏好"
                      help="将外观、密度、视图模式与排序方式恢复为默认设置"
                      control={
                        <button
                          type="button"
                          onClick={onResetPreferences}
                          className="inline-flex items-center gap-1.5 px-3.5 py-1.5 rounded-[7px] text-[12.5px] font-medium bg-neutral-100 dark:bg-white/[0.08] glass-surface-control border border-neutral-200/90 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200/70 dark:hover:bg-white/[0.14] transition-all cursor-pointer"
                        >
                          <RotateCcw className="w-3.5 h-3.5" />
                          <span>重置偏好</span>
                        </button>
                      }
                    />
                  </div>
                </div>
              </div>
            )}
          </div>
        </section>
      </div>
    </ModalOverlay>
  );
};
