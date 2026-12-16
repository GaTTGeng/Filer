using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NfsSharp.Protocol;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// <see cref="IStorageProvider"/> backed by a mounted <see cref="INfsClientSession"/>.
/// Supports mount lifecycle, FSSTAT capacity queries, READDIRPLUS/READDIR directory browsing,
/// READLINK symlink resolution, CHMOD/guarded SETATTR POSIX permission updates, remote file/directory
/// mutations (MKDIR/CREATE/RENAME/REMOVE/recursive RMDIR), chunked/streaming QuickLook reads,
/// and live connection health diagnostics.
/// </summary>
public sealed class NfsStorageProvider : IStorageProvider, IBoundedReadStorageProvider, IStreamForwardStorageProvider, IStreamSinkStorageProvider, IAsyncDisposable
{
    private static readonly TimeSpan VolumeInfoStatTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(4);

    private readonly INfsClientSession _session;
    private readonly ILogger<NfsStorageProvider> _logger;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateGate = new();
    private NfsVolumeStatDto? _lastKnownStat;
    private VolumeConnectionState _connectionState = VolumeConnectionState.Connected;
    private string? _connectionError;
    private DateTimeOffset _lastCheckedAtUtc = DateTimeOffset.UtcNow;
    private int _unmounted;
    internal volatile string? MappedDriveLetter;

    public event Action<NfsConnectionStateChangedEventDto>? ConnectionStateChanged;

    public NfsStorageProvider(
        string volumeId,
        string displayName,
        NfsMountConfigDto config,
        INfsClientSession session,
        NfsVolumeStatDto? initialStat = null,
        ILogger<NfsStorageProvider>? logger = null)
    {
        VolumeId = StoragePath.ValidateVolumeId(volumeId);
        Config = config ?? throw new ArgumentNullException(nameof(config));
        DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? $"{config.Host}:{config.ExportPath}"
            : displayName.Trim();
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _lastKnownStat = initialStat;
        _logger = logger ?? NullLogger<NfsStorageProvider>.Instance;

        Capabilities = new StorageCapabilities
        {
            SupportsPosixMode = true,
            SupportsRecycleBin = false,
            SupportsSymlinks = true,
            SupportsDirectoryWatch = false,
            SupportsStreamingRead = true,
            SupportsStreamingWrite = !config.ReadOnly,
            SupportsCaseSensitiveNames = true,
            IsReadOnly = config.ReadOnly,
        };
    }

    public string VolumeId { get; }
    public string DisplayName { get; }
    public NfsMountConfigDto Config { get; }
    internal string FileSystem => Config.Protocol == NfsConfigValidator.Protocol41 ? "NFSv4.1" : "NFSv3";
    public StorageCategory Category => StorageCategory.Nfs;
    public StorageCapabilities Capabilities { get; }
    public INfsClientSession Session => _session;
    public bool IsMounted => Volatile.Read(ref _unmounted) == 0 && _session.IsMounted;

    public VolumeConnectionState ConnectionState
    {
        get
        {
            lock (_stateGate)
            {
                return _connectionState;
            }
        }
    }

    public string? ConnectionError
    {
        get
        {
            lock (_stateGate)
            {
                return _connectionError;
            }
        }
    }

    public DateTimeOffset LastCheckedAtUtc
    {
        get
        {
            lock (_stateGate)
            {
                return _lastCheckedAtUtc;
            }
        }
    }

    internal void SetConnectionState(
        VolumeConnectionState nextState,
        string? errorMessage = null,
        string? errorCode = null)
    {
        NfsConnectionStateChangedEventDto? changeEvent = null;
        var now = DateTimeOffset.UtcNow;

        lock (_stateGate)
        {
            var normalizedError = nextState == VolumeConnectionState.Connected ? null : errorMessage;
            var changed = _connectionState != nextState ||
                          !string.Equals(_connectionError, normalizedError, StringComparison.Ordinal);

            _connectionState = nextState;
            _connectionError = normalizedError;
            _lastCheckedAtUtc = now;

            if (changed)
            {
                changeEvent = new NfsConnectionStateChangedEventDto
                {
                    VolumeId = VolumeId,
                    State = nextState,
                    Message = normalizedError,
                    ErrorCode = errorCode,
                    UpdatedAtUtc = now,
                };
            }
        }

        if (changeEvent is not null)
        {
            _logger.LogInformation(
                "NFS volume {VolumeId} ({Host}:{ExportPath}) connection state transitioned to {State}. Message={Message}",
                VolumeId,
                Config.Host,
                Config.ExportPath,
                changeEvent.State,
                changeEvent.Message ?? "ok");
            ConnectionStateChanged?.Invoke(changeEvent);
        }
    }

    private void MarkConnected()
    {
        if (Volatile.Read(ref _unmounted) != 0)
        {
            return;
        }

        SetConnectionState(VolumeConnectionState.Connected);
    }

    private void MarkDisconnected(StorageException ex)
    {
        if (Volatile.Read(ref _unmounted) != 0)
        {
            return;
        }

        SetConnectionState(
            VolumeConnectionState.Disconnected,
            ex.Message,
            ex.ErrorCode.ToString());
    }

    private StorageException HandleNfsFailure(Exception ex, string path, string operation)
    {
        var mapped = ex is StorageException storageEx
            ? storageEx
            : StorageErrorMapper.FromException(
                ex,
                VolumeId,
                path,
                StorageErrorContext.FromNfsConfig(Config, operation));

        if (StorageErrorMapper.IsNfsConnectivityFailure(mapped))
        {
            _logger.LogWarning(
                mapped,
                "NFS connectivity failure during {Operation} on volume {VolumeId} ({Host}:{ExportPath}) path={Path}: [{ErrorCode}] {Message}",
                operation,
                VolumeId,
                Config.Host,
                Config.ExportPath,
                path,
                mapped.ErrorCode,
                mapped.Message);
            MarkDisconnected(mapped);
        }
        else if (mapped.ErrorCode != StorageErrorCode.Cancelled)
        {
            _logger.LogWarning(
                mapped,
                "NFS operation {Operation} failed on volume {VolumeId} ({Host}:{ExportPath}) path={Path}: [{ErrorCode}] {Message}",
                operation,
                VolumeId,
                Config.Host,
                Config.ExportPath,
                path,
                mapped.ErrorCode,
                mapped.Message);
        }

        return mapped;
    }

