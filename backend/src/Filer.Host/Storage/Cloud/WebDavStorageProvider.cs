using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Storage.Cloud;

/// <summary>
/// <see cref="IStorageProvider"/> implementation for standard WebDAV (RFC 4918) servers,
/// enabling direct mounting of AList/OpenList (aggregating Baidu Netdisk, AliyunDrive, OneDrive, etc.),
/// Jianguoyun, Nextcloud, OwnCloud, and NAS WebDAV endpoints.
/// </summary>
public sealed class WebDavStorageProvider
    : ICloudStorageProvider,
      IBoundedReadStorageProvider,
      IStreamForwardStorageProvider,
      IStreamSinkStorageProvider
{
    private readonly WebDavClient _client;
    private readonly ILogger<WebDavStorageProvider> _logger;
    private readonly string _remoteRoot;
    private readonly object _stateGate = new();

    private CloudMountConfigDto _config;
    private long _totalBytes;
    private long _usedBytes;
    private VolumeConnectionState _connectionState = VolumeConnectionState.Connected;
    private string? _lastConnectionError;
    private DateTimeOffset _lastCheckedAtUtc = DateTimeOffset.UtcNow;
    private bool _disposed;

    public string VolumeId { get; }
    public string ProviderId => CloudProviderIds.WebDAV;
    public string DisplayName { get; }
    public string CredentialKey { get; }
    public StorageCategory Category => StorageCategory.Cloud;
    public StorageCapabilities Capabilities { get; }

    public CloudMountConfigDto Config
    {
        get
        {
            lock (_stateGate)
            {
                return _config;
            }
        }
    }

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

    public string? LastConnectionError
    {
        get
        {
            lock (_stateGate)
            {
                return _lastConnectionError;
            }
        }
    }

    public event EventHandler<CloudConnectionStateChangedEventDto>? ConnectionStateChanged;

    internal WebDavStorageProvider(
        string volumeId,
        string displayName,
        string credentialKey,
        CloudMountConfigDto config,
        WebDavClient client,
        long totalBytes,
        long usedBytes,
        ILogger<WebDavStorageProvider>? logger = null,
        ManagedDavWriteAccess? managedAccess = null)
    {
        VolumeId = StoragePath.ValidateVolumeId(volumeId);
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "WebDAV 云盘" : displayName.Trim();
        CredentialKey = credentialKey;
        _config = config;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _totalBytes = Math.Max(0, totalBytes);
        _usedBytes = Math.Max(0, usedBytes);
        _remoteRoot = StoragePath.Normalize(config.BucketOrRoot);
        _logger = logger ?? NullLogger<WebDavStorageProvider>.Instance;

        ManagedDavWriteAccess? access = credentialKey != CloudWebDavGatewayService.ManagedCredentialKey
            ? null : config.ReadOnly ? ManagedDavWriteAccess.ReadOnly : managedAccess ?? ManagedDavWriteAccess.Unverified;
        var readOnly = config.ReadOnly || access is ManagedDavWriteAccess.Unverified or ManagedDavWriteAccess.ReadOnly;
        Capabilities = new StorageCapabilities
        {
            SupportsPosixMode = false,
            SupportsRecycleBin = false,
            SupportsSymlinks = false,
            SupportsDirectoryWatch = false,
            SupportsStreamingRead = true,
            ManagedDavAccess = access,
            SupportsStreamingWrite = !readOnly,
            SupportsCaseSensitiveNames = true,
            IsReadOnly = readOnly,
        };
    }

    public StorageVolumeDto ToVolumeDtoSnapshot()
    {
        CloudMountConfigDto config;
        long totalBytes;
        long usedBytes;
        VolumeConnectionState state;
        string? error;
        DateTimeOffset checkedAt;

        lock (_stateGate)
        {
            config = _config;
            totalBytes = _totalBytes;
            usedBytes = _usedBytes;
            state = _connectionState;
            error = _lastConnectionError;
            checkedAt = _lastCheckedAtUtc;
        }

        var hostLabel = Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri)
            ? uri.Authority
            : config.Endpoint;
        var subtitle = !string.IsNullOrWhiteSpace(config.Account)
            ? $"{config.Account}@{hostLabel}"
            : hostLabel;
        var managed = CredentialKey == CloudWebDavGatewayService.ManagedCredentialKey;

        return new StorageVolumeDto
        {
            Id = VolumeId,
            Name = DisplayName,
            Subtitle = managed ? config.SyncMode : subtitle,
            Category = StorageCategory.Cloud,
            RootFolderId = StorageAddress.Create(VolumeId, StoragePath.Root).ToNodeId(),
            RootPath = StoragePath.Root,
            Mounted = true,
            ReadOnly = Capabilities.IsReadOnly,
            UsedBytes = usedBytes,
            TotalBytes = totalBytes,
            FileSystem = managed ? "云盘" : "WebDAV (RFC 4918)",
            CloudConfig = config,
            Capabilities = Capabilities,
            ConnectionState = state,
            ConnectionError = error,
            LastCheckedAtUtc = checkedAt,
        };
    }

    public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return Task.FromResult(ToVolumeDtoSnapshot());
    }

    public Task<StorageVolumeDto> RefreshQuotaAsync(CancellationToken cancellationToken = default) =>
        RefreshRootAsync(cancellationToken, verifyListing: false);

    internal void ReportConnectionFailure(StorageException error) =>
        SetConnectionState(VolumeConnectionState.Disconnected, error.Message, error.ErrorCode.ToString());

    internal Task<StorageVolumeDto> VerifyRootListingAsync(CancellationToken cancellationToken) =>
        RefreshRootAsync(cancellationToken, verifyListing: true);

    private async Task<StorageVolumeDto> RefreshRootAsync(CancellationToken cancellationToken, bool verifyListing)
    {
        ThrowIfDisposed();
        try
        {
            var (self, _) = await _client.ProbeRootAsync(_remoteRoot, cancellationToken, verifyListing).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var (total, used) = ComputeQuota(self);
            lock (_stateGate)
            {
                _totalBytes = total;
                _usedBytes = used;
                _lastCheckedAtUtc = DateTimeOffset.UtcNow;
            }

            if (verifyListing || CredentialKey != CloudWebDavGatewayService.ManagedCredentialKey)
                SetConnectionState(VolumeConnectionState.Connected, null, null);
            return ToVolumeDtoSnapshot();
        }
        catch (StorageException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (verifyListing || ex.ErrorCode is StorageErrorCode.NetworkUnreachable or StorageErrorCode.NetworkTimeout or StorageErrorCode.PermissionDenied)
            {
                ReportConnectionFailure(ex);
            }

            throw;
        }
    }

    public async Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var normalizedVirtual = StoragePath.Normalize(path);
        var remoteDir = ToRemotePath(normalizedVirtual);

        var entries = await _client.ListDirectoryAsync(
            remoteDir,
            strict: options?.StrictAttributes == true,
            cancellationToken).ConfigureAwait(false);
        SetConnectionState(VolumeConnectionState.Connected, null, null);

        var includeHidden = options?.IncludeHidden ?? true;
        var nodes = new List<FileNodeDto>(entries.Count);

        foreach (var entry in entries)
        {
            var name = entry.Name;
            if (string.IsNullOrWhiteSpace(name) || name == "/")
            {
                continue;
            }

            var isHidden = name.StartsWith(".", StringComparison.Ordinal);
            if (!includeHidden && isHidden)
            {
                continue;
            }

            var childVirtual = StoragePath.Combine(normalizedVirtual, name);
            nodes.Add(MapToFileNode(entry, childVirtual, normalizedVirtual));
        }

        return new DirectoryListingDto
        {
            Address = StorageAddress.Create(VolumeId, normalizedVirtual),
            Entries = nodes,
            ListedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    public async Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var normalizedVirtual = StoragePath.Normalize(path);

        if (StoragePath.IsRoot(normalizedVirtual))
        {
            var now = DateTimeOffset.UtcNow;
            return new FileNodeDto
            {
                Id = StorageAddress.Create(VolumeId, StoragePath.Root).ToNodeId(),
                ParentId = null,
                VolumeId = VolumeId,
                Path = StoragePath.Root,
                ParentPath = null,
                Name = DisplayName,
                Kind = FileKind.Folder,
                KindLabel = "WebDAV 根目录",
                SizeBytes = 0,
                ModifiedAt = now,
                CreatedAt = now,
                CloudStatus = ResolveCloudStatus(),
            };
        }

        var entry = await _client.TryGetEntryAsync(ToRemotePath(normalizedVirtual), cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到路径 '{normalizedVirtual}'。",
                VolumeId,
                normalizedVirtual);
        }

        var parentVirtual = StoragePath.GetParentPath(normalizedVirtual) ?? StoragePath.Root;
        return MapToFileNode(entry, normalizedVirtual, parentVirtual);
    }

    public async Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(path);

        var normalizedVirtual = StoragePath.Normalize(path);
        if (StoragePath.IsRoot(normalizedVirtual))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "不能创建 WebDAV 根目录。",
                VolumeId,
                normalizedVirtual);
        }

        if (options?.CreateParents == true)
        {
            var segments = StoragePath.GetSegments(normalizedVirtual);
            var current = StoragePath.Root;
            for (var i = 0; i < segments.Count - 1; i++)
            {
                current = StoragePath.Combine(current, segments[i]);
                var existing = await _client.TryGetEntryAsync(ToRemotePath(current), cancellationToken)
                    .ConfigureAwait(false);
                if (existing is null)
                {
                    try
                    {
                        await _client.CreateDirectoryAsync(ToRemotePath(current), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.AlreadyExists)
                    {
                    }
                }
            }
        }

        await _client.CreateDirectoryAsync(ToRemotePath(normalizedVirtual), cancellationToken)
            .ConfigureAwait(false);

        return await GetNodeAsync(normalizedVirtual, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(path);

        var normalizedVirtual = StoragePath.Normalize(path);
        var overwrite = options?.Overwrite ?? false;
        if (!overwrite)
        {
            var existing = await _client.TryGetEntryAsync(ToRemotePath(normalizedVirtual), cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"目标文件 '{normalizedVirtual}' 已存在。",
                    VolumeId,
                    normalizedVirtual);
            }
        }

        var content = NewFileTemplates.GetContent(options, VolumeId, normalizedVirtual);
        using var stream = new MemoryStream(content, writable: false);
        await _client.PutStreamAsync(ToRemotePath(normalizedVirtual), stream, overwrite, expectedLength: content.Length, cancellationToken)
            .ConfigureAwait(false);

        return await GetNodeAsync(normalizedVirtual, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(destinationPath, requiresManage: true);

        var normalizedSource = StoragePath.Normalize(sourcePath);
        var normalizedDest = StoragePath.Normalize(destinationPath);

        if (string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal))
        {
            return await GetNodeAsync(normalizedSource, cancellationToken).ConfigureAwait(false);
        }

        var sourceEntry = await _client.TryGetEntryAsync(ToRemotePath(normalizedSource), cancellationToken)
            .ConfigureAwait(false);
        if (sourceEntry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到源路径 '{normalizedSource}'。",
                VolumeId,
                normalizedSource);
        }

        var effectiveDest = normalizedDest;
        var existingDest = await _client.TryGetEntryAsync(ToRemotePath(normalizedDest), cancellationToken)
            .ConfigureAwait(false);
        if (existingDest is not null)
        {
            switch (conflictResolution)
            {
                case ConflictResolution.Fail:
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标位置已存在同名项目 '{StoragePath.GetFileName(normalizedDest)}'。",
                        VolumeId,
                        normalizedDest);
                case ConflictResolution.Skip:
                    var destParent = StoragePath.GetParentPath(normalizedDest) ?? StoragePath.Root;
                    return MapToFileNode(existingDest, normalizedDest, destParent);
                case ConflictResolution.KeepBoth:
                    effectiveDest = await ResolveUniqueDestinationPathAsync(normalizedDest, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case ConflictResolution.Overwrite:
                    ValidateOverwriteCompatibility(sourceEntry, existingDest, normalizedDest);
                    break;
            }
        }

        var overwrite = conflictResolution == ConflictResolution.Overwrite;
        await _client.MoveAsync(
            ToRemotePath(normalizedSource),
            ToRemotePath(effectiveDest),
            overwrite: overwrite,
            isDirectory: sourceEntry.IsCollection,
            cancellationToken).ConfigureAwait(false);

        return await GetNodeAsync(effectiveDest, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FileNodeDto> CopyAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(destinationPath, requiresManage: true);

        var normalizedSource = StoragePath.Normalize(sourcePath);
        var normalizedDest = StoragePath.Normalize(destinationPath);

        var sourceEntry = await _client.TryGetEntryAsync(ToRemotePath(normalizedSource), cancellationToken)
            .ConfigureAwait(false);
        if (sourceEntry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到源路径 '{normalizedSource}'。",
                VolumeId,
                normalizedSource);
        }

        var effectiveDest = normalizedDest;
        var existingDest = await _client.TryGetEntryAsync(ToRemotePath(normalizedDest), cancellationToken)
            .ConfigureAwait(false);
        if (existingDest is not null)
        {
            switch (conflictResolution)
            {
                case ConflictResolution.Fail:
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标位置已存在同名项目 '{StoragePath.GetFileName(normalizedDest)}'。",
                        VolumeId,
                        normalizedDest);
                case ConflictResolution.Skip:
                    var destParent = StoragePath.GetParentPath(normalizedDest) ?? StoragePath.Root;
                    return MapToFileNode(existingDest, normalizedDest, destParent);
                case ConflictResolution.KeepBoth:
                    effectiveDest = await ResolveUniqueDestinationPathAsync(normalizedDest, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case ConflictResolution.Overwrite:
                    if (string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal))
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"无法将 '{StoragePath.GetFileName(normalizedSource)}' 覆盖复制到自身。",
                            VolumeId,
                            normalizedDest);
                    }

                    ValidateOverwriteCompatibility(sourceEntry, existingDest, normalizedDest);
                    break;
            }
        }

        var overwrite = conflictResolution == ConflictResolution.Overwrite;
        await _client.CopyAsync(
            ToRemotePath(normalizedSource),
            ToRemotePath(effectiveDest),
            overwrite: overwrite,
            isDirectory: sourceEntry.IsCollection,
            cancellationToken).ConfigureAwait(false);

        return await GetNodeAsync(effectiveDest, cancellationToken).ConfigureAwait(false);
    }

    private void ValidateOverwriteCompatibility(
        WebDavResourceEntry sourceEntry,
        WebDavResourceEntry existingDest,
        string normalizedDest)
    {
        if (!sourceEntry.IsCollection && existingDest.IsCollection)
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                $"无法用文件覆盖现有文件夹 '{StoragePath.GetFileName(normalizedDest)}'。",
                VolumeId,
                normalizedDest);
        }

        if (sourceEntry.IsCollection && !existingDest.IsCollection)
        {
            throw new StorageException(
                StorageErrorCode.NotADirectory,
                $"无法用文件夹覆盖现有文件 '{StoragePath.GetFileName(normalizedDest)}'。",
                VolumeId,
                normalizedDest);
        }
    }

    public async Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(path, requiresManage: true);

        var normalizedVirtual = StoragePath.Normalize(path);
        var remotePath = ToRemotePath(normalizedVirtual);
        var entry = await _client.TryGetEntryAsync(remotePath, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到路径 '{normalizedVirtual}'。",
                VolumeId,
                normalizedVirtual);
        }

        if (entry.IsCollection && options?.Recursive != true)
        {
            var children = await _client.ListDirectoryAsync(remotePath, strict: true, cancellationToken)
                .ConfigureAwait(false);
            if (children.Count > 0)
            {
                throw new StorageException(
                    StorageErrorCode.DirectoryNotEmpty,
                    $"目录 '{normalizedVirtual}' 非空，无法执行非递归删除。",
                    VolumeId,
                    normalizedVirtual);
            }
        }

        await _client.DeleteAsync(remotePath, entry.IsCollection, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var normalizedVirtual = StoragePath.Normalize(path);
        var remotePath = ToRemotePath(normalizedVirtual);
        var entry = await _client.TryGetEntryAsync(remotePath, cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到路径 '{normalizedVirtual}'。",
                VolumeId,
                normalizedVirtual);
        }

        if (entry.IsCollection)
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                $"路径 '{normalizedVirtual}' 是目录，无法作为文件读取。",
                VolumeId,
                normalizedVirtual);
        }

        if (entry.HasKnownSize)
        {
            return new WebDavRangeReadStream(_client, remotePath, entry.SizeBytes);
        }

        return await _client.OpenGetStreamAsync(remotePath, null, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<(byte[] Buffer, int BytesRead, bool Truncated)> ReadBoundedAsync(
        string path,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var normalizedVirtual = StoragePath.Normalize(path);
        var entry = await _client.TryGetEntryAsync(ToRemotePath(normalizedVirtual), cancellationToken)
            .ConfigureAwait(false);
        if (entry is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 中找不到路径 '{normalizedVirtual}'。",
                VolumeId,
                normalizedVirtual);
        }

        if (entry.IsCollection)
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                $"路径 '{normalizedVirtual}' 是目录，无法读取预览内容。",
                VolumeId,
                normalizedVirtual);
        }

        if (entry.HasKnownSize && entry.SizeBytes == 0)
        {
            return (Array.Empty<byte>(), 0, false);
        }

        await using var stream = await _client
            .OpenGetStreamAsync(ToRemotePath(normalizedVirtual), rangeStart: 0, rangeEnd: maxBytes, cancellationToken)
            .ConfigureAwait(false);

        var buffer = new byte[maxBytes + 1];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream
                .ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        var truncated = totalRead > maxBytes || (entry.HasKnownSize && entry.SizeBytes > maxBytes);
        var effectiveLength = Math.Min(totalRead, maxBytes);
        return (buffer, effectiveLength, truncated);
    }

    public async Task CopyToStreamAsync(
        string path,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var source = await OpenReadAsync(path, cancellationToken).ConfigureAwait(false);
        await source.CopyToAsync(destination, 64 * 1024, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteFromStreamAsync(
        string path,
        Stream source,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(path);
        ArgumentNullException.ThrowIfNull(source);

        var normalizedVirtual = StoragePath.Normalize(path);
        var overwrite = options?.Overwrite ?? true;
        if (!overwrite)
        {
            var existing = await _client.TryGetEntryAsync(ToRemotePath(normalizedVirtual), cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"目标文件 '{normalizedVirtual}' 已存在。",
                    VolumeId,
                    normalizedVirtual);
            }
        }

        await _client.PutStreamAsync(
            ToRemotePath(normalizedVirtual),
            source,
            overwrite: overwrite,
            expectedLength: options?.ExpectedLength,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<Stream> OpenWriteAsync(
        string path,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureWritable(path);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedVirtual = StoragePath.Normalize(path);
        Stream writeStream = new DeferredUploadStream(
            (tempStream, ct) => WriteFromStreamAsync(normalizedVirtual, tempStream, options, ct));
        return Task.FromResult(writeStream);
    }

    private string ToRemotePath(string normalizedVirtualPath)
    {
        if (StoragePath.IsRoot(_remoteRoot))
        {
            return normalizedVirtualPath;
        }

        if (StoragePath.IsRoot(normalizedVirtualPath))
        {
            return _remoteRoot;
        }

        return $"{_remoteRoot}{normalizedVirtualPath}";
    }

    private async Task<string> ResolveUniqueDestinationPathAsync(string normalizedDest, CancellationToken cancellationToken)
    {
        var parent = StoragePath.GetParentPath(normalizedDest) ?? StoragePath.Root;
        var fileName = StoragePath.GetFileName(normalizedDest);
        var ext = Path.GetExtension(fileName);
        var stem = string.IsNullOrEmpty(ext) ? fileName : fileName[..^ext.Length];

        for (var i = 1; i <= 1000; i++)
        {
            var candidateName = $"{stem} ({i}){ext}";
            var candidatePath = StoragePath.Combine(parent, candidateName);
            var existing = await _client.TryGetEntryAsync(ToRemotePath(candidatePath), cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                return candidatePath;
            }
        }

        throw new StorageException(
            StorageErrorCode.AlreadyExists,
            $"无法为 '{fileName}' 生成唯一文件名。",
            VolumeId,
            normalizedDest);
    }

    private FileNodeDto MapToFileNode(WebDavResourceEntry entry, string virtualPath, string parentVirtualPath)
    {
        var name = entry.Name;
        var isDir = entry.IsCollection;
        var ext = isDir ? null : FileNodeClassification.ExtractExtension(name);
        var (kind, label) = FileNodeClassification.ClassifyEntry(
            name,
            isDirectory: isDir,
            isSymlink: false,
            isJunction: false,
            ext);
        var language = isDir ? null : FileNodeClassification.DetectLanguage(name, ext);

        return new FileNodeDto
        {
            Id = StorageAddress.Create(VolumeId, virtualPath).ToNodeId(),
            ParentId = StorageAddress.Create(VolumeId, parentVirtualPath).ToNodeId(),
            VolumeId = VolumeId,
            Path = virtualPath,
            ParentPath = parentVirtualPath,
            Name = name,
            Kind = kind,
            KindLabel = label,
            Extension = ext,
            SizeBytes = isDir ? 0 : Math.Max(0, entry.SizeBytes),
            ModifiedAt = entry.ModifiedAt,
            CreatedAt = entry.CreatedAt,
            IsHidden = name.StartsWith(".", StringComparison.Ordinal),
            IsReadOnly = Capabilities.IsReadOnly,
            Language = language,
            CloudStatus = ResolveCloudStatus(),
            Etag = entry.Etag,
        };
    }

    internal static (long TotalBytes, long UsedBytes) ComputeQuota(WebDavResourceEntry entry)
    {
        var used = Math.Max(0, entry.QuotaUsedBytes ?? 0);
        var avail = Math.Max(0, entry.QuotaAvailableBytes ?? 0);
        var total = used + avail;
        return (total, used);
    }

    private string ResolveCloudStatus() => "仅云端";

    private void SetConnectionState(VolumeConnectionState nextState, string? message, string? errorCode)
    {
        bool changed;
        lock (_stateGate)
        {
            changed = _connectionState != nextState || !string.Equals(_lastConnectionError, message, StringComparison.Ordinal);
            _connectionState = nextState;
            _lastConnectionError = message;
            _lastCheckedAtUtc = DateTimeOffset.UtcNow;
        }

        if (changed)
        {
            ConnectionStateChanged?.Invoke(this, new CloudConnectionStateChangedEventDto
            {
                VolumeId = VolumeId,
                Provider = ProviderId,
                State = nextState,
                Message = message,
                ErrorCode = errorCode,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            });
        }
    }

    private void EnsureWritable(string path, bool requiresManage = false)
    {
        if (requiresManage && Capabilities.ManagedDavAccess == ManagedDavWriteAccess.UploadOnly)
            throw new StorageException(StorageErrorCode.PermissionDenied, "此云盘仅支持上传和新建文件夹，不支持移动、服务端复制或删除。", VolumeId, path);
        if (Capabilities.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"WebDAV 存储卷 '{DisplayName}' 以只读模式挂载，无法执行写入操作。",
                VolumeId,
                path);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class DeferredUploadStream : Stream
    {
        private readonly string _tempPath;
        private readonly FileStream _tempFile;
        private readonly Func<Stream, CancellationToken, Task> _commitAsync;
        private bool _committed;
        private bool _disposed;

        public DeferredUploadStream(Func<Stream, CancellationToken, Task> commitAsync)
        {
            _commitAsync = commitAsync;
            _tempPath = Path.Combine(Path.GetTempPath(), $"filer-webdav-write-{Guid.NewGuid():N}.tmp");
            _tempFile = new FileStream(
                _tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _tempFile.Length;
        public override long Position
        {
            get => _tempFile.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _tempFile.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _tempFile.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => _tempFile.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _tempFile.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _tempFile.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _tempFile.WriteAsync(buffer, cancellationToken);

        public override async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                if (!_committed)
                {
                    await _tempFile.FlushAsync().ConfigureAwait(false);
                    _tempFile.Position = 0;
                    await _commitAsync(_tempFile, CancellationToken.None).ConfigureAwait(false);
                    _committed = true;
                }
            }
            finally
            {
                await _tempFile.DisposeAsync().ConfigureAwait(false);
                TryDeleteTempFile();
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (disposing)
            {
                try
                {
                    if (!_committed)
                    {
                        _tempFile.Flush();
                        _tempFile.Position = 0;
                        _commitAsync(_tempFile, CancellationToken.None).GetAwaiter().GetResult();
                        _committed = true;
                    }
                }
                finally
                {
                    _tempFile.Dispose();
                    TryDeleteTempFile();
                }
            }

            base.Dispose(disposing);
        }

        private void TryDeleteTempFile()
        {
            try
            {
                if (File.Exists(_tempPath))
                {
                    File.Delete(_tempPath);
                }
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// <see cref="ICloudProviderFactory"/> for standard WebDAV (RFC 4918).
/// </summary>
public sealed class WebDavProviderFactory : ICloudProviderFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public WebDavProviderFactory(ILoggerFactory? loggerFactory = null)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    public string ProviderId => CloudProviderIds.WebDAV;

    public CloudProviderDescriptorDto Descriptor => new()
    {
        Id = CloudProviderIds.WebDAV,
        DisplayName = "WebDAV",
        Supported = true,
        Priority = 1,
        AuthModes = ["basic", "bearer", "anonymous"],
        DefaultEndpoint = "https://dav.jianguoyun.com/dav",
        DefaultRoot = StoragePath.Root,
        Description = "标准 WebDAV 协议直连，兼容 AList / OpenList（聚合百度网盘、阿里云盘、OneDrive 等）、坚果云、Nextcloud 及群晖/飞牛 NAS。",
    };

    public async Task<CloudTestConnectionResult> TestConnectionAsync(
        CloudProviderMountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var normalizedConfig = NormalizeConfig(context.Config, context.Credentials);
        using var client = new WebDavClient(
            string.IsNullOrWhiteSpace(context.VolumeId) ? "cloud-webdav-test" : context.VolumeId,
            normalizedConfig,
            context.Credentials,
            context.HttpClient,
            _loggerFactory.CreateLogger<WebDavClient>());

        var (self, serverBanner) = await client.ProbeRootAsync(normalizedConfig.BucketOrRoot, cancellationToken)
            .ConfigureAwait(false);
        var (total, used) = WebDavStorageProvider.ComputeQuota(self);

        return new CloudTestConnectionResult
        {
            Reachable = true,
            Provider = CloudProviderIds.WebDAV,
            Endpoint = normalizedConfig.Endpoint,
            RootPath = normalizedConfig.BucketOrRoot,
            ServerBanner = serverBanner,
            TotalBytes = total,
            UsedBytes = used,
            Message = string.IsNullOrWhiteSpace(serverBanner)
                ? "WebDAV 连接验证成功，目录可正常访问。"
                : $"WebDAV 连接验证成功（{serverBanner}）。",
        };
    }

    public async Task<ICloudStorageProvider> CreateAndVerifyAsync(
        CloudProviderMountContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var normalizedConfig = NormalizeConfig(context.Config, context.Credentials);
        var client = new WebDavClient(
            context.VolumeId,
            normalizedConfig,
            context.Credentials,
            context.HttpClient,
            _loggerFactory.CreateLogger<WebDavClient>(),
            context.GoogleUploadGrant);

        try
        {
            var (self, _) = await client.ProbeRootAsync(normalizedConfig.BucketOrRoot, cancellationToken, context.VerifyManagedRootListing)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var (total, used) = WebDavStorageProvider.ComputeQuota(self);

            return new WebDavStorageProvider(
                context.VolumeId,
                context.DisplayName,
                context.CredentialKey,
                normalizedConfig,
                client,
                total,
                used,
                _loggerFactory.CreateLogger<WebDavStorageProvider>(), context.ManagedDavAccess);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static CloudMountConfigDto NormalizeConfig(CloudMountConfigDto config, CloudCredentialPayload credentials)
    {
        var validatedUri = WebDavClient.ValidateAndNormalizeEndpoint(config.Endpoint);
        var normalizedEndpoint = validatedUri.AbsoluteUri.TrimEnd('/');
        var normalizedRoot = string.IsNullOrWhiteSpace(config.BucketOrRoot)
            ? StoragePath.Root
            : StoragePath.Normalize(config.BucketOrRoot);
        var account = !string.IsNullOrWhiteSpace(config.Account)
            ? config.Account.Trim()
            : !string.IsNullOrWhiteSpace(credentials.Username)
                ? credentials.Username.Trim()
                : string.Empty;

        var syncMode = string.IsNullOrWhiteSpace(config.SyncMode) ? "直连挂载" : config.SyncMode.Trim();
        if (string.Equals(syncMode, "离线镜像", StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                "当前版本暂不支持「离线镜像」模式，请使用「直连挂载」。");
        }

        return config with
        {
            Provider = CloudProviderIds.WebDAV,
            Endpoint = normalizedEndpoint,
            BucketOrRoot = normalizedRoot,
            Account = account,
            SyncMode = syncMode,
        };
    }
}

/// <summary>
/// Seekable read-only stream backed by lazy WebDAV HTTP GET / Range requests so media previews
/// (video/audio scrubbing via LoopbackBridgeServer) can seek without downloading the entire file.
/// </summary>
internal sealed class WebDavRangeReadStream : Stream
{
    private readonly WebDavClient _client;
    private readonly string _remotePath;
    private readonly long _length;

    private Stream? _activeStream;
    private long _position;
    private long _streamPosition;
    private bool _disposed;

    public WebDavRangeReadStream(WebDavClient client, string remotePath, long length)
    {
        _client = client;
        _remotePath = remotePath;
        _length = Math.Max(0, length);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Stream position cannot be negative.");
            }

            if (_position != value)
            {
                _position = value;
                if (_activeStream is not null && _streamPosition != _position)
                {
                    _activeStream.Dispose();
                    _activeStream = null;
                }
            }
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
        {
            throw new IOException("Cannot seek before the beginning of the stream.");
        }

        Position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0 || _position >= _length)
        {
            return 0;
        }

        if (_activeStream is null || _streamPosition != _position)
        {
            if (_activeStream is not null)
            {
                await _activeStream.DisposeAsync().ConfigureAwait(false);
                _activeStream = null;
            }

            _activeStream = await _client.OpenGetStreamAsync(
                _remotePath,
                rangeStart: _position > 0 ? _position : null,
                rangeEnd: null,
                cancellationToken).ConfigureAwait(false);
            _streamPosition = _position;
        }

        var read = await _activeStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += read;
        _streamPosition += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() { }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _activeStream?.Dispose();
                _activeStream = null;
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_activeStream is not null)
            {
                await _activeStream.DisposeAsync().ConfigureAwait(false);
                _activeStream = null;
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}
