using System.Text.Json;
using Filer.Host.Bridge;
using NfsSharp.Protocol;
using Filer.Host.Storage;
using Filer.Host.Storage.Nfs;

namespace Filer.Host.Tests;

internal sealed class Nfs41IntegrationFactAttribute : FactAttribute
{
    public Nfs41IntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FILER_RUN_NFSV41_INTEGRATION") != "1")
            Skip = "Use the disposable loopback NFS-Ganesha MEM fixture with FILER_RUN_NFSV41_INTEGRATION=1.";
    }
}

[Trait("Category", "Integration")]
public sealed class Nfs41IntegrationTests : IDisposable
{
    private readonly NfsV3IntegrationTests _scenarios = new(useV41: true);
    public void Dispose() => _scenarios.Dispose();

    [Nfs41IntegrationFact]
    public Task PseudoRootMountHealthAndUnmount() =>
        _scenarios.DiscoverExports_Mount_HealthProbe_And_Unmount_AgainstRealNfsV3Server();

    [Nfs41IntegrationFact]
    public Task CrudPermissionsAndPreview() =>
        _scenarios.NfsStorageProvider_Crud_PosixMode_Rename_Copy_And_Preview_EndToEnd();

    [Nfs41IntegrationFact]
    public Task LocalTransferRoundTrip() =>
        _scenarios.TransferManager_LocalToNfs_And_NfsToLocal_CopyAndMove_EndToEnd();

    [Nfs41IntegrationFact]
    public Task CrossExportCopyAndMove() =>
        _scenarios.TransferManager_NfsToNfs_CrossVolumeCopyAndMove_EndToEnd();

    [Nfs41IntegrationFact]
    public Task MountBrowseAndTransferViaBridge() =>
        _scenarios.BridgeDispatcher_NfsMountBrowseAndTransfer_EndToEndRpc();

    private static NfsMountRequest Mount(bool readOnly) => new()
    {
        Config = new NfsMountConfigDto
        {
            Host = "127.0.0.1", Protocol = NfsConfigValidator.Protocol41, ExportPath = "/export",
            ReadOnly = readOnly,
        },
    };

