using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class NfsMutationsAndQuickLookTests
{
    [Fact]
    public async Task CreateDirectoryAsync_CreatesSingleNestedAndPosixMode_OnWritableExport()
    {
        var session = new MutableInMemoryNfsSession();
        var provider = await MountProviderAsync(session, readOnly: false);

        // Simple directory creation
        var created = await provider.CreateDirectoryAsync("/projects");
        Assert.Equal("/projects", created.Path);
        Assert.Equal(FileKind.Folder, created.Kind);
        Assert.Contains("projects", session.CreatedDirectories);

        // Recursive parent creation + custom POSIX mode
        var nested = await provider.CreateDirectoryAsync(
            "/projects/alpha/beta",
            new CreateDirectoryOptions { CreateParents = true, PosixMode = 0x1C0 }); // 0700

        Assert.Equal("/projects/alpha/beta", nested.Path);
        Assert.Equal(0x1C0, nested.PosixMode);
        Assert.Contains("projects/alpha", session.CreatedDirectories);
        Assert.Contains("projects/alpha/beta", session.CreatedDirectories);
        Assert.Contains(("projects/alpha/beta", 0x1C0u), session.ChmodCalls);
    }

    [Fact]
    public async Task Mutations_AreBlockedLocally_OnReadOnlyMount_WithoutIssuingRpc()
    {
        var session = new MutableInMemoryNfsSession();
        session.AddFile("readme.txt", "hello"u8.ToArray());
        var provider = await MountProviderAsync(session, readOnly: true);

        var mkdirEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateDirectoryAsync("/new-dir"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, mkdirEx.ErrorCode);

        var createFileEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateFileAsync("/new.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, createFileEx.ErrorCode);

        var moveEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/readme.txt", "/renamed.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, moveEx.ErrorCode);

        var deleteEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/readme.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, deleteEx.ErrorCode);

        Assert.Empty(session.CreatedDirectories);
        Assert.Empty(session.MoveCalls);
        Assert.Empty(session.DeletedFiles);
        Assert.Empty(session.DeletedDirectories);
    }

    [Fact]
    public async Task CreateDirectoryAsync_MapsServerPermissionDenied_Accurately()
    {
        var session = new MutableInMemoryNfsSession
        {
            MutationException = new NfsException("NFS3ERR_ACCES", 13u),
        };
        var provider = await MountProviderAsync(session, readOnly: false);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateDirectoryAsync("/restricted"));

        Assert.Equal(StorageErrorCode.PermissionDenied, ex.ErrorCode);
    }

    [Fact]
    public async Task MoveAsync_SupportsRenameMoveAndConflictResolutions()
    {
        var session = new MutableInMemoryNfsSession();
        session.AddDirectory("src");
        session.AddDirectory("dst");
        session.AddFile("src/report.txt", "v1"u8.ToArray());
        session.AddFile("dst/report.txt", "existing"u8.ToArray());
        var provider = await MountProviderAsync(session, readOnly: false);

        // Conflict: Fail
        var conflictEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/src/report.txt", "/dst/report.txt", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.AlreadyExists, conflictEx.ErrorCode);
        Assert.Empty(session.MoveCalls);

        // Conflict: Skip returns existing destination without moving source
        var skipped = await provider.MoveAsync("/src/report.txt", "/dst/report.txt", ConflictResolution.Skip);
        Assert.Equal("/dst/report.txt", skipped.Path);
        Assert.Empty(session.MoveCalls);
        Assert.True(session.HasEntry("src/report.txt"));

        // Conflict: KeepBoth renames to "report (2).txt"
        var kept = await provider.MoveAsync("/src/report.txt", "/dst/report.txt", ConflictResolution.KeepBoth);
        Assert.Equal("/dst/report (2).txt", kept.Path);
        Assert.False(session.HasEntry("src/report.txt"));
        Assert.True(session.HasEntry("dst/report (2).txt"));

        // Conflict: Overwrite replaces existing file
        var overwritten = await provider.MoveAsync("/dst/report (2).txt", "/dst/report.txt", ConflictResolution.Overwrite);
        Assert.Equal("/dst/report.txt", overwritten.Path);
        Assert.False(session.HasEntry("dst/report (2).txt"));
        Assert.Equal("v1"u8.ToArray(), session.GetFileBytes("dst/report.txt"));

        // Moving a directory into itself is rejected
        var selfMoveEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/dst", "/dst/nested", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.InvalidOperation, selfMoveEx.ErrorCode);

        // Overwriting a directory with a file is rejected
        var mismatchEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/dst/report.txt", "/src", ConflictResolution.Overwrite));
        Assert.Equal(StorageErrorCode.IsADirectory, mismatchEx.ErrorCode);
    }

    [Fact]
    public async Task MoveAsync_DirectoryOverwrite_RestoresDestinationOnSourceMoveFailure()
    {
        var session = new MutableInMemoryNfsSession();
        session.AddDirectory("src");
        session.AddFile("src/new.txt", "new-content"u8.ToArray());
        session.AddDirectory("dst");
        session.AddFile("dst/precious.txt", "original-content"u8.ToArray());

        // Fail moving the source directory into place (e.g. source parent lacks unlink permission),
        // while allowing the destination rename to backup and rollback.
        session.MoveInterceptor = (src, _) =>
        {
            if (src == "src")
            {
                throw new NfsException("NFS3ERR_ACCES", 13u);
            }
        };

        var provider = await MountProviderAsync(session, readOnly: false);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            provider.MoveAsync("/src", "/dst", ConflictResolution.Overwrite));

        Assert.Equal(StorageErrorCode.PermissionDenied, ex.ErrorCode);
        // Original destination directory and its files must be fully restored!
        Assert.True(session.HasEntry("dst"));
        Assert.True(session.HasEntry("dst/precious.txt"));
        Assert.Equal("original-content"u8.ToArray(), session.GetFileBytes("dst/precious.txt"));
        Assert.True(session.HasEntry("src/new.txt"));
    }

    [Fact]
    public async Task CreateFile_TemplateUsesNfsWriterAndPreservesExistingFilesAndMode()
    {
        var session = new MutableInMemoryNfsSession { WriteLimit = 2, Unstable = true };
        await using var provider = await MountProviderAsync(session, readOnly: false);
        var options = new CreateFileOptions { TemplateId = "json", PosixMode = 0x180 };
        var created = await provider.CreateFileAsync("/notes.json", options);
        Assert.Equal(3, created.SizeBytes);
        Assert.Equal(2, session.WriteCalls);
        Assert.Equal(2, session.CommitCalls);
        Assert.Equal("{}\n"u8.ToArray(), session.GetFileBytes("notes.json"));
        Assert.Contains(("notes.json", 0x180u), session.ChmodCalls);
        session.AddFile("existing.json", "42"u8.ToArray());
        var conflict = await Assert.ThrowsAsync<StorageException>(() => provider.CreateFileAsync("/existing.json", options));
        Assert.Equal(StorageErrorCode.AlreadyExists, conflict.ErrorCode);
        Assert.Equal("42"u8.ToArray(), session.GetFileBytes("existing.json"));

        session.ChangeVerifier = true;
        var failed = await Assert.ThrowsAsync<StorageException>(() => provider.CreateFileAsync("/unconfirmed.json", options));
        Assert.Equal(StorageErrorCode.IoError, failed.ErrorCode);
    }

    [Fact]
    public async Task StorageRegistry_AllowsPosixBackslashEntryNames_WithoutMisclassifyingAsRoot()
    {
        var session = new MutableInMemoryNfsSession();
        var registry = new StorageRegistry();
        var manager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        await manager.MountAsync(new NfsMountRequest
        {
            VolumeId = "nfs-posix",
            DisplayName = "POSIX Share",
            Config = new NfsMountConfigDto { Host = "10.0.0.40", ExportPath = "/exports/posix", ReadOnly = false },
        });

        // Root-level literal backslash and "a\.." are valid POSIX names and must not be treated as "/".
        var createdDir = await registry.CreateDirectoryAsync(StorageAddress.CreatePosix("nfs-posix", "/\\"));
        Assert.Equal("/\\", createdDir.Path);
        Assert.True(session.HasEntry("\\"));

        var createdFile = await registry.CreateFileAsync(StorageAddress.CreatePosix("nfs-posix", "/a\\.."));
        Assert.Equal("/a\\..", createdFile.Path);
        Assert.True(session.HasEntry("a\\.."));

        var moved = await registry.MoveAsync(
            StorageAddress.CreatePosix("nfs-posix", "/a\\.."),
            StorageAddress.CreatePosix("nfs-posix", "/b\\.."),
            ConflictResolution.Fail);
        Assert.Equal("/b\\..", moved.Path);
        Assert.True(session.HasEntry("b\\.."));

        await registry.DeleteAsync(StorageAddress.CreatePosix("nfs-posix", "/b\\.."));
        Assert.False(session.HasEntry("b\\.."));

        await registry.DeleteAsync(StorageAddress.CreatePosix("nfs-posix", "/\\"));
        Assert.False(session.HasEntry("\\"));
    }

    [Fact]
    public async Task DeleteAsync_DeletesFilesAndRecursivelyDeletesNonEmptyDirectory_WithoutFollowingSymlinks()
    {
        var session = new MutableInMemoryNfsSession();
        session.AddDirectory("keep");
        session.AddFile("keep/precious.txt", "do-not-delete"u8.ToArray());

        session.AddDirectory("to-delete");
        session.AddFile("to-delete/root.log", "log"u8.ToArray());
        session.AddDirectory("to-delete/sub");
        session.AddFile("to-delete/sub/deep.txt", "deep"u8.ToArray());
        session.AddSymlink("to-delete/link-to-keep", "../keep");

        var provider = await MountProviderAsync(session, readOnly: false);

        // Recycle bin is unsupported on NFS
        var recycleEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/to-delete/root.log", new DeleteOptions { UseRecycleBin = true }));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, recycleEx.ErrorCode);

        // Non-recursive delete of non-empty directory fails with DirectoryNotEmpty
        var nonEmptyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/to-delete", new DeleteOptions { Recursive = false }));
        Assert.Equal(StorageErrorCode.DirectoryNotEmpty, nonEmptyEx.ErrorCode);

        // Recursive delete removes all nested children and the symlink entry itself,
        // without following the symlink into /keep.
        await provider.DeleteAsync("/to-delete", new DeleteOptions { Recursive = true });

        Assert.False(session.HasEntry("to-delete"));
        Assert.False(session.HasEntry("to-delete/sub"));
        Assert.False(session.HasEntry("to-delete/sub/deep.txt"));
        Assert.False(session.HasEntry("to-delete/link-to-keep"));

        // Target of symlink remains completely untouched!
        Assert.True(session.HasEntry("keep"));
        Assert.True(session.HasEntry("keep/precious.txt"));

        // Verify post-order: sub directory removed before parent directory
        var subIndex = session.DeletedDirectories.IndexOf("to-delete/sub");
        var parentIndex = session.DeletedDirectories.IndexOf("to-delete");
        Assert.True(subIndex >= 0 && parentIndex > subIndex);
    }

    private sealed class TestThumbnailEncoder : IThumbnailEncoder
    {
        public ThumbnailDto Encode(Stream source, int maxEdge, CancellationToken cancellationToken)
        {
            Assert.Equal(160, maxEdge);
            Assert.Equal(2048, source.Length);
            return new ThumbnailDto([0xff, 0xd8, 0xff, 0xd9], 1200, 600);
        }
    }

    [Fact]
    public async Task Thumbnail_SkipsLargeNfsImagesAndOnlyReturnsTheResizedPayload()
    {
        var session = new MutableInMemoryNfsSession();
        session.AddVirtualLargeFile("huge.jpg", 2 * 1024 * 1024 + 1, [1, 2, 3]);
        session.AddFile("small.png", new byte[2048]);
        var registry = new StorageRegistry();
        using var manager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager,
            thumbnailEncoder: new TestThumbnailEncoder());
        await manager.MountAsync(new NfsMountRequest
        {
            VolumeId = "nfs-photos", DisplayName = "Photos",
            Config = new NfsMountConfigDto { Host = "10.0.0.20", ExportPath = "/exports/photos", ReadOnly = true },
        });

        Task<RpcResponse> Thumbnail(string path) => dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement(path),
            Method = "storage.getThumbnail",
            Params = JsonSerializer.SerializeToElement(new { volumeId = "nfs-photos", path }, BridgeJsonOptions.Default),
        });

        var huge = await Thumbnail("/huge.jpg");
        Assert.Null(huge.Error);
        Assert.Null(huge.Result);
        Assert.Equal(0, session.ReadAtCallCount);
        var small = await Thumbnail("/small.png");
        Assert.Null(small.Error);
        var thumbnail = Assert.IsType<ThumbnailDto>(small.Result);
        Assert.Equal(1200, thumbnail.Width);
        Assert.Equal(600, thumbnail.Height);
        Assert.Equal(4, thumbnail.Jpeg.Length);
        Assert.Equal(2048, session.TotalBytesReadViaReadAt);
        Assert.Equal(0, session.ReadAsyncCallCount);
        Assert.Equal(0, Assert.IsType<StreamContentRegistry>(dispatcher.StreamRegistry).Count);
    }

    [Fact]
    public async Task QuickLookTextPreview_UsesReadAtAsyncBoundedReads_WithoutReadingFullLargeFile()
    {
        var session = new MutableInMemoryNfsSession();
        // Simulate a 4 MB remote log file
        var totalSize = 4 * 1024 * 1024;
        var prefix = Encoding.UTF8.GetBytes("INFO: 第一行远程日志\n" + new string('A', 6000));
        session.AddVirtualLargeFile("logs/huge.log", totalSize, prefix);

        var registry = new StorageRegistry();
        var nfsManager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: nfsManager);

        var mounted = await nfsManager.MountAsync(new NfsMountRequest
        {
            VolumeId = "nfs-logs",
            DisplayName = "Logs Share",
            Config = new NfsMountConfigDto { Host = "10.0.0.20", ExportPath = "/exports/logs", ReadOnly = true },
        });
        Assert.Equal("nfs-logs", mounted.Id);

        // Request bounded preview of 2048 bytes via JSON-RPC
        var rpcResponse = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("preview-1"),
            Method = "storage.getPreview",
            Params = JsonSerializer.SerializeToElement(
                new { volumeId = "nfs-logs", path = "/logs/huge.log", maxTextBytes = 2048 },
                BridgeJsonOptions.Default),
        });

        Assert.Null(rpcResponse.Error);
        var preview = Assert.IsType<FilePreviewDto>(rpcResponse.Result);
        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.True(preview.Truncated);
        Assert.Equal(2048, preview.BytesRead);
        Assert.Equal(totalSize, preview.SizeBytes);
        Assert.StartsWith("INFO: 第一行远程日志\n", preview.TextContent);

        // Critical verification: ReadAtAsync was used and read at most 2049 bytes; full ReadAsync was NEVER called.
        Assert.Equal(0, session.ReadAsyncCallCount);
        Assert.True(session.ReadAtCallCount >= 1);
        Assert.True(session.TotalBytesReadViaReadAt <= 2049);
    }

    [Fact]
    public async Task QuickLookMediaPreview_StreamsViaReadAsync_SupportsHttpRange_AndCancelsOnReleasePreview()
    {
        var session = new MutableInMemoryNfsSession();
        var imageBytes = new byte[4096];
        for (var i = 0; i < imageBytes.Length; i++)
        {
            imageBytes[i] = (byte)(i % 251);
        }
        session.AddFile("media/photo.png", imageBytes);
        session.AddFile("media/clip.mp4", imageBytes);

        // Slow/infinite streaming file to verify cancellation when QuickLook modal closes
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AddFile("media/live.mp4", new byte[1024 * 1024]);
        session.CustomReadAsyncHandler = async (path, dest, ct) =>
        {
            if (path == "media/live.mp4")
            {
                var chunk = new byte[1024];
                await dest.WriteAsync(chunk, ct);
                await dest.FlushAsync(ct);
                streamStarted.TrySetResult();

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    streamCancelled.TrySetResult();
                    throw;
                }
            }
        };

        var registry = new StorageRegistry();
        var nfsManager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: nfsManager);
        await using var server = new LoopbackBridgeServer(dispatcher);
        server.Start();

        await nfsManager.MountAsync(new NfsMountRequest
        {
            VolumeId = "nfs-media",
            DisplayName = "Media Share",
            Config = new NfsMountConfigDto { Host = "10.0.0.30", ExportPath = "/exports/media", ReadOnly = true },
        });

        using var http = new HttpClient { BaseAddress = server.BaseUri };
        http.DefaultRequestHeaders.Add("X-Filer-Token", server.AuthToken);

        // 1. Image preview (no Range header) -> forwards through INfsClientSession.ReadAsync
        var imgRpc = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("img-1"),
            Method = "storage.getPreview",
            Params = JsonSerializer.SerializeToElement(
                new { volumeId = "nfs-media", path = "/media/photo.png" },
                BridgeJsonOptions.Default),
        });
        var imgPreview = Assert.IsType<FilePreviewDto>(imgRpc.Result);
        Assert.Equal(FilePreviewKind.Image, imgPreview.Kind);
        Assert.False(string.IsNullOrEmpty(imgPreview.StreamId));

        var imgResp = await http.GetAsync($"/stream/{imgPreview.StreamId}");
        Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);
        Assert.Equal("image/png", imgResp.Content.Headers.ContentType?.MediaType);
        var downloadedImg = await imgResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(imageBytes, downloadedImg);
        Assert.Equal(1, session.ReadAsyncCallCount);

        // 2. Video Range preview -> uses NfsRangeReadStream + ReadAtAsync for 206 Partial Content
        var vidRpc = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("vid-1"),
            Method = "storage.getPreview",
            Params = JsonSerializer.SerializeToElement(
                new { volumeId = "nfs-media", path = "/media/clip.mp4" },
                BridgeJsonOptions.Default),
        });
        var vidPreview = Assert.IsType<FilePreviewDto>(vidRpc.Result);
        Assert.Equal(FilePreviewKind.Video, vidPreview.Kind);

        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/stream/{vidPreview.StreamId}");
        rangeReq.Headers.Range = new RangeHeaderValue(100, 199);
        var rangeResp = await http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        var rangeBytes = await rangeResp.Content.ReadAsByteArrayAsync();
        Assert.Equal(100, rangeBytes.Length);
        Assert.Equal(imageBytes.AsSpan(100, 100).ToArray(), rangeBytes);
        Assert.True(session.ReadAtCallCount >= 1);

        // 3. Closing QuickLook calls storage.releasePreview -> cancels in-flight ReadAsync CancellationToken
        var liveRpc = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("live-1"),
            Method = "storage.getPreview",
            Params = JsonSerializer.SerializeToElement(
                new { volumeId = "nfs-media", path = "/media/live.mp4" },
                BridgeJsonOptions.Default),
        });
        var livePreview = Assert.IsType<FilePreviewDto>(liveRpc.Result);

        using var liveCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var liveRequestTask = http.GetAsync(
            $"/stream/{livePreview.StreamId}",
            HttpCompletionOption.ResponseHeadersRead,
            liveCts.Token);

        await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var releaseRpc = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("release-1"),
            Method = "storage.releasePreview",
            Params = JsonSerializer.SerializeToElement(
                new { streamId = livePreview.StreamId },
                BridgeJsonOptions.Default),
        });
        Assert.Null(releaseRpc.Error);

        // ReadAsync must observe CancellationToken cancellation promptly
        await streamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        try
        {
            using var resp = await liveRequestTask;
            _ = await resp.Content.ReadAsByteArrayAsync(liveCts.Token);
        }
        catch
        {
            // Expected: server aborted the HTTP stream when preview was released.
        }
    }

    private static async Task<NfsStorageProvider> MountProviderAsync(
        INfsClientSession session,
        bool readOnly)
    {
        var registry = new StorageRegistry();
        var manager = new NfsVolumeManager(registry, new SingleSessionFactory(session));
        await manager.MountAsync(new NfsMountRequest
        {
            VolumeId = "nfs-mut-test",
            DisplayName = "NFS Test",
            Config = new NfsMountConfigDto
            {
                Host = "10.0.0.10",
                ExportPath = "/exports/data",
                ReadOnly = readOnly,
            },
        });

        return (NfsStorageProvider)registry.GetProvider("nfs-mut-test");
    }

    private sealed class SingleSessionFactory(INfsClientSession session) : INfsClientFactory
    {
        public INfsClientSession CreateSession(NfsMountConfigDto config) => session;
    }

    internal sealed class MutableInMemoryNfsSession : INfsClientSession, INfsDriveWriter
    {
        private sealed record NodeEntry(
            NfsType Type,
            uint Mode,
            ulong FileId,
            byte[]? Content = null,
            long? VirtualLength = null,
            string? SymlinkTarget = null,
            ulong FileSystemId = 1);

        private readonly Dictionary<string, NodeEntry> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<ulong, string> _handleToPath = new();
        private ulong _nextInode = 100;

        public MutableInMemoryNfsSession()
        {
            _nodes["."] = new NodeEntry(NfsType.Dir, 0x1ED, 1);
        }

        public bool IsConnected { get; private set; }
        public bool IsMounted { get; private set; }
        public Exception? MutationException { get; set; }
        public Action<string, string>? MoveInterceptor { get; set; }
        public Func<string, Stream, CancellationToken, Task>? CustomReadAsyncHandler { get; set; }

        public List<string> CreatedDirectories { get; } = new();
        public List<(string Source, string Target)> MoveCalls { get; } = new();
        public List<string> DeletedFiles { get; } = new();
        public List<string> DeletedDirectories { get; } = new();
        public List<(string Path, uint Mode)> ChmodCalls { get; } = new();
        public int ReadAtCallCount { get; private set; }
        public int ReadAsyncCallCount { get; private set; }
        public long TotalBytesReadViaReadAt { get; private set; }

        public bool HasEntry(string nfsPath) => _nodes.ContainsKey(nfsPath);

        public byte[] GetFileBytes(string nfsPath) => _nodes[nfsPath].Content ?? Array.Empty<byte>();

        public void AddDirectory(string nfsPath, uint mode = 0x1ED)
        {
            _nodes[nfsPath] = new NodeEntry(NfsType.Dir, mode, _nextInode++);
        }

        public void AddFile(string nfsPath, byte[] content, uint mode = 0x1A4)
        {
            _nodes[nfsPath] = new NodeEntry(NfsType.Reg, mode, _nextInode++, Content: content);
        }

        public Action<string>? BeforeOpen { get; set; }
        public Func<string, CancellationToken, Task>? BeforeGetAttributesAsync { get; set; }

        public void AddHardLink(string name, string target) => _nodes[name] = _nodes[target];

        public void ChangeFileSystem(string name, ulong id) => _nodes[name] = _nodes[name] with { FileSystemId = id };

        public void AddVirtualLargeFile(string nfsPath, long virtualLength, byte[] prefix, uint mode = 0x1A4)
        {
            _nodes[nfsPath] = new NodeEntry(NfsType.Reg, mode, _nextInode++, Content: prefix, VirtualLength: virtualLength);
        }

        public void AddSymlink(string nfsPath, string target)
        {
            _nodes[nfsPath] = new NodeEntry(NfsType.Lnk, 0x1FF, _nextInode++, SymlinkTarget: target);
        }

        public Task ConnectAsync(string server, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NfsExport>>(Array.Empty<NfsExport>());

        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default)
        {
            IsMounted = true;
            return Task.CompletedTask;
        }

        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default)
        {
            IsMounted = false;
            return Task.CompletedTask;
        }

        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
            Task.FromResult(new NfsFileSystemStat(10_000_000, 5_000_000, 5_000_000, 10_000, 9_000, 9_000, TimeSpan.Zero));

        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_nodes.TryGetValue(path, out var dir) || dir.Type != NfsType.Dir)
            {
                throw new NfsException($"Directory '{path}' not found.", NfsV3Status.NoEnt);
            }

            var prefix = path == "." ? string.Empty : path + "/";
            var list = new List<NfsEntryPlus>();

            foreach (var (key, entry) in _nodes)
            {
                if (key == "." || !key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var remainder = key[prefix.Length..];
                if (string.IsNullOrEmpty(remainder) || remainder.Contains('/'))
                {
                    continue;
                }

                list.Add(new NfsEntryPlus(remainder, entry.FileId, ToFattr(entry), null));
            }

            return Task.FromResult<IReadOnlyList<NfsEntryPlus>>(list);
        }

        public async Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default)
        {
            var plus = await ReadDirPlusAsync(path, cancellationToken);
            return plus.Select(e => new NfsEntry(e.Name, e.FileId)).ToArray();
        }

        public async Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BeforeGetAttributesAsync is { } before) await before(path, cancellationToken);
            if (_nodes.TryGetValue(path, out var entry))
            {
                return ToFattr(entry);
            }

            throw new NfsException($"Path '{path}' not found.", NfsV3Status.NoEnt);
        }

        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_nodes.TryGetValue(path, out var entry) && entry.Type == NfsType.Lnk && entry.SymlinkTarget is not null)
            {
                return Task.FromResult(entry.SymlinkTarget);
            }

            throw new NfsException($"Path '{path}' is not a symlink.", NfsV3Status.Inval);
        }

        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            ChmodCalls.Add((path, mode));
            if (_nodes.TryGetValue(path, out var entry))
            {
                _nodes[path] = entry with { Mode = mode };
            }
            return Task.CompletedTask;
        }

        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = _nodes[path];
            if (guardCtime != ToFattr(node).CtimeTimestamp) throw new NfsException("guard mismatch");
            if (attributes.Size is { } size)
            {
                var data = node.Content;
                Array.Resize(ref data, checked((int)size));
                UpdateContents(node, data);
            }
            return Task.CompletedTask;
        }

        public int WriteLimit { get; set; } = int.MaxValue;
        public int WriteCalls { get; private set; }
        public int CommitCalls { get; private set; }
        public bool Unstable { get; set; }
        public bool ChangeVerifier { get; set; }
        public bool RejectWrites { get; set; }
        public Func<string, NfsAccessMode, NfsAccessMode>? AccessResponse { get; set; }

        private void UpdateContents(NodeEntry node, byte[] data)
        {
            foreach (var (key, item) in _nodes.ToArray())
                if (item.FileId == node.FileId && item.FileSystemId == node.FileSystemId)
                    _nodes[key] = item with { Content = data };
        }

        Task<NfsAccessMode> INfsDriveWriter.AccessAsync(string path, NfsAccessMode desired, CancellationToken ct) =>
            Task.FromResult(AccessResponse?.Invoke(path, desired) ??
                (RejectWrites ? desired & ~(NfsAccessMode.Modify | NfsAccessMode.Extend) : desired));

        Task<NfsWriteResult> INfsDriveWriter.WriteAsync(byte[] handle, ulong offset, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.InRange(data.Length, 1, 64 * 1024);
            WriteCalls++;
            var node = _nodes.Values.First(n => n.FileId == BitConverter.ToUInt64(handle));
            var count = Math.Min(WriteLimit, data.Length);
            var bytes = node.Content;
            Array.Resize(ref bytes, Math.Max(bytes?.Length ?? 0, checked((int)offset + count)));
            data.Span[..count].CopyTo(bytes.AsSpan((int)offset));
            UpdateContents(node, bytes);
            return Task.FromResult(new NfsWriteResult(count,
                Unstable ? NfsWriteStableHow.Unstable : NfsWriteStableHow.FileSync, new byte[8]));
        }

        Task<NfsCommitResult> INfsDriveWriter.CommitAsync(string path, ulong offset, uint count, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CommitCalls++;
            var verifier = new byte[8];
            if (ChangeVerifier) verifier[0]++;
            return Task.FromResult(new NfsCommitResult(verifier));
        }

        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            if (_nodes.ContainsKey(path))
            {
                throw new NfsException($"Directory '{path}' already exists.", NfsV3Status.Exist);
            }

            var entry = new NodeEntry(NfsType.Dir, 0x1ED, _nextInode++);
            _nodes[path] = entry;
            CreatedDirectories.Add(path);
            return Task.FromResult(new NfsLookup(BitConverter.GetBytes(entry.FileId), ToFattr(entry)));
        }

        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            var entry = new NodeEntry(NfsType.Reg, 0x1A4, _nextInode++, Content: Array.Empty<byte>());
            _nodes[path] = entry;
            return Task.FromResult(new NfsLookup(BitConverter.GetBytes(entry.FileId), ToFattr(entry)));
        }

        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            MoveInterceptor?.Invoke(sourcePath, targetPath);
            if (!_nodes.TryGetValue(sourcePath, out var entry))
            {
                throw new NfsException($"Source '{sourcePath}' not found.", NfsV3Status.NoEnt);
            }

            MoveCalls.Add((sourcePath, targetPath));
            _nodes.Remove(sourcePath);
            _nodes[targetPath] = entry;
            _handleToPath[entry.FileId] = targetPath;

            // Remap children when moving a directory
            if (entry.Type == NfsType.Dir)
            {
                var oldPrefix = sourcePath + "/";
                var children = _nodes.Keys.Where(k => k.StartsWith(oldPrefix, StringComparison.Ordinal)).ToList();
                foreach (var childKey in children)
                {
                    var childEntry = _nodes[childKey];
                    _nodes.Remove(childKey);
                    _nodes[targetPath + childKey[sourcePath.Length..]] = childEntry;
                }
            }

            return Task.CompletedTask;
        }

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            if (!_nodes.Remove(path))
            {
                throw new NfsException($"File '{path}' not found.", NfsV3Status.NoEnt);
            }

            DeletedFiles.Add(path);
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MutationException is not null) throw MutationException;
            if (!_nodes.TryGetValue(path, out var entry) || entry.Type != NfsType.Dir)
            {
                throw new NfsException($"Directory '{path}' not found.", NfsV3Status.NoEnt);
            }

            var prefix = path + "/";
            var hasChildren = _nodes.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));
            if (hasChildren && !recursive)
            {
                throw new NfsException($"Directory '{path}' is not empty.", NfsV3Status.NotEmpty);
            }

            _nodes.Remove(path);
            DeletedDirectories.Add(path);
            return Task.CompletedTask;
        }

        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BeforeOpen?.Invoke(path);
            if (!_nodes.TryGetValue(path, out var entry))
            {
                throw new NfsException($"File '{path}' not found.", NfsV3Status.NoEnt);
            }

            if (entry.Type == NfsType.Dir)
            {
                throw new NfsException($"Path '{path}' is a directory.", NfsV3Status.IsDir);
            }

            _handleToPath[entry.FileId] = path;
            return Task.FromResult(new NfsLookup(BitConverter.GetBytes(entry.FileId), ToFattr(entry)));
        }

        public Task<(int BytesRead, bool Eof)> ReadAtAsync(
            byte[] fileHandle,
            ulong offset,
            byte[] buffer,
            int bufferOffset,
            int count,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadAtCallCount++;

            var fileId = BitConverter.ToUInt64(fileHandle, 0);
            var path = _handleToPath[fileId];
            var entry = _nodes[path];
            var totalLength = entry.VirtualLength ?? entry.Content?.Length ?? 0;

            if ((long)offset >= totalLength)
            {
                return Task.FromResult((0, true));
            }

            var toCopy = (int)Math.Min(count, totalLength - (long)offset);
            var content = entry.Content ?? Array.Empty<byte>();
            for (var i = 0; i < toCopy; i++)
            {
                var pos = (long)offset + i;
                buffer[bufferOffset + i] = pos < content.Length ? content[pos] : (byte)'X';
            }

            TotalBytesReadViaReadAt += toCopy;
            var eof = (long)offset + toCopy >= totalLength;
            return Task.FromResult((toCopy, eof));
        }

        public async Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadAsyncCallCount++;

            if (CustomReadAsyncHandler is not null)
            {
                await CustomReadAsyncHandler(sourceRemotePath, destination, cancellationToken);
                if (sourceRemotePath == "media/live.mp4")
                {
                    return;
                }
            }

            if (!_nodes.TryGetValue(sourceRemotePath, out var entry))
            {
                throw new NfsException($"File '{sourceRemotePath}' not found.", NfsV3Status.NoEnt);
            }

            var content = entry.Content ?? Array.Empty<byte>();
            await destination.WriteAsync(content, cancellationToken);
            await destination.FlushAsync(cancellationToken);
        }

        public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsMounted = false;
            IsConnected = false;
            return ValueTask.CompletedTask;
        }

        private static NfsFattr ToFattr(NodeEntry entry)
        {
            var size = entry.VirtualLength ?? (entry.Type == NfsType.Dir ? 4096 : entry.Content?.Length ?? 0);
            return new NfsFattr(entry.Type, size, DateTime.UtcNow)
            {
                Mode = entry.Mode,
                Uid = 1000,
                Gid = 1000,
                FileId = entry.FileId,
                FileSystemId = entry.FileSystemId,
                CtimeTimestamp = new NfsTimestamp(1234, 1),
            };
        }
    }
}
