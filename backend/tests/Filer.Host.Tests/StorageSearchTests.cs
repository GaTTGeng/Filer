using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Xunit;

namespace Filer.Host.Tests;

public sealed class StorageSearchTests : IDisposable
{
    private readonly string _tempRoot;

    public StorageSearchTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-search-tests-{Guid.NewGuid():N}");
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
            // Ignore cleanup errors on locked temp files.
        }
    }

    [Fact]
    public async Task SearchAsync_ScopedDirectory_FindsNestedMatchesCaseInsensitively()
    {
        var volRoot = Path.Combine(_tempRoot, "vol-a");
        Directory.CreateDirectory(Path.Combine(volRoot, "src", "client"));
        Directory.CreateDirectory(Path.Combine(volRoot, "docs"));
        await File.WriteAllTextAsync(Path.Combine(volRoot, "README.md"), "hello");
        await File.WriteAllTextAsync(Path.Combine(volRoot, "src", "NfsClient.cs"), "class NfsClient {}");
        await File.WriteAllTextAsync(Path.Combine(volRoot, "src", "client", "nfs_protocol.cs"), "// v3");
        await File.WriteAllTextAsync(Path.Combine(volRoot, "docs", "notes.txt"), "notes");

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("vol-local-a", "Disk A", volRoot));
        var searchService = new StorageSearchService(registry);

        var result = await searchService.SearchAsync(new StorageSearchRequest
        {
            Query = "nfs",
            VolumeId = "vol-local-a",
            Path = "/src",
        });

        Assert.Equal("nfs", result.Query);
        Assert.Equal("vol-local-a", result.VolumeId);
        Assert.Equal("/src", result.BasePath);
        Assert.False(result.Truncated);
        Assert.Equal(2, result.Entries.Count);
        Assert.Contains(result.Entries, e => e.Name == "NfsClient.cs" && e.Path == "/src/NfsClient.cs");
        Assert.Contains(result.Entries, e => e.Name == "nfs_protocol.cs" && e.Path == "/src/client/nfs_protocol.cs");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BridgeDispatcher_AppliesHiddenPreferenceToListingAndRecursiveSearch(bool showHidden)
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, ".private"));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, ".private", "report.txt"), "fixture");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, ".report"), "fixture");
        if (OperatingSystem.IsWindows())
        {
            var systemFile = Path.Combine(_tempRoot, "system-report.txt");
            await File.WriteAllTextAsync(systemFile, "fixture");
            File.SetAttributes(systemFile, FileAttributes.System);
        }

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("vol-local-a", "Disk A", _tempRoot));
        using var dispatcher = new BridgeDispatcher(storageRegistry: registry);
        foreach (var method in new[] { "storage.listDirectory", "storage.search" })
        {
            var request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method,
                @params = new { volumeId = "vol-local-a", path = "/", query = "report", includeHidden = showHidden },
            });
            using var response = JsonDocument.Parse(await dispatcher.DispatchJsonAsync(request));
            var entries = response.RootElement.GetProperty("result").GetProperty("entries");
            var paths = entries.EnumerateArray().Select(entry => entry.GetProperty("path").GetString()).ToArray();
            Assert.Equal(showHidden, paths.Contains("/.report"));
            Assert.Equal(showHidden, paths.Contains(method == "storage.search" ? "/.private/report.txt" : "/.private"));
            if (OperatingSystem.IsWindows()) Assert.Equal(showHidden, paths.Contains("/system-report.txt"));
        }
    }

    [Fact]
    public async Task SearchAsync_AllVolumes_RespectsMaxResultsAndMaxDepth()
    {
        var volA = Path.Combine(_tempRoot, "vol-a");
        var volB = Path.Combine(_tempRoot, "vol-b");
        Directory.CreateDirectory(Path.Combine(volA, "d1", "d2", "d3"));
        Directory.CreateDirectory(Path.Combine(volB, "media"));
        await File.WriteAllTextAsync(Path.Combine(volA, "report-top.txt"), "1");
        await File.WriteAllTextAsync(Path.Combine(volA, "d1", "report-1.txt"), "2");
        await File.WriteAllTextAsync(Path.Combine(volA, "d1", "d2", "d3", "report-deep.txt"), "3");
        await File.WriteAllTextAsync(Path.Combine(volB, "media", "report-b.txt"), "4");

        var registry = new StorageRegistry();
        registry.Register(CreateLocalProvider("vol-local-a", "Disk A", volA));
        registry.Register(CreateLocalProvider("vol-local-b", "Disk B", volB));
        var searchService = new StorageSearchService(registry);

        var depthLimited = await searchService.SearchAsync(new StorageSearchRequest
        {
            Query = "report",
            MaxDepth = 1,
        });

        Assert.DoesNotContain(depthLimited.Entries, e => e.Name == "report-deep.txt");
        Assert.Contains(depthLimited.Entries, e => e.Name == "report-top.txt");
        Assert.Contains(depthLimited.Entries, e => e.Name == "report-1.txt");
        Assert.Contains(depthLimited.Entries, e => e.Name == "report-b.txt");

        var resultLimited = await searchService.SearchAsync(new StorageSearchRequest
        {
            Query = "report",
            MaxResults = 2,
        });

        Assert.Equal(2, resultLimited.Entries.Count);
        Assert.True(resultLimited.Truncated);
    }

    [Fact]
    public async Task BridgeDispatcher_SearchAndCancelSearch_WorkEndToEnd()
    {
        var registry = new StorageRegistry();
        var slowProvider = new SlowStubStorageProvider("vol-nfs-slow");
        registry.Register(slowProvider);

        using var dispatcher = new BridgeDispatcher(storageRegistry: registry);

        var pingJson = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"1","method":"system.ping"}""");
        Assert.Contains("storage.search", pingJson);

        var searchTask = dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"2","method":"storage.search","params":{"query":"match","volumeId":"vol-nfs-slow","path":"/","searchId":"search-cancel-1"}}""");

        await slowProvider.EnteredListDirectory.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var cancelJson = await dispatcher.DispatchJsonAsync(
            """{"jsonrpc":"2.0","id":"3","method":"storage.cancelSearch","params":{"searchId":"search-cancel-1"}}""");

        using var cancelDoc = JsonDocument.Parse(cancelJson);
        Assert.True(cancelDoc.RootElement.GetProperty("result").GetProperty("cancelled").GetBoolean());

        var searchJson = await searchTask.WaitAsync(TimeSpan.FromSeconds(5));
        using var searchDoc = JsonDocument.Parse(searchJson);
        Assert.Equal(RpcErrorCodes.Cancelled, searchDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    private static LocalStorageProvider CreateLocalProvider(string volumeId, string name, string rootPath) =>
        new(new LocalDriveSnapshot
        {
            VolumeId = volumeId,
            Name = name,
            RootNativePath = rootPath,
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 10L * 1024 * 1024 * 1024,
            FreeBytes = 5L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = false,
        });

    private sealed class SlowStubStorageProvider : IStorageProvider
    {
        public SlowStubStorageProvider(string volumeId)
        {
            VolumeId = volumeId;
        }

        public string VolumeId { get; }
        public StorageCategory Category => StorageCategory.Nfs;
        public StorageCapabilities Capabilities { get; } = new();
        public TaskCompletionSource EnteredListDirectory { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageVolumeDto
            {
                Id = VolumeId,
                Name = "Slow NFS",
                Subtitle = "10.0.0.1:/export",
                Category = StorageCategory.Nfs,
                RootFolderId = $"{VolumeId}:/",
                RootPath = "/",
                Mounted = true,
                FileSystem = "NFSv3",
            });

        public async Task<DirectoryListingDto> ListDirectoryAsync(
            string path,
            ListDirectoryOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            EnteredListDirectory.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new DirectoryListingDto
            {
                Address = StorageAddress.CreatePosix(VolumeId, path),
                Entries = Array.Empty<FileNodeDto>(),
            };
        }

        public Task<FileNodeDto> GetNodeAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<FileNodeDto> CreateDirectoryAsync(string path, CreateDirectoryOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<FileNodeDto> CreateFileAsync(string path, CreateFileOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<FileNodeDto> MoveAsync(string sourcePath, string destinationPath, ConflictResolution conflictResolution = ConflictResolution.Fail, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<FileNodeDto> CopyAsync(string sourcePath, string destinationPath, ConflictResolution conflictResolution = ConflictResolution.Fail, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(string path, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> OpenWriteAsync(string path, WriteFileOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
