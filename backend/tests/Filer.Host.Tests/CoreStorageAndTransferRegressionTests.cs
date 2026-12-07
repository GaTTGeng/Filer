using System.Text;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Transfer;

namespace Filer.Host.Tests;

public sealed class CoreStorageAndTransferRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreStorageAndTransferRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-regression-test-{Guid.NewGuid():N}");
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
            // Ignore cleanup errors on temp files.
        }
    }

    private LocalStorageProvider CreateLocalProvider(string volumeId, string subDir, bool isReadOnly = false)
    {
        var root = Path.Combine(_tempRoot, subDir);
        Directory.CreateDirectory(root);
        return new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = volumeId,
            RootNativePath = root,
            VolumeLabel = subDir,
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 100L * 1024 * 1024 * 1024,
            FreeBytes = 50L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = isReadOnly,
        });
    }

    [Fact]
    public async Task LocalStorageProvider_NormalizesPathsAndRejectsTraversalOrNullBytes()
    {
        var provider = CreateLocalProvider("vol-local-norm", "norm");

        var created = await provider.CreateDirectoryAsync(
            "\\alpha\\beta\\..\\gamma//",
            new CreateDirectoryOptions { CreateParents = true });
        Assert.Equal("/alpha/gamma", created.Path);

        var file = await provider.CreateFileAsync("/alpha/./gamma\\hello.txt");
        Assert.Equal("/alpha/gamma/hello.txt", file.Path);

        var fetched = await provider.GetNodeAsync("\\alpha\\gamma\\hello.txt");
        Assert.Equal("/alpha/gamma/hello.txt", fetched.Path);

        var traversalEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.GetNodeAsync("/alpha/../../outside.txt"));
        Assert.Equal(StorageErrorCode.InvalidPath, traversalEx.ErrorCode);

        var nullEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateFileAsync("/alpha/bad\0name.txt"));
        Assert.Equal(StorageErrorCode.InvalidPath, nullEx.ErrorCode);
    }

    [Fact]
    public async Task LocalStorageProvider_ReadOnlyVolumeRejectsAllMutationsWithReadOnlyErrorCode()
    {
        var root = Path.Combine(_tempRoot, "ro");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "existing.txt"), "data");

        var provider = CreateLocalProvider("vol-local-ro", "ro", isReadOnly: true);

        var ex1 = await Assert.ThrowsAsync<StorageException>(() => provider.CreateDirectoryAsync("/newdir"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex1.ErrorCode);

        var ex2 = await Assert.ThrowsAsync<StorageException>(() => provider.CreateFileAsync("/new.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex2.ErrorCode);

        var ex3 = await Assert.ThrowsAsync<StorageException>(() => provider.MoveAsync("/existing.txt", "/moved.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex3.ErrorCode);

        var ex4 = await Assert.ThrowsAsync<StorageException>(() => provider.CopyAsync("/existing.txt", "/copy.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex4.ErrorCode);

        var ex5 = await Assert.ThrowsAsync<StorageException>(() => provider.DeleteAsync("/existing.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex5.ErrorCode);

        var ex6 = await Assert.ThrowsAsync<StorageException>(() => provider.OpenWriteAsync("/existing.txt"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, ex6.ErrorCode);

        // Read operations still work on read-only volumes.
        var listing = await provider.ListDirectoryAsync(StoragePath.Root);
        Assert.Single(listing.Entries);
    }

    [Fact]
    public async Task LocalStorageProvider_CopyAsync_HandlesSkipFailOverwriteAndErrorCodeMapping()
    {
        var provider = CreateLocalProvider("vol-local-copy", "copy");
        var root = Path.Combine(_tempRoot, "copy");
        await File.WriteAllTextAsync(Path.Combine(root, "src.txt"), "fresh");
        await File.WriteAllTextAsync(Path.Combine(root, "dst.txt"), "original");

        // Fail
        var failEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CopyAsync("/src.txt", "/dst.txt", ConflictResolution.Fail));
        Assert.Equal(StorageErrorCode.AlreadyExists, failEx.ErrorCode);

        // Skip preserves destination content
        var skipped = await provider.CopyAsync("/src.txt", "/dst.txt", ConflictResolution.Skip);
        Assert.Equal("/dst.txt", skipped.Path);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(root, "dst.txt")));

        // Overwrite replaces destination content
        var overwritten = await provider.CopyAsync("/src.txt", "/dst.txt", ConflictResolution.Overwrite);
        Assert.Equal("/dst.txt", overwritten.Path);
        Assert.Equal("fresh", await File.ReadAllTextAsync(Path.Combine(root, "dst.txt")));

        // Error code mappings
        var notDirEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.ListDirectoryAsync("/src.txt"));
        Assert.Equal(StorageErrorCode.NotADirectory, notDirEx.ErrorCode);

        await provider.CreateDirectoryAsync("/nonempty");
        await provider.CreateFileAsync("/nonempty/child.txt");

        var isDirEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.OpenReadAsync("/nonempty"));
        Assert.Equal(StorageErrorCode.IsADirectory, isDirEx.ErrorCode);

        var notEmptyEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.DeleteAsync("/nonempty", new DeleteOptions { Recursive = false }));
        Assert.Equal(StorageErrorCode.DirectoryNotEmpty, notEmptyEx.ErrorCode);

        var missingEx = await Assert.ThrowsAsync<StorageException>(() =>
            provider.GetNodeAsync("/does-not-exist.txt"));
        Assert.Equal(StorageErrorCode.PathNotFound, missingEx.ErrorCode);
    }

    [Fact]
    public async Task StorageRegistry_EnforcesCrossVolumeCopyReadOnlyOpenWriteAndInvalidVolumeIds()
    {
        var registry = new StorageRegistry();
        var volA = CreateLocalProvider("vol-local-a", "reg-a");
        var volB = CreateLocalProvider("vol-local-b", "reg-b");
        var volRo = CreateLocalProvider("vol-local-ro", "reg-ro", isReadOnly: true);
        registry.Register(volA);
        registry.Register(volB);
        registry.Register(volRo);

        await volA.CreateFileAsync("/a.txt");

        var crossCopyEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.CopyAsync(
                StorageAddress.Create("vol-local-a", "/a.txt"),
                StorageAddress.Create("vol-local-b", "/a.txt")));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, crossCopyEx.ErrorCode);

        var roWriteEx = await Assert.ThrowsAsync<StorageException>(() =>
            registry.OpenWriteAsync(StorageAddress.Create("vol-local-ro", "/blocked.txt")));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, roWriteEx.ErrorCode);

        var invalidVolEx = Assert.Throws<StorageException>(() => registry.GetProvider("bad/vol:id"));
        Assert.Equal(StorageErrorCode.InvalidPath, invalidVolEx.ErrorCode);

        Assert.False(registry.TryGetProvider("", out _));
        Assert.False(registry.TryGetProvider("   ", out _));
    }

    [Fact]
    public async Task TransferManager_ValidatesEnqueueGuardsAndManagesCancelRetryAndClearCompleted()
    {
        var registry = new StorageRegistry();
        var volA = CreateLocalProvider("vol-local-a", "tx-a");
        var volB = CreateLocalProvider("vol-local-b", "tx-b");
        var volRo = CreateLocalProvider("vol-local-ro", "tx-ro", isReadOnly: true);
        registry.Register(volA);
        registry.Register(volB);
        registry.Register(volRo);

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "tx-a", "file.txt"), Encoding.UTF8.GetBytes("hello"));

        using var manager = new TransferManager(registry);

        // Missing volume -> VolumeNotFound
        var missingVolEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Create("vol-missing", "/file.txt"),
                Destination = StorageAddress.Create("vol-local-b", "/file.txt"),
                Operation = TransferOperationKind.Copy,
            }));
        Assert.Equal(StorageErrorCode.VolumeNotFound, missingVolEx.ErrorCode);

        // Read-only destination -> ReadOnlyVolume
        var roDestEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Create("vol-local-a", "/file.txt"),
                Destination = StorageAddress.Create("vol-local-ro", "/file.txt"),
                Operation = TransferOperationKind.Copy,
            }));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, roDestEx.ErrorCode);

        // Root source or destination -> InvalidOperation
        var rootEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Root("vol-local-a"),
                Destination = StorageAddress.Create("vol-local-b", "/copy"),
                Operation = TransferOperationKind.Copy,
            }));
        Assert.Equal(StorageErrorCode.InvalidOperation, rootEx.ErrorCode);

        // Unknown task cancel & retry -> PathNotFound
        var cancelUnknownEx = Assert.Throws<StorageException>(() =>
            manager.Cancel("nonexistent-task"));
        Assert.Equal(StorageErrorCode.PathNotFound, cancelUnknownEx.ErrorCode);

        var retryUnknownEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.RetryAsync("nonexistent-task"));
        Assert.Equal(StorageErrorCode.PathNotFound, retryUnknownEx.ErrorCode);

        // Enqueue a valid transfer, wait for completion, then verify ClearCompleted
        var okTask = await manager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("vol-local-a", "/file.txt"),
            Destination = StorageAddress.Create("vol-local-b", "/file.txt"),
            Operation = TransferOperationKind.Copy,
            ConflictResolution = ConflictResolution.Fail,
        });

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        TransferTaskDto done;
        while (true)
        {
            done = manager.GetTask(okTask.Id);
            if (done.Status == TransferTaskStatus.Completed || DateTimeOffset.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(20);
        }

        Assert.Equal(TransferTaskStatus.Completed, done.Status);

        // Enqueue a task for a missing source so it fails with PathNotFound
        var missingSourceEx = await Assert.ThrowsAsync<StorageException>(() =>
            manager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Create("vol-local-a", "/no-such-file.txt"),
                Destination = StorageAddress.Create("vol-local-b", "/no-such-file.txt"),
                Operation = TransferOperationKind.Copy,
            }));
        Assert.Equal(StorageErrorCode.PathNotFound, missingSourceEx.ErrorCode);

        // ClearCompleted removes completed task
        var cleared = manager.ClearCompleted(includeFailedAndCancelled: false);
        Assert.Equal(1, cleared);
        Assert.Empty(manager.ListTasks());
    }
}
