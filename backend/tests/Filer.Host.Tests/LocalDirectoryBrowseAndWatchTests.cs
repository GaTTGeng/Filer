using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;

namespace Filer.Host.Tests;

public sealed class LocalDirectoryBrowseAndWatchTests
{
    [Fact]
    public void Win32FindData_MatchesNativeFileTimeAlignmentAndReparseTagOffset()
    {
        var findDataType = typeof(LocalStorageProvider).GetNestedType("Win32FindData", BindingFlags.NonPublic);
        Assert.NotNull(findDataType);

        // Native WIN32_FIND_DATAW layout:
        // dwFileAttributes (0..3), ftCreationTime (4..11), ftLastAccessTime (12..19),
        // ftLastWriteTime (20..27), nFileSizeHigh (28..31), nFileSizeLow (32..35),
        // dwReserved0 (36..39), dwReserved1 (40..43), cFileName (44..).
        Assert.Equal(4, (int)Marshal.OffsetOf(findDataType!, "ftCreationTime"));
        Assert.Equal(36, (int)Marshal.OffsetOf(findDataType!, "dwReserved0"));
        Assert.Equal(40, (int)Marshal.OffsetOf(findDataType!, "dwReserved1"));
        Assert.Equal(44, (int)Marshal.OffsetOf(findDataType!, "cFileName"));
    }

    [Fact]
    public async Task ListDirectoryAsync_ExtractsRealMetadataClassificationAndAttributes()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var subDir = Path.Combine(tempRoot, "SubFolder");
            Directory.CreateDirectory(subDir);

            var csFile = Path.Combine(tempRoot, "Program.cs");
            await File.WriteAllTextAsync(csFile, "Console.WriteLine(\"Hello\");");

            var dockerfile = Path.Combine(tempRoot, "Dockerfile");
            await File.WriteAllTextAsync(dockerfile, "FROM mcr.microsoft.com/dotnet/sdk:8.0\n");

            var imgFile = Path.Combine(tempRoot, "photo.PNG");
            await File.WriteAllBytesAsync(imgFile, new byte[256]);

            var docFile = Path.Combine(tempRoot, "README.md");
            await File.WriteAllTextAsync(docFile, "# Filer");

            var archiveFile = Path.Combine(tempRoot, "bundle.tar.gz");
            await File.WriteAllBytesAsync(archiveFile, new byte[64]);

            var videoFile = Path.Combine(tempRoot, "demo.mp4");
            await File.WriteAllBytesAsync(videoFile, new byte[128]);

            var audioFile = Path.Combine(tempRoot, "track.flac");
            await File.WriteAllBytesAsync(audioFile, new byte[96]);

            var configFile = Path.Combine(tempRoot, "appsettings.json");
            await File.WriteAllTextAsync(configFile, "{}");

