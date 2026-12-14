using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Filer.Host.Transfer;

namespace Filer.Host.Tests;

internal sealed class NfsIntegrationFactAttribute : FactAttribute
{
    public NfsIntegrationFactAttribute()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("FILER_RUN_NFSV3_INTEGRATION"),
                "1",
                StringComparison.Ordinal))
        {
            Skip = "Set FILER_RUN_NFSV3_INTEGRATION=1 with NFSv3 server running (docker compose -f compose.integration.yml up -d --wait).";
        }
    }
}

[Trait("Category", "Integration")]
public sealed class NfsV3IntegrationTests : IDisposable
{
    private readonly string _tempLocalRoot;
    private readonly string _serverHost;
    private readonly int _portmapPort;
    private readonly string _primaryExport;
    private readonly string _secondaryExport;
    private readonly int _uid;
    private readonly int _gid;

    private readonly string _protocol;

    public NfsV3IntegrationTests() : this(false) { }

    internal NfsV3IntegrationTests(bool useV41)
    {
        _protocol = useV41 ? NfsConfigValidator.Protocol41 : NfsConfigValidator.DefaultProtocol;
        _tempLocalRoot = Path.Combine(Path.GetTempPath(), $"filer-nfs-itest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempLocalRoot);

        if (useV41)
        {
            // V4 integration is separately opt-in, always restricted to our loopback MEM fixture.
            _serverHost = "127.0.0.1";
            _portmapPort = 1; // no Portmap service
            _primaryExport = "/export";
            _secondaryExport = "/export2";
            return;
        }

        _serverHost = Environment.GetEnvironmentVariable("FILER_NFS_SERVER") ?? "127.0.0.1";
        _portmapPort = int.TryParse(Environment.GetEnvironmentVariable("FILER_NFS_PORTMAP_PORT"), out var pm) ? pm : 111;
        _primaryExport = Environment.GetEnvironmentVariable("FILER_NFS_EXPORT") ?? "/export";
        _secondaryExport = Environment.GetEnvironmentVariable("FILER_NFS_EXPORT_SECONDARY") ?? "/export2";
        _uid = int.TryParse(Environment.GetEnvironmentVariable("FILER_NFS_UID"), out var u) ? u : 0;
        _gid = int.TryParse(Environment.GetEnvironmentVariable("FILER_NFS_GID"), out var g) ? g : 0;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempLocalRoot))
            {
                Directory.Delete(_tempLocalRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors on temp directory.
        }
    }

    private NfsMountConfigDto CreateMountConfig(string exportPath, bool readOnly = false) =>
        new()
        {
            Host = _serverHost,
            Port = 2049,
            PortmapPort = _portmapPort,
            ExportPath = exportPath,
            Protocol = _protocol,
            Uid = _uid,
            Gid = _gid,
            PrivilegedSourcePort = false,
            DirectoryCache = false,
            ReadOnly = readOnly,
            AuthMode = "AUTH_SYS",
        };

