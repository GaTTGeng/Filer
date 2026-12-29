export type StorageCategory = 'local' | 'cloud' | 'nfs';

export type ViewMode = 'icons' | 'list' | 'columns' | 'gallery';

export type AppearanceTheme = 'light' | 'dark' | 'glass';
export type UiDensity = 'comfortable' | 'compact';

export type SortField = 'name' | 'modifiedAt' | 'size' | 'kind';
export type SortDirection = 'asc' | 'desc';

export type ConflictResolution = 'fail' | 'overwrite' | 'keepBoth' | 'skip';

export type StorageErrorCode =
  | 'UNKNOWN'
  | 'INVALID_PATH'
  | 'VOLUME_NOT_FOUND'
  | 'VOLUME_ALREADY_REGISTERED'
  | 'VOLUME_NOT_MOUNTED'
  | 'PATH_NOT_FOUND'
  | 'PERMISSION_DENIED'
  | 'READ_ONLY_VOLUME'
  | 'ALREADY_EXISTS'
  | 'NOT_A_DIRECTORY'
  | 'IS_A_DIRECTORY'
  | 'DIRECTORY_NOT_EMPTY'
  | 'INVALID_OPERATION'
  | 'UNSUPPORTED_OPERATION'
  | 'INSUFFICIENT_SPACE'
  | 'NETWORK_TIMEOUT'
  | 'NETWORK_UNREACHABLE'
  | 'CANCELLED'
  | 'IO_ERROR';

export interface StorageErrorPayload {
  errorCode: StorageErrorCode;
  rpcCode: number;
  message: string;
  volumeId?: string;
  path?: string;
  retryable: boolean;
  details?: string;
}

export interface StorageAddress {
  volumeId: string;
  path: string; // Canonical POSIX-style virtual path starting with '/', root is '/'
}

export type ManagedDavAccess = 'readOnly' | 'uploadOnly' | 'manage' | 'unverified';

export interface StorageCapabilities {
  managedDavAccess?: ManagedDavAccess | null;
  supportsPosixMode: boolean;
  supportsRecycleBin: boolean;
  supportsSymlinks: boolean;
  supportsDirectoryWatch: boolean;
  supportsStreamingRead: boolean;
  supportsStreamingWrite: boolean;
  supportsCaseSensitiveNames: boolean;
  isReadOnly: boolean;
}

export interface NfsMountConfig {
  host: string;
  port: number;
  portmapPort?: number;
  exportPath: string;
  protocol: 'NFSv3 (TCP)' | 'NFSv4.1 (实验)';
  uid: number;
  gid: number;
  privilegedSourcePort: boolean;
  directoryCache: boolean;
  readOnly: boolean;
  authMode: 'AUTH_SYS' | 'RPCSEC_GSS';
  driveLetter?: string;
}

export interface NfsExportInfo {
  path: string;
  groups: string[];
}

export interface NfsDiscoverExportsRequest {
  host: string;
  /** NFSv4.1 only: list one level below this absolute pseudo-filesystem path. */
  pseudoPath?: string;
  port?: number;
  portmapPort?: number;
  protocol?: 'NFSv3 (TCP)' | 'NFSv4.1 (实验)';
  uid?: number;
  gid?: number;
  privilegedSourcePort?: boolean;
}

export interface NfsDiscoverExportsResult {
  host: string;
  protocol: string;
  exports: NfsExportInfo[];
}

export interface NfsMountRequest {
  volumeId?: string;
  displayName?: string;
  config: NfsMountConfig;
}

export interface NfsVolumeStat {
  volumeId: string;
  totalBytes: number;
  freeBytes: number;
  availableBytes: number;
  usedBytes: number;
  totalFiles: number;
  freeFiles: number;
  availableFiles: number;
}

export interface NfsAcl {
  owner?: string;
  group?: string;
  entries?: { type: number; flags: number; mask: number; who: string }[];
}

