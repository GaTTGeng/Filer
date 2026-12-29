using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Filer.Host.Storage.Local;
using Filer.Host.Transfer;
using Xunit;

namespace Filer.Host.Tests;

public sealed class WebDavCloudStorageTests : IDisposable
{
    private readonly string _tempDir;

    public WebDavCloudStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"filer-webdav-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData(0x71ff, false, "admin", "/", ManagedDavWriteAccess.ReadOnly)]
    [InlineData(0x71ff, true, "admin", "/", ManagedDavWriteAccess.UploadOnly)]
    [InlineData(0x71ff, true, "admin", "/other", ManagedDavWriteAccess.ReadOnly)]
    [InlineData(0x01ff, true, "admin", "/", ManagedDavWriteAccess.ReadOnly)]
    [InlineData(0x71ff, true, "guest", "/", ManagedDavWriteAccess.Unverified)]
    [InlineData(0x73ff, false, "admin", "/", ManagedDavWriteAccess.Manage)]
    [InlineData(0x0200, false, "admin", "/", ManagedDavWriteAccess.ReadOnly)]
    public void ManagedAccountPermissions_AreNotInferredFromThePreset(
        int permission, bool grant, string username, string basePath, ManagedDavWriteAccess expected)
    {
        var account = JsonSerializer.SerializeToElement(new { username, permission, role = 2, disabled = false, base_path = basePath });
        Assert.Equal(expected, CloudWebDavGatewayService.ClassifyDavAccess(account, grant));
        Assert.Equal(ManagedDavWriteAccess.Unverified, CloudWebDavGatewayService.ClassifyDavAccess(default, grant));
    }

