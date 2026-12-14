using System.Security.AccessControl;
using DokanNet;
using Access = DokanNet.FileAccess;
using static DokanNet.DokanResult;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// A read-only translation layer. Never forward a Windows path directly to the provider:
/// walk the exported namespace and keep the exact POSIX spelling and opened file handle.
/// </summary>
internal class ReadOnlyNfsDrive(NfsStorageProvider provider, CancellationToken lifetime, Action stopped)
    : IDokanOperations
{
    protected NfsStorageProvider Provider => provider;
    protected virtual bool Writable => false;
    internal const string FileSystemName = "FilerNFS";
    protected const Access ReadAccess = Access.ReadData | Access.ReadAttributes | Access.ReadExtendedAttributes |
        Access.ReadPermissions | Access.Execute | Access.Synchronize | Access.GenericRead | Access.GenericExecute;

    protected const Access DataRead = Access.ReadData | Access.GenericRead;
    protected const Access Reader = DataRead | Access.Execute | Access.GenericExecute;

    private sealed class Handle(FileNodeDto node, Stream? stream, bool canRead, Action? release)
    {
        public FileNodeDto Node { get; } = node;
        public Stream? Stream { get; private set; } = stream;
        public bool CanRead { get; } = canRead;
        public bool Cleaned { get; private set; }

        public void Cleanup()
        {
            if (Cleaned) return;
            Cleaned = true;
            release?.Invoke();
        }

        public void Close()
        {
            Cleanup();
            Stream?.Dispose();
            Stream = null;
        }
    }

    private sealed class ReadGroup(bool shared)
    {
        public bool Shared { get; } = shared;
        public int Count { get; set; } = 1;
    }

    // Only data readers and executors participate on this write-protected drive.
    // Scope by mount and NFS object identity so case aliases and hard links agree.
    private readonly Dictionary<(ulong FileSystem, ulong Inode), ReadGroup> _readers = new();

    private Action? TryReserveRead((ulong FileSystem, ulong Inode) key, bool shareRead)
    {
        lock (_readers)
        {
            if (_readers.TryGetValue(key, out var existing))
            {
                if (!shareRead || !existing.Shared) return null;
                existing.Count++;
            }
            else
            {
                _readers.Add(key, new ReadGroup(shareRead));
            }
        }

        return () =>
        {
            lock (_readers)
            {
                if (--_readers[key].Count == 0) _readers.Remove(key);
            }
        };
    }

    private static readonly ListDirectoryOptions Listing = new()
    {
        IncludeHidden = true,
        ResolveSymlinks = false,
        StrictAttributes = true,
    };

    internal static bool Representable(string name)
    {
        if (name.Length is 0 or > 255 || name[^1] is ' ' or '.' ||
            name.Any(c => c < 32 || "\\/:*?\"<>|".Contains(c)))
        {
            return false;
        }

        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    protected IEnumerable<FileNodeDto> Children(string parent, CancellationToken ct)
    {
        var listing = provider.ListDirectoryAsync(parent, Listing, ct).GetAwaiter().GetResult();
        // Do not let the server's listing order choose a winner for ambiguous Windows names.
        foreach (var group in listing.Entries.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var node = group.First();
            if (group.Skip(1).Any() || !Representable(node.Name) || !node.IsRegularDriveEntry ||
                node.VolumeId != provider.VolumeId || node.ParentPath != parent ||
                node.Path != (parent == "/" ? "/" : parent + "/") + node.Name)
            {
                continue;
            }

            yield return node;
        }
    }

    // Creation must distinguish a missing leaf from one hidden by the Windows projection.
    // A filtered directory listing alone cannot safely make this distinction.
    protected (string Path, FileNodeDto? Existing) ResolveLeaf(string fileName, CancellationToken ct)
    {
        var split = fileName.LastIndexOf('\\');
        if (split < 0 || fileName.StartsWith(@"\\", StringComparison.Ordinal) || !fileName.StartsWith('\\') ||
            !Representable(fileName[(split + 1)..]))
            throw new StorageException(StorageErrorCode.InvalidPath, "无效的盘符路径。");
        var name = fileName[(split + 1)..];
        var parent = Resolve(split == 0 ? @"\" : fileName[..split], ct);
        if (parent.Kind != FileKind.Folder)
            throw new StorageException(StorageErrorCode.NotADirectory, "路径不是目录。");
        var prefix = parent.Path == "/" ? "/" : parent.Path + "/";
        var listing = provider.ListDirectoryAsync(parent.Path, Listing, ct).GetAwaiter().GetResult();
        var matches = listing.Entries.Where(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length == 0) return (prefix + name, null);
        var node = matches[0];
        if (matches.Length != 1 || !node.IsRegularDriveEntry || !Representable(node.Name) ||
            node.VolumeId != provider.VolumeId || node.ParentPath != parent.Path || node.Path != prefix + node.Name)
            throw new StorageException(StorageErrorCode.PermissionDenied, "该项目无法安全映射到 Windows 盘符。");
        return (prefix + name, node);
    }

    protected FileNodeDto Resolve(string fileName, CancellationToken ct)
    {
        if (fileName == @"\") return provider.GetNodeAsync("/", ct).GetAwaiter().GetResult();
        if (!fileName.StartsWith('\\')) throw new StorageException(StorageErrorCode.InvalidPath, "无效的盘符路径。");
        var parts = fileName[1..].Split('\\');
        if (!parts.All(Representable)) throw new StorageException(StorageErrorCode.InvalidPath, "无效的盘符路径。");

        FileNodeDto? node = null;
        foreach (var part in parts)
        {
            if (node != null && node.Kind != FileKind.Folder)
                throw new StorageException(StorageErrorCode.NotADirectory, "路径不是目录。");
            node = Children(node?.Path ?? "/", ct).FirstOrDefault(n =>
                string.Equals(n.Name, part, StringComparison.OrdinalIgnoreCase))
                ?? throw new StorageException(StorageErrorCode.PathNotFound, "未找到文件。");
        }

        return node!;
    }

    protected FileInformation Describe(FileNodeDto node) => new()
    {
        FileName = node.Path == "/" ? @"\" : node.Name,
        Attributes = (Writable ? 0 : FileAttributes.ReadOnly) |
            (node.IsHidden == true ? FileAttributes.Hidden : 0) |
            (node.Kind == FileKind.Folder ? FileAttributes.Directory :
                Writable && node.IsHidden != true ? FileAttributes.Normal : 0),
        Length = node.SizeBytes,
        CreationTime = node.CreatedAt.UtcDateTime,
        LastWriteTime = node.ModifiedAt.UtcDateTime,
        LastAccessTime = (node.AccessedAt ?? node.ModifiedAt).UtcDateTime,
    };

    // Dokan calls on native worker threads. Keep exceptions inside the callback boundary.
    protected NtStatus Run(Func<CancellationToken, NtStatus> operation)
    {
        try
        {
            if (lifetime.IsCancellationRequested || provider.Config.ReadOnly == Writable ||
                provider.Config.Protocol != NfsConfigValidator.DefaultProtocol ||
                (Writable && provider.Config.DirectoryCache)) return NotReady;
            if (!provider.IsMounted || provider.ConnectionState != VolumeConnectionState.Connected)
            {
                stopped();
                return NotReady;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            return operation(timeout.Token);
        }
        catch (OperationCanceledException) { return NotReady; }
        catch (Exception error)
        {
            var ex = StorageErrorMapper.FromException(error, provider.VolumeId,
                context: StorageErrorContext.FromNfsConfig(provider.Config));
            if (ex.ErrorCode is StorageErrorCode.NetworkUnreachable or StorageErrorCode.NetworkTimeout or StorageErrorCode.VolumeNotMounted)
                stopped();
            return ex.ErrorCode switch
            {
                StorageErrorCode.PermissionDenied or StorageErrorCode.ReadOnlyVolume => AccessDenied,
                StorageErrorCode.AlreadyExists => FileExists,
                StorageErrorCode.InsufficientSpace => DiskFull,
                StorageErrorCode.DirectoryNotEmpty => DirectoryNotEmpty,
                StorageErrorCode.VolumeNotMounted or StorageErrorCode.NetworkTimeout or
                    StorageErrorCode.NetworkUnreachable or StorageErrorCode.Cancelled => NotReady,
                StorageErrorCode.InvalidPath => InvalidName,
                StorageErrorCode.PathNotFound => FileNotFound,
                StorageErrorCode.NotADirectory => NotADirectory,
                _ => Error,
            };
        }
    }

    public virtual NtStatus CreateFile(string fileName, Access access, FileShare share, FileMode mode,
        FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        if (mode != FileMode.Open || (access & ~ReadAccess) != 0 ||
            options.HasFlag(FileOptions.DeleteOnClose) || info.DeletePending) return AccessDenied;

        return Run(ct =>
        {
            if (info.Context is not null) return InvalidHandle;
            var node = Resolve(fileName, ct);
            if (info.IsDirectory && node.Kind != FileKind.Folder) return NotADirectory;
            info.IsDirectory = node.Kind == FileKind.Folder;
            if (info.IsDirectory || (access & Reader) == 0)
            {
                info.Context = new Handle(node, null, false, null);
                return Success;
            }

            if (node.Inode is not { } inode) return FileNotFound;
            var release = TryReserveRead((node.NfsFileSystemId, inode), share.HasFlag(FileShare.Read));
            if (release is null) return SharingViolation;

            // Reserve before OPEN, but never hold the sharing lock across network I/O.
            Stream? stream = null;
            try
            {
                stream = provider.OpenDriveReadAsync(node, ct).GetAwaiter().GetResult();
                ct.ThrowIfCancellationRequested();
                info.Context = new Handle(node, stream, (access & DataRead) != 0, release);
                return Success;
            }
            catch
            {
                release();
                stream?.Dispose();
                throw;
            }
        });
    }

    public virtual NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        int total = 0;
        var status = Run(ct =>
        {
            if (offset < 0) return InvalidParameter;
            if (info.Context is not Handle handle || handle.Node.Kind == FileKind.Folder) return InvalidHandle;
            lock (handle)
            {
                if (handle.Cleaned && !info.PagingIo) return InvalidHandle;
                if (!handle.CanRead && !info.PagingIo) return AccessDenied;
                if (handle.Stream is not { } stream) return AccessDenied;
                if (offset >= stream.Length) return Success;
                stream.Seek(offset, SeekOrigin.Begin);
                while (total < buffer.Length)
                {
                    int read = stream.ReadAsync(buffer, total, buffer.Length - total, ct).GetAwaiter().GetResult();
                    if (read == 0) break;
                    total += read;
                }
            }

            ct.ThrowIfCancellationRequested();
            return Success;
        });
        bytesRead = status == Success ? total : 0;
        return status;
    }

    public virtual NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        FileInformation result = default;
        var status = Run(ct =>
        {
            result = Describe(info.Context is Handle h ? h.Node : Resolve(fileName, ct));
            return Success;
        });
        fileInfo = result;
        return status;
    }

    public virtual NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info)
    {
        var result = new List<FileInformation>();
        var status = Run(ct =>
        {
            var node = Resolve(fileName, ct);
            if (node.Kind != FileKind.Folder) return NotADirectory;
            if (info.Context is Handle h &&
                (node.Inode != h.Node.Inode || node.NfsFileSystemId != h.Node.NfsFileSystemId)) return InvalidHandle;
            result.AddRange(Children(node.Path, ct).Select(Describe));
            return Success;
        });
        files = result;
        return status;
    }

    // Let Dokan perform native wildcard matching over the filtered FindFiles result.
    public NtStatus FindFilesWithPattern(string path, string pattern, out IList<FileInformation> files, IDokanFileInfo info)
    {
        files = [];
        return NotImplemented;
    }

    public NtStatus GetVolumeInformation(out string label, out FileSystemFeatures features, out string fileSystem,
        out uint maxComponentLength, IDokanFileInfo info)
    {
        label = "Filer NFS";
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk;
        if (!Writable) features |= FileSystemFeatures.ReadOnlyVolume;
        fileSystem = FileSystemName;
        maxComponentLength = 255;
        return Success;
    }

    public NtStatus GetDiskFreeSpace(out long available, out long total, out long free, IDokanFileInfo info)
    {
        var volume = provider.ToVolumeDtoSnapshot();
        total = volume.TotalBytes;
        free = Math.Max(0, total - volume.UsedBytes);
        available = Writable ? free : 0;
        return Success;
    }

    public NtStatus Mounted(string mountPoint, IDokanFileInfo info) => Success;

    public NtStatus Unmounted(IDokanFileInfo info)
    {
        stopped();
        return Success;
    }

    // Cleanup drops the share reservation; paging reads can still arrive until CloseFile.
    // Neither callback may act on DeletePending on a read-only mount.
    public virtual void Cleanup(string path, IDokanFileInfo info)
    {
        if (info.Context is Handle handle)
        {
            lock (handle) handle.Cleanup();
        }
    }

    public virtual void CloseFile(string path, IDokanFileInfo info)
    {
        if (info.Context is Handle handle)
        {
            lock (handle) handle.Close();
        }
        info.Context = null;
    }

    public virtual NtStatus FlushFileBuffers(string path, IDokanFileInfo info) => Success;
    public virtual NtStatus WriteFile(string path, byte[] buffer, out int written, long offset, IDokanFileInfo info)
    {
        written = 0;
        return AccessDenied;
    }

    public virtual NtStatus DeleteFile(string path, IDokanFileInfo info) => AccessDenied;
    public virtual NtStatus DeleteDirectory(string path, IDokanFileInfo info) => AccessDenied;
    public virtual NtStatus MoveFile(string path, string target, bool replace, IDokanFileInfo info) => AccessDenied;
    public virtual NtStatus SetAllocationSize(string path, long length, IDokanFileInfo info) => AccessDenied;
    public virtual NtStatus SetEndOfFile(string path, long length, IDokanFileInfo info) => AccessDenied;
    public NtStatus SetFileAttributes(string path, FileAttributes attributes, IDokanFileInfo info) => AccessDenied;
    public virtual NtStatus SetFileTime(string path, DateTime? created, DateTime? accessed, DateTime? written, IDokanFileInfo info) => AccessDenied;
    public NtStatus SetFileSecurity(string path, FileSystemSecurity security, AccessControlSections sections, IDokanFileInfo info) => AccessDenied;
    public NtStatus GetFileSecurity(string path, out FileSystemSecurity? security, AccessControlSections sections, IDokanFileInfo info)
    {
        security = null;
        return NotImplemented;
    }

    public NtStatus LockFile(string path, long offset, long length, IDokanFileInfo info) => NotImplemented;
    public NtStatus UnlockFile(string path, long offset, long length, IDokanFileInfo info) => NotImplemented;
    public NtStatus FindStreams(string path, out IList<FileInformation> streams, IDokanFileInfo info)
    {
        streams = [];
        return NotImplemented;
    }
}
