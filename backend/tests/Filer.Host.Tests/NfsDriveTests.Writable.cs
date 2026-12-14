using System.Text.Json;
using DokanNet;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;
using NfsSharp.Protocol;
using Access = DokanNet.FileAccess;
using static DokanNet.DokanResult;

namespace Filer.Host.Tests;

public sealed partial class NfsDriveTests
{
    private const FileShare Shared = FileShare.ReadWrite | FileShare.Delete;
    private const Access Edit = Access.GenericRead | Access.GenericWrite | Access.Delete;
    private static NfsMountRequest WritableRequest()
    {
        var request = Request(readOnly: false);
        return request with { Config = request.Config with { DirectoryCache = false } };
    }

    private static WritableNfsDrive Writable(NfsVolumeManager manager, CancellationToken token = default) =>
        new(Assert.Single(manager.GetMountedProviders()), token, () => { });

    [Fact]
    public async Task Mapping_RequiresExplicitMatchingModeAndUncachedV3()
    {
        var registry = new StorageRegistry();
        var host = new Host();
        await using var manager = new NfsVolumeManager(registry, new Factory(), driveHost: host);
        using var bridge = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var ro = await manager.MountAsync(Request("readonly"));
        var cached = await manager.MountAsync(Request("cached", false));
        var rw = await manager.MountAsync(WritableRequest());
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(ro.Id, "W:", true, allowWrite: true));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(cached.Id, "W:", true, allowWrite: true));
        await Assert.ThrowsAsync<StorageException>(() => manager.SetDriveAsync(rw.Id, "W:", true));
        Assert.Empty(host.Leases);
        using var response = JsonDocument.Parse(await bridge.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"1","method":"nfs.mapDrive","params":{"volumeId":"nfs-data","driveLetter":"V:","allowWrite":true}}"""));
        Assert.Equal("V:", response.RootElement.GetProperty("result").GetProperty("driveLetter").GetString());
        Assert.Single(host.Leases);
        var unmounted = await manager.SetDriveAsync(rw.Id, "V:", false);
        Assert.True(unmounted.Mounted);
        Assert.Null(unmounted.DriveLetter);
    }

    [Fact]
    public async Task EditorSave_BoundedPartialWritesCommitAndAtomicReplacement()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("Document.txt", [7]);
        session.WriteLimit = 16 * 1024;
        session.Unstable = true;
        var drive = Writable(manager);
        var editor = new FileInfoStub();
        const string temp = @"\save.tmp";
        const string target = @"\document.txt";
        var data = new byte[131073];
        new Random(731).NextBytes(data);
        Assert.Equal(Success, drive.GetVolumeInformation(out _, out var flags, out _, out _, editor));
        Assert.False(flags.HasFlag(FileSystemFeatures.ReadOnlyVolume));
        Assert.Equal(Success, drive.CreateFile(temp, Edit, Shared, FileMode.CreateNew, 0, 0, editor));
        Assert.Equal(Success, drive.WriteFile(temp, data, out var written, 0, editor));
        Assert.Equal(data.Length, written);
        Assert.Equal(9, session.WriteCalls);
        Assert.Equal(9, session.CommitCalls);
        Assert.Equal(Success, drive.FlushFileBuffers(temp, editor));
        Assert.Equal(FileExists, drive.MoveFile(temp, target, false, editor));
        Assert.Equal(new byte[] { 7 }, session.GetFileBytes("Document.txt"));
        Assert.Equal(Success, drive.MoveFile(temp, target, true, editor));
        Assert.Equal(("save.tmp", "Document.txt"), Assert.Single(session.MoveCalls));
        Assert.Empty(session.DeletedFiles);
        Assert.Equal(data, session.GetFileBytes("Document.txt"));
        Assert.Equal(Success, drive.GetFileInformation(target, out var details, editor));
        Assert.Equal(data.Length, details.Length);
        Assert.Equal(Success, drive.SetEndOfFile(target, 5, editor));
        Assert.Equal(Success, drive.SetAllocationSize(target, 1024, editor));
        Assert.Equal(Success, drive.WriteFile(target, [1, 2], out _, 1, editor));
        var result = new byte[12];
        Assert.Equal(Success, drive.ReadFile(target, result, out var count, 0, editor));
        Assert.Equal(5, count);
        Assert.Equal(new byte[] { data[0], 1, 2, data[3], data[4] }, result[..5]);
        drive.CloseFile(target, editor);
    }

    [Fact]
    public async Task UncertainWrite_NeverAcknowledgesFlushOrRenamesOverOriginal()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [3]);
        session.Unstable = session.ChangeVerifier = true;
        var drive = Writable(manager);
        var editor = new FileInfoStub();
        const string path = @"\save.tmp";
        Assert.Equal(Success, drive.CreateFile(path, Edit, Shared, FileMode.Create, 0, 0, editor));
        Assert.Equal(Error, drive.WriteFile(path, [42], out var written, 0, editor));
        Assert.Equal(0, written);
        Assert.Equal(Error, drive.FlushFileBuffers(path, editor));
        Assert.Equal(Error, drive.MoveFile(path, @"\report.txt", true, editor));
        Assert.Empty(session.MoveCalls);
        Assert.Equal(new byte[] { 3 }, session.GetFileBytes("report.txt"));
        drive.CloseFile(path, editor);
    }

    [Fact]
    public async Task ShareAndServerChecks_PrecedeTruncationAndRespectAliases()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [3]);
        session.AddHardLink("alias", "report.txt");
        var drive = Writable(manager);
        var reader = new FileInfoStub();
        var writer = new FileInfoStub();
        const string path = @"\REPORT.txt";
        Assert.Equal(Success, Open(drive, reader, FileShare.Read, path: @"\alias"));
        Assert.Equal(SharingViolation, drive.CreateFile(path, Edit, Shared, FileMode.Create, 0, 0, writer));
        Assert.Equal(AccessDenied, drive.WriteFile(path, [2], out _, 0, reader));
        drive.CloseFile(@"\alias", reader);
        session.RejectWrites = true;
        Assert.Equal(AccessDenied, drive.CreateFile(path, Edit, Shared, FileMode.Truncate, 0, 0, writer));
        Assert.Equal(new byte[] { 3 }, session.GetFileBytes("report.txt"));
        session.RejectWrites = false;
        Assert.Equal(AlreadyExists, drive.CreateFile(path, Edit, Shared, FileMode.Create, 0, 0, writer));
        Assert.Empty(session.GetFileBytes("alias"));
        Assert.Equal(SharingViolation, Open(drive, reader, FileShare.Read, path: @"\alias"));
        drive.CloseFile(path, writer);
    }

    [Fact]
    public async Task AppendOnly_PagingAndRevocation_DoNotOverwriteOrExtendUnexpectedly()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [1, 2, 3]);
        using var lifetime = new CancellationTokenSource();
        var drive = Writable(manager, lifetime.Token);
        var entry = new FileInfoStub();
        const string path = @"\report.txt";
        Assert.Equal(Success, Open(drive, entry, Shared, Access.AppendData));
        Assert.Equal(Success, drive.WriteFile(path, [4], out _, 0, entry));
        Assert.Equal(AccessDenied, drive.SetEndOfFile(path, 1, entry));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, session.GetFileBytes("report.txt"));
        drive.CloseFile(path, entry);
        Assert.Equal(Success, Open(drive, entry, Shared, Edit));
        entry.PagingIo = true;
        Assert.Equal(Success, drive.WriteFile(path, [7, 8, 9], out var count, 3, entry));
        Assert.Equal(1, count);
        lifetime.Cancel();
        Assert.Equal(NotReady, drive.WriteFile(path, [99], out _, 0, entry));
        Assert.Equal(new byte[] { 1, 2, 3, 7 }, session.GetFileBytes("report.txt"));
        drive.CloseFile(path, entry);
    }

    [Theory]
    [InlineData(Access.AppendData, false)]
    [InlineData(Access.WriteData, true)]
    public async Task AppendWrites_UseEofExceptDuringPaging(Access access, bool writeToEnd)
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [1, 2, 3]);
        var drive = Writable(manager);
        var entry = new FileInfoStub { WriteToEndOfFile = writeToEnd };
        const string path = @"\report.txt";
        Assert.Equal(Success, Open(drive, entry, Shared, access));
        Assert.Equal(Success, drive.WriteFile(path, [4], out var appended, 0, entry));
        Assert.Equal(1, appended);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, session.GetFileBytes("report.txt"));

        entry.PagingIo = true;
        Assert.Equal(Success, drive.WriteFile(path, [7, 8, 9], out var paged, 3, entry));
        Assert.Equal(1, paged);
        Assert.Equal(Success, drive.WriteFile(path, [5], out var beyond, 4, entry));
        Assert.Equal(0, beyond);
        Assert.Equal(new byte[] { 1, 2, 3, 7 }, session.GetFileBytes("report.txt"));
        drive.CloseFile(path, entry);
    }

    [Fact]
    public async Task Deletes_AreDeferredCancellableNonrecursiveAndIdentityChecked()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddDirectory("Docs");
        session.AddSymlink("Docs/hidden", "other");
        session.AddFile("report.txt", [1]);
        var drive = Writable(manager);
        var entry = new FileInfoStub();
        const string path = @"\report.txt";
        Assert.Equal(Success, Open(drive, entry, Shared, Access.Delete, @"\Docs"));
        entry.DeletePending = true;
        Assert.Equal(DirectoryNotEmpty, drive.DeleteDirectory(@"\Docs", entry));
        drive.CloseFile(@"\Docs", entry);
        Assert.Empty(session.DeletedDirectories);
        entry = new FileInfoStub();
        Assert.Equal(Success, Open(drive, entry, Shared, Edit));
        entry.DeletePending = true;
        Assert.Equal(Success, drive.DeleteFile(path, entry));
        Assert.True(session.HasEntry("report.txt"));
        entry.DeletePending = false;
        Assert.Equal(Success, drive.DeleteFile(path, entry));
        drive.CloseFile(path, entry);
        Assert.True(session.HasEntry("report.txt"));
        Assert.Equal(Success, Open(drive, entry, Shared, Edit));
        entry.DeletePending = true;
        Assert.Equal(Success, drive.DeleteFile(path, entry));
        session.AddFile("report.txt", [12]);
        Assert.NotEqual(Success, drive.SetEndOfFile(path, 0, entry));
        Assert.NotEqual(Success, drive.WriteFile(path, [99], out _, 0, entry));
        drive.CloseFile(path, entry);
        Assert.Equal(new byte[] { 12 }, session.GetFileBytes("report.txt"));
        entry = new FileInfoStub();
        Assert.Equal(Success, Open(drive, entry, Shared, Access.Delete));
        entry.DeletePending = true;
        Assert.Equal(Success, drive.DeleteFile(path, entry));
        drive.Cleanup(path, entry);
        drive.CloseFile(path, entry);
        Assert.Equal("report.txt", Assert.Single(session.DeletedFiles));
    }

    [Theory]
    [InlineData(NfsAccessMode.Delete)]
    [InlineData(NfsAccessMode.Lookup)]
    public async Task DeniedDeleteOpen_LeavesExistingAndMissingTargetsUntouched(NfsAccessMode denied)
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddDirectory("Docs");
        session.AddFile("Docs/report.txt", [1]);
        // The child is writable, but the canonical parent grants only partial access.
        session.AccessResponse = (path, desired) => path == "Docs" ? desired & ~denied : desired;
        var drive = Writable(manager);
        var entry = new FileInfoStub();
        const string path = @"\docs\report.txt";
        Assert.Equal(AccessDenied, Open(drive, entry, Shared, Access.Delete, path));
        Assert.Equal(AccessDenied, drive.CreateFile(path, Edit, Shared, FileMode.Truncate, 0, 0, entry));
        Assert.Equal(AccessDenied, drive.CreateFile(@"\docs\new.tmp", Edit, Shared, FileMode.CreateNew,
            FileOptions.DeleteOnClose, 0, entry));
        Assert.Null(entry.Context);
        Assert.Equal(new byte[] { 1 }, session.GetFileBytes("Docs/report.txt"));
        Assert.False(session.HasEntry("Docs/new.tmp"));
        Assert.Equal(Success, Open(drive, entry, Shared, Access.GenericWrite, path));
        drive.CloseFile(path, entry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteDisposition_RechecksParentAccessAndDisarmsOnDenial(bool directory)
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        if (directory) session.AddDirectory("item");
        else session.AddFile("item", [1]);
        var drive = Writable(manager);
        var entry = new FileInfoStub();
        const string path = @"\item";
        NtStatus Request() => directory ? drive.DeleteDirectory(path, entry) : drive.DeleteFile(path, entry);

        Assert.Equal(Success, Open(drive, entry, Shared, Access.Delete, path));
        entry.DeletePending = true;
        Assert.Equal(Success, Request());
        Assert.True(session.HasEntry("item"));
        session.AccessResponse = (parent, desired) =>
        {
            if (parent != ".") return desired;
            if (directory) throw new NfsException("Permission denied", NfsV3Status.Access);
            return desired & ~NfsAccessMode.Delete;
        };
        Assert.Equal(AccessDenied, Request());
        session.AccessResponse = null;
        drive.Cleanup(path, entry);
        drive.CloseFile(path, entry);
        Assert.True(session.HasEntry("item"));
        Assert.Empty(session.DeletedFiles);
        Assert.Empty(session.DeletedDirectories);
    }

    [Fact]
    public async Task CreateAndReplace_RejectFilteredLeafAndUnsafeWindowsPaths()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [1]);
        session.AddFile("Data", [2]);
        session.AddFile("DATA", [3]);
        session.AddSymlink("link", "report.txt");
        var drive = Writable(manager);
        var source = new FileInfoStub();
        Assert.Equal(Success, Open(drive, source, Shared, Edit));
        foreach (var path in new[] { @"\data", @"\LINK", @"\link\x", @"\..", @"\\other", @"\report.txt:stream",
            @"\bad ", @"\COM1.txt", @"\.", @"C:\file", @"\a/b", @"\x\\y", @"\NUL" })
        {
            var info = new FileInfoStub();
            Assert.NotEqual(Success, drive.CreateFile(path, Edit, Shared, FileMode.Create, 0, 0, info));
            Assert.Null(info.Context);
            Assert.NotEqual(Success, drive.MoveFile(@"\report.txt", path, true, source));
        }
        Assert.Empty(session.MoveCalls);
        drive.CloseFile(@"\report.txt", source);
    }

    [Fact]
    public async Task ReplacementRespectsDeleteSharingAndKeepsTheOldFileWhenRenameFails()
    {
        var factory = new Factory();
        await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
        await manager.MountAsync(WritableRequest());
        var session = factory.Last;
        session.AddFile("report.txt", [5]);
        session.AddFile("save.tmp", [9]);
        var drive = Writable(manager);
        var editor = new FileInfoStub();
        var reader = new FileInfoStub();
        const string path = @"\report.txt";
        const string temp = @"\save.tmp";
        Assert.Equal(Success, Open(drive, reader, FileShare.ReadWrite));
        Assert.Equal(Success, Open(drive, editor, Shared, Edit, temp));
        Assert.Equal(SharingViolation, drive.MoveFile(temp, path, true, editor));
        drive.CloseFile(path, reader);
        var attempts = new List<(string Source, string Target)>();
        session.MoveInterceptor = (source, target) =>
        {
            attempts.Add((source, target));
            throw new NfsException("RENAME failed", NfsV3Status.Io);
        };
        Assert.Equal(Error, drive.MoveFile(temp, path, true, editor));
        Assert.Equal(("save.tmp", "report.txt"), Assert.Single(attempts));
        Assert.Empty(session.MoveCalls);
        Assert.Equal(new byte[] { 5 }, session.GetFileBytes("report.txt"));
        Assert.Equal(new byte[] { 9 }, session.GetFileBytes("save.tmp"));
        Assert.Empty(session.DeletedFiles);
        session.MoveInterceptor = null;
        Assert.Equal(Success, drive.MoveFile(temp, @"\SAVE.tmp", false, editor));
        Assert.True(session.HasEntry("SAVE.tmp"));
        Assert.Equal(Success, drive.MoveFile(@"\SAVE.tmp", @"\new.txt", false, editor));
        drive.CloseFile(@"\new.txt", editor);
    }

    [Fact]
    public async Task UncachedWriteAdapter_RefusesReadOnlyAndCachedProvidersEvenWithoutTheHost()
    {
        foreach (var request in new[] { Request(), Request("cached", false) })
        {
            var factory = new Factory();
            await using var manager = new NfsVolumeManager(new StorageRegistry(), factory);
            await manager.MountAsync(request);
            var drive = Writable(manager);
            Assert.Equal(NotReady, drive.CreateFile(@"\new", Edit, Shared, FileMode.CreateNew, 0, 0, new FileInfoStub()));
            Assert.False(factory.Last.HasEntry("new"));
        }
    }
}
