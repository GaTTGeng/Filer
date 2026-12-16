import React, { useState, useEffect, useRef } from 'react';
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
} from 'lucide-react';
import {
  CloudGatewayProgressEvent,
  CloudMountRequest,
  NfsExportInfo,
  NfsMountConfig,
  SavedNfsMount,
  WebDavPreset,
} from '../types';
import { DriveLetterSelect } from './DriveControls';
import { Checkbox } from './Checkbox';
import { createCloudPresets } from '../data/cloudPresets';
import { filerApi } from '../services/filerApi';
import { ModalOverlay } from './ModalOverlay';
import { HelpTip } from './HelpTip';
import { Select } from './Select';

const FALLBACK_PRESETS = createCloudPresets();

interface MountModalProps {
  open: boolean;
  defaultTab?: 'nfs' | 'cloud';
  editingNfs?: SavedNfsMount;
  editingMounted?: boolean;
  onClose: () => void;
  onMountNfs: (displayName: string, config: NfsMountConfig, driveLetter?: string) => Promise<void> | void;
  onMountCloud?: (request: CloudMountRequest) => Promise<void> | void;
  onSignInCloud?: (presetId: string) => Promise<boolean>;
}

// A fresh form per opening also isolates late discovery results from the next draft.
export const MountModal: React.FC<MountModalProps> = (props) =>
  props.open ? <MountForm key={props.editingNfs?.volumeId ?? props.defaultTab} {...props} /> : null;

