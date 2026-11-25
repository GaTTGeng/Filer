export type StorageCategory = 'local' | 'cloud' | 'nfs';

export type ViewMode = 'icons' | 'list' | 'columns' | 'gallery';

export type SortField = 'name' | 'modifiedAt' | 'size' | 'kind';
export type SortDirection = 'asc' | 'desc';

export interface NfsMountConfig {
  host: string;
  port: number;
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

export interface CloudMountConfig {
  provider: 'OneDrive' | 'AliyunDrive' | 'S3' | 'WebDAV';
  endpoint: string;
  bucketOrRoot: string;
  account: string;
  syncMode: '按需同步' | '离线镜像' | '直连挂载';
}

export interface StorageVolume {
  id: string;
  name: string;
  subtitle: string;
  category: StorageCategory;
  rootFolderId: string;
  mounted: boolean;
  usedBytes: number;
  totalBytes: number;
  fileSystem: string;
  driveLetter?: string;
  nfsConfig?: NfsMountConfig;
  cloudConfig?: CloudMountConfig;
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
  name: string;
  kind: FileKind;
  kindLabel: string;
  extension?: string;
  sizeBytes: number;
  modifiedAt: string; // ISO string
  createdAt: string;
  starred?: boolean;
  trashed?: boolean;
  originalParentId?: string | null;
  // Preview payloads
  imageUrl?: string;
  imageDimensions?: string;
  textContent?: string;
  language?: string;
  symlinkTarget?: string;
  // Protocol metadata
  posixMode?: number; // e.g. 0o755, 0o644
  uid?: number;
  gid?: number;
  inode?: number;
  cloudStatus?: '已同步' | '仅云端' | '正在同步';
  cloudShareEnabled?: boolean;
  etag?: string;
}

export type SpecialLocation =
  | { type: 'folder'; folderId: string }
  | { type: 'recents' }
  | { type: 'favorites' }
  | { type: 'trash' };

export interface FinderTab {
  id: string;
  location: SpecialLocation;
  history: SpecialLocation[];
  historyIndex: number;
  selectedIds: string[];
}

export interface ClipboardState {
  mode: 'copy' | 'cut';
  itemIds: string[];
  sourceVolumeId: string;
}

export interface TransferTask {
  id: string;
  title: string;
  sourceLabel: string;
  targetLabel: string;
  totalBytes: number;
  transferredBytes: number;
  speedLabel: string;
  status: 'running' | 'completed';
  protocolHint: string;
}

export interface ContextMenuState {
  x: number;
  y: number;
  targetNodeId: string | null; // null means empty canvas area
}
