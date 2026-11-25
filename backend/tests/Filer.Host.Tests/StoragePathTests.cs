using Filer.Host.Storage;

namespace Filer.Host.Tests;

public sealed class StoragePathTests
{
    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("///", "/")]
    [InlineData("\\", "/")]
    [InlineData("\\\\\\", "/")]
    [InlineData("Users\\Alice\\Documents\\", "/Users/Alice/Documents")]
    [InlineData("/Users/Alice/Documents/", "/Users/Alice/Documents")]
    [InlineData("//Users///Alice//Documents", "/Users/Alice/Documents")]
    [InlineData("Users/Alice/./Projects/../Documents/report.pdf", "/Users/Alice/Documents/report.pdf")]
    [InlineData("\\srv\\media\\.\\2026\\..\\raw\\clip.mov", "/srv/media/raw/clip.mov")]
    [InlineData("/中文目录/子目录/测试 文件.txt", "/中文目录/子目录/测试 文件.txt")]
    [InlineData("/report.txt ", "/report.txt ")]
    [InlineData("/ leading.txt", "/ leading.txt")]
    [InlineData("   ", "/   ")]
    public void Normalize_CanonicalizesSeparatorsAndSegments(string? input, string expected)
    {
        var normalized = StoragePath.Normalize(input);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("/..")]
    [InlineData("..")]
    [InlineData("/a/../../b")]
    [InlineData("a\\..\\..\\b")]
    [InlineData("/valid\0null")]
    public void Normalize_RejectsRootEscapeAndNullCharacters(string invalidPath)
    {
        var ex = Assert.Throws<StorageException>(() => StoragePath.Normalize(invalidPath, "vol-local-c"));
        Assert.Equal(StorageErrorCode.InvalidPath, ex.ErrorCode);
        Assert.Equal("vol-local-c", ex.VolumeId);
    }

    [Fact]
    public void ParentFileNameAndSegments_WorkForRootAndNestedPaths()
    {
        Assert.True(StoragePath.IsRoot("/"));
        Assert.True(StoragePath.IsRoot("\\"));
        Assert.Null(StoragePath.GetParentPath("/"));
        Assert.Equal(string.Empty, StoragePath.GetFileName("/"));
        Assert.Empty(StoragePath.GetSegments("/"));

        Assert.False(StoragePath.IsRoot("/docs"));
        Assert.Equal("/", StoragePath.GetParentPath("/docs"));
        Assert.Equal("docs", StoragePath.GetFileName("/docs"));
        Assert.Equal(["docs"], StoragePath.GetSegments("/docs"));

        Assert.Equal("/docs/2026", StoragePath.GetParentPath("/docs/2026/spec.md"));
        Assert.Equal("spec.md", StoragePath.GetFileName("/docs/2026/spec.md"));
        Assert.Equal(["docs", "2026", "spec.md"], StoragePath.GetSegments("/docs/2026/spec.md"));
    }

    [Fact]
    public void Combine_HandlesMixedSeparatorsAndRelativeSegments()
    {
        Assert.Equal("/Users/Alice/docs/notes.txt", StoragePath.Combine("/", "Users\\Alice", "docs", "notes.txt"));
        Assert.Equal("/Users/Bob", StoragePath.Combine("/Users/Alice", "..", "Bob"));
        Assert.Equal("/Users/Alice", StoragePath.Combine("/Users/Alice/", ""));
        Assert.Equal("/Users/Alice/report.txt ", StoragePath.Combine("/Users/Alice", "report.txt "));
    }

    [Fact]
    public void NativeRelativePathConversion_RoundTripsAcrossPlatforms()
    {
        Assert.Equal(string.Empty, StoragePath.ToNativeRelativePath("/", '\\'));
        Assert.Equal(string.Empty, StoragePath.ToNativeRelativePath("/", '/'));

        var winRelative = StoragePath.ToNativeRelativePath("/Users/Alice/file.txt", '\\');
        Assert.Equal("Users\\Alice\\file.txt", winRelative);
        Assert.Equal("/Users/Alice/file.txt", StoragePath.FromNativeRelativePath(winRelative));

        var posixRelative = StoragePath.ToNativeRelativePath("/srv/media/clip.mp4", '/');
        Assert.Equal("srv/media/clip.mp4", posixRelative);
        Assert.Equal("/srv/media/clip.mp4", StoragePath.FromNativeRelativePath(posixRelative));
    }

    [Fact]
    public void StorageAddress_NormalizesAndRoundTripsNodeId()
    {
        var address = StorageAddress.Create("  vol-nfs-media  ", "\\exports\\2026\\..\\movies\\");
        Assert.Equal("vol-nfs-media", address.VolumeId);
        Assert.Equal("/exports/movies", address.Path);
        Assert.False(address.IsRoot);
        Assert.Equal("movies", address.Name);
        Assert.Equal(StorageAddress.Create("vol-nfs-media", "/exports"), address.Parent);
        Assert.Equal(StorageAddress.Create("vol-nfs-media", "/exports/movies/clip.mkv"), address.Combine("clip.mkv"));

        var nodeId = address.ToNodeId();
        Assert.Equal("vol-nfs-media:/exports/movies", nodeId);
        Assert.True(StorageAddress.TryParseNodeId(nodeId, out var parsed));
        Assert.Equal(address, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("vol/bad")]
    [InlineData("vol\\bad")]
    [InlineData("vol\0bad")]
    [InlineData("nas:media")]
    public void ValidateVolumeId_RejectsInvalidIds(string invalidVolumeId)
    {
        var ex = Assert.Throws<StorageException>(() => StorageAddress.Create(invalidVolumeId, "/"));
        Assert.Equal(StorageErrorCode.InvalidPath, ex.ErrorCode);
    }
}
