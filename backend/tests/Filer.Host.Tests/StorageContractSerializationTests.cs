using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;

namespace Filer.Host.Tests;

public sealed class StorageContractSerializationTests
{
    [Fact]
    public void StorageVolumeDto_SerializesWithExactFrontendContractShape()
    {
        var volume = new StorageVolumeDto
        {
            Id = "vol-nfs-media",
            Name = "NAS Media",
            Subtitle = "nas.internal:/srv/media",
            Category = StorageCategory.Nfs,
            RootFolderId = "vol-nfs-media:/",
            RootPath = StoragePath.Root,
            Mounted = true,
            ReadOnly = false,
            UsedBytes = 1024,
            TotalBytes = 4096,
            FileSystem = "NFSv3",
            NfsConfig = new NfsMountConfigDto
            {
                Host = "nas.internal",
                Port = 2049,
                ExportPath = "/srv/media",
                Protocol = "NFSv3 (TCP)",
                Uid = 1000,
                Gid = 1000,
                PrivilegedSourcePort = false,
                DirectoryCache = true,
                ReadOnly = false,
                AuthMode = "AUTH_SYS",
            },
            Capabilities = new StorageCapabilities
            {
                SupportsPosixMode = true,
                SupportsRecycleBin = false,
                SupportsSymlinks = true,
                SupportsDirectoryWatch = false,
                SupportsStreamingRead = true,
                SupportsStreamingWrite = true,
                SupportsCaseSensitiveNames = true,
                IsReadOnly = false,
            },
        };

        var json = JsonSerializer.Serialize(volume, BridgeJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("vol-nfs-media", root.GetProperty("id").GetString());
        Assert.Equal("nfs", root.GetProperty("category").GetString());
        Assert.Equal("vol-nfs-media:/", root.GetProperty("rootFolderId").GetString());
        Assert.Equal("/", root.GetProperty("rootPath").GetString());
        Assert.True(root.GetProperty("mounted").GetBoolean());
        Assert.False(root.GetProperty("readOnly").GetBoolean());
        Assert.Equal("nas.internal", root.GetProperty("nfsConfig").GetProperty("host").GetString());
        Assert.True(root.GetProperty("capabilities").GetProperty("supportsPosixMode").GetBoolean());
        Assert.False(root.GetProperty("capabilities").GetProperty("supportsRecycleBin").GetBoolean());
        Assert.True(root.GetProperty("capabilities").GetProperty("supportsSymlinks").GetBoolean());
    }

    [Fact]
    public void FileNodeDto_SerializesWithExactFrontendContractShape()
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var node = new FileNodeDto
        {
            Id = "vol-nfs-media:/scripts/deploy.sh",
            ParentId = "vol-nfs-media:/scripts",
            VolumeId = "vol-nfs-media",
            Path = "/scripts/deploy.sh",
            ParentPath = "/scripts",
            Name = "deploy.sh",
            Kind = FileKind.Code,
            KindLabel = "Shell Script",
            Extension = "sh",
            SizeBytes = 2048,
            ModifiedAt = now,
            CreatedAt = now,
            PosixMode = 0x1ED, // 0o755
            Uid = 1000,
            Gid = 1000,
            Inode = 987654,
        };

        var json = JsonSerializer.Serialize(node, BridgeJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("vol-nfs-media:/scripts/deploy.sh", root.GetProperty("id").GetString());
        Assert.Equal("vol-nfs-media:/scripts", root.GetProperty("parentId").GetString());
        Assert.Equal("/scripts/deploy.sh", root.GetProperty("path").GetString());
        Assert.Equal("/scripts", root.GetProperty("parentPath").GetString());
        Assert.Equal("code", root.GetProperty("kind").GetString());
        Assert.Equal(493, root.GetProperty("posixMode").GetInt32());
        Assert.Equal(987654UL, root.GetProperty("inode").GetUInt64());
    }

    [Fact]
    public void TransferTaskDto_AndEnums_SerializeWithExactFrontendStrings()
    {
        var task = new TransferTaskDto
        {
            Id = "tx-1",
            Title = "archive.tar.gz",
            SourceLabel = "C:/Users/dev",
            TargetLabel = "nas:/srv/backups",
            Source = StorageAddress.Create("vol-local-c", "/Users/dev/archive.tar.gz"),
            Target = StorageAddress.Create("vol-nfs-backups", "/archive.tar.gz"),
            TotalBytes = 1000,
            TransferredBytes = 500,
            BytesPerSecond = 250.5,
            SpeedLabel = "250 B/s",
            Status = TransferTaskStatus.Running,
            ProtocolHint = "Local -> NFSv3",
        };

        var json = JsonSerializer.Serialize(task, BridgeJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("running", root.GetProperty("status").GetString());
        Assert.Equal("vol-local-c", root.GetProperty("source").GetProperty("volumeId").GetString());
        Assert.Equal("/Users/dev/archive.tar.gz", root.GetProperty("source").GetProperty("path").GetString());
        Assert.Equal("vol-nfs-backups", root.GetProperty("target").GetProperty("volumeId").GetString());
        Assert.Equal("/archive.tar.gz", root.GetProperty("target").GetProperty("path").GetString());

        Assert.Equal("\"keepBoth\"", JsonSerializer.Serialize(ConflictResolution.KeepBoth, BridgeJsonOptions.Default));
        Assert.Equal("\"cancelled\"", JsonSerializer.Serialize(TransferTaskStatus.Cancelled, BridgeJsonOptions.Default));
        Assert.Equal("\"symlink\"", JsonSerializer.Serialize(FileKind.Symlink, BridgeJsonOptions.Default));
    }

    [Fact]
    public void StorageAddress_SerializesOnlyVolumeIdAndPath_EvenForDeeplyNestedPaths()
    {
        var deepPath = "/" + string.Join('/', Enumerable.Range(1, 100).Select(i => $"dir{i}"));
        var listing = new DirectoryListingDto
        {
            Address = StorageAddress.Create("vol-nfs-media", deepPath),
            Entries = Array.Empty<FileNodeDto>(),
        };

        var json = JsonSerializer.Serialize(listing, BridgeJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);
        var address = doc.RootElement.GetProperty("address");

        var propertyNames = address.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
        Assert.Equal(["path", "volumeId"], propertyNames);
        Assert.Equal("vol-nfs-media", address.GetProperty("volumeId").GetString());
        Assert.Equal(deepPath, address.GetProperty("path").GetString());
    }
}
