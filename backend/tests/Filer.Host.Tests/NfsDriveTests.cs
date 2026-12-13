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

public sealed class NfsDriveTests
{
    // Dokan's own mock constructs a WindowsIdentity; these callbacks need no native driver.
    internal sealed class FileInfoStub : IDokanFileInfo
    {
        public object? Context { get; set; }
        public bool DeletePending { get; set; }
        public bool IsDirectory { get; set; }
        public bool NoCache => false;
        public bool PagingIo => false;
        public int ProcessId => 42;
        public bool SynchronousIo => true;
        public bool WriteToEndOfFile => false;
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