export interface NfsSetPosixModeRequest {
  volumeId: string;
  path: string;
  posixMode: number;
  guardCtimeSeconds?: number;
  guardCtimeNanoseconds?: number;
}

export interface NfsResolvedSymlink {
  volumeId: string;
  linkPath: string;
  rawTarget: string;
  targetPath: string;
  targetNode: FileNode;
}

export interface CloudMountConfig {
  provider: 'WebDAV' | 'BaiduNetdisk' | 'OneDrive' | 'AliyunDrive' | 'S3' | string;
  endpoint: string;
  bucketOrRoot: string;
  account: string;
  syncMode: '按需同步' | '离线镜像' | '直连挂载';
  readOnly?: boolean;
  allowInsecureTls?: boolean;
}

export interface WebDavPreset {
  id: string;
  name: string;
  badge: string;
  description: string;
  defaultDisplayName: string;
  defaultEndpoint: string;
  endpointPlaceholder?: string;
  requiresEndpointConfiguration?: boolean;
  usesBuiltInGateway?: boolean;
  unavailableReason?: string | null;
  defaultRoot: string;
  defaultLoginUrl: string;
  supportsWebLogin: boolean;
  preferredAuthMode: string;
  captureCookieNames: string[];
  captureTokenKeys: string[];
}

export type CloudGatewayState =
  | 'not_installed'
  | 'installing'
  | 'stopped'
  | 'starting'
  | 'running'
  | 'stopping'
  | 'error';

export interface CloudGatewayStatus {
  state: CloudGatewayState;
  installed: boolean;
  running: boolean;
  engineName: string;
  version?: string | null;
  binaryPath?: string | null;
  dataDirectory: string;
  port: number;
  endpoint: string;
  webUiUrl: string;
  managedCredentialKey: string;
  autoStart: boolean;
  processId?: number | null;
  errorMessage?: string | null;
  updatedAtUtc: string;
}

export interface CloudGatewayProgressEvent {
  stage: 'checking' | 'downloading' | 'verifying' | 'extracting' | 'completed' | 'error' | string;
  percent?: number | null;
  downloadedBytes: number;
  totalBytes?: number | null;
  message: string;
  updatedAtUtc: string;
}

export interface CloudGatewayPreferences {
  autoStart: boolean;
  port: number;
  customBinaryPath?: string | null;
}

export interface CloudPresetsResponse {
  presets: WebDavPreset[];
  webLoginSupported: boolean;
}

export interface CloudCredentialsInput {
  username?: string;
  password?: string;
  bearerToken?: string;
  cookieHeader?: string;
}

export interface CloudMountRequest {
  volumeId?: string;
  displayName?: string;
  config: CloudMountConfig;
  credentials?: CloudCredentialsInput;
  credentialKey?: string;
  autoMount?: boolean;
}

export interface CloudTestConnectionRequest {
  config: CloudMountConfig;
  credentials?: CloudCredentialsInput;
  credentialKey?: string;
}

export interface CloudTestConnectionResult {
  reachable: boolean;
  provider: string;
  endpoint: string;
  rootPath: string;
  serverBanner?: string;
  totalBytes: number;
  usedBytes: number;
  message: string;
}

export interface CloudWebLoginRequest {
  presetId?: string;
  loginUrl: string;
  targetEndpoint?: string;
  title?: string;
  captureCookieNames?: string[];
  captureTokenKeys?: string[];
  credentialKey?: string;
  label?: string;
}

export interface CloudWebLoginResult {
  captured: boolean;
  cancelled: boolean;
  credentialKey?: string;
  accountHint?: string;
  hasBearerToken: boolean;
  hasCookie: boolean;
  cookieCount: number;
  finalUrl?: string;
  message: string;
}

export interface SavedCloudMount {
  volumeId: string;
  displayName: string;
  config: CloudMountConfig;
  autoMount: boolean;
  credentialKey?: string;
  lastMountedAtUtc?: string;
}

