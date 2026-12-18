import { CloseWindowAction, TrayClickAction, TrayPreferences } from '../types';

export const TRAY_PREFERENCES_STORAGE_KEY = 'filer:tray-preferences:v1';

export const DEFAULT_TRAY_PREFERENCES: TrayPreferences = {
  showTrayIcon: true,
  closeAction: 'minimize_to_tray',
  minimizeToTrayOnMinimize: false,
  startMinimizedToTray: false,
  launchAtStartup: false,
  trayClickAction: 'toggle_window',
  showTrayBalloonNotifications: true,
  keepMountsAliveInTray: true,
  promptOnFirstCloseAfterUpdate: true,
  lastPromptedVersion: null,
};

function isCloseWindowAction(value: unknown): value is CloseWindowAction {
  return value === 'ask' || value === 'minimize_to_tray' || value === 'exit';
}

function isTrayClickAction(value: unknown): value is TrayClickAction {
  return value === 'toggle_window' || value === 'show_window' || value === 'new_tab';
}

export function normalizeTrayPreferences(
  input?: Partial<TrayPreferences> | null,
  fallback: TrayPreferences = DEFAULT_TRAY_PREFERENCES
): TrayPreferences {
  if (!input || typeof input !== 'object') {
    return { ...fallback };
  }

  return {
    showTrayIcon:
      typeof input.showTrayIcon === 'boolean' ? input.showTrayIcon : fallback.showTrayIcon,
    closeAction: isCloseWindowAction(input.closeAction)
      ? input.closeAction
      : fallback.closeAction,
    minimizeToTrayOnMinimize:
      typeof input.minimizeToTrayOnMinimize === 'boolean'
        ? input.minimizeToTrayOnMinimize
        : fallback.minimizeToTrayOnMinimize,
    startMinimizedToTray:
      typeof input.startMinimizedToTray === 'boolean'
        ? input.startMinimizedToTray
        : fallback.startMinimizedToTray,
    launchAtStartup:
      typeof input.launchAtStartup === 'boolean'
        ? input.launchAtStartup
        : fallback.launchAtStartup,
    trayClickAction: isTrayClickAction(input.trayClickAction)
      ? input.trayClickAction
      : fallback.trayClickAction,
    showTrayBalloonNotifications:
      typeof input.showTrayBalloonNotifications === 'boolean'
        ? input.showTrayBalloonNotifications
        : fallback.showTrayBalloonNotifications,
    keepMountsAliveInTray:
      typeof input.keepMountsAliveInTray === 'boolean'
        ? input.keepMountsAliveInTray
        : fallback.keepMountsAliveInTray,
    promptOnFirstCloseAfterUpdate:
      typeof input.promptOnFirstCloseAfterUpdate === 'boolean'
        ? input.promptOnFirstCloseAfterUpdate
        : fallback.promptOnFirstCloseAfterUpdate,
    lastPromptedVersion:
      input.lastPromptedVersion === undefined
        ? fallback.lastPromptedVersion ?? null
        : input.lastPromptedVersion,
  };
}

export function loadCachedTrayPreferences(): TrayPreferences {
  if (typeof window === 'undefined') {
    return { ...DEFAULT_TRAY_PREFERENCES };
  }
  try {
    const raw = window.localStorage.getItem(TRAY_PREFERENCES_STORAGE_KEY);
    if (!raw) return { ...DEFAULT_TRAY_PREFERENCES };
    const parsed = JSON.parse(raw) as Partial<TrayPreferences>;
    return normalizeTrayPreferences(parsed, DEFAULT_TRAY_PREFERENCES);
  } catch {
    return { ...DEFAULT_TRAY_PREFERENCES };
  }
}

export function saveCachedTrayPreferences(prefs: TrayPreferences): void {
  if (typeof window === 'undefined') return;
  try {
    window.localStorage.setItem(TRAY_PREFERENCES_STORAGE_KEY, JSON.stringify(prefs));
  } catch {
    // Ignore storage quota or privacy-mode restrictions.
  }
}

export type ClosePromptReason = 'post_update' | 'ask_on_close';

export function shouldShowClosePrompt(
  prefs: TrayPreferences,
  appVersion: string
): { show: boolean; reason: ClosePromptReason | null } {
  if (!prefs.showTrayIcon) {
    return { show: false, reason: null };
  }
  if (
    prefs.promptOnFirstCloseAfterUpdate &&
    prefs.lastPromptedVersion !== appVersion
  ) {
    return { show: true, reason: 'post_update' };
  }
  if (prefs.closeAction === 'ask') {
    return { show: true, reason: 'ask_on_close' };
  }
  return { show: false, reason: null };
}

export function getCloseActionLabel(action: CloseWindowAction): string {
  switch (action) {
    case 'minimize_to_tray':
      return '最小化到系统托盘';
    case 'exit':
      return '直接退出 Filer';
    case 'ask':
      return '每次关闭时询问';
  }
}

export function getTrayClickActionLabel(action: TrayClickAction): string {
  switch (action) {
    case 'toggle_window':
      return '显示或隐藏主窗口';
    case 'show_window':
      return '始终显示并置顶主窗口';
    case 'new_tab':
      return '显示主窗口并新建标签页';
  }
}
