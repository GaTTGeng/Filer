using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// Manages active <see cref="INfsClientSession"/> / <see cref="NfsStorageProvider"/> instances,
/// Portmap export discovery, mount/unmount lifecycle, one-click reconnect without losing config,
/// connection health probing, and FSSTAT capacity queries.
/// </summary>
public sealed partial class NfsVolumeManager : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan MountLifecycleTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan InitialStatTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan DefaultHealthCheckInterval = TimeSpan.FromSeconds(20);

    private readonly StorageRegistry _registry;
    private readonly INfsClientFactory _clientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<NfsVolumeManager> _logger;
    private readonly ConcurrentDictionary<string, NfsStorageProvider> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _poolGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task? _healthMonitorTask;
    private int _disposed;

    public event EventHandler<NfsConnectionStateChangedEventDto>? ConnectionStateChanged;

    public NfsVolumeManager(
        StorageRegistry registry,
        INfsClientFactory? clientFactory = null,
        ILoggerFactory? loggerFactory = null,
        TimeSpan? healthCheckInterval = null,
        INfsDriveHost? driveHost = null)
    {
        _driveHost = driveHost;
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<NfsVolumeManager>();
        _clientFactory = clientFactory ?? new NfsSharpClientFactory(loggerFactory: loggerFactory);

        if (healthCheckInterval is { } interval && interval > TimeSpan.Zero)
        {
            _healthMonitorTask = Task.Run(() => RunHealthMonitorLoopAsync(interval, _disposeCts.Token));
        }
    }

    public int ActiveSessionCount => _sessions.Count;

    public IReadOnlyList<NfsStorageProvider> GetMountedProviders() =>
        _sessions.Values
            .OrderBy(p => p.VolumeId, StringComparer.Ordinal)
            .ToArray();

    public bool TryGetProvider(string volumeId, out NfsStorageProvider? provider)
    {
        provider = null;
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        return _sessions.TryGetValue(volumeId.Trim(), out provider);
    }

    /// <summary>
    /// Lists NFSv3 exports via mountd or one level of the NFSv4.1 pseudo-filesystem.
    /// The temporary client session is always disposed when discovery completes or fails.
    /// </summary>
    public async Task<NfsDiscoverExportsResult> DiscoverExportsAsync(
        NfsDiscoverExportsRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var directory = StoragePath.Root;
        if (request.PseudoPath is { } path)
        {
            if (NfsConfigValidator.ValidateProtocol(request.Protocol) != NfsConfigValidator.Protocol41)
                throw new StorageException(StorageErrorCode.UnsupportedOperation, "仅 NFSv4.1 支持浏览伪根下的子目录。");
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (!path.StartsWith('/') || path.Contains('\\') || segments.Any(name => name != name.Trim()))
                throw new StorageException(StorageErrorCode.InvalidPath, "请填写从 / 开始的 NFSv4.1 伪根路径。");
            directory = "/" + string.Join('/', segments);
        }

        var probeConfig = NfsConfigValidator.NormalizeAndValidate(
            new NfsMountConfigDto
            {
                Host = request.Host,
                Port = request.Port,
                PortmapPort = request.PortmapPort,
                ExportPath = directory,
                Protocol = request.Protocol,
                Uid = request.Uid,
                Gid = request.Gid,
                PrivilegedSourcePort = request.PrivilegedSourcePort,
                DirectoryCache = false,
                ReadOnly = true,
                AuthMode = "AUTH_SYS",
            },
            requireExportPath: false);

        var errorContext = StorageErrorContext.FromNfsConfig(probeConfig, "discover");
        _logger.LogInformation(
            "Discovering NFS exports on {Host} (endpoint={Endpoint}, protocol={Protocol}, privilegedPort={PrivilegedPort})",
            probeConfig.Host,
            Endpoint(probeConfig),
            probeConfig.Protocol,
            probeConfig.PrivilegedSourcePort);

        try
        {
            await using var session = _clientFactory.CreateSession(probeConfig);
            await session.ConnectAsync(probeConfig.Host, cancellationToken).ConfigureAwait(false);
            var rawExports = await session.GetExportedDevicesAsync(cancellationToken).ConfigureAwait(false);

            var normalizedExports = rawExports
                .Where(e => !string.IsNullOrWhiteSpace(e.Path))
                .Select(e => new NfsExportDto
                {
                    Path = NfsConfigValidator.NormalizeExportPath(e.Path),
                    Groups = e.Groups?.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToArray()
                        ?? Array.Empty<string>(),
                })
                .GroupBy(e => e.Path, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(e => e.Path, StringComparer.Ordinal)
                .ToArray();

            _logger.LogInformation(
                "Discovered {Count} NFS exports on {Host}",
                normalizedExports.Length,
                probeConfig.Host);

            return new NfsDiscoverExportsResult
            {
                Host = probeConfig.Host,
                Protocol = probeConfig.Protocol,
                Exports = normalizedExports,
            };
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            var mapped = StorageErrorMapper.FromException(ex, path: probeConfig.Host, context: errorContext);
            _logger.LogWarning(
                mapped,
                "NFS export discovery failed on {Host} (endpoint={Endpoint}): [{ErrorCode}] {Message}",
                probeConfig.Host,
                Endpoint(probeConfig),
                mapped.ErrorCode,
                mapped.Message);
            throw mapped;
        }
    }

    /// <summary>
    /// Creates and mounts an <see cref="INfsClientSession"/> according to <see cref="NfsMountRequest"/>,
    /// queries initial volume capacity via FSSTAT, and registers the provider in <see cref="StorageRegistry"/>.
    /// </summary>
    public async Task<StorageVolumeDto> MountAsync(
        NfsMountRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var normalizedConfig = NfsConfigValidator.NormalizeAndValidate(
            request.Config,
            requireExportPath: true,
            volumeId: request.VolumeId);

        var volumeId = string.IsNullOrWhiteSpace(request.VolumeId)
            ? BuildDeterministicVolumeId(normalizedConfig)
            : StoragePath.ValidateVolumeId(request.VolumeId);

        var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? $"{normalizedConfig.Host}:{normalizedConfig.ExportPath}"
            : request.DisplayName.Trim();

        var errorContext = StorageErrorContext.FromNfsConfig(normalizedConfig, "mount");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        linkedCts.CancelAfter(MountLifecycleTimeout);
        var effectiveToken = linkedCts.Token;

        await _poolGate.WaitAsync(effectiveToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (_sessions.ContainsKey(volumeId) || _registry.TryGetProvider(volumeId, out _))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeAlreadyRegistered,
                    $"存储卷 ID '{volumeId}' 已被其他存储提供者占用。",
                    volumeId: volumeId);
            }

            var duplicateTarget = _sessions.Values.FirstOrDefault(p =>
                string.Equals(p.Config.Host, normalizedConfig.Host, StringComparison.OrdinalIgnoreCase) &&
                p.Config.Protocol == normalizedConfig.Protocol &&
                p.Config.Port == normalizedConfig.Port &&
                p.Config.PortmapPort == normalizedConfig.PortmapPort &&
                string.Equals(p.Config.ExportPath, normalizedConfig.ExportPath, StringComparison.Ordinal));

            if (duplicateTarget is not null)
            {
                throw new StorageException(
                    StorageErrorCode.VolumeAlreadyRegistered,
                    $"NFS 导出 {normalizedConfig.Host}:{normalizedConfig.ExportPath} 已挂载为 '{duplicateTarget.DisplayName}'。",
                    volumeId: duplicateTarget.VolumeId);
            }

            _logger.LogInformation(
                "Mounting NFS volume {VolumeId} ({DisplayName}) from {Host}:{ExportPath} (endpoint={Endpoint}, uid={Uid}, gid={Gid}, privilegedPort={PrivilegedPort}, readOnly={ReadOnly})",
                volumeId,
                displayName,
                normalizedConfig.Host,
                normalizedConfig.ExportPath,
                Endpoint(normalizedConfig),
                normalizedConfig.Uid,
                normalizedConfig.Gid,
                normalizedConfig.PrivilegedSourcePort,
                normalizedConfig.ReadOnly);

            var (session, initialStat) = await ConnectAndMountSessionAsync(
                volumeId,
                normalizedConfig,
                errorContext,
                effectiveToken,
                cancellationToken).ConfigureAwait(false);

            try
            {
                ThrowIfDisposed();

                var provider = new NfsStorageProvider(
                    volumeId,
                    displayName,
                    normalizedConfig,
                    session,
                    initialStat,
                    _loggerFactory.CreateLogger<NfsStorageProvider>());
                provider.ConnectionStateChanged += OnProviderConnectionStateChanged;

                // Register with replaceExisting: false first so a concurrent collision in the shared
                // registry never overwrites an unrelated provider or leaves an orphan session in _sessions.
                _registry.Register(provider, replaceExisting: false);
                _sessions[volumeId] = provider;
                session = null; // Ownership transferred to provider.

                _logger.LogInformation(
                    "Mounted NFS volume {VolumeId} ({Host}:{ExportPath}) successfully. TotalBytes={TotalBytes}, UsedBytes={UsedBytes}",
                    volumeId,
                    normalizedConfig.Host,
                    normalizedConfig.ExportPath,
                    initialStat?.TotalBytes ?? 0,
                    initialStat?.UsedBytes ?? 0);

                return provider.ToVolumeDtoSnapshot();
            }
            catch
            {
                if (session is not null)
                {
                    await SafeTeardownSessionAsync(session).ConfigureAwait(false);
                }

                throw;
            }
        }
        finally
        {
            _poolGate.Release();
        }
    }

    /// <summary>
    /// Re-establishes the TCP/RPC/MOUNT session for an existing mounted (or disconnected) NFS volume
    /// without losing its <see cref="NfsStorageProvider.VolumeId"/>, display name, or mount configuration.
    /// </summary>
    public async Task<StorageVolumeDto> ReconnectAsync(
        string volumeId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);

        if (!_sessions.TryGetValue(validVolumeId, out var existingProvider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                volumeId: validVolumeId);
        }

        var config = existingProvider.Config;
        var displayName = existingProvider.DisplayName;
        var errorContext = StorageErrorContext.FromNfsConfig(config, "reconnect");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        linkedCts.CancelAfter(MountLifecycleTimeout);
        var effectiveToken = linkedCts.Token;

        await _poolGate.WaitAsync(effectiveToken).ConfigureAwait(false);
        NfsStorageProvider? oldProviderToDispose = null;
        try
        {
            ThrowIfDisposed();

            if (!_sessions.TryGetValue(validVolumeId, out existingProvider))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeNotFound,
                    $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                    volumeId: validVolumeId);
            }

            DetachDrive(existingProvider);
            existingProvider.SetConnectionState(
                VolumeConnectionState.Reconnecting,
                $"正在重新连接 {config.Host}:{config.ExportPath}...");

            _logger.LogInformation(
                "Reconnecting NFS volume {VolumeId} ({Host}:{ExportPath}, endpoint={Endpoint}, uid={Uid}, gid={Gid})",
                validVolumeId,
                config.Host,
                config.ExportPath,
                Endpoint(config),
                config.Uid,
                config.Gid);

            INfsClientSession? newSession = null;
            try
            {
                NfsVolumeStatDto? refreshedStat;
                (newSession, refreshedStat) = await ConnectAndMountSessionAsync(
                    validVolumeId,
                    config,
                    errorContext,
                    effectiveToken,
                    cancellationToken).ConfigureAwait(false);

                ThrowIfDisposed();

                var replacement = new NfsStorageProvider(
                    validVolumeId,
                    displayName,
                    config,
                    newSession,
                    refreshedStat,
                    _loggerFactory.CreateLogger<NfsStorageProvider>());
                replacement.ConnectionStateChanged += OnProviderConnectionStateChanged;

                existingProvider.ConnectionStateChanged -= OnProviderConnectionStateChanged;
                _registry.Register(replacement, replaceExisting: true);
                _sessions[validVolumeId] = replacement;
                newSession = null; // Ownership transferred.
                oldProviderToDispose = existingProvider;

                var connectedEvent = new NfsConnectionStateChangedEventDto
                {
                    VolumeId = validVolumeId,
                    State = VolumeConnectionState.Connected,
                    Message = null,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
                OnProviderConnectionStateChanged(connectedEvent);

                _logger.LogInformation(
                    "Reconnected NFS volume {VolumeId} ({Host}:{ExportPath}) successfully.",
                    validVolumeId,
                    config.Host,
                    config.ExportPath);

                return replacement.ToVolumeDtoSnapshot();
            }
            catch (Exception ex)
            {
                if (newSession is not null)
                {
                    await SafeTeardownSessionAsync(newSession).ConfigureAwait(false);
                }

                var storageEx = ex as StorageException
                    ?? StorageErrorMapper.FromException(ex, validVolumeId, config.ExportPath, errorContext);

                // Keep existing provider registered so user never loses mount config and can retry again.
                existingProvider.SetConnectionState(
                    VolumeConnectionState.Disconnected,
                    storageEx.Message,
                    storageEx.ErrorCode.ToString());

                _logger.LogWarning(
                    storageEx,
                    "Reconnect failed for NFS volume {VolumeId} ({Host}:{ExportPath}): [{ErrorCode}] {Message}",
                    validVolumeId,
                    config.Host,
                    config.ExportPath,
                    storageEx.ErrorCode,
                    storageEx.Message);

                throw storageEx;
            }
        }
        finally
        {
            _poolGate.Release();
            if (oldProviderToDispose is not null)
            {
                try
                {
                    await oldProviderToDispose.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort cleanup of replaced broken session.
                }
            }
        }
    }

    /// <summary>
    /// Probes connection health for a specific mounted NFS volume or all mounted NFS volumes
    /// and returns their refreshed <see cref="StorageVolumeDto"/> snapshots.
    /// </summary>
    public async Task<IReadOnlyList<StorageVolumeDto>> CheckHealthAsync(
        string? volumeId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        IReadOnlyList<NfsStorageProvider> targets;
        if (!string.IsNullOrWhiteSpace(volumeId))
        {
            var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
            if (!_sessions.TryGetValue(validVolumeId, out var single))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeNotFound,
                    $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                    volumeId: validVolumeId);
            }

            targets = [single];
        }
        else
        {
            targets = GetMountedProviders();
        }

        var results = new List<StorageVolumeDto>(targets.Count);
        foreach (var provider in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.ConnectionState != VolumeConnectionState.Reconnecting)
            {
                await provider.ProbeHealthAsync(cancellationToken).ConfigureAwait(false);
            }

            results.Add(provider.ToVolumeDtoSnapshot());
        }

        return results;
    }

    /// <summary>
    /// Safely unmounts the specified NFS volume, unregisters it from <see cref="StorageRegistry"/>,
    /// and guarantees the underlying TCP connection is disposed.
    /// </summary>
    public Task<bool> UnmountAsync(string volumeId, CancellationToken cancellationToken = default) =>
        UnmountCoreAsync(volumeId, forTray: false, cancellationToken);

    internal Task<bool> SuspendForTrayAsync(string volumeId) =>
        UnmountCoreAsync(volumeId, forTray: true, CancellationToken.None);

    private async Task<bool> UnmountCoreAsync(string volumeId, bool forTray, CancellationToken cancellationToken)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);

        NfsStorageProvider? provider;
        await _poolGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Check under the same gate used to attach a drive, not a possibly stale volume DTO.
            if (forTray && (!_sessions.TryGetValue(validVolumeId, out var current) || _mappings.ContainsKey(current)))
                return false;

            if (!_sessions.TryRemove(validVolumeId, out provider))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeNotFound,
                    $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                    volumeId: validVolumeId);
            }

            DetachDrive(provider);
            provider.ConnectionStateChanged -= OnProviderConnectionStateChanged;
            _registry.Unregister(validVolumeId);
        }
        finally
        {
            _poolGate.Release();
        }

        _logger.LogInformation(
            "Unmounting NFS volume {VolumeId} ({Host}:{ExportPath})",
            validVolumeId,
            provider.Config.Host,
            provider.Config.ExportPath);

        try
        {
            await provider.UnmountAndDisposeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Provider already disposed the underlying TCP socket in finally; allow local unmount to complete
            // even if the remote NFS server became unreachable before UMNT completed.
            _logger.LogWarning(
                ex,
                "Remote UMNT failed during unmount of NFS volume {VolumeId} ({Host}:{ExportPath}); local session was disposed cleanly.",
                validVolumeId,
                provider.Config.Host,
                provider.Config.ExportPath);
        }

        return true;
    }

    /// <summary>
    /// Queries live volume capacity and inode statistics via NFSv3 FSSTAT.
    /// </summary>
    public async Task<NfsVolumeStatDto> GetVolumeStatAsync(
        string volumeId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (!_sessions.TryGetValue(validVolumeId, out var provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                volumeId: validVolumeId);
        }

        return await provider.GetVolumeStatAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Updates POSIX permission bits on a mounted NFS volume via <c>CHMOD</c> or guarded <c>SETATTR</c>.
    /// </summary>
    public async Task<FileNodeDto> SetPosixModeAsync(
        NfsSetPosixModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var validVolumeId = StoragePath.ValidateVolumeId(request.VolumeId);
        if (!_sessions.TryGetValue(validVolumeId, out var provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                volumeId: validVolumeId,
                path: request.Path);
        }

        NfsSharp.Protocol.NfsTimestamp? guardCtime = request.GuardCtimeSeconds.HasValue
            ? new NfsSharp.Protocol.NfsTimestamp(
                request.GuardCtimeSeconds.Value,
                request.GuardCtimeNanoseconds ?? 0u)
            : null;

        return await provider
            .SetPosixModeAsync(request.Path, request.PosixMode, guardCtime, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a symbolic link on a mounted NFS volume via <c>READLINK</c> and returns its target node.
    /// </summary>
    public async Task<NfsResolvedSymlinkDto> ResolveSymlinkAsync(
        string volumeId,
        string path,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (!_sessions.TryGetValue(validVolumeId, out var provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                volumeId: validVolumeId,
                path: path);
        }

        return await provider.ResolveSymlinkAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }

        if (_healthMonitorTask is not null)
        {
            try
            {
                await _healthMonitorTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore monitor shutdown timeout/cancellation.
            }
        }

        NfsStorageProvider[] providers;
        await _poolGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            providers = _sessions.Values.ToArray();
            _sessions.Clear();

            foreach (var provider in providers)
            {
                DetachDrive(provider);
                provider.ConnectionStateChanged -= OnProviderConnectionStateChanged;
                _registry.Unregister(provider.VolumeId);
            }
        }
        finally
        {
            _poolGate.Release();
        }

        foreach (var provider in providers)
        {
            await provider.DisposeAsync().ConfigureAwait(false);
        }

        _driveHost?.Dispose();
        _disposeCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<(INfsClientSession Session, NfsVolumeStatDto? InitialStat)> ConnectAndMountSessionAsync(
        string volumeId,
        NfsMountConfigDto normalizedConfig,
        StorageErrorContext errorContext,
        CancellationToken effectiveToken,
        CancellationToken callerToken)
    {
        INfsClientSession? session = null;
        try
        {
            session = _clientFactory.CreateSession(normalizedConfig);
            await session.ConnectAsync(normalizedConfig.Host, effectiveToken).ConfigureAwait(false);
            await session.MountDeviceAsync(normalizedConfig.ExportPath, effectiveToken).ConfigureAwait(false);

            NfsVolumeStatDto? initialStat = null;
            using (var statCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken))
            {
                statCts.CancelAfter(InitialStatTimeout);
                try
                {
                    var rawStat = await session.GetFileSystemStatAsync(".", statCts.Token).ConfigureAwait(false);
                    initialStat = NfsStorageProvider.ConvertFileSystemStat(volumeId, rawStat);
                }
                catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Allow mount to succeed even if the remote server rejects, omits, or is slow on FSSTAT.
                }
            }

            if (!session.IsConnected || !session.IsMounted)
                throw new StorageException(StorageErrorCode.NetworkUnreachable,
                    "挂载期间连接已中断，请重试。", volumeId);

            var ready = session;
            session = null;
            return (ready, initialStat);
        }
        catch (Exception ex)
        {
            if (session is not null)
            {
                await SafeTeardownSessionAsync(session).ConfigureAwait(false);
            }

            if (ex is OperationCanceledException &&
                !callerToken.IsCancellationRequested &&
                !_disposeCts.IsCancellationRequested)
            {
                var timeoutEx = new StorageException(
                    StorageErrorCode.NetworkTimeout,
                    normalizedConfig.Protocol == NfsConfigValidator.Protocol41
                        ? $"挂载 NFSv4.1 目录超时，请检查 {normalizedConfig.Host} 的 TCP {normalizedConfig.Port} 端口。"
                        : $"挂载 NFS 导出 {normalizedConfig.Host}:{normalizedConfig.ExportPath} 超时（超过 {(int)MountLifecycleTimeout.TotalSeconds} 秒）。请确认网络连通性及防火墙已放行 TCP {normalizedConfig.PortmapPort}/2049 与 mountd 端口。",
                    volumeId,
                    normalizedConfig.ExportPath,
                    details: $"MountLifecycleTimeout={(int)MountLifecycleTimeout.TotalSeconds}s",
                    innerException: ex);
                _logger.LogWarning(
                    timeoutEx,
                    "NFS {Operation} timed out for volume {VolumeId} ({Host}:{ExportPath})",
                    errorContext.Operation ?? "mount",
                    volumeId,
                    normalizedConfig.Host,
                    normalizedConfig.ExportPath);
                throw timeoutEx;
            }

            if (ex is StorageException or ObjectDisposedException)
            {
                throw;
            }

            var mapped = StorageErrorMapper.FromException(ex, volumeId, normalizedConfig.ExportPath, errorContext);
            _logger.LogWarning(
                mapped,
                "NFS {Operation} failed for volume {VolumeId} ({Host}:{ExportPath}): [{ErrorCode}] {Message}",
                errorContext.Operation ?? "mount",
                volumeId,
                normalizedConfig.Host,
                normalizedConfig.ExportPath,
                mapped.ErrorCode,
                mapped.Message);
            throw mapped;
        }
    }

    private async Task RunHealthMonitorLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var providers = GetMountedProviders();
                foreach (var provider in providers)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (provider.ConnectionState == VolumeConnectionState.Reconnecting)
                    {
                        continue;
                    }

                    try
                    {
                        await provider.ProbeHealthAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(
                            ex,
                            "Background health probe error for NFS volume {VolumeId}",
                            provider.VolumeId);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal disposal.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NFS background health monitor exited unexpectedly.");
        }
    }

    private void OnProviderConnectionStateChanged(NfsConnectionStateChangedEventDto evt)
    {
        try
        {
            ConnectionStateChanged?.Invoke(this, evt);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error in ConnectionStateChanged subscriber for NFS volume {VolumeId}.", evt.VolumeId);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(NfsVolumeManager));
        }
    }

    private static async Task SafeTeardownSessionAsync(INfsClientSession session)
    {
        try
        {
            if (session.IsMounted)
            {
                await session.UnMountDeviceAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort UMNT during failed mount cleanup.
        }
        finally
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ensure cleanup never masks the original mount failure.
            }
        }
    }

    private static string Endpoint(NfsMountConfigDto config) =>
        config.Protocol == NfsConfigValidator.Protocol41 ? $"tcp:{config.Port}" : $"portmap:{config.PortmapPort}";

    internal static string BuildDeterministicVolumeId(NfsMountConfigDto config)
    {
        var hostSlugBuilder = new StringBuilder(config.Host.Length);
        foreach (var ch in config.Host.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.')
            {
                hostSlugBuilder.Append(ch);
            }
            else if (hostSlugBuilder.Length == 0 || hostSlugBuilder[^1] != '-')
            {
                hostSlugBuilder.Append('-');
            }
        }

        var hostSlug = hostSlugBuilder.ToString().Trim('-', '.');
        if (string.IsNullOrEmpty(hostSlug))
        {
            hostSlug = "server";
        }
        else if (hostSlug.Length > 24)
        {
            hostSlug = hostSlug[..24].TrimEnd('-', '.');
        }

        // Preserve existing v3 IDs, including saved favorites, unchanged.
        var endpoint = config.Protocol == NfsConfigValidator.Protocol41 ? $"4.1:{config.Port}" : $"{config.PortmapPort}";
        var fingerprintInput = $"{config.Host.Trim().ToLowerInvariant()}|{endpoint}|{config.ExportPath}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintInput));
        var shortHash = Convert.ToHexString(hashBytes[..4]).ToLowerInvariant();
        return $"vol-nfs-{hostSlug}-{shortHash}";
    }
}