    /// <summary>
    /// Actively probes the NFS export with a bounded FSSTAT (falling back to root GETATTR)
    /// and updates <see cref="ConnectionState"/> accordingly.
    /// </summary>
    public async Task<bool> ProbeHealthAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _unmounted) != 0)
        {
            return false;
        }

        if (!_session.IsMounted || !_session.IsConnected)
        {
            var disconnectedEx = new StorageException(
                StorageErrorCode.VolumeNotMounted,
                $"与 NFS 服务端 {Config.Host} 的挂载会话已中断，请在侧边栏点击一键重连。",
                VolumeId,
                StoragePath.Root,
                retryable: true);
            MarkDisconnected(disconnectedEx);
            return false;
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(HealthProbeTimeout);

        try
        {
            var rawStat = await _session.GetFileSystemStatAsync(".", probeCts.Token).ConfigureAwait(false);
            Volatile.Write(ref _lastKnownStat, ConvertFileSystemStat(VolumeId, rawStat));
            MarkConnected();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            MarkProbeTimeoutDisconnected("HealthProbeTimeout", ex);
            return false;
        }
        catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.NotSupp)
        {
            // Server does not implement FSSTAT; fall back to root GETATTR.
            try
            {
                await _session.GetItemAttributesAsync(".", probeCts.Token).ConfigureAwait(false);
                MarkConnected();
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                MarkProbeTimeoutDisconnected("HealthProbeFallbackTimeout", ex);
                return false;
            }
            catch (Exception fallbackEx) when (probeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                MarkProbeTimeoutDisconnected("HealthProbeFallbackTimeout", fallbackEx);
                return false;
            }
            catch (Exception fallbackEx)
            {
                var mapped = HandleNfsFailure(fallbackEx, StoragePath.Root, "healthProbe");
                if (!StorageErrorMapper.IsNfsConnectivityFailure(mapped))
                {
                    MarkConnected();
                    return true;
                }

                return false;
            }
        }
        catch (Exception ex) when (probeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            MarkProbeTimeoutDisconnected("HealthProbeTimeout", ex);
            return false;
        }
        catch (Exception ex)
        {
            var mapped = HandleNfsFailure(ex, StoragePath.Root, "healthProbe");
            if (!StorageErrorMapper.IsNfsConnectivityFailure(mapped))
            {
                // Non-network NFS error means server responded over TCP.
                MarkConnected();
                return true;
            }

            return false;
        }
    }

    private void MarkProbeTimeoutDisconnected(string detailsTag, Exception innerException)
    {
        var timeoutEx = new StorageException(
            StorageErrorCode.NetworkTimeout,
            $"检测 NFS 服务端 {Config.Host} 连通性超时，请检查网络或服务端状态后一键重连。",
            VolumeId,
            StoragePath.Root,
            retryable: true,
            details: detailsTag,
            innerException: innerException);
        _logger.LogWarning(
            timeoutEx,
            "NFS health probe timed out ({DetailsTag}) on volume {VolumeId} ({Host}:{ExportPath})",
            detailsTag,
            VolumeId,
            Config.Host,
            Config.ExportPath);
        MarkDisconnected(timeoutEx);
    }

    public async Task<NfsVolumeStatDto> GetVolumeStatAsync(CancellationToken cancellationToken = default)
    {
        EnsureMounted(StoragePath.Root);

        try
        {
            var rawStat = await _session.GetFileSystemStatAsync(".", cancellationToken).ConfigureAwait(false);
            var statDto = ConvertFileSystemStat(VolumeId, rawStat);
            Volatile.Write(ref _lastKnownStat, statDto);
            MarkConnected();
            return statDto;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, StoragePath.Root, "getVolumeStat");
        }
    }

    public async Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default)
    {
        var stat = Volatile.Read(ref _lastKnownStat);
        if (IsMounted && ConnectionState != VolumeConnectionState.Reconnecting)
        {
            using var statCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            statCts.CancelAfter(VolumeInfoStatTimeout);

            try
            {
                stat = await GetVolumeStatAsync(statCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is OperationCanceledException ||
                (ex is StorageException cancelledEx && cancelledEx.ErrorCode == StorageErrorCode.Cancelled) ||
                (statCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested))
            {
                // Stat probe timed out — mark volume disconnected while keeping volume listing resilient.
                var timeoutEx = new StorageException(
                    StorageErrorCode.NetworkTimeout,
                    $"获取 NFS 服务端 {Config.Host} 状态超时，连接可能已中断。请在侧边栏点击一键重连。",
                    VolumeId,
                    StoragePath.Root,
                    retryable: true,
                    details: "VolumeInfoStatTimeout",
                    innerException: ex);
                _logger.LogWarning(
                    timeoutEx,
                    "NFS volume info FSSTAT timed out on volume {VolumeId} ({Host}:{ExportPath})",
                    VolumeId,
                    Config.Host,
                    Config.ExportPath);
                MarkDisconnected(timeoutEx);
            }
            catch (StorageException ex)
            {
                if (StorageErrorMapper.IsNfsConnectivityFailure(ex))
                {
                    MarkDisconnected(ex);
                }
            }
            catch
            {
                // Preserve last known capacity if FSSTAT fails transiently so volume listing remains resilient.
            }
        }

        return BuildVolumeDto(stat);
    }

    public StorageVolumeDto ToVolumeDtoSnapshot() =>
        BuildVolumeDto(Volatile.Read(ref _lastKnownStat));

    private const int MaxSymlinkHops = 8;

    public async Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        var includeHidden = options?.IncludeHidden ?? true;
        var resolveSymlinks = options?.ResolveSymlinks ?? true;
        // A partial manual refresh could otherwise prune still-live items from the UI.
        var strictAttributes = options?.StrictAttributes == true || options?.BypassCache == true;
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            // READDIRPLUS can return a cached snapshot. A user refresh reads the
            // directory and attributes through the existing session, without remounting.
            var rawEntries = options?.BypassCache == true && Config.DirectoryCache
                ? await ReadBasicDirectoryAsync(nfsPath, cancellationToken).ConfigureAwait(false)
                : await ReadDirectoryEntriesAsync(nfsPath, normalized, cancellationToken).ConfigureAwait(false);
            var entries = new List<FileNodeDto>(rawEntries.Count);

            foreach (var raw in rawEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrEmpty(raw.Name) || raw.Name is "." or ".." || raw.Name.Contains('/'))
                {
                    continue;
                }

                var isHidden = IsHiddenPosixName(raw.Name);
                if (!includeHidden && isHidden)
                {
                    continue;
                }

                var childVirtualPath = StoragePath.CombinePosix(normalized, raw.Name);
                var childNfsPath = ToNfsRelativePath(childVirtualPath);

                var attr = raw.Attr;
                if (attr is null)
                {
                    try
                    {
                        attr = await _session.GetItemAttributesAsync(childNfsPath, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        if (strictAttributes)
                        {
                            throw;
                        }

                        // Skip individual entries whose attributes cannot be queried so the directory remains browsable.
                        continue;
                    }
                }

                string? symlinkTarget = null;
                if (resolveSymlinks && attr.Type == NfsType.Lnk)
                {
                    symlinkTarget = await SafeReadLinkAsync(childNfsPath, cancellationToken).ConfigureAwait(false);
                }

                entries.Add(MapNfsFattrToFileNode(
                    name: raw.Name,
                    virtualPath: childVirtualPath,
                    parentPath: normalized,
                    attr: attr,
                    fallbackFileId: raw.FileId,
                    symlinkTarget: symlinkTarget,
                    isRoot: false));
            }

            MarkConnected();
            return new DirectoryListingDto
            {
                Address = StorageAddress.CreatePosix(VolumeId, normalized),
                Entries = entries,
                ListedAtUtc = DateTimeOffset.UtcNow,
            };
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "listDirectory");
        }
    }

    public async Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        var isRoot = StoragePath.IsRootPosix(normalized);
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            var attr = await _session.GetItemAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            string? symlinkTarget = null;
            if (!isRoot && attr.Type == NfsType.Lnk)
            {
                symlinkTarget = await SafeReadLinkAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            }

            MarkConnected();
            return MapNfsFattrToFileNode(
                name: isRoot ? DisplayName : StoragePath.GetFileNamePosix(normalized),
                virtualPath: normalized,
                parentPath: StoragePath.GetParentPathPosix(normalized),
                attr: attr,
                fallbackFileId: attr.FileId,
                symlinkTarget: symlinkTarget,
                isRoot: isRoot);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "getNode");
        }
    }

    /// <summary>
    /// Resolves an NFS symbolic link via <c>READLINK</c> using POSIX component-by-component traversal
    /// (expanding intermediate symlinks before collapsing <c>..</c> segments, up to 8 expansions)
    /// and returns the resolved target path and <see cref="FileNodeDto"/> within the mounted export.
    /// </summary>
    public async Task<NfsResolvedSymlinkDto> ResolveSymlinkAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalizedLinkPath = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalizedLinkPath);

        if (StoragePath.IsRootPosix(normalizedLinkPath))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "NFS 挂载点根目录不是符号链接。",
                VolumeId,
                normalizedLinkPath);
        }

        try
        {
            var linkNfsPath = ToNfsRelativePath(normalizedLinkPath);
            var linkAttr = await _session.GetItemAttributesAsync(linkNfsPath, cancellationToken).ConfigureAwait(false);
            if (linkAttr.Type != NfsType.Lnk)
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"路径 '{normalizedLinkPath}' 不是符号链接。",
                    VolumeId,
                    normalizedLinkPath);
            }

            var firstRawTarget = await _session.ReadLinkAsync(linkNfsPath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(firstRawTarget))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidPath,
                    $"符号链接 '{normalizedLinkPath}' 的目标路径为空。",
                    VolumeId,
                    normalizedLinkPath);
            }

            var parentPath = StoragePath.GetParentPathPosix(normalizedLinkPath) ?? StoragePath.Root;
            var resolvedStack = parentPath == StoragePath.Root
                ? new List<string>()
                : parentPath[1..].Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

            var pendingSegments = new LinkedList<string>();
            var seenStates = new HashSet<(string SymlinkPath, string Remaining)>();
            seenStates.Add((normalizedLinkPath, string.Empty));
            var symlinkExpansions = 1;

            EnqueueSymlinkTarget(
                resolvedStack,
                pendingSegments,
                firstRawTarget,
                normalizedLinkPath,
                Config.ExportPath,
                VolumeId);

            NfsFattr? lastAttr = null;

            while (pendingSegments.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var segment = pendingSegments.First!.Value;
                pendingSegments.RemoveFirst();

                if (segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    if (resolvedStack.Count == 0)
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidPath,
                            $"符号链接目标 '{firstRawTarget}' 试图越过当前 NFS 导出根目录。",
                            VolumeId,
                            normalizedLinkPath);
                    }

                    resolvedStack.RemoveAt(resolvedStack.Count - 1);
                    lastAttr = null;
                    continue;
                }

                resolvedStack.Add(segment);
                var candidatePath = "/" + string.Join('/', resolvedStack);
                var candidateNfsPath = ToNfsRelativePath(candidatePath);
                var candidateAttr = await _session.GetItemAttributesAsync(candidateNfsPath, cancellationToken).ConfigureAwait(false);

                if (candidateAttr.Type == NfsType.Lnk)
                {
                    var remainingKey = pendingSegments.Count == 0
                        ? string.Empty
                        : string.Join('/', pendingSegments);

                    if (!seenStates.Add((candidatePath, remainingKey)))
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"检测到循环符号链接：'{normalizedLinkPath}' -> '{candidatePath}'。",
                            VolumeId,
                            normalizedLinkPath);
                    }

                    if (symlinkExpansions >= MaxSymlinkHops)
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"符号链接 '{normalizedLinkPath}' 嵌套层级超过上限（{MaxSymlinkHops} 层）。",
                            VolumeId,
                            normalizedLinkPath);
                    }

                    symlinkExpansions++;
                    // Step back to the symlink's parent directory before expanding its target.
                    resolvedStack.RemoveAt(resolvedStack.Count - 1);

                    var nextRawTarget = await _session.ReadLinkAsync(candidateNfsPath, cancellationToken).ConfigureAwait(false);
                    EnqueueSymlinkTarget(
                        resolvedStack,
                        pendingSegments,
                        nextRawTarget,
                        candidatePath,
                        Config.ExportPath,
                        VolumeId);

                    lastAttr = null;
                    continue;
                }

                if (pendingSegments.Count > 0 && candidateAttr.Type != NfsType.Dir)
                {
                    throw new StorageException(
                        StorageErrorCode.NotADirectory,
                        $"符号链接路径中的 '{candidatePath}' 不是目录。",
                        VolumeId,
                        candidatePath);
                }

                lastAttr = candidateAttr;
            }

            var finalVirtualPath = resolvedStack.Count == 0
                ? StoragePath.Root
                : "/" + string.Join('/', resolvedStack);

            var finalAttr = lastAttr
                ?? await _session.GetItemAttributesAsync(ToNfsRelativePath(finalVirtualPath), cancellationToken).ConfigureAwait(false);

            var targetIsRoot = StoragePath.IsRootPosix(finalVirtualPath);
            var targetNode = MapNfsFattrToFileNode(
                name: targetIsRoot ? DisplayName : StoragePath.GetFileNamePosix(finalVirtualPath),
                virtualPath: finalVirtualPath,
                parentPath: StoragePath.GetParentPathPosix(finalVirtualPath),
                attr: finalAttr,
                fallbackFileId: finalAttr.FileId,
                symlinkTarget: null,
                isRoot: targetIsRoot);

            MarkConnected();
            return new NfsResolvedSymlinkDto
            {
                VolumeId = VolumeId,
                LinkPath = normalizedLinkPath,
                RawTarget = firstRawTarget,
                TargetPath = finalVirtualPath,
                TargetNode = targetNode,
            };
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalizedLinkPath, "resolveSymlink");
        }
    }

    internal async Task<NfsAclDto> GetAclAsync(string path, CancellationToken ct)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);
        if (_session is not Nfs41Session v41)
            throw new StorageException(StorageErrorCode.UnsupportedOperation, "读取 NFSv4 ACL 需要 NFSv4.1 挂载。", VolumeId, normalized);
        try
        {
            return await v41.GetAclAsync(ToNfsRelativePath(normalized), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "getAcl");
        }
    }

    /// <summary>
    /// Updates POSIX permission bits via NFS <c>SETATTR</c> (<c>ChmodAsync</c> or <c>SetAttributesGuardedAsync</c>)
    /// and returns the refreshed server-side <see cref="FileNodeDto"/>.
    /// Blocked on read-only mounts before issuing any network RPC.
    /// </summary>
    public async Task<FileNodeDto> SetPosixModeAsync(
        string path,
        int posixMode,
        NfsTimestamp? guardCtime = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        if (Config.ReadOnly || Capabilities.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"NFS 存储卷 '{DisplayName}' 以只读模式挂载，禁止修改 POSIX 权限。",
                VolumeId,
                normalized);
        }

        if (posixMode is < 0 or > 0xFFF)
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"无效的 POSIX 权限位：{posixMode}（有效范围 0000-7777）。",
                VolumeId,
                normalized);
        }

        var nfsPath = ToNfsRelativePath(normalized);
        var modeBits = (uint)posixMode;

        try
        {
            if (guardCtime.HasValue)
            {
                var setAttrs = new NfsSetAttributes { Mode = modeBits };
                await _session.SetAttributesGuardedAsync(nfsPath, setAttrs, guardCtime.Value, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _session.ChmodAsync(nfsPath, modeBits, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "setPosixMode");
        }

        return await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<(string Name, ulong FileId, NfsFattr? Attr)>> ReadDirectoryEntriesAsync(
        string nfsPath,
        string virtualPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var plusEntries = await _session.ReadDirPlusAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            return plusEntries
                .Select(e => (e.Name, e.FileId, (NfsFattr?)e.Attr))
                .ToArray();
        }
        catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.NotSupp)
        {
            // Fall back to READDIR + GETATTR when the server disables READDIRPLUS.
        }
        catch (NotSupportedException)
        {
            // Fall back to READDIR + GETATTR when READDIRPLUS is unsupported.
        }

        return await ReadBasicDirectoryAsync(nfsPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<(string Name, ulong FileId, NfsFattr? Attr)>> ReadBasicDirectoryAsync(
        string nfsPath, CancellationToken cancellationToken)
    {
        var basicEntries = await _session.GetItemListAsync(nfsPath, cancellationToken).ConfigureAwait(false);
        return basicEntries
            .Select(e => (e.Name, e.FileId, (NfsFattr?)null))
            .ToArray();
    }

    private async Task<string?> SafeReadLinkAsync(string nfsPath, CancellationToken cancellationToken)
    {
        try
        {
            var target = await _session.ReadLinkAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrEmpty(target) ? null : target;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private FileNodeDto MapNfsFattrToFileNode(
        string name,
        string virtualPath,
        string? parentPath,
        NfsFattr attr,
        ulong fallbackFileId,
        string? symlinkTarget,
        bool isRoot)
    {
        var isDirectory = isRoot || attr.Type == NfsType.Dir;
        var isSymlink = !isRoot && attr.Type == NfsType.Lnk;
        var extension = isDirectory || isSymlink
            ? null
            : FileNodeClassification.ExtractExtension(name);

        var (kind, kindLabel) = isRoot
            ? (FileKind.Folder, $"{FileSystem} 挂载点")
            : ClassifyNfsEntry(name, attr.Type, extension);

        var language = isDirectory || isSymlink
            ? null
            : FileNodeClassification.DetectLanguage(name, extension);

        var modifiedAt = ExtractTimestamp(attr.MtimeTimestamp, attr.Mtime) ?? DateTimeOffset.UnixEpoch;
        var accessedAt = ExtractTimestamp(attr.AtimeTimestamp, attr.Atime);
        var changedAt = ExtractTimestamp(attr.CtimeTimestamp, attr.Ctime);
        var createdAt = changedAt ?? modifiedAt;

        var posixMode = (int)(attr.Mode & 0xFFFu);
        var uid = attr.Uid > int.MaxValue ? int.MaxValue : (int)attr.Uid;
        var gid = attr.Gid > int.MaxValue ? int.MaxValue : (int)attr.Gid;
        var inode = attr.FileId != 0 ? attr.FileId : fallbackFileId;
        var sizeBytes = isDirectory ? 0 : Math.Max(0, attr.Size);

        var address = StorageAddress.CreatePosix(VolumeId, virtualPath);
        var parentId = parentPath is null
            ? null
            : StorageAddress.CreatePosix(VolumeId, parentPath).ToPosixNodeId();

        return new FileNodeDto
        {
            Id = address.ToPosixNodeId(),
            ParentId = parentId,
            VolumeId = VolumeId,
            Path = virtualPath,
            ParentPath = parentPath,
            Name = name,
            Kind = kind,
            KindLabel = kindLabel,
            Extension = extension,
            SizeBytes = sizeBytes,
            ModifiedAt = modifiedAt,
            CreatedAt = createdAt,
            AccessedAt = accessedAt,
            ChangedAt = changedAt,
            IsHidden = !isRoot && IsHiddenPosixName(name),
            IsReadOnly = Config.ReadOnly,
            Language = language,
            SymlinkTarget = symlinkTarget,
            IsSymlink = isSymlink ? true : null,
            PosixMode = attr.Mode == uint.MaxValue ? null : posixMode,
            Uid = attr.Uid == uint.MaxValue ? null : uid,
            Gid = attr.Gid == uint.MaxValue ? null : gid,
            Inode = inode != 0 ? inode : null,
            IsRegularDriveEntry = attr.Type is NfsType.Dir or NfsType.Reg,
            NfsFileSystemId = attr.FileSystemId,
        };
    }

    internal static string ToNfsRelativePath(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath) || canonicalPath == StoragePath.Root)
        {
            return ".";
        }

        return canonicalPath.TrimStart('/');
    }

    private static void EnqueueSymlinkTarget(
        List<string> resolvedStack,
        LinkedList<string> pendingSegments,
        string rawTarget,
        string linkVirtualPath,
        string exportPath,
        string volumeId)
    {
        if (string.IsNullOrEmpty(rawTarget) || rawTarget.Contains('\0'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"符号链接目标路径无效：'{rawTarget}'。",
                volumeId,
                linkVirtualPath);
        }

        var normalizedExport = NfsConfigValidator.NormalizeExportPath(exportPath, volumeId);
        string fragmentToPrepend;

        if (rawTarget.StartsWith('/'))
        {
            if (normalizedExport == StoragePath.Root)
            {
                fragmentToPrepend = rawTarget;
            }
            else if (string.Equals(rawTarget, normalizedExport, StringComparison.Ordinal))
            {
                fragmentToPrepend = string.Empty;
            }
            else if (rawTarget.StartsWith(normalizedExport + "/", StringComparison.Ordinal))
            {
                fragmentToPrepend = rawTarget[(normalizedExport.Length + 1)..];
            }
            else
            {
                throw new StorageException(
                    StorageErrorCode.InvalidPath,
                    $"符号链接目标 '{rawTarget}' 超出当前 NFS 导出目录 '{normalizedExport}' 的访问范围。",
                    volumeId,
                    linkVirtualPath);
            }

            resolvedStack.Clear();
        }
        else
        {
            fragmentToPrepend = rawTarget;
        }

        var segments = fragmentToPrepend.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            pendingSegments.AddFirst(segments[i]);
        }
    }

    private static (FileKind Kind, string Label) ClassifyNfsEntry(
        string name,
        NfsType nfsType,
        string? ext) => nfsType switch
    {
        NfsType.Dir => (FileKind.Folder, "文件夹"),
        NfsType.Lnk => (FileKind.Symlink, "符号链接"),
        NfsType.Blk => (FileKind.Binary, "块设备"),
        NfsType.Chr => (FileKind.Binary, "字符设备"),
        NfsType.Sock => (FileKind.Binary, "Unix 套接字"),
        NfsType.Fifo => (FileKind.Binary, "命名管道 (FIFO)"),
        _ => FileNodeClassification.ClassifyEntry(name, isDirectory: false, isSymlink: false, isJunction: false, ext),
    };

    private static DateTimeOffset? ExtractTimestamp(NfsTimestamp? rawTimestamp, DateTime? fallbackDateTime)
    {
        if (rawTimestamp.HasValue)
        {
            try
            {
                var utc = rawTimestamp.Value.ToDateTimeUtc();
                return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
            }
            catch
            {
                // Fall back to DateTime property if raw timestamp is out of DateTime range.
            }
        }

        if (fallbackDateTime.HasValue)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(fallbackDateTime.Value, DateTimeKind.Utc));
        }

        return null;
    }

    private static bool IsHiddenPosixName(string name) =>
        name.Length > 1 && name[0] == '.';

    private const int MaxDeleteRecursionDepth = 128;
    private const int BoundedReadChunkSize = 64 * 1024;

    public async Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);
        EnsureWritable(normalized, "新建文件夹");

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "无法创建 NFS 挂载点根目录。",
                VolumeId,
                normalized);
        }

        if (options?.PosixMode is int requestedMode && (requestedMode < 0 || requestedMode > 0xFFF))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"无效的 POSIX 权限位：{requestedMode}（有效范围 0000-7777）。",
                VolumeId,
                normalized);
        }

        var createParents = options?.CreateParents ?? false;

        try
        {
            if (createParents)
            {
                await EnsureParentDirectoriesExistAsync(normalized, cancellationToken).ConfigureAwait(false);
            }

            var nfsPath = ToNfsRelativePath(normalized);
            var lookup = await _session.CreateDirectoryAsync(nfsPath, cancellationToken).ConfigureAwait(false);

            if (options?.PosixMode is int mode)
            {
                await _session.ChmodAsync(nfsPath, (uint)mode, cancellationToken).ConfigureAwait(false);
                return await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);
            }

            if (lookup?.Attr is not null)
            {
                MarkConnected();
                return MapNfsFattrToFileNode(
                    name: StoragePath.GetFileNamePosix(normalized),
                    virtualPath: normalized,
                    parentPath: StoragePath.GetParentPathPosix(normalized),
                    attr: lookup.Attr,
                    fallbackFileId: lookup.Attr.FileId,
                    symlinkTarget: null,
                    isRoot: false);
            }

            return await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "createDirectory");
        }
    }

    public async Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);
        EnsureWritable(normalized, "新建文件");

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "无法在 NFS 挂载点根目录路径创建文件。",
                VolumeId,
                normalized);
        }

        if (options?.PosixMode is int requestedMode && (requestedMode < 0 || requestedMode > 0xFFF))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"无效的 POSIX 权限位：{requestedMode}（有效范围 0000-7777）。",
                VolumeId,
                normalized);
        }

        var content = NewFileTemplates.GetContent(options, VolumeId, normalized);
        if (content.Length != 0 && _session is Nfs41Session)
        {
            using var stream = new MemoryStream(content, writable: false);
            await WriteFromStreamAsync(normalized, stream, new WriteFileOptions
            {
                Overwrite = false,
                ExpectedLength = content.Length,
                PosixMode = options?.PosixMode,
            }, cancellationToken).ConfigureAwait(false);
            return await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);
        }

        var overwrite = options?.Overwrite ?? false;
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            if (overwrite && _session is Nfs41Session v41)
            {
                var attr = await v41.CreateOrTruncateAsync(nfsPath, options?.PosixMode, cancellationToken).ConfigureAwait(false);
                return CreatedNode(attr);
            }

            var existingAttr = await TryGetAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            if (existingAttr is not null)
            {
                if (existingAttr.Type == NfsType.Dir)
                {
                    throw new StorageException(
                        StorageErrorCode.IsADirectory,
                        $"路径 '{normalized}' 已存在同名文件夹。",
                        VolumeId,
                        normalized);
                }

                if (!overwrite)
                {
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标文件 '{StoragePath.GetFileNamePosix(normalized)}' 已存在。",
                        VolumeId,
                        normalized);
                }
            }

            if (content.Length != 0 && _session is not INfsDriveWriter)
                throw new StorageException(StorageErrorCode.UnsupportedOperation,
                    "当前 NFS 会话不支持安全写入文件模板。", VolumeId, normalized);

            // NFSv3 uses guarded CREATE. Write only to its returned handle: a temporary
            // upload followed by RENAME could replace a file created after the lookup.
            var lookup = await _session.CreateFileAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            if (content.Length != 0)
            {
                if (lookup?.Handle is not { Length: > 0 } handle)
                    throw new StorageException(StorageErrorCode.IoError, "无法取得新建文件的句柄。", VolumeId, normalized);
                var writer = (INfsDriveWriter)_session;
                var offset = 0;
                while (offset < content.Length)
                {
                    var reply = await writer.WriteAsync(handle, (ulong)offset, content.AsMemory(offset), cancellationToken)
                        .ConfigureAwait(false);
                    if (reply.Count <= 0 || reply.Count > content.Length - offset || reply.WriteVerifier.Length != 8)
                        throw new StorageException(StorageErrorCode.IoError, "NFS 模板写入不完整。", VolumeId, normalized);
                    if (reply.Committed != NfsWriteStableHow.FileSync)
                    {
                        var commit = await writer.CommitAsync(nfsPath, (ulong)offset, (uint)reply.Count, cancellationToken)
                            .ConfigureAwait(false);
                        if (!reply.WriteVerifier.AsSpan().SequenceEqual(commit.WriteVerifier))
                            throw new StorageException(StorageErrorCode.IoError, "NFS 未确认模板写入。", VolumeId, normalized);
                    }
                    offset += reply.Count;
                }
                var current = await _session.OpenFileAsync(nfsPath, cancellationToken).ConfigureAwait(false);
                if (!handle.AsSpan().SequenceEqual(current.Handle))
                    throw new StorageException(StorageErrorCode.PathNotFound, "NFS 文件已变化，请刷新后重试。", VolumeId, normalized);
            }

            if (options?.PosixMode is int mode)
            {
                await _session.ChmodAsync(nfsPath, (uint)mode, cancellationToken).ConfigureAwait(false);
                return await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);
            }

            return content.Length == 0 && lookup?.Attr is { } created
                ? CreatedNode(created)
                : await GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);

            FileNodeDto CreatedNode(NfsFattr attr)
            {
                MarkConnected();
                return MapNfsFattrToFileNode(
                    name: StoragePath.GetFileNamePosix(normalized),
                    virtualPath: normalized,
                    parentPath: StoragePath.GetParentPathPosix(normalized),
                    attr: attr,
                    fallbackFileId: attr.FileId,
                    symlinkTarget: null,
                    isRoot: false);
            }
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "createFile");
        }
    }

    public async Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        var normalizedSource = StoragePath.NormalizePosix(sourcePath, VolumeId);
        var normalizedDest = StoragePath.NormalizePosix(destinationPath, VolumeId);
        EnsureMounted(normalizedSource);
        EnsureWritable(normalizedDest, "重命名或移动");

        if (StoragePath.IsRootPosix(normalizedSource) || StoragePath.IsRootPosix(normalizedDest))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "无法移动或重命名 NFS 挂载点根目录。",
                VolumeId,
                normalizedSource);
        }

        if (string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal))
        {
            return await GetNodeAsync(normalizedSource, cancellationToken).ConfigureAwait(false);
        }

        if (normalizedDest.StartsWith(normalizedSource + "/", StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"无法将文件夹 '{StoragePath.GetFileNamePosix(normalizedSource)}' 移动到其自身子目录中。",
                VolumeId,
                normalizedSource);
        }

        var sourceNfsPath = ToNfsRelativePath(normalizedSource);

        try
        {
            var sourceAttr = await _session.GetItemAttributesAsync(sourceNfsPath, cancellationToken).ConfigureAwait(false);
            var sourceIsDir = sourceAttr.Type == NfsType.Dir;

            var finalDestPath = normalizedDest;
            var finalDestNfsPath = ToNfsRelativePath(finalDestPath);
            var destAttr = await TryGetAttributesAsync(finalDestNfsPath, cancellationToken).ConfigureAwait(false);

            if (destAttr is not null)
            {
                switch (conflictResolution)
                {
                    case ConflictResolution.Fail:
                        throw new StorageException(
                            StorageErrorCode.AlreadyExists,
                            $"目标位置已存在同名项目 '{StoragePath.GetFileNamePosix(finalDestPath)}'。",
                            VolumeId,
                            finalDestPath);

                    case ConflictResolution.Skip:
                        return await GetNodeAsync(finalDestPath, cancellationToken).ConfigureAwait(false);

                    case ConflictResolution.KeepBoth:
                        finalDestPath = await GenerateUniqueSiblingPathAsync(finalDestPath, sourceIsDir, cancellationToken)
                            .ConfigureAwait(false);
                        finalDestNfsPath = ToNfsRelativePath(finalDestPath);
                        break;

                    case ConflictResolution.Overwrite:
                        var destIsDir = destAttr.Type == NfsType.Dir;
                        if (!sourceIsDir && destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.IsADirectory,
                                $"无法用文件覆盖现有文件夹 '{StoragePath.GetFileNamePosix(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsDir && !destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.NotADirectory,
                                $"无法用文件夹覆盖现有文件 '{StoragePath.GetFileNamePosix(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsDir && normalizedSource.StartsWith(finalDestPath + "/", StringComparison.Ordinal))
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将文件夹 '{StoragePath.GetFileNamePosix(normalizedSource)}' 覆盖移动到其祖先目录 '{StoragePath.GetFileNamePosix(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (destIsDir)
                        {
                            // NFSv3 RENAME cannot replace a non-empty directory; stage the existing
                            // destination at a temporary sibling so we can restore it if moving the source fails.
                            await MoveDirectoryWithOverwriteBackupAsync(
                                sourceNfsPath,
                                finalDestPath,
                                finalDestNfsPath,
                                cancellationToken).ConfigureAwait(false);
                            return await GetNodeAsync(finalDestPath, cancellationToken).ConfigureAwait(false);
                        }
                        break;

                    default:
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"不支持的冲突处理策略：'{conflictResolution}'。",
                            VolumeId,
                            finalDestPath);
                }
            }

            await _session.MoveAsync(sourceNfsPath, finalDestNfsPath, cancellationToken).ConfigureAwait(false);
            return await GetNodeAsync(finalDestPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalizedSource, "move");
        }
    }

    public async Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);
        EnsureWritable(normalized, "删除");

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "无法删除 NFS 挂载点根目录。",
                VolumeId,
                normalized);
        }

        if (options?.UseRecycleBin == true)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"NFS 存储卷 '{DisplayName}' 不支持系统回收站，请直接执行永久删除。",
                VolumeId,
                normalized);
        }

        var recursive = options?.Recursive ?? false;
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            var attr = await _session.GetItemAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            if (attr.Type != NfsType.Dir)
            {
                await _session.DeleteFileAsync(nfsPath, cancellationToken).ConfigureAwait(false);
                MarkConnected();
                return;
            }

            if (!recursive)
            {
                await _session.DeleteDirectoryAsync(nfsPath, recursive: false, cancellationToken).ConfigureAwait(false);
                MarkConnected();
                return;
            }

            await DeleteDirectoryRecursiveAsync(normalized, nfsPath, 0, cancellationToken).ConfigureAwait(false);
            MarkConnected();
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "delete");
        }
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
        OpenReadCoreAsync(path, null, cancellationToken);

    internal Task<Stream> OpenDriveReadAsync(FileNodeDto expected, CancellationToken cancellationToken) =>
        OpenReadCoreAsync(expected.Path, expected, cancellationToken);

    private async Task<Stream> OpenReadCoreAsync(string path, FileNodeDto? expected, CancellationToken cancellationToken)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "无法以文件流方式打开 NFS 挂载点根目录。",
                VolumeId,
                normalized);
        }

        var nfsPath = ToNfsRelativePath(normalized);
        try
        {
            var lookup = await _session.OpenFileAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            if (expected is not null &&
                (expected.Inode is null || lookup?.Attr?.Type != NfsType.Reg ||
                    lookup.Attr.FileSystemId != expected.NfsFileSystemId || lookup.Attr.FileId != expected.Inode))
            {
                throw new StorageException(StorageErrorCode.PathNotFound, "NFS 文件已变化，请刷新后重试。", VolumeId, normalized);
            }

            if (lookup?.Attr?.Type == NfsType.Dir)
            {
                throw new StorageException(
                    StorageErrorCode.IsADirectory,
                    $"路径 '{normalized}' 是目录，无法作为文件读取。",
                    VolumeId,
                    normalized);
            }

            if (lookup?.Handle is null || lookup.Handle.Length == 0)
            {
                throw new StorageException(
                    StorageErrorCode.IoError,
                    $"NFS 服务端未返回文件 '{normalized}' 的有效句柄。",
                    VolumeId,
                    normalized);
            }

            var length = Math.Max(0, lookup.Attr?.Size ?? 0);
            MarkConnected();
            return new NfsRangeReadStream(_session, lookup.Handle, length, VolumeId, normalized);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "openRead");
        }
    }

    public async Task<(byte[] Buffer, int BytesRead, bool Truncated)> ReadBoundedAsync(
        string path,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "无法预览 NFS 挂载点根目录内容。",
                VolumeId,
                normalized);
        }

        if (maxBytes <= 0)
        {
            return (Array.Empty<byte>(), 0, false);
        }

        var nfsPath = ToNfsRelativePath(normalized);
        try
        {
            var lookup = await _session.OpenFileAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            if (lookup?.Attr?.Type == NfsType.Dir)
            {
                throw new StorageException(
                    StorageErrorCode.IsADirectory,
                    $"路径 '{normalized}' 是目录，无法作为文本文件预览。",
                    VolumeId,
                    normalized);
            }

            if (lookup?.Handle is null || lookup.Handle.Length == 0)
            {
                throw new StorageException(
                    StorageErrorCode.IoError,
                    $"NFS 服务端未返回文件 '{normalized}' 的有效句柄。",
                    VolumeId,
                    normalized);
            }

            // Read up to maxBytes + 1 bytes via ReadAtAsync so truncation is detected accurately
            // without ever reading the full remote file into memory.
            var targetCapacity = maxBytes + 1;
            var buffer = new byte[targetCapacity];
            var totalRead = 0;

            while (totalRead < targetCapacity)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = targetCapacity - totalRead;
                var chunk = Math.Min(remaining, BoundedReadChunkSize);

                var (bytesRead, eof) = await _session.ReadAtAsync(
                    lookup.Handle,
                    (ulong)totalRead,
                    buffer,
                    totalRead,
                    chunk,
                    cancellationToken).ConfigureAwait(false);

                if (bytesRead <= 0)
                {
                    break;
                }

                totalRead += bytesRead;
                if (eof)
                {
                    break;
                }
            }

            var truncated = totalRead > maxBytes;
            var effectiveLength = truncated ? maxBytes : totalRead;
            MarkConnected();
            return (buffer, effectiveLength, truncated);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "readBounded");
        }
    }

    public async Task CopyToStreamAsync(
        string path,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "无法流式转发 NFS 挂载点根目录。",
                VolumeId,
                normalized);
        }

        var nfsPath = ToNfsRelativePath(normalized);
        try
        {
            await _session.ReadAsync(nfsPath, destination, cancellationToken).ConfigureAwait(false);
            MarkConnected();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "copyToStream");
        }
    }

    public async Task WriteFromStreamAsync(
        string path,
        Stream source,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = StoragePath.NormalizePosix(path, VolumeId);
        EnsureMounted(normalized);
        EnsureWritable(normalized, "写入");

        if (StoragePath.IsRootPosix(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "无法向 NFS 挂载点根目录写入文件流。",
                VolumeId,
                normalized);
        }

        var nfsPath = ToNfsRelativePath(normalized);
        var overwrite = options?.Overwrite ?? true;

        try
        {
            if (!overwrite)
            {
                var existing = await TryGetAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
                if (existing is not null)
                {
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标路径 '{normalized}' 已存在。",
                        VolumeId,
                        normalized);
                }
            }

            if (_session is Nfs41Session v41)
            {
                await v41.PublishAsync(nfsPath, source, options ?? new WriteFileOptions(), cancellationToken).ConfigureAwait(false);
                if (options?.PosixMode is int mode41)
                    await v41.ChmodAsync(nfsPath, (uint)mode41, cancellationToken).ConfigureAwait(false);
                MarkConnected();
                return;
            }

            // WriteSafely may consume part or all of the stream before reporting NotSupp.
            // Only fall back if the original payload can be replayed from its starting offset.
            long? start = source.CanSeek ? source.Position : null;
            try
            {
                await _session.WriteSafelyAsync(nfsPath, source, cancellationToken).ConfigureAwait(false);
            }
            catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.NotSupp && start.HasValue)
            {
                source.Position = start.Value;
                await _session.WriteAsync(nfsPath, source, cancellationToken).ConfigureAwait(false);
            }

            // Guarantee NFSv3 COMMIT so unstable writes are flushed to server stable storage.
            try
            {
                await _session.CommitAsync(nfsPath, 0, 0, cancellationToken).ConfigureAwait(false);
            }
            catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.NotSupp)
            {
                // Some NFS servers do not implement COMMIT or write synchronously by default.
            }

            if (options?.PosixMode is int mode)
            {
                var maskedMode = (uint)(mode & 0x0FFF);
                await _session.ChmodAsync(nfsPath, maskedMode, cancellationToken).ConfigureAwait(false);
            }

            MarkConnected();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw HandleNfsFailure(ex, normalized, "writeFromStream");
        }
    }

    private void EnsureWritable(string path, string operationName)
    {
        if (Config.ReadOnly || Capabilities.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"NFS 存储卷 '{DisplayName}' 以只读模式挂载，禁止执行{operationName}操作。",
                VolumeId,
                path);
        }
    }

    private async Task<NfsFattr?> TryGetAttributesAsync(string nfsPath, CancellationToken cancellationToken)
    {
        try
        {
            return await _session.GetItemAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
        }
        catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.NoEnt)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task EnsureParentDirectoriesExistAsync(string normalizedTargetPath, CancellationToken cancellationToken)
    {
        var parentPath = StoragePath.GetParentPathPosix(normalizedTargetPath);
        if (parentPath is null || StoragePath.IsRootPosix(parentPath))
        {
            return;
        }

        var segments = parentPath[1..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = StoragePath.Root;

        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = StoragePath.CombinePosix(current, segment);
            var currentNfs = ToNfsRelativePath(current);
            var existing = await TryGetAttributesAsync(currentNfs, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.Type != NfsType.Dir)
                {
                    throw new StorageException(
                        StorageErrorCode.NotADirectory,
                        $"父路径 '{current}' 已存在且不是目录。",
                        VolumeId,
                        current);
                }

                continue;
            }

            try
            {
                await _session.CreateDirectoryAsync(currentNfs, cancellationToken).ConfigureAwait(false);
            }
            catch (NfsException nfsEx) when (nfsEx.Status == NfsV3Status.Exist)
            {
                var raceAttr = await _session.GetItemAttributesAsync(currentNfs, cancellationToken).ConfigureAwait(false);
                if (raceAttr.Type != NfsType.Dir)
                {
                    throw new StorageException(
                        StorageErrorCode.NotADirectory,
                        $"父路径 '{current}' 已存在且不是目录。",
                        VolumeId,
                        current);
                }
            }
        }
    }

    private async Task<string> GenerateUniqueSiblingPathAsync(
        string desiredVirtualPath,
        bool isDirectory,
        CancellationToken cancellationToken)
    {
        var parentPath = StoragePath.GetParentPathPosix(desiredVirtualPath) ?? StoragePath.Root;
        var fileName = StoragePath.GetFileNamePosix(desiredVirtualPath);

        string stem;
        string extension;
        if (isDirectory)
        {
            stem = fileName;
            extension = string.Empty;
        }
        else
        {
            var dotIndex = fileName.LastIndexOf('.');
            if (dotIndex > 0)
            {
                stem = fileName[..dotIndex];
                extension = fileName[dotIndex..];
            }
            else
            {
                stem = fileName;
                extension = string.Empty;
            }
        }

        for (var index = 2; index <= 1000; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateName = $"{stem} ({index}){extension}";
            var candidatePath = StoragePath.CombinePosix(parentPath, candidateName);
            var existing = await TryGetAttributesAsync(ToNfsRelativePath(candidatePath), cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                return candidatePath;
            }
        }

        throw new StorageException(
            StorageErrorCode.AlreadyExists,
            $"无法为 '{fileName}' 生成可用的唯一名称。",
            VolumeId,
            desiredVirtualPath);
    }

    private async Task MoveDirectoryWithOverwriteBackupAsync(
        string sourceNfsPath,
        string destVirtualPath,
        string destNfsPath,
        CancellationToken cancellationToken)
    {
        var destParentPath = StoragePath.GetParentPathPosix(destVirtualPath) ?? StoragePath.Root;
        string? backupVirtualPath = null;
        string? backupNfsPath = null;

        for (var attempt = 0; attempt < 16; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidateName = $".filer-move-backup-{Guid.NewGuid():N}";
            var candidateVirtual = StoragePath.CombinePosix(destParentPath, candidateName);
            var candidateNfs = ToNfsRelativePath(candidateVirtual);
            if (await TryGetAttributesAsync(candidateNfs, cancellationToken).ConfigureAwait(false) is null)
            {
                backupVirtualPath = candidateVirtual;
                backupNfsPath = candidateNfs;
                break;
            }
        }

        if (backupVirtualPath is null || backupNfsPath is null)
        {
            throw new StorageException(
                StorageErrorCode.IoError,
                $"无法为目标文件夹 '{StoragePath.GetFileNamePosix(destVirtualPath)}' 创建临时备份路径。",
                VolumeId,
                destVirtualPath);
        }

        await _session.MoveAsync(destNfsPath, backupNfsPath, cancellationToken).ConfigureAwait(false);

        try
        {
            await _session.MoveAsync(sourceNfsPath, destNfsPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                // Best-effort rollback so the original destination directory is never lost on move failure.
                await _session.MoveAsync(backupNfsPath, destNfsPath, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the primary move exception.
            }

            throw;
        }

        try
        {
            await DeleteDirectoryRecursiveAsync(backupVirtualPath, backupNfsPath, 0, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Source move has already succeeded; ignore best-effort backup cleanup failures.
        }
    }

    private async Task DeleteDirectoryRecursiveAsync(
        string virtualPath,
        string nfsPath,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (depth > MaxDeleteRecursionDepth)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"目录 '{virtualPath}' 递归删除深度超过上限（{MaxDeleteRecursionDepth} 层）。",
                VolumeId,
                virtualPath);
        }

        var rawEntries = await ReadDirectoryEntriesAsync(nfsPath, virtualPath, cancellationToken).ConfigureAwait(false);
        foreach (var raw in rawEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(raw.Name) || raw.Name is "." or ".." || raw.Name.Contains('/'))
            {
                continue;
            }

            var childVirtualPath = StoragePath.CombinePosix(virtualPath, raw.Name);
            var childNfsPath = ToNfsRelativePath(childVirtualPath);
            var childAttr = raw.Attr ?? await _session.GetItemAttributesAsync(childNfsPath, cancellationToken).ConfigureAwait(false);

            // Never follow symlinks when recursively deleting: remove the link entry itself.
            if (childAttr.Type == NfsType.Dir)
            {
                await DeleteDirectoryRecursiveAsync(childVirtualPath, childNfsPath, depth + 1, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _session.DeleteFileAsync(childNfsPath, cancellationToken).ConfigureAwait(false);
            }
        }

        await _session.DeleteDirectoryAsync(nfsPath, recursive: false, cancellationToken).ConfigureAwait(false);
    }

    public Task<Stream> OpenWriteAsync(
        string path,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程流式写入能力将在后续 M4 任务 (#12) 中接入。",
            VolumeId,
            normalized);
    }

    /// <summary>
    /// Safely unmounts the export via <see cref="INfsClientSession.UnMountDeviceAsync"/> and always
    /// disposes the underlying TCP session even if the server-side UMNT RPC fails.
    /// </summary>
    public async Task UnmountAndDisposeAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _unmounted, 1) != 0)
        {
            return;
        }

        // Never cancel waiting for the lifecycle gate once teardown has been claimed,
        // otherwise the session would be leaked while _unmounted is already set.
        await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            try
            {
                if (_session.IsMounted)
                {
                    await _session.UnMountDeviceAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await UnmountAndDisposeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort teardown during disposal; underlying socket is still disposed in finally.
        }
    }

    private StorageVolumeDto BuildVolumeDto(NfsVolumeStatDto? stat)
    {
        VolumeConnectionState connectionState;
        string? connectionError;
        DateTimeOffset lastCheckedAtUtc;
        lock (_stateGate)
        {
            connectionState = _connectionState;
            connectionError = _connectionError;
            lastCheckedAtUtc = _lastCheckedAtUtc;
        }

        var volume = new StorageVolumeDto
        {
            Id = VolumeId,
            Name = DisplayName,
            Subtitle = $"{Config.Host}:{Config.ExportPath}",
            Category = StorageCategory.Nfs,
            RootFolderId = StorageAddress.Root(VolumeId).ToNodeId(),
            RootPath = StoragePath.Root,
            Mounted = IsMounted,
            ReadOnly = Config.ReadOnly,
            UsedBytes = stat?.UsedBytes ?? 0,
            TotalBytes = stat?.TotalBytes ?? 0,
            FileSystem = "NFSv3",
            DriveLetter = MappedDriveLetter,
            NfsConfig = Config,
            Capabilities = Capabilities,
            ConnectionState = connectionState,
            ConnectionError = connectionError,
            LastCheckedAtUtc = lastCheckedAtUtc,
        };

        // Direct mounts can use the same host and export as a v3 mount or another TCP endpoint.
        if (Config.Protocol != NfsConfigValidator.Protocol41) return volume;
        return volume with
        {
            FileSystem = FileSystem,
            Subtitle = $"{Config.Host}:{Config.Port}{Config.ExportPath}",
            // A lost fore channel retires the session, not this registered mount. The
            // sidebar must request reconnect rather than registering the same ID again.
            Mounted = Volatile.Read(ref _unmounted) == 0,
            ConnectionState = connectionState == VolumeConnectionState.Connected && !_session.IsConnected
                ? VolumeConnectionState.Disconnected
                : connectionState,
        };
    }

    private void EnsureMounted(string path)
    {
        if (!IsMounted)
        {
            var ex = new StorageException(
                StorageErrorCode.VolumeNotMounted,
                $"NFS 存储卷「{DisplayName}」当前未挂载或连接已断开，请在侧边栏点击一键重连。",
                VolumeId,
                path,
                retryable: true);
            if (Volatile.Read(ref _unmounted) == 0)
            {
                MarkDisconnected(ex);
            }

            throw ex;
        }
    }

    internal static NfsVolumeStatDto ConvertFileSystemStat(string volumeId, NfsFileSystemStat rawStat)
    {
        var totalBytes = ClampToInt64(rawStat.TotalBytes);
        var freeBytes = ClampToInt64(rawStat.FreeBytes);
        var availableBytes = ClampToInt64(rawStat.AvailableBytes);
        var usedBytes = rawStat.TotalBytes >= rawStat.FreeBytes
            ? ClampToInt64(rawStat.TotalBytes - rawStat.FreeBytes)
            : 0;

        return new NfsVolumeStatDto
        {
            VolumeId = volumeId,
            TotalBytes = totalBytes,
            FreeBytes = freeBytes,
            AvailableBytes = availableBytes,
            UsedBytes = usedBytes,
            TotalFiles = ClampToInt64(rawStat.TotalFiles),
            FreeFiles = ClampToInt64(rawStat.FreeFiles),
            AvailableFiles = ClampToInt64(rawStat.AvailableFiles),
        };
    }

    private static long ClampToInt64(ulong value) =>
        value > long.MaxValue ? long.MaxValue : (long)value;
}