export type LocalDriveType = 'fixed' | 'removable' | 'network';

export type VolumeConnectionState = 'connected' | 'disconnected' | 'reconnecting';

export interface NfsConnectionStateChangedEvent {
  volumeId: string;
  state: VolumeConnectionState;
  message?: string;
  errorCode?: string;
  updatedAtUtc: string;
}

export interface LogDiagnosticsInfo {
  logDirectory: string;
  currentLogFilePath?: string;
  retainedFileCount: number;
  totalSizeBytes: number;
  loggingEnabled: boolean;
}

export type ClientErrorKind = 'TypeError' | 'SyntaxError' | 'RangeError' | 'ReferenceError' | 'AbortError' | 'Other';

export interface ClientErrorReport {
  errorKind?: ClientErrorKind;
  source: string;
  message: string;
  stack?: string;
  componentStack?: string;
  url?: string;
  severity?: 'warning' | 'error' | 'critical';
  extra?: string;
}

export interface StorageVolume {
  id: string;
  name: string;
  subtitle: string;
  category: StorageCategory;
  rootFolderId: string;
  rootPath?: string; // Always '/' from backend providers
  mounted: boolean;
  traySuspended?: boolean;
  readOnly?: boolean;
  usedBytes: number;
  totalBytes: number;
  fileSystem: string;
  driveLetter?: string;
  driveType?: LocalDriveType;
  nfsConfig?: NfsMountConfig;
  cloudConfig?: CloudMountConfig;
  capabilities?: StorageCapabilities;
  connectionState?: VolumeConnectionState;
  connectionError?: string;
  lastCheckedAtUtc?: string;
}

export type SystemFolderKey = 'desktop' | 'documents' | 'downloads';

export interface SystemFolder {
  key: SystemFolderKey;
  name: string;
  nativePath: string;
  address: StorageAddress;
  nodeId: string;
  exists: boolean;
}

export type FileKind =
  | 'folder'
  | 'code'
  | 'image'
  | 'document'
  | 'archive'
  | 'video'
  | 'audio'
  | 'config'
  | 'symlink'
  | 'binary';

export interface FileNode {
  id: string;
  parentId: string | null;
  volumeId: string;
  path?: string; // Canonical virtual path within volumeId
  parentPath?: string | null;
  name: string;
  kind: FileKind;
  kindLabel: string;
  extension?: string;
  sizeBytes: number;
  modifiedAt: string; // ISO string
  createdAt: string;
  accessedAt?: string;
  changedAt?: string;
  starred?: boolean;
  trashed?: boolean;
  recycleBinItem?: RecycleBinItem;
  originalParentId?: string | null;
  isHidden?: boolean;
  isReadOnly?: boolean;
  isSystem?: boolean;
  // Preview payloads
  imageUrl?: string;
  imageDimensions?: string;
  textContent?: string;
  language?: string;
  symlinkTarget?: string;
  isSymlink?: boolean;
  isJunction?: boolean;
  // Protocol metadata
  posixMode?: number; // e.g. 0o755, 0o644
  uid?: number;
  gid?: number;
  inode?: number;
  cloudStatus?: '已同步' | '仅云端' | '正在同步';
  cloudShareEnabled?: boolean;
  etag?: string;
}

export interface DirectoryListing {
  address: StorageAddress;
  entries: FileNode[];
  listedAtUtc: string;
}

export type DirectoryChangeKind = 'created' | 'deleted' | 'changed' | 'renamed';

export interface DirectoryChangeItem {
  kind: DirectoryChangeKind;
  name: string;
  path: string;
  oldName?: string;
  oldPath?: string;
}

export interface DirectoryChangedEvent {
  volumeId: string;
  path: string;
  folderId: string;
  changes: DirectoryChangeItem[];
  rawEventCount: number;
  overflowed: boolean;
  requiresFullRefresh: boolean;
  emittedAtUtc: string;
}

