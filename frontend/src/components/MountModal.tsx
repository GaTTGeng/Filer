import React, { useState } from 'react';
import {
  X,
  Server,
  Cloud,
  Search,
  Code2,
  Copy,
  Check,
  Loader2,
  FolderCheck,
  AlertTriangle,
} from 'lucide-react';
import { CloudMountConfig, NfsExportInfo, NfsMountConfig } from '../types';
import { filerApi } from '../services/filerApi';

interface MountModalProps {
  open: boolean;
  initialTab: 'nfs' | 'cloud';
  onClose: () => void;
  onMountNfs: (displayName: string, config: NfsMountConfig) => Promise<void> | void;
  onMountCloud: (displayName: string, config: CloudMountConfig) => void;
}

export const MountModal: React.FC<MountModalProps> = ({
  open,
  initialTab,
  onClose,
  onMountNfs,
  onMountCloud,
}) => {
  const [tab, setTab] = useState<'nfs' | 'cloud'>(initialTab);

  // NFS form state
  const [host, setHost] = useState('192.168.10.88');
  const [port, setPort] = useState(2049);
  const [exportPath, setExportPath] = useState('/srv/datasets');
  const [displayName, setDisplayName] = useState('实验室共享盘');
  const [protocol, setProtocol] = useState<'NFSv3 (TCP)' | 'NFSv4.1 (实验)'>('NFSv3 (TCP)');
  const [uid, setUid] = useState(1000);
  const [gid, setGid] = useState(1000);
  const [driveLetter, setDriveLetter] = useState('');
  const [privilegedSourcePort, setPrivilegedSourcePort] = useState(false);
  const [directoryCache, setDirectoryCache] = useState(true);
  const [readOnly, setReadOnly] = useState(false);

  const [discovering, setDiscovering] = useState(false);
  const [discoveredExports, setDiscoveredExports] = useState<NfsExportInfo[]>([]);
  const [discoverNotice, setDiscoverNotice] = useState<string | null>(null);
  const [discoverError, setDiscoverError] = useState<string | null>(null);
  const [mounting, setMounting] = useState(false);
  const [mountError, setMountError] = useState<string | null>(null);
  const [showCode, setShowCode] = useState(false);
  const [copiedCode, setCopiedCode] = useState(false);

  // Cloud form state
  const [cloudProvider, setCloudProvider] = useState<CloudMountConfig['provider']>('WebDAV');
  const [cloudName, setCloudName] = useState('私有网盘 WebDAV');
  const [cloudEndpoint, setCloudEndpoint] = useState('https://dav.studio.internal:8443');
  const [cloudBucket, setCloudBucket] = useState('/workspace');
  const [cloudAccount, setCloudAccount] = useState('genggatt@gmail.com');
  const [cloudSyncMode, setCloudSyncMode] = useState<CloudMountConfig['syncMode']>('直连挂载');

  const isExperimentalV4 = protocol === 'NFSv4.1 (实验)';

  React.useEffect(() => {
    if (open) {
      setTab(initialTab);
      setDiscoveredExports([]);
      setDiscoverNotice(null);
      setDiscoverError(null);
      setMountError(null);
      setMounting(false);
    }
  }, [open, initialTab]);

  if (!open) return null;

  const parseNonNegativeInt = (value: number, fallback: number) =>
    Number.isFinite(value) ? Math.max(0, Math.trunc(value)) : fallback;

  const handleDiscoverExports = async () => {
    const trimmedHost = host.trim();
    if (!trimmedHost || isExperimentalV4) return;

    setDiscovering(true);
    setDiscoverError(null);
    setDiscoverNotice(null);

    if (!filerApi.isDesktopHost && !filerApi.isDemoMode) {
      setDiscovering(false);
      setDiscoveredExports([]);
      setDiscoverError('当前未连接到 Filer 桌面后端服务，无法发起真实 Portmap/RPC 网络探测。');
      return;
    }

    try {
      const result = await filerApi.nfs.discoverExports({
        host: trimmedHost,
        port: Number(port) || 2049,
        protocol,
        uid: parseNonNegativeInt(uid, 0),
        gid: parseNonNegativeInt(gid, 0),
        privilegedSourcePort,
      });

      setDiscoveredExports(result.exports);
      if (result.exports.length === 0) {
        setDiscoverNotice(`已连接到 ${result.host}，但服务端未返回任何可见的 NFS 导出目录。`);
      } else if (!exportPath.trim()) {
        setExportPath(result.exports[0].path);
      }
    } catch (err: unknown) {
      setDiscoveredExports([]);
      const message = err instanceof Error ? err.message : 'Portmap 导出目录探测失败';
      setDiscoverError(message);
    } finally {
      setDiscovering(false);
    }
  };

  const generatedCSharp = `using NfsSharp.Client;

await using var client = new NfsClientBuilder()
    .WithVersion(NfsVersion.V3)
    .WithCredentials(userId: ${parseNonNegativeInt(uid, 0)}, groupId: ${parseNonNegativeInt(gid, 0)})
    .WithPrivilegedSourcePort(${privilegedSourcePort ? 'true' : 'false'})
    .WithDirectoryCache(${directoryCache ? 'true' : 'false'})
    .Build();

await client.ConnectAsync("${host.trim() || 'nfs.example.internal'}");
var exports = await client.GetExportedDevicesAsync();
await client.MountDeviceAsync("${exportPath.trim() || '/srv/data'}");
var stat = await client.GetFileSystemStatAsync(".");`;

  const handleCopyCode = () => {
    navigator.clipboard?.writeText(generatedCSharp);
    setCopiedCode(true);
    setTimeout(() => setCopiedCode(false), 1600);
  };

  const handleSubmitNfs = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!host.trim() || !exportPath.trim() || isExperimentalV4 || mounting) return;

    setMounting(true);
    setMountError(null);
    try {
      await onMountNfs(displayName.trim() || `${host.trim()}:${exportPath.trim()}`, {
        host: host.trim(),
        port: Number(port) || 2049,
        exportPath: exportPath.trim(),
        protocol,
        uid: parseNonNegativeInt(uid, 0),
        gid: parseNonNegativeInt(gid, 0),
        privilegedSourcePort,
        directoryCache,
        readOnly,
        authMode: 'AUTH_SYS',
        driveLetter: driveLetter || undefined,
      });
      onClose();
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '挂载 NFS 卷失败';
      setMountError(message);
    } finally {
      setMounting(false);
    }
  };

  const handleSubmitCloud = (e: React.FormEvent) => {
    e.preventDefault();
    if (!cloudName.trim() || !cloudEndpoint.trim()) return;
    onMountCloud(cloudName.trim(), {
      provider: cloudProvider,
      endpoint: cloudEndpoint.trim(),
      bucketOrRoot: cloudBucket.trim() || '/',
      account: cloudAccount.trim() || '默认账号',
      syncMode: cloudSyncMode,
    });
    onClose();
  };

  const inputClass =
    'w-full px-3 py-1.5 text-[13px] rounded-[7px] bg-white dark:bg-[#141518] text-neutral-900 dark:text-neutral-100 border border-neutral-200 dark:border-white/[0.12] focus:border-[#007AFF] focus:outline-none transition-colors';

  return (
    <div
      className="fixed inset-0 z-50 bg-black/45 backdrop-blur-xs flex items-center justify-center p-4"
      onClick={onClose}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-[560px] max-h-[90vh] rounded-[14px] bg-[#F8F9FA] dark:bg-[#1E1F23] border border-black/10 dark:border-white/[0.12] shadow-2xl flex flex-col overflow-hidden"
      >
        {/* Header */}
        <div className="px-5 py-3.5 border-b border-neutral-200/90 dark:border-white/[0.08] flex items-center justify-between">
          <h2 className="text-[14.5px] font-semibold text-neutral-900 dark:text-white">
            挂载远程存储卷
          </h2>
          <button
            type="button"
            onClick={onClose}
            className="p-1 rounded-md text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {/* Segmented Tabs */}
        <div className="px-5 pt-4">
          <div className="grid grid-cols-2 p-1 rounded-[9px] bg-black/[0.055] dark:bg-white/[0.06]">
            <button
              type="button"
              onClick={() => setTab('nfs')}
              className={`flex items-center justify-center gap-2 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-all cursor-pointer ${
                tab === 'nfs'
                  ? 'bg-white dark:bg-[#2F3137] text-neutral-900 dark:text-white shadow-xs'
                  : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200'
              }`}
            >
              <Server className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF]" />
              <span>NFS 共享盘 (NfsSharp)</span>
            </button>
            <button
              type="button"
              onClick={() => setTab('cloud')}
              className={`flex items-center justify-center gap-2 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-all cursor-pointer ${
                tab === 'cloud'
                  ? 'bg-white dark:bg-[#2F3137] text-neutral-900 dark:text-white shadow-xs'
                  : 'text-neutral-600 dark:text-neutral-400 hover:text-neutral-900 dark:hover:text-neutral-200'
              }`}
            >
              <Cloud className="w-3.5 h-3.5 text-sky-500" />
              <span>云盘 / 对象存储</span>
            </button>
          </div>
        </div>

        {/* Body */}
        <div className="flex-1 overflow-y-auto px-5 py-4">
          {tab === 'nfs' ? (
            <form id="mount-nfs-form" onSubmit={handleSubmitNfs} className="space-y-3.5">
              <div className="grid grid-cols-3 gap-3">
                <div className="col-span-2">
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    NFS 服务端主机 / IP
                  </label>
                  <input
                    type="text"
                    required
                    value={host}
                    onChange={(e) => setHost(e.target.value)}
                    placeholder="例如 nas-prod.internal 或 192.168.10.24"
                    className={`${inputClass} font-mono`}
                  />
                </div>
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    TCP 端口
                  </label>
                  <input
                    type="number"
                    value={port}
                    onChange={(e) => setPort(Number(e.target.value))}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
              </div>

              {/* Export path + Discover button */}
              <div>
                <div className="flex items-center justify-between mb-1">
                  <label className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                    导出路径 (Export Path)
                  </label>
                  <button
                    type="button"
                    onClick={() => void handleDiscoverExports()}
                    disabled={discovering || isExperimentalV4 || !host.trim()}
                    className="flex items-center gap-1 text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                  >
                    {discovering ? (
                      <Loader2 className="w-3 h-3 animate-spin" />
                    ) : (
                      <Search className="w-3 h-3" />
                    )}
                    <span>{discovering ? '正在通过 Portmap 探测...' : '探测导出目录'}</span>
                  </button>
                </div>
                <input
                  type="text"
                  required
                  value={exportPath}
                  onChange={(e) => setExportPath(e.target.value)}
                  placeholder="/srv/data"
                  className={`${inputClass} font-mono`}
                />

                {discoverError && (
                  <div className="mt-2 px-2.5 py-2 rounded-lg bg-red-50 dark:bg-red-500/10 border border-red-200/90 dark:border-red-500/25 text-[11.5px] text-red-700 dark:text-red-300 leading-relaxed">
                    {discoverError}
                  </div>
                )}

                {discoverNotice && !discoverError && (
                  <div className="mt-2 px-2.5 py-2 rounded-lg bg-neutral-100 dark:bg-white/[0.05] border border-neutral-200 dark:border-white/[0.1] text-[11.5px] text-neutral-600 dark:text-neutral-300 leading-relaxed">
                    {discoverNotice}
                  </div>
                )}

                {discoveredExports.length > 0 && (
                  <div className="mt-2 p-2 rounded-lg bg-white dark:bg-[#141518] border border-neutral-200 dark:border-white/[0.1] space-y-1.5">
                    <div className="text-[11px] text-neutral-500 dark:text-neutral-400 px-1">
                      通过 Portmap 发现 {discoveredExports.length} 个可用导出（单击选择）：
                    </div>
                    <div className="flex flex-wrap gap-1.5">
                      {discoveredExports.map((ep) => (
                        <button
                          key={ep.path}
                          type="button"
                          title={
                            ep.groups.length > 0
                              ? `允许客户端：${ep.groups.join(', ')}`
                              : '无客户端访问组限制信息'
                          }
                          onClick={() => setExportPath(ep.path)}
                          className={`flex items-center gap-1 px-2.5 py-1 rounded-[6px] text-[12px] font-mono transition-colors cursor-pointer ${
                            exportPath === ep.path
                              ? 'bg-[#007AFF] text-white'
                              : 'bg-neutral-100 dark:bg-white/[0.07] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200 dark:hover:bg-white/[0.12]'
                          }`}
                        >
                          <FolderCheck className="w-3 h-3 shrink-0" />
                          <span>{ep.path}</span>
                        </button>
                      ))}
                    </div>
                  </div>
                )}
              </div>

              <div className="grid grid-cols-3 gap-3">
                <div className="col-span-2">
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    显示名称
                  </label>
                  <input
                    type="text"
                    value={displayName}
                    onChange={(e) => setDisplayName(e.target.value)}
                    className={inputClass}
                  />
                </div>
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    映射盘符
                  </label>
                  <select
                    value={driveLetter}
                    onChange={(e) => setDriveLetter(e.target.value)}
                    className={inputClass}
                  >
                    <option value="">不分配盘符</option>
                    <option value="W:">W:\ (规划中)</option>
                    <option value="V:">V:\ (规划中)</option>
                    <option value="U:">U:\ (规划中)</option>
                    <option value="T:">T:\ (规划中)</option>
                  </select>
                </div>
              </div>

              {/* Protocol + AUTH_SYS */}
              <div className="grid grid-cols-3 gap-3">
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    协议版本
                  </label>
                  <select
                    value={protocol}
                    onChange={(e) => {
                      const next = e.target.value as 'NFSv3 (TCP)' | 'NFSv4.1 (实验)';
                      setProtocol(next);
                      setMountError(null);
                      setDiscoverError(null);
                    }}
                    className={inputClass}
                  >
                    <option value="NFSv3 (TCP)">NFSv3 (TCP) · 推荐</option>
                    <option value="NFSv4.1 (实验)">NFSv4.1 (实验)</option>
                  </select>
                </div>
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    AUTH_SYS UID
                  </label>
                  <input
                    type="number"
                    min={0}
                    value={uid}
                    onChange={(e) => setUid(Number(e.target.value))}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    AUTH_SYS GID
                  </label>
                  <input
                    type="number"
                    min={0}
                    value={gid}
                    onChange={(e) => setGid(Number(e.target.value))}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
              </div>

              {isExperimentalV4 && (
                <div className="p-3 rounded-lg bg-amber-50 dark:bg-amber-500/10 border border-amber-200 dark:border-amber-500/30 flex items-start gap-2.5 text-[12px] text-amber-800 dark:text-amber-200 leading-relaxed">
                  <AlertTriangle className="w-4 h-4 shrink-0 mt-0.5 text-amber-600 dark:text-amber-400" />
                  <div className="flex-1 space-y-1.5">
                    <p>
                      当前版本主推成熟的 <span className="font-semibold">NFSv3 (TCP)</span>。根据{' '}
                      <code className="font-mono text-[11px]">NfsSharp</code> 协议现状，NFSv4.1 仍为实验性
                      COMPOUND 接口（暂未提供 mountd 导出探测与完整文件系统语义），已在 v1.0 中隔离挂载入口。
                    </p>
                    <button
                      type="button"
                      onClick={() => setProtocol('NFSv3 (TCP)')}
                      className="text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer"
                    >
                      切换回 NFSv3 (TCP)
                    </button>
                  </div>
                </div>
              )}

              {mountError && (
                <div className="px-3 py-2 rounded-lg bg-red-50 dark:bg-red-500/10 border border-red-200/90 dark:border-red-500/25 text-[12px] text-red-700 dark:text-red-300 leading-relaxed">
                  {mountError}
                </div>
              )}

              {/* NfsClientBuilder Flags */}
              <div className="pt-1 flex flex-wrap gap-x-5 gap-y-2 text-[12.5px] text-neutral-700 dark:text-neutral-300">
                <label className="inline-flex items-center gap-2 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={directoryCache}
                    onChange={(e) => setDirectoryCache(e.target.checked)}
                    className="accent-[#007AFF] rounded"
                  />
                  <span>启用目录缓存 (READDIRPLUS)</span>
                </label>
                <label className="inline-flex items-center gap-2 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={privilegedSourcePort}
                    onChange={(e) => setPrivilegedSourcePort(e.target.checked)}
                    className="accent-[#007AFF] rounded"
                  />
                  <span>使用特权源端口</span>
                </label>
                <label className="inline-flex items-center gap-2 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={readOnly}
                    onChange={(e) => setReadOnly(e.target.checked)}
                    className="accent-[#007AFF] rounded"
                  />
                  <span>只读挂载</span>
                </label>
              </div>

              {/* Generated NfsSharp C# Code Preview */}
              <div className="pt-2 border-t border-neutral-200/80 dark:border-white/[0.08]">
                <div className="flex items-center justify-between">
                  <button
                    type="button"
                    onClick={() => setShowCode((s) => !s)}
                    className="flex items-center gap-1.5 text-[12px] font-medium text-neutral-600 dark:text-neutral-300 hover:text-[#007AFF] dark:hover:text-[#409CFF] cursor-pointer"
                  >
                    <Code2 className="w-3.5 h-3.5" />
                    <span>{showCode ? '隐藏 NfsSharp C# 调用代码' : '查看对应 NfsSharp C# 调用代码'}</span>
                  </button>
                  {showCode && (
                    <button
                      type="button"
                      onClick={handleCopyCode}
                      className="flex items-center gap-1 text-[11.5px] text-neutral-500 hover:text-neutral-800 dark:hover:text-white cursor-pointer"
                    >
                      {copiedCode ? (
                        <Check className="w-3 h-3 text-emerald-500" />
                      ) : (
                        <Copy className="w-3 h-3" />
                      )}
                      <span>{copiedCode ? '已复制' : '复制'}</span>
                    </button>
                  )}
                </div>

                {showCode && (
                  <pre className="mt-2 p-3 rounded-lg bg-[#141518] text-neutral-200 text-[11.5px] leading-relaxed font-mono overflow-x-auto border border-white/[0.08]">
                    {generatedCSharp}
                  </pre>
                )}
              </div>
            </form>
          ) : (
            <form id="mount-cloud-form" onSubmit={handleSubmitCloud} className="space-y-3.5">
              <div>
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1.5">
                  云盘 / 协议类型
                </label>
                <div className="grid grid-cols-4 gap-2">
                  {(['OneDrive', 'AliyunDrive', 'S3', 'WebDAV'] as const).map((prov) => (
                    <button
                      key={prov}
                      type="button"
                      onClick={() => {
                        setCloudProvider(prov);
                        if (prov === 'OneDrive') {
                          setCloudName('OneDrive 个人盘');
                          setCloudEndpoint('https://graph.microsoft.com/v1.0/me/drive');
                        } else if (prov === 'AliyunDrive') {
                          setCloudName('阿里云盘 · 资源库');
                          setCloudEndpoint('https://dav.aliyundrive.local:8443');
                        } else if (prov === 'S3') {
                          setCloudName('S3 归档存储桶');
                          setCloudEndpoint('https://s3.cn-east-1.internal');
                        } else {
                          setCloudName('私有网盘 WebDAV');
                          setCloudEndpoint('https://dav.studio.internal:8443');
                        }
                      }}
                      className={`py-2 px-2 rounded-[8px] text-[12px] font-medium border transition-colors cursor-pointer ${
                        cloudProvider === prov
                          ? 'bg-[#007AFF]/10 border-[#007AFF] text-[#007AFF] dark:text-[#409CFF]'
                          : 'bg-white dark:bg-[#141518] border-neutral-200 dark:border-white/[0.1] text-neutral-700 dark:text-neutral-300 hover:bg-neutral-50 dark:hover:bg-white/[0.05]'
                      }`}
                    >
                      {prov === 'AliyunDrive' ? '阿里云盘' : prov}
                    </button>
                  ))}
                </div>
              </div>

              <div>
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                  挂载名称
                </label>
                <input
                  type="text"
                  required
                  value={cloudName}
                  onChange={(e) => setCloudName(e.target.value)}
                  className={inputClass}
                />
              </div>

              <div>
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                  服务端点 (Endpoint / URL)
                </label>
                <input
                  type="text"
                  required
                  value={cloudEndpoint}
                  onChange={(e) => setCloudEndpoint(e.target.value)}
                  className={`${inputClass} font-mono`}
                />
              </div>

              <div className="grid grid-cols-2 gap-3">
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    根目录 / Bucket
                  </label>
                  <input
                    type="text"
                    value={cloudBucket}
                    onChange={(e) => setCloudBucket(e.target.value)}
                    className={`${inputClass} font-mono`}
                  />
                </div>
                <div>
                  <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    缓存与同步模式
                  </label>
                  <select
                    value={cloudSyncMode}
                    onChange={(e) =>
                      setCloudSyncMode(e.target.value as CloudMountConfig['syncMode'])
                    }
                    className={inputClass}
                  >
                    <option value="按需同步">按需同步 (占位文件)</option>
                    <option value="直连挂载">直连挂载 (零本地占用)</option>
                    <option value="离线镜像">离线镜像</option>
                  </select>
                </div>
              </div>

              <div>
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                  连接账号 / Access Key 标识
                </label>
                <input
                  type="text"
                  value={cloudAccount}
                  onChange={(e) => setCloudAccount(e.target.value)}
                  className={inputClass}
                />
              </div>
            </form>
          )}
        </div>

        {/* Footer */}
        <div className="px-5 py-3 border-t border-neutral-200/90 dark:border-white/[0.08] flex items-center justify-end gap-2.5 bg-white/70 dark:bg-[#191A1E]">
          <button
            type="button"
            onClick={onClose}
            disabled={mounting}
            className="px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-300 bg-black/[0.05] dark:bg-white/[0.08] hover:bg-black/[0.09] dark:hover:bg-white/[0.13] transition-colors cursor-pointer disabled:opacity-50"
          >
            取消
          </button>
          <button
            type="submit"
            form={tab === 'nfs' ? 'mount-nfs-form' : 'mount-cloud-form'}
            disabled={tab === 'nfs' && (mounting || isExperimentalV4)}
            className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
          >
            {tab === 'nfs' && mounting && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
            <span>
              {tab === 'nfs'
                ? mounting
                  ? '正在挂载 NFS...'
                  : '通过 NfsSharp 挂载'
                : '连接并挂载云盘'}
            </span>
          </button>
        </div>
      </div>
    </div>
  );
};