            var hiddenFile = Path.Combine(tempRoot, ".env");
            await File.WriteAllTextAsync(hiddenFile, "MODE=dev");
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(hiddenFile, File.GetAttributes(hiddenFile) | FileAttributes.Hidden);
            }

            var readOnlyFile = Path.Combine(tempRoot, "locked.txt");
            await File.WriteAllTextAsync(readOnlyFile, "readonly");
            File.SetAttributes(readOnlyFile, File.GetAttributes(readOnlyFile) | FileAttributes.ReadOnly);

            var provider = CreateTempProvider(tempRoot);

            var fullListing = await provider.ListDirectoryAsync("/", new ListDirectoryOptions { IncludeHidden = true });
            var byName = fullListing.Entries.ToDictionary(e => e.Name, StringComparer.Ordinal);

            Assert.Equal(FileKind.Folder, byName["SubFolder"].Kind);
            Assert.Equal("文件夹", byName["SubFolder"].KindLabel);
            Assert.Null(byName["SubFolder"].Extension);
            Assert.Equal(0, byName["SubFolder"].SizeBytes);

            Assert.Equal(FileKind.Code, byName["Program.cs"].Kind);
            Assert.Equal("cs", byName["Program.cs"].Extension);
            Assert.Equal("csharp", byName["Program.cs"].Language);
            Assert.Equal(new FileInfo(csFile).Length, byName["Program.cs"].SizeBytes);
            Assert.True(byName["Program.cs"].ModifiedAt > DateTimeOffset.UnixEpoch);
            Assert.True(byName["Program.cs"].CreatedAt > DateTimeOffset.UnixEpoch);

            Assert.Equal(FileKind.Code, byName["Dockerfile"].Kind);
            Assert.Equal("dockerfile", byName["Dockerfile"].Language);

            Assert.Equal(FileKind.Image, byName["photo.PNG"].Kind);
            Assert.Equal("png", byName["photo.PNG"].Extension);
            Assert.Equal(256, byName["photo.PNG"].SizeBytes);

            Assert.Equal(FileKind.Document, byName["README.md"].Kind);
            Assert.Equal("markdown", byName["README.md"].Language);

            Assert.Equal(FileKind.Archive, byName["bundle.tar.gz"].Kind);
            Assert.Equal(FileKind.Video, byName["demo.mp4"].Kind);
            Assert.Equal(FileKind.Audio, byName["track.flac"].Kind);
            Assert.Equal(FileKind.Config, byName["appsettings.json"].Kind);
            Assert.Equal("json", byName["appsettings.json"].Language);

            Assert.True(byName[".env"].IsHidden);
            Assert.Equal(FileKind.Config, byName[".env"].Kind);

            Assert.True(byName["locked.txt"].IsReadOnly);

            // IncludeHidden = false should omit hidden entries.
            var visibleOnly = await provider.ListDirectoryAsync("/", new ListDirectoryOptions { IncludeHidden = false });
            Assert.DoesNotContain(visibleOnly.Entries, e => e.Name == ".env");
            Assert.Contains(visibleOnly.Entries, e => e.Name == "Program.cs");
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task ListDirectoryAsync_HandlesFileDirectoryAndBrokenSymlinksGracefully()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var targetDir = Path.Combine(tempRoot, "real-dir");
            Directory.CreateDirectory(targetDir);
            var targetFile = Path.Combine(targetDir, "data.txt");
            await File.WriteAllTextAsync(targetFile, "hello symlink target");
            var expectedLength = new FileInfo(targetFile).Length;

            var fileLinkPath = Path.Combine(tempRoot, "link-to-file.txt");
            var dirLinkPath = Path.Combine(tempRoot, "link-to-dir");
            var brokenLinkPath = Path.Combine(tempRoot, "broken-link.txt");

            try
            {
                File.CreateSymbolicLink(fileLinkPath, targetFile);
                Directory.CreateSymbolicLink(dirLinkPath, targetDir);
                File.CreateSymbolicLink(brokenLinkPath, Path.Combine(tempRoot, "does-not-exist.txt"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                // On Windows without Developer Mode / Administrator privileges, symlink creation may be disallowed.
                return;
            }

            var provider = CreateTempProvider(tempRoot);

            var listing = await provider.ListDirectoryAsync("/", new ListDirectoryOptions { ResolveSymlinks = true });
            var byName = listing.Entries.ToDictionary(e => e.Name, StringComparer.Ordinal);

            var fileLink = byName["link-to-file.txt"];
            Assert.Equal(FileKind.Symlink, fileLink.Kind);
            Assert.Equal("符号链接", fileLink.KindLabel);
            Assert.True(fileLink.IsSymlink);
            Assert.Equal(targetFile, fileLink.SymlinkTarget);
            Assert.Equal(expectedLength, fileLink.SizeBytes);

            var dirLink = byName["link-to-dir"];
            Assert.Equal(FileKind.Folder, dirLink.Kind);
            Assert.Equal("符号链接文件夹", dirLink.KindLabel);
            Assert.True(dirLink.IsSymlink);
            Assert.Equal(targetDir, dirLink.SymlinkTarget);

            // Directory symlink should remain browsable.
            var dirLinkListing = await provider.ListDirectoryAsync("/link-to-dir");
            Assert.Contains(dirLinkListing.Entries, e => e.Name == "data.txt");

            // Broken symlink should not crash ListDirectoryAsync or GetNodeAsync.
            var brokenLink = byName["broken-link.txt"];
            Assert.Equal(FileKind.Symlink, brokenLink.Kind);
            Assert.True(brokenLink.IsSymlink);
            Assert.Equal(0, brokenLink.SizeBytes);
            Assert.NotNull(brokenLink.SymlinkTarget);

            var brokenNode = await provider.GetNodeAsync("/broken-link.txt");
            Assert.Equal(FileKind.Symlink, brokenNode.Kind);
            Assert.Equal(brokenLink.SymlinkTarget, brokenNode.SymlinkTarget);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task ListDirectoryAsync_HandlesPermissionDeniedAndErrorCases()
    {
        var tempRoot = CreateTempDirectory();
        var restrictedDir = Path.Combine(tempRoot, "restricted");
        Directory.CreateDirectory(restrictedDir);
        var plainFile = Path.Combine(tempRoot, "plain.txt");
        await File.WriteAllTextAsync(plainFile, "content");

        var provider = CreateTempProvider(tempRoot);

        try
        {
            var notFound = await Assert.ThrowsAsync<StorageException>(() =>
                provider.ListDirectoryAsync("/missing-folder"));
            Assert.Equal(StorageErrorCode.PathNotFound, notFound.ErrorCode);

            var notADir = await Assert.ThrowsAsync<StorageException>(() =>
                provider.ListDirectoryAsync("/plain.txt"));
            Assert.Equal(StorageErrorCode.NotADirectory, notADir.ErrorCode);

            // Test UnauthorizedAccessException on non-root Unix environments.
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(restrictedDir, UnixFileMode.None);
                try
                {
                    var denied = await Assert.ThrowsAsync<StorageException>(() =>
                        provider.ListDirectoryAsync("/restricted"));
                    Assert.Equal(StorageErrorCode.PermissionDenied, denied.ErrorCode);
                    Assert.Contains("/restricted", denied.Message);
                }
                finally
                {
                    File.SetUnixFileMode(
                        restrictedDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LocalDirectoryWatcherManager_DetectsCreateModifyRenameDeleteAndDebouncesBurst()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var registry = new StorageRegistry();
            registry.Register(CreateTempProvider(tempRoot));

            using var watcherManager = new LocalDirectoryWatcherManager(
                registry,
                debounceDelay: TimeSpan.FromMilliseconds(80),
                maxDebounceWait: TimeSpan.FromMilliseconds(300));

            var events = new List<DirectoryChangedEventDto>();
            var signal = new SemaphoreSlim(0);
            watcherManager.DirectoryChanged += (_, evt) =>
            {
                lock (events)
                {
                    events.Add(evt);
                }

                signal.Release();
            };

            var watchResult = watcherManager.WatchDirectory(StorageAddress.Create("vol-local-test", "/"));
            Assert.True(watchResult.Watching);
            Assert.Equal("vol-local-test:/", watchResult.FolderId);
            Assert.Equal(1, watcherManager.ActiveWatchCount);

            // Burst of 15 file creations + writes should coalesce into far fewer events.
            for (var i = 0; i < 15; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(tempRoot, $"burst-{i}.txt"), $"payload-{i}");
            }

            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)), "Expected debounced directoryChanged event.");
            await Task.Delay(250);

            int burstEventCount;
            int totalRawEvents;
            lock (events)
            {
                burstEventCount = events.Count;
                totalRawEvents = events.Sum(e => e.RawEventCount);
            }

            Assert.True(burstEventCount >= 1 && burstEventCount <= 5, $"Expected coalesced burst events, got {burstEventCount}.");
            Assert.True(totalRawEvents >= 15, $"Expected RawEventCount >= 15, got {totalRawEvents}.");

            // Rename & delete should also trigger notifications.
            lock (events)
            {
                events.Clear();
            }

            while (signal.CurrentCount > 0)
            {
                signal.Wait(0);
            }

            var srcPath = Path.Combine(tempRoot, "burst-0.txt");
            var dstPath = Path.Combine(tempRoot, "renamed-0.txt");
            File.Move(srcPath, dstPath);
            File.Delete(dstPath);

            Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5)), "Expected event for rename/delete.");
            lock (events)
            {
                Assert.NotEmpty(events);
                Assert.All(events, e => Assert.Equal("vol-local-test:/", e.FolderId));
            }
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task LocalDirectoryWatcherManager_ReleasesInactiveHandlesOnSwitchUnwatchAndVolumeUnregister()
    {
        var tempRoot = CreateTempDirectory();
        var dirA = Path.Combine(tempRoot, "dir-a");
        var dirB = Path.Combine(tempRoot, "dir-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        try
        {
            var registry = new StorageRegistry();
            registry.Register(CreateTempProvider(tempRoot));

            using var watcherManager = new LocalDirectoryWatcherManager(
                registry,
                debounceDelay: TimeSpan.FromMilliseconds(50),
                maxDebounceWait: TimeSpan.FromMilliseconds(200));

            var events = new List<DirectoryChangedEventDto>();
            var dirBSignal = new SemaphoreSlim(0);
            watcherManager.DirectoryChanged += (_, evt) =>
            {
                lock (events)
                {
                    events.Add(evt);
                }

                if (evt.Path == "/dir-b")
                {
                    dirBSignal.Release();
                }
            };

            // Watch dir-a, then switch to dir-b using the same watchKey ("active").
            watcherManager.WatchDirectory(StorageAddress.Create("vol-local-test", "/dir-a"));
            Assert.Equal(1, watcherManager.ActiveWatchCount);

            watcherManager.WatchDirectory(StorageAddress.Create("vol-local-test", "/dir-b"));
            Assert.Equal(1, watcherManager.ActiveWatchCount);
            Assert.True(watcherManager.TryGetWatchedAddress("active", out var current));
            Assert.Equal("/dir-b", current!.Path);

            // Mutate dir-a (unwatched) and dir-b (watched).
            await File.WriteAllTextAsync(Path.Combine(dirA, "ignored.txt"), "old");
            await File.WriteAllTextAsync(Path.Combine(dirB, "tracked.txt"), "new");

            Assert.True(await dirBSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Expected event for /dir-b.");
            await Task.Delay(150);

            lock (events)
            {
                Assert.DoesNotContain(events, e => e.Path == "/dir-a");
                Assert.Contains(events, e => e.Path == "/dir-b");
            }

            // Unregistering the volume should automatically release active watcher handles.
            Assert.True(registry.Unregister("vol-local-test"));
            Assert.Equal(0, watcherManager.ActiveWatchCount);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task BridgeDispatcher_WatchAndUnwatchRpc_PushesDirectoryChangedEvents()
    {
        var tempRoot = CreateTempDirectory();
        try
        {
            var registry = new StorageRegistry();
            registry.Register(CreateTempProvider(tempRoot));

            using var watcherManager = new LocalDirectoryWatcherManager(
                registry,
                debounceDelay: TimeSpan.FromMilliseconds(60),
                maxDebounceWait: TimeSpan.FromMilliseconds(200));
            using var dispatcher = new BridgeDispatcher(
                storageRegistry: registry,
                directoryWatcherManager: watcherManager);

            // system.ping should advertise storage.directoryWatch capability.
            var pingJson = await dispatcher.DispatchJsonAsync("""{"jsonrpc":"2.0","id":"p1","method":"system.ping"}""");
            using (var pingDoc = JsonDocument.Parse(pingJson))
            {
                Assert.Contains(
                    pingDoc.RootElement.GetProperty("result").GetProperty("capabilities").EnumerateArray().Select(x => x.GetString()),
                    cap => cap == "storage.directoryWatch");
            }

            var receivedEvents = new List<string>();
            var evtSignal = new SemaphoreSlim(0);
            dispatcher.EventPublished += json =>
            {
                if (json.Contains("storage.directoryChanged", StringComparison.Ordinal))
                {
                    lock (receivedEvents)
                    {
                        receivedEvents.Add(json);
                    }

                    evtSignal.Release();
                }
            };

            var watchJson = await dispatcher.DispatchJsonAsync("""
                {"jsonrpc":"2.0","id":"w1","method":"storage.watchDirectory","params":{"volumeId":"vol-local-test","path":"/","watchKey":"active"}}
                """);
            using (var watchDoc = JsonDocument.Parse(watchJson))
            {
                var result = watchDoc.RootElement.GetProperty("result");
                Assert.True(result.GetProperty("watching").GetBoolean());
                Assert.Equal("vol-local-test:/", result.GetProperty("folderId").GetString());
            }

            await File.WriteAllTextAsync(Path.Combine(tempRoot, "live-file.txt"), "hello world");

            Assert.True(await evtSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Expected storage.directoryChanged push event.");

            string firstEventJson;
            lock (receivedEvents)
            {
                firstEventJson = receivedEvents[0];
            }

            using (var evtDoc = JsonDocument.Parse(firstEventJson))
            {
                Assert.Equal("storage.directoryChanged", evtDoc.RootElement.GetProperty("event").GetString());
                var payload = evtDoc.RootElement.GetProperty("payload");
                Assert.Equal("vol-local-test", payload.GetProperty("volumeId").GetString());
                Assert.Equal("/", payload.GetProperty("path").GetString());
                Assert.Equal("vol-local-test:/", payload.GetProperty("folderId").GetString());
                Assert.True(payload.GetProperty("rawEventCount").GetInt32() >= 1);
            }

            var unwatchJson = await dispatcher.DispatchJsonAsync("""
                {"jsonrpc":"2.0","id":"u1","method":"storage.unwatchDirectory","params":{"watchKey":"active"}}
                """);
            using (var unwatchDoc = JsonDocument.Parse(unwatchJson))
            {
                Assert.True(unwatchDoc.RootElement.GetProperty("result").GetProperty("unwatched").GetBoolean());
            }

            Assert.Equal(0, watcherManager.ActiveWatchCount);
        }
        finally
        {
            SafeDeleteDirectory(tempRoot);
        }
    }

    private static LocalStorageProvider CreateTempProvider(string rootNativePath) =>
        new(new LocalDriveSnapshot
        {
            VolumeId = "vol-local-test",
            RootNativePath = rootNativePath,
            VolumeLabel = "TestDisk",
            DriveType = LocalDriveType.Fixed,
            FileSystem = "TestFS",
            TotalBytes = 1024L * 1024 * 1024,
            FreeBytes = 512L * 1024 * 1024,
            IsReady = true,
        });

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"filer-m2-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Ignore transient temp cleanup issues.
        }
    }
}
