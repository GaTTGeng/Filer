using System.Runtime.InteropServices;

namespace Filer.Host.Storage.Local;

/// <summary>
/// Local filesystem <see cref="IStorageProvider"/> backed by a mounted OS drive or root volume.
/// </summary>
public sealed class LocalStorageProvider : IStorageProvider
{
    private readonly object _snapshotLock = new();
    private readonly Func<LocalDriveSnapshot?>? _snapshotRefresher;
    private readonly ILocalShellFileOperations _shellOperations;
    private LocalDriveSnapshot _snapshot;

    public LocalStorageProvider(
        LocalDriveSnapshot snapshot,
        Func<LocalDriveSnapshot?>? snapshotRefresher = null,
        ILocalShellFileOperations? shellOperations = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var volumeId = string.IsNullOrWhiteSpace(snapshot.VolumeId)
            ? LocalVolumeId.FromDriveRoot(snapshot.RootNativePath)
            : StoragePath.ValidateVolumeId(snapshot.VolumeId);

        _snapshot = snapshot with { VolumeId = volumeId };
        _snapshotRefresher = snapshotRefresher;
        _shellOperations = shellOperations ?? WindowsShellFileOperations.Instance;
        VolumeId = volumeId;
        RootNativePath = snapshot.RootNativePath;
    }

    public string VolumeId { get; }
    public string RootNativePath { get; }
    public StorageCategory Category => StorageCategory.Local;

    public StorageCapabilities Capabilities
    {
        get
        {
            var current = CurrentSnapshot;
            return BuildCapabilities(current, _shellOperations.SupportsRecycleBin);
        }
    }

    public LocalDriveSnapshot CurrentSnapshot
    {
        get
        {
            lock (_snapshotLock)
            {
                return _snapshot;
            }
        }
    }

