using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Filer.Host.Transfer;
using NfsSharp.Protocol;

namespace Filer.Host.Tests;

public sealed class TransferEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public TransferEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-transfer-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup failures on test teardown.
        }
    }

    [Fact]
    public async Task LocalToNfs_StreamsFileViaWriteSafelyAndCommit_WithProgressAndSpeed()
    {
        var localRoot = CreateSubdir("local-a");
        var payload = CreateDeterministicBytes(1024 * 1024); // 1 MB
        var localFile = Path.Combine(localRoot, "archive.bin");
        await File.WriteAllBytesAsync(localFile, payload);

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-a", localRoot));

        var nfsSession = new TransferFakeNfsSession { ChunkDelayMs = 2 };
        var nfsProvider = CreateNfsProvider("nfs-a", nfsSession);
        registry.Register(nfsProvider);

        using var manager = new TransferManager(
            registry,
            progressInterval: TimeSpan.FromMilliseconds(1),
            streamBufferSize: 32 * 1024);

        var events = new ConcurrentQueue<TransferTaskDto>();
        manager.TaskUpdated += (_, dto) => events.Enqueue(dto);

        var enqueued = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-a", "/archive.bin"),
            Destination = StorageAddress.CreatePosix("nfs-a", "/archive.bin"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });

        var completed = await WaitForTerminalStateAsync(manager, enqueued.Id);

        Assert.Equal(TransferTaskStatus.Completed, completed.Status);
        Assert.Equal(payload.Length, completed.TotalBytes);
        Assert.Equal(payload.Length, completed.TransferredBytes);
        Assert.Contains("NFSv3", completed.ProtocolHint, StringComparison.Ordinal);
        Assert.Equal(1, nfsSession.WriteSafelyCallCount);
        Assert.Equal(1, nfsSession.CommitCallCount);
        Assert.Equal(payload, nfsSession.GetFileBytes("archive.bin"));

        var observed = events.ToArray();
        Assert.Contains(observed, e => e.Status == TransferTaskStatus.Pending);
        Assert.Contains(observed, e => e.Status == TransferTaskStatus.Running);
        Assert.Contains(observed, e => e.Status == TransferTaskStatus.Running && e.TransferredBytes > 0 && e.TransferredBytes < payload.Length);
        Assert.Contains(observed, e => e.Status == TransferTaskStatus.Completed && e.TransferredBytes == payload.Length);
    }

    [Fact]
    public async Task NfsToLocal_StreamsViaReadAsync_AndRecursivelyMovesDirectory()
    {
        var localRoot = CreateSubdir("local-dest");
        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));

        var nfsSession = new TransferFakeNfsSession();
        nfsSession.SeedDirectory("project");
        nfsSession.SeedDirectory("project/sub");
        var file1 = Encoding.UTF8.GetBytes("hello from nfs root file");
        var file2 = CreateDeterministicBytes(128 * 1024);
        nfsSession.SeedFile("project/readme.txt", file1);
        nfsSession.SeedFile("project/sub/data.bin", file2);

        registry.Register(CreateNfsProvider("nfs-src", nfsSession));

        using var manager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(5));

        var enqueued = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/project"),
            Destination = StorageAddress.Create("local-dest", "/project"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        var completed = await WaitForTerminalStateAsync(manager, enqueued.Id);

        Assert.Equal(TransferTaskStatus.Completed, completed.Status);
        Assert.Equal(file1.Length + file2.Length, completed.TotalBytes);
        Assert.Equal(file1.Length + file2.Length, completed.TransferredBytes);
        Assert.Equal(2, completed.TotalItems);
        Assert.Equal(2, completed.CompletedItems);
        Assert.Equal(2, nfsSession.ReadAsyncCallCount);

        Assert.Equal(file1, await File.ReadAllBytesAsync(Path.Combine(localRoot, "project", "readme.txt")));
        Assert.Equal(file2, await File.ReadAllBytesAsync(Path.Combine(localRoot, "project", "sub", "data.bin")));

        // Cross-volume Move must remove the source NFS directory after successful copy.
        Assert.False(nfsSession.Exists("project"));
        Assert.False(nfsSession.Exists("project/readme.txt"));
    }

    [Fact]
    public async Task NfsToLocalMove_ShortRead_PreservesBothFilesAndRemovesStagingFile()
    {
        var root = CreateSubdir("short-read");
        var target = Path.Combine(root, "report.txt");
        await File.WriteAllTextAsync(target, "previous");
        var session = new TransferFakeNfsSession
        {
            CustomReadAsyncHandler = async (_, output, ct) =>
                await output.WriteAsync("short"u8.ToArray(), ct),
        };
        session.SeedFile("report.txt", "short but complete"u8.ToArray());

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local", root));
        registry.Register(CreateNfsProvider("nfs", session));
        using var manager = new TransferManager(registry);
        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs", "/report.txt"),
            Destination = StorageAddress.Create("local", "/report.txt"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var result = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, result.Status);
        Assert.Equal(StorageErrorCode.IoError, result.Error?.ErrorCode);
        Assert.Equal("previous", await File.ReadAllTextAsync(target));
        Assert.Empty(Directory.EnumerateFiles(root, ".filer-part-*"));
        Assert.Equal("short but complete"u8.ToArray(), session.GetFileBytes("report.txt"));
    }

    [Fact]
    public async Task NfsToNfsMove_EarlyRangeEof_DoesNotPublishOrDeleteSource()
    {
        var source = new TransferFakeNfsSession { ReadLimit = 3 };
        source.SeedFile("a", "complete"u8.ToArray());
        var target = new TransferFakeNfsSession();
        target.SeedFile("b", "previous"u8.ToArray());
        var registry = new StorageRegistry();
        registry.Register(CreateNfsProvider("src", source));
        registry.Register(CreateNfsProvider("dst", target));
        using var manager = new TransferManager(registry);
        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("src", "/a"),
            Destination = StorageAddress.CreatePosix("dst", "/b"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var result = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, result.Status);
        Assert.Equal(StorageErrorCode.IoError, result.Error?.ErrorCode);
        Assert.Equal("previous"u8.ToArray(), target.GetFileBytes("b"));
        Assert.Equal("complete"u8.ToArray(), source.GetFileBytes("a"));
    }

    [Fact]
    public async Task NfsWriteFallback_DoesNotPublishTheRemainingSuffixOfANonSeekableStream()
    {
        var session = new TransferFakeNfsSession { RejectFirstWriteAfterRead = true };
        session.SeedFile("a", "previous"u8.ToArray());
        await using var provider = CreateNfsProvider("dst", session);
        await using var input = new NonSeekableStream("payload"u8.ToArray());

        await Assert.ThrowsAsync<StorageException>(() => provider.WriteFromStreamAsync("/a", input));

        Assert.Equal(0, session.WriteAsyncCallCount);
        Assert.Equal("previous"u8.ToArray(), session.GetFileBytes("a"));
    }

    [Fact]
    public async Task NfsWriteFallback_RewindsToTheOriginalStartingPosition()
    {
        var session = new TransferFakeNfsSession { RejectFirstWriteAfterRead = true };
        await using var provider = CreateNfsProvider("dst", session);
        await using var input = new MemoryStream("xxpayload"u8.ToArray()) { Position = 2 };

        await provider.WriteFromStreamAsync("/a", input);

        Assert.Equal(1, session.WriteAsyncCallCount);
        Assert.Equal("payload"u8.ToArray(), session.GetFileBytes("a"));
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task NfsToNfs_SameVolumeMoveUsesMetadataRename_CrossVolumeStreamsBridge()
    {
        var registry = new StorageRegistry();

        var nfsSessionA = new TransferFakeNfsSession();
        nfsSessionA.SeedDirectory("src");
        nfsSessionA.SeedDirectory("dst");
        var payload = CreateDeterministicBytes(200 * 1024);
        nfsSessionA.SeedFile("src/video.mp4", payload);

        var nfsSessionB = new TransferFakeNfsSession();

        registry.Register(CreateNfsProvider("nfs-a", nfsSessionA));
        registry.Register(CreateNfsProvider("nfs-b", nfsSessionB));

        using var manager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(5));

        // 1. Cross-volume Copy: NFS-A -> NFS-B streams via OpenReadAsync (ReadAtAsync) -> WriteSafelyAsync + COMMIT
        var crossTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-a", "/src/video.mp4"),
            Destination = StorageAddress.CreatePosix("nfs-b", "/video.mp4"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });
        var crossCompleted = await WaitForTerminalStateAsync(manager, crossTask.Id);

        Assert.Equal(TransferTaskStatus.Completed, crossCompleted.Status);
        Assert.Equal(payload, nfsSessionB.GetFileBytes("video.mp4"));
        Assert.True(nfsSessionA.ReadAtCallCount > 0);
        Assert.Equal(1, nfsSessionB.WriteSafelyCallCount);
        Assert.Equal(1, nfsSessionB.CommitCallCount);
        Assert.True(nfsSessionA.Exists("src/video.mp4"));

        // 2. Same-volume Move: NFS-A -> NFS-A uses metadata RENAME (MoveAsync), no streaming read/write
        var readAtBefore = nfsSessionA.ReadAtCallCount;
        var moveTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-a", "/src/video.mp4"),
            Destination = StorageAddress.CreatePosix("nfs-a", "/dst/video.mp4"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });
        var moveCompleted = await WaitForTerminalStateAsync(manager, moveTask.Id);

        Assert.Equal(TransferTaskStatus.Completed, moveCompleted.Status);
        Assert.Equal(1, nfsSessionA.MoveCallCount);
        Assert.Equal(readAtBefore, nfsSessionA.ReadAtCallCount);
        Assert.Equal(0, nfsSessionA.WriteSafelyCallCount);
        Assert.False(nfsSessionA.Exists("src/video.mp4"));
        Assert.Equal(payload, nfsSessionA.GetFileBytes("dst/video.mp4"));
    }

    [Fact]
    public async Task LocalToLocal_SameVolumeMoveAndCrossVolumeCopyAndMove()
    {
        var rootA = CreateSubdir("vol-a");
        var rootB = CreateSubdir("vol-b");
        Directory.CreateDirectory(Path.Combine(rootA, "moved"));

        var content = CreateDeterministicBytes(192 * 1024);
        await File.WriteAllBytesAsync(Path.Combine(rootA, "sample.dat"), content);

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-a", rootA));
        registry.Register(CreateLocalProvider("local-b", rootB));

        using var manager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(5));

        // Cross-volume copy: local-a -> local-b
        var copyTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-a", "/sample.dat"),
            Destination = StorageAddress.Create("local-b", "/sample.dat"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });
        var copyDone = await WaitForTerminalStateAsync(manager, copyTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, copyDone.Status);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(rootB, "sample.dat")));
        Assert.True(File.Exists(Path.Combine(rootA, "sample.dat")));

        // Same-volume move: local-a:/sample.dat -> local-a:/moved/sample.dat
        var moveTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-a", "/sample.dat"),
            Destination = StorageAddress.Create("local-a", "/moved/sample.dat"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });
        var moveDone = await WaitForTerminalStateAsync(manager, moveTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, moveDone.Status);
        Assert.False(File.Exists(Path.Combine(rootA, "sample.dat")));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(rootA, "moved", "sample.dat")));
    }

    [Fact]
    public async Task CancelRunningTransfer_CleansUpTempFiles_AndPreservesExistingDestinationAndSource()
    {
        var localRoot = CreateSubdir("local-cancel");
        var existingDestPath = Path.Combine(localRoot, "important.bin");
        var originalContent = Encoding.UTF8.GetBytes("ORIGINAL-CONTENT-MUST-SURVIVE");
        await File.WriteAllBytesAsync(existingDestPath, originalContent);

        var firstChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nfsSession = new TransferFakeNfsSession
        {
            CustomReadAsyncHandler = async (_, destination, ct) =>
            {
                var partial = new byte[64 * 1024];
                Array.Fill(partial, (byte)'Z');
                await destination.WriteAsync(partial, ct);
                await destination.FlushAsync(ct);
                firstChunkWritten.TrySetResult();

                // Block until cancellation arrives.
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            },
        };
        nfsSession.SeedFile("important.bin", new byte[512 * 1024]);

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-cancel", localRoot));
        registry.Register(CreateNfsProvider("nfs-slow", nfsSession));

        using var manager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(5));

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-slow", "/important.bin"),
            Destination = StorageAddress.Create("local-cancel", "/important.bin"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        await firstChunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
        manager.Cancel(task.Id);

        var final = await WaitForTerminalStateAsync(manager, task.Id);

        Assert.Equal(TransferTaskStatus.Cancelled, final.Status);

        // Original destination file must remain untouched.
        Assert.Equal(originalContent, await File.ReadAllBytesAsync(existingDestPath));

        // No leftover staging temp files (.filer-part-*) in target directory.
        var tempFiles = Directory.GetFiles(localRoot, ".filer-part-*");
        Assert.Empty(tempFiles);

        // Because Move was cancelled before completion, source file on NFS must NOT be deleted.
        Assert.True(nfsSession.Exists("important.bin"));
    }

    [Fact]
    public async Task ConflictStrategies_AndRetryAfterTransientFailure_WorkAsExpected()
    {
        var rootSrc = CreateSubdir("conflict-src");
        var rootDst = CreateSubdir("conflict-dst");
        await File.WriteAllTextAsync(Path.Combine(rootSrc, "doc.txt"), "NEW-CONTENT");
        await File.WriteAllTextAsync(Path.Combine(rootDst, "doc.txt"), "OLD-CONTENT");

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-src", rootSrc));
        registry.Register(CreateLocalProvider("local-dst", rootDst));

        var nfsSession = new TransferFakeNfsSession { FailNextWriteCount = 1 };
        registry.Register(CreateNfsProvider("nfs-flaky", nfsSession));

        using var manager = new TransferManager(registry);

        // 1. Fail -> throws ALREADY_EXISTS immediately on enqueue
        var ex = await Assert.ThrowsAsync<StorageException>(() => manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-src", "/doc.txt"),
            Destination = StorageAddress.Create("local-dst", "/doc.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        }));
        Assert.Equal(StorageErrorCode.AlreadyExists, ex.ErrorCode);

        // 2. Skip -> leaves existing file intact
        var skipTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-src", "/doc.txt"),
            Destination = StorageAddress.Create("local-dst", "/doc.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Skip,
        });
        var skipDone = await WaitForTerminalStateAsync(manager, skipTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, skipDone.Status);
        Assert.Equal("OLD-CONTENT", await File.ReadAllTextAsync(Path.Combine(rootDst, "doc.txt")));

        // 3. KeepBoth -> writes "doc (2).txt" and keeps original
        var keepBothTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-src", "/doc.txt"),
            Destination = StorageAddress.Create("local-dst", "/doc.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.KeepBoth,
        });
        var keepBothDone = await WaitForTerminalStateAsync(manager, keepBothTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, keepBothDone.Status);
        Assert.Equal("/doc (2).txt", keepBothDone.Target?.Path);
        Assert.Equal("OLD-CONTENT", await File.ReadAllTextAsync(Path.Combine(rootDst, "doc.txt")));
        Assert.Equal("NEW-CONTENT", await File.ReadAllTextAsync(Path.Combine(rootDst, "doc (2).txt")));

        // 4. Overwrite -> replaces existing file
        var overwriteTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-src", "/doc.txt"),
            Destination = StorageAddress.Create("local-dst", "/doc.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Overwrite,
        });
        var overwriteDone = await WaitForTerminalStateAsync(manager, overwriteTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, overwriteDone.Status);
        Assert.Equal("NEW-CONTENT", await File.ReadAllTextAsync(Path.Combine(rootDst, "doc.txt")));

        // 5. Transient failure -> RetryAsync succeeds
        var flakyTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-src", "/doc.txt"),
            Destination = StorageAddress.CreatePosix("nfs-flaky", "/doc.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Overwrite,
        });
        var failed = await WaitForTerminalStateAsync(manager, flakyTask.Id);
        Assert.Equal(TransferTaskStatus.Failed, failed.Status);
        Assert.NotNull(failed.Error);

        await manager.RetryAsync(flakyTask.Id);
        var retried = await WaitForTerminalStateAsync(manager, flakyTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, retried.Status);
        Assert.Equal("NEW-CONTENT", Encoding.UTF8.GetString(nfsSession.GetFileBytes("doc.txt")));
    }

    [Fact]
    public async Task BridgeDispatcher_ExposesTransferRpcAndPublishesTransferUpdatedEvents()
    {
        var rootA = CreateSubdir("rpc-a");
        var rootB = CreateSubdir("rpc-b");
        await File.WriteAllTextAsync(Path.Combine(rootA, "note.txt"), "bridge transfer test");

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-a", rootA));
        registry.Register(CreateLocalProvider("local-b", rootB));

        using var dispatcher = new BridgeDispatcher(storageRegistry: registry);

        var publishedEvents = new ConcurrentQueue<string>();
        dispatcher.EventPublished += json => publishedEvents.Enqueue(json);

        // Verify system.ping declares storage.transfer capability
        var pingRaw = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"1","method":"system.ping"}""");
        using (var pingDoc = JsonDocument.Parse(pingRaw))
        {
            var caps = pingDoc.RootElement.GetProperty("result").GetProperty("capabilities")
                .EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("storage.transfer", caps);
        }

        // Enqueue via transfer.enqueue
        var enqueueRaw = await dispatcher.DispatchJsonAsync("""
            {
              "jsonrpc": "2.0",
              "id": "2",
              "method": "transfer.enqueue",
              "params": {
                "source": { "volumeId": "local-a", "path": "/note.txt" },
                "destination": { "volumeId": "local-b", "path": "/note.txt" },
                "operation": "copy",
                "conflictResolution": "fail"
              }
            }
            """);

        string taskId;
        using (var enqueueDoc = JsonDocument.Parse(enqueueRaw))
        {
            Assert.False(enqueueDoc.RootElement.TryGetProperty("error", out _));
            taskId = enqueueDoc.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(taskId));
        }

        var done = await WaitForTerminalStateAsync(dispatcher.TransferManager, taskId);
        Assert.Equal(TransferTaskStatus.Completed, done.Status);

        // Verify transfer.list & transfer.clearCompleted
        var listRaw = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"3","method":"transfer.list"}""");
        using (var listDoc = JsonDocument.Parse(listRaw))
        {
            Assert.Single(listDoc.RootElement.GetProperty("result").EnumerateArray());
        }

        var clearRaw = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"4","method":"transfer.clearCompleted","params":{"includeFailedAndCancelled":true}}""");
        using (var clearDoc = JsonDocument.Parse(clearRaw))
        {
            Assert.Equal(1, clearDoc.RootElement.GetProperty("result").GetProperty("cleared").GetInt32());
        }

        Assert.Contains(publishedEvents, json => json.Contains("\"event\":\"transfer.updated\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CrossVolumeMove_DirectoryContainingSymlink_RetainsSourceTreeToPreserveLink()
    {
        var localRoot = CreateSubdir("local-link-dest");
        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));

        var nfsSession = new TransferFakeNfsSession();
        nfsSession.SeedDirectory("bundle");
        nfsSession.SeedFile("bundle/app.bin", Encoding.UTF8.GetBytes("payload"));
        nfsSession.SeedSymlink("bundle/latest");
        registry.Register(CreateNfsProvider("nfs-src", nfsSession));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/bundle"),
            Destination = StorageAddress.Create("local-dest", "/bundle"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        var done = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Completed, done.Status);

        // Regular file was copied to destination.
        Assert.Equal("payload", await File.ReadAllTextAsync(Path.Combine(localRoot, "bundle", "app.bin")));

        // Because the symlink was skipped during planning, source tree must NOT be deleted.
        Assert.True(nfsSession.Exists("bundle"));
        Assert.True(nfsSession.Exists("bundle/latest"));
    }

    [Fact]
    public async Task ConcurrentTransfersToSameDestination_EnforceFailAndKeepBothWithoutOverwriting()
    {
        var localRoot = CreateSubdir("local-concurrent");
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var nfsSession = new TransferFakeNfsSession
        {
            CustomReadAsyncHandler = async (path, destination, ct) =>
            {
                if (path == "dir1/shared.bin")
                {
                    await destination.WriteAsync(Encoding.UTF8.GetBytes("FIRST-PAYLOAD"), ct);
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                }
                else
                {
                    await destination.WriteAsync(Encoding.UTF8.GetBytes("SECOND-PAYLOAD"), ct);
                }
            },
        };
        nfsSession.SeedDirectory("dir1");
        nfsSession.SeedDirectory("dir2");
        nfsSession.SeedFile("dir1/shared.bin", Encoding.UTF8.GetBytes("FIRST-PAYLOAD"));
        nfsSession.SeedFile("dir2/shared.bin", Encoding.UTF8.GetBytes("SECOND-PAYLOAD"));

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSession));

        using var manager = new TransferManager(registry, maxConcurrency: 2);

        // 1. Start first Move (dir1/shared.bin -> /shared.bin) with Fail and pause it mid-stream.
        var task1 = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/dir1/shared.bin"),
            Destination = StorageAddress.Create("local-dest", "/shared.bin"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Enqueuing a second concurrent Move to the same destination with Fail must reject immediately
        //    and preserve dir2/shared.bin!
        var conflictEx = await Assert.ThrowsAsync<StorageException>(() => manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/dir2/shared.bin"),
            Destination = StorageAddress.Create("local-dest", "/shared.bin"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        }));
        Assert.Equal(StorageErrorCode.AlreadyExists, conflictEx.ErrorCode);
        Assert.True(nfsSession.Exists("dir2/shared.bin"));

        // 3. Enqueuing a second concurrent Move with KeepBoth must reserve /shared (2).bin so both survive!
        var task2 = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/dir2/shared.bin"),
            Destination = StorageAddress.Create("local-dest", "/shared.bin"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.KeepBoth,
        });

        var done2 = await WaitForTerminalStateAsync(manager, task2.Id);
        releaseFirst.TrySetResult();
        var done1 = await WaitForTerminalStateAsync(manager, task1.Id);

        Assert.Equal(TransferTaskStatus.Completed, done1.Status);
        Assert.Equal(TransferTaskStatus.Completed, done2.Status);
        Assert.Equal("/shared.bin", done1.Target?.Path);
        Assert.Equal("/shared (2).bin", done2.Target?.Path);
        Assert.Equal("FIRST-PAYLOAD", await File.ReadAllTextAsync(Path.Combine(localRoot, "shared.bin")));
        Assert.Equal("SECOND-PAYLOAD", await File.ReadAllTextAsync(Path.Combine(localRoot, "shared (2).bin")));
    }

    [Theory]
    [InlineData(TransferOperationKind.Copy, 65536)]
    [InlineData(TransferOperationKind.Move, 3)]
    public async Task RetryFailedDirectoryTransfer_WithDefaultFailPolicy_ReusesPartialDestinationAndCompletes(
        TransferOperationKind operation, int readChunkSize)
    {
        var localRoot = CreateSubdir("local-dir-retry");
        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));

        var failSecondFileOnce = true;
        var nfsSession = new TransferFakeNfsSession
        {
            // The range reader may return shorter chunks than the local file during retry.
            ReadChunkSize = readChunkSize,
            CustomReadAsyncHandler = async (path, destination, ct) =>
            {
                if (path == "pkg/b.txt" && failSecondFileOnce)
                {
                    failSecondFileOnce = false;
                    throw new IOException("Simulated transient mid-directory failure.");
                }

                await destination.WriteAsync(Encoding.UTF8.GetBytes($"content:{path}"), ct);
            },
        };
        nfsSession.SeedDirectory("pkg");
        nfsSession.SeedFile("pkg/a.txt", Encoding.UTF8.GetBytes("content:pkg/a.txt"));
        nfsSession.SeedFile("pkg/b.txt", Encoding.UTF8.GetBytes("content:pkg/b.txt"));

        registry.Register(CreateNfsProvider("nfs-src", nfsSession));

        using var manager = new TransferManager(registry);

        // First attempt with default ConflictResolution.Fail creates /pkg and copies a.txt, then fails on b.txt.
        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/pkg"),
            Destination = StorageAddress.Create("local-dest", "/pkg"),
            Operation = operation,
            ConflictResolution = ConflictResolution.Fail,
        });

        var failed = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, failed.Status);
        Assert.True(Directory.Exists(Path.Combine(localRoot, "pkg")));

        // Retry with NO conflict policy override (matching frontend retry button) must reuse /pkg and succeed!
        await manager.RetryAsync(task.Id);
        var retried = await WaitForTerminalStateAsync(manager, task.Id);

        Assert.Equal(TransferTaskStatus.Completed, retried.Status);
        Assert.Equal("content:pkg/a.txt", await File.ReadAllTextAsync(Path.Combine(localRoot, "pkg", "a.txt")));
        Assert.Equal("content:pkg/b.txt", await File.ReadAllTextAsync(Path.Combine(localRoot, "pkg", "b.txt")));
        Assert.Equal(operation == TransferOperationKind.Copy, nfsSession.Exists("pkg/a.txt"));
        Assert.Equal(operation == TransferOperationKind.Copy, nfsSession.Exists("pkg/b.txt"));
        Assert.True(nfsSession.ReadAtCallCount >= "content:pkg/a.txt".Length / readChunkSize);
    }

    [Theory]
    [InlineData("a.txt")] // A completed file was edited between attempts.
    [InlineData("b.txt")] // A new file appeared at a destination the task never wrote.
    public async Task RetryDirectoryMove_DefaultFailPolicy_DoesNotReplaceUserFiles(string changedName)
    {
        var root = CreateSubdir("retry-conflict");
        var session = new TransferFakeNfsSession();
        session.SeedDirectory("pkg");
        session.SeedFile("pkg/a.txt", "initial"u8.ToArray());
        session.SeedFile("pkg/b.txt", "another"u8.ToArray());
        session.CustomReadAsyncHandler = async (path, output, ct) =>
        {
            if (path == "pkg/b.txt")
                throw new IOException("Interrupted transfer.");
            await output.WriteAsync(session.GetFileBytes(path), ct);
        };

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local", root));
        registry.Register(CreateNfsProvider("nfs", session));
        using var manager = new TransferManager(registry);
        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs", "/pkg"),
            Destination = StorageAddress.Create("local", "/pkg"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });
        Assert.Equal(TransferTaskStatus.Failed, (await WaitForTerminalStateAsync(manager, task.Id)).Status);
        Assert.Equal("initial", await File.ReadAllTextAsync(Path.Combine(root, "pkg", "a.txt")));

        session.CustomReadAsyncHandler = null;
        var changed = Path.Combine(root, "pkg", changedName);
        await File.WriteAllTextAsync(changed, "edited!");
        await manager.RetryAsync(task.Id);

        var failed = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, failed.Status);
        Assert.Equal(StorageErrorCode.AlreadyExists, failed.Error?.ErrorCode);
        Assert.Equal("edited!", await File.ReadAllTextAsync(changed));
        Assert.True(session.Exists("pkg/a.txt"));
        Assert.True(session.Exists("pkg/b.txt"));

        await manager.RetryAsync(task.Id, ConflictResolution.Overwrite);
        Assert.Equal(TransferTaskStatus.Completed, (await WaitForTerminalStateAsync(manager, task.Id)).Status);
        Assert.Equal("initial", await File.ReadAllTextAsync(Path.Combine(root, "pkg", "a.txt")));
        Assert.Equal("another", await File.ReadAllTextAsync(Path.Combine(root, "pkg", "b.txt")));
        Assert.False(session.Exists("pkg"));
    }

    [Fact]
    public async Task NfsToNfs_CopyReadOnlyModeDirectory0555_DefersRestrictiveChmodUntilAfterChildrenCopied()
    {
        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("readonly-dir", mode: 0x16D); // 0555
        nfsSrc.SeedDirectory("readonly-dir/nested", mode: 0x16D); // 0555
        nfsSrc.SeedFile("readonly-dir/nested/doc.txt", Encoding.UTF8.GetBytes("immutable-doc"));

        var nfsDst = new TransferFakeNfsSession { EnforceParentWritePermissions = true };

        var registry = new StorageRegistry();
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));
        registry.Register(CreateNfsProvider("nfs-dst", nfsDst));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/readonly-dir"),
            Destination = StorageAddress.CreatePosix("nfs-dst", "/readonly-dir"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });

        var done = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Completed, done.Status);
        Assert.Equal("immutable-doc", Encoding.UTF8.GetString(nfsDst.GetFileBytes("readonly-dir/nested/doc.txt")));
        Assert.Equal(0x16Du, nfsDst.GetMode("readonly-dir"));
        Assert.Equal(0x16Du, nfsDst.GetMode("readonly-dir/nested"));
    }

    [Fact]
    public async Task NfsToLocal_BackslashTraversalEntryName_IsRejectedWithoutTouchingOutsideFile()
    {
        var localRoot = CreateSubdir("local-traversal");
        var victimPath = Path.Combine(localRoot, "victim.txt");
        await File.WriteAllTextAsync(victimPath, "UNRELATED-VICTIM-FILE");

        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("tree");
        nfsSrc.SeedFile(@"tree/..\victim.txt", Encoding.UTF8.GetBytes("OVERWRITTEN-BY-TRAVERSAL"));

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/tree"),
            Destination = StorageAddress.Create("local-dest", "/tree"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.InvalidPath, final.Error?.ErrorCode);
        Assert.Equal("UNRELATED-VICTIM-FILE", await File.ReadAllTextAsync(victimPath));
    }

    [Fact]
    public async Task NfsToLocalMove_TransientAttributeLookupFailure_FailsPlanAndPreservesSourceDirectory()
    {
        var localRoot = CreateSubdir("local-strict-list");
        var nfsSrc = new TransferFakeNfsSession
        {
            OmitAttrInReadDirPlusForPaths = ["pkg/secret.bin"],
            FailGetAttributesForPaths = ["pkg/secret.bin"],
        };
        nfsSrc.SeedDirectory("pkg");
        nfsSrc.SeedFile("pkg/ok.txt", Encoding.UTF8.GetBytes("ok"));
        nfsSrc.SeedFile("pkg/secret.bin", Encoding.UTF8.GetBytes("must-not-be-lost"));

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/pkg"),
            Destination = StorageAddress.Create("local-dest", "/pkg"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);

        // Source directory and omitted file must NOT be deleted when listing failed transiently.
        Assert.True(nfsSrc.Exists("pkg"));
        Assert.True(nfsSrc.Exists("pkg/secret.bin"));
    }

    [Fact]
    public async Task OverwriteCopy_IntoExistingDestinationDirectorySymlink_IsRejectedWithoutModifyingTarget()
    {
        var localRoot = CreateSubdir("local-link-target");
        var outsideDir = CreateSubdir("outside-protected");
        var outsideFile = Path.Combine(outsideDir, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "OUTSIDE-ORIGINAL");

        // Create a directory symlink inside localRoot pointing to outsideDir.
        var destLinkPath = Path.Combine(localRoot, "docs");
        Directory.CreateSymbolicLink(destLinkPath, outsideDir);

        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("docs");
        nfsSrc.SeedFile("docs/secret.txt", Encoding.UTF8.GetBytes("OVERWRITTEN-THROUGH-SYMLINK"));

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/docs"),
            Destination = StorageAddress.Create("local-dest", "/docs"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.InvalidOperation, final.Error?.ErrorCode);
        Assert.Equal("OUTSIDE-ORIGINAL", await File.ReadAllTextAsync(outsideFile));
    }

    [Fact]
    public async Task NfsToCaseInsensitiveDestinationMove_NameCollision_FailsBeforeWritingOrDeletingSource()
    {
        var localRoot = CreateSubdir("local-ci-dest");
        var innerLocal = CreateLocalProvider("local-ci", localRoot);
        var caseInsensitiveDest = new CaseInsensitiveDestinationWrapper(innerLocal);

        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("docs");
        nfsSrc.SeedFile("docs/report.txt", Encoding.UTF8.GetBytes("lower-report"));
        nfsSrc.SeedFile("docs/REPORT.txt", Encoding.UTF8.GetBytes("upper-report"));

        var registry = new StorageRegistry();
        registry.Register(caseInsensitiveDest);
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/docs"),
            Destination = StorageAddress.Create("local-ci", "/docs"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.AlreadyExists, final.Error?.ErrorCode);

        // Neither source file may be deleted when planning detected a case-insensitive collision.
        Assert.True(nfsSrc.Exists("docs/report.txt"));
        Assert.True(nfsSrc.Exists("docs/REPORT.txt"));
    }

    [Fact]
    public async Task NfsToWindowsLocalMove_TrailingDotFilename_IsRejectedBeforeWritingOrDeletingSource()
    {
        var localRoot = CreateSubdir("local-win-trailing-dot");
        var caseInsensitiveDest = new CaseInsensitiveDestinationWrapper(CreateLocalProvider("local-win", localRoot));

        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("docs");
        nfsSrc.SeedFile("docs/report.txt", Encoding.UTF8.GetBytes("normal-report"));
        nfsSrc.SeedFile("docs/report.txt.", Encoding.UTF8.GetBytes("trailing-dot-report"));

        var registry = new StorageRegistry();
        registry.Register(caseInsensitiveDest);
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/docs"),
            Destination = StorageAddress.Create("local-win", "/docs"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.InvalidPath, final.Error?.ErrorCode);

        // Source files must remain intact when planning rejects unsupported Windows filenames.
        Assert.True(nfsSrc.Exists("docs/report.txt"));
        Assert.True(nfsSrc.Exists("docs/report.txt."));
    }

    [Fact]
    public async Task LocalToLocalCopy_PreservesModificationTimeAndUnixExecutableMode()
    {
        var rootA = CreateSubdir("meta-a");
        var rootB = CreateSubdir("meta-b");
        var srcPath = Path.Combine(rootA, "deploy.sh");
        await File.WriteAllTextAsync(srcPath, "#!/bin/sh\necho hi\n");

        var expectedWriteUtc = new DateTime(2024, 5, 10, 8, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(srcPath, expectedWriteUtc);
        var expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                           UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                           UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(srcPath, expectedMode);
        }

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-a", rootA));
        registry.Register(CreateLocalProvider("local-b", rootB));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-a", "/deploy.sh"),
            Destination = StorageAddress.Create("local-b", "/deploy.sh"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });

        var done = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Completed, done.Status);

        var destPath = Path.Combine(rootB, "deploy.sh");
        Assert.Equal(expectedWriteUtc, File.GetLastWriteTimeUtc(destPath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(expectedMode, File.GetUnixFileMode(destPath));
        }
    }

    [Fact]
    public async Task CrossVolumeMove_FileAddedToSourceAfterPlanning_IsPreservedInsteadOfDeleted()
    {
        var localRoot = CreateSubdir("local-concurrent-add");
        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("folder");
        nfsSrc.SeedFile("folder/original.txt", Encoding.UTF8.GetBytes("original-data"));
        nfsSrc.CustomReadAsyncHandler = async (path, destination, ct) =>
        {
            // Simulate another client adding a new file into the source directory AFTER planning.
            nfsSrc.SeedFile("folder/added-mid-move.txt", Encoding.UTF8.GetBytes("must-survive"));
            await destination.WriteAsync(Encoding.UTF8.GetBytes("original-data"), ct);
        };

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/folder"),
            Destination = StorageAddress.Create("local-dest", "/folder"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        var done = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Completed, done.Status);

        // Copied file was moved to destination and removed from source.
        Assert.Equal("original-data", await File.ReadAllTextAsync(Path.Combine(localRoot, "folder", "original.txt")));
        Assert.False(nfsSrc.Exists("folder/original.txt"));

        // Newly added file and its parent directory MUST be retained on source!
        Assert.True(nfsSrc.Exists("folder"));
        Assert.True(nfsSrc.Exists("folder/added-mid-move.txt"));
    }

    [Fact]
    public async Task CancelPendingTaskAndRetryImmediately_OldWorkerDoesNotCancelRetriedAttempt()
    {
        var localRoot = CreateSubdir("local-pending-retry");
        var blockerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var nfsSrc = new TransferFakeNfsSession
        {
            CustomReadAsyncHandler = async (path, destination, ct) =>
            {
                if (path == "blocker.bin")
                {
                    blockerStarted.TrySetResult();
                    await releaseBlocker.Task.WaitAsync(ct);
                }

                await destination.WriteAsync(Encoding.UTF8.GetBytes($"data:{path}"), ct);
            },
        };
        nfsSrc.SeedFile("blocker.bin", Encoding.UTF8.GetBytes("data:blocker.bin"));
        nfsSrc.SeedFile("queued.bin", Encoding.UTF8.GetBytes("data:queued.bin"));

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        // Concurrency = 1 so queued.bin waits in Pending while blocker.bin holds the slot.
        using var manager = new TransferManager(registry, maxConcurrency: 1);

        var blocker = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/blocker.bin"),
            Destination = StorageAddress.Create("local-dest", "/blocker.bin"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });
        await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queued = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/queued.bin"),
            Destination = StorageAddress.Create("local-dest", "/queued.bin"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });

        // Cancel while Pending and immediately retry before the old worker finishes unwinding.
        manager.Cancel(queued.Id);
        await manager.RetryAsync(queued.Id);

        releaseBlocker.TrySetResult();
        var blockerDone = await WaitForTerminalStateAsync(manager, blocker.Id);
        var queuedDone = await WaitForTerminalStateAsync(manager, queued.Id);

        Assert.Equal(TransferTaskStatus.Completed, blockerDone.Status);
        Assert.Equal(TransferTaskStatus.Completed, queuedDone.Status);
        Assert.Equal("data:queued.bin", await File.ReadAllTextAsync(Path.Combine(localRoot, "queued.bin")));
    }

    [Fact]
    public async Task OverwriteCopy_DirectoryOntoSourceAncestor_IsRejectedWithoutCorruptingSource()
    {
        var localRoot = CreateSubdir("local-ancestor-overwrite");
        var treeTree = Path.Combine(localRoot, "tree", "tree");
        var treeTreeTree = Path.Combine(treeTree, "tree");
        Directory.CreateDirectory(treeTreeTree);

        var outerFoo = Path.Combine(treeTree, "foo.txt");
        var innerFoo = Path.Combine(treeTreeTree, "foo.txt");
        await File.WriteAllTextAsync(outerFoo, "OUTER-ORIGINAL");
        await File.WriteAllTextAsync(innerFoo, "INNER-ORIGINAL");

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-a", localRoot));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("local-a", "/tree/tree"),
            Destination = StorageAddress.Create("local-a", "/tree"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Overwrite,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.InvalidOperation, final.Error?.ErrorCode);

        // Original source files must remain completely untouched.
        Assert.Equal("OUTER-ORIGINAL", await File.ReadAllTextAsync(outerFoo));
        Assert.Equal("INNER-ORIGINAL", await File.ReadAllTextAsync(innerFoo));
    }

    [Fact]
    public async Task CrossVolumeMove_SourceFileModifiedDuringTransfer_RetainsModifiedSourceAndFails()
    {
        var localRoot = CreateSubdir("local-src-modified");
        var nfsSrc = new TransferFakeNfsSession();
        nfsSrc.SeedDirectory("batch");
        nfsSrc.SeedFile("batch/first.txt", Encoding.UTF8.GetBytes("v1"));
        nfsSrc.SeedFile("batch/second.txt", Encoding.UTF8.GetBytes("second-data"));
        nfsSrc.CustomReadAsyncHandler = async (path, destination, ct) =>
        {
            if (path == "batch/second.txt")
            {
                // Replace first.txt on source AFTER first.txt was already copied.
                nfsSrc.SeedFile("batch/first.txt", Encoding.UTF8.GetBytes("v2-updated-concurrently"));
            }

            await destination.WriteAsync(nfsSrc.GetFileBytes(path), ct);
        };

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("local-dest", localRoot));
        registry.Register(CreateNfsProvider("nfs-src", nfsSrc));

        using var manager = new TransferManager(registry);

        var task = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.CreatePosix("nfs-src", "/batch"),
            Destination = StorageAddress.Create("local-dest", "/batch"),
            Operation = TransferOperationKind.Move,
            ConflictResolution = ConflictResolution.Fail,
        });

        var final = await WaitForTerminalStateAsync(manager, task.Id);
        Assert.Equal(TransferTaskStatus.Failed, final.Status);
        Assert.Equal(StorageErrorCode.InvalidOperation, final.Error?.ErrorCode);

        // Modified source file must be retained with its newer contents instead of being deleted!
        Assert.True(nfsSrc.Exists("batch/first.txt"));
        Assert.Equal("v2-updated-concurrently", Encoding.UTF8.GetString(nfsSrc.GetFileBytes("batch/first.txt")));
    }

    private sealed class CaseInsensitiveDestinationWrapper(IStorageProvider inner) : IStorageProvider
    {
        public string VolumeId => inner.VolumeId;
        public StorageCategory Category => inner.Category;
        public StorageCapabilities Capabilities => inner.Capabilities with { SupportsCaseSensitiveNames = false };

        public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default) => inner.GetVolumeInfoAsync(cancellationToken);
        public Task<DirectoryListingDto> ListDirectoryAsync(string path, ListDirectoryOptions? options = null, CancellationToken cancellationToken = default) => inner.ListDirectoryAsync(path, options, cancellationToken);
        public Task<FileNodeDto> GetNodeAsync(string path, CancellationToken cancellationToken = default) => inner.GetNodeAsync(path, cancellationToken);
        public Task<FileNodeDto> CreateDirectoryAsync(string path, CreateDirectoryOptions? options = null, CancellationToken cancellationToken = default) => inner.CreateDirectoryAsync(path, options, cancellationToken);
        public Task<FileNodeDto> CreateFileAsync(string path, CreateFileOptions? options = null, CancellationToken cancellationToken = default) => inner.CreateFileAsync(path, options, cancellationToken);
        public Task<FileNodeDto> MoveAsync(string sourcePath, string destinationPath, ConflictResolution conflictResolution = ConflictResolution.Fail, CancellationToken cancellationToken = default) => inner.MoveAsync(sourcePath, destinationPath, conflictResolution, cancellationToken);
        public Task DeleteAsync(string path, DeleteOptions? options = null, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, options, cancellationToken);
        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) => inner.OpenReadAsync(path, cancellationToken);
        public Task<Stream> OpenWriteAsync(string path, WriteFileOptions? options = null, CancellationToken cancellationToken = default) => inner.OpenWriteAsync(path, options, cancellationToken);
    }

    private string CreateSubdir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static LocalStorageProvider CreateLocalProvider(string volumeId, string rootPath) =>
        new(new LocalDriveSnapshot
        {
            VolumeId = volumeId,
            Name = volumeId,
            RootNativePath = rootPath,
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 10L * 1024 * 1024 * 1024,
            FreeBytes = 5L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = false,
        });

    private static NfsStorageProvider CreateNfsProvider(string volumeId, INfsClientSession session) =>
        new(
            volumeId,
            volumeId,
            new NfsMountConfigDto
            {
                Host = "nas.test",
                ExportPath = "/export",
                Protocol = "NFSv3 (TCP)",
                Uid = 1000,
                Gid = 1000,
                ReadOnly = false,
            },
            session);

    private static byte[] CreateDeterministicBytes(int length)
    {
        var buffer = new byte[length];
        var rng = new Random(42);
        rng.NextBytes(buffer);
        return buffer;
    }

    private static async Task<TransferTaskDto> WaitForTerminalStateAsync(
        TransferManager manager,
        string taskId,
        int timeoutMs = 10_000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = manager.GetTask(taskId);
            if (current.Status is TransferTaskStatus.Completed or TransferTaskStatus.Failed or TransferTaskStatus.Cancelled)
            {
                return current;
            }

            await Task.Delay(15);
        }

        throw new TimeoutException($"Transfer task '{taskId}' did not reach a terminal state within {timeoutMs}ms.");
    }

    private sealed class TransferFakeNfsSession : INfsClientSession
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, FakeNode> _nodes = new(StringComparer.Ordinal);
        private ulong _nextFileId = 10;

        public TransferFakeNfsSession()
        {
            _nodes["."] = new FakeNode(NfsType.Dir, 0x1ED, 1, null);
        }

        public bool IsConnected { get; private set; } = true;
        public bool IsMounted { get; private set; } = true;
        public int ChunkDelayMs { get; set; }
        public int? ReadLimit { get; init; }
        public int ReadChunkSize { get; init; } = int.MaxValue;
        public bool RejectFirstWriteAfterRead { get; init; }
        public int FailNextWriteCount { get; set; }
        public bool EnforceParentWritePermissions { get; set; }
        public HashSet<string> OmitAttrInReadDirPlusForPaths { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> FailGetAttributesForPaths { get; init; } = new(StringComparer.Ordinal);
        public int WriteSafelyCallCount { get; private set; }
        public int WriteAsyncCallCount { get; private set; }
        public int CommitCallCount { get; private set; }
        public int ReadAsyncCallCount { get; private set; }
        public int ReadAtCallCount { get; private set; }
        public int MoveCallCount { get; private set; }

        public Func<string, Stream, CancellationToken, Task>? CustomReadAsyncHandler { get; set; }

        public void SeedDirectory(string relativePath, uint mode = 0x1ED)
        {
            lock (_lock)
            {
                _nodes[relativePath] = new FakeNode(NfsType.Dir, mode, _nextFileId++, null);
            }
        }

        public uint GetMode(string relativePath)
        {
            lock (_lock)
            {
                return _nodes[relativePath].Mode;
            }
        }

        public void SeedFile(string relativePath, byte[] content)
        {
            lock (_lock)
            {
                _nodes[relativePath] = new FakeNode(NfsType.Reg, 0x1A4, _nextFileId++, content.ToArray());
            }
        }

        public void SeedSymlink(string relativePath)
        {
            lock (_lock)
            {
                _nodes[relativePath] = new FakeNode(NfsType.Lnk, 0x1FF, _nextFileId++, null);
            }
        }

        public bool Exists(string relativePath)
        {
            lock (_lock)
            {
                return _nodes.ContainsKey(relativePath);
            }
        }

        public byte[] GetFileBytes(string relativePath)
        {
            lock (_lock)
            {
                if (!_nodes.TryGetValue(relativePath, out var node) || node.Content is null)
                {
                    throw new KeyNotFoundException($"NFS file '{relativePath}' not found.");
                }

                return node.Content.ToArray();
            }
        }

        public Task ConnectAsync(string server, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NfsExport>>(Array.Empty<NfsExport>());
        public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnMountDeviceAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
            Task.FromResult(new NfsFileSystemStat(
                100UL * 1024 * 1024 * 1024,
                50UL * 1024 * 1024 * 1024,
                50UL * 1024 * 1024 * 1024,
                1_000_000,
                500_000,
                500_000,
                TimeSpan.Zero));

        public Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var prefix = path == "." ? string.Empty : path + "/";
                var list = new List<NfsEntryPlus>();
                foreach (var (key, node) in _nodes)
                {
                    if (key == "." || !key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var rest = key[prefix.Length..];
                    if (string.IsNullOrEmpty(rest) || rest.Contains('/'))
                    {
                        continue;
                    }

                    var attr = OmitAttrInReadDirPlusForPaths.Contains(key) ? null : ToFattr(node);
                    list.Add(new NfsEntryPlus(
                        rest,
                        node.FileId,
                        attr,
                        Encoding.UTF8.GetBytes(key)));
                }

                return Task.FromResult<IReadOnlyList<NfsEntryPlus>>(list);
            }
        }

        public Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NfsEntry>>(Array.Empty<NfsEntry>());

        public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (FailGetAttributesForPaths.Contains(path))
                {
                    throw new IOException($"Simulated transient GETATTR failure for '{path}'.");
                }

                if (!_nodes.TryGetValue(path, out var node))
                {
                    throw new NfsException($"Path '{path}' not found.", NfsV3Status.NoEnt);
                }

                return Task.FromResult(ToFattr(node));
            }
        }

        public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NfsException("Not a symlink.", NfsV3Status.Inval);

        public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (_nodes.TryGetValue(path, out var node))
                {
                    node.Mode = mode;
                }
            }
            return Task.CompletedTask;
        }

        public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                EnsureParentWritableNoLock(path);
                if (_nodes.ContainsKey(path))
                {
                    throw new NfsException($"Directory '{path}' already exists.", NfsV3Status.Exist);
                }

                var node = new FakeNode(NfsType.Dir, 0x1ED, _nextFileId++, null);
                _nodes[path] = node;
                return Task.FromResult(new NfsLookup(Encoding.UTF8.GetBytes(path), ToFattr(node)));
            }
        }

        public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                var node = new FakeNode(NfsType.Reg, 0x1A4, _nextFileId++, Array.Empty<byte>());
                _nodes[path] = node;
                return Task.FromResult(new NfsLookup(Encoding.UTF8.GetBytes(path), ToFattr(node)));
            }
        }

        public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                MoveCallCount++;
                if (!_nodes.TryGetValue(sourcePath, out var node))
                {
                    throw new NfsException($"Source '{sourcePath}' not found.", NfsV3Status.NoEnt);
                }

                _nodes.Remove(sourcePath);
                _nodes[targetPath] = node;
            }
            return Task.CompletedTask;
        }

        public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!_nodes.Remove(path))
                {
                    throw new NfsException($"File '{path}' not found.", NfsV3Status.NoEnt);
                }
            }
            return Task.CompletedTask;
        }

        public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!_nodes.ContainsKey(path))
                {
                    throw new NfsException($"Directory '{path}' not found.", NfsV3Status.NoEnt);
                }

                var prefix = path + "/";
                var children = _nodes.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                if (children.Count > 0 && !recursive)
                {
                    throw new NfsException($"Directory '{path}' is not empty.", NfsV3Status.NotEmpty);
                }

                foreach (var child in children)
                {
                    _nodes.Remove(child);
                }

                _nodes.Remove(path);
            }
            return Task.CompletedTask;
        }

        public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!_nodes.TryGetValue(path, out var node))
                {
                    throw new NfsException($"File '{path}' not found.", NfsV3Status.NoEnt);
                }

                return Task.FromResult(new NfsLookup(Encoding.UTF8.GetBytes(path), ToFattr(node)));
            }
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
            var key = Encoding.UTF8.GetString(fileHandle);
            lock (_lock)
            {
                ReadAtCallCount++;
                if (!_nodes.TryGetValue(key, out var node) || node.Content is null)
                {
                    throw new NfsException($"File '{key}' not found.", NfsV3Status.NoEnt);
                }

                var length = Math.Min(ReadLimit ?? int.MaxValue, node.Content.Length);
                if ((long)offset >= length)
                {
                    return Task.FromResult((0, true));
                }

                var toCopy = (int)Math.Min(Math.Min(count, ReadChunkSize), length - (long)offset);
                Buffer.BlockCopy(node.Content, (int)offset, buffer, bufferOffset, toCopy);
                var eof = (long)offset + toCopy >= length;
                return Task.FromResult((toCopy, eof));
            }
        }

        public async Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                ReadAsyncCallCount++;
            }

            if (CustomReadAsyncHandler is not null)
            {
                await CustomReadAsyncHandler(sourceRemotePath, destination, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[] content;
            lock (_lock)
            {
                if (!_nodes.TryGetValue(sourceRemotePath, out var node) || node.Content is null)
                {
                    throw new NfsException($"File '{sourceRemotePath}' not found.", NfsV3Status.NoEnt);
                }

                content = node.Content.ToArray();
            }

            const int chunkSize = 32 * 1024;
            for (var offset = 0; offset < content.Length; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var len = Math.Min(chunkSize, content.Length - offset);
                await destination.WriteAsync(content.AsMemory(offset, len), cancellationToken).ConfigureAwait(false);
                if (ChunkDelayMs > 0)
                {
                    await Task.Delay(ChunkDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public async Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                WriteSafelyCallCount++;
                EnsureParentWritableNoLock(targetRemotePath);
                if (FailNextWriteCount > 0)
                {
                    FailNextWriteCount--;
                    throw new IOException("Simulated transient NFS write failure.");
                }
            }

            if (RejectFirstWriteAfterRead && WriteSafelyCallCount == 1)
            {
                await source.ReadExactlyAsync(new byte[1], cancellationToken);
                throw new NfsException("Safe write unavailable", NfsV3Status.NotSupp);
            }

            using var ms = new MemoryStream();
            var buf = new byte[32 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await source.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                ms.Write(buf, 0, read);
                if (ChunkDelayMs > 0)
                {
                    await Task.Delay(ChunkDelayMs, cancellationToken).ConfigureAwait(false);
                }
            }

            lock (_lock)
            {
                _nodes[targetRemotePath] = new FakeNode(NfsType.Reg, 0x1A4, _nextFileId++, ms.ToArray());
            }
        }

        public async Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                WriteAsyncCallCount++;
            }

            await WriteSafelyAsync(targetRemotePath, source, cancellationToken).ConfigureAwait(false);
        }

        public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                CommitCallCount++;
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsMounted = false;
            IsConnected = false;
            return ValueTask.CompletedTask;
        }

        private void EnsureParentWritableNoLock(string path)
        {
            if (!EnforceParentWritePermissions)
            {
                return;
            }

            var slash = path.LastIndexOf('/');
            var parentKey = slash > 0 ? path[..slash] : ".";
            if (_nodes.TryGetValue(parentKey, out var parentNode) && (parentNode.Mode & 0x80) == 0)
            {
                throw new NfsException($"Parent directory '{parentKey}' is not writable.", NfsV3Status.Access);
            }
        }

        private static NfsFattr ToFattr(FakeNode node) =>
            new(node.Type, node.Type == NfsType.Dir ? 4096 : node.Content?.Length ?? 0, node.ModifiedAtUtc)
            {
                Mode = node.Mode,
                Uid = 1000,
                Gid = 1000,
                FileId = node.FileId,
            };

        private sealed class FakeNode(NfsType type, uint mode, ulong fileId, byte[]? content)
        {
            public NfsType Type { get; } = type;
            public uint Mode { get; set; } = mode;
            public ulong FileId { get; } = fileId;
            public byte[]? Content { get; } = content;
            public DateTime ModifiedAtUtc { get; } = DateTime.UtcNow;
        }
    }
}