export interface DirectoryWatchResult {
  watching: boolean;
  watchKey: string;
  volumeId: string;
  path: string;
  folderId: string;
}

export interface ListDirectoryOptions {
  bypassCache?: boolean;
  includeHidden?: boolean;
  resolveSymlinks?: boolean;
}

export interface CreateDirectoryOptions {
  createParents?: boolean;
  posixMode?: number;
}

export interface CreateFileOptions {
  templateId?: import('./utils/newFileTemplates').NewFileTemplate['id'];
  overwrite?: boolean;
  posixMode?: number;
}

export interface DeleteOptions {
  recursive?: boolean;
  useRecycleBin?: boolean;
}

export interface RecycleBinItem {
  id: string;
  name: string;
  originalPath?: string | null;
  deletedAtUtc?: string | null;
  sizeBytes?: number | null;
  isFolder: boolean;
  typeName?: string | null;
}

export interface RecycleBinInfo {
  supported: boolean;
  itemCount: number;
  totalBytes: number;
}

export type FilePreviewKind = 'text' | 'image' | 'video' | 'audio' | 'unsupported';

export interface FileThumbnail {
  jpeg: string; // Base64-encoded, bounded JPEG; dimensions refer to the original.
  width: number;
  height: number;
}

export interface FilePreview {
  kind: FilePreviewKind;
  mimeType: string;
  sizeBytes: number;
  textContent?: string;
  encoding?: string;
  truncated: boolean;
  bytesRead: number;
  language?: string;
  streamId?: string;
  reason?: string;
}

export interface StorageSearchRequest {
  query: string;
  volumeId?: string;
  path?: string;
  maxResults?: number;
  maxDepth?: number;
  includeHidden?: boolean;
  searchId?: string;
}

export interface StorageSearchResult {
  query: string;
  volumeId?: string;
  basePath?: string;
  entries: FileNode[];
  truncated: boolean;
  scannedDirectories: number;
  durationMs: number;
}

export interface DirectoryErrorState {
  code?: StorageErrorCode;
  message: string;
  retryable?: boolean;
  details?: string;
}

export interface BreadcrumbItem {
  id: string;
  address: StorageAddress;
  name: string;
}

export type SpecialLocation =
  | { type: 'folder'; address: StorageAddress }
  | { type: 'recents' }
  | { type: 'favorites' }
  | { type: 'trash' };

export interface FinderTab {
  id: string;
  location: SpecialLocation;
  history: SpecialLocation[];
  historyIndex: number;
  selectedAddresses: StorageAddress[];
}

export interface ClipboardState {
  mode: 'copy' | 'cut';
  items: StorageAddress[];
  sourceVolumeId: string;
}

export type TransferTaskStatus = 'pending' | 'running' | 'completed' | 'failed' | 'cancelled';

export type TransferOperationKind = 'copy' | 'move';

export interface TransferEnqueueRequest {
  source: StorageAddress;
  destination: StorageAddress;
  operation: TransferOperationKind;
  conflictResolution?: ConflictResolution;
  title?: string;
  sourceLabel?: string;
  targetLabel?: string;
}

export interface TransferTask {
  id: string;
  title: string;
  sourceLabel: string;
  targetLabel: string;
  source?: StorageAddress;
  target?: StorageAddress;
  operation?: TransferOperationKind;
  conflictResolution?: ConflictResolution;
  totalBytes: number;
  transferredBytes: number;
  bytesPerSecond?: number;
  speedLabel: string;
  status: TransferTaskStatus;
  protocolHint: string;
  error?: StorageErrorPayload;
  totalItems?: number;
  completedItems?: number;
  currentItemName?: string;
  createdAtUtc?: string;
  completedAtUtc?: string;
}

export interface ContextMenuState {
  x: number;
  y: number;
  targetNodeId: string | null; // null means empty canvas area
}