const MountForm: React.FC<MountModalProps> = ({
  defaultTab = 'cloud',
  editingNfs,
  editingMounted,
  onClose,
  onMountNfs,
  onMountCloud,
  onSignInCloud,
}) => {
  const [tab, setTab] = useState<'cloud' | 'nfs'>(editingNfs ? 'nfs' : defaultTab);

  // Cloud form state (all advanced parameters automatically use optimal defaults)
  const [presets, setPresets] = useState<WebDavPreset[]>(FALLBACK_PRESETS);
  const [selectedPresetId, setSelectedPresetId] = useState<string>('baidu');
  const [cloudEndpoint, setCloudEndpoint] = useState('');
  const [cloudUsername, setCloudUsername] = useState('');
  const [cloudPassword, setCloudPassword] = useState('');

  const [gatewayProgress, setGatewayProgress] = useState<CloudGatewayProgressEvent | null>(null);
  const [webLoginSupported, setWebLoginSupported] = useState(true);
  const [webLoggingIn, setWebLoggingIn] = useState(false);
  const [webSession, setWebSession] = useState<{
    presetId: string; endpoint: string; credentialKey: string; accountHint?: string;
  } | null>(null);
  const [cloudStatusMessage, setCloudStatusMessage] = useState<string | null>(null);
  const [cloudError, setCloudError] = useState<string | null>(null);

  const initial = editingNfs?.config;
  const [host, setHost] = useState(initial?.host ?? '');
  const [directPort, setDirectPort] = useState(String(initial?.port ?? 2049));
  const [portmapPort, setPortmapPort] = useState(String(initial?.portmapPort ?? 111));
  const [exportPath, setExportPath] = useState(initial?.exportPath ?? '');
  const [displayName, setDisplayName] = useState(editingNfs?.displayName ?? '');
  const [protocol, setProtocol] = useState<NfsMountConfig['protocol']>(initial?.protocol ?? 'NFSv3 (TCP)');
  const [uid, setUid] = useState(String(initial?.uid ?? 1000));
  const [gid, setGid] = useState(String(initial?.gid ?? 1000));
  const [privilegedSourcePort, setPrivilegedSourcePort] = useState(initial?.privilegedSourcePort ?? false);
  const [directoryCache, setDirectoryCache] = useState(initial?.directoryCache ?? true);
  const [readOnly, setReadOnly] = useState(initial?.readOnly ?? false);
  const [driveLetter, setDriveLetter] = useState('');
  const [allowWrite, setAllowWrite] = useState(false);
  const offerDrive = !editingNfs && filerApi.isDesktopHost && !filerApi.isDemoMode && protocol === 'NFSv3 (TCP)';
  const writableDrive = offerDrive && !readOnly && allowWrite;
  const canMap = offerDrive && (readOnly || writableDrive);
  useEffect(() => {
    if (!offerDrive || readOnly) setAllowWrite(false);
    setDriveLetter('');
  }, [offerDrive, readOnly, allowWrite]);

  const discoveryId = useRef(0);
  const [discovering, setDiscovering] = useState(false);
  const [discoveredExports, setDiscoveredExports] = useState<NfsExportInfo[]>([]);
  const [browsedPath, setBrowsedPath] = useState<string | null>(null);
  const pathFromDiscovery = useRef(false);
  const [discoverNotice, setDiscoverNotice] = useState<string | null>(null);
  const [discoverError, setDiscoverError] = useState<string | null>(null);
  const [mounting, setMounting] = useState(false);
  const [mountError, setMountError] = useState<string | null>(null);

  const isExperimentalV4 = protocol === 'NFSv4.1 (实验)';
  // Only NFSv4.1 accepts a direct TCP override; NFSv3 resolves its service via Portmap.
  const port = isExperimentalV4 ? directPort : '2049';
  const selectedPreset =
    presets.find((p) => p.id === selectedPresetId) ?? presets[0] ?? FALLBACK_PRESETS[0];
  const usesBuiltInGateway = Boolean(selectedPreset.usesBuiltInGateway);
  const canWebLogin = webLoginSupported && selectedPreset.supportsWebLogin !== false;
  const endpoint = cloudEndpoint.trim() || selectedPreset.defaultEndpoint;
  const session = canWebLogin && webSession?.presetId === selectedPreset.id && webSession.endpoint === endpoint
    ? webSession : null;
  const capturedCredentialKey = session?.credentialKey;
  const hasManualCreds = cloudUsername.trim().length > 0 || cloudPassword.length > 0;
  const needsEndpointInput =
    !usesBuiltInGateway &&
    Boolean(selectedPreset.requiresEndpointConfiguration) &&
    !cloudEndpoint.trim();

  const resetCloudSession = () => {
    setWebSession(null);
    setCloudStatusMessage(null);
    setCloudError(null);
  };

  const applyPreset = (preset: WebDavPreset) => {
    setSelectedPresetId(preset.id);
    setCloudEndpoint(preset.defaultEndpoint);
    setCloudUsername('');
    setCloudPassword('');
    resetCloudSession();
  };

  useEffect(() => {
    if (editingNfs) return;
    let cancelled = false;
    void filerApi.cloud
      .getPresets()
      .then((res) => {
        if (cancelled) return;
        setWebLoginSupported(res.webLoginSupported !== false);
        if (res.presets && res.presets.length > 0) {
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

    const unsubProgress = filerApi.events.onCloudGatewayProgress((progress) => {
      if (!cancelled) {
        setGatewayProgress(progress);
      }
    });

    return () => {
      cancelled = true;
      unsubProgress();
    };
  }, [editingNfs]);

  useEffect(() => {
    const handleKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !mounting && !webLoggingIn) {
        e.preventDefault();
        onClose();
      }
    };
    window.addEventListener('keydown', handleKeyDown);
    return () => window.removeEventListener('keydown', handleKeyDown);
  }, [mounting, webLoggingIn, onClose]);

  useEffect(() => {
    discoveryId.current++;
    setDiscovering(false);
    setDiscoveredExports([]);
    setBrowsedPath(null);
    if (pathFromDiscovery.current) {
      setExportPath('');
      pathFromDiscovery.current = false;
    }
    setDiscoverNotice(null);
    setDiscoverError(null);
  }, [host, port, portmapPort, protocol, uid, gid, privilegedSourcePort]);

  const changeProtocol = (next: NfsMountConfig['protocol']) => {
    setProtocol(next);
    if (next === 'NFSv4.1 (实验)') setReadOnly(true);
    setMountError(null);
    setDiscoverError(null);
  };

  const validNumber = (value: string, min: number, max: number) =>
    value.trim() !== '' && Number.isInteger(Number(value)) && Number(value) >= min && Number(value) <= max;
  const validEndpoint = isExperimentalV4
    ? validNumber(port, 1, 65535)
    : validNumber(portmapPort, 1, 65535);
  const canDiscover = Boolean(host.trim()) && validEndpoint &&
    validNumber(uid, 0, 2147483647) && validNumber(gid, 0, 2147483647);
  const canSubmitNfs = canDiscover && Boolean(exportPath.trim()) && !discovering;
  const browseTarget = '/' + exportPath.trim().split('/').filter(Boolean).join('/');

  const buildCloudMountRequest = (override?: {
    credentialKey?: string;
    accountHint?: string | null;
  }): CloudMountRequest => {
    if (override) {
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

    const trimmedUser = cloudUsername.trim();

    return {
      displayName: selectedPreset.defaultDisplayName,
      config: {
        provider: 'WebDAV',
        endpoint,
        bucketOrRoot: selectedPreset.defaultRoot || '/',
        account: trimmedUser || session?.accountHint?.trim() || '',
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

  const handleManagedSignIn = async () => {
    if (!onSignInCloud || selectedPreset.unavailableReason) return;
    setWebLoggingIn(true);
    setCloudError(null);
    setCloudStatusMessage(null);
    setGatewayProgress(null);
    try {
      if (await onSignInCloud(selectedPreset.id)) {
        onClose();
      } else {
        setCloudStatusMessage('已取消登录');
      }
    } catch (err: unknown) {
      setCloudError(err instanceof Error ? err.message : '连接云盘失败');
    } finally {
      setWebLoggingIn(false);
      setGatewayProgress(null);
    }
  };

  const handleCloudWebLogin = async (autoConnectAfterLogin: boolean) => {
    if (webLoggingIn || mounting || !canWebLogin) return;
    setWebLoggingIn(true);
    resetCloudSession();

    try {
      const res = await filerApi.cloud.startWebLogin({
        presetId: selectedPreset.id,
        loginUrl: selectedPreset.defaultLoginUrl,
        targetEndpoint: endpoint,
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
      setWebSession({ presetId: selectedPreset.id, endpoint, credentialKey: res.credentialKey, accountHint: res.accountHint });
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
    if (mounting || webLoggingIn) return;

    if (usesBuiltInGateway) {
      await handleManagedSignIn();
      return;
    }

    if (!hasManualCreds && !capturedCredentialKey && canWebLogin) {
      await handleCloudWebLogin(true);
      return;
    }

    await executeCloudMount();
  };

  const selectDiscoveredPath = (path: string) => {
    pathFromDiscovery.current = true;
    setExportPath(path);
    setMountError(null);
  };

  const handleDiscoverExports = async (directory = '/') => {
    const trimmedHost = host.trim();
    if (!canDiscover || discovering || mounting) return;
    const requestId = ++discoveryId.current;

    setDiscovering(true);
    setDiscoverError(null);
    setDiscoverNotice(null);

    if (!filerApi.isDesktopHost && !filerApi.isDemoMode) {
      setDiscovering(false);
      setDiscoveredExports([]);
      setDiscoverError('当前未连接到 Filer 桌面后端服务，无法探测 NFS 目录。');
      return;
    }

    try {
      const result = await filerApi.nfs.discoverExports({
        host: trimmedHost,
        ...(isExperimentalV4 && directory !== '/' ? { pseudoPath: directory } : {}),
        port: Number(port),
        portmapPort: isExperimentalV4 ? undefined : Number(portmapPort),
        protocol,
        uid: Number(uid),
        gid: Number(gid),
        privilegedSourcePort: !isExperimentalV4 && privilegedSourcePort,
      });

      if (requestId !== discoveryId.current) return;
      setBrowsedPath(isExperimentalV4 ? directory : null);
      setDiscoveredExports(result.exports);
      if (result.exports.length === 0) {
        setDiscoverNotice(isExperimentalV4
          ? '没有可见的子目录。可选择当前目录或填写服务端提供的完整路径。'
          : `已连接到 ${result.host}，但服务端未返回任何可见的 NFS 导出目录。`);
      } else if (!exportPath.trim()) {
        selectDiscoveredPath(result.exports[0].path);
      }
    } catch (err: unknown) {
      if (requestId !== discoveryId.current) return;
      setDiscoveredExports([]);
      setBrowsedPath(null);
      const message = err instanceof Error ? err.message : isExperimentalV4 ? '伪根目录读取失败' : 'Portmap 导出目录探测失败';
      setDiscoverError(message);
    } finally {
      if (requestId === discoveryId.current) setDiscovering(false);
    }
  };

  const handleSubmitNfs = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!canSubmitNfs || mounting) return;

    setMounting(true);
    setMountError(null);
    try {
      await onMountNfs(displayName.trim() || `${host.trim()}:${exportPath.trim()}`, {
        ...initial,
        host: host.trim(),
        port: Number(port),
        portmapPort: isExperimentalV4 ? undefined : Number(portmapPort),
        exportPath: exportPath.trim(),
        protocol,
        uid: Number(uid),
        gid: Number(gid),
        privilegedSourcePort: !isExperimentalV4 && privilegedSourcePort,
        directoryCache: !isExperimentalV4 && !writableDrive && directoryCache,
        readOnly,
        authMode: initial?.authMode ?? 'AUTH_SYS',
      }, canMap && driveLetter ? driveLetter : undefined);
      onClose();
    } catch (err: unknown) {
      const message = err instanceof Error ? err.message : editingNfs ? '保存 NFS 配置失败' : '挂载 NFS 卷失败';
      setMountError(message);
    } finally {
      setMounting(false);
    }
  };

  const inputClass =
    'w-full px-3 py-1.5 text-[13px] rounded-[7px] bg-white dark:bg-[#141518] glass-surface-control text-neutral-900 dark:text-neutral-100 border border-neutral-200 dark:border-white/[0.12] focus:border-[#007AFF] focus:outline-none transition-colors';

  const isBusy = mounting || webLoggingIn;

  return (
    <ModalOverlay
      onBackdropClick={() => {
        if (!isBusy) onClose();
      }}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        className="w-full max-w-[560px] max-h-[90vh] rounded-[14px] bg-[#F8F9FA] dark:bg-[#1E1F23] glass-modal-card border border-black/10 dark:border-white/[0.12] shadow-2xl flex flex-col overflow-hidden"
      >
        {/* Header */}
        <div className="px-5 py-3.5 border-b border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-between">
          <div className="flex items-center gap-2">
            {tab === 'cloud' ? (
              <Cloud className="w-4 h-4 text-[#007AFF] dark:text-[#409CFF]" />
            ) : (
              <Server className="w-4 h-4 text-[#007AFF] dark:text-[#409CFF]" />
            )}
            <h2 className="text-[14.5px] font-semibold text-neutral-900 dark:text-white">
              {editingNfs ? '编辑 NFS 配置' : tab === 'cloud' ? '连接云盘存储' : '挂载 NFS 共享盘'}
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
        <div className="px-5 pt-3.5 pb-1" hidden={Boolean(editingNfs)}>
          <div className="grid grid-cols-2 p-1 rounded-[9px] bg-black/[0.05] dark:bg-white/[0.06] glass-segmented-track border border-transparent">
            <button
              type="button"
              disabled={isBusy}
              onClick={() => setTab('cloud')}
              className={`flex items-center justify-center gap-1.5 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-all cursor-pointer ${
                tab === 'cloud'
                  ? 'bg-white dark:bg-[#2A2C32] glass-active-pill text-neutral-900 dark:text-white shadow-xs'
                  : 'text-neutral-500 dark:text-neutral-400 hover:text-neutral-800 dark:hover:text-neutral-200'
              }`}
            >
              <Cloud className="w-3.5 h-3.5" />
              <span>云盘存储</span>
            </button>
            <button
              type="button"
              disabled={isBusy}
              onClick={() => setTab('nfs')}
              className={`flex items-center justify-center gap-1.5 py-1.5 rounded-[7px] text-[12.5px] font-medium transition-all cursor-pointer ${
                tab === 'nfs'
                  ? 'bg-white dark:bg-[#2A2C32] glass-active-pill text-neutral-900 dark:text-white shadow-xs'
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
                        disabled={isBusy}
                        onClick={() => applyPreset(preset)}
                        className={`flex flex-col items-start gap-0.5 px-3 py-2.5 rounded-[9px] text-left border transition-all cursor-pointer ${
                          active
                            ? 'bg-[#007AFF]/10 glass-active-card border-[#007AFF] text-[#007AFF] dark:text-[#409CFF]'
                            : 'bg-white dark:bg-[#141518] glass-surface-control border-neutral-200 dark:border-white/[0.1] text-neutral-800 dark:text-neutral-200 hover:bg-neutral-50 dark:hover:bg-white/[0.05]'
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
              <div className="p-4 rounded-[10px] bg-white dark:bg-[#141518] glass-surface-control border border-neutral-200/90 dark:border-white/[0.1] space-y-3">
                <div className="flex items-center justify-between gap-3">
                  <div className="min-w-0">
                    <div className="flex items-center gap-1.5 text-[13.5px] font-semibold text-neutral-900 dark:text-white">
                      <span>{selectedPreset.name}</span>
                      {selectedPreset.description && (
                        <HelpTip text={selectedPreset.description} />
                      )}
                    </div>
                    {selectedPreset.unavailableReason && (
                      <p role="status" className="text-[12px] text-amber-700 dark:text-amber-400 mt-1">
                        {selectedPreset.unavailableReason}
                      </p>
                    )}
                  </div>
                  {capturedCredentialKey && (
                    <span className="inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-[11px] font-medium bg-emerald-500/12 text-emerald-700 dark:text-emerald-300 shrink-0">
                      <CheckCircle2 className="w-3.5 h-3.5" />
                      已登录
                    </span>
                  )}
                </div>

                {usesBuiltInGateway ? (
                  <button
                    type="submit"
                    disabled={isBusy || !onSignInCloud || Boolean(selectedPreset.unavailableReason)}
                    className="w-full inline-flex items-center justify-center gap-2 py-2.5 px-4 rounded-[8px] text-[13px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                  >
                    {webLoggingIn ? <Loader2 className="w-4 h-4 animate-spin" /> : <LogIn className="w-4 h-4" />}
                    {webLoggingIn
                      ? gatewayProgress?.stage === 'downloading' && gatewayProgress.percent != null
                        ? `正在准备连接 · ${Math.round(gatewayProgress.percent)}%`
                        : `正在连接 ${selectedPreset.name}…`
                      : `登录并连接 ${selectedPreset.name}`}
                  </button>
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
                          disabled={isBusy}
                          onChange={(e) => {
                            setCloudEndpoint(e.target.value);
                            resetCloudSession();
                          }}
                          placeholder={selectedPreset.endpointPlaceholder || 'https://...'}
                          className={`${inputClass} font-mono`}
                        />
                      </div>
                    )}

                    {!canWebLogin && (
                      <p role="status" className="text-[12px] text-neutral-500 dark:text-neutral-400">
                        当前环境不支持网页登录，可使用账号和应用密码连接。
                      </p>
                    )}
                    <div className="grid grid-cols-2 gap-2.5">
                      <div>
                        <label
                          htmlFor="cloud-basic-username"
                          className="flex items-center gap-1 text-[11.5px] font-medium text-neutral-600 dark:text-neutral-300 mb-1"
                        >
                          <span>账号（可选）</span>
                          {canWebLogin && <HelpTip text="账号和密码均留空时使用网页登录" />}
                        </label>
                        <input
                          id="cloud-basic-username"
                          type="text"
                          value={cloudUsername}
                          disabled={isBusy}
                          onChange={(e) => {
                            setCloudUsername(e.target.value);
                            resetCloudSession();
                          }}
                          placeholder="选填"
                          className={inputClass}
                        />
                      </div>
                      <div>
                        <label
                          htmlFor="cloud-basic-password"
                          className="flex items-center gap-1 text-[11.5px] font-medium text-neutral-600 dark:text-neutral-300 mb-1"
                        >
                          <span>密码 / 应用密码（可选）</span>
                          <HelpTip text="WebDAV Basic 认证密码或应用专用密码" />
                        </label>
                        <input
                          id="cloud-basic-password"
                          type="password"
                          value={cloudPassword}
                          disabled={isBusy}
                          onChange={(e) => {
                            setCloudPassword(e.target.value);
                            resetCloudSession();
                          }}
                          placeholder="选填"
                          className={inputClass}
                        />
                      </div>
                    </div>

                    <button
                      type="button"
                      onClick={() =>
                        void (hasManualCreds || !canWebLogin
                          ? executeCloudMount()
                          : handleCloudWebLogin(true))
                      }
                      disabled={isBusy || !onMountCloud || needsEndpointInput}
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
                            : hasManualCreds || !canWebLogin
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
            <form id="mount-nfs-form" onSubmit={handleSubmitNfs} className="space-y-3.5 pt-3">
              {editingMounted && (
                <p className="text-[12px] leading-relaxed text-amber-700 dark:text-amber-300">
                  保存不会中断当前连接。请在传输完成后卸载并重新挂载，使新配置生效。
                </p>
              )}
              <div className="grid grid-cols-4 gap-3">
                <div className={isExperimentalV4 ? 'col-span-3' : 'col-span-2'}>
                  <label htmlFor="nfs-host" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    NFS 服务端主机 / IP
                  </label>
                  <input
                    type="text"
                    required
                    id="nfs-host"
                    value={host}
                    onChange={(e) => setHost(e.target.value)}
                    placeholder="主机名或 IP"
                    className={`${inputClass} font-mono`}
                  />
                </div>
                <div>
                  <label htmlFor="nfs-port" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    TCP 端口
                  </label>
                  <input
                    type="number"
                    required
                    min={1}
                    max={65535}
                    id="nfs-port"
                    value={port}
                    readOnly={!isExperimentalV4}
                    title={isExperimentalV4 ? undefined : 'NFSv3 通过 Portmap 自动发现服务端口'}
                    onChange={(e) => setDirectPort(e.target.value)}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
                {!isExperimentalV4 && (
                  <div>
                    <label htmlFor="nfs-portmap" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                      Portmap 端口
                    </label>
                    <input
                      id="nfs-portmap"
                      type="number"
                      required
                      min={1}
                      max={65535}
                      value={portmapPort}
                      onChange={(e) => setPortmapPort(e.target.value)}
                      className={inputClass}
                    />
                  </div>
                )}
              </div>
              {/* Export path + Discover button */}
              <div>
                <div className="flex items-center justify-between mb-1">
                  <label htmlFor="nfs-exportPath" className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                    导出路径 (Export Path)
                  </label>
                  {isExperimentalV4 && browseTarget !== '/' && (
                    <button
                      type="button"
                      disabled={discovering || !canDiscover || mounting}
                      onClick={() => void handleDiscoverExports(browseTarget)}
                      className="ml-auto mr-3 text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline disabled:opacity-50"
                    >
                      浏览此路径
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => void handleDiscoverExports()}
                    disabled={discovering || !canDiscover || mounting}
                    className="flex items-center gap-1 text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
                  >
                    {discovering ? (
                      <Loader2 className="w-3 h-3 animate-spin" />
                    ) : (
                      <Search className="w-3 h-3" />
                    )}
                    <span>
                      {isExperimentalV4
                        ? discovering ? '正在读取目录...' : '浏览伪根目录'
                        : discovering ? '正在通过 Portmap 探测...' : '探测导出目录'}
                    </span>
                  </button>
                </div>
                <input
                  type="text"
                  required
                  id="nfs-exportPath"
                  value={exportPath}
                  onChange={(e) => {
                    // A pending lookup must never replace a manually entered path.
                    discoveryId.current++;
                    setDiscovering(false);
                    pathFromDiscovery.current = false;
                    setExportPath(e.target.value);
                    setDiscoverError(null);
                    setMountError(null);
                  }}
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

                {(browsedPath || discoveredExports.length > 0) && (
                  <div className="mt-2 p-2 rounded-lg bg-white dark:bg-[#141518] glass-surface-control border border-neutral-200 dark:border-white/[0.1] space-y-1.5">
                    <div className="flex items-center gap-2 text-[11px] text-neutral-500 dark:text-neutral-400 px-1">
                      {browsedPath ? (
                        <>
                          <span className="flex-1 break-all">当前浏览：{browsedPath}</span>
                          {browsedPath !== '/' && (
                            <button type="button" disabled={discovering || mounting}
                              className="text-[#007AFF] dark:text-[#409CFF] hover:underline disabled:opacity-50"
                              onClick={() => void handleDiscoverExports(browsedPath.slice(0, browsedPath.lastIndexOf('/')) || '/')}>
                              上一级
                            </button>
                          )}
                          <button type="button" disabled={discovering || mounting}
                            className="text-[#007AFF] dark:text-[#409CFF] hover:underline disabled:opacity-50"
                            onClick={() => selectDiscoveredPath(browsedPath)}>
                            选择当前目录
                          </button>
                        </>
                      ) : `通过 Portmap 发现 ${discoveredExports.length} 个可用导出（单击选择）：`}
                    </div>
                    <div className="flex max-h-36 flex-wrap gap-1.5 overflow-y-auto">
                      {discoveredExports.map((ep) => (
                        <button
                          key={ep.path}
                          type="button"
                          title={
                            ep.groups.length > 0
                              ? `允许客户端：${ep.groups.join(', ')}`
                              : '无客户端访问组限制信息'
                          }
                          disabled={discovering || mounting}
                          onClick={() => selectDiscoveredPath(ep.path)}
                          className={`flex items-center gap-1 px-2.5 py-1 rounded-[6px] text-[12px] font-mono transition-colors cursor-pointer ${
                            exportPath === ep.path
                              ? 'bg-[#007AFF] text-white'
                              : 'bg-neutral-100 dark:bg-white/[0.07] text-neutral-700 dark:text-neutral-200 hover:bg-neutral-200 dark:hover:bg-white/[0.12]'
                          }`}
                        >
                          <FolderCheck className="w-3 h-3 shrink-0" />
                          <span className="break-all">{ep.path}</span>
                        </button>
                      ))}
                    </div>
                  </div>
                )}
              </div>

              <div>
                <div className="flex items-center gap-1 mb-1">
                  <label htmlFor="nfs-displayName" className="text-[12px] font-medium text-neutral-600 dark:text-neutral-300">
                    显示名称
                  </label>
                  <HelpTip text="留空时默认使用主机名和导出路径" />
                </div>
                <input
                  type="text"
                  id="nfs-displayName"
                  value={displayName}
                  placeholder="选填"
                  onChange={(e) => setDisplayName(e.target.value)}
                  className={inputClass}
                />
              </div>

              {/* Protocol + AUTH_SYS */}
              <div className="grid grid-cols-3 gap-3">
                <div>
                  <label htmlFor="nfs-protocol" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    协议版本
                  </label>
                  <Select
                    id="nfs-protocol"
                    fullWidth
                    value={protocol}
                    options={[
                      { value: 'NFSv3 (TCP)', label: 'NFSv3 (TCP) · 推荐' },
                      { value: 'NFSv4.1 (实验)', label: 'NFSv4.1 (实验)' },
                    ]}
                    disabled={mounting}
                    onChange={changeProtocol}
                  />
                </div>
                <div>
                  <label htmlFor="nfs-uid" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    AUTH_SYS UID
                  </label>
                  <input
                    type="number"
                    min={0}
                    required
                    max={2147483647}
                    id="nfs-uid"
                    value={uid}
                    onChange={(e) => setUid(e.target.value)}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
                <div>
                  <label htmlFor="nfs-gid" className="block text-[12px] font-medium text-neutral-600 dark:text-neutral-300 mb-1">
                    AUTH_SYS GID
                  </label>
                  <input
                    type="number"
                    min={0}
                    required
                    max={2147483647}
                    id="nfs-gid"
                    value={gid}
                    onChange={(e) => setGid(e.target.value)}
                    className={`${inputClass} font-mono-tabular`}
                  />
                </div>
              </div>

              {isExperimentalV4 && (
                <div className="px-3 py-2 rounded-lg bg-amber-50 dark:bg-amber-500/10 border border-amber-200 dark:border-amber-500/30 flex items-center justify-between gap-2 text-[12px] text-amber-800 dark:text-amber-200">
                  <div className="flex items-center gap-1.5 min-w-0">
                    <AlertTriangle className="w-3.5 h-3.5 shrink-0 text-amber-600 dark:text-amber-400" />
                    <span className="truncate">NFSv4.1 实验模式</span>
                    <HelpTip text="通过 TCP 直连（默认 2049），请填写相对伪根的路径。仅支持 AUTH_SYS 非特权源端口，建议先以只读方式试用。" />
                  </div>
                  <button
                    type="button"
                    disabled={mounting}
                    onClick={() => changeProtocol('NFSv3 (TCP)')}
                    className="text-[11.5px] font-medium text-[#007AFF] dark:text-[#409CFF] hover:underline cursor-pointer shrink-0"
                  >
                    切换回 NFSv3
                  </button>
                </div>
              )}

              {mountError && (
                <div className="px-3 py-2 rounded-lg bg-red-50 dark:bg-red-500/10 border border-red-200/90 dark:border-red-500/25 text-[12px] text-red-700 dark:text-red-300 leading-relaxed">
                  {mountError}
                </div>
              )}

              {/* Mount Options */}
              <div className="pt-1 flex flex-wrap gap-x-5 gap-y-2 text-[12.5px] text-neutral-700 dark:text-neutral-300">
                <span className="inline-flex items-center gap-1">
                  <label className="inline-flex items-center gap-2 cursor-pointer select-none">
                    <Checkbox
                      disabled={isExperimentalV4 || writableDrive}
                      checked={!isExperimentalV4 && !writableDrive && directoryCache}
                      onChange={(e) => setDirectoryCache(e.target.checked)}
                    />
                    <span>启用目录缓存 (READDIRPLUS)</span>
                  </label>
                  <HelpTip text="缓存目录列表以提升远程浏览速度" />
                </span>
                <span className="inline-flex items-center gap-1">
                  <label className="inline-flex items-center gap-2 cursor-pointer select-none">
                    <Checkbox
                      disabled={isExperimentalV4}
                      checked={!isExperimentalV4 && privilegedSourcePort}
                      onChange={(e) => setPrivilegedSourcePort(e.target.checked)}
                    />
                    <span>使用特权源端口</span>
                  </label>
                  <HelpTip text="部分服务端要求来自 1024 以下的特权端口连接" />
                </span>
                <label className="inline-flex items-center gap-2 cursor-pointer select-none">
                  <Checkbox
                    checked={readOnly}
                    onChange={(e) => setReadOnly(e.target.checked)}
                  />
                  <span>只读挂载</span>
                </label>
              </div>
              {offerDrive && !readOnly && (
                <span className="inline-flex items-center gap-1.5 text-xs text-neutral-600 dark:text-neutral-300">
                  <label className="inline-flex items-center gap-2 cursor-pointer select-none">
                    <Checkbox
                      checked={allowWrite}
                      disabled={mounting}
                      onChange={(e) => setAllowWrite(e.target.checked)}
                    />
                    <span>允许读写盘符（实验性）</span>
                  </label>
                  <HelpTip text="开启后将关闭目录缓存；映射期间其他应用可修改或永久删除共享文件。" />
                </span>
              )}
              {canMap && (
                <div className="flex items-center gap-2 text-xs text-neutral-600 dark:text-neutral-300">
                  <DriveLetterSelect label="Windows 盘符" value={driveLetter} onChange={setDriveLetter} disabled={mounting} />
                  <HelpTip
                    text={`需安装 Dokany 2.x。${readOnly ? '当前会话的其他应用可读取该卷。' : '请仅使用独立测试共享。'}退出后不保留盘符。`}
                  />
                </div>
              )}
            </form>
          )}
        </div>

        {/* Footer */}
        <div className="px-5 py-3 border-t border-neutral-200/90 dark:border-white/[0.08] glass:border-slate-900/[0.09] flex items-center justify-end gap-2.5 bg-white/70 dark:bg-[#191A1E] glass:bg-slate-900/[0.03]">
          <button
            type="button"
            onClick={onClose}
            disabled={isBusy}
            className="px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-neutral-700 dark:text-neutral-300 bg-black/[0.05] dark:bg-white/[0.08] hover:bg-black/[0.09] dark:hover:bg-white/[0.13] transition-colors cursor-pointer disabled:opacity-50"
          >
            取消
          </button>
          {(tab !== 'cloud' || !usesBuiltInGateway) && (
            <button
              type="submit"
              form={tab === 'cloud' ? 'mount-cloud-form' : 'mount-nfs-form'}
              disabled={
                isBusy ||
                (tab === 'nfs' && !canSubmitNfs) ||
                (tab === 'cloud' && (!onMountCloud || needsEndpointInput))
              }
              className="inline-flex items-center gap-1.5 px-4 py-1.5 rounded-[7px] text-[12.5px] font-medium text-white bg-[#007AFF] hover:bg-[#0066D6] transition-colors cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed"
            >
              {isBusy && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
              <span>
                {tab === 'cloud'
                  ? webLoggingIn
                    ? '正在登录...'
                    : mounting
                      ? '正在连接云盘...'
                      : capturedCredentialKey || hasManualCreds || !canWebLogin
                        ? '连接并挂载'
                        : '登录并连接'
                  : editingNfs
                    ? mounting ? '正在保存...' : '保存配置'
                    : mounting ? '正在挂载 NFS...' : '挂载 NFS'}
              </span>
            </button>
          )}
        </div>
      </div>
    </ModalOverlay>
  );
};
