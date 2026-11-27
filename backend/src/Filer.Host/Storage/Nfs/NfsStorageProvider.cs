using NfsSharp.Protocol;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// <see cref="IStorageProvider"/> backed by a mounted <see cref="INfsClientSession"/> (NfsSharp NFSv3).
/// Issue #9 implements mount lifecycle, FSSTAT volume capacity querying, and safe teardown;
/// directory traversal, POSIX mutations, and remote streaming will extend this provider in subsequent M3 issues.
/// </summary>
public sealed class NfsStorageProvider : IStorageProvider, IAsyncDisposable
{
    private readonly INfsClientSession _session;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly DateTimeOffset _mountedAtUtc;
    private NfsVolumeStatDto? _lastKnownStat;
    private int _unmounted;

    public NfsStorageProvider(
        string volumeId,
        string displayName,
        NfsMountConfigDto config,
        INfsClientSession session,
        NfsVolumeStatDto? initialStat = null)
    {
        VolumeId = StoragePath.ValidateVolumeId(volumeId);
        Config = config ?? throw new ArgumentNullException(nameof(config));
        DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? $"{config.Host}:{config.ExportPath}"
            : displayName.Trim();
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _lastKnownStat = initialStat;
        _mountedAtUtc = DateTimeOffset.UtcNow;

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
    public StorageCategory Category => StorageCategory.Nfs;
    public StorageCapabilities Capabilities { get; }
    public INfsClientSession Session => _session;
    public bool IsMounted => Volatile.Read(ref _unmounted) == 0 && _session.IsMounted;

    public async Task<NfsVolumeStatDto> GetVolumeStatAsync(CancellationToken cancellationToken = default)
    {
        EnsureMounted(StoragePath.Root);

        try
        {
            var rawStat = await _session.GetFileSystemStatAsync(".", cancellationToken).ConfigureAwait(false);
            var statDto = ConvertFileSystemStat(VolumeId, rawStat);
            Volatile.Write(ref _lastKnownStat, statDto);
            return statDto;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, VolumeId, StoragePath.Root);
        }
    }

    private static readonly TimeSpan VolumeInfoStatTimeout = TimeSpan.FromSeconds(3);

    public async Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default)
    {
        var stat = Volatile.Read(ref _lastKnownStat);
        if (IsMounted)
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
            catch
            {
                // Preserve last known capacity if FSSTAT times out or fails transiently so volume listing remains resilient.
            }
        }

        return BuildVolumeDto(stat);
    }

    public StorageVolumeDto ToVolumeDtoSnapshot() =>
        BuildVolumeDto(Volatile.Read(ref _lastKnownStat));

    public Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程目录浏览能力将在后续 M3 任务 (#10) 中接入。",
            VolumeId,
            normalized);
    }

    public Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);

        if (StoragePath.IsRoot(normalized))
        {
            return Task.FromResult(new FileNodeDto
            {
                Id = StorageAddress.Root(VolumeId).ToNodeId(),
                ParentId = null,
                VolumeId = VolumeId,
                Path = StoragePath.Root,
                ParentPath = null,
                Name = DisplayName,
                Kind = FileKind.Folder,
                KindLabel = "NFSv3 挂载点",
                SizeBytes = 0,
                ModifiedAt = _mountedAtUtc,
                CreatedAt = _mountedAtUtc,
                IsReadOnly = Config.ReadOnly,
                PosixMode = 0x1ED, // 0755
                Uid = Config.Uid,
                Gid = Config.Gid,
            });
        }

        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程节点元数据查询能力将在后续 M3 任务 (#10) 中接入。",
            VolumeId,
            normalized);
    }

    public Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程新建目录能力将在后续 M3 任务 (#11) 中接入。",
            VolumeId,
            normalized);
    }

    public Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程新建文件能力将在后续 M3 任务 (#11) 中接入。",
            VolumeId,
            normalized);
    }

    public Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(sourcePath, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程移动/重命名能力将在后续 M3 任务 (#11) 中接入。",
            VolumeId,
            normalized);
    }

    public Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程删除能力将在后续 M3 任务 (#11) 中接入。",
            VolumeId,
            normalized);
    }

    public Task<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "NFS 远程流式读取能力将在后续 M3 任务 (#11) 中接入。",
            VolumeId,
            normalized);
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

    private StorageVolumeDto BuildVolumeDto(NfsVolumeStatDto? stat) => new()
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
        DriveLetter = Config.DriveLetter,
        NfsConfig = Config,
        Capabilities = Capabilities,
    };

    private void EnsureMounted(string path)
    {
        if (!IsMounted)
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotMounted,
                $"NFS 存储卷 '{VolumeId}' 当前未挂载。",
                VolumeId,
                path);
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
