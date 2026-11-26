using System.Runtime.InteropServices;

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
        var nativePath = ToNativePath(normalizedPath);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (Directory.Exists(nativePath))
                {
                    var dirInfo = new DirectoryInfo(nativePath);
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

                if (File.Exists(nativePath) || IsBrokenSymlink(nativePath))
                {
                    var fileInfo = new FileInfo(nativePath);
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
