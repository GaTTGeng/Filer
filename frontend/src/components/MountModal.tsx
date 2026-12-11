import React, { useState, useEffect } from 'react';
import {
  X,
  Server,
  Cloud,
  Search,
  Loader2,
  FolderCheck,
  AlertTriangle,
  LogIn,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  PlugZap,
} from 'lucide-react';
import {
  CloudMountConfig,
  CloudMountRequest,
  NfsExportInfo,
  NfsMountConfig,
  WebDavPreset,
} from '../types';
import { filerApi } from '../services/filerApi';

const FALLBACK_PRESETS: WebDavPreset[] = [
  {
    id: 'jianguoyun',
    name: '坚果云',
    badge: '官方直连',
    description: '登录坚果云账号后直接连接云盘',
    defaultDisplayName: '坚果云',
    defaultEndpoint: 'https://dav.jianguoyun.com/dav',
    endpointPlaceholder: 'https://dav.jianguoyun.com/dav',
    requiresEndpointConfiguration: false,
    defaultRoot: '/',
    defaultLoginUrl: 'https://www.jianguoyun.com/d/login',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: ['session'],
    captureTokenKeys: ['token'],
  },
  {
    id: 'baidu',
    name: '百度网盘',
    badge: '需配置服务地址',
    description: '填写已部署的 WebDAV 服务地址后，登录账号并连接',
    defaultDisplayName: '百度网盘',
    defaultEndpoint: '',
    endpointPlaceholder: '例如 https://dav.example.com/dav/baidu',
    requiresEndpointConfiguration: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://pan.baidu.com/',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: ['BDUSS', 'STOKEN'],
    captureTokenKeys: ['token', 'access_token'],
  },
  {
    id: 'aliyun',
    name: '阿里云盘',
    badge: '需配置服务地址',
    description: '填写已部署的 WebDAV 服务地址后，登录账号并连接',
    defaultDisplayName: '阿里云盘',
    defaultEndpoint: '',
    endpointPlaceholder: '例如 https://dav.example.com/dav/aliyun',
    requiresEndpointConfiguration: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://www.alipan.com/sign/in',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: ['token', 'session'],
    captureTokenKeys: ['token', 'access_token'],
  },
  {
    id: 'onedrive',
    name: 'OneDrive',
    badge: '需配置服务地址',
    description: '填写已部署的 WebDAV 服务地址后，登录账号并连接',
    defaultDisplayName: 'OneDrive',
    defaultEndpoint: '',
    endpointPlaceholder: '例如 https://dav.example.com/dav/onedrive',
    requiresEndpointConfiguration: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://onedrive.live.com/',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: ['FedAuth', 'rtFa'],
    captureTokenKeys: ['token', 'access_token'],
  },
  {
    id: 'nextcloud',
    name: 'Nextcloud',
    badge: '私有云',
    description: '填写 Nextcloud WebDAV 地址后，登录账号并连接',
    defaultDisplayName: 'Nextcloud',
    defaultEndpoint: '',
    endpointPlaceholder: 'https://cloud.example.com/remote.php/dav/files/username',
    requiresEndpointConfiguration: true,
    defaultRoot: '/',
    defaultLoginUrl: '',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: ['nc_token'],
    captureTokenKeys: ['token'],
  },
  {
    id: 'webdav',
    name: 'WebDAV',
    badge: '自定义',
    description: '连接任意 WebDAV 网盘或 NAS',
    defaultDisplayName: 'WebDAV 云盘',
    defaultEndpoint: '',
    endpointPlaceholder: 'https://dav.example.com/dav',
    requiresEndpointConfiguration: true,
    defaultRoot: '/',
    defaultLoginUrl: '',
    supportsWebLogin: true,
    preferredAuthMode: 'web_login',
    captureCookieNames: [],
    captureTokenKeys: ['token'],
  },
];

interface MountModalProps {
  open: boolean;
  defaultTab?: 'nfs' | 'cloud';
  onClose: () => void;
  onMountNfs: (displayName: string, config: NfsMountConfig) => Promise<void> | void;
  onMountCloud?: (request: CloudMountRequest) => Promise<void> | void;
}

