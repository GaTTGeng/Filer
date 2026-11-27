using NfsSharp.Protocol;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// <see cref="IStorageProvider"/> backed by a mounted <see cref="INfsClientSession"/> (NfsSharp NFSv3).
/// Supports mount lifecycle, FSSTAT capacity queries, READDIRPLUS/READDIR directory browsing,
/// READLINK symlink resolution, and CHMOD/guarded SETATTR POSIX permission updates.
/// </summary>
public sealed class NfsStorageProvider : IStorageProvider, IAsyncDisposable
{
    private readonly INfsClientSession _session;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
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

    private const int MaxSymlinkHops = 8;

    public async Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);

        var includeHidden = options?.IncludeHidden ?? true;
        var resolveSymlinks = options?.ResolveSymlinks ?? true;
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            var rawEntries = await ReadDirectoryEntriesAsync(nfsPath, normalized, cancellationToken).ConfigureAwait(false);
            var entries = new List<FileNodeDto>(rawEntries.Count);

            foreach (var raw in rawEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(raw.Name) || raw.Name is "." or "..")
                {
                    continue;
                }

                var isHidden = IsHiddenPosixName(raw.Name);
                if (!includeHidden && isHidden)
                {
                    continue;
                }

                var childVirtualPath = StoragePath.Combine(normalized, raw.Name);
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

            return new DirectoryListingDto
            {
                Address = StorageAddress.Create(VolumeId, normalized),
                Entries = entries,
                ListedAtUtc = DateTimeOffset.UtcNow,
            };
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, VolumeId, normalized);
        }
    }

    public async Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalized);

        var isRoot = StoragePath.IsRoot(normalized);
        var nfsPath = ToNfsRelativePath(normalized);

        try
        {
            var attr = await _session.GetItemAttributesAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            string? symlinkTarget = null;
            if (!isRoot && attr.Type == NfsType.Lnk)
            {
                symlinkTarget = await SafeReadLinkAsync(nfsPath, cancellationToken).ConfigureAwait(false);
            }

            return MapNfsFattrToFileNode(
                name: isRoot ? DisplayName : StoragePath.GetFileName(normalized),
                virtualPath: normalized,
                parentPath: StoragePath.GetParentPath(normalized),
                attr: attr,
                fallbackFileId: attr.FileId,
                symlinkTarget: symlinkTarget,
                isRoot: isRoot);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, VolumeId, normalized);
        }
    }

    /// <summary>
    /// Resolves an NFS symbolic link via <c>READLINK</c> (following chained symlinks up to 8 hops)
    /// and returns the resolved target path and <see cref="FileNodeDto"/> within the mounted export.
    /// </summary>
    public async Task<NfsResolvedSymlinkDto> ResolveSymlinkAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var normalizedLinkPath = StoragePath.Normalize(path, VolumeId);
        EnsureMounted(normalizedLinkPath);

        if (StoragePath.IsRoot(normalizedLinkPath))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "NFS 挂载点根目录不是符号链接。",
                VolumeId,
                normalizedLinkPath);
        }

        try
        {
            var currentPath = normalizedLinkPath;
            var visited = new HashSet<string>(StringComparer.Ordinal) { currentPath };
            string? firstRawTarget = null;

            for (var hop = 0; hop < MaxSymlinkHops; hop++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentNfsPath = ToNfsRelativePath(currentPath);

                if (hop == 0)
                {
                    var linkAttr = await _session.GetItemAttributesAsync(currentNfsPath, cancellationToken).ConfigureAwait(false);
                    if (linkAttr.Type != NfsType.Lnk)
                    {
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"路径 '{normalizedLinkPath}' 不是符号链接。",
                            VolumeId,
                            normalizedLinkPath);
                    }
                }

                var rawTarget = await _session.ReadLinkAsync(currentNfsPath, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(rawTarget))
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidPath,
                        $"符号链接 '{currentPath}' 的目标路径为空。",
                        VolumeId,
                        currentPath);
                }

                firstRawTarget ??= rawTarget;
                var resolvedVirtualPath = ResolveSymlinkTargetPath(currentPath, rawTarget, Config.ExportPath, VolumeId);

                var targetNfsPath = ToNfsRelativePath(resolvedVirtualPath);
                var targetAttr = await _session.GetItemAttributesAsync(targetNfsPath, cancellationToken).ConfigureAwait(false);

                if (targetAttr.Type != NfsType.Lnk)
                {
                    var targetIsRoot = StoragePath.IsRoot(resolvedVirtualPath);
                    var targetNode = MapNfsFattrToFileNode(
                        name: targetIsRoot ? DisplayName : StoragePath.GetFileName(resolvedVirtualPath),
                        virtualPath: resolvedVirtualPath,
                        parentPath: StoragePath.GetParentPath(resolvedVirtualPath),
                        attr: targetAttr,
                        fallbackFileId: targetAttr.FileId,
                        symlinkTarget: null,
                        isRoot: targetIsRoot);

                    return new NfsResolvedSymlinkDto
                    {
                        VolumeId = VolumeId,
                        LinkPath = normalizedLinkPath,
                        RawTarget = firstRawTarget,
                        TargetPath = resolvedVirtualPath,
                        TargetNode = targetNode,
                    };
                }

                if (!visited.Add(resolvedVirtualPath))
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidOperation,
                        $"检测到循环符号链接：'{normalizedLinkPath}' -> '{resolvedVirtualPath}'。",
                        VolumeId,
                        normalizedLinkPath);
                }

                currentPath = resolvedVirtualPath;
            }

            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"符号链接 '{normalizedLinkPath}' 嵌套层级超过上限（{MaxSymlinkHops} 层）。",
                VolumeId,
                normalizedLinkPath);
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, VolumeId, normalizedLinkPath);
        }
    }

    /// <summary>
    /// Updates POSIX permission bits via NFSv3 <c>SETATTR</c> (<c>ChmodAsync</c> or <c>SetAttributesGuardedAsync</c>)
    /// and returns the refreshed server-side <see cref="FileNodeDto"/>.
    /// Blocked on read-only mounts before issuing any network RPC.
    /// </summary>
    public async Task<FileNodeDto> SetPosixModeAsync(
        string path,
        int posixMode,
        NfsTimestamp? guardCtime = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(path, VolumeId);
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
            throw StorageErrorMapper.FromException(ex, VolumeId, normalized);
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
            return string.IsNullOrWhiteSpace(target) ? null : target;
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
            ? (FileKind.Folder, "NFSv3 挂载点")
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

        var address = StorageAddress.Create(VolumeId, virtualPath);
        var parentId = parentPath is null
            ? null
            : StorageAddress.Create(VolumeId, parentPath).ToNodeId();

        return new FileNodeDto
        {
            Id = address.ToNodeId(),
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
            PosixMode = posixMode,
            Uid = uid,
            Gid = gid,
            Inode = inode != 0 ? inode : null,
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

    internal static string ResolveSymlinkTargetPath(
        string linkVirtualPath,
        string rawTarget,
        string exportPath,
        string volumeId)
    {
        var unified = rawTarget.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(unified) || unified.Contains('\0'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"符号链接目标路径无效：'{rawTarget}'。",
                volumeId,
                linkVirtualPath);
        }

        var normalizedExport = NfsConfigValidator.NormalizeExportPath(exportPath, volumeId);
        List<string> stack;

        if (unified.StartsWith('/'))
        {
            string relativeFromExport;
            if (normalizedExport == StoragePath.Root)
            {
                relativeFromExport = unified;
            }
            else if (string.Equals(unified, normalizedExport, StringComparison.Ordinal))
            {
                relativeFromExport = string.Empty;
            }
            else if (unified.StartsWith(normalizedExport + "/", StringComparison.Ordinal))
            {
                relativeFromExport = unified[(normalizedExport.Length + 1)..];
            }
            else
            {
                throw new StorageException(
                    StorageErrorCode.InvalidPath,
                    $"符号链接目标 '{rawTarget}' 超出当前 NFS 导出目录 '{normalizedExport}' 的访问范围。",
                    volumeId,
                    linkVirtualPath);
            }

            stack = new List<string>();
            ApplyPathSegments(stack, relativeFromExport, linkVirtualPath, rawTarget, volumeId);
        }
        else
        {
            var parentPath = StoragePath.GetParentPath(linkVirtualPath) ?? StoragePath.Root;
            stack = parentPath == StoragePath.Root
                ? new List<string>()
                : parentPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

            ApplyPathSegments(stack, unified, linkVirtualPath, rawTarget, volumeId);
        }

        return stack.Count == 0
            ? StoragePath.Root
            : "/" + string.Join('/', stack);
    }

    private static void ApplyPathSegments(
        List<string> stack,
        string pathFragment,
        string linkVirtualPath,
        string rawTarget,
        string volumeId)
    {
        foreach (var segment in pathFragment.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count == 0)
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidPath,
                        $"符号链接目标 '{rawTarget}' 试图越过当前 NFS 导出根目录。",
                        volumeId,
                        linkVirtualPath);
                }

                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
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