    [Nfs41IntegrationFact]
    public async Task DiscoverNestedDirectoriesViaBridge_ListsOneLevelAndMountsTheChosenPath()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var volume = await manager.MountAsync(Mount(false));
        Assert.True(manager.TryGetProvider(volume.Id, out var provider));
        Assert.NotNull(provider);
        var folder = $"/browse-{Guid.NewGuid():N}";
        await provider.CreateDirectoryAsync(folder);
        try
        {
            await provider.CreateDirectoryAsync(folder + "/团队");
            await provider.CreateFileAsync(folder + "/not-a-directory.txt");
            await provider.CreateFileAsync(folder + "/团队/hello.txt");
            var json = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = "discover", method = "nfs.discoverExports",
                @params = new
                {
                    host = "127.0.0.1", protocol = "NFSv4.1", pseudoPath = "/export" + folder,
                },
            }));
            using var doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.TryGetProperty("result", out var result), json);
            var entry = Assert.Single(result.GetProperty("exports").EnumerateArray());
            var path = entry.GetProperty("path").GetString();
            Assert.Equal("/export" + folder + "/团队", path);
            Assert.Equal(1, manager.ActiveSessionCount);
            var mount = Mount(true);
            var nested = await manager.MountAsync(mount with { Config = mount.Config with { ExportPath = path! } });
            try
            {
                Assert.True(manager.TryGetProvider(nested.Id, out var child));
                Assert.NotNull(child);
                Assert.Equal("hello.txt", Assert.Single((await child.ListDirectoryAsync("/")).Entries).Name);
            }
            finally
            {
                await manager.UnmountAsync(nested.Id);
            }
        }
        finally
        {
            await provider.DeleteAsync(folder, new DeleteOptions { Recursive = true });
        }
    }

    [Nfs41IntegrationFact]
    public async Task ReadOnlyMount_ReconnectReplacesDroppedSessionAndRetainsIdentity()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry, nfsVolumeManager: manager);
        var volume = await manager.MountAsync(Mount(true));
        Assert.Equal("NFSv4.1", volume.FileSystem);
        Assert.True(manager.TryGetProvider(volume.Id, out var provider));
        Assert.NotNull(provider);
        var rejected = await Assert.ThrowsAsync<StorageException>(() =>
            provider.CreateFileAsync($"/not-created-{Guid.NewGuid():N}"));
        Assert.Equal(StorageErrorCode.ReadOnlyVolume, rejected.ErrorCode);
        await provider.Session.DisposeAsync();
        Assert.False(await provider.ProbeHealthAsync());
        // Volume refresh must still offer reconnect, not a second mount of the same ID.
        var offline = await provider.GetVolumeInfoAsync();
        Assert.True(offline.Mounted);
        Assert.Equal(VolumeConnectionState.Disconnected, offline.ConnectionState);
        var reconnected = await manager.ReconnectAsync(volume.Id);
        Assert.Equal(volume.Id, reconnected.Id);
        Assert.Equal(volume.NfsConfig, reconnected.NfsConfig);
        Assert.True(reconnected.Mounted);
        Assert.True(manager.TryGetProvider(volume.Id, out var replacement));
        Assert.NotSame(provider, replacement);
        Assert.NotNull(replacement);
        Assert.True(await replacement.ProbeHealthAsync());
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => replacement.ListDirectoryAsync("/")));

        var rpc = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = "acl", method = "nfs.getAcl", @params = new { volumeId = volume.Id, path = "/" },
        }));
        using var doc = JsonDocument.Parse(rpc);
        Assert.True(doc.RootElement.TryGetProperty("result", out var acl), rpc);
        Assert.False(string.IsNullOrEmpty(acl.GetProperty("owner").GetString()));
    }

    [Nfs41IntegrationFact]
    public async Task CreateFile_OverwritesOnlyOnRequest_AndPreservesExistingIdentity()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        var volume = await manager.MountAsync(Mount(false));
        Assert.True(manager.TryGetProvider(volume.Id, out var provider));
        Assert.NotNull(provider);
        var folder = $"/create-{Guid.NewGuid():N}";
        await provider.CreateDirectoryAsync(folder);
        try
        {
            var address = StorageAddress.CreatePosix(volume.Id, folder + "/file.txt");
            byte[] original = [1, 2, 3, 4];
            await provider.WriteFromStreamAsync(address.Path, new MemoryStream(original));
            await provider.SetPosixModeAsync(address.Path, 0x1a4);
            var before = await provider.Session.OpenFileAsync(address.Path);
            var conflict = await Assert.ThrowsAsync<StorageException>(() => registry.CreateFileAsync(address));
            Assert.Equal(StorageErrorCode.AlreadyExists, conflict.ErrorCode);
            await using (var stream = await provider.OpenReadAsync(address.Path))
            {
                var bytes = new byte[original.Length];
                await stream.ReadExactlyAsync(bytes);
                Assert.Equal(original, bytes);
            }

            // A name appearing after a negative lookup must still fail at GUARDED OPEN.
            var guarded = await Assert.ThrowsAsync<NfsException>(() => provider.Session.CreateFileAsync(address.Path));
            Assert.Equal(NfsV4Status.Exist, guarded.Status);
            var overwrite = new CreateFileOptions { Overwrite = true };
            var truncated = await registry.CreateFileAsync(address, overwrite);
            Assert.Equal(0, truncated.SizeBytes);
            Assert.Equal(0x1a4, truncated.PosixMode);
            var after = await provider.Session.OpenFileAsync(address.Path);
            Assert.Equal(before.Handle, after.Handle);
            Assert.Equal(0, after.Attr!.Size);
            var mode = overwrite with { PosixMode = 0x1a0 };
            Assert.Equal(0x1a0, (await registry.CreateFileAsync(address, mode)).PosixMode);
            var missing = StorageAddress.CreatePosix(volume.Id, folder + "/new.txt");
            var created = await registry.CreateFileAsync(missing, mode);
            Assert.Equal(0, created.SizeBytes);
            Assert.Equal(0x1a0, created.PosixMode);
            var directory = await Assert.ThrowsAsync<StorageException>(() =>
                registry.CreateFileAsync(StorageAddress.CreatePosix(volume.Id, folder), overwrite));
            Assert.Equal(StorageErrorCode.IsADirectory, directory.ErrorCode);
            Assert.Equal(2, (await provider.ListDirectoryAsync(folder)).Entries.Count);
        }
        finally
        {
            await provider.DeleteAsync(folder, new DeleteOptions { Recursive = true });
        }
    }

    [Nfs41IntegrationFact]
    public async Task ShortUploadAndConflictingWrite_DoNotReplacePublishedFile()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        var volume = await manager.MountAsync(Mount(false));
        Assert.True(manager.TryGetProvider(volume.Id, out var provider));
        Assert.NotNull(provider);
        var folder = $"/publish-{Guid.NewGuid():N}";
        await provider.CreateDirectoryAsync(folder);
        var path = folder + "/数据.bin";
        try
        {
            byte[] original = [1, 2, 3, 4];
            await provider.WriteFromStreamAsync(path, new MemoryStream(original), new WriteFileOptions { Overwrite = false });
            var conflict = await Assert.ThrowsAsync<StorageException>(() =>
                provider.WriteFromStreamAsync(path, new MemoryStream([42]), new WriteFileOptions { Overwrite = false }));
            Assert.Equal(StorageErrorCode.AlreadyExists, conflict.ErrorCode);
            await Assert.ThrowsAsync<StorageException>(() => provider.WriteFromStreamAsync(
                path, new MemoryStream([99]), new WriteFileOptions { Overwrite = true, ExpectedLength = 2 }));
            Assert.Single((await provider.ListDirectoryAsync(folder)).Entries);
            var stale = await Assert.ThrowsAsync<StorageException>(() =>
                provider.SetPosixModeAsync(path, 0x1ff, new NfsTimestamp(0, 0)));
            Assert.Equal(StorageErrorCode.InvalidOperation, stale.ErrorCode);
            await using var stream = await provider.OpenReadAsync(path);
            stream.Seek(1, SeekOrigin.Begin);
            var data = new byte[2];
            await stream.ReadExactlyAsync(data);
            Assert.Equal(original[1..3], data);
        }
        finally
        {
            await provider.DeleteAsync(folder, new DeleteOptions { Recursive = true });
        }
    }
}