export const MountModal: React.FC<MountModalProps> = ({
  open,
  defaultTab = 'cloud',
  onClose,
  onMountNfs,
  onMountCloud,
}) => {
  const [tab, setTab] = useState<'cloud' | 'nfs'>(defaultTab);

  // Cloud form state
  const [presets, setPresets] = useState<WebDavPreset[]>(FALLBACK_PRESETS);
  const [selectedPresetId, setSelectedPresetId] = useState<string>('jianguoyun');
  const [cloudName, setCloudName] = useState('坚果云');
  const [cloudEndpoint, setCloudEndpoint] = useState('https://dav.jianguoyun.com/dav');
  const [cloudLoginUrl, setCloudLoginUrl] = useState('https://www.jianguoyun.com/d/login');
  const [cloudRoot, setCloudRoot] = useState('/');
  const [cloudSyncMode, setCloudSyncMode] = useState<CloudMountConfig['syncMode']>('直连挂载');
  const [cloudUsername, setCloudUsername] = useState('');
  const [cloudPassword, setCloudPassword] = useState('');
  const [cloudReadOnly, setCloudReadOnly] = useState(false);
  const [cloudAllowInsecureTls, setCloudAllowInsecureTls] = useState(false);
  const [cloudAnonymous, setCloudAnonymous] = useState(false);
  const [anonymousVerified, setAnonymousVerified] = useState(false);
  const [showAdvancedCloud, setShowAdvancedCloud] = useState(false);

  const [webLoggingIn, setWebLoggingIn] = useState(false);
  const [capturedCredentialKey, setCapturedCredentialKey] = useState<string | null>(null);
  const [capturedAccountHint, setCapturedAccountHint] = useState<string | null>(null);
  const [cloudStatusMessage, setCloudStatusMessage] = useState<string | null>(null);
  const [cloudError, setCloudError] = useState<string | null>(null);
  const [testingCloud, setTestingCloud] = useState(false);
  const [cloudTestNotice, setCloudTestNotice] = useState<string | null>(null);

  // NFS form state
  const [host, setHost] = useState('192.168.10.88');
  const [port, setPort] = useState(2049);
  const [exportPath, setExportPath] = useState('/srv/datasets');
  const [displayName, setDisplayName] = useState('实验室共享盘');
  const [protocol, setProtocol] = useState<'NFSv3 (TCP)' | 'NFSv4.1 (实验)'>('NFSv3 (TCP)');
  const [uid, setUid] = useState(1000);
  const [gid, setGid] = useState(1000);
  const [privilegedSourcePort, setPrivilegedSourcePort] = useState(false);
  const [directoryCache, setDirectoryCache] = useState(true);
  const [readOnly, setReadOnly] = useState(false);

  const [discovering, setDiscovering] = useState(false);
  const [discoveredExports, setDiscoveredExports] = useState<NfsExportInfo[]>([]);
  const [discoverNotice, setDiscoverNotice] = useState<string | null>(null);
  const [discoverError, setDiscoverError] = useState<string | null>(null);
  const [mounting, setMounting] = useState(false);
  const [mountError, setMountError] = useState<string | null>(null);

  const isExperimentalV4 = protocol === 'NFSv4.1 (实验)';
  const selectedPreset =
    presets.find((p) => p.id === selectedPresetId) ?? presets[0] ?? FALLBACK_PRESETS[0];
  const needsEndpointInput =
    Boolean(selectedPreset.requiresEndpointConfiguration) && !cloudEndpoint.trim();

  const applyPreset = (preset: WebDavPreset) => {
    setSelectedPresetId(preset.id);
    setCloudName(preset.defaultDisplayName);
    setCloudEndpoint(preset.defaultEndpoint);
    setCloudLoginUrl(preset.defaultLoginUrl);
    setCloudRoot(preset.defaultRoot || '/');
    setCloudUsername('');
    setCloudPassword('');
    setCapturedCredentialKey(null);
    setCapturedAccountHint(null);
    setCloudAnonymous(false);
    setAnonymousVerified(false);
    setCloudStatusMessage(null);
    setCloudError(null);
    setCloudTestNotice(null);
    setShowAdvancedCloud(false);
  };

  useEffect(() => {
    if (!open) return;
    setTab(defaultTab);
    setDiscoveredExports([]);
    setDiscoverNotice(null);
    setDiscoverError(null);
    setMountError(null);
    setCloudError(null);
    setCloudStatusMessage(null);
    setCloudTestNotice(null);
    setCloudUsername('');
    setCloudPassword('');
    setCapturedCredentialKey(null);
    setCapturedAccountHint(null);
    setCloudAnonymous(false);
    setAnonymousVerified(false);
    setMounting(false);
    setWebLoggingIn(false);

    let cancelled = false;
    void filerApi.cloud
      .getPresets()
      .then((res) => {
        if (!cancelled && res.presets && res.presets.length > 0) {
          setPresets(res.presets);
        }
      })
      .catch(() => {
        // Keep built-in fallback presets if host is temporarily unavailable.
      });

    return () => {
      cancelled = true;
    };
  }, [open, defaultTab]);

  useEffect(() => {
    if (!open) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !mounting && !webLoggingIn) {
        e.preventDefault();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [open, mounting, webLoggingIn, onClose]);

  if (!open) return null;

  const parseNonNegativeInt = (value: number, fallback: number) =>
    Number.isFinite(value) ? Math.max(0, Math.trunc(value)) : fallback;

  const buildCloudMountRequest = (webLoginOverride?: {
    credentialKey: string;
    accountHint?: string | null;
  }): CloudMountRequest => {
    if (webLoginOverride) {
      return {
        displayName: cloudName.trim() || selectedPreset.defaultDisplayName,
        config: {
          provider: 'WebDAV',
          endpoint: cloudEndpoint.trim() || selectedPreset.defaultEndpoint,
          bucketOrRoot: cloudRoot.trim() || '/',
          account: webLoginOverride.accountHint?.trim() || '',
          syncMode: cloudSyncMode,
          readOnly: cloudReadOnly,
          allowInsecureTls: cloudAllowInsecureTls,
        },
        credentialKey: webLoginOverride.credentialKey,
        autoMount: true,
      };
    }

    const trimmedUser = cloudUsername.trim();
    const hasManualCreds = trimmedUser.length > 0 || cloudPassword.length > 0;

    return {
      displayName: cloudName.trim() || selectedPreset.defaultDisplayName,
      config: {
        provider: 'WebDAV',
        endpoint: cloudEndpoint.trim(),
        bucketOrRoot: cloudRoot.trim() || '/',
        account: trimmedUser || capturedAccountHint || '',
        syncMode: cloudSyncMode,
        readOnly: cloudReadOnly,
        allowInsecureTls: cloudAllowInsecureTls,
      },
      ...(!cloudAnonymous && hasManualCreds
        ? {
            credentials: {
              username: trimmedUser || undefined,
              password: cloudPassword || undefined,
            },
          }
        : !cloudAnonymous && capturedCredentialKey
          ? { credentialKey: capturedCredentialKey }
          : {}),
      autoMount: true,
    };
  };

  const executeCloudMount = async (webLoginOverride?: {
    credentialKey: string;
    accountHint?: string | null;
  }) => {
    if (!onMountCloud) return;
    setMounting(true);
    setCloudError(null);
    try {
      await onMountCloud(buildCloudMountRequest(webLoginOverride));
      onClose();
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '连接云盘失败';
      setCloudError(message);
      setShowAdvancedCloud(true);
    } finally {
      setMounting(false);
    }
  };

  const handleCloudWebLogin = async (autoConnectAfterLogin: boolean) => {
    if (webLoggingIn || mounting) return;
    setWebLoggingIn(true);
    setCloudError(null);
    setCloudStatusMessage(null);
    setCloudTestNotice(null);

    try {
      const res = await filerApi.cloud.startWebLogin({
        presetId: selectedPreset.id,
        loginUrl: cloudLoginUrl.trim() || selectedPreset.defaultLoginUrl,
        targetEndpoint: cloudEndpoint.trim() || selectedPreset.defaultEndpoint,
        title: `登录 ${selectedPreset.name}`,
        captureCookieNames: selectedPreset.captureCookieNames,
        captureTokenKeys: selectedPreset.captureTokenKeys,
        label: cloudName.trim() || selectedPreset.defaultDisplayName,
      });

      if (res.cancelled) {
        setCloudStatusMessage('已取消登录');
        return;
      }

      if (!res.captured || !res.credentialKey) {
        setCloudError(res.message || '未完成登录，请重试');
        return;
      }

      setCloudUsername('');
      setCloudPassword('');
      setCloudAnonymous(false);
      setCapturedCredentialKey(res.credentialKey);
      setCapturedAccountHint(res.accountHint ?? null);
      setCloudStatusMessage('登录成功');

      if (autoConnectAfterLogin && onMountCloud) {
        setWebLoggingIn(false);
        await executeCloudMount({
          credentialKey: res.credentialKey,
          accountHint: res.accountHint ?? null,
        });
        return;
      }
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '打开登录窗口失败';
      setCloudError(message);
    } finally {
      setWebLoggingIn(false);
    }
  };

  const handleTestCloudConnection = async () => {
    if (testingCloud || mounting || !cloudEndpoint.trim()) return;
    setTestingCloud(true);
    setCloudError(null);
    setCloudTestNotice(null);
    try {
      const req = buildCloudMountRequest();
      const res = await filerApi.cloud.testConnection({
        config: req.config,
        credentials: req.credentials,
        credentialKey: req.credentialKey,
      });
      const hasManualCreds = cloudUsername.trim().length > 0 || cloudPassword.length > 0;
      if (!hasManualCreds && !capturedCredentialKey) {
        setAnonymousVerified(true);
      }
      setCloudTestNotice(res.message || '连接测试成功');
    } catch (err: unknown) {
      setAnonymousVerified(false);
      const message = err instanceof Error ? err.message : '连接测试失败';
      setCloudError(message);
    } finally {
      setTestingCloud(false);
    }
  };

  const handleSubmitCloud = async (e: React.FormEvent) => {
    e.preventDefault();
    if (mounting || webLoggingIn) return;

    const hasManualCreds = cloudUsername.trim().length > 0 || cloudPassword.length > 0;
    const canMountWithoutWebLogin =
      Boolean(capturedCredentialKey) || hasManualCreds || cloudAnonymous || anonymousVerified;

    if (!canMountWithoutWebLogin && selectedPreset.supportsWebLogin) {
      await handleCloudWebLogin(true);
      return;
    }

    await executeCloudMount();
  };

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
      });
      onClose();
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '挂载 NFS 卷失败';
      setMountError(message);
    } finally {
      setMounting(false);
    }
  };

  const inputClass =
    'w-full px-3 py-1.5 text-[13px] rounded-[7px] bg-white dark:bg-[#141518] text-neutral-900 dark:text-neutral-100 border border-neutral-200 dark:border-white/[0.12] focus:border-[#007AFF] focus:outline-none transition-colors';

  const hasCloudCredentialsReady =
    Boolean(capturedCredentialKey) ||
    cloudUsername.trim().length > 0 ||
    cloudPassword.length > 0 ||
    cloudAnonymous ||
    anonymousVerified;

  return (
    <div
      className="fixed inset-0 z-50 bg-black/45 backdrop-blur-xs flex items-center justify-center p-4"
      onClick={() => {
        if (!mounting && !webLoggingIn) onClose();
      }}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-[560px] max-h-[90vh] rounded-[14px] bg-[#F8F9FA] dark:bg-[#1E1F23] border border-black/10 dark:border-white/[0.12] shadow-2xl flex flex-col overflow-hidden"
      >
        {/* Header */}
        <div className="px-5 py-3.5 border-b border-neutral-200/90 dark:border-white/[0.08] flex items-center justify-between">
          <div className="flex items-center gap-2">
            {tab === 'cloud' ? (
              <Cloud className="w-4 h-4 text-[#007AFF] dark:text-[#409CFF]" />
            ) : (
              <Server className="w-4 h-4 text-[#007AFF] dark:text-[#409CFF]" />
            )}
            <h2 className="text-[14.5px] font-semibold text-neutral-900 dark:text-white">
              {tab === 'cloud' ? '连接云盘存储' : '挂载 NFS 共享盘'}
            </h2>
          </div>
          <button
            type="button"
            onClick={onClose}
            disabled={mounting || webLoggingIn}
            aria-label="关闭挂载弹窗"
            className="p-1 rounded-md text-neutral-400 hover:text-neutral-800 dark:hover:text-white hover:bg-black/[0.06] dark:hover:bg-white/[0.08] cursor-pointer disabled:opacity-50"
          >
            <X className="w-4 h-4" />
          </button>
        </div>

        {/* Mode Switcher Tabs */}
        <div className="px-5 pt-3.5 pb-1">
          <div className="grid grid-cols-2 p-1 rounded-[9px] bg-black/[0.05] dark:bg-white/[0.06]">
            <button
              type="button"
              onClick={() => setTab('cloud')}
              className={`flex items-center justify-center gap-1.5 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-colors cursor-pointer ${
                tab === 'cloud'
                  ? 'bg-white dark:bg-[#2A2C32] text-neutral-900 dark:text-white shadow-xs'
                  : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
              }`}
            >
              <Cloud className="w-3.5 h-3.5" />
              <span>云盘存储</span>
            </button>
            <button
              type="button"
              onClick={() => setTab('nfs')}
              className={`flex items-center justify-center gap-1.5 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-colors cursor-pointer ${
                tab === 'nfs'
                  ? 'bg-white dark:bg-[#2A2C32] text-neutral-900 dark:text-white shadow-xs'
                  : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
              }`}
            >
              <Server className="w-3.5 h-3.5" />
              <span>NFS 共享盘</span>
            </button>
          </div>
        </div>

        {/* Body */}
        <div className="flex-1 overflow-y-auto px-5 py-4">
          {tab === 'cloud' ? (
            <form id="mount-cloud-form" onSubmit={handleSubmitCloud} className="space-y-4">
              {/* Cloud Drive Picker */}
              <div>
                <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-2">
                  选择云盘
                </label>
                <div className="grid grid-cols-3 gap-2">
                  {presets.map((preset) => {
                    const active = preset.id === selectedPreset.id;
                    return (
                      <button
                        key={preset.id}
                        type="button"
                        onClick={() => applyPreset(preset)}
                        className={`flex flex-col items-start gap-0.5 px-3 py-2.5 rounded-[9px] text-left border transition-colors cursor-pointer ${
                          active
                            ? 'bg-[#007AFF]/10 border-[#007AFF] text-[#007AFF] dark:text-[#409CFF]'
                            : 'bg-white dark:bg-[#141518] border-neutral-200 dark:border-white/[0.1] text-neutral-800 dark:text-neutral-200 hover:bg-neutral-50 dark:hover:bg-white/[0.05]'
                        }`}
                      >
                        <span className="text-[12.5px] font-semibold truncate w-full">
                          {preset.name}
                        </span>
                        <span className="text-[10.5px] text-neutral-500 dark:text-neutral-400 truncate w-full">
                          {preset.badge}
                        </span>
                      </button>
                    );
                  })}
                </div>
              </div>

              {/* One-click Login Card */}
              <div className="p-4 rounded-[10px] bg-white dark:bg-[#141518] border border-neutral-200/90 dark:border-white/[0.1] space-y-3">
                <div className="flex items-center justify-between gap-3">
                  <div className="min-w-0">
                    <div className="text-[13.5px] font-semibold text-neutral-900 dark:text-white">
                      {selectedPreset.name}
                    </div>
                    <p className="text-[12px] text-neutral-500 dark:text-neutral-400 mt-0.5">
                      {selectedPreset.description}
                    </p>
                  </div>
                  {capturedCredentialKey && (
                    <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[11px] font-medium bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 shrink-0">
                      <CheckCircle2 className="w-3.5 h-3.5" />
                      已登录
                    </span>
                  )}
                </div>

                {selectedPreset.requiresEndpointConfiguration && (
                  <div>
                    <label
                      htmlFor="cloud-preset-endpoint"
                      className="block text-[11.5px] font-medium text-neutral-600 dark:text-neutral-300 mb-1"
                    >
                      WebDAV 服务地址
                    </label>
                    <input
                      id="cloud-preset-endpoint"
                      type="url"
                      required
                      value={cloudEndpoint}
                      onChange={(e) => {
                        setCloudEndpoint(e.target.value);
                        setAnonymousVerified(false);
                        setCloudError(null);
                      }}
                      placeholder={selectedPreset.endpointPlaceholder || 'https://dav.example.com/dav'}
                      className={`${inputClass} font-mono`}
                    />
                  </div>
                )}

                <button
                  type="button"
                  onClick={() => void handleCloudWebLogin(true)}
                  disabled={webLoggingIn || mounting || needsEndpointInput}
                  className="w-full inline-flex items-center justify-center gap-2 py-2.5 px-4 rounded-[8px] text-[13px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                >
                  {webLoggingIn || mounting ? (
                    <Loader2 className="w-4 h-4 animate-spin" />
                  ) : (
                    <LogIn className="w-4 h-4" />
                  )}
                  <span>
                    {webLoggingIn
                      ? `正在登录 ${selectedPreset.name}...`
                      : mounting
                        ? `正在连接 ${selectedPreset.name}...`
                        : capturedCredentialKey
                          ? `重新登录 ${selectedPreset.name}`
                          : `登录并连接 ${selectedPreset.name}`}
                  </span>
                </button>

                {cloudStatusMessage && !cloudError && (
                  <p className="text-[11.5px] text-emerald-700 dark:text-emerald-300">
                    {cloudStatusMessage}
                  </p>
                )}
              </div>

              {cloudError && (
                <div className="px-3 py-2 rounded-lg bg-red-50 dark:bg-red-500/10 border border-red-200/90 dark:border-red-500/25 text-[12px] text-red-700 dark:text-red-300 leading-relaxed">
                  {cloudError}
                </div>
              )}

              {cloudTestNotice && !cloudError && (
                <div className="px-3 py-2 rounded-lg bg-emerald-50 dark:bg-emerald-500/10 border border-emerald-200/90 dark:border-emerald-500/25 text-[12px] text-emerald-700 dark:text-emerald-300 leading-relaxed">
                  {cloudTestNotice}
                </div>
              )}

              {/* Collapsible Advanced Settings */}
              <div className="border-t border-neutral-200/80 dark:border-white/[0.08] pt-3">
                <button
                  type="button"
                  onClick={() => setShowAdvancedCloud((prev) => !prev)}
                  className="flex items-center gap-1.5 text-[12px] font-medium text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200 cursor-pointer"
                >
                  {showAdvancedCloud ? (
                    <ChevronDown className="w-3.5 h-3.5" />
                  ) : (
                    <ChevronRight className="w-3.5 h-3.5" />
                  )}
                  <span>高级设置</span>
                </button>

                {showAdvancedCloud && (
                  <div className="mt-3 space-y-3">
                    <div className="grid grid-cols-2 gap-3">
                      <div>
                        <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                          显示名称
                        </label>
                        <input
                          type="text"
                          value={cloudName}
                          onChange={(e) => setCloudName(e.target.value)}
                          className={inputClass}
                        />
                      </div>
                      <div>
                        <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                          根目录
                        </label>
                        <input
                          type="text"
                          value={cloudRoot}
                          onChange={(e) => setCloudRoot(e.target.value)}
                          placeholder="/"
                          className={`${inputClass} font-mono`}
                        />
                      </div>
                    </div>

                    <div>
                      <div className="flex items-center justify-between mb-1">
                        <label className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                          服务地址
                        </label>
                        <button
                          type="button"
                          onClick={() => void handleTestCloudConnection()}
                          disabled={testingCloud || !cloudEndpoint.trim()}
                          className="inline-flex items-center gap-1 text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer disabled:opacity-50"
                        >
                          {testingCloud ? (
                            <Loader2 className="w-3 h-3 animate-spin" />
                          ) : (
                            <PlugZap className="w-3 h-3" />
                          )}
                          <span>{testingCloud ? '测试中...' : '测试连接'}</span>
                        </button>
                      </div>
                      <input
                        type="text"
                        required
                        value={cloudEndpoint}
                        onChange={(e) => setCloudEndpoint(e.target.value)}
                        placeholder="https://dav.example.com/dav"
                        className={`${inputClass} font-mono`}
                      />
                    </div>

                    <div>
                      <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                        登录页面地址
                      </label>
                      <input
                        type="text"
                        value={cloudLoginUrl}
                        onChange={(e) => setCloudLoginUrl(e.target.value)}
                        placeholder="https://pan.baidu.com/"
                        className={`${inputClass} font-mono`}
                      />
                    </div>

                    <div className="grid grid-cols-2 gap-3">
                      <div>
                        <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                          账号（可选）
                        </label>
                        <input
                          type="text"
                          value={cloudUsername}
                          onChange={(e) => setCloudUsername(e.target.value)}
                          placeholder="留空则使用网页登录"
                          className={inputClass}
                        />
                      </div>
                      <div>
                        <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                          密码（可选）
                        </label>
                        <input
                          type="password"
                          value={cloudPassword}
                          onChange={(e) => setCloudPassword(e.target.value)}
                          placeholder="密码或应用密码"
                          className={inputClass}
                        />
                      </div>
                    </div>

                    <div className="grid grid-cols-2 gap-3 items-end">
                      <div>
                        <label className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                          同步模式
                        </label>
                        <select
                          value={cloudSyncMode}
                          onChange={(e) =>
                            setCloudSyncMode(e.target.value as CloudMountConfig['syncMode'])
                          }
                          className={inputClass}
                        >
                          <option value="直连挂载">直连挂载</option>
                        </select>
                      </div>
                      <div className="flex flex-col gap-1.5 text-[12px] text-neutral-700 dark:text-neutral-300 pb-0.5">
                        <label className="inline-flex items-center gap-2 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={cloudAnonymous}
                            onChange={(e) => setCloudAnonymous(e.target.checked)}
                            className="accent-[#007AFF] rounded"
                          />
                          <span>匿名连接（免登录）</span>
                        </label>
                        <label className="inline-flex items-center gap-2 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={cloudReadOnly}
                            onChange={(e) => setCloudReadOnly(e.target.checked)}
                            className="accent-[#007AFF] rounded"
                          />
                          <span>只读挂载</span>
                        </label>
                        <label className="inline-flex items-center gap-2 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={cloudAllowInsecureTls}
                            onChange={(e) => setCloudAllowInsecureTls(e.target.checked)}
                            className="accent-[#007AFF] rounded"
                          />
                          <span>允许自签名证书</span>
                        </label>
                      </div>
                    </div>
                  </div>
                )}
              </div>
            </form>
          ) : (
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

              <div>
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
                      当前版本推荐使用成熟的 <span className="font-semibold">NFSv3 (TCP)</span>。NFSv4.1
                      目前仍为实验性支持，暂未开放挂载入口。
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

              {/* Mount Options */}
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
            </form>
          )}
        </div>

        {/* Footer */}
        <div className="px-5 py-3 border-t border-neutral-200/90 dark:border-white/[0.08] flex items-center justify-end gap-2.5 bg-white/70 dark:bg-[#191A1E]">
          <button
            type="button"
            onClick={onClose}
            disabled={mounting || webLoggingIn}
            className="px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-300 bg-black/[0.05] dark:bg-white/[0.08] hover:bg-black/[0.09] dark:hover:bg-white/[0.13] transition-colors cursor-pointer disabled:opacity-50"
          >
            取消
          </button>
          <button
            type="submit"
            form={tab === 'cloud' ? 'mount-cloud-form' : 'mount-nfs-form'}
            disabled={
              mounting ||
              webLoggingIn ||
              (tab === 'nfs' && isExperimentalV4) ||
              (tab === 'cloud' && (!onMountCloud || needsEndpointInput))
            }
            className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
          >
            {(mounting || webLoggingIn) && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
            <span>
              {tab === 'cloud'
                ? webLoggingIn
                  ? '正在登录...'
                  : mounting
                    ? '正在连接云盘...'
                    : hasCloudCredentialsReady
                      ? '连接并挂载'
                      : '登录并连接'
                : mounting
                  ? '正在挂载 NFS...'
                  : '挂载 NFS'}
            </span>
          </button>
        </div>
      </div>
    </div>
  );
};
