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
  ExternalLink,
  Play,
  Square,
  HardDrive,
  Copy,
} from 'lucide-react';
import {
  CloudGatewayProgressEvent,
  CloudGatewayStatus,
  CloudMountRequest,
  NfsExportInfo,
  NfsMountConfig,
  WebDavPreset,
} from '../types';
import { filerApi } from '../services/filerApi';

const FALLBACK_PRESETS: WebDavPreset[] = [
  {
    id: 'builtin-gateway',
    name: '内置云盘网关',
    badge: '内置服务',
    description: '内置 OpenList 网关，统一管理百度网盘、阿里云盘、OneDrive 等多个云盘',
    defaultDisplayName: '内置云盘',
    defaultEndpoint: '',
    endpointPlaceholder: '由内置 WebDAV 服务自动分配',
    requiresEndpointConfiguration: false,
    usesBuiltInGateway: true,
    defaultRoot: '/',
    defaultLoginUrl: '',
    supportsWebLogin: false,
    preferredAuthMode: 'builtin_gateway',
    captureCookieNames: [],
    captureTokenKeys: [],
  },
  {
    id: 'jianguoyun',
    name: '坚果云',
    badge: '官方直连',
    description: '登录坚果云账号后直接连接云盘',
    defaultDisplayName: '坚果云',
    defaultEndpoint: 'https://dav.jianguoyun.com/dav',
    endpointPlaceholder: 'https://dav.jianguoyun.com/dav',
    requiresEndpointConfiguration: false,
    usesBuiltInGateway: false,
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
    badge: '内置服务',
    description: '通过内置 WebDAV 网关连接百度网盘，无需外部部署',
    defaultDisplayName: '百度网盘',
    defaultEndpoint: '',
    endpointPlaceholder: '由内置 WebDAV 服务自动分配',
    requiresEndpointConfiguration: false,
    usesBuiltInGateway: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://pan.baidu.com/',
    supportsWebLogin: false,
    preferredAuthMode: 'builtin_gateway',
    captureCookieNames: ['BDUSS', 'STOKEN'],
    captureTokenKeys: ['token', 'access_token'],
  },
  {
    id: 'aliyun',
    name: '阿里云盘',
    badge: '内置服务',
    description: '通过内置 WebDAV 网关连接阿里云盘，无需外部部署',
    defaultDisplayName: '阿里云盘',
    defaultEndpoint: '',
    endpointPlaceholder: '由内置 WebDAV 服务自动分配',
    requiresEndpointConfiguration: false,
    usesBuiltInGateway: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://www.alipan.com/sign/in',
    supportsWebLogin: false,
    preferredAuthMode: 'builtin_gateway',
    captureCookieNames: ['token', 'session'],
    captureTokenKeys: ['token', 'access_token'],
  },
  {
    id: 'onedrive',
    name: 'OneDrive',
    badge: '内置服务',
    description: '通过内置 WebDAV 网关连接 OneDrive，无需外部部署',
    defaultDisplayName: 'OneDrive',
    defaultEndpoint: '',
    endpointPlaceholder: '由内置 WebDAV 服务自动分配',
    requiresEndpointConfiguration: false,
    usesBuiltInGateway: true,
    defaultRoot: '/',
    defaultLoginUrl: 'https://onedrive.live.com/',
    supportsWebLogin: false,
    preferredAuthMode: 'builtin_gateway',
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
    usesBuiltInGateway: false,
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
    usesBuiltInGateway: false,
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

  // Cloud form state (all advanced parameters automatically use optimal defaults)
  const [presets, setPresets] = useState<WebDavPreset[]>(FALLBACK_PRESETS);
  const [selectedPresetId, setSelectedPresetId] = useState<string>('builtin-gateway');
  const [cloudEndpoint, setCloudEndpoint] = useState('');
  const [cloudUsername, setCloudUsername] = useState('');
  const [cloudPassword, setCloudPassword] = useState('');

  const [gatewayStatus, setGatewayStatus] = useState<CloudGatewayStatus | null>(null);
  const [gatewayProgress, setGatewayProgress] = useState<CloudGatewayProgressEvent | null>(null);
  const [gatewayBusy, setGatewayBusy] = useState(false);
  const [gatewayAdminCreds, setGatewayAdminCreds] = useState<{
    username: string;
    password: string;
  } | null>(null);
  const [copiedAdminPassword, setCopiedAdminPassword] = useState(false);

  const [webLoggingIn, setWebLoggingIn] = useState(false);
  const [capturedCredentialKey, setCapturedCredentialKey] = useState<string | null>(null);
  const [capturedAccountHint, setCapturedAccountHint] = useState<string | null>(null);
  const [cloudStatusMessage, setCloudStatusMessage] = useState<string | null>(null);
  const [cloudError, setCloudError] = useState<string | null>(null);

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
  const usesBuiltInGateway = Boolean(selectedPreset.usesBuiltInGateway);
  const needsEndpointInput =
    !usesBuiltInGateway &&
    Boolean(selectedPreset.requiresEndpointConfiguration) &&
    !cloudEndpoint.trim();

  const applyPreset = (preset: WebDavPreset) => {
    setSelectedPresetId(preset.id);
    setCloudEndpoint(preset.defaultEndpoint);
    setCloudUsername('');
    setCloudPassword('');
    setCapturedCredentialKey(null);
    setCapturedAccountHint(null);
    setCloudStatusMessage(null);
    setCloudError(null);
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
    setCloudUsername('');
    setCloudPassword('');
    setCapturedCredentialKey(null);
    setCapturedAccountHint(null);
    setGatewayProgress(null);
    setGatewayBusy(false);
    setGatewayAdminCreds(null);
    setCopiedAdminPassword(false);
    setMounting(false);
    setWebLoggingIn(false);

    let cancelled = false;
    void filerApi.cloud
      .getPresets()
      .then((res) => {
        if (!cancelled && res.presets && res.presets.length > 0) {
          setPresets(res.presets);
          setSelectedPresetId((prev) => {
            const matched = res.presets.find((p) => p.id === prev) ?? res.presets[0];
            if (!matched.requiresEndpointConfiguration) {
              setCloudEndpoint(matched.defaultEndpoint);
            }
            return matched.id;
          });
        }
      })
      .catch(() => {
        // Keep built-in fallback presets if host is temporarily unavailable.
      });

    void filerApi.cloud.gateway
      .getStatus()
      .then((status) => {
        if (!cancelled) {
          setGatewayStatus(status);
        }
      })
      .catch(() => {
        // Gateway status is optional in headless/mocked environments.
      });

    const unsubState = filerApi.events.onCloudGatewayStateChanged((status) => {
      if (!cancelled) {
        setGatewayStatus(status);
      }
    });
    const unsubProgress = filerApi.events.onCloudGatewayProgress((progress) => {
      if (!cancelled) {
        setGatewayProgress(progress);
      }
    });

    return () => {
      cancelled = true;
      unsubState();
      unsubProgress();
    };
  }, [open, defaultTab]);

  useEffect(() => {
    if (!open) return;
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !mounting && !webLoggingIn && !gatewayBusy) {
        e.preventDefault();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [open, mounting, webLoggingIn, gatewayBusy, onClose]);

  if (!open) return null;

  const parseNonNegativeInt = (value: number, fallback: number) =>
    Number.isFinite(value) ? Math.max(0, Math.trunc(value)) : fallback;

  const buildCloudMountRequest = (override?: {
    endpoint?: string;
    credentialKey?: string;
    accountHint?: string | null;
  }): CloudMountRequest => {
    if (override) {
      const endpoint =
        override.endpoint?.trim() || cloudEndpoint.trim() || selectedPreset.defaultEndpoint;
      return {
        displayName: selectedPreset.defaultDisplayName,
        config: {
          provider: 'WebDAV',
          endpoint,
          bucketOrRoot: selectedPreset.defaultRoot || '/',
          account: override.accountHint?.trim() || '',
          syncMode: '直连挂载',
          readOnly: false,
          allowInsecureTls: false,
        },
        ...(override.credentialKey ? { credentialKey: override.credentialKey } : {}),
        autoMount: true,
      };
    }

    const endpoint = cloudEndpoint.trim() || selectedPreset.defaultEndpoint;
    const trimmedUser = cloudUsername.trim();
    const hasManualCreds = trimmedUser.length > 0 || cloudPassword.length > 0;

    return {
      displayName: selectedPreset.defaultDisplayName,
      config: {
        provider: 'WebDAV',
        endpoint,
        bucketOrRoot: selectedPreset.defaultRoot || '/',
        account: trimmedUser || capturedAccountHint?.trim() || '',
        syncMode: '直连挂载',
        readOnly: false,
        allowInsecureTls: false,
      },
      ...(hasManualCreds
        ? {
            credentials: {
              username: trimmedUser || undefined,
              password: cloudPassword || undefined,
            },
          }
        : capturedCredentialKey
          ? { credentialKey: capturedCredentialKey }
          : {}),
      autoMount: true,
    };
  };

  const executeCloudMount = async (override?: {
    endpoint?: string;
    credentialKey?: string;
    accountHint?: string | null;
  }) => {
    if (!onMountCloud) return;
    setMounting(true);
    setCloudError(null);
    try {
      await onMountCloud(buildCloudMountRequest(override));
      onClose();
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '连接云盘失败';
      setCloudError(message);
    } finally {
      setMounting(false);
    }
  };

  const handleConnectBuiltInGateway = async () => {
    if (gatewayBusy || mounting || !onMountCloud) return;
    setGatewayBusy(true);
    setCloudError(null);
    setCloudStatusMessage(null);
    try {
      const status = await filerApi.cloud.gateway.ensureRunning(true);
      setGatewayStatus(status);
      setGatewayProgress(null);
      setGatewayBusy(false);
      await executeCloudMount({
        endpoint: status.endpoint,
        credentialKey: status.managedCredentialKey,
        accountHint: 'admin',
      });
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '启动内置 WebDAV 服务失败';
      setCloudError(message);
      setGatewayBusy(false);
    }
  };

  const handleOpenGatewayAdmin = async () => {
    if (gatewayBusy || mounting) return;
    setGatewayBusy(true);
    setCloudError(null);
    setCloudStatusMessage(null);
    setCopiedAdminPassword(false);
    try {
      const result = await filerApi.cloud.gateway.openAdmin();
      setGatewayStatus(result.status);
      setGatewayProgress(null);
      if (result.adminPassword) {
        setGatewayAdminCreds({
          username: result.adminUsername || 'admin',
          password: result.adminPassword,
        });
      }
      setCloudStatusMessage('已打开内置云盘管理页面，请使用下方管理员凭据登录并添加云盘账号。');
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '打开内置云盘管理页面失败';
      setCloudError(message);
    } finally {
      setGatewayBusy(false);
    }
  };

  const handleCopyAdminPassword = async () => {
    if (!gatewayAdminCreds?.password) return;
    try {
      await navigator.clipboard.writeText(gatewayAdminCreds.password);
      setCopiedAdminPassword(true);
    } catch {
      setCloudError('复制密码失败，请手动选中复制。');
    }
  };

  const handleToggleGatewayService = async () => {
    if (gatewayBusy || mounting) return;
    setGatewayBusy(true);
    setCloudError(null);
    try {
      const next = gatewayStatus?.running
        ? await filerApi.cloud.gateway.stop()
        : await filerApi.cloud.gateway.ensureRunning(true);
      setGatewayStatus(next);
      setGatewayProgress(null);
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : '切换内置服务状态失败';
      setCloudError(message);
    } finally {
      setGatewayBusy(false);
    }
  };

  const handleCloudWebLogin = async (autoConnectAfterLogin: boolean) => {
    if (webLoggingIn || mounting) return;
    setWebLoggingIn(true);
    setCloudError(null);
    setCloudStatusMessage(null);

    try {
      const res = await filerApi.cloud.startWebLogin({
        presetId: selectedPreset.id,
        loginUrl: selectedPreset.defaultLoginUrl,
        targetEndpoint: cloudEndpoint.trim() || selectedPreset.defaultEndpoint,
        title: `登录 ${selectedPreset.name}`,
        captureCookieNames: selectedPreset.captureCookieNames,
        captureTokenKeys: selectedPreset.captureTokenKeys,
        label: selectedPreset.defaultDisplayName,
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

  const handleSubmitCloud = async (e: React.FormEvent) => {
    e.preventDefault();
    if (mounting || webLoggingIn || gatewayBusy) return;

    if (usesBuiltInGateway) {
      await handleConnectBuiltInGateway();
      return;
    }

    const hasManualCreds = cloudUsername.trim().length > 0 || cloudPassword.length > 0;
    if (!hasManualCreds && !capturedCredentialKey && selectedPreset.supportsWebLogin) {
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

  const isBusy = mounting || webLoggingIn || gatewayBusy;

  const gatewayStatusLabel = (() => {
    if (!gatewayStatus) return '正在检测内置服务...';
    switch (gatewayStatus.state) {
      case 'running':
        return `运行中 · 127.0.0.1:${gatewayStatus.port}`;
      case 'starting':
        return '正在启动内置服务...';
      case 'installing':
        return gatewayProgress?.message || '正在安装内置服务...';
      case 'stopping':
        return '正在停止内置服务...';
      case 'stopped':
        return '已安装 · 未启动';
      case 'not_installed':
        return '首次连接将自动安装内置服务';
      case 'error':
        return gatewayStatus.errorMessage || '内置服务状态异常';
      default:
        return '已就绪';
    }
  })();

  return (
    <div
      className="fixed inset-0 z-50 bg-black/45 backdrop-blur-xs flex items-center justify-center p-4"
      onClick={() => {
        if (!isBusy) onClose();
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
            disabled={isBusy}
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

              {/* Action Card */}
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
                  {usesBuiltInGateway ? (
                    <span
                      className={`inline-flex items-center gap-1.5 px-2 py-0.5 rounded-full text-[11px] font-medium shrink-0 ${
                        gatewayStatus?.running
                          ? 'bg-emerald-500/12 text-emerald-700 dark:text-emerald-300'
                          : 'bg-neutral-500/12 text-neutral-600 dark:text-neutral-300'
                      }`}
                    >
                      <span
                        className={`w-1.5 h-1.5 rounded-full ${
                          gatewayStatus?.running ? 'bg-emerald-500' : 'bg-neutral-400'
                        }`}
                      />
                      {gatewayStatus?.running ? '服务运行中' : '内置网关'}
                    </span>
                  ) : (
                    capturedCredentialKey && (
                      <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[11px] font-medium bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 shrink-0">
                        <CheckCircle2 className="w-3.5 h-3.5" />
                        已登录
                      </span>
                    )
                  )}
                </div>

                {usesBuiltInGateway ? (
                  <div className="space-y-3">
                    {/* Built-in Gateway Status Strip */}
                    <div className="px-3 py-2.5 rounded-[8px] bg-neutral-50 dark:bg-white/[0.04] border border-neutral-200/80 dark:border-white/[0.08] space-y-2">
                      <div className="flex items-center justify-between gap-2">
                        <div className="flex items-center gap-2 min-w-0">
                          <HardDrive className="w-3.5 h-3.5 text-[#007AFF] dark:text-[#409CFF] shrink-0" />
                          <span className="text-[12px] font-medium text-neutral-700 dark:text-neutral-200 truncate">
                            内置 WebDAV 服务（{gatewayStatus?.engineName || 'OpenList'}）
                          </span>
                        </div>
                        {gatewayStatus?.installed && (
                          <button
                            type="button"
                            onClick={() => void handleToggleGatewayService()}
                            disabled={isBusy}
                            className="inline-flex items-center gap-1 px-2 py-0.5 rounded-md text-[11px] font-medium text-neutral-600 dark:text-neutral-300 hover:bg-black/[0.06] dark:hover:bg-white/[0.08] transition-colors cursor-pointer disabled:opacity-50 shrink-0"
                          >
                            {gatewayStatus.running ? (
                              <>
                                <Square className="w-2.5 h-2.5" />
                                <span>停止</span>
                              </>
                            ) : (
                              <>
                                <Play className="w-2.5 h-2.5" />
                                <span>启动</span>
                              </>
                            )}
                          </button>
                        )}
                      </div>
                      <p className="text-[11.5px] text-neutral-500 dark:text-neutral-400">
                        {gatewayStatusLabel}
                      </p>
                      {gatewayProgress && gatewayProgress.stage !== 'completed' && gatewayProgress.stage !== 'error' && (
                        <div className="space-y-1">
                          <div className="h-1.5 rounded-full bg-black/[0.08] dark:bg-white/[0.1] overflow-hidden">
                            <div
                              className="h-full bg-[#007AFF] transition-all duration-200"
                              style={{ width: `${Math.min(100, Math.max(5, gatewayProgress.percent ?? 15))}%` }}
                            />
                          </div>
                          <p className="text-[11px] text-neutral-500 dark:text-neutral-400">
                            {gatewayProgress.message}
                          </p>
                        </div>
                      )}
                    </div>

                    <div className="grid grid-cols-2 gap-2">
                      <button
                        type="button"
                        onClick={() => void handleOpenGatewayAdmin()}
                        disabled={isBusy}
                        className="inline-flex items-center justify-center gap-1.5 py-2.5 px-3 rounded-[8px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-200 bg-black/[0.05] dark:bg-white/[0.08] hover:bg-black/[0.09] dark:hover:bg-white/[0.13] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                      >
                        <ExternalLink className="w-3.5 h-3.5" />
                        <span>管理云盘账号</span>
                      </button>
                      <button
                        type="button"
                        onClick={() => void handleConnectBuiltInGateway()}
                        disabled={isBusy || !onMountCloud}
                        className="inline-flex items-center justify-center gap-1.5 py-2.5 px-3 rounded-[8px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                      >
                        {gatewayBusy || mounting ? (
                          <Loader2 className="w-3.5 h-3.5 animate-spin" />
                        ) : (
                          <Cloud className="w-3.5 h-3.5" />
                        )}
                        <span>
                          {gatewayBusy
                            ? '正在启动服务...'
                            : mounting
                              ? `正在连接 ${selectedPreset.name}...`
                              : gatewayStatus?.running
                                ? `连接 ${selectedPreset.name}`
                                : `一键启动并连接`}
                        </span>
                      </button>
                    </div>

                    {gatewayAdminCreds && (
                      <div className="px-3 py-2 rounded-[8px] bg-[#007AFF]/[0.06] dark:bg-[#409CFF]/[0.1] border border-[#007AFF]/20 dark:border-[#409CFF]/25 flex items-center justify-between gap-2 text-[11.5px]">
                        <div className="min-w-0 text-neutral-700 dark:text-neutral-200 truncate">
                          <span>管理页账号：</span>
                          <code className="font-mono font-semibold">{gatewayAdminCreds.username}</code>
                          <span className="mx-1.5 text-neutral-400">|</span>
                          <span>密码已就绪</span>
                        </div>
                        <button
                          type="button"
                          onClick={() => void handleCopyAdminPassword()}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded-md text-[11px] font-medium text-[#007AFF] dark:text-[#409CFF] bg-white/80 dark:bg-white/[0.08] hover:bg-white dark:hover:bg-white/[0.14] border border-[#007AFF]/20 transition-colors cursor-pointer shrink-0"
                        >
                          <Copy className="w-3 h-3" />
                          <span>{copiedAdminPassword ? '已复制密码' : '复制密码'}</span>
                        </button>
                      </div>
                    )}
                  </div>
                ) : (
                  <>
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
                            setCloudError(null);
                          }}
                          placeholder={selectedPreset.endpointPlaceholder || 'https://dav.example.com/dav'}
                          className={`${inputClass} font-mono`}
                        />
                      </div>
                    )}

                    <div className="grid grid-cols-2 gap-2.5">
                      <div>
                        <label
                          htmlFor="cloud-basic-username"
                          className="block text-[11.5px] font-medium text-neutral-600 dark:text-neutral-300 mb-1"
                        >
                          账号（可选）
                        </label>
                        <input
                          id="cloud-basic-username"
                          type="text"
                          value={cloudUsername}
                          onChange={(e) => {
                            setCloudUsername(e.target.value);
                            setCloudError(null);
                          }}
                          placeholder="留空则使用网页登录"
                          className={inputClass}
                        />
                      </div>
                      <div>
                        <label
                          htmlFor="cloud-basic-password"
                          className="block text-[11.5px] font-medium text-neutral-600 dark:text-neutral-300 mb-1"
                        >
                          密码 / 应用密码（可选）
                        </label>
                        <input
                          id="cloud-basic-password"
                          type="password"
                          value={cloudPassword}
                          onChange={(e) => {
                            setCloudPassword(e.target.value);
                            setCloudError(null);
                          }}
                          placeholder="Basic 认证密码"
                          className={inputClass}
                        />
                      </div>
                    </div>

                    <button
                      type="button"
                      onClick={() =>
                        void (cloudUsername.trim().length > 0 || cloudPassword.length > 0
                          ? executeCloudMount()
                          : handleCloudWebLogin(true))
                      }
                      disabled={isBusy || needsEndpointInput}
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
                            : cloudUsername.trim().length > 0 || cloudPassword.length > 0
                              ? `连接并挂载 ${selectedPreset.name}`
                              : capturedCredentialKey
                                ? `重新登录 ${selectedPreset.name}`
                                : `登录并连接 ${selectedPreset.name}`}
                      </span>
                    </button>
                  </>
                )}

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
            disabled={isBusy}
            className="px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-300 bg-black/[0.05] dark:bg-white/[0.08] hover:bg-black/[0.09] dark:hover:bg-white/[0.13] transition-colors cursor-pointer disabled:opacity-50"
          >
            取消
          </button>
          <button
            type="submit"
            form={tab === 'cloud' ? 'mount-cloud-form' : 'mount-nfs-form'}
            disabled={
              isBusy ||
              (tab === 'nfs' && isExperimentalV4) ||
              (tab === 'cloud' && (!onMountCloud || needsEndpointInput))
            }
            className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
          >
            {isBusy && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
            <span>
              {tab === 'cloud'
                ? gatewayBusy
                  ? '正在启动内置服务...'
                  : webLoggingIn
                    ? '正在登录...'
                    : mounting
                      ? '正在连接云盘...'
                      : usesBuiltInGateway
                        ? gatewayStatus?.running
                          ? '连接并挂载'
                          : '启动并连接'
                        : capturedCredentialKey ||
                            cloudUsername.trim().length > 0 ||
                            cloudPassword.length > 0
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
