using System.Text.Json;
using DokanNet;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Access = DokanNet.FileAccess;
using MemorySession = Filer.Host.Tests.NfsMutationsAndQuickLookTests.MutableInMemoryNfsSession;
using static DokanNet.DokanResult;

namespace Filer.Host.Tests;

public sealed partial class NfsDriveTests
{
    // Dokan's own mock constructs a WindowsIdentity; these callbacks need no native driver.
    internal sealed class FileInfoStub : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache => false;
        public bool PagingIo { get; set; }
        public int ProcessId => 42;
        public bool SynchronousIo => true;
        public bool WriteToEndOfFile { get; set; }
        public System.Security.Principal.WindowsIdentity GetRequestor() => throw new NotSupportedException();
        public bool TryResetTimeout(int milliseconds) => false;
    }

    private sealed class Factory : INfsClientFactory
    {
        public MemorySession Last { get; private set; } = null!;
        public INfsClientSession CreateSession(NfsMountConfigDto config) => Last = new MemorySession();
    }

    private sealed class Lease(CancellationToken lifetime, Action stopped) : IDisposable
    {
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Revoked => lifetime.IsCancellationRequested;
        public void ExternalUnmount() => stopped();
        public void Dispose() => Closed.TrySetResult();
    }

    private sealed class Host : INfsDriveHost
    {
        public bool Fail { get; set; }
        public List<Lease> Leases { get; } = [];
        public IDisposable Mount(NfsStorageProvider provider, string letter, CancellationToken lifetime, Action stopped)
        {
            if (Fail) throw new StorageException(StorageErrorCode.UnsupportedOperation, "no driver");
            var lease = new Lease(lifetime, stopped);
            Leases.Add(lease);
            return lease;
        }
        public void Dispose() { }
    }

    private static NfsMountRequest Request(string name = "data", bool readOnly = true) => new()
    {
        VolumeId = "nfs-" + name,
        DisplayName = name,
        Config = new NfsMountConfigDto
        {
            Host = "test.invalid",
            ExportPath = "/" + name,
            ReadOnly = readOnly,
            DriveLetter = "T:", // An old saved setting must not attach or advertise a drive.
        },
    };

    [Fact]
    public async Task TraySuspension_KeepsDriveMapped_AndPreservesUnmountedIdentityUntilRestoreOrExplicitUnmount()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var mapped = await manager.MountAsync(Request("mapped"));
        await manager.SetDriveAsync(mapped.Id, "W:", true);
        var ordinary = await manager.MountAsync(Request("ordinary"));

        // The manager-side guard is also required when a drive was mapped after the list snapshot.
        Assert.False(await manager.SuspendForTrayAsync(mapped.Id));
        var lease = Assert.Single(host.Leases);

        async Task<JsonElement[]> ListAsync()
        {
            using var doc = JsonDocument.Parse(await bridge.DispatchJsonAsync(
                """{"jsonrpc":"2.0","id":1,"method":"storage.listVolumes","params":{"category":"nfs"}}"""));
            return doc.RootElement.GetProperty("result").EnumerateArray().Select(v => v.Clone()).ToArray();
        }

        static JsonElement Find(JsonElement[] list, string id) =>
            Assert.Single(list, v => v.GetProperty("id").GetString() == id);

        bridge.SetTrayMountPolicy(true);
        await bridge.ReconcileTrayMountsAsync();
        Assert.True(registry.TryGetProvider(mapped.Id, out _));
        Assert.False(registry.TryGetProvider(ordinary.Id, out _));
        var hidden = await ListAsync();
        Assert.Equal("W:", Find(hidden, mapped.Id).GetProperty("driveLetter").GetString());
        Assert.False(lease.Revoked);
        var suspended = Find(hidden, ordinary.Id);
        Assert.False(suspended.GetProperty("mounted").GetBoolean());
        Assert.True(suspended.GetProperty("traySuspended").GetBoolean());

        bridge.SetTrayMountPolicy(false);
        await bridge.ReconcileTrayMountsAsync();
        Assert.True(registry.TryGetProvider(ordinary.Id, out _));
        Assert.True(Find(await ListAsync(), ordinary.Id).GetProperty("mounted").GetBoolean());
        Assert.False(lease.Revoked);

        bridge.SetTrayMountPolicy(true);
        await bridge.ReconcileTrayMountsAsync();
        using var unmount = JsonDocument.Parse(await bridge.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":2,"method":"nfs.unmount","params":{"volumeId":"nfs-ordinary"}}"""));
        Assert.True(unmount.RootElement.GetProperty("result").GetProperty("unmounted").GetBoolean());
        bridge.SetTrayMountPolicy(false);
        await bridge.ReconcileTrayMountsAsync();
        Assert.False(registry.TryGetProvider(ordinary.Id, out _));
        Assert.Equal(mapped.Id, Assert.Single(await ListAsync()).GetProperty("id").GetString());
        Assert.False(lease.Revoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraySuspension_WaitsForPreflightAndForGapsBetweenBatchItems(bool useSubmission)
    {
        var temp = Directory.CreateTempSubdirectory("filer-tray-transfer-");
        try
        {
            var registry = new StorageRegistry();
            registry.Register(new LocalStorageProvider(new LocalDriveSnapshot
            {
                VolumeId = "local-files", Name = "Files", RootNativePath = temp.FullName,
                DriveType = LocalDriveType.Fixed, FileSystem = "NTFS", IsReady = true,
            }));
            var factory = new Factory();
            await using var manager = new NfsVolumeManager(registry, factory);
            using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
            var remote = await manager.MountAsync(Request());
            var session = factory.Last;
            session.AddFile("first.txt", [1]);
            session.AddFile("second.txt", [2]);
            var firstDone = new TaskCompletionSource<TransferTaskDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondDone = new TaskCompletionSource<TransferTaskDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.TransferManager.TaskUpdated += (_, task) =>
            {
                if (task.Status is TransferTaskStatus.Completed or TransferTaskStatus.Failed or TransferTaskStatus.Cancelled)
                {
                    (task.Title == "first.txt" ? firstDone : secondDone).TrySetResult(task);
                }
            };

            async Task<JsonElement> Call(string method, object? parameters = null)
            {
                using var response = JsonDocument.Parse(await bridge.DispatchJsonAsync(
                    JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters })));
                Assert.False(response.RootElement.TryGetProperty("error", out _), response.RootElement.ToString());
                return response.RootElement.GetProperty("result").Clone();
            }
            Task<JsonElement> Enqueue(string name) => Call("transfer.enqueue", new
            {
                source = new { volumeId = remote.Id, path = "/" + name },
                destination = new { volumeId = "local-files", path = "/" + name },
                title = name,
                operation = "copy",
                conflictResolution = "fail",
            });

            var timeout = TimeSpan.FromSeconds(10);
            Guid submissionId = default;
            if (useSubmission)
            {
                submissionId = (await Call("transfer.beginSubmission")).GetProperty("submissionId").GetGuid();
                await Enqueue("first.txt");
                Assert.Equal(TransferTaskStatus.Completed, (await firstDone.Task.WaitAsync(timeout)).Status);

                // The first file is done and the second RPC has not even entered preflight.
                bridge.SetTrayMountPolicy(true);
                await bridge.ReconcileTrayMountsAsync().WaitAsync(timeout);
                Assert.True(registry.TryGetProvider(remote.Id, out _));
            }

            var preflightEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePreflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pauseOnce = 0;
            session.BeforeGetAttributesAsync = async (path, ct) =>
            {
                if (path == "second.txt" && Interlocked.Exchange(ref pauseOnce, 1) == 0)
                {
                    preflightEntered.SetResult();
                    await releasePreflight.Task.WaitAsync(timeout, ct);
                }
            };

            var enqueue = Enqueue("second.txt");
            await preflightEntered.Task.WaitAsync(timeout);
            bridge.SetTrayMountPolicy(true);
            var reconcile = bridge.ReconcileTrayMountsAsync();
            try
            {
                Assert.False(reconcile.IsCompleted);
                Assert.True(registry.TryGetProvider(remote.Id, out _));
            }
            finally { releasePreflight.TrySetResult(); }
            await enqueue.WaitAsync(timeout);
            Assert.Equal(TransferTaskStatus.Completed, (await secondDone.Task.WaitAsync(timeout)).Status);
            await reconcile.WaitAsync(timeout);
            Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(System.IO.Path.Combine(temp.FullName, "second.txt")));

            if (useSubmission)
            {
                Assert.True(registry.TryGetProvider(remote.Id, out _));
                Assert.True((await Call("transfer.endSubmission", new { submissionId })).GetProperty("released").GetBoolean());
            }
            await bridge.ReconcileTrayMountsAsync().WaitAsync(timeout);
            Assert.False(registry.TryGetProvider(remote.Id, out _));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task TraySuspension_ReleasesOrphanedSubmissionWhenDocumentIsReplaced()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry, new Factory());
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var remote = await manager.MountAsync(Request());
        using var begin = JsonDocument.Parse(await bridge.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":1,"method":"transfer.beginSubmission"}"""));
        Assert.True(begin.RootElement.GetProperty("result").GetProperty("submissionId").TryGetGuid(out _));
        bridge.SetTrayMountPolicy(true);
        await bridge.ReconcileTrayMountsAsync();
        Assert.True(registry.TryGetProvider(remote.Id, out _));

        bridge.ResetTransferSubmissions();
        await bridge.ReconcileTrayMountsAsync();
        Assert.False(registry.TryGetProvider(remote.Id, out _));
    }

    [Fact]
    public async Task Rpc_UsesLiveLetterOnly_AndCannotReleaseAnotherVolume()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var volume = await manager.MountAsync(Request());
        Assert.Null(volume.DriveLetter);
        Assert.Null(volume.NfsConfig!.DriveLetter);
        Assert.Empty(host.Leases);

        using var response = JsonDocument.Parse(await bridge.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"1","method":"nfs.mapDrive","params":{"volumeId":"nfs-data","driveLetter":"W:"}}"""));
        Assert.Equal("W:", response.RootElement.GetProperty("result").GetProperty("driveLetter").GetString());
        var lease = Assert.Single(host.Leases);
        var other = await manager.MountAsync(Request("other"));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(other.Id, "W:", true));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(other.Id, "W:", false));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(volume.Id, "T:", false));
        Assert.False(lease.Revoked);

        using var unmap = JsonDocument.Parse(await bridge.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"2","method":"nfs.unmapDrive","params":{"volumeId":"nfs-data","driveLetter":"W:"}}"""));
        Assert.True(unmap.RootElement.GetProperty("result").GetProperty("mounted").GetBoolean());
        Assert.True(lease.Revoked);
        Assert.True(lease.Closed.Task.IsCompleted);
        Assert.Equal(2, manager.ActiveSessionCount);
    }

    [Fact]
    public async Task InvalidLetter_WritableVolume_AndMissingDriver_LeaveExistingMountsAlone()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        var writable = await manager.MountAsync(Request("writable", false));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(writable.Id, "W:", true));
        var volume = await manager.MountAsync(Request());
        foreach (var letter in new[] { "C:", "w:", "W", @"W:\", @"\\server", "W: " })
            await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(volume.Id, letter, true));
        Assert.Empty(host.Leases);

        host.Fail = true;
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(volume.Id, "V:", true));
        var provider = Assert.IsType<NfsStorageProvider>(registry.GetProvider(volume.Id));
        Assert.Null(provider.ToVolumeDtoSnapshot().DriveLetter);
        Assert.True(provider.IsMounted);
        host.Fail = false;
        Assert.Equal("V:", (await manager.SetDriveAsync(volume.Id, "V:", true)).DriveLetter);
    }

    [Fact]
    public async Task DisconnectAndExternalStop_RevokeImmediately_AndNeverDetachNewLeases()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        var volume = await manager.MountAsync(Request());
        var provider = Assert.IsType<NfsStorageProvider>(registry.GetProvider(volume.Id));
        await manager.SetDriveAsync(volume.Id, "W:", true);
        var first = host.Leases.Single();
        provider.SetConnectionState(VolumeConnectionState.Disconnected);
        Assert.True(first.Revoked);
        await first.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(provider.ToVolumeDtoSnapshot().DriveLetter);
        provider.SetConnectionState(VolumeConnectionState.Connected);
        Assert.Null(provider.ToVolumeDtoSnapshot().DriveLetter);

        await manager.SetDriveAsync(volume.Id, "W:", true);
        var second = host.Leases.Last();
        first.ExternalUnmount();
        Assert.False(second.Revoked);
        second.ExternalUnmount();
        await second.Closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(provider.ToVolumeDtoSnapshot().DriveLetter);

        await manager.SetDriveAsync(volume.Id, "T:", true);
        Assert.Null((await manager.ReconnectAsync(volume.Id)).DriveLetter);
        Assert.True(host.Leases.Last().Revoked);
        await manager.SetDriveAsync(volume.Id, "T:", true);
        await manager.UnmountAsync(volume.Id);
        Assert.True(host.Leases.Last().Revoked);

        await manager.MountAsync(Request());
        await manager.SetDriveAsync(volume.Id, "U:", true);
        await manager.DisposeAsync();
        Assert.True(host.Leases.Last().Revoked);
    }

    private static NtStatus Open(ReadOnlyNfsDrive drive, FileInfoStub info, FileShare share,
        Access access = Access.GenericRead, string path = @"\report.txt") =>
        drive.CreateFile(path, access, share, FileMode.Open, 0, 0, info);

    [Fact]
    public async Task SharedReaders_RejectAnExclusiveOpenUntilTheLastCleanup_EvenForHardLinks()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        var session = factory.Last;
        session.AddFile("Report.txt", [42]);
        session.AddHardLink("alias", "Report.txt");
        var drive = new ReadOnlyNfsDrive(Assert.Single(manager.GetMountedProviders()), CancellationToken.None, () => { });
        var first = new FileInfoStub();
        var second = new FileInfoStub();
        var exclusive = new FileInfoStub();

        Assert.Equal(Success, Open(drive, first, FileShare.Read, Access.ReadData));
        Assert.Equal(Success, Open(drive, second, FileShare.ReadWrite, path: @"\ALIAS"));
        Assert.Equal(SharingViolation, Open(drive, exclusive, FileShare.None));
        Assert.Null(exclusive.Context);
        drive.Cleanup(@"\report.txt", first);
        drive.Cleanup(@"\report.txt", first);
        drive.CloseFile(@"\report.txt", first);
        Assert.Equal(SharingViolation, Open(drive, exclusive, FileShare.Delete));
        drive.Cleanup(@"\alias", second);
        Assert.Equal(Success, Open(drive, exclusive, FileShare.None));
        drive.CloseFile(@"\alias", second);

        var other = new FileInfoStub();
        Assert.Equal(SharingViolation, Open(drive, other, FileShare.Read, Access.Execute, @"\alias"));
        Assert.Equal(SharingViolation, Open(drive, other, FileShare.ReadWrite));
        drive.CloseFile(@"\report.txt", exclusive); // Also releases if the driver skipped Cleanup.
        Assert.Equal(Success, Open(drive, other, FileShare.Read));
        drive.CloseFile(@"\report.txt", other);
        Assert.Equal(0, session.ReadAtCallCount);
    }

    [Fact]
    public async Task MetadataAccess_DoesNotReserveOrReadData_AndCleanupOnlyAllowsPagingReads()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        factory.Last.AddFile("report.txt", [7, 8]);
        var drive = new ReadOnlyNfsDrive(Assert.Single(manager.GetMountedProviders()), CancellationToken.None, () => { });
        var reader = new FileInfoStub();
        const string path = @"\report.txt";
        Assert.Equal(Success, Open(drive, reader, FileShare.None));
        var bytes = new byte[2];
        factory.Last.BeforeOpen = _ => throw new InvalidOperationException("Metadata should not open a data stream.");
        foreach (var access in new[] { Access.None, Access.ReadAttributes | Access.Synchronize, Access.ReadPermissions })
        {
            var metadata = new FileInfoStub();
            Assert.Equal(Success, Open(drive, metadata, FileShare.None, access));
            Assert.Equal(Success, drive.GetFileInformation(path, out var fileInfo, metadata));
            Assert.Equal(2, fileInfo.Length);
            Assert.Equal(AccessDenied, drive.ReadFile(path, bytes, out var read, 0, metadata));
            Assert.Equal(0, read);
            metadata.PagingIo = true;
            Assert.Equal(AccessDenied, drive.ReadFile(path, bytes, out _, 0, metadata));
            drive.CloseFile(path, metadata);
        }
        Assert.Equal(0, factory.Last.ReadAtCallCount);
        drive.Cleanup(path, reader);
        Assert.Equal(InvalidHandle, drive.ReadFile(path, bytes, out _, 0, reader));
        reader.PagingIo = true;
        Assert.Equal(Success, drive.ReadFile(path, bytes, out var count, 0, reader));
        Assert.Equal(2, count);
        Assert.Equal(new byte[] { 7, 8 }, bytes);
        drive.CloseFile(path, reader);
        Assert.Equal(InvalidHandle, drive.ReadFile(path, bytes, out _, 0, reader));
    }

    [Fact]
    public async Task FailedOpen_ReleasesReservation_AndSameInodeOnDifferentFileSystemsIsIndependent()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        var session = factory.Last;
        session.AddFile("report.txt", [4]);
        var drive = new ReadOnlyNfsDrive(Assert.Single(manager.GetMountedProviders()), CancellationToken.None, () => { });
        var original = new FileInfoStub();
        session.BeforeOpen = _ => throw new OperationCanceledException();
        Assert.Equal(NotReady, Open(drive, original, FileShare.None));
        Assert.Null(original.Context);
        session.BeforeOpen = null;
        Assert.Equal(Success, Open(drive, original, FileShare.None));

        var replacement = new FileInfoStub();
        session.ChangeFileSystem("report.txt", 2);
        session.BeforeOpen = path => session.ChangeFileSystem(path, 3);
        Assert.Equal(FileNotFound, Open(drive, replacement, FileShare.None));
        Assert.Null(replacement.Context);
        session.BeforeOpen = null;
        session.ChangeFileSystem("report.txt", 2);
        Assert.Equal(Success, Open(drive, replacement, FileShare.None));
        drive.CloseFile(@"\report.txt", replacement);
        drive.CloseFile(@"\report.txt", original);
    }

    [Fact]
    public async Task ExecuteOnlyOpen_ParticipatesInSharing_ButCannotReadOrdinaryData()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        factory.Last.AddFile("report.txt", [3]);
        var drive = new ReadOnlyNfsDrive(Assert.Single(manager.GetMountedProviders()), CancellationToken.None, () => { });
        var execute = new FileInfoStub();
        var reader = new FileInfoStub();
        Assert.Equal(Success, Open(drive, execute, FileShare.None, Access.GenericExecute));
        Assert.Equal(SharingViolation, Open(drive, reader, FileShare.Read));
        Assert.Equal(AccessDenied, drive.ReadFile(@"\report.txt", new byte[1], out _, 0, execute));
        Assert.Equal(0, factory.Last.ReadAtCallCount);
        drive.CloseFile(@"\report.txt", execute);
        Assert.Equal(Success, Open(drive, reader, FileShare.Read));
        drive.CloseFile(@"\report.txt", reader);
    }

    [Fact]
    public async Task PendingExclusiveOpen_BlocksCompetingReader_ButNotAnotherFile()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        var session = factory.Last;
        session.AddFile("report.txt", [1]);
        session.AddFile("unrelated.txt", [2]);
        var drive = new ReadOnlyNfsDrive(Assert.Single(manager.GetMountedProviders()), CancellationToken.None, () => { });
        var first = new FileInfoStub();
        var other = new FileInfoStub();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        session.BeforeOpen = path =>
        {
            if (path == "report.txt" && entered.TrySetResult() && !resume.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("First open did not resume.");
        };

        var pending = Task.Run(() => Open(drive, first, FileShare.None));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(SharingViolation, Open(drive, other, FileShare.Read));
            Assert.Equal(Success, Open(drive, other, FileShare.None, path: @"\unrelated.txt"));
            drive.CloseFile(@"\unrelated.txt", other);
        }
        finally
        {
            resume.Set();
        }
        Assert.Equal(Success, await pending);
        drive.CloseFile(@"\report.txt", first);
    }

    [Fact]
    public async Task DriverCallbacks_UseBoundedRangeReads_AndRejectMutationsBeforeRpc()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        var provider = Assert.Single(manager.GetMountedProviders());
        var session = factory.Last;
        session.AddDirectory("Docs");
        byte[] data = Enumerable.Range(0, 160000).Select(i => (byte)(i % 251)).ToArray();
        session.AddFile("Docs/Hello.txt", data);
        using var lifetime = new CancellationTokenSource();
        var drive = new ReadOnlyNfsDrive(provider, lifetime.Token, () => { });
        const string path = @"\docs\HELLO.txt";
        var info = new FileInfoStub();
        Assert.Equal(Success, drive.CreateFile(path, Access.GenericRead, FileShare.Read, FileMode.Open, 0, 0, info));
        Assert.Equal(Success, drive.GetFileInformation(path, out var meta, info));
        Assert.Equal(data.Length, meta.Length);
        Assert.True(meta.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Equal("Hello.txt", meta.FileName);
        Assert.Equal(0, session.ReadAtCallCount);
        var buffer = new byte[80000];
        Assert.Equal(Success, drive.ReadFile(path, buffer, out var count, 12, info));
        Assert.Equal(80000, count);
        Assert.Equal(data[12..80012], buffer);
        Assert.Equal(2, session.ReadAtCallCount);
        Assert.Equal(Success, drive.ReadFile(path, buffer, out count, 159999, info));
        Assert.Equal(1, count);
        Assert.Equal(data[^1], buffer[0]);
        Assert.Equal(Success, drive.ReadFile(path, buffer, out count, 160000, info));
        Assert.Equal(0, count);
        Assert.Equal(0, session.ReadAsyncCallCount);

        foreach (var access in new[] { Access.WriteData, Access.GenericWrite, Access.Delete, Access.ChangePermissions })
            Assert.Equal(AccessDenied, drive.CreateFile(path, access, FileShare.Read, FileMode.Open, 0, 0, info));
        Assert.Equal(AccessDenied, drive.CreateFile(path, 0, FileShare.Read, FileMode.Create, 0, 0, info));
        Assert.Equal(AccessDenied, drive.CreateFile(path, 0, FileShare.Read, FileMode.Open, FileOptions.DeleteOnClose, 0, info));
        Assert.Equal(AccessDenied, drive.WriteFile(path, buffer, out var written, 0, info));
        Assert.Equal(0, written);
        Assert.Equal(AccessDenied, drive.SetEndOfFile(path, 0, info));
        Assert.Equal(AccessDenied, drive.MoveFile(path, @"\other", true, info));
        Assert.Equal(AccessDenied, drive.DeleteFile(path, info));
        Assert.Equal(AccessDenied, drive.DeleteDirectory(@"\Docs", info));
        info.DeletePending = true;
        drive.Cleanup(path, info);
        lifetime.Cancel();
        Assert.Equal(NotReady, drive.ReadFile(path, buffer, out _, 0, info));
        drive.CloseFile(path, info);
        Assert.Null(info.Context);
        Assert.Empty(session.MoveCalls);
        Assert.Empty(session.DeletedFiles);
        Assert.Empty(session.DeletedDirectories);
        Assert.Equal(data, session.GetFileBytes("Docs/Hello.txt"));
    }

    [Fact]
    public async Task Names_AreExact_AndUnsafeOrAmbiguousNodesCannotBeOpened()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(Request());
        var provider = Assert.Single(manager.GetMountedProviders());
        var session = factory.Last;
        session.AddFile("résumé", [42]);
        session.AddDirectory("Docs");
        session.AddDirectory("DOCS");
        session.AddSymlink("link", "Docs");
        session.AddFile("bad ", [7]);
        session.AddFile("COM1.txt", [7]);
        var drive = new ReadOnlyNfsDrive(provider, CancellationToken.None, () => { });
        var info = new FileInfoStub();
        Assert.Equal(Success, drive.FindFiles(@"\", out var list, info));
        Assert.Equal("résumé", Assert.Single(list).FileName);
        foreach (var invalid in new[] { @"\docs", @"\Docs\x", @"\link", @"\link\child", @"\..", @"\\nas\data",
            @"\résumé:stream", @"\bad ", @"\COM1.txt", @"\.", @"C:\file", @"\a/b", @"\x\\y", @"\NUL" })
        {
            Assert.NotEqual(Success, drive.CreateFile(invalid, Access.GenericRead, FileShare.Read, FileMode.Open, 0, 0, info));
            Assert.Null(info.Context);
        }
        var original = await provider.GetNodeAsync("/résumé");
        session.AddFile("résumé", [99]);
        await Assert.ThrowsAsync<StorageException>(() => provider.OpenDriveReadAsync(original, CancellationToken.None));
        Assert.Equal(0, session.ReadAtCallCount);
    }

    [Fact]
    public async Task Explorer_OnlyUsesALiveMapping_AndNeverReinterpretsPosixNames()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var volume = await manager.MountAsync(Request());
        var provider = Assert.Single(manager.GetMountedProviders());
        Task<RpcResponse> Open(string path) => bridge.DispatchAsync(new RpcRequest
        {
            Method = "storage.openDirectoryInExplorer",
            Params = JsonSerializer.SerializeToElement(new { volumeId = volume.Id, path, driveLetter = "T:" }),
        });

        Assert.Equal(RpcErrorCodes.UnsupportedOperation, (await Open("/")).Error?.Code);
        await manager.SetDriveAsync(volume.Id, "W:", true);
        var root = await manager.ResolveMappedDirectoryAsync(provider, "/", CancellationToken.None);
        Assert.Equal(@"W:\", root.NativePath);
        var docs = await manager.ResolveMappedDirectoryAsync(provider, "/My Files/文档", CancellationToken.None);
        Assert.Equal(@"W:\My Files\文档", docs.NativePath);
        Assert.False(docs.Lifetime.IsCancellationRequested);
        foreach (var invalid in new[] { @"/a\b", "/A:stream", "/CON.txt", "/bad.", "/../bad" })
            Assert.Equal(RpcErrorCodes.InvalidParams, (await Open(invalid)).Error?.Code);

        await manager.SetDriveAsync(volume.Id, "W:", false);
        Assert.True(docs.Lifetime.IsCancellationRequested);
        Assert.Equal(RpcErrorCodes.UnsupportedOperation, (await Open("/My Files")).Error?.Code);
    }

    private sealed class Probe : ILocalDriveEnumerator
    {
        public event Action<LocalDriveSnapshot>? DriveProbeCompletedLate;
        public IReadOnlyList<LocalDriveSnapshot> GetDrives() => [new()
        {
            DriveLetter = "W:", RootNativePath = @"W:\", IsReady = true, FileSystem = "FilerNFS",
        }];
        public void Late() => DriveProbeCompletedLate?.Invoke(GetDrives()[0]);
    }

    [Fact]
    public void OwnDrives_NeverBecomeWritableLocalVolumes()
    {
        var registry = new StorageRegistry();
        var probe = new Probe();
        using var manager = new LocalVolumeManager(registry, probe);
        manager.RefreshVolumes();
        probe.Late();
        Assert.Equal(0, registry.Count);
    }
}
