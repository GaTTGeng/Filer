using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class CloudWebDavGatewayTests : IDisposable
{
    private readonly string _tempRoot;

    public CloudWebDavGatewayTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"filer-gateway-tests-{Guid.NewGuid():N}");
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
        }
    }

    [Fact]
    public void PresetCatalog_MarksMajorCloudDrivesAsBuiltInGatewayBacked()
    {
        var presets = WebDavPresetCatalog.All;
        Assert.DoesNotContain(presets, p => p.Id == "builtin-gateway");
        Assert.Contains(presets, p => p.Id == "baidu" && p.UsesBuiltInGateway && p.SupportsWebLogin && !p.RequiresEndpointConfiguration);
        Assert.Contains(presets, p => p.Id == "aliyun" && p.UsesBuiltInGateway && p.SupportsWebLogin && !p.RequiresEndpointConfiguration);
        Assert.Contains(presets, p => p.Id == "onedrive" && p.UsesBuiltInGateway && p.SupportsWebLogin && !p.RequiresEndpointConfiguration);
        Assert.DoesNotContain(presets, p => p.Id == "jianguoyun");
        var mobileCloud = Assert.Single(presets, p => p.Id == "nextcloud");
        Assert.Equal("移动云盘", mobileCloud.Name);
        Assert.Equal("移动云盘", mobileCloud.DefaultDisplayName);
        Assert.True(mobileCloud.UsesBuiltInGateway);
        Assert.False(mobileCloud.RequiresEndpointConfiguration);
        var quark = Assert.Single(presets, p => p.Id == "quark");
        Assert.Equal("夸克网盘", quark.Name);
        Assert.True(quark.UsesBuiltInGateway);
        Assert.False(quark.RequiresEndpointConfiguration);
        var genericWebDav = Assert.Single(presets, p => p.Id == "webdav");
        Assert.False(genericWebDav.UsesBuiltInGateway);
        Assert.True(genericWebDav.RequiresEndpointConfiguration);
    }

    [Fact]
    public async Task MobileCloud_RejectsNewManagedSignInWithoutChangingSavedMount()
    {
        var store = AppConfigStore.CreateInMemory();
        var saved = new SavedCloudMountDto
        {
            VolumeId = "cloud-managed-139", DisplayName = "移动云盘",
            CredentialKey = CloudWebDavGatewayService.ManagedCredentialKey,
            Config = new CloudMountConfigDto { Endpoint = "http://127.0.0.1:5244/dav", BucketOrRoot = "/filer-existing" },
        };
        store.UpsertSavedCloudMount(saved);
        using var manager = new CloudVolumeManager(new StorageRegistry(), store);
        var preset = Assert.Single(manager.GetPresets(), p => p.Id == "nextcloud");
        Assert.False(preset.SupportsWebLogin);
        Assert.Contains("暂不支持新建挂载", preset.UnavailableReason);
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            manager.SignInAndMountAsync(" NextCloud ", CancellationToken.None));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, error.ErrorCode);
        Assert.Equal(preset.UnavailableReason, error.Message);
        Assert.Equal(saved.VolumeId, Assert.Single(store.GetSnapshot().SavedCloudMounts).VolumeId);
        Assert.Equal(0, manager.ActiveCount);
    }

    [Fact]
    public void PresetCatalog_GoogleDriveTakesFirstSlotWithoutChangingLegacyJianguoyun()
    {
        var google = WebDavPresetCatalog.All[0];
        Assert.Equal("googledrive", google.Id);
        Assert.Equal("Google Drive", google.DefaultDisplayName);
        Assert.True(google.UsesBuiltInGateway);
        Assert.False(google.RequiresEndpointConfiguration);
        Assert.Empty(google.DefaultEndpoint);
        Assert.Empty(google.DefaultLoginUrl);
        Assert.Empty(google.CaptureCookieNames);
        Assert.Empty(google.CaptureTokenKeys);

        var legacy = WebDavPresetCatalog.FindById(" Jianguoyun ");
        Assert.NotNull(legacy);
        Assert.False(legacy.UsesBuiltInGateway);
        Assert.Equal("https://dav.jianguoyun.com/dav", legacy.DefaultEndpoint);
        Assert.Contains("nutstore_session", legacy.CaptureCookieNames);
        Assert.Equal(CloudProviderIds.WebDAV, CloudProviderIds.Normalize(legacy.Id));
    }

    [Fact]
    public async Task GoogleDrive_CannotUseGenericWebLogin()
    {
        using var manager = new CloudVolumeManager(new StorageRegistry(), AppConfigStore.CreateInMemory());
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            manager.StartWebLoginAsync(new CloudWebLoginRequest
            {
                PresetId = " GoogleDrive ",
                LoginUrl = "https://example.invalid/login",
            }));
        Assert.Equal(StorageErrorCode.InvalidOperation, error.ErrorCode);
    }

    [Fact]
    public async Task InstallAsync_DownloadsVerifiesSha256AndExtractsOpenListBinary()
    {
        var archiveBytes = CreateZipArchive("openlist.exe", "fake-openlist-binary-v4.2.10");
        var expectedSha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
        var env = new FakeGatewayEnvironment(_tempRoot);
        var configStore = AppConfigStore.CreateInMemory();

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/releases/latest", StringComparison.Ordinal))
            {
                var releaseJson = JsonSerializer.Serialize(new
                {
                    tag_name = "v4.2.10",
                    assets = new[]
                    {
                        new
                        {
                            name = env.ReleaseAssetName,
                            size = (long)archiveBytes.Length,
                            digest = $"sha256:{expectedSha}",
                            browser_download_url = "https://downloads.example.test/openlist-windows-amd64.zip",
                        },
                    },
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            };
        }));

        using var service = new CloudWebDavGatewayService(configStore, env, http);
        var stages = new List<string>();
        service.ProgressChanged += (_, p) => stages.Add(p.Stage);

        Assert.False(service.GetStatus().Installed);
        Assert.Equal("not_installed", service.GetStatus().State);

        var status = await service.InstallAsync();
        Assert.True(status.Installed);
        Assert.Equal("stopped", status.State);
        Assert.Equal("v4.2.10", status.Version);
        Assert.NotNull(status.BinaryPath);
        Assert.True(File.Exists(status.BinaryPath));
        Assert.Contains("checking", stages);
        Assert.Contains("downloading", stages);
        Assert.Contains("verifying", stages);
        Assert.Contains("extracting", stages);
        Assert.Contains("completed", stages);
    }

    [Fact]
    public async Task InstallAsync_RejectsCorruptedArchiveOnSha256Mismatch()
    {
        var archiveBytes = CreateZipArchive("openlist.exe", "tampered-payload");
        var env = new FakeGatewayEnvironment(_tempRoot);
        var configStore = AppConfigStore.CreateInMemory();

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/releases/latest", StringComparison.Ordinal))
            {
                var releaseJson = JsonSerializer.Serialize(new
                {
                    tag_name = "v4.2.10",
                    assets = new[]
                    {
                        new
                        {
                            name = env.ReleaseAssetName,
                            size = (long)archiveBytes.Length,
                            digest = "sha256:" + new string('a', 64),
                            browser_download_url = "https://downloads.example.test/openlist-windows-amd64.zip",
                        },
                    },
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes),
            };
        }));

        using var service = new CloudWebDavGatewayService(configStore, env, http);
        var ex = await Assert.ThrowsAsync<StorageException>(() => service.InstallAsync());
        Assert.Equal(StorageErrorCode.IoError, ex.ErrorCode);
        Assert.Contains("校验失败", ex.Message);
        Assert.Equal("error", service.GetStatus().State);
        Assert.False(File.Exists(service.ManagedBinaryPath));
    }

    [Theory]
    [InlineData("{\"jwt_secret\":\"keep-me-secret\",")]
    [InlineData("[\"keep-me-secret\"]")]
    [InlineData("null")]
    [InlineData("{\"scheme\":\"keep-me-secret\"}")]
    public async Task StartAsync_InvalidExistingConfigPreservesFileAndDoesNotLaunchGateway(string original)
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Directory.CreateDirectory(Path.Combine(env.AppBaseDirectory, "gateway"));
        await File.WriteAllTextAsync(Path.Combine(bundledDir.FullName, env.BinaryFileName), "bundled-openlist");
        var store = AppConfigStore.CreateInMemory();
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        using var service = new CloudWebDavGatewayService(store, env, http);
        Directory.CreateDirectory(service.DataDirectory);
        var path = Path.Combine(service.DataDirectory, "config.json");
        var bytes = Encoding.UTF8.GetBytes(original);
        await File.WriteAllBytesAsync(path, bytes);

        var error = await Assert.ThrowsAsync<StorageException>(() => service.StartAsync());

        Assert.Equal(StorageErrorCode.IoError, error.ErrorCode);
        Assert.DoesNotContain("keep-me-secret", error.Message);
        Assert.Equal("error", service.GetStatus().State);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.False(store.HasCredential(CloudWebDavGatewayService.ManagedCredentialKey));
        Assert.Empty(env.ExecutedCommands);
        Assert.Null(env.LastStartedProcess);
    }

    [Fact]
    public async Task StartStop_ConfiguresLoopbackPortManagedCredentialsAndStopsCleanly()
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        var bundledBinary = Path.Combine(bundledDir, env.BinaryFileName);
        await File.WriteAllTextAsync(bundledBinary, "bundled-openlist");

        // Pre-populate config.json with an existing jwt_secret to ensure patching preserves it
        Directory.CreateDirectory(Path.Combine(env.ManagedGatewayDirectory, "data"));
        await File.WriteAllTextAsync(
            Path.Combine(env.ManagedGatewayDirectory, "data", "config.json"),
            """{"jwt_secret":"keep-me-secret","scheme":{"address":"0.0.0.0","http_port":5244}}""");

        var configStore = AppConfigStore.CreateInMemory();
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/ping")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("pong"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var service = new CloudWebDavGatewayService(configStore, env, http);
        var initial = service.GetStatus();
        Assert.True(initial.Installed);
        Assert.Equal(bundledBinary, initial.BinaryPath);
        Assert.Equal("stopped", initial.State);

        var started = await service.StartAsync();
        Assert.True(started.Running);
        Assert.Equal("running", started.State);
        Assert.Equal(15244, started.Port);
        Assert.Equal("http://127.0.0.1:15244/dav", started.Endpoint);
        Assert.Equal("http://127.0.0.1:15244/@manage/storages", started.WebUiUrl);
        Assert.True(configStore.HasCredential(CloudWebDavGatewayService.ManagedCredentialKey));

        // Verify admin set command was called with managed password
        var adminSetCmd = Assert.Single(env.ExecutedCommands, c => c.Arguments.Count >= 3 && c.Arguments[0] == "admin" && c.Arguments[1] == "set");
        var configuredPassword = adminSetCmd.Arguments[2];
        Assert.False(string.IsNullOrWhiteSpace(configuredPassword));

        Assert.All(env.ExecutedCommands, command =>
        {
            Assert.Contains("--debug=false", command.Arguments);
            Assert.Contains("--dev=false", command.Arguments);
            Assert.Contains("--log-std=false", command.Arguments);
        });

        // Verify config.json has NO UTF-8 BOM, binds 127.0.0.1, and preserves jwt_secret
        var configBytes = await File.ReadAllBytesAsync(Path.Combine(service.DataDirectory, "config.json"));
        Assert.False(
            configBytes.Length >= 3 && configBytes[0] == 0xEF && configBytes[1] == 0xBB && configBytes[2] == 0xBF,
            "OpenList config.json must be written without a UTF-8 BOM.");
        var configJson = Encoding.UTF8.GetString(configBytes);
        using var parsed = JsonDocument.Parse(configJson);
        Assert.Equal("keep-me-secret", parsed.RootElement.GetProperty("jwt_secret").GetString());
        Assert.Equal("127.0.0.1", parsed.RootElement.GetProperty("scheme").GetProperty("address").GetString());
        Assert.Equal(15244, parsed.RootElement.GetProperty("scheme").GetProperty("http_port").GetInt32());

        // Stop gateway
        var stopped = await service.StopAsync();
        Assert.False(stopped.Running);
        Assert.Equal("stopped", stopped.State);
        Assert.True(env.LastStartedProcess!.WasKilled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_PreparesBrokerBeforeLaunchingOnlyTheBundledGateway(bool bundled)
    {
        var configStore = AppConfigStore.CreateInMemory();
        var env = new FakeGatewayEnvironment(_tempRoot);
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        using var service = new CloudWebDavGatewayService(configStore, env, http);
        var target = bundled
            ? Path.Combine(env.AppBaseDirectory, "gateway", env.BinaryFileName)
            : service.ManagedBinaryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "gateway");

        GoogleDriveTokenBroker? broker = null;
        try
        {
            service.PrepareGoogleBrokerForStartup = () =>
            {
                Assert.Null(env.LastStartedProcess);
                broker = new GoogleDriveTokenBroker(configStore, "https://relay.example");
                return broker.RenewUrl;
            };
            Assert.True((await service.StartAsync()).Running);
            if (bundled)
            {
                Assert.NotNull(broker);
                Assert.Equal(broker.RenewUrl, env.GoogleBrokerAtLaunch);
                using var client = new System.Net.Sockets.TcpClient();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await client.ConnectAsync("127.0.0.1", new Uri(broker.RenewUrl).Port, timeout.Token);
            }
            else
            {
                Assert.Null(broker);
                Assert.Null(env.GoogleBrokerAtLaunch);
            }
        }
        finally
        {
            broker?.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoogleUpload_CapabilityIsBoundToTheActiveWritableBundledMount(bool bundled)
    {
        const string volume = "cloud-managed-17";
        const string root = "/filer-0123456789abcdef0123456789abcdef";
        const string handle = "abcdef0123456789abcdef0123456789";
        const string credentialKey = CloudWebDavGatewayService.ManagedCredentialKey;
        const string keyName = "FILER_GATEWAY_UPLOAD_KEY";
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeGatewayEnvironment(_tempRoot);
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        using var gateway = new CloudWebDavGatewayService(store, env, http);
        var target = bundled ? Path.Combine(env.AppBaseDirectory, "gateway", env.BinaryFileName) : gateway.ManagedBinaryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, "gateway");
        var status = await gateway.StartAsync();
        var config = new CloudMountConfigDto { Endpoint = status.Endpoint, BucketOrRoot = root };
        var envVars = new Dictionary<string, string?> { [keyName] = "inherited" };
        CloudWebDavGatewayService.ConfigureUploadKey(env, target, envVars);
        Assert.Null(gateway.GoogleUploadGrant(volume, config, credentialKey));
        store.SetCredential($"{CloudVolumeManager.GoogleHandlePrefix}17:{root}", handle, "fixture");
        store.SetCredential(GoogleDriveTokenBroker.CredentialKey(handle), "fixture", "fixture");
        var grant = gateway.GoogleUploadGrant(volume, config, credentialKey);
        if (!bundled)
        {
            Assert.False(envVars.ContainsKey(keyName));
            Assert.Null(grant);
            return;
        }

        var key = Convert.FromHexString(envVars[keyName]!);
        Assert.Equal(32, key.Length);
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"17:{root}"));
        Assert.Equal(Convert.ToHexString(expected).ToLowerInvariant(), grant);
        Assert.Null(gateway.GoogleUploadGrant(volume, config with { ReadOnly = true }, credentialKey));
        Assert.Null(gateway.GoogleUploadGrant(volume, config with { Endpoint = "https://example.org/dav" }, credentialKey));
        Assert.Null(gateway.GoogleUploadGrant(volume, config with { BucketOrRoot = "/" }, credentialKey));
        Assert.Null(gateway.GoogleUploadGrant("cloud-managed-18", config, credentialKey));
        Assert.Null(gateway.GoogleUploadGrant(volume, config, "external"));

        var calls = 0;
        using var dav = new HttpClient(new StubHttpHandler(request =>
        {
            calls++;
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            if (request.Method.Method is "PUT" or "MKCOL")
                Assert.Equal(grant, Assert.Single(request.Headers.GetValues("X-Filer-Upload")));
            else
                Assert.False(request.Headers.Contains("X-Filer-Upload"));
            if (request.Method == HttpMethod.Put)
            {
                Assert.True(request.Headers.ExpectContinue);
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            return new HttpResponseMessage(request.Method.Method == "PROPFIND" ? HttpStatusCode.NotFound : HttpStatusCode.Created);
        }));
        var credentials = new CloudCredentialPayload { PresetId = "builtin-gateway", Username = "admin", Password = "fixture" };
        using var client = new WebDavClient(volume, config, credentials, dav, googleUploadGrant: grant);
        Assert.Null(await client.TryGetEntryAsync(root + "/file"));
        await client.CreateDirectoryAsync(root + "/folder");
        using var body = new MemoryStream(new byte[512 * 1024]);
        var error = await Assert.ThrowsAsync<StorageException>(() => client.PutStreamAsync(root + "/file", body, overwrite: false));
        Assert.Equal(StorageErrorCode.PermissionDenied, error.ErrorCode);
        Assert.False(error.Retryable);
        Assert.Equal(3, calls);
    }


    [Fact]
    public async Task CloudVolumeManager_DoesNotStartBuiltInGatewayOrRewritePort_ForExternalLoopbackWebDavMount()
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        await File.WriteAllTextAsync(Path.Combine(bundledDir, env.BinaryFileName), "bundled-openlist");

        var configStore = AppConfigStore.CreateInMemory();
        using var gatewayHttp = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") }));
        using var gateway = new CloudWebDavGatewayService(configStore, env, gatewayHttp);
        Assert.True(gateway.GetStatus().Installed);
        Assert.False(gateway.GetStatus().Running);

        string? requestedUri = null;
        using var davHttp = new HttpClient(new StubHttpHandler(req =>
        {
            requestedUri = req.RequestUri?.AbsoluteUri;
            return new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(
                    """
                    <?xml version="1.0" encoding="utf-8"?>
                    <D:multistatus xmlns:D="DAV:">
                      <D:response>
                        <D:href>/dav/</D:href>
                        <D:propstat>
                          <D:prop>
                            <D:resourcetype><D:collection/></D:resourcetype>
                          </D:prop>
                          <D:status>HTTP/1.1 200 OK</D:status>
                        </D:propstat>
                      </D:response>
                    </D:multistatus>
                    """,
                    Encoding.UTF8,
                    "application/xml"),
            };
        }));

        var registry = new StorageRegistry();
        using var manager = new CloudVolumeManager(
            registry,
            configStore,
            httpClientFactory: () => davHttp,
            gatewayService: gateway);

        var mounted = await manager.MountAsync(new CloudMountRequest
        {
            DisplayName = "External Local AList",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = "http://127.0.0.1:5244/dav",
                BucketOrRoot = "/",
                Account = "extuser",
                SyncMode = "直连挂载",
            },
            Credentials = new CloudCredentialsInputDto
            {
                Username = "extuser",
                Password = "extpassword",
            },
        });

        Assert.False(gateway.GetStatus().Running);
        Assert.Null(env.LastStartedProcess);
        Assert.Equal("http://127.0.0.1:5244/dav", mounted.CloudConfig?.Endpoint);
        Assert.StartsWith("http://127.0.0.1:5244/dav", requestedUri);
    }

    [Fact]
    public async Task GoogleDriveAuthorizationFailureRecordsOriginalStorageError()
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        await File.WriteAllTextAsync(Path.Combine(bundledDir, env.BinaryFileName), "bundled-openlist");

        var configStore = AppConfigStore.CreateInMemory();
        using var gatewayHttp = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") }));
        using var gateway = new CloudWebDavGatewayService(configStore, env, gatewayHttp);
        using var host = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions
        {
            LogDirectory = Path.Combine(_tempRoot, "logs"),
        });
        using var manager = new CloudVolumeManager(new StorageRegistry(), configStore,
            gatewayService: gateway, webLoginBroker: new UnusedLoginBroker(), loggerFactory: host.LoggerFactory);

        // The fake gateway deliberately uses a temporary data directory. Google Drive
        // rejects it before starting OAuth, exercising the same StorageException boundary.
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            manager.SignInAndMountAsync(GoogleDriveAuthorization.PresetId, CancellationToken.None));

        Assert.Equal(StorageErrorCode.PermissionDenied, error.ErrorCode);
        Assert.Contains("私有本地数据库", error.Message);
        var recorded = Assert.Single(host.GetFeedbackContext(), entry => entry.Event == "google_auth_failed");
        Assert.Equal(nameof(StorageErrorCode.PermissionDenied), recorded.Error);
        Assert.True(recorded.Anchor);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("io")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task ManagedMount_OptionalAccessProbeNeverReplacesCredentials(string failure)
    {
        const string key = CloudWebDavGatewayService.ManagedCredentialKey;
        const string corruptRecord = "invalid json";
        using var caller = new CancellationTokenSource();
        var env = new FakeGatewayEnvironment(_tempRoot);
        var store = AppConfigStore.CreateInMemory();
        using var health = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        string? selectedPassword = null;
        bool usedSelectedCredential = false, queriedAccount = false;
        using var gateway = new CloudWebDavGatewayService(store, env, health)
        {
            CreateDavProbeClient = endpoint =>
            {
                // Simulate damage after the mount has obtained its DAV credential.
                store.SetCredential(key, corruptRecord, "fixture");
                if (failure == "cancel") caller.Cancel();
                if (failure is "cancel" or "io") throw new IOException("probe unavailable");
                if (failure == "timeout") throw new OperationCanceledException();
                return new HttpClient(new StubHttpHandler(request =>
                {
                    if (request.RequestUri!.AbsolutePath == "/api/auth/login")
                    {
                        var body = JsonSerializer.SerializeToElement(((System.Net.Http.Json.JsonContent)request.Content!).Value);
                        usedSelectedCredential = selectedPassword is not null &&
                            body.GetProperty("password").GetString() == selectedPassword;
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("""{"code":200,"data":{"token":"test-token"}}""", Encoding.UTF8, "application/json"),
                        };
                    }
                    queriedAccount = request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/me";
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                })) { BaseAddress = new Uri($"http://127.0.0.1:{endpoint.Port}/") };
            },
        };
        Directory.CreateDirectory(Path.GetDirectoryName(gateway.ManagedBinaryPath)!);
        await File.WriteAllTextAsync(gateway.ManagedBinaryPath, "gateway");
        var status = await gateway.StartAsync();
        selectedPassword = Assert.Single(env.ExecutedCommands, c => c.Arguments[0] == "admin").Arguments[2];

        var registry = new StorageRegistry();
        var dav = new StubHttpHandler(_ => new HttpResponseMessage((HttpStatusCode)207)
        {
            Content = new StringContent("""
                <D:multistatus xmlns:D="DAV:"><D:response><D:href>/dav/</D:href><D:propstat>
                <D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop>
                <D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response></D:multistatus>
                """, Encoding.UTF8, "application/xml"),
        });
        using var manager = new CloudVolumeManager(registry, store,
            httpClientFactory: () => new HttpClient(dav, disposeHandler: false), gatewayService: gateway);
        var mount = manager.MountAsync(new CloudMountRequest
        {
            Config = new CloudMountConfigDto { Provider = CloudProviderIds.WebDAV, Endpoint = status.Endpoint },
            CredentialKey = key,
        }, caller.Token);
        if (failure == "cancel")
        {
            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mount);
            Assert.Equal(caller.Token, ex.CancellationToken);
            Assert.Equal(0, manager.ActiveCount);
        }
        else
        {
            var mounted = await mount;
            Assert.True(mounted.Mounted);
            Assert.True(mounted.ReadOnly);
            Assert.Equal(ManagedDavWriteAccess.Unverified, mounted.Capabilities.ManagedDavAccess);
            Assert.False(mounted.Capabilities.SupportsStreamingWrite);
            await registry.ListDirectoryAsync(StorageAddress.Create(mounted.Id, "/"));
        }
        Assert.Equal(failure == "account", usedSelectedCredential);
        Assert.Equal(failure == "account", queriedAccount);
        Assert.True(store.TryGetCredential(key, out var stored));
        Assert.True(stored == corruptRecord, "The probe changed the stored credential.");
    }

    [Theory]
    [InlineData("gateway-auth", StorageErrorCode.PermissionDenied, "WebDAV 认证失败")]
    [InlineData("upstream", StorageErrorCode.IoError, "网关或上游云盘")]
    [InlineData("transport", StorageErrorCode.NetworkUnreachable, "本机网关的通信")]
    [InlineData("denied-self", StorageErrorCode.PermissionDenied, "访问权限")]
    [InlineData("malformed-path", StorageErrorCode.InvalidOperation, "无效的 DAV")]
    [InlineData("malformed-charset", StorageErrorCode.InvalidOperation, "无法读取的 DAV")]
    public async Task ManagedListing_UsesRedactedActionableMessages(string outcome, StorageErrorCode code, string guidance)
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        fixture.Response = outcome;
        var e = await Assert.ThrowsAsync<StorageException>(() => fixture.Registry.ListDirectoryAsync(StorageAddress.Create(mounted.Id, "/")));
        Assert.Equal(code, e.ErrorCode);
        Assert.Contains("读取目录", e.Message);
        Assert.Contains(guidance, e.Message);
        Assert.DoesNotContain("请重新登录", e.Message);
        Assert.DoesNotContain("private-upstream-message", e.ToString());
        Assert.DoesNotContain("private-upstream-message", JsonSerializer.Serialize(e.ToErrorPayload()));
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
    }

    [Fact]
    public async Task ManagedReconnect_RpcAndVolumeStateExposeSameSafeDiagnostic()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        using var dispatcher = new BridgeDispatcher(storageRegistry: fixture.Registry, appConfigStore: fixture.Store,
            cloudVolumeManager: fixture.Manager, cloudGatewayService: fixture.Gateway);
        fixture.Response = "transport";
        var response = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("fixture"),
            Method = "cloud.reconnect",
            Params = JsonSerializer.SerializeToElement(new { volumeId = mounted.Id }),
        });
        var error = Assert.IsType<RpcError>(response.Error);
        var data = Assert.IsType<StorageErrorPayload>(error.Data);
        Assert.Equal(StorageErrorCode.NetworkUnreachable, data.ErrorCode);
        Assert.Equal(error.Message, data.Message);
        Assert.Contains("读取目录", data.Message);
        var volume = await fixture.Registry.GetVolumeInfoAsync(mounted.Id);
        Assert.Equal(VolumeConnectionState.Disconnected, volume.ConnectionState);
        Assert.Equal(data.Message, volume.ConnectionError);
        Assert.DoesNotContain("private-upstream-message", JsonSerializer.Serialize(response));
    }

    [Fact]
    public async Task ManagedListing_StrictFailureDoesNotExposeServerSuppliedHrefOrReason()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var volume = await fixture.MountAsync();
        fixture.Response = "denied-child";
        var ex = await Assert.ThrowsAsync<StorageException>(() =>
            fixture.Registry.ListDirectoryAsync(StorageAddress.Create(volume.Id, "/"), new ListDirectoryOptions { StrictAttributes = true }));
        Assert.Equal(StorageErrorCode.PermissionDenied, ex.ErrorCode);
        Assert.Contains("HTTP 403", ex.Message);
        Assert.DoesNotContain("private-upstream-message", JsonSerializer.Serialize(ex.ToErrorPayload()));
        Assert.DoesNotContain("private-upstream-message", ex.ToString());
    }

    [Fact]
    public async Task GatewayStartupFailure_StatusAndExceptionNeverEchoChildCommandDetails()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        fixture.Environment.StartFailure = new IOException("private-upstream-message");
        var ex = await Assert.ThrowsAsync<StorageException>(() => fixture.Gateway.StartAsync());
        Assert.Equal(StorageErrorCode.IoError, ex.ErrorCode);
        Assert.Contains("本机云盘网关启动失败", ex.Message);
        Assert.DoesNotContain("private-upstream-message", ex.ToString());
        Assert.DoesNotContain("private-upstream-message", JsonSerializer.Serialize(fixture.Gateway.GetStatus()));
    }

    [Theory]
    [InlineData("upstream", StorageErrorCode.IoError)]
    [InlineData("gateway-auth", StorageErrorCode.PermissionDenied)]
    [InlineData("denied-self", StorageErrorCode.PermissionDenied)]
    [InlineData("child-only", StorageErrorCode.PathNotFound)]
    [InlineData("wrong-base", StorageErrorCode.PathNotFound)]
    public async Task ManagedReconnect_RequiresReadableConfiguredRoot(string failure, StorageErrorCode code)
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        await fixture.Manager.RefreshQuotaAsync(mounted.Id);
        Assert.Equal(new[] { "0", "0" }, fixture.Depths.ToArray());
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var registered));
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        Assert.True(fixture.Store.TryGetCredential(CloudWebDavGatewayService.ManagedCredentialKey, out var credential));

        fixture.Response = failure;
        var error = await Assert.ThrowsAsync<StorageException>(() => fixture.Manager.ReconnectAsync(mounted.Id));
        Assert.Equal(code, error.ErrorCode);
        Assert.DoesNotContain("private-upstream-message", error.Message);
        Assert.Equal("1", fixture.Depths.Last());
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var after));
        Assert.Same(registered, after);
        Assert.Equal(VolumeConnectionState.Disconnected, ((ICloudStorageProvider)after!).ConnectionState);
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
        Assert.True(fixture.Store.TryGetCredential(CloudWebDavGatewayService.ManagedCredentialKey, out var retained));
        Assert.True(credential == retained);

        var metadataOnly = await fixture.Manager.RefreshQuotaAsync(mounted.Id);
        Assert.Equal(VolumeConnectionState.Disconnected, metadataOnly.ConnectionState);
        Assert.Equal("0", fixture.Depths.Last());
        fixture.Response = "empty";
        var recovered = await fixture.Manager.ReconnectAsync(mounted.Id);
        Assert.Equal(VolumeConnectionState.Connected, recovered.ConnectionState);
        Assert.Equal("1", fixture.Depths.Last());
    }

    [Theory]
    [InlineData("reconnect")]
    [InlineData("tray")]
    [InlineData("startup")]
    public async Task ManagedRestore_DoesNotRegisterOrRewriteSavedMountAfterListingFailure(string entry)
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        await fixture.Manager.UnmountAsync(mounted.Id, preserveAutoMount: true);
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        fixture.Response = "upstream";
        if (entry == "startup")
            Assert.Empty(await fixture.Manager.AutoMountSavedAsync());
        else
            await Assert.ThrowsAsync<StorageException>(() => entry == "tray"
                ? fixture.Manager.RestoreTrayMountAsync(mounted.Id) : fixture.Manager.ReconnectAsync(mounted.Id));
        Assert.False(fixture.Registry.TryGetProvider(mounted.Id, out _));
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
        Assert.Equal("1", fixture.Depths.Last());

        fixture.Response = "empty";
        Assert.Equal(mounted.Id, Assert.Single(await fixture.Manager.AutoMountSavedAsync()).Id);
    }

    [Fact]
    public async Task ManagedReconnect_UnavailableGatewayMarksActiveVolumeDisconnectedButCancellationDoesNot()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var registered));
        var provider = Assert.IsType<WebDavStorageProvider>(registered);
        await fixture.Gateway.StopAsync();
        File.Delete(fixture.Gateway.ManagedBinaryPath);
        Assert.False(fixture.Gateway.GetStatus().Installed);
        var events = new List<CloudConnectionStateChangedEventDto>();
        fixture.Manager.ConnectionStateChanged += (_, e) => events.Add(e);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.ReconnectAsync(mounted.Id, caller.Token));
        Assert.Empty(events);
        Assert.Equal(VolumeConnectionState.Connected, provider.ConnectionState);

        var error = await Assert.ThrowsAsync<StorageException>(() => fixture.Manager.ReconnectAsync(mounted.Id));
        Assert.Equal(StorageErrorCode.NetworkUnreachable, error.ErrorCode);
        Assert.Equal(VolumeConnectionState.Disconnected, provider.ConnectionState);
        var disconnected = Assert.Single(events);
        Assert.Equal(VolumeConnectionState.Disconnected, disconnected.State);
        Assert.Equal(nameof(StorageErrorCode.NetworkUnreachable), disconnected.ErrorCode);
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var retained));
        Assert.Same(provider, retained);
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
        Assert.Equal(new[] { "0" }, fixture.Depths.ToArray());
    }

    [Fact]
    public async Task ManagedRestore_CallerCancellationDuringListingIsNotAnAutoMountFailure()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        await fixture.Manager.UnmountAsync(mounted.Id, preserveAutoMount: true);
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        using var caller = new CancellationTokenSource();
        fixture.OnListing = caller.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Manager.AutoMountSavedAsync(caller.Token));
        Assert.False(fixture.Registry.TryGetProvider(mounted.Id, out _));
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
    }

    [Fact]
    public async Task ManagedRebind_FailedListingAtNewPortLeavesOriginalBindingAndSavedRecord()
    {
        using var fixture = new ManagedReconnectFixture(_tempRoot);
        var mounted = await fixture.MountAsync();
        var saved = Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts);
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var original));
        await fixture.Gateway.StopAsync();
        fixture.Environment.NextPort = 16244;
        fixture.Response = "upstream";
        await fixture.Gateway.StartAsync();
        await Assert.ThrowsAsync<StorageException>(() => fixture.Manager.ReconnectAsync(mounted.Id));
        Assert.True(fixture.Registry.TryGetProvider(mounted.Id, out var retained));
        Assert.Same(original, retained);
        Assert.Equal(VolumeConnectionState.Disconnected, ((ICloudStorageProvider)retained!).ConnectionState);
        Assert.Equal(saved, Assert.Single(fixture.Store.GetSnapshot().SavedCloudMounts));
        Assert.Contains(16244, fixture.ListingPorts);
    }

    [Theory]
    [InlineData("upload", "上传文件")]
    [InlineData("download", "下载文件")]
    [InlineData("mkdir", "新建文件夹")]
    [InlineData("move", "移动或重命名")]
    [InlineData("copy", "复制文件")]
    [InlineData("delete", "删除文件")]
    public async Task ManagedFileOperations_ReportActionWithoutRawTransportDetails(string operation, string label)
    {
        using var http = new HttpClient(new StubHttpHandler(_ => throw new HttpRequestException("private-upstream-message")));
        using var dav = new WebDavClient("cloud-fixture", new CloudMountConfigDto { Endpoint = "http://127.0.0.1:15244/dav" },
            new CloudCredentialPayload { PresetId = "builtin-gateway" }, http);
        using var source = new MemoryStream(new byte[] { 1 });
        var e = await Assert.ThrowsAsync<StorageException>(async () =>
        {
            switch (operation)
            {
                case "upload": await dav.PutStreamAsync("/a", source, true); break;
                case "download": await using (await dav.OpenGetStreamAsync("/a")) { } break;
                case "mkdir": await dav.CreateDirectoryAsync("/a"); break;
                case "move": await dav.MoveAsync("/a", "/b", true, false); break;
                case "copy": await dav.CopyAsync("/a", "/b", true, false); break;
                default: await dav.DeleteAsync("/a", false); break;
            }
        });
        Assert.Equal(StorageErrorCode.NetworkUnreachable, e.ErrorCode);
        Assert.Contains(label, e.Message);
        Assert.DoesNotContain("private-upstream-message", e.ToString());
    }

    [Fact]
    public async Task ManagedDownload_StreamReadFailureIsRedactedButCallerCancellationPropagates()
    {
        using var http = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new FailingDownloadStream()),
        }));
        using var dav = new WebDavClient("cloud-fixture", new CloudMountConfigDto { Endpoint = "http://127.0.0.1:15244/dav" },
            new CloudCredentialPayload { PresetId = "builtin-gateway" }, http);
        await using var stream = await dav.OpenGetStreamAsync("/file");
        var failure = await Assert.ThrowsAsync<StorageException>(async () => await stream.ReadExactlyAsync(new byte[1].AsMemory()));
        Assert.Contains("下载文件失败", failure.Message);
        Assert.DoesNotContain("private-upstream-message", failure.ToString());
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.ReadExactlyAsync(new byte[1].AsMemory(), cancel.Token));
    }

    private sealed class FailingDownloadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("private-upstream-message");
        }
    }

    private sealed class ManagedReconnectFixture : IDisposable
    {
        private readonly HttpClient _health = new(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        private readonly StubHttpHandler _dav;
        public readonly FakeGatewayEnvironment Environment;
        public readonly AppConfigStore Store = AppConfigStore.CreateInMemory();
        public readonly StorageRegistry Registry = new();
        public readonly CloudWebDavGatewayService Gateway;
        public readonly CloudVolumeManager Manager;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Depths = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<int> ListingPorts = new();
        public string Response = "empty";
        public Action? OnListing;

        public ManagedReconnectFixture(string root)
        {
            Environment = new FakeGatewayEnvironment(root) { NextPort = 15244 };
            Gateway = new CloudWebDavGatewayService(Store, Environment, _health)
            {
                CreateDavProbeClient = _ => throw new IOException("optional account probe unavailable"),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Gateway.ManagedBinaryPath)!);
            File.WriteAllText(Gateway.ManagedBinaryPath, "fixture");
            _dav = new StubHttpHandler(request =>
            {
                Assert.Equal("PROPFIND", request.Method.Method);
                Assert.Equal("/dav/library/", request.RequestUri!.AbsolutePath);
                var depth = Assert.Single(request.Headers.GetValues("Depth"));
                Depths.Enqueue(depth);
                var outcome = "empty";
                if (depth == "1")
                {
                    ListingPorts.Enqueue(request.RequestUri.Port);
                    OnListing?.Invoke();
                    outcome = Response;
                }
                if (outcome == "transport") throw new HttpRequestException("private-upstream-message");
                if (outcome is "upstream" or "gateway-auth")
                    return new HttpResponseMessage(outcome == "upstream" ? HttpStatusCode.InternalServerError : HttpStatusCode.Unauthorized)
                    { Content = new StringContent("private-upstream-message") };
                const string child = "<D:response><D:href>/dav/library/child/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>";
                var resources = outcome switch
                {
                    "denied-self" => "<D:response><D:href>/dav/library/</D:href><D:status>HTTP/1.1 403 Forbidden</D:status></D:response>" + child,
                    "denied-child" => child.Replace("/library/child/", "/library/", StringComparison.Ordinal) +
                        "<D:response><D:href>/dav/library/private-upstream-message</D:href><D:status>HTTP/1.1 403 private-upstream-message</D:status></D:response>",
                    "malformed-path" => child.Replace("/dav/library/child/", "/dav/../../private-upstream-message/", StringComparison.Ordinal),
                    "child-only" => child,
                    "wrong-base" => child.Replace("/dav/library/child/", "/library/", StringComparison.Ordinal),
                    _ => child.Replace("/library/child/", "/library/", StringComparison.Ordinal),
                };
                var content = new StringContent($"<D:multistatus xmlns:D='DAV:'>{resources}</D:multistatus>", Encoding.UTF8, "application/xml");
                if (outcome == "malformed-charset") content.Headers.ContentType!.CharSet = "private-upstream-message";
                return new HttpResponseMessage(HttpStatusCode.MultiStatus) { Content = content };
            });
            Manager = new CloudVolumeManager(Registry, Store,
                httpClientFactory: () => new HttpClient(_dav, disposeHandler: false), gatewayService: Gateway);
        }

        public async Task<StorageVolumeDto> MountAsync()
        {
            var status = await Gateway.StartAsync();
            return await Manager.MountAsync(new CloudMountRequest
            {
                CredentialKey = CloudWebDavGatewayService.ManagedCredentialKey,
                Config = new CloudMountConfigDto { Provider = CloudProviderIds.WebDAV, Endpoint = status.Endpoint, BucketOrRoot = "/library" },
                AutoMount = true,
            });
        }

        public void Dispose()
        {
            Manager.Dispose();
            Gateway.Dispose();
            _health.Dispose();
            _dav.Dispose();
        }
    }

    [Fact]
    public async Task CloudVolumeManager_RebindsActiveManagedMount_WhenGatewayRestartsOnDifferentPort()
    {
        var env = new FakeGatewayEnvironment(_tempRoot) { NextPort = 15244 };
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        await File.WriteAllTextAsync(Path.Combine(bundledDir, env.BinaryFileName), "bundled-openlist");

        var configStore = AppConfigStore.CreateInMemory();
        using var gatewayHttp = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") }));
        using var gateway = new CloudWebDavGatewayService(configStore, env, gatewayHttp);

        var requestedEndpoints = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var davHandler = new StubHttpHandler(req =>
        {
            requestedEndpoints.Enqueue(req.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage((HttpStatusCode)207)
            {
                Content = new StringContent(
                    """
                    <?xml version="1.0" encoding="utf-8"?>
                    <D:multistatus xmlns:D="DAV:">
                      <D:response>
                        <D:href>/dav/</D:href>
                        <D:propstat>
                          <D:prop>
                            <D:resourcetype><D:collection/></D:resourcetype>
                          </D:prop>
                          <D:status>HTTP/1.1 200 OK</D:status>
                        </D:propstat>
                      </D:response>
                    </D:multistatus>
                    """,
                    Encoding.UTF8,
                    "application/xml"),
            };
        });

        var registry = new StorageRegistry();
        using var manager = new CloudVolumeManager(
            registry,
            configStore,
            httpClientFactory: () => new HttpClient(davHandler, disposeHandler: false),
            gatewayService: gateway);

        var initialStatus = await gateway.StartAsync();
        Assert.Equal(15244, initialStatus.Port);

        var mounted = await manager.MountAsync(new CloudMountRequest
        {
            DisplayName = "内置云盘",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = initialStatus.Endpoint,
                BucketOrRoot = "/",
                Account = "admin",
                SyncMode = "直连挂载",
            },
            CredentialKey = CloudWebDavGatewayService.ManagedCredentialKey,
        });
        Assert.Equal("http://127.0.0.1:15244/dav", mounted.CloudConfig?.Endpoint);

        // Stop gateway and restart on a new ephemeral port
        await gateway.StopAsync();
        env.NextPort = 16244;
        var restarted = await gateway.StartAsync();
        Assert.Equal(16244, restarted.Port);

        // ReconnectAsync (and/or automatic StateChanged rebind) must target the new port
        var rebound = await manager.ReconnectAsync(mounted.Id);
        Assert.Equal("http://127.0.0.1:16244/dav", rebound.CloudConfig?.Endpoint);
        Assert.Contains(requestedEndpoints.ToArray(), uri => uri.StartsWith("http://127.0.0.1:16244/dav", StringComparison.Ordinal));

        var saved = Assert.Single(configStore.GetSnapshot().SavedCloudMounts, m => m.VolumeId == mounted.Id);
        Assert.Equal("http://127.0.0.1:16244/dav", saved.Config.Endpoint);
    }

    [Fact]
    public async Task StartAsync_WhenCancelledDuringHealthCheck_KillsProcessAndRestoresStoppedState()
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        await File.WriteAllTextAsync(Path.Combine(bundledDir, env.BinaryFileName), "bundled-openlist");

        var configStore = AppConfigStore.CreateInMemory();
        using var cts = new CancellationTokenSource();
        var pingCalls = 0;
        using var http = new HttpClient(new StubHttpHandler(_ =>
        {
            if (Interlocked.Increment(ref pingCalls) >= 1)
            {
                cts.Cancel();
            }

            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));

        using var service = new CloudWebDavGatewayService(configStore, env, http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StartAsync(cts.Token));

        Assert.NotNull(env.LastStartedProcess);
        Assert.True(env.LastStartedProcess!.WasKilled);
        var status = service.GetStatus();
        Assert.False(status.Running);
        Assert.Equal("stopped", status.State);
    }

    [Fact]
    public async Task BridgeDispatcher_GatewayRpcsAndSharedCredentialProtection_WorkEndToEnd()
    {
        var env = new FakeGatewayEnvironment(_tempRoot);
        var bundledDir = Path.Combine(env.AppBaseDirectory, "gateway");
        Directory.CreateDirectory(bundledDir);
        await File.WriteAllTextAsync(Path.Combine(bundledDir, env.BinaryFileName), "bundled-openlist");

        var configStore = AppConfigStore.CreateInMemory();
        using var http = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pong") }));
        using var gateway = new CloudWebDavGatewayService(configStore, env, http);
        using var dispatcher = new BridgeDispatcher(
            appConfigStore: configStore,
            cloudGatewayService: gateway);

        var statusResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("1"),
            Method = "cloud.gateway.status",
        });
        Assert.Null(statusResp.Error);
        var status = Assert.IsType<CloudGatewayStatusDto>(statusResp.Result);
        Assert.True(status.Installed);

        var ensureResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("2"),
            Method = "cloud.gateway.ensureRunning",
            Params = JsonSerializer.SerializeToElement(new { autoInstall = false }),
        });
        Assert.Null(ensureResp.Error);
        var runningStatus = Assert.IsType<CloudGatewayStatusDto>(ensureResp.Result);
        Assert.True(runningStatus.Running);
        Assert.True(configStore.HasCredential(CloudWebDavGatewayService.ManagedCredentialKey));

        // Save a cloud mount referencing the shared gateway credential and remove it via config.removeCloudMount
        configStore.UpsertSavedCloudMount(new SavedCloudMountDto
        {
            VolumeId = "vol-cloud-builtin-test",
            DisplayName = "内置云盘",
            Config = new CloudMountConfigDto
            {
                Provider = CloudProviderIds.WebDAV,
                Endpoint = runningStatus.Endpoint,
                BucketOrRoot = "/",
                Account = "admin",
                SyncMode = "直连挂载",
            },
            CredentialKey = CloudWebDavGatewayService.ManagedCredentialKey,
        });

        var removeResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("3"),
            Method = "config.removeCloudMount",
            Params = JsonSerializer.SerializeToElement(new { volumeId = "vol-cloud-builtin-test" }),
        });
        Assert.Null(removeResp.Error);
        // Shared gateway admin credential must remain intact!
        Assert.True(configStore.HasCredential(CloudWebDavGatewayService.ManagedCredentialKey));

        var stopResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("4"),
            Method = "cloud.gateway.stop",
        });
        Assert.Null(stopResp.Error);
        var stoppedStatus = Assert.IsType<CloudGatewayStatusDto>(stopResp.Result);
        Assert.False(stoppedStatus.Running);
    }

    private static byte[] CreateZipArchive(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        return ms.ToArray();
    }

    private sealed class UnusedLoginBroker : IWebLoginBroker
    {
        public bool IsSupported => true;

        public Task<WebLoginCaptureOutput> CaptureAsync(
            CloudWebLoginRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("OAuth should never open for the test gateway directory.");
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }

    private sealed class FakeGatewayEnvironment : ICloudGatewayEnvironment
    {
        public string AppBaseDirectory { get; }
        public string ManagedGatewayDirectory { get; }
        public string BinaryFileName => "openlist.exe";
        public string ReleaseAssetName => "openlist-windows-amd64.zip";

        public List<(string FilePath, IReadOnlyList<string> Arguments)> ExecutedCommands { get; } = [];
        public FakeManagedProcess? LastStartedProcess { get; private set; }
        public string? GoogleBrokerAtLaunch { get; private set; }
        public int? NextPort { get; set; }
        public Exception? StartFailure { get; set; }

        public FakeGatewayEnvironment(string root)
        {
            AppBaseDirectory = Path.Combine(root, "app");
            ManagedGatewayDirectory = Path.Combine(root, "managed-gateway");
            Directory.CreateDirectory(AppBaseDirectory);
        }

        public int ResolveAvailableLoopbackPort(int preferredPort) =>
            NextPort ?? (preferredPort > 0 ? preferredPort : 15244);

        public Task<GatewayCommandResult> RunCommandAsync(
            string filePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            string initialAdminPassword,
            CancellationToken cancellationToken = default)
        {
            ExecutedCommands.Add((filePath, arguments.ToArray()));
            Assert.Equal(arguments[2], initialAdminPassword);
            return Task.FromResult(new GatewayCommandResult(0, "username: admin\n", string.Empty));
        }

        public IManagedGatewayProcess StartServerProcess(
            string filePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            Action<string> onOutputLine,
            Action<string> onErrorLine,
            string? googleBrokerRenewUrl = null)
        {
            if (StartFailure is not null) throw StartFailure;
            ExecutedCommands.Add((filePath, arguments.ToArray()));
            GoogleBrokerAtLaunch = googleBrokerRenewUrl;
            LastStartedProcess = new FakeManagedProcess();
            return LastStartedProcess;
        }

        public void MarkExecutable(string filePath) { }

    }

    private sealed class FakeManagedProcess : IManagedGatewayProcess
    {
        public int ProcessId => 42424;
        public bool HasExited { get; private set; }
        public int ExitCode { get; private set; }
        public bool WasKilled { get; private set; }
        public event EventHandler? Exited;

        public void KillTree()
        {
            WasKilled = true;
            HasExited = true;
            ExitCode = 0;
            Exited?.Invoke(this, EventArgs.Empty);
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() { }
    }
}
