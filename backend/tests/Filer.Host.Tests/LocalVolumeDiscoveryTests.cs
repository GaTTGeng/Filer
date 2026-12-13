using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;

namespace Filer.Host.Tests;

public sealed class LocalVolumeDiscoveryTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Fact]
    public void LocalVolumeId_NormalizesWindowsAndUnixDriveRoots()
    {
        Assert.Equal("vol-local-c", LocalVolumeId.FromDriveRoot(@"C:\"));
        Assert.Equal("vol-local-d", LocalVolumeId.FromDriveRoot(@"d:\"));
        Assert.Equal("vol-local-root", LocalVolumeId.FromDriveRoot("/"));
        Assert.Equal("C:", LocalVolumeId.ExtractDriveLetter(@"c:\"));
        Assert.Equal("Z:", LocalVolumeId.ExtractDriveLetter("Z:"));
        Assert.Null(LocalVolumeId.ExtractDriveLetter("/mnt/data"));
    }

    [Fact]
    public void LocalStorageProvider_FormatsDisplayNamesAndSubtitlesAcrossDriveTypes()
    {
        var fixedLabeled = LocalStorageProvider.ToVolumeDto(new LocalDriveSnapshot
        {
            RootNativePath = @"C:\",
            DriveLetter = "C:",
            VolumeLabel = "Windows",
            DriveType = LocalDriveType.Fixed,
            FileSystem = "NTFS",
            TotalBytes = 512 * GiB,
            FreeBytes = 200 * GiB,
            IsReady = true,
        });

        Assert.Equal("vol-local-c", fixedLabeled.Id);
        Assert.Equal("Windows (C:)", fixedLabeled.Name);
        Assert.Equal("本地磁盘 · NTFS", fixedLabeled.Subtitle);
        Assert.Equal("vol-local-c:/", fixedLabeled.RootFolderId);
        Assert.Equal(312 * GiB, fixedLabeled.UsedBytes);
        Assert.Equal(512 * GiB, fixedLabeled.TotalBytes);
        Assert.Equal("NTFS", fixedLabeled.FileSystem);
        Assert.Equal(LocalDriveType.Fixed, fixedLabeled.DriveType);

        var removableUnlabeled = LocalStorageProvider.ToVolumeDto(new LocalDriveSnapshot
        {
            RootNativePath = @"E:\",
            DriveLetter = "E:",
            VolumeLabel = "",
            DriveType = LocalDriveType.Removable,
            FileSystem = "exFAT",
            TotalBytes = 64 * GiB,
            FreeBytes = 40 * GiB,
            IsReady = true,
        });

        Assert.Equal("可移动磁盘 (E:)", removableUnlabeled.Name);
        Assert.Equal("可移动磁盘 · exFAT", removableUnlabeled.Subtitle);
        Assert.Equal(LocalDriveType.Removable, removableUnlabeled.DriveType);

        var networkMapped = LocalStorageProvider.ToVolumeDto(new LocalDriveSnapshot
        {
            RootNativePath = @"Z:\",
            DriveLetter = "Z:",
            VolumeLabel = "NAS Share",
            DriveType = LocalDriveType.Network,
            FileSystem = "FAT32",
            TotalBytes = 1024 * GiB,
            FreeBytes = 500 * GiB,
            IsReady = true,
        });

        Assert.Equal("NAS Share (Z:)", networkMapped.Name);
        Assert.Equal("网络驱动器 · FAT32", networkMapped.Subtitle);
        Assert.Equal(LocalDriveType.Network, networkMapped.DriveType);
    }

    [Fact]
    public void MappedDrive_UsesExplorerLabelOrShareNameAndPreservesDriveIdentity()
    {
        var snapshot = new LocalDriveSnapshot
        {
            RootNativePath = @"S:\",
            DriveLetter = "S:",
            DriveType = LocalDriveType.Network,
            RemotePath = @"\\server\datasets",
            VolumeLabel = "归档",
            IsReady = true,
        };

        var custom = LocalStorageProvider.ToVolumeDto(snapshot);
        Assert.Equal("归档 (S:)", custom.Name);
        Assert.Equal(@"\\server\datasets", custom.Subtitle);
        Assert.Equal("vol-local-s:/", custom.RootFolderId);
        Assert.Equal("/", custom.RootPath);
        Assert.False(custom.Capabilities.SupportsRecycleBin);

        var share = LocalStorageProvider.ToVolumeDto(snapshot with { VolumeLabel = "" });
        Assert.Equal("datasets (S:)", share.Name);
        Assert.Equal(custom.Subtitle, share.Subtitle);
    }

    [Fact]
    public void MappedDrive_RetriesLongUnicodeTargetsAndFallsBackOnLookupFailure()
    {
        var unc = @"\\server\共享\" + new string('x', 260);
        var calls = 0;
        var path = WindowsMappedDrive.GetRemotePath("Z:", (string drive, StringBuilder buffer, ref int length) =>
        {
            Assert.Equal("Z:", drive);
            calls++;
            if (length <= unc.Length)
            {
                length = unc.Length + 1;
                return 234; // ERROR_MORE_DATA
            }

            buffer.Append(unc);
            return 0;
        });
        Assert.Equal(unc, path);
        Assert.Equal(2, calls);

        var failed = WindowsMappedDrive.GetRemotePath("Z:",
            (string drive, StringBuilder buffer, ref int length) => 2250); // ERROR_NOT_CONNECTED
        var fallback = LocalStorageProvider.ToVolumeDto(new LocalDriveSnapshot
        {
            DriveType = LocalDriveType.Network,
            DriveLetter = "Z:",
            RootNativePath = @"Z:\",
            FileSystem = "NTFS",
            RemotePath = failed,
        });
        Assert.Equal("网络驱动器 (Z:)", fallback.Name);
        Assert.Equal("网络驱动器 · NTFS", fallback.Subtitle);
        Assert.False(fallback.Capabilities.SupportsRecycleBin);
    }

    [Fact]
    public async Task LocalVolumeManager_RefreshesRemappedDriveEvenWhenOnlyUncChanges()
    {
        var mapping = new LocalDriveSnapshot
        {
            DriveLetter = "S:",
            RootNativePath = @"S:\",
            DriveType = LocalDriveType.Network,
            RemotePath = @"\\first\datasets",
            IsReady = true,
        };
        var registry = new StorageRegistry();
        using var manager = new LocalVolumeManager(registry, new FakeDriveEnumerator(() => [mapping]));
        manager.RefreshVolumes();
        mapping = mapping with { RemotePath = @"\\second\datasets" };
        Assert.Equal(["vol-local-s"], manager.RefreshVolumes().UpdatedVolumeIds);
        Assert.Equal(mapping.RemotePath, (await registry.GetVolumeInfoAsync("vol-local-s")).Subtitle);
    }

    [Fact]
    public async Task LocalVolumeManager_TracksHotPlugArrivalRemovalAndCapacityUpdates()
    {
        var drives = new List<LocalDriveSnapshot>
        {
            new()
            {
                RootNativePath = @"C:\",
                DriveLetter = "C:",
                VolumeLabel = "System",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 500 * GiB,
                FreeBytes = 200 * GiB,
                IsReady = true,
            },
            new()
            {
                RootNativePath = @"F:\",
                DriveLetter = "F:",
                DriveType = LocalDriveType.Removable,
                IsReady = false, // Unready card reader should be ignored
            },
        };

        var enumerator = new FakeDriveEnumerator(() => drives);
        var registry = new StorageRegistry();
        var events = new List<StorageVolumesChangedEventArgs>();
        registry.VolumesChanged += (_, e) => events.Add(e);

        using var manager = new LocalVolumeManager(registry, enumerator);

        var initial = manager.RefreshVolumes();
        Assert.Equal(["vol-local-c"], initial.AddedVolumeIds);
        Assert.Empty(initial.RemovedVolumeIds);
        Assert.Equal(1, registry.Count);

        // No-op refresh should not emit spurious events.
        events.Clear();
        var noChange = manager.RefreshVolumes();
        Assert.False(noChange.HasChanges);
        Assert.Empty(events);

        // Plug in USB removable drive E:\
        drives.Add(new LocalDriveSnapshot
        {
            RootNativePath = @"E:\",
            DriveLetter = "E:",
            VolumeLabel = "USB Backup",
            DriveType = LocalDriveType.Removable,
            FileSystem = "exFAT",
            TotalBytes = 128 * GiB,
            FreeBytes = 100 * GiB,
            IsReady = true,
        });

        var plugged = manager.RefreshVolumes();
        Assert.Equal(["vol-local-e"], plugged.AddedVolumeIds);
        Assert.Single(events, e => e.VolumeId == "vol-local-e" && e.Action == "registered");

        // Update capacity on C:\
        events.Clear();
        drives[0] = drives[0] with { FreeBytes = 150 * GiB };
        var updated = manager.RefreshVolumes();
        Assert.Equal(["vol-local-c"], updated.UpdatedVolumeIds);
        Assert.Single(events, e => e.VolumeId == "vol-local-c" && e.Action == "updated");

        // Eject USB drive E:\
        events.Clear();
        drives.RemoveAll(d => d.DriveLetter == "E:");
        var removed = manager.RefreshVolumes();
        Assert.Equal(["vol-local-e"], removed.RemovedVolumeIds);
        Assert.Single(events, e => e.VolumeId == "vol-local-e" && e.Action == "unregistered");

        var remaining = await registry.ListVolumesAsync(StorageCategory.Local);
        var onlyVolume = Assert.Single(remaining);
        Assert.Equal("vol-local-c", onlyVolume.Id);
        Assert.Equal(350 * GiB, onlyVolume.UsedBytes);
    }

    [Fact]
    public async Task LocalVolumeManager_ScheduleRefresh_DebouncesAndUpdatesRegistry()
    {
        var drives = new List<LocalDriveSnapshot>
        {
            new()
            {
                RootNativePath = @"C:\",
                DriveLetter = "C:",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 500 * GiB,
                FreeBytes = 300 * GiB,
                IsReady = true,
            },
        };

        var enumerator = new FakeDriveEnumerator(() => drives);
        var registry = new StorageRegistry();
        var addedSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var manager = new LocalVolumeManager(registry, enumerator);
        manager.RefreshVolumes();

        registry.VolumesChanged += (_, e) =>
        {
            if (e.VolumeId == "vol-local-g" && e.Action == "registered")
            {
                addedSignal.TrySetResult(e.VolumeId);
            }
        };

        drives.Add(new LocalDriveSnapshot
        {
            RootNativePath = @"G:\",
            DriveLetter = "G:",
            VolumeLabel = "SD Card",
            DriveType = LocalDriveType.Removable,
            FileSystem = "FAT32",
            TotalBytes = 32 * GiB,
            FreeBytes = 16 * GiB,
            IsReady = true,
        });

        // Simulate rapid duplicate WM_DEVICECHANGE notifications.
        manager.ScheduleRefresh(TimeSpan.FromMilliseconds(40));
        manager.ScheduleRefresh(TimeSpan.FromMilliseconds(40));

        var addedVolumeId = await addedSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("vol-local-g", addedVolumeId);
    }

    [Fact]
    public void SystemFolderResolver_MapsDesktopDocumentsAndRelocatedDownloads()
    {
        var drives = new List<LocalDriveSnapshot>
        {
            new()
            {
                RootNativePath = @"C:\",
                DriveLetter = "C:",
                VolumeLabel = "Windows",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 512 * GiB,
                FreeBytes = 256 * GiB,
                IsReady = true,
            },
            new()
            {
                RootNativePath = @"D:\",
                DriveLetter = "D:",
                VolumeLabel = "Data",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 1024 * GiB,
                FreeBytes = 600 * GiB,
                IsReady = true,
            },
        };

        var registry = new StorageRegistry();
        using var manager = new LocalVolumeManager(registry, new FakeDriveEnumerator(() => drives));
        manager.RefreshVolumes();

        var pathProvider = new FakeSystemFolderPathProvider(
            desktop: @"C:\Users\Alice\Desktop",
            documents: @"c:\Users\Alice\Documents",
            downloads: @"D:\Downloads");

        var resolver = new SystemFolderResolver(
            manager,
            pathProvider,
            directoryExists: path => !path.EndsWith("Missing", StringComparison.OrdinalIgnoreCase));

        var folders = resolver.GetSystemFolders();
        Assert.Equal(3, folders.Count);

        var desktop = Assert.Single(folders, f => f.Key == "desktop");
        Assert.Equal("桌面", desktop.Name);
        Assert.Equal("vol-local-c", desktop.Address.VolumeId);
        Assert.Equal("/Users/Alice/Desktop", desktop.Address.Path);
        Assert.Equal("vol-local-c:/Users/Alice/Desktop", desktop.NodeId);
        Assert.True(desktop.Exists);

        var documents = Assert.Single(folders, f => f.Key == "documents");
        Assert.Equal("文稿", documents.Name);
        Assert.Equal("vol-local-c", documents.Address.VolumeId);
        Assert.Equal("/Users/Alice/Documents", documents.Address.Path);

        var downloads = Assert.Single(folders, f => f.Key == "downloads");
        Assert.Equal("下载", downloads.Name);
        Assert.Equal("vol-local-d", downloads.Address.VolumeId);
        Assert.Equal("/Downloads", downloads.Address.Path);
        Assert.Equal("vol-local-d:/Downloads", downloads.NodeId);
    }

    [Fact]
    public async Task LocalStorageProvider_ListsRealTempDirectoryAndResolvesNodes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"filer-local-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var subDir = Path.Combine(tempRoot, "Projects");
            Directory.CreateDirectory(subDir);
            var filePath = Path.Combine(subDir, "notes.md");
            await File.WriteAllTextAsync(filePath, "# Hello Filer");

            var provider = new LocalStorageProvider(new LocalDriveSnapshot
            {
                VolumeId = "vol-local-temp",
                RootNativePath = tempRoot,
                VolumeLabel = "Temp Disk",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "ext4",
                TotalBytes = 100 * GiB,
                FreeBytes = 60 * GiB,
                IsReady = true,
            });

            var rootListing = await provider.ListDirectoryAsync("/");
            var projectFolder = Assert.Single(rootListing.Entries);
            Assert.Equal("Projects", projectFolder.Name);
            Assert.Equal(FileKind.Folder, projectFolder.Kind);
            Assert.Equal("vol-local-temp:/Projects", projectFolder.Id);
            Assert.Equal("vol-local-temp:/", projectFolder.ParentId);

            var subListing = await provider.ListDirectoryAsync("/Projects");
            var notesFile = Assert.Single(subListing.Entries);
            Assert.Equal("notes.md", notesFile.Name);
            Assert.Equal(FileKind.Document, notesFile.Kind);
            Assert.Equal("md", notesFile.Extension);
            Assert.True(notesFile.SizeBytes > 0);

            var fetchedNode = await provider.GetNodeAsync("/Projects/notes.md");
            Assert.Equal(notesFile.Id, fetchedNode.Id);

            var notFoundEx = await Assert.ThrowsAsync<StorageException>(() =>
                provider.ListDirectoryAsync("/DoesNotExist"));
            Assert.Equal(StorageErrorCode.PathNotFound, notFoundEx.ErrorCode);

            var notDirEx = await Assert.ThrowsAsync<StorageException>(() =>
                provider.ListDirectoryAsync("/Projects/notes.md"));
            Assert.Equal(StorageErrorCode.NotADirectory, notDirEx.ErrorCode);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BridgeDispatcher_ExposesLocalVolumesSystemFoldersAndRefreshRpc()
    {
        var drives = new List<LocalDriveSnapshot>
        {
            new()
            {
                RootNativePath = @"C:\",
                DriveLetter = "C:",
                VolumeLabel = "System",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 512 * GiB,
                FreeBytes = 200 * GiB,
                IsReady = true,
            },
        };

        var registry = new StorageRegistry();
        using var manager = new LocalVolumeManager(registry, new FakeDriveEnumerator(() => drives));
        manager.RefreshVolumes();

        var resolver = new SystemFolderResolver(
            manager,
            new FakeSystemFolderPathProvider(
                desktop: @"C:\Users\Dev\Desktop",
                documents: @"C:\Users\Dev\Documents",
                downloads: @"C:\Users\Dev\Downloads"),
            directoryExists: _ => true);

        using var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            localVolumeManager: manager,
            systemFolderResolver: resolver);

        var pushedEvents = new List<string>();
        dispatcher.EventPublished += pushedEvents.Add;

        var foldersJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"sf-1","method":"storage.listSystemFolders"}
            """);
        using (var doc = JsonDocument.Parse(foldersJson))
        {
            var folders = doc.RootElement.GetProperty("result").EnumerateArray().ToArray();
            Assert.Equal(3, folders.Length);
            Assert.Equal("desktop", folders[0].GetProperty("key").GetString());
            Assert.Equal("vol-local-c:/Users/Dev/Desktop", folders[0].GetProperty("nodeId").GetString());
        }

        // Plug in a removable disk and invoke storage.refreshLocalVolumes
        drives.Add(new LocalDriveSnapshot
        {
            RootNativePath = @"E:\",
            DriveLetter = "E:",
            VolumeLabel = "Camera SD",
            DriveType = LocalDriveType.Removable,
            FileSystem = "exFAT",
            TotalBytes = 64 * GiB,
            FreeBytes = 30 * GiB,
            IsReady = true,
        });

        var refreshJson = await dispatcher.DispatchJsonAsync("""
            {"jsonrpc":"2.0","id":"rf-1","method":"storage.refreshLocalVolumes"}
            """);
        using (var doc = JsonDocument.Parse(refreshJson))
        {
            var volumes = doc.RootElement.GetProperty("result").EnumerateArray().ToArray();
            Assert.Equal(2, volumes.Length);
            Assert.Contains(volumes, v =>
                v.GetProperty("id").GetString() == "vol-local-e" &&
                v.GetProperty("driveType").GetString() == "removable" &&
                v.GetProperty("fileSystem").GetString() == "exFAT");
        }

        Assert.Contains(pushedEvents, evt =>
            evt.Contains("\"storage.volumesChanged\"", StringComparison.Ordinal) &&
            evt.Contains("\"vol-local-e\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/D:/Data")]
    [InlineData("/d:/secret/file.txt")]
    [InlineData("/C:Windows")]
    public void LocalStorageProvider_ToNativePath_RejectsDriveQualifiedPaths(string invalidVirtualPath)
    {
        var provider = new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = "vol-local-c",
            RootNativePath = Path.GetTempPath(),
            DriveLetter = "C:",
            DriveType = LocalDriveType.Fixed,
            FileSystem = "NTFS",
            TotalBytes = 100 * GiB,
            FreeBytes = 50 * GiB,
            IsReady = true,
        });

        var ex = Assert.Throws<StorageException>(() => provider.ToNativePath(invalidVirtualPath));
        Assert.Equal(StorageErrorCode.InvalidPath, ex.ErrorCode);
    }

    [Fact]
    public async Task LocalStorageProvider_GetVolumeInfoAsync_FallsBackToCachedSnapshot_WhenRefreshStalls()
    {
        using var gate = new ManualResetEventSlim(false);
        var refreshInvocations = 0;

        var provider = new LocalStorageProvider(
            new LocalDriveSnapshot
            {
                VolumeId = "vol-local-z",
                RootNativePath = @"Z:\",
                DriveLetter = "Z:",
                VolumeLabel = "Mapped Share",
                DriveType = LocalDriveType.Network,
                FileSystem = "NTFS",
                TotalBytes = 1000 * GiB,
                FreeBytes = 400 * GiB,
                IsReady = true,
            },
            snapshotRefresher: () =>
            {
                Interlocked.Increment(ref refreshInvocations);
                gate.Wait(TimeSpan.FromSeconds(10));
                return null;
            },
            refreshTimeout: TimeSpan.FromMilliseconds(150));

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Concurrent calls should coalesce onto the single in-flight refresh and return promptly.
            var results = await Task.WhenAll(
                provider.GetVolumeInfoAsync(),
                provider.GetVolumeInfoAsync());
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected bounded fallback, took {sw.Elapsed}.");
            Assert.Equal(1, Volatile.Read(ref refreshInvocations));
            Assert.All(results, dto =>
            {
                Assert.Equal("vol-local-z", dto.Id);
                Assert.Equal(600 * GiB, dto.UsedBytes);
            });
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public async Task LocalVolumeManager_ListVolumesAfterRefresh_DoesNotReEnumerateAllDrivesPerVolume()
    {
        var drives = new List<LocalDriveSnapshot>
        {
            new()
            {
                RootNativePath = @"C:\",
                DriveLetter = "C:",
                VolumeLabel = "System",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 512 * GiB,
                FreeBytes = 200 * GiB,
                IsReady = true,
            },
            new()
            {
                RootNativePath = @"D:\",
                DriveLetter = "D:",
                VolumeLabel = "Data",
                DriveType = LocalDriveType.Fixed,
                FileSystem = "NTFS",
                TotalBytes = 1024 * GiB,
                FreeBytes = 600 * GiB,
                IsReady = true,
            },
            new()
            {
                RootNativePath = @"Z:\",
                DriveLetter = "Z:",
                VolumeLabel = "Slow Share",
                DriveType = LocalDriveType.Network,
                FileSystem = "NTFS",
                TotalBytes = 2048 * GiB,
                FreeBytes = 1000 * GiB,
                IsReady = true,
            },
        };

        var enumerator = new FakeDriveEnumerator(() => drives);
        var registry = new StorageRegistry();
        using var manager = new LocalVolumeManager(registry, enumerator);

        manager.RefreshVolumes();
        Assert.Equal(1, enumerator.GetDrivesCallCount);

        var listed = await registry.ListVolumesAsync();
        Assert.Equal(3, listed.Count);
        // Should reuse the freshly populated snapshots rather than calling GetDrives() N more times.
        Assert.Equal(1, enumerator.GetDrivesCallCount);
    }

    [Fact]
    public void SystemLocalDriveEnumerator_PreservesPreviouslyDiscoveredDrive_WhenSubsequentProbeTimesOut()
    {
        var candidates = new List<SystemLocalDriveEnumerator.DriveCandidate>
        {
            new("vol-local-c", @"C:\", LocalDriveType.Fixed),
            new("vol-local-z", @"Z:\", LocalDriveType.Network),
        };

        var stallNetworkDrive = false;
        using var releaseStalledProbe = new ManualResetEventSlim(false);
        var zFreeBytes = 400 * GiB;

        var enumerator = new SystemLocalDriveEnumerator(
            perDriveTimeout: TimeSpan.FromMilliseconds(250),
            candidateProvider: () => candidates.ToArray(),
            singleCandidateResolver: (id, root) => candidates.FirstOrDefault(c => c.VolumeId == id),
            driveProber: candidate =>
            {
                if (candidate.VolumeId == "vol-local-z" && Volatile.Read(ref stallNetworkDrive))
                {
                    releaseStalledProbe.Wait(TimeSpan.FromSeconds(5));
                }

                return new LocalDriveSnapshot
                {
                    VolumeId = candidate.VolumeId,
                    Name = candidate.RootNativePath,
                    RootNativePath = candidate.RootNativePath,
                    DriveLetter = LocalVolumeId.ExtractDriveLetter(candidate.RootNativePath),
                    DriveType = candidate.DriveType,
                    FileSystem = "NTFS",
                    TotalBytes = 1000 * GiB,
                    FreeBytes = candidate.VolumeId == "vol-local-z" ? Volatile.Read(ref zFreeBytes) : 500 * GiB,
                    IsReady = true,
                };
            });

        var registry = new StorageRegistry();
        using var manager = new LocalVolumeManager(registry, enumerator);

        try
        {
            var initial = manager.RefreshVolumes();
            Assert.Equal(2, initial.AddedVolumeIds.Count);
            Assert.True(registry.TryGetProvider("vol-local-z", out _));

            // Simulate Z:\ stalling during a subsequent device-change refresh.
            Volatile.Write(ref stallNetworkDrive, true);
            var duringStall = manager.RefreshVolumes();
            Assert.Empty(duringStall.RemovedVolumeIds);
            Assert.True(registry.TryGetProvider("vol-local-z", out _));

            // Confirm that actually removing Z:\ from OS drive candidates still unregisters it.
            candidates.RemoveAll(c => c.VolumeId == "vol-local-z");
            var afterRemoval = manager.RefreshVolumes();
            Assert.Equal(["vol-local-z"], afterRemoval.RemovedVolumeIds);
            Assert.False(registry.TryGetProvider("vol-local-z", out _));
        }
        finally
        {
            releaseStalledProbe.Set();
        }
    }

    [Fact]
    public async Task SystemLocalDriveEnumerator_RetainsSingleInFlightProbe_AndCapturesLateCompletion()
    {
        var candidate = new SystemLocalDriveEnumerator.DriveCandidate("vol-local-z", @"Z:\", LocalDriveType.Network);
        using var probeStarted = new ManualResetEventSlim(false);
        using var releaseProbe = new ManualResetEventSlim(false);
        var probeCount = 0;

        var enumerator = new SystemLocalDriveEnumerator(
            perDriveTimeout: TimeSpan.FromMilliseconds(250),
            candidateProvider: () => [candidate],
            singleCandidateResolver: (_, _) => candidate,
            driveProber: c =>
            {
                var attempt = Interlocked.Increment(ref probeCount);
                if (attempt == 1)
                {
                    return new LocalDriveSnapshot
                    {
                        VolumeId = c.VolumeId,
                        Name = c.RootNativePath,
                        RootNativePath = c.RootNativePath,
                        DriveLetter = "Z:",
                        DriveType = c.DriveType,
                        FileSystem = "NTFS",
                        TotalBytes = 1000 * GiB,
                        FreeBytes = 400 * GiB,
                        IsReady = true,
                    };
                }

                probeStarted.Set();
                releaseProbe.Wait(TimeSpan.FromSeconds(5));
                return new LocalDriveSnapshot
                {
                    VolumeId = c.VolumeId,
                    Name = c.RootNativePath,
                    RootNativePath = c.RootNativePath,
                    DriveLetter = "Z:",
                    DriveType = c.DriveType,
                    FileSystem = "NTFS",
                    TotalBytes = 1000 * GiB,
                    FreeBytes = 250 * GiB,
                    IsReady = true,
                };
            });

        try
        {
            // Seed cached snapshot.
            var first = enumerator.GetDrive("vol-local-z", @"Z:\");
            Assert.NotNull(first);
            Assert.Equal(400 * GiB, first!.FreeBytes);
            Assert.Equal(1, Volatile.Read(ref probeCount));

            // Subsequent calls while the 2nd probe is stalled must reuse the single in-flight probe
            // instead of spawning additional blocked workers, and return the cached snapshot.
            var timedOut1 = enumerator.GetDrive("vol-local-z", @"Z:\");
            Assert.True(probeStarted.Wait(TimeSpan.FromSeconds(2)));
            var timedOut2 = enumerator.GetDrive("vol-local-z", @"Z:\");
            var timedOut3 = enumerator.GetDrive("vol-local-z", @"Z:\");

            Assert.Equal(2, Volatile.Read(ref probeCount));
            Assert.Equal(400 * GiB, timedOut1!.FreeBytes);
            Assert.Equal(400 * GiB, timedOut2!.FreeBytes);
            Assert.Equal(400 * GiB, timedOut3!.FreeBytes);

            // Let the stalled probe finish and verify its late result updates the cache.
            releaseProbe.Set();
            await Task.Delay(50);

            var afterCompletion = enumerator.GetDrive("vol-local-z", @"Z:\");
            Assert.NotNull(afterCompletion);
            Assert.Equal(250 * GiB, afterCompletion!.FreeBytes);
        }
        finally
        {
            releaseProbe.Set();
        }
    }

    [Fact]
    public async Task LocalVolumeManager_RegistersSlowDriveAutomatically_WhenInitialProbeCompletesLate()
    {
        var candidates = new List<SystemLocalDriveEnumerator.DriveCandidate>
        {
            new("vol-local-c", @"C:\", LocalDriveType.Fixed),
            new("vol-local-z", @"Z:\", LocalDriveType.Network),
        };

        using var slowProbeStarted = new ManualResetEventSlim(false);
        using var releaseSlowProbe = new ManualResetEventSlim(false);
        var lateRegisteredSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var enumerator = new SystemLocalDriveEnumerator(
            perDriveTimeout: TimeSpan.FromMilliseconds(250),
            candidateProvider: () => candidates.ToArray(),
            singleCandidateResolver: (id, _) => candidates.FirstOrDefault(c => c.VolumeId == id),
            driveProber: candidate =>
            {
                if (candidate.VolumeId == "vol-local-z")
                {
                    slowProbeStarted.Set();
                    releaseSlowProbe.Wait(TimeSpan.FromSeconds(5));
                }

                return new LocalDriveSnapshot
                {
                    VolumeId = candidate.VolumeId,
                    Name = candidate.RootNativePath,
                    RootNativePath = candidate.RootNativePath,
                    DriveLetter = LocalVolumeId.ExtractDriveLetter(candidate.RootNativePath),
                    VolumeLabel = candidate.VolumeId == "vol-local-z" ? "Sleeping Share" : "System",
                    DriveType = candidate.DriveType,
                    FileSystem = "NTFS",
                    TotalBytes = 1000 * GiB,
                    FreeBytes = 500 * GiB,
                    IsReady = true,
                };
            });

        var registry = new StorageRegistry();
        registry.VolumesChanged += (_, e) =>
        {
            if (e.VolumeId == "vol-local-z" && e.Action == "registered")
            {
                lateRegisteredSignal.TrySetResult(e.VolumeId);
            }
        };

        using var manager = new LocalVolumeManager(registry, enumerator);

        try
        {
            var initial = manager.RefreshVolumes();
            Assert.True(slowProbeStarted.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(["vol-local-c"], initial.AddedVolumeIds);
            Assert.False(registry.TryGetProvider("vol-local-z", out _));

            // Allow the timed-out initial probe for Z:\ to finish; it should register automatically
            // without any additional RefreshVolumes() or WM_DEVICECHANGE trigger.
            releaseSlowProbe.Set();

            var registeredId = await lateRegisteredSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("vol-local-z", registeredId);
            Assert.True(registry.TryGetProvider("vol-local-z", out _));

            var listed = await registry.ListVolumesAsync(StorageCategory.Local);
            Assert.Equal(2, listed.Count);
            Assert.Contains(listed, v => v.Id == "vol-local-z");
        }
        finally
        {
            releaseSlowProbe.Set();
        }
    }

    [Fact]
    public async Task LocalVolumeManager_RejectsStaleLateProbeNotification_AfterRemovalRefresh()
    {
        var candidates = new List<SystemLocalDriveEnumerator.DriveCandidate>
        {
            new("vol-local-c", @"C:\", LocalDriveType.Fixed),
            new("vol-local-z", @"Z:\", LocalDriveType.Network),
        };

        using var slowProbeStarted = new ManualResetEventSlim(false);
        using var releaseSlowProbe = new ManualResetEventSlim(false);
        var lateEventCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var enumerator = new SystemLocalDriveEnumerator(
            perDriveTimeout: TimeSpan.FromMilliseconds(250),
            candidateProvider: () => candidates.ToArray(),
            singleCandidateResolver: (id, _) => candidates.FirstOrDefault(c => c.VolumeId == id),
            driveProber: candidate =>
            {
                if (candidate.VolumeId == "vol-local-z")
                {
                    slowProbeStarted.Set();
                    releaseSlowProbe.Wait(TimeSpan.FromSeconds(5));
                }

                return new LocalDriveSnapshot
                {
                    VolumeId = candidate.VolumeId,
                    Name = candidate.RootNativePath,
                    RootNativePath = candidate.RootNativePath,
                    DriveLetter = LocalVolumeId.ExtractDriveLetter(candidate.RootNativePath),
                    VolumeLabel = candidate.VolumeId == "vol-local-z" ? "Removed Share" : "System",
                    DriveType = candidate.DriveType,
                    FileSystem = "NTFS",
                    TotalBytes = 1000 * GiB,
                    FreeBytes = 500 * GiB,
                    IsReady = true,
                };
            });

        var registry = new StorageRegistry();
        LocalVolumeManager? managerRef = null;

        // Registered before LocalVolumeManager so it runs right after ProbeDriveAndCache has captured
        // the late notification and right before LocalVolumeManager.OnLateDriveProbeCompleted executes,
        // reproducing the exact race where a removal refresh runs while the late notification is queued.
        enumerator.DriveProbeCompletedLate += _ =>
        {
            candidates.RemoveAll(c => c.VolumeId == "vol-local-z");
            managerRef!.RefreshVolumes();
        };

        using var manager = new LocalVolumeManager(registry, enumerator);
        managerRef = manager;

        enumerator.DriveProbeCompletedLate += _ => lateEventCompleted.TrySetResult();

        try
        {
            var initial = manager.RefreshVolumes();
            Assert.True(slowProbeStarted.Wait(TimeSpan.FromSeconds(2)));
            Assert.Equal(["vol-local-c"], initial.AddedVolumeIds);

            releaseSlowProbe.Set();
            await lateEventCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(registry.TryGetProvider("vol-local-z", out _));
            var listed = await registry.ListVolumesAsync(StorageCategory.Local);
            Assert.Single(listed, v => v.Id == "vol-local-c");
        }
        finally
        {
            releaseSlowProbe.Set();
        }
    }

    private sealed class FakeDriveEnumerator : ILocalDriveEnumerator
    {
        private readonly Func<IReadOnlyList<LocalDriveSnapshot>> _provider;
        private int _getDrivesCallCount;

        public FakeDriveEnumerator(Func<IReadOnlyList<LocalDriveSnapshot>> provider)
        {
            _provider = provider;
        }

        public int GetDrivesCallCount => Volatile.Read(ref _getDrivesCallCount);

        public IReadOnlyList<LocalDriveSnapshot> GetDrives()
        {
            Interlocked.Increment(ref _getDrivesCallCount);
            return _provider().ToArray();
        }
    }

    private sealed class FakeSystemFolderPathProvider : ISystemFolderPathProvider
    {
        private readonly string? _desktop;
        private readonly string? _documents;
        private readonly string? _downloads;

        public FakeSystemFolderPathProvider(string? desktop, string? documents, string? downloads)
        {
            _desktop = desktop;
            _documents = documents;
            _downloads = downloads;
        }

        public string? GetDesktopPath() => _desktop;
        public string? GetDocumentsPath() => _documents;
        public string? GetDownloadsPath() => _downloads;
    }
}
