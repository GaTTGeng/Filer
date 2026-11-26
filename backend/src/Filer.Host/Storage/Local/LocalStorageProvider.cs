namespace Filer.Host.Storage.Local;

/// <summary>
/// Local filesystem <see cref="IStorageProvider"/> backed by a mounted OS drive or root volume.
/// </summary>
public sealed class LocalStorageProvider : IStorageProvider
{
    private readonly object _snapshotLock = new();
    private readonly Func<LocalDriveSnapshot?>? _snapshotRefresher;
    private LocalDriveSnapshot _snapshot;

    public LocalStorageProvider(
        LocalDriveSnapshot snapshot,
        Func<LocalDriveSnapshot?>? snapshotRefresher = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var volumeId = string.IsNullOrWhiteSpace(snapshot.VolumeId)
            ? LocalVolumeId.FromDriveRoot(snapshot.RootNativePath)
            : StoragePath.ValidateVolumeId(snapshot.VolumeId);

        _snapshot = snapshot with { VolumeId = volumeId };
        _snapshotRefresher = snapshotRefresher;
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
            return BuildCapabilities(current);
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
        var nativePath = ToNativePath(normalizedPath);
        var includeHidden = options?.IncludeHidden ?? true;

        return Task.Run(() => ListDirectoryCore(normalizedPath, nativePath, includeHidden, cancellationToken), cancellationToken);
    }

    private DirectoryListingDto ListDirectoryCore(
        string normalizedPath,
        string nativePath,
        bool includeHidden,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Directory.Exists(nativePath))
        {
            if (File.Exists(nativePath))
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

        IEnumerable<FileSystemInfo> items;
        try
        {
            items = dirInfo.EnumerateFileSystemInfos();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StorageException(
                StorageErrorCode.PermissionDenied,
                $"Access denied to directory '{normalizedPath}'.",
                VolumeId,
                normalizedPath,
                innerException: ex);
        }

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var attrs = item.Attributes;
                var isHidden = (attrs & FileAttributes.Hidden) != 0;
                if (!includeHidden && isHidden)
                {
                    continue;
                }

                var childPath = StoragePath.Combine(normalizedPath, item.Name);
                entries.Add(BuildNodeDto(item, childPath, normalizedPath));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Skip inaccessible system entries so the rest of the directory remains browsable.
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
        var nativePath = ToNativePath(normalizedPath);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (Directory.Exists(nativePath))
            {
                var dirInfo = new DirectoryInfo(nativePath);
                var parentPath = StoragePath.GetParentPath(normalizedPath);
                var dto = BuildNodeDto(dirInfo, normalizedPath, parentPath);
                if (normalizedPath == StoragePath.Root)
                {
                    var volumeName = FormatDisplayName(CurrentSnapshot);
                    dto = dto with { Name = volumeName };
                }

                return dto;
            }

            if (File.Exists(nativePath))
            {
                var fileInfo = new FileInfo(nativePath);
                var parentPath = StoragePath.GetParentPath(normalizedPath);
                return BuildNodeDto(fileInfo, normalizedPath, parentPath);
            }

            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"Path '{normalizedPath}' was not found.",
                VolumeId,
                normalizedPath);
        }, cancellationToken);
    }

    public Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local directory creation is not yet implemented.",
            VolumeId,
            path);

    public Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local file creation is not yet implemented.",
            VolumeId,
            path);

    public Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local move operation is not yet implemented.",
            VolumeId,
            sourcePath);

    public Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local delete operation is not yet implemented.",
            VolumeId,
            path);

    public Task<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local streaming read is not yet implemented.",
            VolumeId,
            path);

    public Task<Stream> OpenWriteAsync(
        string path,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            "Local streaming write is not yet implemented.",
            VolumeId,
            path);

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

    private static StorageCapabilities BuildCapabilities(LocalDriveSnapshot snapshot) => new()
    {
        SupportsPosixMode = !OperatingSystem.IsWindows(),
        SupportsRecycleBin = OperatingSystem.IsWindows(),
        SupportsSymlinks = true,
        SupportsDirectoryWatch = true,
        SupportsStreamingRead = true,
        SupportsStreamingWrite = !snapshot.IsReadOnly,
        SupportsCaseSensitiveNames = !OperatingSystem.IsWindows(),
        IsReadOnly = snapshot.IsReadOnly,
    };

    private FileNodeDto BuildNodeDto(FileSystemInfo info, string virtualPath, string? parentPath)
    {
        var attrs = info.Attributes;
        var isSymlink = info.LinkTarget is not null || (attrs & FileAttributes.ReparsePoint) != 0;
        var isDirectory = info is DirectoryInfo;
        var extension = isDirectory
            ? null
            : info.Extension.TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(extension))
        {
            extension = null;
        }

        var (kind, kindLabel) = ClassifyEntry(isDirectory, isSymlink, extension);
        var sizeBytes = info is FileInfo fileInfo ? SafeGetLength(fileInfo) : 0;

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
            IsHidden = (attrs & FileAttributes.Hidden) != 0,
            IsReadOnly = (attrs & FileAttributes.ReadOnly) != 0,
            IsSystem = (attrs & FileAttributes.System) != 0,
            SymlinkTarget = info.LinkTarget,
        };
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

    private static (FileKind Kind, string Label) ClassifyEntry(bool isDirectory, bool isSymlink, string? ext)
    {
        if (isSymlink && !isDirectory)
        {
            return (FileKind.Symlink, "符号链接");
        }

        if (isDirectory)
        {
            return (FileKind.Folder, "文件夹");
        }

        return ext switch
        {
            "cs" or "ts" or "tsx" or "js" or "jsx" or "py" or "go" or "rs" or "cpp" or "c" or "h" or "java" or "sh" or "ps1"
                => (FileKind.Code, "源代码"),
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "svg" or "ico" or "heic"
                => (FileKind.Image, "图像"),
            "md" or "txt" or "pdf" or "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "rtf" or "csv"
                => (FileKind.Document, "文稿"),
            "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz"
                => (FileKind.Archive, "归档文件"),
            "mp4" or "mkv" or "mov" or "avi" or "webm" or "wmv"
                => (FileKind.Video, "视频"),
            "mp3" or "wav" or "flac" or "aac" or "ogg" or "m4a"
                => (FileKind.Audio, "音频"),
            "json" or "yaml" or "yml" or "toml" or "xml" or "ini" or "conf" or "config" or "env"
                => (FileKind.Config, "配置文件"),
            _ => (FileKind.Binary, ext is null ? "文件" : $"{ext.ToUpperInvariant()} 文件"),
        };
    }
}
