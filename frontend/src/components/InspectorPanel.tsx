import React from 'react';
import {
  X,
  Eye,
  Star,
  Server,
  Cloud,
  HardDrive,
  ShieldCheck,
  Trash2,
  ArrowUpRight,
} from 'lucide-react';
import { FileNode, NfsAcl, StorageVolume } from '../types';
import { filerApi } from '../services/filerApi';
import {
  formatBytes,
  formatCapacity,
  formatDateTime,
  formatPosixMode,
  formatPosixOctal,
} from '../utils/format';
import { isVolumeReadOnly } from '../utils/volumeAccess';
import { InlinePreview } from './InlinePreview';
import { Tooltip } from './Tooltip';
import { Checkbox } from './Checkbox';

// Load separately: an ACL can be much larger than the regular directory metadata.
const NfsPermissions = ({ node }: { node: FileNode }) => {
  const [acl, setAcl] = React.useState<NfsAcl>();
  const [busy, setBusy] = React.useState(false);
  const [error, setError] = React.useState('');
  const load = async () => {
    if (!node.path || busy) return;
    setBusy(true);
    setError('');
    setAcl(undefined);
    try {
      setAcl(await filerApi.nfs.getAcl({ volumeId: node.volumeId, path: node.path }));
    } catch (err) {
      setError(err instanceof Error ? err.message : '无法读取访问控制列表');
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="mb-3 text-[12px] break-words">
      <button type="button" disabled={busy} onClick={() => void load()} className="text-[#007AFF] dark:text-[#409CFF] cursor-pointer">
        {busy ? '正在读取权限…' : '查看 NFSv4 ACL'}
      </button>
      {error && <p role="alert" className="text-red-600 dark:text-red-400">{error}</p>}
      {acl && (
        <>
          <p>所有者：{acl.owner ?? '--'} · 组：{acl.group ?? '--'}</p>
          {!acl.entries && <p>服务端未返回 ACL。</p>}
          {acl.entries?.length === 0 && <p>ACL 为空。</p>}
          <ol className="max-h-36 overflow-y-auto">
            {acl.entries?.map((ace, index) => (
              <li key={index} className="mt-1">
                {['允许', '拒绝', '审计', '警报'][ace.type] ?? ace.type} {ace.who}
                <div className="font-mono text-[11px]">掩码 0x{ace.mask.toString(16)} · 标记 0x{ace.flags.toString(16)}</div>
              </li>
            ))}
          </ol>
        </>
      )}
    </div>
  );
};

interface InspectorPanelProps {
  selectedNodes: FileNode[];
  currentVolume?: StorageVolume;
  allVolumes: StorageVolume[];
  posixUpdating?: boolean;
  overlay?: boolean;
  onClose: () => void;
  onToggleStar: (nodeId: string) => void;
  onUpdatePosixBit: (nodeId: string, bitMask: number) => void;
  onQuickLook: (node: FileNode) => void;
  onFollowSymlink?: (node: FileNode) => void;
}

export const InspectorPanel: React.FC<InspectorPanelProps> = ({
  selectedNodes,
  currentVolume,
  allVolumes,
  posixUpdating = false,
  overlay = false,
  onClose,
  onToggleStar,
  onUpdatePosixBit,
  onQuickLook,
  onFollowSymlink,
}) => {
  const singleNode = selectedNodes.length === 1 ? selectedNodes[0] : null;
  const nodeVolume = singleNode
    ? allVolumes.find((v) => v.id === singleNode.volumeId)
    : currentVolume;

  const totalSelectedBytes = selectedNodes.reduce((acc, n) => acc + n.sizeBytes, 0);

  return (
    <>
      {overlay && (
        <div
          data-testid="inspector-backdrop"
          onClick={onClose}
          className="absolute inset-0 z-20 bg-black/15 dark:bg-black/35 backdrop-blur-[1px]"
          aria-hidden="true"
        />
      )}
      <aside
        data-testid="inspector-panel"
        data-layout-mode={overlay ? 'overlay' : 'docked'}
        className={`w-[292px] max-w-[calc(100%-16px)] shrink-0 h-full bg-[#FAFAFB] dark:bg-[#1A1B1F] glass:bg-white/[0.14] glass:backdrop-blur-2xl glass:backdrop-saturate-200 border-l border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex flex-col overflow-hidden select-none ${
          overlay
            ? 'absolute inset-y-0 right-0 z-30 shadow-[-12px_0_32px_rgba(0,0,0,0.14)] dark:shadow-[-12px_0_32px_rgba(0,0,0,0.45)]'
            : ''
        }`}
      >
      {/* Header */}
      <div className="h-[42px] px-4 border-b border-neutral-200/80 dark:border-white/[0.07] glass:border-slate-900/[0.08] flex items-center justify-between">
        <span className="text-[12.5px] font-semibold text-neutral-800 dark:text-neutral-100">
          {singleNode
            ? '项目简介'
            : selectedNodes.length > 1
              ? `已选 ${selectedNodes.length} 项`
              : '存储卷简介'}
        </span>
        <Tooltip label="关闭简介面板" shortcut="Ctrl+I">
          <button
            type="button"
            onClick={onClose}
            className="p-1 rounded-md text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer"
          >
            <X className="w-3.5 h-3.5" />
          </button>
        </Tooltip>
      </div>

      {/* Body */}
      <div className="flex-1 overflow-y-auto p-4 space-y-5">
        {singleNode?.recycleBinItem ? (
          <div className="space-y-3 text-[13px] break-all select-text text-neutral-800 dark:text-neutral-200">
            <Trash2 className="h-9 w-9 text-neutral-400" />
            <h3 className="font-medium">{singleNode.name}</h3>
            <p>{singleNode.kindLabel} · {singleNode.recycleBinItem.sizeBytes == null ? '大小未知' : formatBytes(singleNode.sizeBytes)}</p>
            <p>原路径：{singleNode.recycleBinItem.originalPath || '未知'}</p>
            <p>删除时间：{singleNode.recycleBinItem.deletedAtUtc ? formatDateTime(singleNode.modifiedAt) : '未知'}</p>
          </div>
        ) : singleNode ? (
          <>
            {/* Preview & Title */}
            <div className="flex flex-col items-center text-center pb-4 border-b border-neutral-200/80 dark:border-white/[0.07] glass:border-slate-900/[0.08]">
              <InlinePreview node={singleNode} volume={nodeVolume} />

              <h3 className="mt-1 text-[13.5px] font-semibold text-neutral-900 dark:text-white break-all">
                {singleNode.name}
              </h3>
              <p className="mt-0.5 text-[12px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                {singleNode.kindLabel} ·{' '}
                {singleNode.kind === 'folder' ? '目录' : formatBytes(singleNode.sizeBytes)}
              </p>

              <div className="mt-3 flex items-center gap-2">
                {singleNode.kind !== 'folder' && !singleNode.recycleBinItem && !singleNode.trashed && (
                  <button
                    type="button"
                    onClick={() => onQuickLook(singleNode)}
                    className="flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] font-medium bg-white dark:bg-white/[0.07] glass-surface-control border border-neutral-200 dark:border-white/[0.12] text-neutral-800 dark:text-neutral-100 hover:bg-neutral-100 dark:hover:bg-white/[0.12] transition-colors cursor-pointer"
                  >
                    <Eye className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF]" />
                    <span>快速预览</span>
                  </button>
                )}
                <button
                  type="button"
                  onClick={() => onToggleStar(singleNode.id)}
                  className={`flex items-center gap-1.5 px-3 py-1.5 rounded-[7px] text-[12px] font-medium border transition-colors cursor-pointer ${
                    singleNode.starred
                      ? 'bg-amber-500/12 border-amber-500/30 text-amber-700 dark:text-amber-300'
                      : 'bg-white dark:bg-white/[0.07] glass-surface-control border-neutral-200 dark:border-white/[0.12] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-100 dark:hover:bg-white/[0.12]'
                  }`}
                >
                  <Star
                    className={`w-3.5 h-3.5 ${singleNode.starred ? 'fill-amber-500 text-amber-500' : ''}`}
                  />
                  <span>{singleNode.starred ? '已收藏' : '收藏'}</span>
                </button>
              </div>
            </div>

            {/* General Metadata */}
            <div>
              <h4 className="text-[11.5px] font-semibold text-neutral-500 dark:text-neutral-400 mb-2.5">
                通用信息
              </h4>
              <dl className="space-y-2 text-[12px]">
                <div className="flex justify-between gap-3">
                  <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">所在存储</dt>
                  <dd className="text-neutral-800 dark:text-neutral-200 text-right truncate">
                    {nodeVolume?.name ?? '本地磁盘'}
                  </dd>
                </div>
                <div className="flex justify-between gap-3">
                  <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">修改时间</dt>
                  <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                    {formatDateTime(singleNode.modifiedAt)}
                  </dd>
                </div>
                <div className="flex justify-between gap-3">
                  <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">创建时间</dt>
                  <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                    {formatDateTime(singleNode.createdAt)}
                  </dd>
                </div>
                {singleNode.accessedAt && (
                  <div className="flex justify-between gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">访问时间</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                      {formatDateTime(singleNode.accessedAt)}
                    </dd>
                  </div>
                )}
                {singleNode.changedAt && (
                  <div className="flex justify-between gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">状态变更</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200 font-mono-tabular text-right">
                      {formatDateTime(singleNode.changedAt)}
                    </dd>
                  </div>
                )}
                {singleNode.extension && (
                  <div className="flex justify-between gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">扩展名</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200 font-mono text-right">
                      .{singleNode.extension}
                    </dd>
                  </div>
                )}
                {singleNode.symlinkTarget && (
                  <div className="flex justify-between items-center gap-2">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">
                      {singleNode.isJunction ? '联接目标' : '链接目标'}
                    </dt>
                    <dd className="flex items-center justify-end gap-1 min-w-0">
                      <span
                        title={singleNode.symlinkTarget}
                        className="text-neutral-800 dark:text-neutral-200 font-mono text-[11px] text-right truncate max-w-[140px]"
                      >
                        {singleNode.symlinkTarget}
                      </span>
                      {onFollowSymlink &&
                        (singleNode.kind === 'symlink' || singleNode.isSymlink) &&
                        nodeVolume?.category === 'nfs' && (
                        <button
                          type="button"
                          onClick={() => onFollowSymlink(singleNode)}
                          title="跳转到符号链接目标"
                          className="shrink-0 p-0.5 rounded text-[#007AFF] dark:text-[#409CFF] hover:bg-[#007AFF]/10 transition-colors cursor-pointer"
                        >
                          <ArrowUpRight className="w-3.5 h-3.5" />
                        </button>
                      )}
                    </dd>
                  </div>
                )}
                {(singleNode.isReadOnly || singleNode.isHidden || singleNode.isSystem) && (
                  <div className="flex justify-between items-center gap-3">
                    <dt className="text-neutral-500 dark:text-neutral-400 shrink-0">文件属性</dt>
                    <dd className="flex flex-wrap justify-end gap-1">
                      {singleNode.isReadOnly && (
                        <span className="px-1.5 py-0.5 rounded text-[10.5px] bg-amber-500/12 text-amber-700 dark:text-amber-300 border border-amber-500/25">
                          只读
                        </span>
                      )}
                      {singleNode.isHidden && (
                        <span className="px-1.5 py-0.5 rounded text-[10.5px] bg-neutral-500/12 text-neutral-600 dark:text-neutral-300 border border-neutral-500/25">
                          隐藏
                        </span>
                      )}
                      {singleNode.isSystem && (
                        <span className="px-1.5 py-0.5 rounded text-[10.5px] bg-rose-500/12 text-rose-700 dark:text-rose-300 border border-rose-500/25">
                          系统
                        </span>
                      )}
                    </dd>
                  </div>
                )}
              </dl>
            </div>

            {/* Protocol-Specific Details: NFS */}
            {nodeVolume?.category === 'nfs' && (() => {
              const isNfsReadOnly = isVolumeReadOnly(nodeVolume);
              const hasKnownPosixMode = singleNode.posixMode !== undefined;
              return (
                <div className="pt-4 border-t border-neutral-200/80 dark:border-white/[0.07]">
                  <div className="flex items-center justify-between mb-2.5">
                    <h4 className="text-[11.5px] font-semibold text-neutral-500 dark:text-neutral-400 flex items-center gap-1.5">
                      <Server className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF]" />
                      <span>NFS 协议属性</span>
                    </h4>
                    <span className="text-[11px] font-mono text-neutral-500 dark:text-neutral-400">
                      {formatPosixOctal(singleNode.posixMode)}
                    </span>
                  </div>

                  <dl className="space-y-1.5 text-[12px] mb-3.5">
                    <div className="flex justify-between gap-2">
                      <dt className="text-neutral-500 dark:text-neutral-400">导出路径</dt>
                      <dd className="font-mono text-neutral-800 dark:text-neutral-200 truncate">
                        {nodeVolume.nfsConfig?.exportPath}
                      </dd>
                    </div>
                    <div className="flex justify-between gap-2">
                      <dt className="text-neutral-500 dark:text-neutral-400">协议版本</dt>
                      <dd className="font-mono text-neutral-800 dark:text-neutral-200">
                        {nodeVolume.nfsConfig?.protocol}
                      </dd>
                    </div>
                    {nodeVolume.nfsConfig?.authMode === 'AUTH_SYS' && (
                      <div className="flex justify-between gap-2">
                        <dt className="text-neutral-500 dark:text-neutral-400">AUTH_SYS UID:GID</dt>
                        <dd className="font-mono-tabular text-neutral-800 dark:text-neutral-200">
                          {nodeVolume.nfsConfig.uid}:{nodeVolume.nfsConfig.gid}
                        </dd>
                      </div>
                    )}
                    <div className="flex justify-between gap-2">
                      <dt className="text-neutral-500 dark:text-neutral-400">属主 UID:GID</dt>
                      <dd className="font-mono-tabular text-neutral-800 dark:text-neutral-200">
                        {singleNode.uid ?? '--'}:{singleNode.gid ?? '--'}
                      </dd>
                    </div>
                    {singleNode.inode !== undefined && (
                      <div className="flex justify-between gap-2">
                        <dt className="text-neutral-500 dark:text-neutral-400">FileId / Inode</dt>
                        <dd className="font-mono-tabular text-neutral-800 dark:text-neutral-200">
                          #{singleNode.inode}
                        </dd>
                      </div>
                    )}
                  </dl>

                  {nodeVolume.nfsConfig?.protocol === 'NFSv4.1 (实验)' && singleNode.path && (
                    <NfsPermissions node={singleNode} key={[singleNode.id, singleNode.posixMode, singleNode.modifiedAt].join(':')} />
                  )}

                  {/* Interactive POSIX Permission Matrix */}
                  <div className="rounded-lg bg-white dark:bg-[#131417] glass-surface-control border border-neutral-200/85 dark:border-white/[0.08] p-2.5">
                    <div className="flex items-center justify-between text-[11px] text-neutral-500 dark:text-neutral-400 mb-2">
                      <span className="flex items-center gap-1">
                        <ShieldCheck className="w-3 h-3 text-[#007AFF] dark:text-[#409CFF]" />
                        POSIX 权限 (SETATTR)
                      </span>
                      <span className="font-mono text-neutral-800 dark:text-neutral-200">
                        {formatPosixMode(
                          singleNode.posixMode,
                          singleNode.kind === 'folder',
                          singleNode.kind === 'symlink'
                        )}
                      </span>
                    </div>

                    <div className="grid grid-cols-4 gap-1 text-[11px] text-center items-center">
                      <div className="text-left text-neutral-400">角色</div>
                      <div className="text-neutral-400">读 (r)</div>
                      <div className="text-neutral-400">写 (w)</div>
                      <div className="text-neutral-400">执行 (x)</div>

                      {[
                        { label: '所有者', bits: [0o400, 0o200, 0o100] },
                        { label: '所属组', bits: [0o040, 0o020, 0o010] },
                        { label: '其他', bits: [0o004, 0o002, 0o001] },
                      ].map((row) => (
                        <React.Fragment key={row.label}>
                          <div className="text-left text-neutral-700 dark:text-neutral-300 py-0.5">
                            {row.label}
                          </div>
                          {row.bits.map((mask) => {
                            const checked = hasKnownPosixMode && ((singleNode.posixMode! & mask) !== 0);
                            return (
                              <div key={mask} className="flex justify-center">
                                <Checkbox
                                  size="sm"
                                  checked={checked}
                                  disabled={isNfsReadOnly || posixUpdating || !hasKnownPosixMode}
                                  onChange={() => onUpdatePosixBit(singleNode.id, mask)}
                                />
                              </div>
                            );
                          })}
                        </React.Fragment>
                      ))}
                    </div>

                    {isNfsReadOnly && (
                      <p className="mt-2 pt-1.5 border-t border-neutral-200/70 dark:border-white/[0.06] text-[10.5px] text-amber-700 dark:text-amber-300">
                        当前 NFS 卷以只读模式挂载，已禁止发送 SETATTR 修改权限。
                      </p>
                    )}
                    {!isNfsReadOnly && !hasKnownPosixMode && (
                      <p className="mt-2 pt-1.5 border-t border-neutral-200/70 dark:border-white/[0.06] text-[10.5px] text-neutral-500 dark:text-neutral-400">
                        尚未获取此项目的 POSIX 权限位，暂时无法修改。
                      </p>
                    )}
                    {!isNfsReadOnly && hasKnownPosixMode && posixUpdating && (
                      <p className="mt-2 pt-1.5 border-t border-neutral-200/70 dark:border-white/[0.06] text-[10.5px] text-[#007AFF] dark:text-[#409CFF]">
                        正在向 NFS 服务端写入 SETATTR 权限变更...
                      </p>
                    )}
                  </div>
                </div>
              );
            })()}

            {/* Protocol-Specific Details: Cloud */}
            {nodeVolume?.category === 'cloud' && (
              <div className="pt-4 border-t border-neutral-200/80 dark:border-white/[0.07]">
                <h4 className="text-[11.5px] font-semibold text-neutral-500 dark:text-neutral-400 flex items-center gap-1.5 mb-2.5">
                  <Cloud className="w-3.5 h-3.5 text-sky-500" />
                  <span>云盘同步状态</span>
                </h4>
                <dl className="space-y-1.5 text-[12px] mb-3">
                  <div className="flex justify-between gap-2">
                    <dt className="text-neutral-500 dark:text-neutral-400">服务商</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {nodeVolume.fileSystem === '云盘' ? nodeVolume.name : nodeVolume.cloudConfig?.provider}
                    </dd>
                  </div>
                  <div className="flex justify-between gap-2">
                    <dt className="text-neutral-500 dark:text-neutral-400">同步模式</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {nodeVolume.cloudConfig?.syncMode}
                    </dd>
                  </div>
                  <div className="flex justify-between gap-2">
                    <dt className="text-neutral-500 dark:text-neutral-400">同步状态</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {singleNode.cloudStatus ?? '仅云端'}
                    </dd>
                  </div>
                  {singleNode.etag && (
                    <div className="flex justify-between gap-2">
                      <dt className="text-neutral-500 dark:text-neutral-400">ETag</dt>
                      <dd className="font-mono text-[11px] text-neutral-600 dark:text-neutral-400 truncate max-w-[160px]">
                        {singleNode.etag}
                      </dd>
                    </div>
                  )}
                </dl>
              </div>
            )}
          </>
        ) : selectedNodes.length > 1 ? (
          /* Multi-Selection Summary */
          <div className="py-6 text-center space-y-3">
            <div className="text-[28px] font-semibold text-neutral-900 dark:text-white tabular-nums">
              {selectedNodes.length} 项
            </div>
            <p className="text-[12.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
              总计大小：{formatBytes(totalSelectedBytes)}
            </p>
            <p className="text-[12px] text-neutral-400 dark:text-neutral-500 leading-relaxed">
              可直接拖拽所选项目至左侧任意本地磁盘、云盘存储或 NFS 共享盘，执行跨协议流式复制。
            </p>
          </div>
        ) : currentVolume ? (
          /* Volume Overview when nothing selected */
          <div className="space-y-4">
            <div className="flex items-center gap-3 pb-4 border-b border-neutral-200/80 dark:border-white/[0.07] glass:border-slate-900/[0.08]">
              <div className="w-11 h-11 rounded-xl bg-white dark:bg-white/[0.07] glass-surface-control border border-neutral-200/90 dark:border-white/[0.1] flex items-center justify-center text-[#007AFF] dark:text-[#409CFF]">
                {currentVolume.category === 'nfs' ? (
                  <Server className="w-5 h-5" />
                ) : currentVolume.category === 'cloud' ? (
                  <Cloud className="w-5 h-5" />
                ) : (
                  <HardDrive className="w-5 h-5" />
                )}
              </div>
              <div className="min-w-0">
                <h3 className="text-[14px] font-semibold text-neutral-900 dark:text-white truncate">
                  {currentVolume.name}
                </h3>
                <p
                  className={`text-[12px] text-neutral-500 dark:text-neutral-400 font-mono ${
                    currentVolume.driveType === 'network' ? 'break-all select-text' : 'truncate'
                  }`}
                >
                  {currentVolume.subtitle}
                </p>
              </div>
            </div>

            {/* Capacity bar */}
            {currentVolume.totalBytes > 0 && (
              <div>
                <div className="flex justify-between text-[12px] mb-1.5 tabular-nums">
                  <span className="text-neutral-600 dark:text-neutral-300">
                    已用 {formatCapacity(currentVolume.usedBytes)}
                  </span>
                  <span className="text-neutral-400 dark:text-neutral-500">
                    共 {formatCapacity(currentVolume.totalBytes)}
                  </span>
                </div>
                <div className="h-2 rounded-full bg-neutral-200 dark:bg-white/[0.08] overflow-hidden">
                  <div
                    className="h-full rounded-full bg-[#007AFF] dark:bg-[#0A84FF]"
                    style={{
                      width: `${Math.min(
                        100,
                        Math.round((currentVolume.usedBytes / currentVolume.totalBytes) * 100)
                      )}%`,
                    }}
                  />
                </div>
                <div className="mt-1.5 text-[11.5px] text-neutral-500 dark:text-neutral-400 tabular-nums">
                  可用空间：{formatCapacity(currentVolume.totalBytes - currentVolume.usedBytes)}
                </div>
              </div>
            )}

            <dl className="pt-3 border-t border-neutral-200/80 dark:border-white/[0.07] space-y-2 text-[12px]">
              <div className="flex justify-between">
                <dt className="text-neutral-500 dark:text-neutral-400">文件系统 / 协议</dt>
                <dd className="font-mono text-neutral-800 dark:text-neutral-200">
                  {currentVolume.fileSystem}
                </dd>
              </div>
              {currentVolume.driveLetter && (
                <div className="flex justify-between">
                  <dt className="text-neutral-500 dark:text-neutral-400">Windows 盘符</dt>
                  <dd className="font-mono text-neutral-800 dark:text-neutral-200">
                    {currentVolume.driveLetter}\
                  </dd>
                </div>
              )}
              {currentVolume.nfsConfig && (
                <>
                  <div className="flex justify-between">
                    <dt className="text-neutral-500 dark:text-neutral-400">服务端地址</dt>
                    <dd className="font-mono text-neutral-800 dark:text-neutral-200">
                      {currentVolume.nfsConfig.host}:{currentVolume.nfsConfig.port}
                    </dd>
                  </div>
                  <div className="flex justify-between">
                    <dt className="text-neutral-500 dark:text-neutral-400">目录缓存</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {currentVolume.nfsConfig.directoryCache ? 'READDIRPLUS 已开启' : '已关闭'}
                    </dd>
                  </div>
                  <div className="flex justify-between">
                    <dt className="text-neutral-500 dark:text-neutral-400">特权源端口</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {currentVolume.nfsConfig.privilegedSourcePort ? '启用 (< 1024)' : '非特权端口'}
                    </dd>
                  </div>
                </>
              )}
              {currentVolume.cloudConfig && (
                <>
                  {currentVolume.fileSystem !== '云盘' && (
                    <div className="flex justify-between">
                      <dt className="text-neutral-500 dark:text-neutral-400">接入账号</dt>
                      <dd className="text-neutral-800 dark:text-neutral-200 truncate max-w-[160px]">
                        {currentVolume.cloudConfig.account}
                      </dd>
                    </div>
                  )}
                  <div className="flex justify-between">
                    <dt className="text-neutral-500 dark:text-neutral-400">挂载模式</dt>
                    <dd className="text-neutral-800 dark:text-neutral-200">
                      {currentVolume.cloudConfig.syncMode}
                    </dd>
                  </div>
                </>
              )}
            </dl>
          </div>
        ) : (
          <div className="py-10 text-center text-[12.5px] text-neutral-500 dark:text-neutral-400">
            单击任意文件或文件夹查看详细属性与协议元数据。
          </div>
        )}
      </div>
      </aside>
    </>
  );
};
