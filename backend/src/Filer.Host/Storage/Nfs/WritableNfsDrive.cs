using System.Collections.Concurrent;
using DokanNet;
using NfsSharp.Protocol;
using Access = DokanNet.FileAccess;
using static DokanNet.DokanResult;

namespace Filer.Host.Storage.Nfs;

// Extra NFSv3 operations; an ordinary storage session cannot silently opt into drive writes.
internal interface INfsDriveWriter
{
    Task<NfsAccessMode> AccessAsync(string path, NfsAccessMode desired, CancellationToken ct);
    Task<NfsWriteResult> WriteAsync(byte[] handle, ulong offset, ReadOnlyMemory<byte> data, CancellationToken ct);
    Task<NfsCommitResult> CommitAsync(string path, ulong offset, uint count, CancellationToken ct);
}

/// <summary>Explicit, session-scoped writable projection. No dirty file data is retained between callbacks.</summary>
internal sealed class WritableNfsDrive(NfsStorageProvider provider, CancellationToken lifetime, Action stopped)
    : ReadOnlyNfsDrive(provider, lifetime, stopped)
{
    protected override bool Writable => true;
    private const Access WriteData = Access.WriteData | Access.GenericWrite;
    private const Access Writer = WriteData | Access.AppendData;
    private const Access Allowed = ReadAccess | Writer | Access.WriteAttributes | Access.WriteExtendedAttributes |
        Access.Delete | Access.DeleteChild;
    private const int ChunkSize = 64 * 1024;

    private sealed class Entry(FileNodeDto node, byte[]? fileHandle, Access access, FileShare share)
    {
        public FileNodeDto Node { get; } = node;
        public string Path { get; set; } = node.Path;
        public byte[]? FileHandle { get; } = fileHandle;
        public Access Rights { get; } = access;
        public FileShare Share { get; } = share;
        public bool Directory => Node.Kind == FileKind.Folder;
        public bool Cleaned { get; set; }
        public bool DeleteRequested { get; set; }
        public bool WriteFailed { get; set; }
        public bool Has(Access flags) => (Rights & flags) != 0;
        public FileShare Needs =>
            (Has(Reader) ? FileShare.Read : 0) |
            (Has(Writer) ? FileShare.Write : 0) |
            (Has(Access.Delete) ? FileShare.Delete : 0);
    }

    // A single cancellable gate orders opens, share tests, append, resize and rename on this
    // mapping only. A stalled RPC must not leave other callbacks waiting past their timeouts.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Entry, byte> _entries = new();
    private INfsDriveWriter Io => (INfsDriveWriter)Provider.Session;

    private NtStatus Serialized(Func<CancellationToken, NtStatus> action) => Run(ct =>
    {
        if (Provider.Session is not INfsDriveWriter) return NotReady;
        _gate.Wait(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return action(ct);
        }
        finally { _gate.Release(); }
    });

    private static bool Same(FileNodeDto left, FileNodeDto right) =>
        left.Inode != null && left.Inode == right.Inode && left.NfsFileSystemId == right.NfsFileSystemId &&
        (left.Kind == FileKind.Folder) == (right.Kind == FileKind.Folder);

    private static bool Same(FileNodeDto node, NfsFattr? attr) =>
        attr != null && node.Inode != null && node.Inode == attr.FileId && node.NfsFileSystemId == attr.FileSystemId &&
        attr.Type == (node.Kind == FileKind.Folder ? NfsType.Dir : NfsType.Reg);

    private static string Relative(string path) => NfsStorageProvider.ToNfsRelativePath(path);

    // NFSv3 ACCESS3_DELETE concerns a directory entry, not write access to the child.
    private bool CanRemove(string path, CancellationToken ct)
    {
        if (StoragePath.GetParentPathPosix(path) is not { } parent) return false;
        const NfsAccessMode required = NfsAccessMode.Lookup | NfsAccessMode.Delete;
        return (Io.AccessAsync(Relative(parent), required, ct).GetAwaiter().GetResult() & required) == required;
    }

    private bool Conflicts(Entry next) => _entries.Keys.Any(other =>
        Same(next.Node, other.Node) && (other.DeleteRequested ||
            (next.Needs != 0 && other.Needs != 0 &&
                ((next.Needs & ~other.Share) != 0 || (other.Needs & ~next.Share) != 0))));

    // NFSv3 SETATTR supports a ctime guard, but REMOVE and RENAME have no inode guard.
    // Check the opened object immediately before every path-based change.
    private NfsFattr Current(Entry entry, CancellationToken ct)
    {
        var attr = Provider.Session.GetItemAttributesAsync(Relative(entry.Path), ct).GetAwaiter().GetResult();
        if (!Same(entry.Node, attr))
            throw new StorageException(StorageErrorCode.PathNotFound, "文件已被替换，请重新打开。");
        return attr;
    }

    private NtStatus SetAttributes(Entry entry, NfsSetAttributes attrs, CancellationToken ct)
    {
        if (Current(entry, ct).CtimeTimestamp is not { } guard) return AccessDenied;
        Provider.Session.SetAttributesGuardedAsync(Relative(entry.Path), attrs, guard, ct).GetAwaiter().GetResult();
        return Success;
    }

    public override NtStatus CreateFile(string fileName, Access access, FileShare share, FileMode mode,
        FileOptions options, FileAttributes attributes, IDokanFileInfo info) => Serialized(ct =>
    {
        if (info.Context != null) return InvalidHandle;
        if ((access & ~Allowed) != 0 || !Enum.IsDefined(mode)) return AccessDenied;
        var delete = options.HasFlag(FileOptions.DeleteOnClose) || info.DeletePending;
        if (delete && (access & Access.Delete) == 0) return AccessDenied;
        if (mode is (FileMode.Create or FileMode.Truncate) && (access & WriteData) == 0) return AccessDenied;
        if (mode == FileMode.Append && (info.IsDirectory || (access & Writer) == 0)) return AccessDenied;

        var (requested, node) = fileName == @"\" ? ("/", Resolve(fileName, ct)) : ResolveLeaf(fileName, ct);
        bool existed = node != null;
        if (node == null)
        {
            if (mode is FileMode.Open or FileMode.Truncate) return FileNotFound;
            if (!info.IsDirectory && (access & Writer) == 0) return AccessDenied;
        }
        else if (mode == FileMode.CreateNew) return FileExists;

        // Reject a denied delete right before creating or truncating anything, including DeleteOnClose.
        if ((access & Access.Delete) != 0 && !CanRemove(requested, ct)) return AccessDenied;
        node ??= info.IsDirectory
            ? Provider.CreateDirectoryAsync(requested, cancellationToken: ct).GetAwaiter().GetResult()
            : Provider.CreateFileAsync(requested, cancellationToken: ct).GetAwaiter().GetResult();

        if (node.Inode == null || !node.IsRegularDriveEntry) return AccessDenied;
        if (info.IsDirectory && node.Kind != FileKind.Folder) return NotADirectory;
        info.IsDirectory = node.Kind == FileKind.Folder;
        if (info.IsDirectory && (mode is FileMode.Append or FileMode.Truncate ||
            (existed && mode == FileMode.Create) || (node.Path == "/" && delete))) return AccessDenied;

        byte[]? handle = null;
        if (!info.IsDirectory && (access & (Reader | Writer)) != 0)
        {
            var path = Relative(node.Path);
            var desired = NfsAccessMode.None;
            if ((access & DataRead) != 0) desired |= NfsAccessMode.Read;
            if ((access & (Access.Execute | Access.GenericExecute)) != 0) desired |= NfsAccessMode.Execute;
            if ((access & Writer) != 0) desired |= NfsAccessMode.Extend;
            if ((access & WriteData) != 0) desired |= NfsAccessMode.Modify;
            if ((Io.AccessAsync(path, desired, ct).GetAwaiter().GetResult() & desired) != desired) return AccessDenied;
            var opened = Provider.Session.OpenFileAsync(path, ct).GetAwaiter().GetResult();
            if (!Same(node, opened.Attr) || opened.Handle.Length == 0) return FileNotFound;
            handle = opened.Handle;
        }
        if (mode == FileMode.Append) access = (access & ~WriteData) | Access.AppendData;
        var entry = new Entry(node, handle, access, share) { DeleteRequested = delete };
        if (Conflicts(entry)) return SharingViolation;
        if (existed && mode is (FileMode.Create or FileMode.Truncate))
        {
            var resized = SetAttributes(entry, new NfsSetAttributes { Size = 0 }, ct);
            if (resized != Success) return resized;
        }
        _entries.TryAdd(entry, 0);
        info.Context = entry;
        return existed && mode is (FileMode.Create or FileMode.OpenOrCreate) ? AlreadyExists : Success;
    });

    public override NtStatus ReadFile(string path, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        var total = 0;
        var result = Serialized(ct =>
        {
            if (offset < 0 || offset > long.MaxValue - buffer.Length) return InvalidParameter;
            if (info.Context is not Entry e || e.Directory || (e.Cleaned && !info.PagingIo)) return InvalidHandle;
            if (e.FileHandle == null || (!e.Has(DataRead) && !(info.PagingIo && e.Has(Reader)))) return AccessDenied;
            while (total < buffer.Length)
            {
                var chunk = Math.Min(ChunkSize, buffer.Length - total);
                var (count, eof) = Provider.Session.ReadAtAsync(e.FileHandle, (ulong)(offset + total),
                    buffer, total, chunk, ct).GetAwaiter().GetResult();
                if (count < 0 || count > chunk || (count == 0 && !eof)) return Error;
                total += count;
                if (eof) break;
            }
            return Success;
        });
        bytesRead = result == Success ? total : 0;
        return result;
    }

    public override NtStatus WriteFile(string path, byte[] buffer, out int written, long offset, IDokanFileInfo info)
    {
        var total = 0;
        var result = Serialized(ct =>
        {
            if (info.Context is not Entry e || e.Directory || (e.Cleaned && !info.PagingIo)) return InvalidHandle;
            if (e.FileHandle == null || !e.Has(Writer)) return AccessDenied;
            if (e.WriteFailed) return Error;
            var length = Current(e, ct).Size;
            if (length < 0) return Error;
            if (!info.PagingIo && (info.WriteToEndOfFile || !e.Has(WriteData))) offset = length;
            if (offset < 0 || offset > long.MaxValue - buffer.Length) return InvalidParameter;
            // The cache manager must not extend a file after a concurrent truncate.
            var count = info.PagingIo ? (int)Math.Clamp(length - offset, 0, buffer.Length) : buffer.Length;
            while (total < count)
            {
                var chunk = Math.Min(ChunkSize, count - total);
                var position = (ulong)(offset + total);
                // Once sent, a failed request can have modified the server. Never acknowledge
                // a later flush/rename as successful after a short or uncertain write.
                e.WriteFailed = true;
                var reply = Io.WriteAsync(e.FileHandle, position, buffer.AsMemory(total, chunk), ct).GetAwaiter().GetResult();
                if (reply.Count <= 0 || reply.Count > chunk || reply.WriteVerifier.Length != 8) return Error;
                if (reply.Committed != NfsWriteStableHow.FileSync)
                {
                    Current(e, ct);
                    var commit = Io.CommitAsync(Relative(e.Path), position, (uint)reply.Count, ct).GetAwaiter().GetResult();
                    if (!reply.WriteVerifier.AsSpan().SequenceEqual(commit.WriteVerifier)) return Error;
                }
                total += reply.Count;
                e.WriteFailed = false;
            }
            return Success;
        });
        written = result == Success ? total : 0;
        return result;
    }

    public override NtStatus FlushFileBuffers(string path, IDokanFileInfo info) =>
        Serialized(_ => info.Context is not Entry e ? InvalidHandle : e.WriteFailed ? Error : Success);

    private NtStatus Resize(long length, bool allocation, IDokanFileInfo info) => Serialized(ct =>
    {
        if (length < 0) return InvalidParameter;
        if (info.Context is not Entry e || e.Directory || e.Cleaned) return InvalidHandle;
        if (!e.Has(WriteData)) return AccessDenied;
        if (e.WriteFailed) return Error;
        if (allocation && length >= Current(e, ct).Size) return Success;
        return SetAttributes(e, new NfsSetAttributes { Size = (ulong)length }, ct);
    });

    public override NtStatus SetAllocationSize(string path, long length, IDokanFileInfo info) => Resize(length, true, info);
    public override NtStatus SetEndOfFile(string path, long length, IDokanFileInfo info) => Resize(length, false, info);

    public override NtStatus SetFileTime(string path, DateTime? created, DateTime? accessed, DateTime? written,
        IDokanFileInfo info) => Serialized(ct =>
    {
        if (info.Context is not Entry e || e.Cleaned) return InvalidHandle;
        if (!e.Has(Access.WriteAttributes | Access.GenericWrite)) return AccessDenied;
        if (!accessed.HasValue && !written.HasValue) return created.HasValue ? NotImplemented : Success;
        return SetAttributes(e, new NfsSetAttributes { Atime = accessed?.ToUniversalTime(), Mtime = written?.ToUniversalTime() }, ct);
    });

    public override NtStatus GetFileInformation(string path, out FileInformation fileInfo, IDokanFileInfo info)
    {
        FileInformation result = default;
        var status = Serialized(ct =>
        {
            var node = info.Context is Entry h
                ? Provider.GetNodeAsync(h.Path, ct).GetAwaiter().GetResult()
                : Resolve(path, ct);
            if (info.Context is Entry e && !Same(e.Node, node)) return InvalidHandle;
            result = Describe(node);
            return Success;
        });
        fileInfo = result;
        return status;
    }

    public override NtStatus FindFiles(string path, out IList<FileInformation> files, IDokanFileInfo info)
    {
        var result = new List<FileInformation>();
        var status = Serialized(ct =>
        {
            var node = Resolve(path, ct);
            if (node.Kind != FileKind.Folder) return NotADirectory;
            if (info.Context is Entry e && !Same(e.Node, node)) return InvalidHandle;
            result.AddRange(Children(node.Path, ct).Select(Describe));
            return Success;
        });
        files = result;
        return status;
    }

    private NtStatus MayRemove(Entry e, string path, bool directory, CancellationToken ct)
    {
        if (e.Cleaned || e.Directory != directory) return InvalidHandle;
        if (!e.Has(Access.Delete) || e.Path == "/") return AccessDenied;
        var node = Resolve(path, ct);
        if (node.Path != e.Path || !Same(node, e.Node)) return InvalidHandle;
        if (_entries.Keys.Any(h => h != e && Same(h.Node, node) && !h.Share.HasFlag(FileShare.Delete)))
            return SharingViolation;
        if (!CanRemove(e.Path, ct)) return AccessDenied;
        if (directory && Provider.ListDirectoryAsync(e.Path, new ListDirectoryOptions
            { IncludeHidden = true, ResolveSymlinks = false, StrictAttributes = true }, ct)
            .GetAwaiter().GetResult().Entries.Count > 0) return DirectoryNotEmpty;
        return Success;
    }

    private NtStatus RequestRemoval(string path, bool directory, IDokanFileInfo info) => Serialized(ct =>
    {
        if (info.Context is not Entry e) return InvalidHandle;
        // A failed recheck (including an ACCESS exception) must not leave a previous request armed.
        e.DeleteRequested = false;
        if (!info.DeletePending) return Success;
        var status = MayRemove(e, path, directory, ct);
        e.DeleteRequested = status == Success;
        return status;
    });

    public override NtStatus DeleteFile(string path, IDokanFileInfo info) => RequestRemoval(path, false, info);
    public override NtStatus DeleteDirectory(string path, IDokanFileInfo info) => RequestRemoval(path, true, info);

    public override NtStatus MoveFile(string path, string target, bool replace, IDokanFileInfo info) => Serialized(ct =>
    {
        if (info.Context is not Entry e || e.Cleaned) return InvalidHandle;
        if (!e.Has(Access.Delete) || e.Path == "/" || e.DeleteRequested) return AccessDenied;
        if (e.WriteFailed) return Error;
        var source = Resolve(path, ct);
        if (source.Path != e.Path || !Same(source, e.Node)) return InvalidHandle;
        var (requested, destination) = ResolveLeaf(target, ct);
        if (requested == e.Path) return Success;
        if (requested.StartsWith(e.Path + "/", StringComparison.Ordinal)) return AccessDenied;
        if (destination != null && destination.Path != e.Path)
        {
            if (!replace) return FileExists;
            if (e.Directory || destination.Kind == FileKind.Folder || Same(destination, source)) return AccessDenied;
            if (_entries.Keys.Any(h => Same(h.Node, destination) && !h.Share.HasFlag(FileShare.Delete)))
                return SharingViolation;
            requested = destination.Path;
        }
        var moving = _entries.Keys.Where(h => h.Path == e.Path || h.Path.StartsWith(e.Path + "/", StringComparison.Ordinal)).ToList();
        if (moving.Any(h => h != e && !h.Share.HasFlag(FileShare.Delete))) return SharingViolation;
        // Refuse to overwrite a name created or changed since the parent listing.
        // The server still owns the final inter-client race (NFSv3 has no RENAME_NOREPLACE).
        try
        {
            var currentTarget = Provider.GetNodeAsync(requested, ct).GetAwaiter().GetResult();
            if (destination == null || destination.Path == e.Path) return FileExists;
            if (!Same(destination, currentTarget)) return InvalidHandle;
        }
        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.PathNotFound)
        {
            if (destination != null && destination.Path != e.Path) return InvalidHandle;
        }
        Current(e, ct);
        var original = e.Path;
        // A single NFS RENAME performs the replacement. Never delete or stage the destination first.
        Provider.Session.MoveAsync(Relative(original), Relative(requested), ct).GetAwaiter().GetResult();
        foreach (var handle in moving) handle.Path = requested + handle.Path[original.Length..];
        return Success;
    });

    public override void Cleanup(string path, IDokanFileInfo info)
    {
        if (info.Context is not Entry e || e.Cleaned) return;
        try
        {
            if (info.DeletePending && e.DeleteRequested)
            {
                Serialized(ct =>
                {
                    var allowed = MayRemove(e, path, e.Directory, ct);
                    if (allowed != Success) return allowed;
                    Current(e, ct);
                    if (e.Directory) Provider.Session.DeleteDirectoryAsync(Relative(e.Path), false, ct).GetAwaiter().GetResult();
                    else Provider.Session.DeleteFileAsync(Relative(e.Path), ct).GetAwaiter().GetResult();
                    return Success;
                });
            }
        }
        finally
        {
            e.Cleaned = true;
            _entries.TryRemove(e, out _);
        }
    }

    public override void CloseFile(string path, IDokanFileInfo info)
    {
        Cleanup(path, info);
        info.Context = null;
    }
}