    public void UpdateSnapshot(LocalDriveSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_snapshotLock)
        {
            _snapshot = snapshot with { VolumeId = VolumeId };
        }
    }

    public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_snapshotRefresher is null)
        {
            return Task.FromResult(ToVolumeDto(CurrentSnapshot));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var refreshed = _snapshotRefresher();
                if (refreshed is not null)
                {
                    UpdateSnapshot(refreshed);
                }
            }
            catch
            {
                // Keep last known snapshot if live refresh fails transiently.
            }

            return ToVolumeDto(CurrentSnapshot);
        }, cancellationToken);
    }

    public Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        var nativePath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));
        var includeHidden = options?.IncludeHidden ?? true;
        var resolveSymlinks = options?.ResolveSymlinks ?? true;

        return Task.Run(
            () => ListDirectoryCore(normalizedPath, nativePath, includeHidden, resolveSymlinks, cancellationToken),
            cancellationToken);
    }

    private DirectoryListingDto ListDirectoryCore(
        string normalizedPath,
        string nativePath,
        bool includeHidden,
        bool resolveSymlinks,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(nativePath))
        {
            if (File.Exists(nativePath) || IsBrokenSymlink(nativePath))
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"Path '{normalizedPath}' is not a directory.",
                    VolumeId,
                    normalizedPath);
            }

            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"Directory '{normalizedPath}' was not found.",
                VolumeId,
                normalizedPath);
        }

        var dirInfo = new DirectoryInfo(nativePath);
        var entries = new List<FileNodeDto>();
        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.None,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };

        IEnumerator<FileSystemInfo> enumerator;
        try
        {
            enumerator = dirInfo.EnumerateFileSystemInfos("*", enumOptions).GetEnumerator();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new StorageException(
                StorageErrorCode.PermissionDenied,
                $"没有权限访问目录 '{normalizedPath}'。",
                VolumeId,
                normalizedPath,
                innerException: ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"Directory '{normalizedPath}' was not found.",
                VolumeId,
                normalizedPath,
                innerException: ex);
        }

        using (enumerator)
        {
            var enumeratedAny = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool moved;
                try
                {
                    moved = enumerator.MoveNext();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    if (!enumeratedAny)
                    {
                        throw new StorageException(
                            StorageErrorCode.PermissionDenied,
                            $"没有权限访问目录 '{normalizedPath}'。",
                            VolumeId,
                            normalizedPath,
                            innerException: ex);
                    }

                    // Stop gracefully if a subsequent entry cannot be enumerated.
                    break;
                }
                catch (Exception ex) when (ex is IOException or PathTooLongException)
                {
                    if (!enumeratedAny)
                    {
                        throw StorageErrorMapper.FromException(ex, VolumeId, normalizedPath);
                    }

                    break;
                }

                if (!moved)
                {
                    break;
                }

                enumeratedAny = true;
                var item = enumerator.Current;

                try
                {
                    var attrs = SafeGetAttributes(item);
                    var isHidden = IsHiddenEntry(item.Name, attrs);
                    if (!includeHidden && isHidden)
                    {
                        continue;
                    }

                    var childPath = StoragePath.Combine(normalizedPath, item.Name);
                    entries.Add(BuildNodeDto(item, childPath, normalizedPath, resolveSymlinks, attrs, isHidden));
                }
                catch (Exception ex) when (
                    ex is UnauthorizedAccessException
                    or System.Security.SecurityException
                    or IOException
                    or PathTooLongException)
                {
                    // Skip inaccessible system special files (e.g., pagefile.sys, System Volume Information)
                    // so the rest of the directory remains browsable.
                }
            }
        }

        return new DirectoryListingDto
        {
            Address = StorageAddress.Create(VolumeId, normalizedPath),
            Entries = entries,
            ListedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    public Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        var nativePath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));

        return Task.Run(() => GetNodeCore(normalizedPath, nativePath, cancellationToken), cancellationToken);
    }

    private FileNodeDto GetNodeCore(
        string normalizedPath,
        string ioPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (Directory.Exists(ioPath))
            {
                var dirInfo = new DirectoryInfo(ioPath);
                var parentPath = StoragePath.GetParentPath(normalizedPath);
                var attrs = SafeGetAttributes(dirInfo);
                var dto = BuildNodeDto(
                    dirInfo,
                    normalizedPath,
                    parentPath,
                    resolveSymlinks: true,
                    attrs,
                    IsHiddenEntry(dirInfo.Name, attrs));
                if (normalizedPath == StoragePath.Root)
                {
                    var volumeName = FormatDisplayName(CurrentSnapshot);
                    dto = dto with { Name = volumeName };
                }

                return dto;
            }

            if (File.Exists(ioPath) || IsBrokenSymlink(ioPath))
            {
                var fileInfo = new FileInfo(ioPath);
                var parentPath = StoragePath.GetParentPath(normalizedPath);
                var attrs = SafeGetAttributes(fileInfo);
                return BuildNodeDto(
                    fileInfo,
                    normalizedPath,
                    parentPath,
                    resolveSymlinks: true,
                    attrs,
                    IsHiddenEntry(fileInfo.Name, attrs));
            }

            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"Path '{normalizedPath}' was not found.",
                VolumeId,
                normalizedPath);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new StorageException(
                StorageErrorCode.PermissionDenied,
                $"没有权限访问路径 '{normalizedPath}'。",
                VolumeId,
                normalizedPath,
                innerException: ex);
        }
    }

    public Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(path);

        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        if (normalizedPath == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot create the volume root directory.",
                VolumeId,
                normalizedPath);
        }

        ValidateVirtualPathSegments(normalizedPath);
        var createParents = options?.CreateParents ?? false;

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ioPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));
            if (EntryExists(ioPath))
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"目标名称 '{StoragePath.GetFileName(normalizedPath)}' 已存在。",
                    VolumeId,
                    normalizedPath);
            }

            var parentPath = StoragePath.GetParentPath(normalizedPath) ?? StoragePath.Root;
            var parentIoPath = WindowsLongPath.ToIoPath(ToNativePath(parentPath));
            if (!createParents)
            {
                EnsureParentDirectoryExists(parentPath, parentIoPath);
            }
            else if (File.Exists(parentIoPath) || IsBrokenSymlink(parentIoPath))
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"Parent path '{parentPath}' is not a directory.",
                    VolumeId,
                    parentPath);
            }

            Directory.CreateDirectory(ioPath);
            return GetNodeCore(normalizedPath, ioPath, cancellationToken);
        }, cancellationToken);
    }

    public Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(path);

        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        if (normalizedPath == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot create a file at the volume root path.",
                VolumeId,
                normalizedPath);
        }

        ValidateVirtualPathSegments(normalizedPath);
        var overwrite = options?.Overwrite ?? false;

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ioPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));
            if (Directory.Exists(ioPath))
            {
                throw new StorageException(
                    StorageErrorCode.IsADirectory,
                    $"Path '{normalizedPath}' is an existing directory.",
                    VolumeId,
                    normalizedPath);
            }

            var parentPath = StoragePath.GetParentPath(normalizedPath) ?? StoragePath.Root;
            var parentIoPath = WindowsLongPath.ToIoPath(ToNativePath(parentPath));
            EnsureParentDirectoryExists(parentPath, parentIoPath);

            if (!overwrite && (File.Exists(ioPath) || IsBrokenSymlink(ioPath)))
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"文件 '{StoragePath.GetFileName(normalizedPath)}' 已存在。",
                    VolumeId,
                    normalizedPath);
            }

            var mode = overwrite ? FileMode.Create : FileMode.CreateNew;
            using (var _ = new FileStream(ioPath, mode, FileAccess.Write, FileShare.Read))
            {
                // Created empty file.
            }

            return GetNodeCore(normalizedPath, ioPath, cancellationToken);
        }, cancellationToken);
    }

    public Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(destinationPath);

        var normalizedSource = StoragePath.Normalize(sourcePath, VolumeId);
        var normalizedDest = StoragePath.Normalize(destinationPath, VolumeId);
        if (normalizedSource == StoragePath.Root || normalizedDest == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot move from or to the volume root path.",
                VolumeId,
                normalizedSource);
        }

        ValidateVirtualPathSegments(normalizedDest);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourceIoPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedSource));
            var sourceIsDir = Directory.Exists(sourceIoPath);
            var sourceIsFile = !sourceIsDir && (File.Exists(sourceIoPath) || IsBrokenSymlink(sourceIoPath));
            if (!sourceIsDir && !sourceIsFile)
            {
                throw new StorageException(
                    StorageErrorCode.PathNotFound,
                    $"源路径 '{normalizedSource}' 不存在。",
                    VolumeId,
                    normalizedSource);
            }

            if (sourceIsDir && IsSameOrDescendantPath(normalizedDest, normalizedSource, !Capabilities.SupportsCaseSensitiveNames))
            {
                // Moving a directory onto itself is a no-op if identical; moving into a descendant is invalid.
                if (!string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal) &&
                    !IsCaseOnlyRename(normalizedSource, normalizedDest))
                {
                    throw new StorageException(
                        StorageErrorCode.InvalidOperation,
                        $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 移动到其自身或子目录中。",
                        VolumeId,
                        normalizedSource);
                }
            }

            if (string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal))
            {
                return GetNodeCore(normalizedSource, sourceIoPath, cancellationToken);
            }

            var destParentPath = StoragePath.GetParentPath(normalizedDest) ?? StoragePath.Root;
            var destParentIoPath = WindowsLongPath.ToIoPath(ToNativePath(destParentPath));
            EnsureParentDirectoryExists(destParentPath, destParentIoPath);

            if (sourceIsDir && IsPhysicalDestinationInsideSource(sourceIoPath, destParentIoPath, !Capabilities.SupportsCaseSensitiveNames))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 移动到其自身或物理子目录中。",
                    VolumeId,
                    normalizedSource);
            }

            var finalDestPath = normalizedDest;
            var finalDestIoPath = WindowsLongPath.ToIoPath(ToNativePath(finalDestPath));

            // Handle case-only rename on case-insensitive filesystems (e.g. Windows NTFS: /foo -> /Foo).
            if (IsCaseOnlyRename(normalizedSource, normalizedDest))
            {
                MoveWithCaseOnlyTempHop(sourceIoPath, finalDestIoPath, sourceIsDir);
                return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);
            }

            if (IsSamePhysicalEntry(sourceIoPath, finalDestIoPath, sourceIsDir, !Capabilities.SupportsCaseSensitiveNames))
            {
                return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);
            }

            if (EntryExists(finalDestIoPath))
            {
                switch (conflictResolution)
                {
                    case ConflictResolution.Fail:
                        throw new StorageException(
                            StorageErrorCode.AlreadyExists,
                            $"目标位置已存在同名项目 '{StoragePath.GetFileName(finalDestPath)}'。",
                            VolumeId,
                            finalDestPath);

                    case ConflictResolution.Skip:
                        return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);

                    case ConflictResolution.KeepBoth:
                        finalDestPath = GenerateUniqueSiblingPath(finalDestPath, isDirectory: sourceIsDir);
                        finalDestIoPath = WindowsLongPath.ToIoPath(ToNativePath(finalDestPath));
                        break;

                    case ConflictResolution.Overwrite:
                        var destIsDir = Directory.Exists(finalDestIoPath);
                        if (sourceIsFile && destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.IsADirectory,
                                $"无法用文件覆盖现有文件夹 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsDir && !destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.NotADirectory,
                                $"无法用文件夹覆盖现有文件 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsFile)
                        {
                            var sourceFileInfo = new FileInfo(sourceIoPath);
                            if (sourceFileInfo.LinkTarget is not null)
                            {
                                EnsureSymlinkDoesNotOverwriteOwnTarget(
                                    sourceFileInfo,
                                    finalDestIoPath,
                                    !Capabilities.SupportsCaseSensitiveNames);
                            }

                            WindowsShellFileOperations.ClearReadOnlyAttribute(finalDestIoPath);
                            File.Move(sourceIoPath, finalDestIoPath, overwrite: true);
                            return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);
                        }

                        var sourceDirInfo = new DirectoryInfo(sourceIoPath);
                        if (sourceDirInfo.LinkTarget is not null)
                        {
                            EnsureSymlinkDoesNotOverwriteOwnTarget(
                                sourceDirInfo,
                                finalDestIoPath,
                                !Capabilities.SupportsCaseSensitiveNames);
                        }

                        if (IsSourceInsideOverwriteDestination(
                            normalizedSource,
                            sourceIoPath,
                            finalDestPath,
                            finalDestIoPath,
                            !Capabilities.SupportsCaseSensitiveNames))
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 覆盖移动到其祖先目录 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        MoveDirectoryWithOverwriteBackup(sourceIoPath, finalDestIoPath);
                        return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);

                    default:
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"Unsupported conflict resolution '{conflictResolution}'.",
                            VolumeId,
                            finalDestPath);
                }
            }

            if (sourceIsDir)
            {
                Directory.Move(sourceIoPath, finalDestIoPath);
            }
            else
            {
                File.Move(sourceIoPath, finalDestIoPath, overwrite: false);
            }

            return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);
        }, cancellationToken);
    }

    public Task<FileNodeDto> CopyAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(destinationPath);

        var normalizedSource = StoragePath.Normalize(sourcePath, VolumeId);
        var normalizedDest = StoragePath.Normalize(destinationPath, VolumeId);
        if (normalizedSource == StoragePath.Root || normalizedDest == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot copy from or to the volume root path.",
                VolumeId,
                normalizedSource);
        }

        ValidateVirtualPathSegments(normalizedDest);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourceIoPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedSource));
            var sourceIsDir = Directory.Exists(sourceIoPath);
            var sourceIsFile = !sourceIsDir && (File.Exists(sourceIoPath) || IsBrokenSymlink(sourceIoPath));
            if (!sourceIsDir && !sourceIsFile)
            {
                throw new StorageException(
                    StorageErrorCode.PathNotFound,
                    $"源路径 '{normalizedSource}' 不存在。",
                    VolumeId,
                    normalizedSource);
            }

            var ignoreCase = !Capabilities.SupportsCaseSensitiveNames;
            var isSameEntry = string.Equals(
                normalizedSource,
                normalizedDest,
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

            if (sourceIsDir && !isSameEntry && IsSameOrDescendantPath(normalizedDest, normalizedSource, ignoreCase))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 复制到其子目录中。",
                    VolumeId,
                    normalizedSource);
            }

            var destParentPath = StoragePath.GetParentPath(normalizedDest) ?? StoragePath.Root;
            var destParentIoPath = WindowsLongPath.ToIoPath(ToNativePath(destParentPath));
            EnsureParentDirectoryExists(destParentPath, destParentIoPath);

            if (sourceIsDir && IsPhysicalDestinationInsideSource(sourceIoPath, destParentIoPath, ignoreCase))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidOperation,
                    $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 复制到其自身或物理子目录中。",
                    VolumeId,
                    normalizedSource);
            }

            var finalDestPath = normalizedDest;
            var finalDestIoPath = WindowsLongPath.ToIoPath(ToNativePath(finalDestPath));
            var overwrite = false;

            if (!isSameEntry && IsSamePhysicalEntry(sourceIoPath, finalDestIoPath, sourceIsDir, ignoreCase))
            {
                isSameEntry = true;
            }

            if (isSameEntry || EntryExists(finalDestIoPath))
            {
                switch (conflictResolution)
                {
                    case ConflictResolution.Fail:
                        throw new StorageException(
                            StorageErrorCode.AlreadyExists,
                            $"目标位置已存在同名项目 '{StoragePath.GetFileName(finalDestPath)}'。",
                            VolumeId,
                            finalDestPath);

                    case ConflictResolution.Skip:
                        return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);

                    case ConflictResolution.KeepBoth:
                        finalDestPath = GenerateUniqueSiblingPath(finalDestPath, isDirectory: sourceIsDir);
                        finalDestIoPath = WindowsLongPath.ToIoPath(ToNativePath(finalDestPath));
                        break;

                    case ConflictResolution.Overwrite:
                        if (isSameEntry)
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将 '{StoragePath.GetFileName(normalizedSource)}' 覆盖复制到自身。",
                                VolumeId,
                                finalDestPath);
                        }

                        var destIsDir = Directory.Exists(finalDestIoPath);
                        if (sourceIsFile && destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.IsADirectory,
                                $"无法用文件覆盖现有文件夹 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsDir && !destIsDir)
                        {
                            throw new StorageException(
                                StorageErrorCode.NotADirectory,
                                $"无法用文件夹覆盖现有文件 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        if (sourceIsDir && IsSourceInsideOverwriteDestination(
                            normalizedSource,
                            sourceIoPath,
                            finalDestPath,
                            finalDestIoPath,
                            ignoreCase))
                        {
                            throw new StorageException(
                                StorageErrorCode.InvalidOperation,
                                $"无法将文件夹 '{StoragePath.GetFileName(normalizedSource)}' 覆盖复制到其祖先目录 '{StoragePath.GetFileName(finalDestPath)}'。",
                                VolumeId,
                                finalDestPath);
                        }

                        overwrite = true;
                        break;

                    default:
                        throw new StorageException(
                            StorageErrorCode.InvalidOperation,
                            $"Unsupported conflict resolution '{conflictResolution}'.",
                            VolumeId,
                            finalDestPath);
                }
            }

            if (sourceIsDir)
            {
                CopyDirectoryRecursive(sourceIoPath, finalDestIoPath, overwrite, cancellationToken);
            }
            else
            {
                CopySingleFileOrSymlink(sourceIoPath, finalDestIoPath, overwrite);
            }

            return GetNodeCore(finalDestPath, finalDestIoPath, cancellationToken);
        }, cancellationToken);
    }

    public Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(path);

        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        if (normalizedPath == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot delete the volume root directory.",
                VolumeId,
                normalizedPath);
        }

        var useRecycleBin = options?.UseRecycleBin ?? false;
        var recursive = options?.Recursive ?? false;

        if (useRecycleBin && !_shellOperations.SupportsRecycleBin)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Storage volume '{VolumeId}' does not support recycle bin deletion.",
                VolumeId,
                normalizedPath);
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nativePath = ToNativePath(normalizedPath);
            var ioPath = WindowsLongPath.ToIoPath(nativePath);
            if (!EntryExists(ioPath))
            {
                throw new StorageException(
                    StorageErrorCode.PathNotFound,
                    $"路径 '{normalizedPath}' 不存在。",
                    VolumeId,
                    normalizedPath);
            }

            if (useRecycleBin)
            {
                _shellOperations.MoveToRecycleBin(nativePath);
            }
            else
            {
                _shellOperations.DeletePermanently(nativePath, recursive);
            }
        }, cancellationToken);
    }

    public Task<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        if (normalizedPath == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "Cannot open the volume root directory as a file stream.",
                VolumeId,
                normalizedPath);
        }

        var ioPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));
        if (Directory.Exists(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                $"Path '{normalizedPath}' is a directory.",
                VolumeId,
                normalizedPath);
        }

        if (!File.Exists(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"File '{normalizedPath}' was not found.",
                VolumeId,
                normalizedPath);
        }

        Stream stream = new FileStream(
            ioPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024,
            useAsync: true);
        return Task.FromResult(stream);
    }

    public Task<Stream> OpenWriteAsync(
        string path,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureWritableVolume(path);

        var normalizedPath = StoragePath.Normalize(path, VolumeId);
        if (normalizedPath == StoragePath.Root)
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "Cannot open the volume root directory as a writable file stream.",
                VolumeId,
                normalizedPath);
        }

        ValidateVirtualPathSegments(normalizedPath);
        var ioPath = WindowsLongPath.ToIoPath(ToNativePath(normalizedPath));
        if (Directory.Exists(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                $"Path '{normalizedPath}' is a directory.",
                VolumeId,
                normalizedPath);
        }

        var parentPath = StoragePath.GetParentPath(normalizedPath) ?? StoragePath.Root;
        var parentIoPath = WindowsLongPath.ToIoPath(ToNativePath(parentPath));
        EnsureParentDirectoryExists(parentPath, parentIoPath);

        var overwrite = options?.Overwrite ?? true;
        if (!overwrite && File.Exists(ioPath))
        {
            throw new StorageException(
                StorageErrorCode.AlreadyExists,
                $"File '{normalizedPath}' already exists.",
                VolumeId,
                normalizedPath);
        }

        var mode = overwrite ? FileMode.Create : FileMode.CreateNew;
        Stream stream = new FileStream(
            ioPath,
            mode,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            useAsync: true);
        return Task.FromResult(stream);
    }

    private void EnsureWritableVolume(string path)
    {
        if (CurrentSnapshot.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"Storage volume '{VolumeId}' is mounted read-only.",
                VolumeId,
                path);
        }
    }

    private void ValidateVirtualPathSegments(string normalizedPath)
    {
        var segments = StoragePath.GetSegments(normalizedPath);
        foreach (var segment in segments)
        {
            WindowsLongPath.ValidateEntryName(segment, VolumeId, normalizedPath);
        }
    }

    private void EnsureParentDirectoryExists(string parentPath, string parentIoPath)
    {
        if (Directory.Exists(parentIoPath))
        {
            return;
        }

        if (File.Exists(parentIoPath) || IsBrokenSymlink(parentIoPath))
        {
            throw new StorageException(
                StorageErrorCode.NotADirectory,
                $"Parent path '{parentPath}' is not a directory.",
                VolumeId,
                parentPath);
        }

        throw new StorageException(
            StorageErrorCode.PathNotFound,
            $"Parent directory '{parentPath}' was not found.",
            VolumeId,
            parentPath);
    }

    private static bool EntryExists(string ioPath) =>
        Directory.Exists(ioPath) || File.Exists(ioPath) || IsBrokenSymlink(ioPath);

    private bool IsCaseOnlyRename(string normalizedSource, string normalizedDest)
    {
        if (Capabilities.SupportsCaseSensitiveNames)
        {
            return false;
        }

        return !string.Equals(normalizedSource, normalizedDest, StringComparison.Ordinal) &&
               string.Equals(normalizedSource, normalizedDest, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrDescendantPath(string candidate, string ancestor, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(candidate, ancestor, comparison))
        {
            return true;
        }

        var prefix = ancestor == StoragePath.Root ? StoragePath.Root : ancestor + StoragePath.Separator;
        return candidate.StartsWith(prefix, comparison);
    }

    private static bool IsPhysicalDestinationInsideSource(
        string sourceDirIoPath,
        string destParentIoPath,
        bool ignoreCase)
    {
        var sourceInfo = new DirectoryInfo(sourceDirIoPath);
        if (IsLinkOrReparsePoint(sourceInfo))
        {
            // Moving or copying a symlink itself does not recurse into its target.
            return false;
        }

        var physicalSource = ResolvePhysicalDirectoryPath(sourceDirIoPath);
        var physicalDestParent = ResolvePhysicalDirectoryPath(destParentIoPath);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (string.Equals(physicalDestParent, physicalSource, comparison))
        {
            return true;
        }

        var sourcePrefix = physicalSource.EndsWith(Path.DirectorySeparatorChar)
            ? physicalSource
            : physicalSource + Path.DirectorySeparatorChar;
        return physicalDestParent.StartsWith(sourcePrefix, comparison);
    }

    private static string ResolvePhysicalDirectoryPath(string ioPath)
    {
        var stripped = WindowsLongPath.StripExtendedPrefix(Path.GetFullPath(ioPath));
        var root = Path.GetPathRoot(stripped);
        if (string.IsNullOrEmpty(root))
        {
            return stripped;
        }

        var remainder = stripped[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        const int maxLinkResolutions = 40;
        var resolutions = 0;

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var dirInfo = new DirectoryInfo(WindowsLongPath.ToIoPath(current));
            if (!dirInfo.Exists)
            {
                continue;
            }

            if (resolutions < maxLinkResolutions && IsLinkOrReparsePoint(dirInfo))
            {
                var resolved = SafeResolveLinkTarget(dirInfo);
                if (resolved is not null)
                {
                    resolutions++;
                    current = WindowsLongPath.StripExtendedPrefix(Path.GetFullPath(resolved.FullName));
                }
            }
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private string GenerateUniqueSiblingPath(string desiredPath, bool isDirectory)
    {
        var parentPath = StoragePath.GetParentPath(desiredPath) ?? StoragePath.Root;
        var fileName = StoragePath.GetFileName(desiredPath);

        string stem;
        string ext;
        if (isDirectory)
        {
            stem = fileName;
            ext = string.Empty;
        }
        else
        {
            var dotIdx = fileName.LastIndexOf('.');
            if (dotIdx > 0)
            {
                stem = fileName[..dotIdx];
                ext = fileName[dotIdx..];
            }
            else
            {
                stem = fileName;
                ext = string.Empty;
            }
        }

        for (var index = 2; index < 10_000; index++)
        {
            var candidateName = $"{stem} ({index}){ext}";
            var candidatePath = StoragePath.Combine(parentPath, candidateName);
            var candidateIoPath = WindowsLongPath.ToIoPath(ToNativePath(candidatePath));
            if (!EntryExists(candidateIoPath))
            {
                return candidatePath;
            }
        }

        var fallbackName = $"{stem} ({Guid.NewGuid():N}){ext}";
        return StoragePath.Combine(parentPath, fallbackName);
    }

    private static bool IsSamePhysicalEntry(
        string sourceIoPath,
        string destIoPath,
        bool sourceIsDir,
        bool ignoreCase)
    {
        if (!EntryExists(destIoPath))
        {
            return false;
        }

        FileSystemInfo sourceInfo = sourceIsDir ? new DirectoryInfo(sourceIoPath) : new FileInfo(sourceIoPath);
        if (IsLinkOrReparsePoint(sourceInfo))
        {
            return false;
        }

        var destIsDir = Directory.Exists(destIoPath);
        if (destIsDir != sourceIsDir)
        {
            return false;
        }

        FileSystemInfo destInfo = destIsDir ? new DirectoryInfo(destIoPath) : new FileInfo(destIoPath);
        if (IsLinkOrReparsePoint(destInfo))
        {
            return false;
        }

        var physicalSource = ResolvePhysicalPath(sourceIoPath);
        var physicalDest = ResolvePhysicalPath(destIoPath);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(physicalSource, physicalDest, comparison);
    }

    private static bool IsSourceInsideOverwriteDestination(
        string normalizedSource,
        string sourceIoPath,
        string normalizedDest,
        string destIoPath,
        bool ignoreCase)
    {
        if (IsSameOrDescendantPath(normalizedSource, normalizedDest, ignoreCase))
        {
            return true;
        }

        if (!Directory.Exists(destIoPath))
        {
            return false;
        }

        var destDirInfo = new DirectoryInfo(destIoPath);
        if (IsLinkOrReparsePoint(destDirInfo))
        {
            return false;
        }

        var physicalSource = ResolvePhysicalPath(sourceIoPath);
        var physicalDest = ResolvePhysicalDirectoryPath(destIoPath);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (string.Equals(physicalSource, physicalDest, comparison))
        {
            return true;
        }

        var destPrefix = physicalDest.EndsWith(Path.DirectorySeparatorChar)
            ? physicalDest
            : physicalDest + Path.DirectorySeparatorChar;
        return physicalSource.StartsWith(destPrefix, comparison);
    }

    private static string BuildSiblingTempIoPath(string ioPath, string prefix)
    {
        var stripped = WindowsLongPath.StripExtendedPrefix(ioPath);
        var parentDir = Path.GetDirectoryName(stripped) ?? string.Empty;
        return WindowsLongPath.ToIoPath(Path.Combine(parentDir, $"{prefix}{Guid.NewGuid():N}"));
    }

    private static void MoveWithCaseOnlyTempHop(string sourceIoPath, string destIoPath, bool isDirectory)
    {
        var tempPath = BuildSiblingTempIoPath(sourceIoPath, ".filer-rename-");

        if (isDirectory)
        {
            Directory.Move(sourceIoPath, tempPath);
            try
            {
                Directory.Move(tempPath, destIoPath);
            }
            catch
            {
                try { Directory.Move(tempPath, sourceIoPath); } catch { /* Best-effort rollback */ }
                throw;
            }
        }
        else
        {
            File.Move(sourceIoPath, tempPath);
            try
            {
                File.Move(tempPath, destIoPath);
            }
            catch
            {
                try { File.Move(tempPath, sourceIoPath); } catch { /* Best-effort rollback */ }
                throw;
            }
        }
    }

    private static void MoveDirectoryWithOverwriteBackup(string sourceIoPath, string destIoPath)
    {
        var backupPath = BuildSiblingTempIoPath(destIoPath, ".filer-overwrite-");

        Directory.Move(destIoPath, backupPath);
        try
        {
            Directory.Move(sourceIoPath, destIoPath);
        }
        catch
        {
            try { Directory.Move(backupPath, destIoPath); } catch { /* Best-effort rollback */ }
            throw;
        }

        try
        {
            var backupDir = new DirectoryInfo(backupPath);
            if (IsLinkOrReparsePoint(backupDir))
            {
                Directory.Delete(backupPath, recursive: false);
            }
            else
            {
                WindowsShellFileOperations.ClearReadOnlyAttributesRecursive(backupDir);
                Directory.Delete(backupPath, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure after successful move.
        }
    }

    private static bool IsLinkOrReparsePoint(FileSystemInfo info) =>
        SafeGetLinkTarget(info) is not null || (SafeGetAttributes(info) & FileAttributes.ReparsePoint) != 0;

    private static void CopySingleFileOrSymlink(string sourceIoPath, string destIoPath, bool overwrite)
    {
        var sourceInfo = new FileInfo(sourceIoPath);
        var destExistsAsDir = Directory.Exists(destIoPath);
        if (destExistsAsDir)
        {
            var destDirInfo = new DirectoryInfo(destIoPath);
            if (overwrite && IsLinkOrReparsePoint(destDirInfo))
            {
                Directory.Delete(destIoPath, recursive: false);
            }
            else
            {
                throw new StorageException(
                    StorageErrorCode.IsADirectory,
                    $"无法用文件覆盖现有文件夹 '{destDirInfo.Name}'。");
            }
        }

        if (sourceInfo.LinkTarget is not null)
        {
            CopyFileSymlinkSafely(sourceInfo, destIoPath, overwrite);
            return;
        }

        if (overwrite && (File.Exists(destIoPath) || IsBrokenSymlink(destIoPath)))
        {
            var destFileInfo = new FileInfo(destIoPath);
            if (IsLinkOrReparsePoint(destFileInfo))
            {
                // Always replace the symlink itself rather than writing through to its target.
                File.Delete(destIoPath);
            }
            else
            {
                WindowsShellFileOperations.ClearReadOnlyAttribute(destIoPath);
            }
        }

        File.Copy(sourceIoPath, destIoPath, overwrite);
    }

    private static void CopyFileSymlinkSafely(FileInfo sourceInfo, string destIoPath, bool overwrite)
    {
        var linkTarget = sourceInfo.LinkTarget!;
        var destExists = File.Exists(destIoPath) || IsBrokenSymlink(destIoPath);
        if (!destExists)
        {
            File.CreateSymbolicLink(destIoPath, linkTarget);
            return;
        }

        if (!overwrite)
        {
            throw new StorageException(
                StorageErrorCode.AlreadyExists,
                $"目标位置已存在同名文件 '{Path.GetFileName(WindowsLongPath.StripExtendedPrefix(destIoPath))}'。");
        }

        EnsureSymlinkDoesNotOverwriteOwnTarget(
            sourceInfo,
            destIoPath,
            ignoreCase: OperatingSystem.IsWindows());

        // Stage the replacement symlink at a sibling path first so an unprivileged
        // CreateSymbolicLink failure never deletes the existing destination file.
        var tempLinkPath = BuildSiblingTempIoPath(destIoPath, ".filer-symlink-");
        File.CreateSymbolicLink(tempLinkPath, linkTarget);
        try
        {
            WindowsShellFileOperations.ClearReadOnlyAttribute(destIoPath);
            File.Move(tempLinkPath, destIoPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempLinkPath); } catch { /* Best-effort cleanup */ }
            throw;
        }
    }

    private static void CopyDirectorySymlinkSafely(DirectoryInfo sourceDir, string destIoPath, bool overwrite)
    {
        var linkTarget = sourceDir.LinkTarget!;
        var destIsDir = Directory.Exists(destIoPath);
        var destIsFileOrBrokenLink = !destIsDir && (File.Exists(destIoPath) || IsBrokenSymlink(destIoPath));

        if (!destIsDir && !destIsFileOrBrokenLink)
        {
            Directory.CreateSymbolicLink(destIoPath, linkTarget);
            return;
        }

        if (!overwrite)
        {
            throw new StorageException(
                StorageErrorCode.AlreadyExists,
                $"目标位置已存在同名项目 '{Path.GetFileName(WindowsLongPath.StripExtendedPrefix(destIoPath))}'。");
        }

        if (destIsFileOrBrokenLink)
        {
            var existingDestFile = new FileInfo(destIoPath);
            if (!IsLinkOrReparsePoint(existingDestFile))
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"无法用文件夹覆盖现有文件 '{existingDestFile.Name}'。");
            }
        }
        else
        {
            EnsureSymlinkDoesNotOverwriteOwnTarget(
                sourceDir,
                destIoPath,
                ignoreCase: OperatingSystem.IsWindows());
        }

        // Stage the replacement symlink at a temporary sibling first so the existing
        // destination directory is preserved if CreateSymbolicLink fails (e.g. missing privileges).
        var tempLinkPath = BuildSiblingTempIoPath(destIoPath, ".filer-symlink-");
        Directory.CreateSymbolicLink(tempLinkPath, linkTarget);
        try
        {
            if (destIsFileOrBrokenLink)
            {
                File.Delete(destIoPath);
                Directory.Move(tempLinkPath, destIoPath);
            }
            else if (IsLinkOrReparsePoint(new DirectoryInfo(destIoPath)))
            {
                var backupLinkPath = BuildSiblingTempIoPath(destIoPath, ".filer-overwrite-");
                Directory.Move(destIoPath, backupLinkPath);
                try
                {
                    Directory.Move(tempLinkPath, destIoPath);
                }
                catch
                {
                    try { Directory.Move(backupLinkPath, destIoPath); } catch { /* Best-effort rollback */ }
                    throw;
                }

                try { Directory.Delete(backupLinkPath, recursive: false); } catch { /* Best-effort cleanup */ }
            }
            else
            {
                MoveDirectoryWithOverwriteBackup(tempLinkPath, destIoPath);
            }
        }
        catch
        {
            try
            {
                if (Directory.Exists(tempLinkPath))
                {
                    Directory.Delete(tempLinkPath, recursive: false);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            throw;
        }
    }

    private static void EnsureSymlinkDoesNotOverwriteOwnTarget(
        FileSystemInfo sourceLink,
        string destIoPath,
        bool ignoreCase)
    {
        var resolvedTarget = SafeResolveLinkTarget(sourceLink);
        if (resolvedTarget is null)
        {
            return;
        }

        var physicalTarget = ResolvePhysicalPath(resolvedTarget.FullName);
        var physicalDest = ResolvePhysicalPath(destIoPath);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var destPrefix = physicalDest.EndsWith(Path.DirectorySeparatorChar)
            ? physicalDest
            : physicalDest + Path.DirectorySeparatorChar;

        if (string.Equals(physicalTarget, physicalDest, comparison) ||
            physicalTarget.StartsWith(destPrefix, comparison))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"无法用符号链接 '{sourceLink.Name}' 覆盖其指向的目标路径。");
        }
    }

    private static string ResolvePhysicalPath(string ioPath)
    {
        if (Directory.Exists(ioPath))
        {
            return ResolvePhysicalDirectoryPath(ioPath);
        }

        var stripped = WindowsLongPath.StripExtendedPrefix(Path.GetFullPath(ioPath));
        var parentDir = Path.GetDirectoryName(stripped);
        var fileName = Path.GetFileName(stripped);
        if (string.IsNullOrEmpty(parentDir) || string.IsNullOrEmpty(fileName))
        {
            return Path.TrimEndingDirectorySeparator(stripped);
        }

        var resolvedParent = ResolvePhysicalDirectoryPath(WindowsLongPath.ToIoPath(parentDir));
        return Path.Combine(resolvedParent, fileName);
    }

    private static void CopyDirectoryRecursive(
        string sourceIoPath,
        string destIoPath,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sourceDir = new DirectoryInfo(sourceIoPath);
        if (sourceDir.LinkTarget is not null)
        {
            CopyDirectorySymlinkSafely(sourceDir, destIoPath, overwrite);
            return;
        }

        if (Directory.Exists(destIoPath))
        {
            var existingDestDir = new DirectoryInfo(destIoPath);
            if (IsLinkOrReparsePoint(existingDestDir))
            {
                if (!overwrite)
                {
                    throw new StorageException(
                        StorageErrorCode.AlreadyExists,
                        $"目标位置已存在同名链接 '{existingDestDir.Name}'。");
                }

                // Replace the directory symlink/junction itself instead of descending into its target.
                Directory.Delete(destIoPath, recursive: false);
            }
        }
        else if (File.Exists(destIoPath) || IsBrokenSymlink(destIoPath))
        {
            var existingDestFile = new FileInfo(destIoPath);
            if (overwrite && IsLinkOrReparsePoint(existingDestFile))
            {
                File.Delete(destIoPath);
            }
            else
            {
                throw new StorageException(
                    StorageErrorCode.NotADirectory,
                    $"无法用文件夹覆盖现有文件 '{existingDestFile.Name}'。");
            }
        }

        Directory.CreateDirectory(destIoPath);

        foreach (var entry in sourceDir.EnumerateFileSystemInfos("*", new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.None,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childDestIoPath = WindowsLongPath.ToIoPath(
                Path.Combine(WindowsLongPath.StripExtendedPrefix(destIoPath), entry.Name));

            if (entry is DirectoryInfo subDir)
            {
                CopyDirectoryRecursive(
                    WindowsLongPath.ToIoPath(subDir.FullName),
                    childDestIoPath,
                    overwrite,
                    cancellationToken);
            }
            else
            {
                CopySingleFileOrSymlink(
                    WindowsLongPath.ToIoPath(entry.FullName),
                    childDestIoPath,
                    overwrite);
            }
        }
    }

    public string ToNativePath(string virtualPath)
    {
        var normalized = StoragePath.Normalize(virtualPath, VolumeId);
        if (normalized == StoragePath.Root)
        {
            return RootNativePath;
        }

        var relative = StoragePath.ToNativeRelativePath(normalized, Path.DirectorySeparatorChar);
        if (IsDriveQualifiedOrRooted(relative))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"Path '{virtualPath}' must be relative to volume '{VolumeId}' and cannot contain a drive qualifier or root prefix.",
                VolumeId,
                normalized);
        }

        var combined = Path.Combine(RootNativePath, relative);
        var fullRoot = Path.GetFullPath(RootNativePath);
        var fullCombined = Path.GetFullPath(combined);

        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(fullCombined, fullRoot, comparison) &&
            !fullCombined.StartsWith(rootWithSep, comparison))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"Resolved path for '{virtualPath}' escapes volume root '{VolumeId}'.",
                VolumeId,
                normalized);
        }

        return fullCombined;
    }

    private static bool IsDriveQualifiedOrRooted(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        if (Path.IsPathRooted(relativePath))
        {
            return true;
        }

        // Guard Windows drive-letter prefixes (e.g., "D:\Data" or "D:Data") even when running on non-Windows hosts.
        if (relativePath.Length >= 2 &&
            char.IsAsciiLetter(relativePath[0]) &&
            relativePath[1] == ':')
        {
            return true;
        }

        return false;
    }

    public static StorageVolumeDto ToVolumeDto(LocalDriveSnapshot snapshot)
    {
        var volumeId = string.IsNullOrWhiteSpace(snapshot.VolumeId)
            ? LocalVolumeId.FromDriveRoot(snapshot.RootNativePath)
            : snapshot.VolumeId;

        return new StorageVolumeDto
        {
            Id = volumeId,
            Name = FormatDisplayName(snapshot),
            Subtitle = FormatSubtitle(snapshot),
            Category = StorageCategory.Local,
            RootFolderId = StorageAddress.Root(volumeId).ToNodeId(),
            RootPath = StoragePath.Root,
            Mounted = snapshot.IsReady,
            ReadOnly = snapshot.IsReadOnly,
            UsedBytes = snapshot.UsedBytes,
            TotalBytes = snapshot.TotalBytes,
            FileSystem = snapshot.FileSystem,
            DriveLetter = snapshot.DriveLetter,
            DriveType = snapshot.DriveType,
            Capabilities = BuildCapabilities(snapshot),
        };
    }

    public static string FormatDisplayName(LocalDriveSnapshot snapshot)
    {
        var label = snapshot.VolumeLabel?.Trim();
        var letter = snapshot.DriveLetter?.Trim();

        if (!string.IsNullOrEmpty(letter))
        {
            if (!string.IsNullOrEmpty(label))
            {
                return $"{label} ({letter})";
            }

            var defaultPrefix = snapshot.DriveType switch
            {
                LocalDriveType.Removable => "可移动磁盘",
                LocalDriveType.Network => "网络驱动器",
                _ => "本地磁盘",
            };
            return $"{defaultPrefix} ({letter})";
        }

        if (!string.IsNullOrEmpty(label))
        {
            return label;
        }

        return snapshot.RootNativePath == "/" ? "本地根目录 (/)" : snapshot.RootNativePath;
    }

    public static string FormatSubtitle(LocalDriveSnapshot snapshot)
    {
        var typeLabel = snapshot.DriveType switch
        {
            LocalDriveType.Removable => "可移动磁盘",
            LocalDriveType.Network => "网络驱动器",
            _ => "本地磁盘",
        };

        return string.IsNullOrWhiteSpace(snapshot.FileSystem)
            ? typeLabel
            : $"{typeLabel} · {snapshot.FileSystem}";
    }

    private static StorageCapabilities BuildCapabilities(
        LocalDriveSnapshot snapshot,
        bool? supportsRecycleBin = null) => new()
    {
        SupportsPosixMode = !OperatingSystem.IsWindows(),
        SupportsRecycleBin = supportsRecycleBin ?? OperatingSystem.IsWindows(),
        SupportsSymlinks = true,
        SupportsDirectoryWatch = true,
        SupportsStreamingRead = true,
        SupportsStreamingWrite = !snapshot.IsReadOnly,
        SupportsCaseSensitiveNames = !OperatingSystem.IsWindows(),
        IsReadOnly = snapshot.IsReadOnly,
    };

    private FileNodeDto BuildNodeDto(
        FileSystemInfo info,
        string virtualPath,
        string? parentPath,
        bool resolveSymlinks,
        FileAttributes attrs,
        bool isHidden)
    {
        var linkTarget = SafeGetLinkTarget(info);
        var isReparsePoint = (attrs & FileAttributes.ReparsePoint) != 0;
        var reparseTag = OperatingSystem.IsWindows() && isReparsePoint
            ? TryGetWindowsReparseTag(info.FullName)
            : 0u;

        const uint IoReparseTagMountPoint = 0xA0000003;
        const uint IoReparseTagSymlink = 0xA000000C;

        var isJunction = reparseTag == IoReparseTagMountPoint;
        var isSymlink = !isJunction && (linkTarget is not null || reparseTag == IoReparseTagSymlink);

        FileSystemInfo? resolvedTarget = null;
        if (resolveSymlinks && (isSymlink || isJunction))
        {
            resolvedTarget = SafeResolveLinkTarget(info);
        }

        var isDirectory = info is DirectoryInfo || resolvedTarget is DirectoryInfo;
        var extension = isDirectory
            ? null
            : ExtractExtension(info.Name, info.Extension);

        var (kind, kindLabel) = ClassifyEntry(info.Name, isDirectory, isSymlink, isJunction, extension);
        var language = isDirectory ? null : DetectLanguage(info.Name, extension);

        long sizeBytes = 0;
        if (!isDirectory)
        {
            if (resolvedTarget is FileInfo resolvedFile)
            {
                sizeBytes = SafeGetLength(resolvedFile);
            }
            else if (info is FileInfo fileInfo)
            {
                sizeBytes = SafeGetLength(fileInfo);
            }
        }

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
            Name = info.Name,
            Kind = kind,
            KindLabel = kindLabel,
            Extension = extension,
            SizeBytes = sizeBytes,
            ModifiedAt = SafeGetTimestamp(() => info.LastWriteTimeUtc),
            CreatedAt = SafeGetTimestamp(() => info.CreationTimeUtc),
            IsHidden = isHidden,
            IsReadOnly = (attrs & FileAttributes.ReadOnly) != 0,
            IsSystem = (attrs & FileAttributes.System) != 0,
            Language = language,
            SymlinkTarget = linkTarget,
            IsSymlink = isSymlink ? true : null,
            IsJunction = isJunction ? true : null,
        };
    }

    private static bool IsBrokenSymlink(string nativePath)
    {
        try
        {
            var info = new FileInfo(nativePath);
            return info.LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static FileAttributes SafeGetAttributes(FileSystemInfo info)
    {
        try
        {
            var attrs = info.Attributes;
            return attrs == (FileAttributes)(-1) ? FileAttributes.Normal : attrs;
        }
        catch
        {
            return FileAttributes.Normal;
        }
    }

    private static bool IsHiddenEntry(string name, FileAttributes attrs) =>
        (attrs & FileAttributes.Hidden) != 0 ||
        (!OperatingSystem.IsWindows() && name.Length > 1 && name[0] == '.');

    private static string? SafeGetLinkTarget(FileSystemInfo info)
    {
        try
        {
            return info.LinkTarget;
        }
        catch
        {
            return null;
        }
    }

    private static FileSystemInfo? SafeResolveLinkTarget(FileSystemInfo info)
    {
        try
        {
            return info.ResolveLinkTarget(returnFinalTarget: true);
        }
        catch
        {
            return null;
        }
    }

    private static long SafeGetLength(FileInfo fileInfo)
    {
        try
        {
            return fileInfo.Length;
        }
        catch
        {
            return 0;
        }
    }

    private static DateTimeOffset SafeGetTimestamp(Func<DateTime> getter)
    {
        try
        {
            var utc = getter();
            return new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        }
        catch
        {
            return DateTimeOffset.UnixEpoch;
        }
    }

    private static string? ExtractExtension(string fileName, string rawExtension)
    {
        var ext = rawExtension.TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }

        // For dotfiles like ".gitignore", Path.GetExtension returns ".gitignore"; keep it as extension so config detection works.
        return ext;
    }

    private static (FileKind Kind, string Label) ClassifyEntry(
        string name,
        bool isDirectory,
        bool isSymlink,
        bool isJunction,
        string? ext)
    {
        if (isDirectory)
        {
            if (isJunction)
            {
                return (FileKind.Folder, "目录联接");
            }

            if (isSymlink)
            {
                return (FileKind.Folder, "符号链接文件夹");
            }

            return (FileKind.Folder, "文件夹");
        }

        if (isSymlink)
        {
            return (FileKind.Symlink, "符号链接");
        }

        var lowerName = name.ToLowerInvariant();
        if (lowerName is "dockerfile" or "makefile" or "cmakelists.txt" or "rakefile" or "gemfile")
        {
            return (FileKind.Code, "源代码");
        }

        if (lowerName is "license" or "readme" or "changelog" or "notice")
        {
            return (FileKind.Document, "文稿");
        }

        return ext switch
        {
            "cs" or "csx" or "ts" or "tsx" or "js" or "jsx" or "mjs" or "cjs"
                or "py" or "go" or "rs" or "cpp" or "cc" or "cxx" or "c" or "h" or "hpp"
                or "java" or "kt" or "kts" or "swift" or "rb" or "php"
                or "sh" or "bash" or "zsh" or "ps1" or "psm1" or "bat" or "cmd"
                or "sql" or "html" or "htm" or "css" or "scss" or "less"
                or "vue" or "svelte" or "xaml" or "razor" or "csproj" or "sln" or "props" or "targets"
                => (FileKind.Code, "源代码"),
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "svg" or "ico"
                or "heic" or "heif" or "tif" or "tiff" or "avif" or "psd" or "raw"
                => (FileKind.Image, "图像"),
            "md" or "markdown" or "txt" or "pdf" or "doc" or "docx" or "xls" or "xlsx"
                or "ppt" or "pptx" or "rtf" or "csv" or "tsv" or "odt" or "ods" or "odp" or "epub" or "log"
                => (FileKind.Document, "文稿"),
            "zip" or "rar" or "7z" or "tar" or "gz" or "tgz" or "bz2" or "xz" or "zst"
                or "cab" or "iso" or "dmg" or "msi" or "nupkg"
                => (FileKind.Archive, "归档文件"),
            "mp4" or "mkv" or "mov" or "avi" or "webm" or "wmv" or "flv" or "m4v" or "mpeg" or "mpg"
                => (FileKind.Video, "视频"),
            "mp3" or "wav" or "flac" or "aac" or "ogg" or "m4a" or "wma" or "opus" or "aiff"
                => (FileKind.Audio, "音频"),
            "json" or "jsonc" or "yaml" or "yml" or "toml" or "xml" or "ini" or "conf" or "config"
                or "cfg" or "env" or "properties" or "editorconfig" or "gitignore" or "gitattributes" or "dockerignore"
                => (FileKind.Config, "配置文件"),
            "exe" => (FileKind.Binary, "应用程序"),
            "dll" => (FileKind.Binary, "动态链接库"),
            _ => (FileKind.Binary, ext is null ? "文件" : $"{ext.ToUpperInvariant()} 文件"),
        };
    }

    private static string? DetectLanguage(string name, string? ext)
    {
        var lowerName = name.ToLowerInvariant();
        if (lowerName == "dockerfile") return "dockerfile";
        if (lowerName == "makefile") return "makefile";

        return ext switch
        {
            "cs" or "csx" => "csharp",
            "ts" or "tsx" => "typescript",
            "js" or "jsx" or "mjs" or "cjs" => "javascript",
            "py" => "python",
            "go" => "go",
            "rs" => "rust",
            "c" or "h" => "c",
            "cpp" or "cc" or "cxx" or "hpp" => "cpp",
            "java" => "java",
            "kt" or "kts" => "kotlin",
            "swift" => "swift",
            "rb" => "ruby",
            "php" => "php",
            "sh" or "bash" or "zsh" => "shell",
            "ps1" or "psm1" => "powershell",
            "bat" or "cmd" => "batch",
            "sql" => "sql",
            "html" or "htm" => "html",
            "css" => "css",
            "scss" => "scss",
            "less" => "less",
            "xml" or "xaml" or "csproj" or "props" or "targets" => "xml",
            "json" or "jsonc" => "json",
            "yaml" or "yml" => "yaml",
            "toml" => "toml",
            "ini" or "conf" or "cfg" or "env" or "properties" => "ini",
            "md" or "markdown" => "markdown",
            "txt" or "log" => "plaintext",
            _ => null,
        };
    }

    private static uint TryGetWindowsReparseTag(string nativePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        try
        {
            var handle = FindFirstFileW(nativePath, out var findData);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return 0;
            }

            try
            {
                return findData.dwReserved0;
            }
            finally
            {
                FindClose(handle);
            }
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Win32FindData
    {
        public uint dwFileAttributes;
        public Win32FileTime ftCreationTime;
        public Win32FileTime ftLastAccessTime;
        public Win32FileTime ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindData lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);
}