    [Theory]
    [InlineData(ManagedDavWriteAccess.Unverified, false)]
    [InlineData(ManagedDavWriteAccess.ReadOnly, false)]
    [InlineData(ManagedDavWriteAccess.UploadOnly, false)]
    [InlineData(ManagedDavWriteAccess.Manage, true)]
    public async Task RestrictedManagedMount_RejectsDisallowedVerbsBeforeMutation(ManagedDavWriteAccess access, bool mountReadOnly)
    {
        await using var server = new InMemoryWebDavMockServer();
        var config = new CloudMountConfigDto { Endpoint = server.BaseUrl, ReadOnly = mountReadOnly };
        using var client = new WebDavClient("managed", config, new CloudCredentialPayload());
        using var provider = new WebDavStorageProvider("managed", "Managed", CloudWebDavGatewayService.ManagedCredentialKey,
            config, client, 0, 0, managedAccess: access);
        var canUpload = access == ManagedDavWriteAccess.UploadOnly && !mountReadOnly;
        var dto = provider.ToVolumeDtoSnapshot();
        Assert.Equal(!canUpload, dto.ReadOnly);
        Assert.Equal(canUpload, provider.Capabilities.SupportsStreamingWrite);
        Assert.Equal(mountReadOnly ? ManagedDavWriteAccess.ReadOnly : access, provider.Capabilities.ManagedDavAccess);
        var error = canUpload ? StorageErrorCode.PermissionDenied : StorageErrorCode.ReadOnlyVolume;
        Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(() => provider.MoveAsync("/a", "/b"))).ErrorCode);
        Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(() => provider.CopyAsync("/a", "/b"))).ErrorCode);
        Assert.Equal(error, (await Assert.ThrowsAsync<StorageException>(() => provider.DeleteAsync("/a"))).ErrorCode);
        if (canUpload)
        {
            await provider.CreateDirectoryAsync("/created");
            await provider.CreateFileAsync("/created/item");
        }
        else
        {
            await Assert.ThrowsAsync<StorageException>(() => provider.CreateDirectoryAsync("/created"));
            await Assert.ThrowsAsync<StorageException>(() => provider.CreateFileAsync("/created/item"));
        }
    }

    [Fact]
    public async Task WebDavStorageProvider_Crud_Browse_ChineseNames_Move_Copy_Delete_EndToEnd()
    {
        await using var server = new InMemoryWebDavMockServer(requiredBasicAuth: ("alice", "secret123"));
        server.SeedDirectory("/文档");
        server.SeedFile("/文档/说明.txt", Encoding.UTF8.GetBytes("你好，Filer WebDAV！"));

        var registry = new StorageRegistry();
        var configStore = AppConfigStore.CreateInMemory();
        using var manager = new CloudVolumeManager(registry, configStore);

        var volume = await manager.MountAsync(new CloudMountRequest
        {
            DisplayName = "测试云盘",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
                Account = "alice",
                SyncMode = "直连挂载",
            },
            Credentials = new CloudCredentialsInputDto
            {
                Username = "alice",
                Password = "secret123",
            },
        });

        Assert.Equal(StorageCategory.Cloud, volume.Category);
        Assert.True(volume.Mounted);
        Assert.Equal("测试云盘", volume.Name);
        Assert.True(volume.TotalBytes > 0);

        // List root & Chinese subdirectory
        var rootListing = await registry.ListDirectoryAsync(StorageAddress.Create(volume.Id, "/"));
        Assert.Contains(rootListing.Entries, e => e.Name == "文档" && e.Kind == FileKind.Folder);

        var docListing = await registry.ListDirectoryAsync(StorageAddress.Create(volume.Id, "/文档"));
        var noteNode = Assert.Single(docListing.Entries);
        Assert.Equal("说明.txt", noteNode.Name);
        Assert.Equal("仅云端", noteNode.CloudStatus);
        Assert.False(string.IsNullOrWhiteSpace(noteNode.Etag));

        // Create nested directory with CreateParents
        var createdDir = await registry.CreateDirectoryAsync(
            StorageAddress.Create(volume.Id, "/项目/2026/报告"),
            new CreateDirectoryOptions { CreateParents = true });
        Assert.Equal(FileKind.Folder, createdDir.Kind);

        // Templates are uploaded with their exact content length, not a zero-length placeholder.
        var templatePath = StorageAddress.Create(volume.Id, "/项目/2026/报告/新建数据.json");
        var template = new CreateFileOptions { TemplateId = "json" };
        var node = await registry.CreateFileAsync(templatePath, template);
        Assert.Equal(3, node.SizeBytes);
        await using (var readTemplate = await registry.OpenReadAsync(templatePath))
        using (var reader = new StreamReader(readTemplate))
        {
            Assert.Equal("{}\n", await reader.ReadToEndAsync());
        }
        var conflict = await Assert.ThrowsAsync<StorageException>(() => registry.CreateFileAsync(templatePath, template));
        Assert.Equal(StorageErrorCode.AlreadyExists, conflict.ErrorCode);

        // Create file & write via OpenWriteAsync
        await using (var writeStream = await registry.OpenWriteAsync(
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary.md"),
            new WriteFileOptions { Overwrite = true }))
        {
            var data = Encoding.UTF8.GetBytes("# Report\nHello WebDAV");
            await writeStream.WriteAsync(data);
        }

        // Read back via OpenReadAsync
        await using (var readStream = await registry.OpenReadAsync(StorageAddress.Create(volume.Id, "/项目/2026/报告/summary.md")))
        using (var reader = new StreamReader(readStream, Encoding.UTF8))
        {
            Assert.Equal("# Report\nHello WebDAV", await reader.ReadToEndAsync());
        }

        // Copy & Move with conflict resolution
        var copied = await registry.CopyAsync(
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary.md"),
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary-copy.md"));
        Assert.Equal("summary-copy.md", copied.Name);

        var keepBoth = await registry.CopyAsync(
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary.md"),
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary-copy.md"),
            ConflictResolution.KeepBoth);
        Assert.Equal("summary-copy (1).md", keepBoth.Name);

        var moved = await registry.MoveAsync(
            StorageAddress.Create(volume.Id, "/项目/2026/报告/summary-copy.md"),
            StorageAddress.Create(volume.Id, "/文档/renamed.md"));
        Assert.Equal("/文档/renamed.md", moved.Path);

        // Delete file & verify PathNotFound
        await registry.DeleteAsync(StorageAddress.Create(volume.Id, "/文档/renamed.md"));
        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            registry.GetNodeAsync(StorageAddress.Create(volume.Id, "/文档/renamed.md")));
        Assert.Equal(StorageErrorCode.PathNotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task WebDavStorageProvider_BoundedPreview_UsesHttpRangeAndDetectsTruncation()
    {
        await using var server = new InMemoryWebDavMockServer();
        var largeText = new string('A', 4096) + "TAIL_MARKER";
        server.SeedFile("/big.log", Encoding.UTF8.GetBytes(largeText));

        var registry = new StorageRegistry();
        var configStore = AppConfigStore.CreateInMemory();
        using var manager = new CloudVolumeManager(registry, configStore);

        var volume = await manager.MountAsync(new CloudMountRequest
        {
            DisplayName = "PreviewDav",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
            },
        });

        var previewService = new FilePreviewService(registry, new StreamContentRegistry());
        var preview = await previewService.GetPreviewAsync(
            StorageAddress.Create(volume.Id, "/big.log"),
            maxTextBytes: 1024);

        Assert.Equal(FilePreviewKind.Text, preview.Kind);
        Assert.True(preview.Truncated);
        Assert.Equal(1024, preview.BytesRead);
        Assert.Equal(new string('A', 1024), preview.TextContent);
        Assert.True(server.SawRangeRequest);
    }

    [Fact]
    public async Task TransferManager_LocalToWebDav_And_WebDavToLocal_CopyAndMove_EndToEnd()
    {
        await using var server = new InMemoryWebDavMockServer();
        var localRoot = Path.Combine(_tempDir, "local-vol");
        Directory.CreateDirectory(localRoot);
        var payload = new byte[128 * 1024];
        Random.Shared.NextBytes(payload);
        await File.WriteAllBytesAsync(Path.Combine(localRoot, "sample.bin"), payload);

        var registry = new StorageRegistry();
        registry.Register(new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = "vol-local-test",
            Name = "LocalTest",
            RootNativePath = localRoot,
            FileSystem = "NTFS",
            DriveType = LocalDriveType.Fixed,
            TotalBytes = 10L * 1024 * 1024 * 1024,
            FreeBytes = 5L * 1024 * 1024 * 1024,
            IsReady = true,
            IsReadOnly = false,
        }));

        var configStore = AppConfigStore.CreateInMemory();
        using var cloudManager = new CloudVolumeManager(registry, configStore);
        var cloudVol = await cloudManager.MountAsync(new CloudMountRequest
        {
            DisplayName = "TransferDav",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
            },
        });

        using var transferManager = new TransferManager(registry);

        // 1. Local -> WebDAV upload
        var uploadTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create("vol-local-test", "/sample.bin"),
            Destination = StorageAddress.Create(cloudVol.Id, "/uploaded.bin"),
            Operation = TransferOperationKind.Copy,
        });
        var completedUpload = await WaitForTransferTerminalAsync(transferManager, uploadTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, completedUpload.Status);
        Assert.Contains("上传", completedUpload.ProtocolHint);

        // 2. WebDAV -> Local download
        var downloadTask = await transferManager.EnqueueAsync(new TransferEnqueueRequest
        {
            Source = StorageAddress.Create(cloudVol.Id, "/uploaded.bin"),
            Destination = StorageAddress.Create("vol-local-test", "/downloaded.bin"),
            Operation = TransferOperationKind.Copy,
        });
        var completedDownload = await WaitForTransferTerminalAsync(transferManager, downloadTask.Id);
        Assert.Equal(TransferTaskStatus.Completed, completedDownload.Status);
        Assert.Contains("下载", completedDownload.ProtocolHint);

        var downloadedBytes = await File.ReadAllBytesAsync(Path.Combine(localRoot, "downloaded.bin"));
        Assert.Equal(payload, downloadedBytes);
    }

    [Fact]
    public async Task BridgeDispatcher_WebLoginCapture_EncryptsSecretsAndMountsWithCookieAndToken_AndReconnects()
    {
        const string expectedToken = "eyJhbGciOiJIUzI1NiJ9.mock-alist-jwt-token";
        const string expectedCookie = "BDUSS=secret-bduss-value; STOKEN=secret-stoken";

        await using var server = new InMemoryWebDavMockServer(
            requiredBearerToken: expectedToken,
            requiredCookieSubstring: "BDUSS=secret-bduss-value");
        server.SeedFile("/welcome.txt", Encoding.UTF8.GetBytes("hello from web-login cloud"));

        var configPath = Path.Combine(_tempDir, "config.json");
        var configStore = new AppConfigStore(configPath, new Base64TestSecretProtector());
        var fakeBroker = new FakeWebLoginBroker(new WebLoginCaptureOutput
        {
            Cancelled = false,
            FinalUrl = "https://pan.baidu.com/disk/main",
            AccountHint = "tester@baidu",
            BearerToken = expectedToken,
            CookieHeader = expectedCookie,
            CookieCount = 2,
            Message = "登录成功",
        });

        using var dispatcher = new BridgeDispatcher(
            appConfigStore: configStore,
            webLoginBroker: fakeBroker);

        // 1. Fetch presets
        var presetsResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("1"),
            Method = "cloud.getPresets",
        });
        Assert.Null(presetsResp.Error);

        // 2. Run in-app web login capture via RPC
        var loginResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("2"),
            Method = "cloud.webLogin.start",
            Params = JsonSerializer.SerializeToElement(new
            {
                presetId = "baidu",
                loginUrl = "https://pan.baidu.com/",
                targetEndpoint = server.BaseUrl,
            }),
        });
        Assert.Null(loginResp.Error);
        var loginResult = Assert.IsType<CloudWebLoginResult>(loginResp.Result);
        Assert.True(loginResult.Captured);
        Assert.True(loginResult.HasBearerToken);
        Assert.True(loginResult.HasCookie);
        Assert.False(string.IsNullOrWhiteSpace(loginResult.CredentialKey));

        // Ensure plaintext secrets are NEVER written to config.json on disk.
        var rawConfigOnDisk = await File.ReadAllTextAsync(configPath);
        Assert.DoesNotContain(expectedToken, rawConfigOnDisk);
        Assert.DoesNotContain("secret-bduss-value", rawConfigOnDisk);

        // 3. Test connection using ONLY the DPAPI credentialKey
        var testResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("3"),
            Method = "cloud.testConnection",
            Params = JsonSerializer.SerializeToElement(new
            {
                config = new
                {
                    provider = "WebDAV",
                    endpoint = server.BaseUrl,
                    bucketOrRoot = "/",
                },
                credentialKey = loginResult.CredentialKey,
            }),
        });
        Assert.Null(testResp.Error);
        var testResult = Assert.IsType<CloudTestConnectionResult>(testResp.Result);
        Assert.True(testResult.Reachable);

        // 4. Mount using ONLY credentialKey
        var mountResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("4"),
            Method = "cloud.mount",
            Params = JsonSerializer.SerializeToElement(new
            {
                displayName = "百度网盘",
                config = new
                {
                    provider = "WebDAV",
                    endpoint = server.BaseUrl,
                    bucketOrRoot = "/",
                },
                credentialKey = loginResult.CredentialKey,
            }),
        });
        Assert.Null(mountResp.Error);
        var mountedVol = Assert.IsType<StorageVolumeDto>(mountResp.Result);
        Assert.Equal("百度网盘", mountedVol.Name);

        // 5. Unmount (keep saved) and reconnect seamlessly using persisted DPAPI credential
        var unmountResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("5"),
            Method = "cloud.unmount",
            Params = JsonSerializer.SerializeToElement(new { volumeId = mountedVol.Id, removeSaved = false }),
        });
        Assert.Null(unmountResp.Error);

        var reconnectResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("6"),
            Method = "cloud.reconnect",
            Params = JsonSerializer.SerializeToElement(new { volumeId = mountedVol.Id }),
        });
        Assert.Null(reconnectResp.Error);
        var reconnectedVol = Assert.IsType<StorageVolumeDto>(reconnectResp.Result);
        Assert.Equal(mountedVol.Id, reconnectedVol.Id);

        // 6. Unmount with removeSaved=true cleans up saved mount AND encrypted credential
        var removeResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("7"),
            Method = "cloud.unmount",
            Params = JsonSerializer.SerializeToElement(new { volumeId = mountedVol.Id, removeSaved = true }),
        });
        Assert.Null(removeResp.Error);
        Assert.Empty(configStore.GetSnapshot().SavedCloudMounts);
        Assert.False(configStore.HasCredential(loginResult.CredentialKey!));
    }

    [Fact]
    public async Task WebDavStorageProvider_NonRecursiveDelete_RejectsNonEmptyDirectory_AndAllowsRecursive()
    {
        await using var server = new InMemoryWebDavMockServer();
        server.SeedDirectory("/folder");
        server.SeedFile("/folder/keep.txt", Encoding.UTF8.GetBytes("do not delete"));

        var registry = new StorageRegistry();
        var configStore = AppConfigStore.CreateInMemory();
        using var manager = new CloudVolumeManager(registry, configStore);

        var volume = await manager.MountAsync(new CloudMountRequest
        {
            DisplayName = "DeleteDav",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
            },
        });

        // Non-recursive delete on non-empty directory must fail with DirectoryNotEmpty and preserve child file
        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            registry.DeleteAsync(
                StorageAddress.Create(volume.Id, "/folder"),
                new DeleteOptions { Recursive = false }));
        Assert.Equal(StorageErrorCode.DirectoryNotEmpty, ex.ErrorCode);

        var preserved = await registry.GetNodeAsync(StorageAddress.Create(volume.Id, "/folder/keep.txt"));
        Assert.Equal("keep.txt", preserved.Name);

        // Recursive delete succeeds
        await registry.DeleteAsync(
            StorageAddress.Create(volume.Id, "/folder"),
            new DeleteOptions { Recursive = true });
        var notFound = await Assert.ThrowsAsync<StorageException>(() =>
            registry.GetNodeAsync(StorageAddress.Create(volume.Id, "/folder")));
        Assert.Equal(StorageErrorCode.PathNotFound, notFound.ErrorCode);
    }

    [Fact]
    public async Task WebDavClient_RejectsHtml200Response_InsteadOfSynthesizingRoot()
    {
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/fake-dav/");
        listener.Start();

        var serveTask = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                var html = Encoding.UTF8.GetBytes("<!doctype html><html><body>Login Required</body></html>");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = html.Length;
                await ctx.Response.OutputStream.WriteAsync(html).ConfigureAwait(false);
                ctx.Response.Close();
            }
        });

        try
        {
            var registry = new StorageRegistry();
            var configStore = AppConfigStore.CreateInMemory();
            using var manager = new CloudVolumeManager(registry, configStore);

            var config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = $"http://127.0.0.1:{port}/fake-dav",
                BucketOrRoot = "/",
            };

            var testEx = await Assert.ThrowsAsync<StorageException>(() =>
                manager.TestConnectionAsync(new CloudTestConnectionRequest { Config = config }));
            Assert.Equal(StorageErrorCode.InvalidOperation, testEx.ErrorCode);

            var mountEx = await Assert.ThrowsAsync<StorageException>(() =>
                manager.MountAsync(new CloudMountRequest { DisplayName = "Fake", Config = config }));
            Assert.Equal(StorageErrorCode.InvalidOperation, mountEx.ErrorCode);
        }
        finally
        {
            listener.Stop();
            await serveTask;
        }
    }

    [Fact]
    public async Task CloudVolumeManager_StartWebLogin_RequiresConfiguredEndpoint_ForCustomEndpointPresets()
    {
        var registry = new StorageRegistry();
        var configStore = AppConfigStore.CreateInMemory();
        var fakeBroker = new FakeWebLoginBroker(new WebLoginCaptureOutput { Cancelled = false, BearerToken = "tok" });
        using var manager = new CloudVolumeManager(registry, configStore, webLoginBroker: fakeBroker);

        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            manager.StartWebLoginAsync(new CloudWebLoginRequest
            {
                PresetId = "webdav",
                LoginUrl = "https://dav.example.com/login",
                TargetEndpoint = "",
            }));
        Assert.Equal(StorageErrorCode.InvalidOperation, ex.ErrorCode);
    }

    [Fact]
    public async Task WebDavClient_MoveCopyDelete_PropagatesPerResource207Failures()
    {
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/dav/");
        listener.Start();

        var serveTask = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                var method = ctx.Request.HttpMethod.ToUpperInvariant();
                if (method is "MOVE" or "COPY" or "DELETE")
                {
                    const string xml =
                        """
                        <?xml version="1.0" encoding="utf-8"?>
                        <D:multistatus xmlns:D="DAV:">
                          <D:response>
                            <D:href>/dav/dir/locked.txt</D:href>
                            <D:status>HTTP/1.1 423 Locked</D:status>
                          </D:response>
                        </D:multistatus>
                        """;
                    var bytes = Encoding.UTF8.GetBytes(xml);
                    ctx.Response.StatusCode = 207;
                    ctx.Response.ContentType = "application/xml; charset=utf-8";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                else
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
            }
        });

        try
        {
            using var client = new WebDavClient(
                "vol-cloud-207",
                new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"http://127.0.0.1:{port}/dav",
                    BucketOrRoot = "/",
                },
                new CloudCredentialPayload());

            var moveEx = await Assert.ThrowsAsync<StorageException>(() =>
                client.MoveAsync("/dir", "/dir-moved", overwrite: true, isDirectory: true));
            Assert.Equal(StorageErrorCode.PermissionDenied, moveEx.ErrorCode);
            Assert.Contains("locked.txt", moveEx.Message);

            var copyEx = await Assert.ThrowsAsync<StorageException>(() =>
                client.CopyAsync("/dir", "/dir-copied", overwrite: true, isDirectory: true));
            Assert.Equal(StorageErrorCode.PermissionDenied, copyEx.ErrorCode);

            var deleteEx = await Assert.ThrowsAsync<StorageException>(() =>
                client.DeleteAsync("/dir", isDirectory: true));
            Assert.Equal(StorageErrorCode.PermissionDenied, deleteEx.ErrorCode);
        }
        finally
        {
            listener.Stop();
            await serveTask;
        }
    }

    [Fact]
    public async Task WebDavClient_EscapedBasePathPrefix_DoesNotExposeSelfAsChild()
    {
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/dav/My Files/");
        listener.Start();

        var serveTask = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                const string xml =
                    """
                    <?xml version="1.0" encoding="utf-8"?>
                    <D:multistatus xmlns:D="DAV:">
                      <D:response>
                        <D:href>/dav/My%20Files/</D:href>
                        <D:propstat>
                          <D:prop>
                            <D:resourcetype><D:collection/></D:resourcetype>
                          </D:prop>
                          <D:status>HTTP/1.1 200 OK</D:status>
                        </D:propstat>
                      </D:response>
                      <D:response>
                        <D:href>/dav/My%20Files/hello.txt</D:href>
                        <D:propstat>
                          <D:prop>
                            <D:resourcetype/>
                            <D:getcontentlength>5</D:getcontentlength>
                          </D:prop>
                          <D:status>HTTP/1.1 200 OK</D:status>
                        </D:propstat>
                      </D:response>
                    </D:multistatus>
                    """;
                var bytes = Encoding.UTF8.GetBytes(xml);
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                ctx.Response.Close();
            }
        });

        try
        {
            using var client = new WebDavClient(
                "vol-cloud-escaped",
                new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"http://127.0.0.1:{port}/dav/My%20Files/",
                    BucketOrRoot = "/",
                },
                new CloudCredentialPayload());

            var children = await client.ListDirectoryAsync("/");
            var child = Assert.Single(children);
            Assert.Equal("hello.txt", child.Name);
            Assert.Equal("/hello.txt", child.NormalizedRemotePath);
        }
        finally
        {
            listener.Stop();
            await serveTask;
        }
    }

    [Fact]
    public async Task WebDavClient_Propfind_Rejects403FailedResource_AndAllowsOptional404Propstat()
    {
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/dav-403/");
        listener.Prefixes.Add($"http://127.0.0.1:{port}/dav-ok/");
        listener.Start();

        var serveTask = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                var isForbidden = ctx.Request.Url!.AbsolutePath.StartsWith("/dav-403", StringComparison.OrdinalIgnoreCase);
                var xml = isForbidden
                    ? """
                      <?xml version="1.0" encoding="utf-8"?>
                      <D:multistatus xmlns:D="DAV:">
                        <D:response>
                          <D:href>/dav-403/</D:href>
                          <D:propstat>
                            <D:prop><D:resourcetype/></D:prop>
                            <D:status>HTTP/1.1 403 Forbidden</D:status>
                          </D:propstat>
                        </D:response>
                      </D:multistatus>
                      """
                    : """
                      <?xml version="1.0" encoding="utf-8"?>
                      <D:multistatus xmlns:D="DAV:">
                        <D:response>
                          <D:href>/dav-ok/</D:href>
                          <D:propstat>
                            <D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
                            <D:status>HTTP/1.1 200 OK</D:status>
                          </D:propstat>
                          <D:propstat>
                            <D:prop><D:quota-used-bytes/></D:prop>
                            <D:status>HTTP/1.1 404 Not Found</D:status>
                          </D:propstat>
                        </D:response>
                      </D:multistatus>
                      """;

                var bytes = Encoding.UTF8.GetBytes(xml);
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                ctx.Response.Close();
            }
        });

        try
        {
            using var forbiddenClient = new WebDavClient(
                "vol-403",
                new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"http://127.0.0.1:{port}/dav-403",
                    BucketOrRoot = "/",
                },
                new CloudCredentialPayload());

            var ex = await Assert.ThrowsAsync<StorageException>(() => forbiddenClient.ProbeRootAsync("/"));
            Assert.Equal(StorageErrorCode.PermissionDenied, ex.ErrorCode);

            using var okClient = new WebDavClient(
                "vol-ok",
                new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"http://127.0.0.1:{port}/dav-ok",
                    BucketOrRoot = "/",
                },
                new CloudCredentialPayload());

            var (self, _) = await okClient.ProbeRootAsync("/");
            Assert.True(self.IsCollection);
        }
        finally
        {
            listener.Stop();
            await serveTask;
        }
    }

    [Fact]
    public async Task CloudVolumeManager_StartWebLogin_DerivesNextcloudLoginUrlFromEndpoint()
    {
        Assert.Equal(
            "https://nas.myorg.com/nextcloud/login",
            CloudVolumeManager.DeriveLoginUrl(
                "nextcloud",
                "https://nas.myorg.com/nextcloud/remote.php/dav/files/alice"));
        Assert.Equal(
            "https://cloud.myorg.com:8443/login",
            CloudVolumeManager.DeriveLoginUrl(
                "nextcloud",
                "https://cloud.myorg.com:8443/remote.php/dav/files/alice"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"filer-cloud-nc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new StorageRegistry();
            var configStore = new AppConfigStore(
                Path.Combine(tempDir, "config.json"),
                new Base64TestSecretProtector());
            var broker = new FakeWebLoginBroker(new WebLoginCaptureOutput
            {
                Cancelled = false,
                CookieHeader = "nc_token=secret",
                CookieCount = 1,
                AccountHint = "alice",
            });
            using var manager = new CloudVolumeManager(registry, configStore, webLoginBroker: broker);

            var result = await manager.StartWebLoginAsync(new CloudWebLoginRequest
            {
                PresetId = "nextcloud",
                LoginUrl = string.Empty,
                TargetEndpoint = "https://nas.myorg.com/sub/remote.php/dav/files/bob",
            });

            Assert.True(result.Captured);
            Assert.NotNull(broker.LastRequest);
            Assert.Equal("https://nas.myorg.com/sub/login", broker.LastRequest!.LoginUrl);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CloudVolumeManager_PreservesCaseSensitiveEndpointPathsInVolumeId()
    {
        await using var server = new InMemoryWebDavMockServer();
        server.SeedDirectory("/Team");
        server.SeedDirectory("/team");
        server.SeedFile("/Team/upper.txt", Encoding.UTF8.GetBytes("upper"));
        server.SeedFile("/team/lower.txt", Encoding.UTF8.GetBytes("lower"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"filer-cloud-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new StorageRegistry();
            var configStore = new AppConfigStore(
                Path.Combine(tempDir, "config.json"),
                new Base64TestSecretProtector());
            using var manager = new CloudVolumeManager(registry, configStore);

            var upperVolume = await manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "Team Upper",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"{server.BaseUrl.TrimEnd('/')}/Team",
                    BucketOrRoot = "/",
                },
            });

            var lowerVolume = await manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "Team Lower",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = $"{server.BaseUrl.TrimEnd('/')}/team",
                    BucketOrRoot = "/",
                },
            });

            Assert.NotEqual(upperVolume.Id, lowerVolume.Id);
            Assert.True(registry.TryGetProvider(upperVolume.Id, out _));
            Assert.True(registry.TryGetProvider(lowerVolume.Id, out _));

            // Case-sensitive account usernames on the same endpoint must also get distinct volume IDs.
            var upperUserVol = await manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "User Alice",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                    Account = "Alice",
                },
            });

            var lowerUserVol = await manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "User alice",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                    Account = "alice",
                },
            });

            Assert.NotEqual(upperUserVol.Id, lowerUserVol.Id);
            Assert.True(registry.TryGetProvider(upperUserVol.Id, out _));
            Assert.True(registry.TryGetProvider(lowerUserVol.Id, out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CloudVolumeManager_RejectsUnsupportedOfflineMirrorSyncMode()
    {
        await using var server = new InMemoryWebDavMockServer();
        var tempDir = Path.Combine(Path.GetTempPath(), $"filer-cloud-offline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new StorageRegistry();
            var configStore = new AppConfigStore(
                Path.Combine(tempDir, "config.json"),
                new Base64TestSecretProtector());
            using var manager = new CloudVolumeManager(registry, configStore);

            var ex = await Assert.ThrowsAsync<StorageException>(() => manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "Offline Mirror Test",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                    SyncMode = "离线镜像",
                },
            }));

            Assert.Equal(StorageErrorCode.UnsupportedOperation, ex.ErrorCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CloudVolumeManager_FailedRemountWithBadPassword_PreservesExistingSavedCredential()
    {
        await using var server = new InMemoryWebDavMockServer(
            requiredBasicAuth: ("alice", "correct-password"));
        server.SeedFile("/hello.txt", Encoding.UTF8.GetBytes("ok"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"filer-cloud-preserve-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new StorageRegistry();
            var configStore = new AppConfigStore(
                Path.Combine(tempDir, "config.json"),
                new Base64TestSecretProtector());
            using var manager = new CloudVolumeManager(registry, configStore);

            // 1. Mount with valid password and persist
            var mounted = await manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "Protected DAV",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                },
                Credentials = new CloudCredentialsInputDto
                {
                    Username = "alice",
                    Password = "correct-password",
                },
            });

            // 2. Disconnect while keeping saved config and credential
            await manager.UnmountAsync(mounted.Id, removeSaved: false);

            // 3. Attempt to mount same endpoint + account with a wrong password (must fail)
            await Assert.ThrowsAsync<StorageException>(() => manager.MountAsync(new CloudMountRequest
            {
                DisplayName = "Protected DAV",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                },
                Credentials = new CloudCredentialsInputDto
                {
                    Username = "alice",
                    Password = "wrong-password",
                },
            }));

            // 4. Reconnect using the previously saved credential must still succeed
            var reconnected = await manager.ReconnectAsync(mounted.Id);
            Assert.Equal(mounted.Id, reconnected.Id);
            Assert.True(registry.TryGetProvider(mounted.Id, out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WebDavStorageProvider_MoveAndCopyOverwrite_RejectsFileDirectoryMismatch()
    {
        await using var server = new InMemoryWebDavMockServer();
        server.SeedFile("/source.txt", Encoding.UTF8.GetBytes("hello"));
        server.SeedDirectory("/target-dir");
        server.SeedFile("/target-dir/important.txt", Encoding.UTF8.GetBytes("must-survive"));

        var factory = new WebDavProviderFactory();
        var provider = await factory.CreateAndVerifyAsync(new CloudProviderMountContext
        {
            VolumeId = "vol-cloud-mismatch",
            DisplayName = "Mismatch Test",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
            },
            Credentials = new CloudCredentialPayload(),
        });

        try
        {
            var moveFileOntoDir = await Assert.ThrowsAsync<StorageException>(() =>
                provider.MoveAsync("/source.txt", "/target-dir", ConflictResolution.Overwrite));
            Assert.Equal(StorageErrorCode.IsADirectory, moveFileOntoDir.ErrorCode);

            var moveDirOntoFile = await Assert.ThrowsAsync<StorageException>(() =>
                provider.MoveAsync("/target-dir", "/source.txt", ConflictResolution.Overwrite));
            Assert.Equal(StorageErrorCode.NotADirectory, moveDirOntoFile.ErrorCode);

            var copyFileOntoDir = await Assert.ThrowsAsync<StorageException>(() =>
                provider.CopyAsync("/source.txt", "/target-dir", ConflictResolution.Overwrite));
            Assert.Equal(StorageErrorCode.IsADirectory, copyFileOntoDir.ErrorCode);

            var copyDirOntoFile = await Assert.ThrowsAsync<StorageException>(() =>
                provider.CopyAsync("/target-dir", "/source.txt", ConflictResolution.Overwrite));
            Assert.Equal(StorageErrorCode.NotADirectory, copyDirOntoFile.ErrorCode);

            // Verify existing directory contents were NOT erased
            var preserved = await provider.GetNodeAsync("/target-dir/important.txt");
            Assert.Equal("important.txt", preserved.Name);
        }
        finally
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    [Fact]
    public async Task WebDavClient_JianguoyunTruncatedListing_ThrowsUnsupportedOperation()
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="utf-8"?><D:multistatus xmlns:D="DAV:">""");
        sb.Append("""<D:response><D:href>/dav/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>""");
        for (var i = 0; i < 749; i++)
        {
            sb.Append($"""<D:response><D:href>/dav/file-{i}.txt</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>1</D:getcontentlength></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>""");
        }
        sb.Append("</D:multistatus>");
        var xml = sb.ToString();

        using var jianguoHttp = new HttpClient(new StaticXmlMessageHandler(xml));
        using var jianguoClient = new WebDavClient(
            "vol-jianguoyun",
            new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "https://dav.jianguoyun.com/dav",
                BucketOrRoot = "/",
            },
            new CloudCredentialPayload(),
            jianguoHttp);

        var ex = await Assert.ThrowsAsync<StorageException>(() => jianguoClient.ListDirectoryAsync("/"));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, ex.ErrorCode);

        using var genericHttp = new HttpClient(new StaticXmlMessageHandler(xml));
        using var genericClient = new WebDavClient(
            "vol-generic",
            new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "https://nas.example.com/dav",
                BucketOrRoot = "/",
            },
            new CloudCredentialPayload(),
            genericHttp);

        var children = await genericClient.ListDirectoryAsync("/");
        Assert.Equal(749, children.Count);
    }

    [Fact]
    public async Task WebDavStorageProvider_StrictListingAndNonRecursiveDelete_PropagateFailedChildMetadata()
    {
        const string xmlWithFailedChild =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/dir/</D:href>
                <D:propstat>
                  <D:prop>
                    <D:resourcetype><D:collection/></D:resourcetype>
                  </D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
                <D:propstat>
                  <D:prop>
                    <D:quota-available-bytes/>
                  </D:prop>
                  <D:status>HTTP/1.1 404 Not Found</D:status>
                </D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/dir/secret.txt</D:href>
                <D:status>HTTP/1.1 403 Forbidden</D:status>
              </D:response>
            </D:multistatus>
            """;

        var deleteCalled = false;
        using var http = new HttpClient(new DelegateHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Delete)
            {
                deleteCalled = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(xmlWithFailedChild, Encoding.UTF8, "application/xml"),
            };
        }));

        var factory = new WebDavProviderFactory();
        var provider = await factory.CreateAndVerifyAsync(new CloudProviderMountContext
        {
            VolumeId = "vol-strict-propfind",
            DisplayName = "Strict Propfind Test",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "https://dav.example.com/dav",
                BucketOrRoot = "/",
            },
            Credentials = new CloudCredentialPayload(),
            HttpClient = http,
        });

        try
        {
            // Non-strict browsing tolerates failed child metadata
            var lenient = await provider.ListDirectoryAsync("/dir", new ListDirectoryOptions { StrictAttributes = false });
            Assert.Empty(lenient.Entries);

            // Strict listing (used by TransferManager) must propagate the child failure
            var strictEx = await Assert.ThrowsAsync<StorageException>(() =>
                provider.ListDirectoryAsync("/dir", new ListDirectoryOptions { StrictAttributes = true }));
            Assert.Equal(StorageErrorCode.PermissionDenied, strictEx.ErrorCode);

            // Non-recursive delete must NOT treat the directory as empty and delete it
            var delEx = await Assert.ThrowsAsync<StorageException>(() =>
                provider.DeleteAsync("/dir", new DeleteOptions { Recursive = false }));
            Assert.Equal(StorageErrorCode.PermissionDenied, delEx.ErrorCode);
            Assert.False(deleteCalled);
        }
        finally
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    [Fact]
    public async Task WebDavStorageProvider_MissingContentLength_ReadsPreviewAndStreamsFullUpload()
    {
        const string payload = "hello unknown length";
        const string rootXml =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
              </D:response>
            </D:multistatus>
            """;
        const string fileXmlWithoutLength =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/unknown.txt</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype/></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
                <D:propstat>
                  <D:prop><D:getcontentlength/></D:prop>
                  <D:status>HTTP/1.1 404 Not Found</D:status>
                </D:propstat>
              </D:response>
            </D:multistatus>
            """;

        string? uploadedBody = null;
        long? uploadedContentLengthHeader = null;

        using var http = new HttpClient(new DelegateHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "text/plain"),
                };
            }

            if (req.Method == HttpMethod.Put)
            {
                uploadedContentLengthHeader = req.Content?.Headers.ContentLength;
                uploadedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            var isRoot = req.RequestUri!.AbsolutePath.TrimEnd('/') == "/dav";
            return new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(isRoot ? rootXml : fileXmlWithoutLength, Encoding.UTF8, "application/xml"),
            };
        }));

        var factory = new WebDavProviderFactory();
        var provider = Assert.IsType<WebDavStorageProvider>(await factory.CreateAndVerifyAsync(new CloudProviderMountContext
        {
            VolumeId = "vol-unknown-len",
            DisplayName = "Unknown Length Test",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "https://dav.example.com/dav",
                BucketOrRoot = "/",
            },
            Credentials = new CloudCredentialPayload(),
            HttpClient = http,
        }));

        try
        {
            // 1. Preview / bounded read must issue GET instead of treating missing getcontentlength as empty
            var (buf, len, truncated) = await provider.ReadBoundedAsync("/unknown.txt", 1024);
            Assert.False(truncated);
            Assert.Equal(payload, Encoding.UTF8.GetString(buf, 0, len));

            // 2. Non-seekable stream upload with ExpectedLength = 0 must NOT advertise Content-Length: 0
            await using var nonSeekable = new NonSeekableReadStream(Encoding.UTF8.GetBytes(payload));
            await provider.WriteFromStreamAsync(
                "/dest.txt",
                nonSeekable,
                new WriteFileOptions { Overwrite = true, ExpectedLength = 0 });

            Assert.Null(uploadedContentLengthHeader);
            Assert.Equal(payload, uploadedBody);
        }
        finally
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    [Fact]
    public async Task WebDavClient_CombinesMultiple2xxPropstats_AndUsesStableFallbackModifiedAt()
    {
        const string splitPropstatXml =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/folder-no-slash</D:href>
                <D:propstat>
                  <D:prop><D:displayname>folder-no-slash</D:displayname></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
                <D:propstat>
                  <D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
                <D:propstat>
                  <D:prop><D:quota-available-bytes/></D:prop>
                  <D:status>HTTP/1.1 404 Not Found</D:status>
                </D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/no-mtime.txt</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype/></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
                <D:propstat>
                  <D:prop>
                    <D:getcontentlength>12</D:getcontentlength>
                    <D:getetag>"v1-etag"</D:getetag>
                  </D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
              </D:response>
            </D:multistatus>
            """;

        Assert.True(WebDavClient.TryParseMultistatus(splitPropstatXml, "/dav", out var firstParse, out var firstFailures));
        Assert.Empty(firstFailures);
        Assert.Equal(2, firstParse.Count);

        var folder = firstParse.Single(e => e.Name == "folder-no-slash");
        Assert.True(folder.IsCollection);

        var file1 = firstParse.Single(e => e.Name == "no-mtime.txt");
        Assert.False(file1.IsCollection);
        Assert.True(file1.HasKnownSize);
        Assert.Equal(12, file1.SizeBytes);
        Assert.Equal("v1-etag", file1.Etag);
        Assert.Equal(DateTimeOffset.UnixEpoch, file1.ModifiedAt);

        await Task.Delay(20);
        Assert.True(WebDavClient.TryParseMultistatus(splitPropstatXml, "/dav", out var secondParse, out _));
        var file2 = secondParse.Single(e => e.Name == "no-mtime.txt");
        Assert.Equal(file1.ModifiedAt, file2.ModifiedAt);
    }

    [Fact]
    public async Task CloudVolumeManager_BrowserLoginWithoutAccountHint_ProducesDistinctVolumeIdsPerCredential()
    {
        await using var server = new InMemoryWebDavMockServer();
        var tempDir = Path.Combine(Path.GetTempPath(), $"filer-cloud-weblogin-ids-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var registry = new StorageRegistry();
            var configStore = new AppConfigStore(
                Path.Combine(tempDir, "config.json"),
                new Base64TestSecretProtector());

            var broker1 = new FakeWebLoginBroker(new WebLoginCaptureOutput
            {
                Cancelled = false,
                CookieHeader = "session=account-one",
                CookieCount = 1,
                AccountHint = null,
            });
            using var manager1 = new CloudVolumeManager(registry, configStore, webLoginBroker: broker1);
            var login1 = await manager1.StartWebLoginAsync(new CloudWebLoginRequest
            {
                PresetId = "jianguoyun",
                LoginUrl = "https://www.jianguoyun.com/d/login",
                TargetEndpoint = server.BaseUrl,
            });
            var vol1 = await manager1.MountAsync(new CloudMountRequest
            {
                DisplayName = "Account 1",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                },
                CredentialKey = login1.CredentialKey,
            });

            var broker2 = new FakeWebLoginBroker(new WebLoginCaptureOutput
            {
                Cancelled = false,
                CookieHeader = "session=account-two",
                CookieCount = 1,
                AccountHint = null,
            });
            using var manager2 = new CloudVolumeManager(registry, configStore, webLoginBroker: broker2);
            var login2 = await manager2.StartWebLoginAsync(new CloudWebLoginRequest
            {
                PresetId = "jianguoyun",
                LoginUrl = "https://www.jianguoyun.com/d/login",
                TargetEndpoint = server.BaseUrl,
            });
            var vol2 = await manager2.MountAsync(new CloudMountRequest
            {
                DisplayName = "Account 2",
                Config = new CloudMountConfigDto
                {
                    Provider = CloudProviderIds.WebDAV,
                    Endpoint = server.BaseUrl,
                    BucketOrRoot = "/",
                },
                CredentialKey = login2.CredentialKey,
            });

            Assert.NotEqual(vol1.Id, vol2.Id);
            Assert.True(registry.TryGetProvider(vol1.Id, out _));
            Assert.True(registry.TryGetProvider(vol2.Id, out _));
            Assert.Equal(2, configStore.GetSnapshot().SavedCloudMounts.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WebDavStorageProvider_OpenReadAsync_ReturnsSeekableRangeStream()
    {
        await using var server = new InMemoryWebDavMockServer();
        const string text = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        server.SeedFile("/media.mp4", Encoding.UTF8.GetBytes(text));

        var factory = new WebDavProviderFactory();
        var provider = await factory.CreateAndVerifyAsync(new CloudProviderMountContext
        {
            VolumeId = "vol-cloud-seek",
            DisplayName = "Seekable Cloud",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = server.BaseUrl,
                BucketOrRoot = "/",
            },
            Credentials = new CloudCredentialPayload(),
        });

        try
        {
            await using var stream = await provider.OpenReadAsync("/media.mp4");
            Assert.True(stream.CanSeek);
            Assert.Equal(text.Length, stream.Length);

            stream.Seek(10, SeekOrigin.Begin);
            var buf1 = new byte[6];
            var n1 = await stream.ReadAsync(buf1);
            Assert.Equal(6, n1);
            Assert.Equal("ABCDEF", Encoding.UTF8.GetString(buf1));
            Assert.True(server.SawRangeRequest);

            stream.Seek(-4, SeekOrigin.End);
            var buf2 = new byte[4];
            var n2 = await stream.ReadAsync(buf2);
            Assert.Equal(4, n2);
            Assert.Equal("WXYZ", Encoding.UTF8.GetString(buf2));
        }
        finally
        {
            if (provider is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    [Fact]
    public async Task WebDavClient_RejectsLiteralBackslashResourceNames_InsteadOfAliasing()
    {
        const string xmlWithBackslash =
            """
            <?xml version="1.0" encoding="utf-8"?>
            <D:multistatus xmlns:D="DAV:">
              <D:response>
                <D:href>/dav/</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/a%5Cb.txt</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype/><D:getcontentlength>5</D:getcontentlength></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
              </D:response>
              <D:response>
                <D:href>/dav/normal.txt</D:href>
                <D:propstat>
                  <D:prop><D:resourcetype/><D:getcontentlength>4</D:getcontentlength></D:prop>
                  <D:status>HTTP/1.1 200 OK</D:status>
                </D:propstat>
              </D:response>
            </D:multistatus>
            """;

        using var http = new HttpClient(new StaticXmlMessageHandler(xmlWithBackslash));
        using var client = new WebDavClient(
            "vol-backslash",
            new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "https://dav.example.com/dav",
                BucketOrRoot = "/",
            },
            new CloudCredentialPayload(),
            http);

        // Non-strict listing must NOT alias a\b.txt to /b.txt
        var lenient = await client.ListDirectoryAsync("/", strict: false);
        var onlyChild = Assert.Single(lenient);
        Assert.Equal("normal.txt", onlyChild.Name);

        // Strict listing must explicitly reject the unrepresentable resource name with InvalidPath
        var strictEx = await Assert.ThrowsAsync<StorageException>(() => client.ListDirectoryAsync("/", strict: true));
        Assert.Equal(StorageErrorCode.InvalidPath, strictEx.ErrorCode);
    }

    private sealed class NonSeekableReadStream : Stream
    {
        private readonly MemoryStream _inner;
        public NonSeekableReadStream(byte[] bytes) => _inner = new MemoryStream(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }

    private sealed class DelegateHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public DelegateHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    private sealed class StaticXmlMessageHandler : HttpMessageHandler
    {
        private readonly string _xml;

        public StaticXmlMessageHandler(string xml) => _xml = xml;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(_xml, Encoding.UTF8, "application/xml"),
            };
            return Task.FromResult(resp);
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<TransferTaskDto> WaitForTransferTerminalAsync(TransferManager manager, string taskId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var task = manager.GetTask(taskId);
            if (task.Status is TransferTaskStatus.Completed or TransferTaskStatus.Failed or TransferTaskStatus.Cancelled)
            {
                return task;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Transfer task '{taskId}' did not complete in time.");
    }

    private sealed class FakeWebLoginBroker : IWebLoginBroker
    {
        private readonly WebLoginCaptureOutput _output;

        public FakeWebLoginBroker(WebLoginCaptureOutput output)
        {
            _output = output;
        }

        public bool IsSupported => true;

        public CloudWebLoginRequest? LastRequest { get; private set; }

        public Task<WebLoginCaptureOutput> CaptureAsync(
            CloudWebLoginRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(_output);
        }
    }

    private sealed class Base64TestSecretProtector : ISecretProtector
    {
        public string Scheme => "test-obfuscated";

        public string Protect(string plaintext)
        {
            var bytes = Encoding.UTF8.GetBytes(plaintext);
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= 0x5A;
            }

            return Convert.ToBase64String(bytes);
        }

        public string Unprotect(string protectedData)
        {
            var bytes = Convert.FromBase64String(protectedData);
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= 0x5A;
            }

            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>
    /// Lightweight in-process RFC 4918 WebDAV server for integration testing without external dependencies.
    /// </summary>
    private sealed class InMemoryWebDavMockServer : IAsyncDisposable
    {
        private sealed class DavNode
        {
            public bool IsDir { get; init; }
            public byte[] Content { get; set; } = Array.Empty<byte>();
            public DateTimeOffset ModifiedAt { get; set; } = DateTimeOffset.UtcNow;
            public string Etag { get; set; } = Guid.NewGuid().ToString("N")[..12];
        }

        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;
        private readonly ConcurrentDictionary<string, DavNode> _nodes = new(StringComparer.Ordinal);
        private readonly (string User, string Pass)? _requiredBasicAuth;
        private readonly string? _requiredBearerToken;
        private readonly string? _requiredCookieSubstring;

        public string BaseUrl { get; }
        public bool SawRangeRequest { get; private set; }

        public InMemoryWebDavMockServer(
            (string User, string Pass)? requiredBasicAuth = null,
            string? requiredBearerToken = null,
            string? requiredCookieSubstring = null)
        {
            _requiredBasicAuth = requiredBasicAuth;
            _requiredBearerToken = requiredBearerToken;
            _requiredCookieSubstring = requiredCookieSubstring;

            _nodes["/"] = new DavNode { IsDir = true };

            var port = GetFreePort();
            BaseUrl = $"http://127.0.0.1:{port}/dav";
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/dav/");
            _listener.Start();
            _loopTask = Task.Run(() => ServeLoopAsync(_cts.Token));
        }

        public void SeedDirectory(string path)
        {
            _nodes[StoragePath.Normalize(path)] = new DavNode { IsDir = true };
        }

        public void SeedFile(string path, byte[] data)
        {
            var normalized = StoragePath.Normalize(path);
            var parent = StoragePath.GetParentPath(normalized);
            if (!string.IsNullOrEmpty(parent) && parent != "/")
            {
                SeedDirectory(parent);
            }

            _nodes[normalized] = new DavNode
            {
                IsDir = false,
                Content = data,
                ModifiedAt = DateTimeOffset.UtcNow,
                Etag = Convert.ToHexString(MD5.HashData(data)).ToLowerInvariant(),
            };
        }

        private async Task ServeLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                try
                {
                    await HandleRequestAsync(ctx).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        ctx.Response.StatusCode = 500;
                        ctx.Response.Close();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;

            if (!IsAuthorized(req))
            {
                resp.StatusCode = 401;
                resp.Close();
                return;
            }

            var relPath = ExtractRelativePath(req.Url!.AbsolutePath);
            var method = req.HttpMethod.ToUpperInvariant();

            switch (method)
            {
                case "PROPFIND":
                    await HandlePropfindAsync(req, resp, relPath).ConfigureAwait(false);
                    break;
                case "GET":
                    await HandleGetAsync(req, resp, relPath).ConfigureAwait(false);
                    break;
                case "PUT":
                    await HandlePutAsync(req, resp, relPath).ConfigureAwait(false);
                    break;
                case "MKCOL":
                    HandleMkcol(resp, relPath);
                    break;
                case "MOVE":
                    HandleMoveOrCopy(req, resp, relPath, isMove: true);
                    break;
                case "COPY":
                    HandleMoveOrCopy(req, resp, relPath, isMove: false);
                    break;
                case "DELETE":
                    HandleDelete(resp, relPath);
                    break;
                default:
                    resp.StatusCode = 405;
                    resp.Close();
                    break;
            }
        }

        private bool IsAuthorized(HttpListenerRequest req)
        {
            if (_requiredBasicAuth is { } basic)
            {
                var auth = req.Headers["Authorization"];
                var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{basic.User}:{basic.Pass}"));
                if (!string.Equals(auth, expected, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(_requiredBearerToken))
            {
                var auth = req.Headers["Authorization"];
                if (!string.Equals(auth, $"Bearer {_requiredBearerToken}", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(_requiredCookieSubstring))
            {
                var cookie = req.Headers["Cookie"] ?? string.Empty;
                if (!cookie.Contains(_requiredCookieSubstring, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private async Task HandlePropfindAsync(HttpListenerRequest req, HttpListenerResponse resp, string relPath)
        {
            if (!_nodes.TryGetValue(relPath, out var target))
            {
                resp.StatusCode = 404;
                resp.Close();
                return;
            }

            var depth = req.Headers["Depth"] ?? "1";
            XNamespace dav = "DAV:";
            var responses = new List<XElement> { BuildResponseElement(dav, relPath, target) };

            if (depth != "0" && target.IsDir)
            {
                foreach (var kv in _nodes.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (kv.Key == relPath) continue;
                    var parent = StoragePath.GetParentPath(kv.Key) ?? "/";
                    if (string.Equals(parent, relPath, StringComparison.Ordinal))
                    {
                        responses.Add(BuildResponseElement(dav, kv.Key, kv.Value));
                    }
                }
            }

            var doc = new XDocument(new XElement(dav + "multistatus", responses));
            var bytes = Encoding.UTF8.GetBytes(doc.ToString(SaveOptions.DisableFormatting));
            resp.StatusCode = 207;
            resp.ContentType = "application/xml; charset=utf-8";
            resp.Headers["DAV"] = "1, 2";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            resp.Close();
        }

        private static XElement BuildResponseElement(XNamespace dav, string relPath, DavNode node)
        {
            var encodedSegments = StoragePath.IsRoot(relPath)
                ? string.Empty
                : string.Join("/", StoragePath.GetSegments(relPath).Select(Uri.EscapeDataString));
            var href = StoragePath.IsRoot(relPath)
                ? "/dav/"
                : $"/dav/{encodedSegments}{(node.IsDir ? "/" : "")}";

            var prop = new XElement(dav + "prop",
                new XElement(dav + "displayname", StoragePath.IsRoot(relPath) ? "dav" : StoragePath.GetFileName(relPath)),
                new XElement(dav + "resourcetype", node.IsDir ? new XElement(dav + "collection") : null),
                new XElement(dav + "getlastmodified", node.ModifiedAt.UtcDateTime.ToString("R")),
                new XElement(dav + "creationdate", node.ModifiedAt.UtcDateTime.ToString("O")),
                new XElement(dav + "getetag", $"\"{node.Etag}\""));

            if (node.IsDir)
            {
                if (StoragePath.IsRoot(relPath))
                {
                    prop.Add(new XElement(dav + "quota-used-bytes", "1048576"));
                    prop.Add(new XElement(dav + "quota-available-bytes", "10737418240"));
                }
            }
            else
            {
                prop.Add(new XElement(dav + "getcontentlength", node.Content.Length));
            }

            return new XElement(dav + "response",
                new XElement(dav + "href", href),
                new XElement(dav + "propstat",
                    prop,
                    new XElement(dav + "status", "HTTP/1.1 200 OK")));
        }

        private async Task HandleGetAsync(HttpListenerRequest req, HttpListenerResponse resp, string relPath)
        {
            if (!_nodes.TryGetValue(relPath, out var node) || node.IsDir)
            {
                resp.StatusCode = 404;
                resp.Close();
                return;
            }

            var data = node.Content;
            var rangeHeader = req.Headers["Range"];
            if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                SawRangeRequest = true;
                var parts = rangeHeader["bytes=".Length..].Split('-', 2);
                var start = int.TryParse(parts[0], out var s) ? Math.Max(0, s) : 0;
                var end = parts.Length > 1 && int.TryParse(parts[1], out var e)
                    ? Math.Min(data.Length - 1, e)
                    : data.Length - 1;
                var len = Math.Max(0, end - start + 1);
                resp.StatusCode = 206;
                resp.ContentLength64 = len;
                if (len > 0)
                {
                    await resp.OutputStream.WriteAsync(data.AsMemory(start, len)).ConfigureAwait(false);
                }

                resp.Close();
                return;
            }

            resp.StatusCode = 200;
            resp.ContentLength64 = data.Length;
            await resp.OutputStream.WriteAsync(data).ConfigureAwait(false);
            resp.Close();
        }

        private async Task HandlePutAsync(HttpListenerRequest req, HttpListenerResponse resp, string relPath)
        {
            if (string.Equals(req.Headers["If-None-Match"], "*", StringComparison.Ordinal) &&
                _nodes.ContainsKey(relPath))
            {
                resp.StatusCode = 412;
                resp.Close();
                return;
            }

            using var ms = new MemoryStream();
            await req.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            var bytes = ms.ToArray();
            var existed = _nodes.ContainsKey(relPath);
            _nodes[relPath] = new DavNode
            {
                IsDir = false,
                Content = bytes,
                ModifiedAt = DateTimeOffset.UtcNow,
                Etag = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant(),
            };

            resp.StatusCode = existed ? 204 : 201;
            resp.Close();
        }

        private void HandleMkcol(HttpListenerResponse resp, string relPath)
        {
            if (_nodes.ContainsKey(relPath))
            {
                resp.StatusCode = 405;
                resp.Close();
                return;
            }

            var parent = StoragePath.GetParentPath(relPath) ?? "/";
            if (!_nodes.ContainsKey(parent))
            {
                resp.StatusCode = 409;
                resp.Close();
                return;
            }

            _nodes[relPath] = new DavNode { IsDir = true, ModifiedAt = DateTimeOffset.UtcNow };
            resp.StatusCode = 201;
            resp.Close();
        }

        private void HandleMoveOrCopy(HttpListenerRequest req, HttpListenerResponse resp, string sourceRel, bool isMove)
        {
            if (!_nodes.TryGetValue(sourceRel, out var sourceNode))
            {
                resp.StatusCode = 404;
                resp.Close();
                return;
            }

            var destHeader = req.Headers["Destination"];
            if (string.IsNullOrWhiteSpace(destHeader) || !Uri.TryCreate(destHeader, UriKind.Absolute, out var destUri))
            {
                resp.StatusCode = 400;
                resp.Close();
                return;
            }

            var destRel = ExtractRelativePath(destUri.AbsolutePath);
            var overwrite = !string.Equals(req.Headers["Overwrite"], "F", StringComparison.OrdinalIgnoreCase);
            if (!overwrite && _nodes.ContainsKey(destRel))
            {
                resp.StatusCode = 412;
                resp.Close();
                return;
            }

            var existed = _nodes.ContainsKey(destRel);
            _nodes[destRel] = new DavNode
            {
                IsDir = sourceNode.IsDir,
                Content = sourceNode.Content.ToArray(),
                ModifiedAt = DateTimeOffset.UtcNow,
                Etag = sourceNode.Etag,
            };

            if (isMove)
            {
                _nodes.TryRemove(sourceRel, out _);
            }

            resp.StatusCode = existed ? 204 : 201;
            resp.Close();
        }

        private void HandleDelete(HttpListenerResponse resp, string relPath)
        {
            if (!_nodes.TryRemove(relPath, out _))
            {
                resp.StatusCode = 404;
                resp.Close();
                return;
            }

            var prefix = relPath + "/";
            foreach (var key in _nodes.Keys.ToArray())
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    _nodes.TryRemove(key, out _);
                }
            }

            resp.StatusCode = 204;
            resp.Close();
        }

        private static string ExtractRelativePath(string absolutePath)
        {
            var decoded = Uri.UnescapeDataString(absolutePath);
            if (decoded.Equals("/dav", StringComparison.OrdinalIgnoreCase) ||
                decoded.Equals("/dav/", StringComparison.OrdinalIgnoreCase))
            {
                return "/";
            }

            if (decoded.StartsWith("/dav/", StringComparison.OrdinalIgnoreCase))
            {
                return StoragePath.Normalize(decoded[4..]);
            }

            return StoragePath.Normalize(decoded);
        }

        private static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch
            {
            }

            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