export interface SidebarSectionCollapsed {
  favorites: boolean;
  local: boolean;
  cloud: boolean;
  nfs: boolean;
}

export type CloseWindowAction = 'ask' | 'minimize_to_tray' | 'exit';

export type TrayClickAction = 'toggle_window' | 'show_window' | 'new_tab';

export interface TrayPreferences {
  showTrayIcon: boolean;
  closeAction: CloseWindowAction;
  minimizeToTrayOnMinimize: boolean;
  startMinimizedToTray: boolean;
  launchAtStartup: boolean;
  trayClickAction: TrayClickAction;
  showTrayBalloonNotifications: boolean;
  keepMountsAliveInTray: boolean;
  promptOnFirstCloseAfterUpdate: boolean;
  lastPromptedVersion?: string | null;
}

export type TrayPreferencesPatch = Partial<TrayPreferences>;

export type TrayMenuActionType =
  | 'toggle_window'
  | 'show_window'
  | 'hide_to_tray'
  | 'new_tab'
  | 'open_location'
  | 'open_volume'
  | 'reconnect_volume'
  | 'open_mount_nfs'
  | 'open_mount_cloud'
  | 'open_transfers'
  | 'toggle_launch_at_startup'
  | 'set_close_action'
  | 'check_updates'
  | 'open_settings'
  | 'open_tray_settings'
  | 'open_feedback'
  | 'quit';

export interface TrayActionEvent {
  action: TrayMenuActionType;
  payload?: {
    volumeId?: string;
    path?: string;
    locationType?: 'recents' | 'favorites' | 'trash';
    category?: StorageCategory;
    closeAction?: CloseWindowAction;
  };
}

export interface TrayContextMenuRequestedEvent {
  x?: number;
  y?: number;
}

export interface WindowCloseRequestedEvent {
  source?: 'caption' | 'system' | 'shortcut';
}

export interface TrayBalloonNotification {
  id: string;
  title: string;
  message: string;
  tone?: 'info' | 'success' | 'warning';
  createdAt: number;
  allowSuppress?: boolean;
}

export interface TrayMenuSnapshot {
  appVersion: string;
  windowVisible: boolean;
  launchAtStartup: boolean;
  closeAction: CloseWindowAction;
  activeTransferCount: number;
  mountedRemoteVolumes: Array<{
    id: string;
    name: string;
    category: StorageCategory;
    mounted: boolean;
    connectionState?: VolumeConnectionState;
  }>;
  updateAvailableVersion?: string | null;
}

export interface UiPreferences {
  viewMode: ViewMode;
  sortField: SortField;
  sortDirection: SortDirection;
  darkMode: boolean;
  appearanceTheme?: AppearanceTheme;
  uiDensity?: UiDensity;
  sidebarCollapsed: boolean;
  sidebarSections: SidebarSectionCollapsed;
  inspectorOpen: boolean;
  showJunctions: boolean;
  showHiddenFiles: boolean;
  restoreTabsOnStartup: boolean;
  rememberWindowBounds: boolean;
  tray?: TrayPreferences;
}

export type UiPreferencesPatch = Partial<UiPreferences>;

export interface SavedNfsMount {
  volumeId: string;
  displayName: string;
  config: NfsMountConfig;
  autoMount: boolean;
  credentialKey?: string;
  lastMountedAtUtc?: string;
}

export interface PersistedPathEntry {
  volumeId: string;
  path: string;
  displayName?: string;
  kind?: FileKind;
  updatedAtUtc?: string;
}

export interface PersistedTab {
  type: 'folder' | 'recents' | 'favorites' | 'trash';
  volumeId?: string;
  path?: string;
}

export interface SessionState {
  tabs: PersistedTab[];
  activeTabIndex: number;
}

export interface WindowBounds {
  left: number;
  top: number;
  width: number;
  height: number;
  isMaximized: boolean;
}

