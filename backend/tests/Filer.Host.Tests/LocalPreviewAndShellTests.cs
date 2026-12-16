using System.IO.Compression;
using System.Net;
using System.Xml.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;

namespace Filer.Host.Tests;

public sealed class LocalPreviewAndShellTests : IDisposable
{
    private readonly string _tempRoot;

    static LocalPreviewAndShellTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public LocalPreviewAndShellTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-preview-test-{Guid.NewGuid():N}");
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
            // Ignore cleanup errors on temp files.
        }
    }

    private (StorageRegistry Registry, LocalStorageProvider Provider, BridgeDispatcher Dispatcher, RecordingShellOperations Shell)
        CreateHarness(IThumbnailEncoder? thumbnailEncoder = null)
    {
        var shell = new RecordingShellOperations();
        var registry = new StorageRegistry();
        var provider = new LocalStorageProvider(
            new LocalDriveSnapshot
            {
                VolumeId = "local-test",
                RootNativePath = _tempRoot,
                VolumeLabel = "TestDisk",
                FileSystem = "NTFS",
                DriveType = LocalDriveType.Fixed,
                IsReady = true,
                TotalBytes = 1024L * 1024 * 1024,
                FreeBytes = 512L * 1024 * 1024,
            },
            shellOperations: shell);
        registry.Register(provider);

        var dispatcher = new BridgeDispatcher(
            storageRegistry: registry,
            shellFileOperations: shell,
            thumbnailEncoder: thumbnailEncoder);
        return (registry, provider, dispatcher, shell);
    }

    [Theory]
    [InlineData("docx", "word/document.xml", "body")]
    [InlineData("xlsx", "xl/worksheets/sheet1.xml", "sheetData")]
    [InlineData("pptx", "ppt/slides/slide1.xml", "spTree")]
    public async Task CreateFile_OfficeTemplatesProduceBoundedPackagesWithInternalRelationships(
        string templateId, string part, string element)
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var lease = dispatcher;
        var path = $"/新建文档 2.{templateId}";
        var result = await DispatchAsync(dispatcher, "storage.createFile",
            new { volumeId = "local-test", path, templateId, overwrite = false });
        Assert.Null(result.Error);
        var node = Assert.IsType<FileNodeDto>(result.Result);
        var file = Path.Combine(_tempRoot, path[1..]);
        Assert.Equal(new FileInfo(file).Length, node.SizeBytes);
        Assert.InRange(node.SizeBytes, 1, 64 * 1024);
        Assert.Equal(FileKind.Document, node.Kind);
        using var zip = ZipFile.OpenRead(file);
        Assert.NotNull(zip.GetEntry("[Content_Types].xml"));
        Assert.NotNull(zip.GetEntry("_rels/.rels"));
        Assert.NotNull(zip.GetEntry(part));
        foreach (var entry in zip.Entries)
        {
            using var stream = entry.Open();
            var xml = XDocument.Load(stream);
            if (entry.FullName == part)
                Assert.Contains(xml.Descendants(), n => n.Name.LocalName == element);
            if (!entry.FullName.EndsWith(".rels", StringComparison.Ordinal)) continue;

            var basePath = entry.FullName[..entry.FullName.LastIndexOf("_rels/", StringComparison.Ordinal)];
            foreach (var link in xml.Root!.Elements())
            {
                Assert.Null(link.Attribute("TargetMode"));
                var target = new Uri(new Uri("https://package.invalid/" + basePath), link.Attribute("Target")!.Value);
                Assert.Equal("package.invalid", target.Host);
                Assert.NotNull(zip.GetEntry(target.AbsolutePath[1..]));
            }
        }
    }

    [Theory]
    [InlineData("json", "{}\n")]
    [InlineData("yaml", "---\n{}\n")]
    [InlineData("html", "<!doctype html>")]
    [InlineData("py", "")]
    [InlineData("txt", "")]
    [InlineData("csv", "")]
    [InlineData("md", "")]
    public async Task CreateFile_TextTemplatesCanBeReadBackThroughPreview(string templateId, string expected)
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var lease = dispatcher;
        var path = $"/新建.{templateId}";
        var result = await DispatchAsync(dispatcher, "storage.createFile",
            new { volumeId = "local-test", path, templateId });
        Assert.Null(result.Error);
        var preview = await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path });
        var text = Assert.IsType<FilePreviewDto>(preview.Result).TextContent;
        if (templateId == "html") Assert.StartsWith(expected, text);
        else Assert.Equal(expected, text);
    }

    [Fact]
    public async Task CreateFile_RejectsUnknownMismatchedAndOverwritingTemplatesAndKeepsOrdinaryCreatesEmpty()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var lease = dispatcher;
        Task<RpcResponse> Create(string path, string? templateId, bool overwrite = false) =>
            DispatchAsync(dispatcher, "storage.createFile", new { volumeId = "local-test", path, templateId, overwrite });
        Assert.NotNull((await Create("/a.zzz", "zzz")).Error);
        Assert.NotNull((await Create("/b.txt", "docx")).Error);
        Assert.NotNull((await Create("/c.py", "py", true)).Error);
        Assert.Empty(Directory.GetFiles(_tempRoot));
        Assert.Null((await Create("/d.json", null)).Error);
        var file = Path.Combine(_tempRoot, "d.json");
        Assert.Equal(0, new FileInfo(file).Length);
        await File.WriteAllTextAsync(file, "original");
        Assert.NotNull((await Create("/d.json", "json")).Error);
        Assert.NotNull((await Create("/d.json", "json", true)).Error);
        Assert.Equal("original", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task InlinePreview_BoundsTextAndSkipsLargeImagesWithoutChangingQuickLook()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "log.txt"), new string('a', 20000));
        var text = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test", path = "/log.txt", inline = true, maxTextBytes = 100000,
        });
        Assert.Equal(8192, Assert.IsType<FilePreviewDto>(text.Result).BytesRead);

        using (var stream = File.Create(Path.Combine(_tempRoot, "big.jpg"))) stream.SetLength(17 * 1024 * 1024);
        var inline = await DispatchAsync(dispatcher, "storage.getPreview",
            new { volumeId = "local-test", path = "/big.jpg", inline = true });
        Assert.Equal(FilePreviewKind.Unsupported, Assert.IsType<FilePreviewDto>(inline.Result).Kind);
        var quickLook = await DispatchAsync(dispatcher, "storage.getPreview",
            new { volumeId = "local-test", path = "/big.jpg" });
        Assert.NotNull(Assert.IsType<FilePreviewDto>(quickLook.Result).StreamId);
    }

    private sealed class WaitingEncoder : IThumbnailEncoder
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ThumbnailDto? Encode(Stream source, int maxEdge, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    [Fact]
    public async Task CancelPreview_StopsAnInFlightThumbnailAndRemovesItsRequestId()
    {
        var encoder = new WaitingEncoder();
        var (_, _, dispatcher, _) = CreateHarness(encoder);
        using var _ = dispatcher;
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "small.png"), [1, 2, 3]);
        var requestId = Guid.NewGuid();
        var work = DispatchAsync(dispatcher, "storage.getThumbnail",
            new { volumeId = "local-test", path = "/small.png", requestId });
        await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await DispatchAsync(dispatcher, "storage.cancelPreview", new { requestId });
        Assert.Equal(RpcErrorCodes.Cancelled, (await work).Error?.Code);
        var again = await DispatchAsync(dispatcher, "storage.cancelPreview", new { requestId });
        Assert.False(JsonSerializer.SerializeToElement(again.Result).GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task GetPreview_ReadsUtf8CodeFileWithLanguageAndEncoding()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        var content = "export const greeting = '你好，Filer！';\n";
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "hello.ts"), content, new UTF8Encoding(false));

        var response = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = "/hello.ts",
        });

        Assert.Null(response.Error);
        var preview = Assert.IsType<FilePreviewDto>(response.Result);
        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.Equal("UTF-8", preview.Encoding);
        Assert.Equal("typescript", preview.Language);
        Assert.Equal(content, preview.TextContent);
        Assert.False(preview.Truncated);
        Assert.Equal(Encoding.UTF8.GetByteCount(content), preview.BytesRead);
    }

    [Fact]
    public async Task GetPreview_DetectsGbkEncodingWithoutBom()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        var content = "项目计划：本地磁盘 QuickLook 预览与 GBK 编码自动识别。";
        var gbkBytes = Encoding.GetEncoding(936).GetBytes(content);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "notes.txt"), gbkBytes);

        var response = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = "/notes.txt",
        });

        Assert.Null(response.Error);
        var preview = Assert.IsType<FilePreviewDto>(response.Result);
        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.Equal("GBK", preview.Encoding);
        Assert.Equal(content, preview.TextContent);
        Assert.False(preview.Truncated);
    }

    [Fact]
    public async Task GetPreview_DetectsUtf8AndUtf16Boms()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        var text = "BOM 编码测试 123";
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "utf8bom.txt"), text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "utf16le.txt"), text, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "utf16be.txt"), text, new UnicodeEncoding(bigEndian: true, byteOrderMark: true));

        var utf8Bom = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/utf8bom.txt" })).Result);
        Assert.Equal("UTF-8 (BOM)", utf8Bom.Encoding);
        Assert.Equal(text, utf8Bom.TextContent);

        var utf16Le = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/utf16le.txt" })).Result);
        Assert.Equal("UTF-16 LE", utf16Le.Encoding);
        Assert.Equal(text, utf16Le.TextContent);

        var utf16Be = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/utf16be.txt" })).Result);
        Assert.Equal("UTF-16 BE", utf16Be.Encoding);
        Assert.Equal(text, utf16Be.TextContent);
    }

    [Fact]
    public async Task GetPreview_TruncatesLargeUtf8TextCleanlyAtByteLimit()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        // Repeating 3-byte UTF-8 Chinese characters so a 1024-byte limit splits mid-character (1024 % 3 == 1).
        var text = string.Concat(Enumerable.Repeat("中", 600));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "large.log"), text, new UTF8Encoding(false));

        var response = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = "/large.log",
            maxTextBytes = 1024,
        });

        Assert.Null(response.Error);
        var preview = Assert.IsType<FilePreviewDto>(response.Result);
        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.Equal("UTF-8", preview.Encoding);
        Assert.True(preview.Truncated);
        Assert.Equal(1024, preview.BytesRead);
        Assert.DoesNotContain('\uFFFD', preview.TextContent!);
        Assert.Equal(1024 / 3, preview.TextContent!.Length);
    }

    [Fact]
    public async Task GetPreview_HandlesEmptyTextBinaryAndKnownNonPreviewableFormats()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "empty.txt"), Array.Empty<byte>());
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "blob.dat"), [0x89, 0x50, 0x4E, 0x00, 0x01, 0x02, 0x00]);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "manual.pdf"), Encoding.ASCII.GetBytes("%PDF-1.7\n"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "subdir"));

        var empty = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/empty.txt" })).Result);
        Assert.Equal(FilePreviewKind.Text, empty.Kind);
        Assert.Equal(string.Empty, empty.TextContent);
        Assert.Equal("UTF-8", empty.Encoding);

        var binary = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/blob.dat" })).Result);
        Assert.Equal(FilePreviewKind.Unsupported, binary.Kind);

        var pdf = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/manual.pdf" })).Result);
        Assert.Equal(FilePreviewKind.Unsupported, pdf.Kind);
        Assert.Equal("application/pdf", pdf.MimeType);

        var dir = Assert.IsType<FilePreviewDto>((await DispatchAsync(dispatcher, "storage.getPreview", new { volumeId = "local-test", path = "/subdir" })).Result);
        Assert.Equal(FilePreviewKind.Unsupported, dir.Kind);
    }

    [Fact]
    public async Task GetPreview_StreamsMediaOverLoopbackWithRangeHeadUnicodeNameAndRelease()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;
        await using var server = new LoopbackBridgeServer(dispatcher);
        server.Start();

        var mediaBytes = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        var fileName = "测试高清图片.png";
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, fileName), mediaBytes);

        var previewResp = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = $"/{fileName}",
        });

        Assert.Null(previewResp.Error);
        var preview = Assert.IsType<FilePreviewDto>(previewResp.Result);
        Assert.Equal(FilePreviewKind.Image, preview.Kind);
        Assert.Equal("image/png", preview.MimeType);
        Assert.False(string.IsNullOrWhiteSpace(preview.StreamId));

        using var http = new HttpClient { BaseAddress = server.BaseUri };
        var streamUrl = $"/stream/{preview.StreamId}?token={Uri.EscapeDataString(server.AuthToken)}";

        // Full GET with Unicode filename must succeed without header encoding errors.
        var fullResp = await http.GetAsync(streamUrl);
        Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
        Assert.Equal("image/png", fullResp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", fullResp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(mediaBytes, await fullResp.Content.ReadAsByteArrayAsync());

        // HEAD request should return headers without body.
        using var headReq = new HttpRequestMessage(HttpMethod.Head, streamUrl);
        var headResp = await http.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Equal(mediaBytes.Length, headResp.Content.Headers.ContentLength);
        Assert.Empty(await headResp.Content.ReadAsByteArrayAsync());

        // Range request should return 206 Partial Content.
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, streamUrl);
        rangeReq.Headers.Range = new RangeHeaderValue(10, 19);
        var rangeResp = await http.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal(mediaBytes[10..20], await rangeResp.Content.ReadAsByteArrayAsync());

        // Releasing preview unregisters stream so subsequent requests return 404.
        var releaseResp = await DispatchAsync(dispatcher, "storage.releasePreview", new
        {
            streamId = preview.StreamId,
        });
        Assert.Null(releaseResp.Error);

        var afterRelease = await http.GetAsync(streamUrl);
        Assert.Equal(HttpStatusCode.NotFound, afterRelease.StatusCode);
    }

    [Fact]
    public async Task GetPreview_TruncatesUtf16SurrogatePairsCleanlyWithoutReplacementChar()
    {
        var (_, _, dispatcher, _) = CreateHarness();
        using var _ = dispatcher;

        // 2-byte BOM + 510 'A' chars (1020 bytes) + 1 emoji (4 bytes, high surrogate at 1022..1023, low surrogate at 1024..1025).
        // Truncating at 1024 bytes keeps the high surrogate unless trimmed!
        var text = new string('A', 510) + "😀" + "tail";
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "emoji_le.txt"), text, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "emoji_be.txt"), text, new UnicodeEncoding(bigEndian: true, byteOrderMark: true));

        var leResp = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = "/emoji_le.txt",
            maxTextBytes = 1024,
        });
        var lePreview = Assert.IsType<FilePreviewDto>(leResp.Result);
        Assert.Equal("UTF-16 LE", lePreview.Encoding);
        Assert.True(lePreview.Truncated);
        Assert.DoesNotContain('\uFFFD', lePreview.TextContent!);
        Assert.Equal(new string('A', 510), lePreview.TextContent);

        var beResp = await DispatchAsync(dispatcher, "storage.getPreview", new
        {
            volumeId = "local-test",
            path = "/emoji_be.txt",
            maxTextBytes = 1024,
        });
        var bePreview = Assert.IsType<FilePreviewDto>(beResp.Result);
        Assert.Equal("UTF-16 BE", bePreview.Encoding);
        Assert.True(bePreview.Truncated);
        Assert.DoesNotContain('\uFFFD', bePreview.TextContent!);
        Assert.Equal(new string('A', 510), bePreview.TextContent);
    }

    [Fact]
    public void StreamContentRegistry_EvictsOldestEntriesAndCleansUpOnUnregister()
    {
        var registry = new StreamContentRegistry(maxEntries: 2);
        var descriptor = new StreamContentDescriptor("text/plain", 0, "a.txt", _ => Task.FromResult<Stream>(Stream.Null));

        // Sequential register + unregister should never accumulate stale entries.
        for (var i = 0; i < 100; i++)
        {
            var transientId = registry.Register(descriptor);
            Assert.True(registry.Unregister(transientId));
            Assert.Equal(0, registry.Count);
        }

        var id1 = registry.Register(descriptor);
        var id2 = registry.Register(descriptor);
        var id3 = registry.Register(descriptor);

        Assert.Equal(2, registry.Count);
        Assert.False(registry.TryGet(id1, out _));
        Assert.True(registry.TryGet(id2, out _));
        Assert.True(registry.TryGet(id3, out _));
    }

    [Fact]
    public async Task ShellRpcs_OpenRevealAndResolveNativePath_DelegateToShellOperations()
    {
        var (_, provider, dispatcher, shell) = CreateHarness();
        using var _ = dispatcher;

        var filePath = Path.Combine(_tempRoot, "report.pdf");
        await File.WriteAllTextAsync(filePath, "dummy");

        var openResp = await DispatchAsync(dispatcher, "storage.openWithDefaultApp", new
        {
            volumeId = "local-test",
            path = "/report.pdf",
        });
        Assert.Null(openResp.Error);
        Assert.Equal([provider.ToNativePath("/report.pdf")], shell.OpenedPaths);

        var revealResp = await DispatchAsync(dispatcher, "storage.revealInExplorer", new
        {
            volumeId = "local-test",
            path = "/report.pdf",
        });
        Assert.Null(revealResp.Error);
        Assert.Equal([provider.ToNativePath("/report.pdf")], shell.RevealedPaths);

        var resolveResp = await DispatchAsync(dispatcher, "storage.resolveNativePath", new
        {
            volumeId = "local-test",
            path = "/report.pdf",
        });
        Assert.Null(resolveResp.Error);
        var resolvedJson = JsonSerializer.SerializeToElement(resolveResp.Result, BridgeJsonOptions.Default);
        Assert.Equal(provider.ToNativePath("/report.pdf"), resolvedJson.GetProperty("nativePath").GetString());
    }

    [Fact]
    public async Task ExplorerDirectoryRpc_OpensTheExactFolder_AndDoesNotRecreateMissingDirectories()
    {
        var (_, provider, dispatcher, shell) = CreateHarness();
        using var _ = dispatcher;
        const string method = "storage.openDirectoryInExplorer";
        Task<RpcResponse> Open(string path) =>
            DispatchAsync(dispatcher, method, new { volumeId = provider.VolumeId, path, nativePath = "ignored" });

        var folder = Directory.CreateDirectory(Path.Combine(_tempRoot, "My Files", "文档"));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "report.txt"), "test");
        Assert.Null((await Open("/")).Error);
        Assert.Null((await Open("/My Files/文档")).Error);
        Assert.Equal([provider.RootNativePath, folder.FullName], shell.OpenedDirectories);
        Assert.Empty(shell.RevealedPaths);
        Assert.Empty(shell.OpenedPaths);

        folder.Delete();
        Assert.Equal(RpcErrorCodes.PathNotFound, (await Open("/My Files/文档")).Error?.Code);
        Assert.False(Directory.Exists(folder.FullName));
        Assert.Equal(RpcErrorCodes.PathNotFound, (await Open("/report.txt")).Error?.Code);
        Assert.Equal(RpcErrorCodes.InvalidParams, (await Open("/../outside")).Error?.Code);
        Assert.Equal(2, shell.OpenedDirectories.Count);
    }

    [Fact]
    public void BuildExplorerRevealArguments_FormatsFilesAndDriveRootsProperly()
    {
        Assert.Equal(
            "/select,\"C:\\Users\\Alice\\My Report.pdf\"",
            WindowsShellFileOperations.BuildExplorerRevealArguments(@"C:\Users\Alice\My Report.pdf"));

        Assert.Equal(
            "\"C:\\\"",
            WindowsShellFileOperations.BuildExplorerRevealArguments(@"C:\"));
    }

    private static Task<RpcResponse> DispatchAsync(BridgeDispatcher dispatcher, string method, object? parameters)
    {
        JsonElement? element = parameters is null
            ? null
            : JsonSerializer.SerializeToElement(parameters, BridgeJsonOptions.Default);

        return dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement(Guid.NewGuid().ToString("N")),
            Method = method,
            Params = element,
        });
    }

    private sealed class RecordingShellOperations : ILocalShellFileOperations
    {
        public bool SupportsRecycleBin => false;
        public List<string> OpenedPaths { get; } = new();
        public List<string> RevealedPaths { get; } = new();
        public List<string> OpenedDirectories { get; } = new();

        public void MoveToRecycleBin(string nativePath) => throw new NotSupportedException();
        public void DeletePermanently(string nativePath, bool recursive) => throw new NotSupportedException();
        public RecycleBinInfoDto GetRecycleBinInfo() => new() { Supported = false };
        public void OpenRecycleBin() => throw new NotSupportedException();
        public void EmptyRecycleBin() => throw new NotSupportedException();

        public void OpenWithDefaultApp(string nativePath) => OpenedPaths.Add(nativePath);
        public void RevealInExplorer(string nativePath) => RevealedPaths.Add(nativePath);
        public void OpenDirectory(string nativePath) => OpenedDirectories.Add(nativePath);
    }
}