    private LocalStorageProvider CreateLocalProvider(string volumeId, string subdirName)
    {
        var root = Path.Combine(_tempLocalRoot, subdirName);
        Directory.CreateDirectory(root);
        return new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = volumeId,
            RootNativePath = root,
            VolumeLabel = subdirName,
            FileSystem = "EXT4",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 10L * 1024 * 1024 * 1024,
            FreeBytes = 5L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = false,
        });
    }

    private static byte[] CreateDeterministicBytes(int length, byte seed = 0x37)
    {
        var buffer = new byte[length];
        for (var i = 0; i < length; i++)
        {
            buffer[i] = (byte)((i * 31 + seed) & 0xFF);
        }

        return buffer;
    }

    private static async Task<TransferTaskDto> WaitForTerminalStateAsync(
        TransferManager manager,
        string taskId,
        TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = manager.GetTask(taskId);
            if (current.Status is TransferTaskStatus.Completed
                or TransferTaskStatus.Failed
                or TransferTaskStatus.Cancelled)
            {
                return current;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Transfer task '{taskId}' did not reach a terminal state in time.");
    }

    private static async Task SafeDeleteRemoteDirAsync(StorageRegistry registry, string volumeId, string remotePath)
    {
        try
        {
            await registry.DeleteAsync(
                StorageAddress.CreatePosix(volumeId, remotePath),
                new DeleteOptions { Recursive = true, UseRecycleBin = false });
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    [NfsIntegrationFact]
    public async Task DiscoverExports_Mount_HealthProbe_And_Unmount_AgainstRealNfsV3Server()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);

        var discovered = await manager.DiscoverExportsAsync(new NfsDiscoverExportsRequest
        {
            Host = _serverHost,
            Port = 2049,
            PortmapPort = _portmapPort,
            Protocol = _protocol,
            Uid = _uid,
            Gid = _gid,
        });

        Assert.Equal(_serverHost, discovered.Host);
        Assert.Contains(discovered.Exports, e => e.Path == _primaryExport);
        Assert.Contains(discovered.Exports, e => e.Path == _secondaryExport);

        var volumeId = $"vol-nfs-it-{Guid.NewGuid():N}"[..20];
        var mounted = await manager.MountAsync(new NfsMountRequest
        {
            VolumeId = volumeId,
            DisplayName = "Integration Primary Export",
            Config = CreateMountConfig(_primaryExport),
        });

        try
        {
            Assert.Equal(volumeId, mounted.Id);
            Assert.Equal(StorageCategory.Nfs, mounted.Category);
            Assert.True(mounted.Mounted);
            Assert.True(mounted.Capabilities.SupportsPosixMode);
            Assert.True(mounted.Capabilities.SupportsSymlinks);
            Assert.Equal(VolumeConnectionState.Connected, mounted.ConnectionState);

            Assert.True(manager.TryGetProvider(volumeId, out var provider));
            Assert.NotNull(provider);

            var stat = await provider!.GetVolumeStatAsync();
            Assert.Equal(volumeId, stat.VolumeId);

            var healthy = await provider.ProbeHealthAsync();
            Assert.True(healthy);
            Assert.Equal(VolumeConnectionState.Connected, provider.ConnectionState);

            var rootListing = await registry.ListDirectoryAsync(StorageAddress.CreatePosix(volumeId, StoragePath.Root));
            Assert.Equal(StoragePath.Root, rootListing.Address.Path);
        }
        finally
        {
            var unmounted = await manager.UnmountAsync(volumeId);
            Assert.True(unmounted);
            Assert.False(registry.TryGetProvider(volumeId, out _));
        }
    }

    [NfsIntegrationFact]
    public async Task NfsStorageProvider_Crud_PosixMode_Rename_Copy_And_Preview_EndToEnd()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        var streamRegistry = new StreamContentRegistry();
        var previewService = new FilePreviewService(registry, streamRegistry);

        var volumeId = $"vol-nfs-crud-{Guid.NewGuid():N}"[..22];
        await manager.MountAsync(new NfsMountRequest
        {
            VolumeId = volumeId,
            DisplayName = "CRUD Export",
            Config = CreateMountConfig(_primaryExport),
        });

        var testRoot = $"/itest-crud-{Guid.NewGuid():N}";
        try
        {
            Assert.True(manager.TryGetProvider(volumeId, out var provider));
            Assert.NotNull(provider);

            // Create nested directory
            var nestedDir = await registry.CreateDirectoryAsync(
                StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/nested"),
                new CreateDirectoryOptions { CreateParents = true });
            Assert.Equal(FileKind.Folder, nestedDir.Kind);
            Assert.Equal($"{testRoot}/docs/nested", nestedDir.Path);

            // Stream write & read binary file via IStreamSinkStorageProvider + OpenReadAsync
            var binPath = $"{testRoot}/docs/payload.bin";
            var payload = CreateDeterministicBytes(96 * 1024);
            using (var sourceStream = new MemoryStream(payload))
            {
                await provider!.WriteFromStreamAsync(
                    binPath,
                    sourceStream,
                    new WriteFileOptions { Overwrite = true, ExpectedLength = payload.Length });
            }

            await using (var readStream = await registry.OpenReadAsync(StorageAddress.CreatePosix(volumeId, binPath)))
            using (var ms = new MemoryStream())
            {
                await readStream.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            // Text file + QuickLook preview
            var textPath = $"{testRoot}/docs/readme.md";
            var textContent = "# Filer NFSv3 Integration\nHello from real NFS-Ganesha!";
            var textBytes = Encoding.UTF8.GetBytes(textContent);
            using (var textStream = new MemoryStream(textBytes))
            {
                await provider.WriteFromStreamAsync(
                    textPath,
                    textStream,
                    new WriteFileOptions { Overwrite = true, ExpectedLength = textBytes.Length });
            }

            var preview = await previewService.GetPreviewAsync(StorageAddress.CreatePosix(volumeId, textPath));
            Assert.Equal(FilePreviewKind.Text, preview.Kind);
            Assert.Contains("Hello from real NFS-Ganesha!", preview.TextContent);

            // POSIX chmod via NfsStorageProvider
            var chmodNode = await provider.SetPosixModeAsync(textPath, 0x1A0); // 0640
            Assert.Equal(0x1A0u, chmodNode.PosixMode & 0x1FFu);

            // Same-volume MoveAsync (rename) + conflict handling (Fail, Skip, KeepBoth)
            await registry.CreateFileAsync(StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/conflict.md"));
            var failMoveEx = await Assert.ThrowsAsync<StorageException>(() =>
                registry.MoveAsync(
                    StorageAddress.CreatePosix(volumeId, textPath),
                    StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/conflict.md"),
                    ConflictResolution.Fail));
            Assert.Equal(StorageErrorCode.AlreadyExists, failMoveEx.ErrorCode);

            var skipped = await registry.MoveAsync(
                StorageAddress.CreatePosix(volumeId, textPath),
                StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/conflict.md"),
                ConflictResolution.Skip);
            Assert.Equal($"{testRoot}/docs/conflict.md", skipped.Path);

            var keptBoth = await registry.MoveAsync(
                StorageAddress.CreatePosix(volumeId, textPath),
                StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/conflict.md"),
                ConflictResolution.KeepBoth);
            Assert.Equal("conflict (2).md", keptBoth.Name);

            var moved = await registry.MoveAsync(
                StorageAddress.CreatePosix(volumeId, keptBoth.Path),
                StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs/nested/moved.md"),
                ConflictResolution.Fail);
            Assert.Equal($"{testRoot}/docs/nested/moved.md", moved.Path);

            // Directory listing reflects entries
            var listing = await registry.ListDirectoryAsync(StorageAddress.CreatePosix(volumeId, $"{testRoot}/docs"));
            Assert.Contains(listing.Entries, e => e.Name == "payload.bin");
            Assert.Contains(listing.Entries, e => e.Name == "conflict.md");
            Assert.Contains(listing.Entries, e => e.Name == "nested" && e.Kind == FileKind.Folder);

            // Recursive delete
            await registry.DeleteAsync(
                StorageAddress.CreatePosix(volumeId, testRoot),
                new DeleteOptions { Recursive = true });

            var afterDeleteEx = await Assert.ThrowsAsync<StorageException>(() =>
                registry.GetNodeAsync(StorageAddress.CreatePosix(volumeId, testRoot)));
            Assert.Equal(StorageErrorCode.PathNotFound, afterDeleteEx.ErrorCode);
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, volumeId, testRoot);
            await manager.UnmountAsync(volumeId);
        }
    }

    [NfsIntegrationFact]
    public async Task WritableDrive_SavesTruncatesAndReplacesOverNfsV3()
    {
        var registry = new StorageRegistry();
        await using var manager = new NfsVolumeManager(registry);
        var volume = await manager.MountAsync(new NfsMountRequest
        {
            DisplayName = "Writable drive fixture",
            Config = CreateMountConfig(_primaryExport),
        });
        var fixture = $"/itest-drive-write-{Guid.NewGuid():N}";
        await registry.CreateDirectoryAsync(StorageAddress.CreatePosix(volume.Id, fixture));
        try
        {
            var provider = Assert.Single(manager.GetMountedProviders());
            var drive = new WritableNfsDrive(provider, CancellationToken.None, () => { });
            var original = $"{fixture}/Document.bin";
            // Ganesha 4.3 MEM retains a global descriptor after stateless NFSv3 CREATE.
            // Releasing an extra link closes that descriptor without removing the real
            // destination. RENAME must still replace an existing, nonempty file in one RPC.
            using var seed = new MemoryStream(new byte[] { 1, 2, 3 });
            await provider.WriteFromStreamAsync(original, seed, new WriteFileOptions { ExpectedLength = seed.Length });
            var client = Assert.IsType<NfsSharpClientSession>(provider.Session).InnerClient;
            var alias = $"{fixture}/seed-link";
            await client.CreateHardLinkAsync(original.TrimStart('/'), alias.TrimStart('/'));
            await provider.DeleteAsync(alias);
            var before = await provider.GetNodeAsync(original);
            Assert.Equal(3, before.SizeBytes);
            Assert.NotNull(before.Inode);
            var temp = fixture.Replace('/', '\\') + @"\save.tmp";
            var target = fixture.Replace('/', '\\') + @"\document.bin";
            var edit = new NfsDriveTests.FileInfoStub();
            const DokanNet.NtStatus ok = DokanNet.DokanResult.Success;
            Assert.Equal(ok, drive.CreateFile(temp, DokanNet.FileAccess.GenericWrite | DokanNet.FileAccess.Delete,
                FileShare.None, FileMode.CreateNew, 0, 0, edit));
            var payload = CreateDeterministicBytes(96 * 1024);
            try
            {
                Assert.Equal(ok, drive.WriteFile(temp, payload, out var count, 0, edit));
                Assert.Equal(payload.Length, count);
                Assert.Equal(ok, drive.SetEndOfFile(temp, payload.Length - 21, edit));
                Assert.Equal(ok, drive.FlushFileBuffers(temp, edit));
                Assert.Equal(before.Inode, (await provider.GetNodeAsync(original)).Inode);
                Assert.Equal(ok, drive.MoveFile(temp, target, true, edit));
            }
            finally { drive.CloseFile(target, edit); }

            var after = await provider.GetNodeAsync(original);
            Assert.NotNull(after.Inode);
            Assert.NotEqual(before.Inode, after.Inode);
            await using (var stream = await provider.OpenReadAsync(original))
            using (var actual = new MemoryStream())
            {
                await stream.CopyToAsync(actual);
                Assert.Equal(payload[..^21], actual.ToArray());
            }
            var delete = new NfsDriveTests.FileInfoStub();
            Assert.Equal(ok, drive.CreateFile(target, DokanNet.FileAccess.Delete, FileShare.None, FileMode.Open, 0, 0, delete));
            delete.DeletePending = true;
            Assert.Equal(ok, drive.DeleteFile(target, delete));
            drive.Cleanup(target, delete);
            drive.CloseFile(target, delete);
            Assert.Empty((await provider.ListDirectoryAsync(fixture)).Entries);
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, volume.Id, fixture);
        }
    }

    [NfsIntegrationFact]
    public async Task ReadOnlyDrive_EnumeratesAndReadsDisposablePayload_OverNfsV3()
    {
        var registry = new StorageRegistry();
        await using var writer = new NfsVolumeManager(registry);
        var volume = await writer.MountAsync(new NfsMountRequest
        {
            DisplayName = "Drive fixture",
            Config = CreateMountConfig(_primaryExport),
        });
        var fixture = $"/itest-drive-{Guid.NewGuid():N}";
        await registry.CreateDirectoryAsync(StorageAddress.CreatePosix(volume.Id, fixture));
        try
        {
            var bytes = CreateDeterministicBytes(96 * 1024);
            using var payload = new MemoryStream(bytes);
            await Assert.Single(writer.GetMountedProviders()).WriteFromStreamAsync(
                $"{fixture}/Probe.bin", payload, new WriteFileOptions { ExpectedLength = bytes.Length });

            // Different session with an enforced read-only provider. No Windows driver in CI.
            await using var reader = new NfsVolumeManager(new StorageRegistry());
            await reader.MountAsync(new NfsMountRequest
            {
                DisplayName = "Read-only drive",
                Config = CreateMountConfig(_primaryExport, readOnly: true),
            });
            var drive = new ReadOnlyNfsDrive(Assert.Single(reader.GetMountedProviders()), CancellationToken.None, () => { });
            var path = fixture.Replace('/', '\\');
            var info = new NfsDriveTests.FileInfoStub();
            Assert.Equal(DokanNet.DokanResult.Success, drive.FindFiles(path, out var entries, info));
            Assert.Equal("Probe.bin", Assert.Single(entries).FileName);

            path += @"\probe.bin";
            Assert.Equal(DokanNet.DokanResult.Success, drive.CreateFile(
                path, DokanNet.FileAccess.GenericRead, FileShare.Read, FileMode.Open, 0, 0, info));
            try
            {
                var buffer = new byte[bytes.Length];
                Assert.Equal(DokanNet.DokanResult.Success, drive.ReadFile(path, buffer, out var length, 0, info));
                Assert.Equal(bytes.Length, length);
                Assert.Equal(bytes, buffer);
                Assert.Equal(DokanNet.DokanResult.AccessDenied, drive.DeleteFile(path, info));

                var exclusive = new NfsDriveTests.FileInfoStub();
                Assert.Equal(DokanNet.DokanResult.SharingViolation, drive.CreateFile(
                    path, DokanNet.FileAccess.ReadData, FileShare.None, FileMode.Open, 0, 0, exclusive));
                Assert.Null(exclusive.Context);
                drive.Cleanup(path, info);
                Assert.Equal(DokanNet.DokanResult.Success, drive.CreateFile(
                    path, DokanNet.FileAccess.ReadData, FileShare.None, FileMode.Open, 0, 0, exclusive));
                try
                {
                    Assert.Equal(DokanNet.DokanResult.Success, drive.ReadFile(
                        path, buffer, out var remaining, bytes.Length - 3, exclusive));
                    Assert.Equal(3, remaining);
                    Assert.Equal(bytes[^3..], buffer[..3]);
                }
                finally
                {
                    drive.CloseFile(path, exclusive);
                }
            }
            finally
            {
                drive.CloseFile(path, info);
            }
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, volume.Id, fixture);
        }
    }

    [NfsIntegrationFact]
    public async Task TransferManager_LocalToNfs_And_NfsToLocal_CopyAndMove_EndToEnd()
    {
        var registry = new StorageRegistry();
        var localProvider = CreateLocalProvider("vol-local-it", "local-src");
        var localDestProvider = CreateLocalProvider("vol-local-dest", "local-dst");
        registry.Register(localProvider);
        registry.Register(localDestProvider);

        await using var nfsManager = new NfsVolumeManager(registry);
        using var transferManager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(10));

        var nfsVolumeId = $"vol-nfs-tx-{Guid.NewGuid():N}"[..20];
        await nfsManager.MountAsync(new NfsMountRequest
        {
            VolumeId = nfsVolumeId,
            DisplayName = "Transfer Primary",
            Config = CreateMountConfig(_primaryExport),
        });

        var remoteBase = $"/itest-tx-{Guid.NewGuid():N}";
        try
        {
            // Seed local directory tree
            var localSrcDir = Path.Combine(_tempLocalRoot, "local-src", "bundle");
            Directory.CreateDirectory(Path.Combine(localSrcDir, "sub"));
            var fileA = CreateDeterministicBytes(128 * 1024, seed: 0x11);
            var fileB = Encoding.UTF8.GetBytes("NFSv3 cross-volume transfer verification text.");
            await File.WriteAllBytesAsync(Path.Combine(localSrcDir, "blob.bin"), fileA);
            await File.WriteAllBytesAsync(Path.Combine(localSrcDir, "sub", "note.txt"), fileB);

            await registry.CreateDirectoryAsync(StorageAddress.CreatePosix(nfsVolumeId, remoteBase));

            // 1. Local -> NFS Copy (directory tree)
            var uploadTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Create("vol-local-it", "/bundle"),
                Destination = StorageAddress.CreatePosix(nfsVolumeId, $"{remoteBase}/bundle"),
                Operation = TransferOperationKind.Copy,
                ConflictResolution = ConflictResolution.Fail,
            });
            var uploadDone = await WaitForTerminalStateAsync(transferManager, uploadTask.Id);
            Assert.Equal(TransferTaskStatus.Completed, uploadDone.Status);
            Assert.Equal(fileA.Length + fileB.Length, uploadDone.TransferredBytes);
            Assert.Equal(2, uploadDone.CompletedItems);

            // 2. Local -> NFS Conflict (Fail throws AlreadyExists on enqueue, KeepBoth creates "(2)")
            var conflictEx = await Assert.ThrowsAsync<StorageException>(() =>
                transferManager.EnqueueAsync(new TransferEnqueueRequest
                {
                    Source = StorageAddress.Create("vol-local-it", "/bundle/blob.bin"),
                    Destination = StorageAddress.CreatePosix(nfsVolumeId, $"{remoteBase}/bundle/blob.bin"),
                    Operation = TransferOperationKind.Copy,
                    ConflictResolution = ConflictResolution.Fail,
                }));
            Assert.Equal(StorageErrorCode.AlreadyExists, conflictEx.ErrorCode);

            var keepBothTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.Create("vol-local-it", "/bundle/blob.bin"),
                Destination = StorageAddress.CreatePosix(nfsVolumeId, $"{remoteBase}/bundle/blob.bin"),
                Operation = TransferOperationKind.Copy,
                ConflictResolution = ConflictResolution.KeepBoth,
            });
            var keepBothDone = await WaitForTerminalStateAsync(transferManager, keepBothTask.Id);
            Assert.Equal(TransferTaskStatus.Completed, keepBothDone.Status);
            Assert.Equal($"{remoteBase}/bundle/blob (2).bin", keepBothDone.Target!.Path);

            // 3. NFS -> Local Move (directory tree)
            var downloadMoveTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.CreatePosix(nfsVolumeId, $"{remoteBase}/bundle"),
                Destination = StorageAddress.Create("vol-local-dest", "/downloaded-bundle"),
                Operation = TransferOperationKind.Move,
                ConflictResolution = ConflictResolution.Fail,
            });
            var downloadMoveDone = await WaitForTerminalStateAsync(transferManager, downloadMoveTask.Id);
            Assert.Equal(TransferTaskStatus.Completed, downloadMoveDone.Status);

            var downloadedRoot = Path.Combine(_tempLocalRoot, "local-dst", "downloaded-bundle");
            Assert.Equal(fileA, await File.ReadAllBytesAsync(Path.Combine(downloadedRoot, "blob.bin")));
            Assert.Equal(fileA, await File.ReadAllBytesAsync(Path.Combine(downloadedRoot, "blob (2).bin")));
            Assert.Equal(fileB, await File.ReadAllBytesAsync(Path.Combine(downloadedRoot, "sub", "note.txt")));

            // Source directory on NFS must be deleted after Move
            var missingAfterMove = await Assert.ThrowsAsync<StorageException>(() =>
                registry.GetNodeAsync(StorageAddress.CreatePosix(nfsVolumeId, $"{remoteBase}/bundle")));
            Assert.Equal(StorageErrorCode.PathNotFound, missingAfterMove.ErrorCode);
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, nfsVolumeId, remoteBase);
            await nfsManager.UnmountAsync(nfsVolumeId);
        }
    }

    [NfsIntegrationFact]
    public async Task TransferManager_NfsToNfs_CrossVolumeCopyAndMove_EndToEnd()
    {
        var registry = new StorageRegistry();
        await using var nfsManager = new NfsVolumeManager(registry);
        using var transferManager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(10));

        var srcVolId = $"vol-nfs-src-{Guid.NewGuid():N}"[..20];
        var dstVolId = $"vol-nfs-dst-{Guid.NewGuid():N}"[..20];

        await nfsManager.MountAsync(new NfsMountRequest
        {
            VolumeId = srcVolId,
            DisplayName = "Export 1",
            Config = CreateMountConfig(_primaryExport),
        });
        await nfsManager.MountAsync(new NfsMountRequest
        {
            VolumeId = dstVolId,
            DisplayName = "Export 2",
            Config = CreateMountConfig(_secondaryExport),
        });

        var srcDir = $"/itest-n2n-src-{Guid.NewGuid():N}";
        var dstDir = $"/itest-n2n-dst-{Guid.NewGuid():N}";
        try
        {
            Assert.True(nfsManager.TryGetProvider(srcVolId, out var srcProvider));
            Assert.NotNull(srcProvider);

            await registry.CreateDirectoryAsync(StorageAddress.CreatePosix(srcVolId, srcDir));
            await registry.CreateDirectoryAsync(StorageAddress.CreatePosix(dstVolId, dstDir));

            var payload = CreateDeterministicBytes(160 * 1024, seed: 0x5A);
            using (var ms = new MemoryStream(payload))
            {
                await srcProvider!.WriteFromStreamAsync(
                    $"{srcDir}/dataset.bin",
                    ms,
                    new WriteFileOptions { Overwrite = true, ExpectedLength = payload.Length });
            }

            // Cross-volume NFS -> NFS Copy
            var copyTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.CreatePosix(srcVolId, $"{srcDir}/dataset.bin"),
                Destination = StorageAddress.CreatePosix(dstVolId, $"{dstDir}/dataset-copy.bin"),
                Operation = TransferOperationKind.Copy,
                ConflictResolution = ConflictResolution.Fail,
            });
            var copyDone = await WaitForTerminalStateAsync(transferManager, copyTask.Id);
            Assert.Equal(TransferTaskStatus.Completed, copyDone.Status);

            await using (var rs = await registry.OpenReadAsync(StorageAddress.CreatePosix(dstVolId, $"{dstDir}/dataset-copy.bin")))
            using (var ms = new MemoryStream())
            {
                await rs.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            // Cross-volume NFS -> NFS Move
            var moveTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
            {
                Source = StorageAddress.CreatePosix(srcVolId, $"{srcDir}/dataset.bin"),
                Destination = StorageAddress.CreatePosix(dstVolId, $"{dstDir}/dataset-moved.bin"),
                Operation = TransferOperationKind.Move,
                ConflictResolution = ConflictResolution.Fail,
            });
            var moveDone = await WaitForTerminalStateAsync(transferManager, moveTask.Id);
            Assert.Equal(TransferTaskStatus.Completed, moveDone.Status);

            await using (var rs = await registry.OpenReadAsync(StorageAddress.CreatePosix(dstVolId, $"{dstDir}/dataset-moved.bin")))
            using (var ms = new MemoryStream())
            {
                await rs.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            var srcGone = await Assert.ThrowsAsync<StorageException>(() =>
                registry.GetNodeAsync(StorageAddress.CreatePosix(srcVolId, $"{srcDir}/dataset.bin")));
            Assert.Equal(StorageErrorCode.PathNotFound, srcGone.ErrorCode);
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, srcVolId, srcDir);
            await SafeDeleteRemoteDirAsync(registry, dstVolId, dstDir);
            await nfsManager.UnmountAsync(srcVolId);
            await nfsManager.UnmountAsync(dstVolId);
        }
    }

    [NfsIntegrationFact]
    public async Task BridgeDispatcher_NfsMountBrowseAndTransfer_EndToEndRpc()
    {
        var registry = new StorageRegistry();
        var localProvider = CreateLocalProvider("vol-local-rpc", "rpc-local");
        registry.Register(localProvider);

        await using var nfsManager = new NfsVolumeManager(registry);
        using var transferManager = new TransferManager(registry, progressInterval: TimeSpan.FromMilliseconds(10));
        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            nfsVolumeManager: nfsManager,
            transferManager: transferManager);

        var volumeId = $"vol-nfs-rpc-{Guid.NewGuid():N}"[..20];
        var remoteDir = $"/itest-rpc-{Guid.NewGuid():N}";

        // 1. Discover exports via JSON-RPC
        var discoverJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = "1",
            method = "nfs.discoverExports",
            @params = new { host = _serverHost, protocol = _protocol, port = 2049, portmapPort = _portmapPort, uid = _uid, gid = _gid },
        }));
        using (var doc = JsonDocument.Parse(discoverJson))
        {
            var exports = doc.RootElement.GetProperty("result").GetProperty("exports");
            Assert.True(exports.GetArrayLength() >= 2);
        }

        // 2. Mount via JSON-RPC
        var mountJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = "2",
            method = "nfs.mount",
            @params = new
            {
                volumeId,
                displayName = "RPC Export",
                config = new
                {
                    host = _serverHost,
                    port = 2049,
                    portmapPort = _portmapPort,
                    exportPath = _primaryExport,
                    protocol = _protocol,
                    uid = _uid,
                    gid = _gid,
                    privilegedSourcePort = false,
                    directoryCache = false,
                    readOnly = false,
                    authMode = "AUTH_SYS",
                },
            },
        }));
        using (var doc = JsonDocument.Parse(mountJson))
        {
            Assert.Equal(volumeId, doc.RootElement.GetProperty("result").GetProperty("id").GetString());
        }

        try
        {
            // 3. Create directory via JSON-RPC
            var mkdirJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "3",
                method = "storage.createDirectory",
                @params = new { volumeId, path = remoteDir },
            }));
            using (var doc = JsonDocument.Parse(mkdirJson))
            {
                Assert.Equal(remoteDir, doc.RootElement.GetProperty("result").GetProperty("path").GetString());
            }

            // 4. Enqueue Local -> NFS transfer via JSON-RPC
            await File.WriteAllTextAsync(Path.Combine(_tempLocalRoot, "rpc-local", "hello.txt"), "rpc-transfer-ok");
            var enqueueJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "4",
                method = "transfer.enqueue",
                @params = new
                {
                    source = new { volumeId = "vol-local-rpc", path = "/hello.txt" },
                    destination = new { volumeId, path = $"{remoteDir}/hello.txt" },
                    operation = "copy",
                    conflictResolution = "fail",
                },
            }));

            string taskId;
            using (var doc = JsonDocument.Parse(enqueueJson))
            {
                taskId = doc.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            }

            var done = await WaitForTerminalStateAsync(transferManager, taskId);
            Assert.Equal(TransferTaskStatus.Completed, done.Status);

            // 5. List remote directory via JSON-RPC
            var listJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "5",
                method = "storage.listDirectory",
                @params = new { volumeId, path = remoteDir },
            }));
            using (var doc = JsonDocument.Parse(listJson))
            {
                var entries = doc.RootElement.GetProperty("result").GetProperty("entries");
                Assert.Equal(1, entries.GetArrayLength());
                Assert.Equal("hello.txt", entries[0].GetProperty("name").GetString());
            }
        }
        finally
        {
            await SafeDeleteRemoteDirAsync(registry, volumeId, remoteDir);
            var unmountJson = await dispatcher.DispatchJsonAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "6",
                method = "nfs.unmount",
                @params = new { volumeId },
            }));
            using var doc = JsonDocument.Parse(unmountJson);
            Assert.True(doc.RootElement.GetProperty("result").GetProperty("unmounted").GetBoolean());
        }
    }
}