export interface CredentialSummary {
  key: string;
  label?: string;
  scheme: string;
  updatedAtUtc: string;
}

export interface UpdatePreferences {
  previewEnabled?: boolean;
  stableReturnAfterUtc?: string | null;
  autoCheckOnStartup: boolean;
  lastCheckedAtUtc?: string | null;
  skippedVersion?: string | null;
}

export interface UpdatePreferencesPatch {
  previewEnabled?: boolean;
  autoCheckOnStartup?: boolean;
  lastCheckedAtUtc?: string | null;
  skippedVersion?: string | null;
  clearSkippedVersion?: boolean;
}

export type UpdateInstallKind = 'installed' | 'portable';
export type UpdateInstallScope = 'user' | 'machine' | 'portable';
export type UpdateProgressPhase =
  | 'idle'
  | 'downloading'
  | 'verifying'
  | 'ready'
  | 'waiting'
  | 'installing'
  | 'cancelled'
  | 'error';

export interface UpdateAssetInfo {
  name: string;
  downloadUrl: string;
  sizeBytes: number;
  sha256?: string | null;
}

export interface UpdateReleaseInfo {
  tagName: string;
  version: string;
  name: string;
  releaseNotes: string;
  htmlUrl: string;
  publishedAtUtc?: string | null;
  installerAsset?: UpdateAssetInfo | null;
  portableAsset?: UpdateAssetInfo | null;
  checksumsAsset?: UpdateAssetInfo | null;
}

export interface UpdateCheckResult {
  manualUpdateReason?: string | null;
  applyOnExitSupported?: boolean;
  restartInterrupted?: boolean;
  currentVersion: string;
  installKind: UpdateInstallKind;
  installScope: UpdateInstallScope;
  updateAvailable: boolean;
  isSkipped: boolean;
  checkedAtUtc: string;
  release?: UpdateReleaseInfo | null;
  downloadedFilePath?: string | null;
  error?: string | null;
}

export interface UpdateDownloadProgressEvent {
  version: string;
  phase: UpdateProgressPhase;
  bytesReceived: number;
  totalBytes?: number | null;
  percent: number;
  downloadedFilePath?: string | null;
  sha256Verified: boolean;
  message?: string | null;
}

export interface UpdateDownloadResult {
  manualUpdateReason?: string | null;
  applyOnExitSupported?: boolean;
  version: string;
  filePath: string;
  sizeBytes: number;
  sha256: string;
  verified: boolean;
}

export interface UpdateInstallResult {
  launched: boolean;
  installerPath: string;
  installScope: UpdateInstallScope;
  message?: string | null;
}

export interface UpdateStatusSnapshot {
  currentVersion: string;
  installKind: UpdateInstallKind;
  installScope: UpdateInstallScope;
  preferences: UpdatePreferences;
  lastCheck?: UpdateCheckResult | null;
  progress: UpdateDownloadProgressEvent;
}

export interface AppConfigSnapshot {
  schemaVersion: number;
  ui: UiPreferences;
  updates?: UpdatePreferences;
  savedNfsMounts: SavedNfsMount[];
  savedCloudMounts?: SavedCloudMount[];
  favorites: PersistedPathEntry[];
  recents: PersistedPathEntry[];
  session: SessionState;
  windowBounds?: WindowBounds;
  credentials: CredentialSummary[];
  recoveredFromCorruption: boolean;
  backupFilePath?: string;
  warningMessage?: string;
}

export type InvalidPersistedPathReason =
  | 'volume_not_mounted'
  | 'not_found'
  | 'permission_denied'
  | 'error';

export interface InvalidPersistedPath {
  entry: PersistedPathEntry;
  reason: InvalidPersistedPathReason;
  message?: string;
}

export interface ResolvePersistedPathsResult {
  valid: FileNode[];
  invalid: InvalidPersistedPath[];
}

