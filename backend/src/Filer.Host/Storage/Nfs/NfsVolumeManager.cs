using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// Manages active <see cref="INfsClientSession"/> / <see cref="NfsStorageProvider"/> instances,
/// Portmap export discovery, mount/unmount lifecycle, and FSSTAT capacity queries.
/// </summary>
public sealed class NfsVolumeManager : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan MountLifecycleTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan InitialStatTimeout = TimeSpan.FromSeconds(3);

    private readonly StorageRegistry _registry;
    private readonly INfsClientFactory _clientFactory;
    private readonly ConcurrentDictionary<string, NfsStorageProvider> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _poolGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public NfsVolumeManager(
        StorageRegistry registry,
        INfsClientFactory? clientFactory = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _clientFactory = clientFactory ?? new NfsSharpClientFactory();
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
    /// Connects to an NFSv3 server via Portmap/mountd and enumerates exported directories.
    /// The temporary client session is always disposed when discovery completes or fails.
    /// </summary>
    public async Task<NfsDiscoverExportsResult> DiscoverExportsAsync(
        NfsDiscoverExportsRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var probeConfig = NfsConfigValidator.NormalizeAndValidate(
            new NfsMountConfigDto
            {
                Host = request.Host,
                Port = request.Port,
                PortmapPort = request.PortmapPort,
                ExportPath = StoragePath.Root,
                Protocol = request.Protocol,
                Uid = request.Uid,
                Gid = request.Gid,
                PrivilegedSourcePort = request.PrivilegedSourcePort,
                DirectoryCache = false,
                ReadOnly = true,
                AuthMode = "AUTH_SYS",
            },
            requireExportPath: false);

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

            return new NfsDiscoverExportsResult
            {
                Host = probeConfig.Host,
                Protocol = probeConfig.Protocol,
                Exports = normalizedExports,
            };
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, path: probeConfig.Host);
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
                p.Config.PortmapPort == normalizedConfig.PortmapPort &&
                string.Equals(p.Config.ExportPath, normalizedConfig.ExportPath, StringComparison.Ordinal));

            if (duplicateTarget is not null)
            {
                throw new StorageException(
                    StorageErrorCode.VolumeAlreadyRegistered,
                    $"NFS 导出 {normalizedConfig.Host}:{normalizedConfig.ExportPath} 已挂载为 '{duplicateTarget.DisplayName}'。",
                    volumeId: duplicateTarget.VolumeId);
            }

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

                ThrowIfDisposed();

                var provider = new NfsStorageProvider(
                    volumeId,
                    displayName,
                    normalizedConfig,
                    session,
                    initialStat);

                // Register with replaceExisting: false first so a concurrent collision in the shared
                // registry never overwrites an unrelated provider or leaves an orphan session in _sessions.
                _registry.Register(provider, replaceExisting: false);
                _sessions[volumeId] = provider;
                session = null; // Ownership transferred to provider.

                return provider.ToVolumeDtoSnapshot();
            }
            catch (Exception ex)
            {
                if (session is not null)
                {
                    await SafeTeardownSessionAsync(session).ConfigureAwait(false);
                }

                if (ex is OperationCanceledException &&
                    !cancellationToken.IsCancellationRequested &&
                    !_disposeCts.IsCancellationRequested)
                {
                    throw new StorageException(
                        StorageErrorCode.NetworkTimeout,
                        $"挂载 NFS 导出 {normalizedConfig.Host}:{normalizedConfig.ExportPath} 超时（超过 {(int)MountLifecycleTimeout.TotalSeconds} 秒）。",
                        volumeId,
                        normalizedConfig.ExportPath,
                        innerException: ex);
                }

                if (ex is StorageException or ObjectDisposedException)
                {
                    throw;
                }

                throw StorageErrorMapper.FromException(ex, volumeId, normalizedConfig.ExportPath);
            }
        }
        finally
        {
            _poolGate.Release();
        }
    }

    /// <summary>
    /// Safely unmounts the specified NFS volume, unregisters it from <see cref="StorageRegistry"/>,
    /// and guarantees the underlying TCP connection is disposed.
    /// </summary>
    public async Task<bool> UnmountAsync(string volumeId, CancellationToken cancellationToken = default)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);

        NfsStorageProvider? provider;
        await _poolGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_sessions.TryRemove(validVolumeId, out provider))
            {
                throw new StorageException(
                    StorageErrorCode.VolumeNotFound,
                    $"未找到已挂载的 NFS 存储卷 '{validVolumeId}'。",
                    volumeId: validVolumeId);
            }

            _registry.Unregister(validVolumeId);
        }
        finally
        {
            _poolGate.Release();
        }

        try
        {
            await provider.UnmountAndDisposeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Provider already disposed the underlying TCP socket in finally; allow local unmount to complete
            // even if the remote NFS server became unreachable before UMNT completed.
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

        NfsStorageProvider[] providers;
        await _poolGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            providers = _sessions.Values.ToArray();
            _sessions.Clear();

            foreach (var provider in providers)
            {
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

        _disposeCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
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

        var fingerprintInput = $"{config.Host.Trim().ToLowerInvariant()}|{config.PortmapPort}|{config.ExportPath}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintInput));
        var shortHash = Convert.ToHexString(hashBytes[..4]).ToLowerInvariant();
        return $"vol-nfs-{hostSlug}-{shortHash}";
    }
}
