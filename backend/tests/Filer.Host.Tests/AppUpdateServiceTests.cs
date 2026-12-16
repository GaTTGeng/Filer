using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Host;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Transfer;
using Filer.Host.Updates;
using Xunit;

namespace Filer.Host.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"filer-update-tests-{Guid.NewGuid():N}");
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
            // Ignore temp cleanup races.
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "http_response", "HttpError")]
    [InlineData(HttpStatusCode.OK, "metadata_parse", "InvalidMetadata")]
    public async Task CheckForUpdates_RecordsFailureStageWithoutEndpointOrBody(
        HttpStatusCode status, string stage, string error)
    {
        var logger = new ProbeLogger();
        using var http = new HttpClient(new StubHttpMessageHandler(_ => new(status)
        {
            Content = new StringContent("SENSITIVE_RESPONSE_BODY"),
        }));
        using var service = new AppUpdateService(
            new AppConfigStore(Path.Combine(_tempDir, "probe.json")),
            new FakeUpdateEnvironment("1.0.0", _tempDir, UpdateInstallKinds.Portable, UpdateInstallScopes.Portable),
            http, latestReleaseUrl: "https://example.invalid/SENSITIVE_PATH/releases/latest", logger: logger);
        _ = await service.CheckForUpdatesAsync();
        var record = Assert.Single(logger.Events);
        Assert.Equal("app.checkForUpdates", record["Operation"]);
        Assert.Equal(stage, record["Stage"]);
        Assert.Equal("failure", record["Outcome"]);
        Assert.Equal(error, record["ErrorType"]);
        Assert.Equal((int)status, record["HttpStatus"]);
        Assert.All(record.Values, value =>
        {
            Assert.DoesNotContain("SENSITIVE_", value?.ToString() ?? string.Empty);
        });
    }

    private sealed class ProbeLogger : ILogger<AppUpdateService>
    {
        public List<Dictionary<string, object?>> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> properties)
                return;
            var values = properties.ToDictionary();
            if (Equals(values.GetValueOrDefault("Event"), "update_probe"))
                Events.Add(values);
        }
    }

    [Theory]
    [InlineData("1.0.1", "1.1.0", -1)]
    [InlineData("v1.0.1", "1.0.1", 0)]
    [InlineData("1.2.0", "1.1.9", 1)]
    [InlineData("1.1.0-rc.1", "1.1.0", -1)]
    [InlineData("1.1.0-beta.2", "1.1.0-beta.10", -1)]
    [InlineData("1.0.1+build.42", "1.0.1", 0)]
    public void SemanticVersion_ComparesCorrectly(string leftRaw, string rightRaw, int expectedSign)
    {
        Assert.True(SemanticVersion.TryParse(leftRaw, out var left));
        Assert.True(SemanticVersion.TryParse(rightRaw, out var right));
        Assert.Equal(expectedSign, Math.Sign(left.CompareTo(right)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("1")]
    [InlineData("1.2.3-")]
    public void SemanticVersion_RejectsInvalidInputs(string raw)
    {
        Assert.False(SemanticVersion.TryParse(raw, out _));
    }

    [Fact]
    public void Sha256SumsParser_ParsesStandardAndBinaryLines()
    {
        var hash1 = new string('a', 64);
        var hash2 = new string('B', 64);
        var manifest = $"""
            # Release checksums
            {hash1}  Filer-1.1.0-win-x64-setup.exe
            {hash2} *dist/Filer-1.1.0-win-x64-portable.zip
            not-a-valid-line
            """;

        var parsed = Sha256SumsParser.Parse(manifest);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(hash1, parsed["Filer-1.1.0-win-x64-setup.exe"]);
        Assert.Equal(hash2.ToLowerInvariant(), parsed["filer-1.1.0-win-x64-portable.zip"]);
    }

    [Fact]
    public void DefaultUpdateEnvironment_DetectsScopeFromMetadataAndRegistryInCustomDirectory()
    {
        var customDir = Path.Combine(_tempDir, "custom-apps", "Filer");
        Directory.CreateDirectory(customDir);
        File.WriteAllText(Path.Combine(customDir, "unins000.exe"), "stub");

        // 1. Metadata file (install-scope.txt) takes precedence for custom all-users directory
        File.WriteAllText(Path.Combine(customDir, DefaultUpdateEnvironment.InstallScopeMetadataFileName), "machine");
        var envFromMetadata = new DefaultUpdateEnvironment(
            currentVersion: "1.0.1",
            installDirectory: customDir,
            updatesCacheDirectory: Path.Combine(_tempDir, "cache"));
        var infoFromMetadata = envFromMetadata.DetectInstallation();
        Assert.Equal(UpdateInstallKinds.Installed, infoFromMetadata.InstallKind);
        Assert.Equal(UpdateInstallScopes.Machine, infoFromMetadata.InstallScope);

        // 2. Without metadata file (e.g. v1.0.x install), falls back to registry scope resolver
        File.Delete(Path.Combine(customDir, DefaultUpdateEnvironment.InstallScopeMetadataFileName));
        var envFromRegistry = new DefaultUpdateEnvironment(
            currentVersion: "1.0.1",
            installDirectory: customDir,
            updatesCacheDirectory: Path.Combine(_tempDir, "cache"),
            registryScopeResolver: _ => UpdateInstallScopes.Machine);
        var infoFromRegistry = envFromRegistry.DetectInstallation();
        Assert.Equal(UpdateInstallKinds.Installed, infoFromRegistry.InstallKind);
        Assert.Equal(UpdateInstallScopes.Machine, infoFromRegistry.InstallScope);
    }

    [Fact]
    public async Task CheckForUpdates_DetectsNewerVersionAndRespectsSkippedVersion()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var store = new AppConfigStore(configPath);
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var installerBytes = Encoding.UTF8.GetBytes("fake-installer-binary-v1.1.0");
        var handler = CreateMockReleaseHandler("v1.1.0", installerBytes);
        using var httpClient = new HttpClient(handler);
        using var service = new AppUpdateService(store, env, httpClient);

        var result = await service.CheckForUpdatesAsync(includeSkipped: false);

        Assert.Null(result.Error);
        Assert.True(result.UpdateAvailable);
        Assert.False(result.IsSkipped);
        Assert.Equal("1.0.1", result.CurrentVersion);
        Assert.Equal("1.1.0", result.Release?.Version);
        Assert.Equal("Filer-1.1.0-win-x64-setup.exe", result.Release?.InstallerAsset?.Name);
        Assert.Equal("Filer-1.1.0-win-x64-portable.zip", result.Release?.PortableAsset?.Name);
        Assert.Equal("SHA256SUMS.txt", result.Release?.ChecksumsAsset?.Name);
        Assert.NotNull(store.GetSnapshot().Updates.LastCheckedAtUtc);

        // Skip version 1.1.0 and re-check silently
        store.UpdateUpdatePreferences(new UpdatePreferencesPatchDto { SkippedVersion = "1.1.0" });
        var skippedCheck = await service.CheckForUpdatesAsync(includeSkipped: false);
        Assert.False(skippedCheck.UpdateAvailable);
        Assert.True(skippedCheck.IsSkipped);

        // Manual check with includeSkipped=true still surfaces the update
        var manualCheck = await service.CheckForUpdatesAsync(includeSkipped: true);
        Assert.True(manualCheck.UpdateAvailable);
        Assert.True(manualCheck.IsSkipped);

        // Clear skipped version
        store.UpdateUpdatePreferences(new UpdatePreferencesPatchDto { ClearSkippedVersion = true });
        Assert.Null(store.GetSnapshot().Updates.SkippedVersion);
    }

    [Fact]
    public async Task CheckForUpdates_DegradesGracefullyWhenOfflineOrHttpError()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        using var httpClient = new HttpClient(new StubHttpMessageHandler(_ => throw new HttpRequestException("offline")));
        using var service = new AppUpdateService(store, env, httpClient);

        var result = await service.CheckForUpdatesAsync();

        Assert.False(result.UpdateAvailable);
        Assert.NotNull(result.Error);
        Assert.Equal("1.0.1", result.CurrentVersion);
    }

    [Fact]
    public async Task MachineInstall_RequiresManualUpdateAndNeverLaunchesOrCloses()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.Machine);
        var installerBytes = Encoding.UTF8.GetBytes("filer-installer-payload-bytes-" + new string('x', 4096));
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.2.0", installerBytes));
        using var service = new AppUpdateService(store, env, httpClient);

        var phases = new List<string>();
        service.ProgressChanged += (_, evt) => phases.Add(evt.Phase);

        var check = await service.CheckForUpdatesAsync();
        Assert.True(check.UpdateAvailable);

        var downloaded = await service.DownloadUpdateAsync("1.2.0");
        Assert.True(downloaded.Verified);
        Assert.True(File.Exists(downloaded.FilePath));
        Assert.Equal(installerBytes.Length, downloaded.SizeBytes);
        Assert.Contains(UpdateProgressPhases.Downloading, phases);
        Assert.Contains(UpdateProgressPhases.Verifying, phases);
        Assert.Contains(UpdateProgressPhases.Ready, phases);

        Assert.NotNull(downloaded.ManualUpdateReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallUpdateAsync("1.2.0"));
        Assert.Null(env.LaunchedInstallerPath);
        Assert.False(env.ShutdownRequested);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("unsupported")]
    [InlineData("skipped")]
    [InlineData("tampered")]
    public async Task DownloadDoesNotCloseAndOnlyVerifiedSupportedUpdatesArePreparedOnExit(string state)
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User)
        {
            BackgroundUpdateSupported = state != "unsupported",
        };
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.2.0", "verified bytes"u8.ToArray()));
        using var service = new AppUpdateService(store, env, httpClient);

        await service.CheckForUpdatesAsync();
        Assert.Null(service.ReadyVersionOnExit);
        var download = await service.DownloadUpdateAsync("1.2.0");
        Assert.Null(env.LaunchedInstallerPath);
        Assert.False(env.ShutdownRequested);

        if (state == "skipped")
            store.UpdateUpdatePreferences(new() { SkippedVersion = "1.2.0" });
        if (state == "tampered")
            await File.WriteAllTextAsync(download.FilePath!, "changed after download");

        if (state is "skipped" or "tampered")
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareUpdateOnExitAsync("1.2.0"));
        else
            Assert.Equal(state == "ready", await service.PrepareUpdateOnExitAsync("1.2.0"));

        Assert.Equal(state == "ready" ? download.FilePath : null, env.LaunchedInstallerPath);
        Assert.False(env.ShutdownRequested);
    }

    [Fact]
    public async Task DownloadUpdate_AbortsAndDeletesFileWhenSha256Mismatches()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var installerBytes = Encoding.UTF8.GetBytes("corrupted-installer-payload");
        var wrongHash = new string('0', 64);
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.2.0", installerBytes, overrideSha256: wrongHash));
        using var service = new AppUpdateService(store, env, httpClient);

        await service.CheckForUpdatesAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync("1.2.0"));
        Assert.Contains("SHA256", ex.Message);
        Assert.Empty(Directory.GetFiles(env.UpdatesCacheDirectory));
        Assert.Equal(UpdateProgressPhases.Error, service.GetStatus().Progress.Phase);
    }

    [Fact]
    public async Task InstallUpdate_ResetsReadinessAndEmitsErrorWhenCachedInstallerIsTampered()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var installerBytes = Encoding.UTF8.GetBytes("valid-installer-bytes");
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.2.0", installerBytes));
        using var service = new AppUpdateService(store, env, httpClient);

        await service.CheckForUpdatesAsync();
        var downloaded = await service.DownloadUpdateAsync("1.2.0");
        Assert.Equal(UpdateProgressPhases.Ready, service.GetStatus().Progress.Phase);
        Assert.Equal(downloaded.FilePath, service.GetStatus().LastCheck?.DownloadedFilePath);

        // Tamper with the cached installer after download
        await File.WriteAllTextAsync(downloaded.FilePath, "tampered-bytes");

        UpdateDownloadProgressEvent? lastEvent = null;
        service.ProgressChanged += (_, evt) => lastEvent = evt;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallUpdateAsync("1.2.0"));
        Assert.Contains("SHA256", ex.Message);
        Assert.False(File.Exists(downloaded.FilePath));

        var status = service.GetStatus();
        Assert.Equal(UpdateProgressPhases.Error, status.Progress.Phase);
        Assert.False(status.Progress.Sha256Verified);
        Assert.Null(status.Progress.DownloadedFilePath);
        Assert.Null(status.LastCheck?.DownloadedFilePath);
        Assert.Equal(UpdateProgressPhases.Error, lastEvent?.Phase);
    }

    [Fact]
    public async Task InstallUpdate_RejectsPortableInstallationAndAllowsSafeReleasePageOpen()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Portable, UpdateInstallScopes.Portable);
        var installerBytes = Encoding.UTF8.GetBytes("payload");
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.2.0", installerBytes));
        using var service = new AppUpdateService(store, env, httpClient);

        await service.CheckForUpdatesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallUpdateAsync("1.2.0"));

        // Non-GitHub URL falls back to official releases page
        var opened = service.OpenReleasePage("https://evil.example.com/phish");
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, opened);
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, env.OpenedUrl);

        // Valid GitHub release URL is opened directly
        var validUrl = "https://github.com/GaTTGeng/Filer/releases/tag/v1.2.0";
        Assert.Equal(validUrl, service.OpenReleasePage(validUrl));
        Assert.Equal(validUrl, env.OpenedUrl);

        // Valid HTTPS Tencent Cloud domestic mirror release URL is also opened directly
        var domesticUrl = "https://124.222.25.118:8443/filer/updates/releases/tag/v1.2.0";
        Assert.Equal(domesticUrl, service.OpenReleasePage(domesticUrl));
        Assert.Equal(domesticUrl, env.OpenedUrl);

        // Cleartext HTTP domestic mirror URL is rejected and falls back to official HTTPS releases page
        var insecureDomesticUrl = "http://124.222.25.118:8081/filer/updates/releases/tag/v1.2.0";
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, service.OpenReleasePage(insecureDomesticUrl));
    }

    [Fact]
    public void OpenReleasePage_AllowsOnlyTheExactWebView2DownloadPageOnMicrosoft()
    {
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Portable, UpdateInstallScopes.Portable);
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env);
        const string runtimePage = WebView2RuntimeProbe.OfficialDownloadPageUrl;

        Assert.Equal(runtimePage, service.OpenReleasePage(runtimePage));
        Assert.Equal(runtimePage, env.OpenedUrl);
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, service.OpenReleasePage(runtimePage + "other"));
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, service.OpenReleasePage(runtimePage + "?extra=1"));
        Assert.Equal(AppUpdateService.DefaultReleasesPageUrl, env.OpenedUrl);
    }

    [Fact]
    public void DefaultLatestReleaseUrls_PrioritizesHttpsDomesticEndpointBeforeGitHub()
    {
        Assert.Equal(2, AppUpdateService.DefaultLatestReleaseUrls.Count);
        Assert.Equal(AppUpdateService.DefaultDomesticLatestReleaseUrl, AppUpdateService.DefaultLatestReleaseUrls[0]);
        Assert.StartsWith("https://", AppUpdateService.DefaultLatestReleaseUrls[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AppUpdateService.DefaultGitHubLatestReleaseUrl, AppUpdateService.DefaultLatestReleaseUrls[1]);
    }

    [Fact]
    public void ValidateServerCertificate_EnforcesPinnedSpkiForDomesticMirror_AndWebPkiForOtherHosts()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var certReq = new CertificateRequest("CN=Test Mirror", ecdsa, HashAlgorithmName.SHA256);
        using var randomCert = certReq.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(30));

        // Null certificate is always rejected
        Assert.False(AppUpdateService.ValidateServerCertificate(
            AppUpdateService.DefaultDomesticMirrorHost,
            certificate: null,
            SslPolicyErrors.None));

        // Unpinned certificate on domestic mirror host is rejected even if chain reports no errors
        Assert.False(AppUpdateService.ValidateServerCertificate(
            AppUpdateService.DefaultDomesticMirrorHost,
            randomCert,
            SslPolicyErrors.None));
        Assert.False(AppUpdateService.ValidateServerCertificate(
            AppUpdateService.DefaultDomesticMirrorHost,
            randomCert,
            SslPolicyErrors.RemoteCertificateChainErrors));

        // Standard WebPKI hosts (e.g. api.github.com) require SslPolicyErrors.None
        Assert.True(AppUpdateService.ValidateServerCertificate(
            "api.github.com",
            randomCert,
            SslPolicyErrors.None));
        Assert.False(AppUpdateService.ValidateServerCertificate(
            "api.github.com",
            randomCert,
            SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(AppUpdateService.ValidateServerCertificate(
            "api.github.com",
            randomCert,
            SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public async Task CheckForUpdates_And_DownloadUpdate_RejectCleartextHttpEndpointsAndAssetUrls()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var requestedUrls = new List<string>();

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            requestedUrls.Add(url);

            // HTTPS metadata endpoint returning insecure HTTP asset URLs
            if (url.Equals("https://insecure-assets.mirror.test/filer/updates/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.2.0", "http://cleartext-cdn.mirror.test/filer/updates", 1024, 128);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        // 1. Cleartext HTTP metadata endpoint is rejected without issuing any network call
        using (var httpEndpointService = new AppUpdateService(
                   store,
                   env,
                   httpClient,
                   latestReleaseUrls: ["http://cleartext.mirror.test/filer/updates/releases/latest"]))
        {
            var res = await httpEndpointService.CheckForUpdatesAsync();
            Assert.False(res.UpdateAvailable);
            Assert.NotNull(res.Error);
            Assert.Empty(requestedUrls);
        }

        // 2. HTTPS metadata with cleartext HTTP asset URLs is rejected before downloading any HTTP asset
        using (var httpAssetService = new AppUpdateService(
                   store,
                   env,
                   httpClient,
                   latestReleaseUrls: ["https://insecure-assets.mirror.test/filer/updates/releases/latest"]))
        {
            var check = await httpAssetService.CheckForUpdatesAsync();
            Assert.True(check.UpdateAvailable);
            requestedUrls.Clear();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => httpAssetService.DownloadUpdateAsync("1.2.0"));
            Assert.Contains("HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(requestedUrls);
        }
    }

    [Fact]
    public async Task CheckForUpdates_PrefersPrimaryEndpoint_AndFallsBackWhenPrimaryFails()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var installerBytes = Encoding.UTF8.GetBytes("multi-endpoint-installer-v1.2.0");
        var sha256 = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        var sumsContent = $"{sha256}  Filer-1.2.0-win-x64-setup.exe\n";

        var primaryAvailable = true;
        var requestedUrls = new List<string>();

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            requestedUrls.Add(url);

            if (url.StartsWith("https://primary.mirror.test/", StringComparison.OrdinalIgnoreCase))
            {
                if (!primaryAvailable)
                {
                    throw new HttpRequestException("primary mirror unreachable");
                }

                var json = BuildReleaseJson("v1.2.0", "https://primary.mirror.test/filer/updates", installerBytes.Length, sumsContent.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.2.0", "https://github.com/GaTTGeng/Filer", installerBytes.Length, sumsContent.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var endpoints = new[]
        {
            "https://primary.mirror.test/filer/updates/releases/latest",
            "https://api.github.com/repos/GaTTGeng/Filer/releases/latest",
        };
        using var service = new AppUpdateService(store, env, httpClient, latestReleaseUrls: endpoints);

        // 1. Primary healthy -> uses primary without contacting GitHub
        var primaryCheck = await service.CheckForUpdatesAsync();
        Assert.True(primaryCheck.UpdateAvailable);
        Assert.Equal("1.2.0", primaryCheck.Release?.Version);
        Assert.Single(requestedUrls);
        Assert.StartsWith("https://primary.mirror.test/", primaryCheck.Release?.InstallerAsset?.DownloadUrl);

        // 2. Primary unreachable -> automatically falls back to GitHub
        requestedUrls.Clear();
        primaryAvailable = false;
        var fallbackCheck = await service.CheckForUpdatesAsync();
        Assert.True(fallbackCheck.UpdateAvailable);
        Assert.Null(fallbackCheck.Error);
        Assert.Equal("1.2.0", fallbackCheck.Release?.Version);
        Assert.Equal(2, requestedUrls.Count);
        Assert.StartsWith("https://github.com/GaTTGeng/Filer/", fallbackCheck.Release?.InstallerAsset?.DownloadUrl);
    }

    [Fact]
    public async Task DownloadUpdate_FallsBackByRequestedTag_WhenSecondaryLatestHasAdvancedToNewerRelease()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var v120Bytes = Encoding.UTF8.GetBytes("fallback-download-binary-payload-v1.2.0");
        var v120Sha256 = Convert.ToHexString(SHA256.HashData(v120Bytes)).ToLowerInvariant();
        var v120Sums = $"{v120Sha256}  Filer-1.2.0-win-x64-setup.exe\n";
        var requestedUrls = new List<string>();

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            requestedUrls.Add(url);

            // Primary mirror still advertises v1.2.0 as latest, then fails during asset download
            if (url.Equals("https://primary.mirror.test/filer/updates/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.2.0", "https://primary.mirror.test/filer/updates", v120Bytes.Length, v120Sums.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.StartsWith("https://primary.mirror.test/filer/updates/releases/download/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            // Secondary GitHub /releases/latest has already moved on to v1.3.0!
            if (url.Equals("https://api.github.com/repos/GaTTGeng/Filer/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.3.0", "https://github.com/GaTTGeng/Filer", 9999, 128);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            // Secondary GitHub /releases/tags/v1.2.0 still hosts the requested v1.2.0 metadata & assets
            if (url.Equals("https://api.github.com/repos/GaTTGeng/Filer/releases/tags/v1.2.0", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.2.0", "https://github.com/GaTTGeng/Filer", v120Bytes.Length, v120Sums.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.Equals("https://github.com/GaTTGeng/Filer/releases/download/v1.2.0/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(v120Sums, Encoding.UTF8, "text/plain"),
                };
            }

            if (url.Equals("https://github.com/GaTTGeng/Filer/releases/download/v1.2.0/Filer-1.2.0-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(v120Bytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var endpoints = new[]
        {
            "https://primary.mirror.test/filer/updates/releases/latest",
            "https://api.github.com/repos/GaTTGeng/Filer/releases/latest",
        };
        using var service = new AppUpdateService(store, env, httpClient, latestReleaseUrls: endpoints);

        var check = await service.CheckForUpdatesAsync();
        Assert.True(check.UpdateAvailable);
        Assert.Equal("1.2.0", check.Release?.Version);

        var downloaded = await service.DownloadUpdateAsync("1.2.0");
        Assert.True(downloaded.Verified);
        Assert.Equal("1.2.0", downloaded.Version);
        Assert.Equal(v120Sha256, downloaded.Sha256);
        Assert.Contains("https://api.github.com/repos/GaTTGeng/Filer/releases/tags/v1.2.0", requestedUrls);
        Assert.DoesNotContain("https://api.github.com/repos/GaTTGeng/Filer/releases/latest", requestedUrls);
        Assert.True(File.Exists(downloaded.FilePath));
        Assert.Equal(UpdateProgressPhases.Ready, service.GetStatus().Progress.Phase);
    }

    [Fact]
    public async Task DownloadUpdate_FallbackDoesNotOverwriteConcurrentNewerCheckResult()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var v120Bytes = Encoding.UTF8.GetBytes("concurrent-v1.2.0-installer");
        var v120Sha = Convert.ToHexString(SHA256.HashData(v120Bytes)).ToLowerInvariant();
        var v120Sums = $"{v120Sha}  Filer-1.2.0-win-x64-setup.exe\n";

        var v130Bytes = Encoding.UTF8.GetBytes("concurrent-v1.3.0-installer");
        var v130Sha = Convert.ToHexString(SHA256.HashData(v130Bytes)).ToLowerInvariant();
        var v130Sums = $"{v130Sha}  Filer-1.3.0-win-x64-setup.exe\n";

        var primaryLatestTag = "v1.2.0";
        var enteredFallbackProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFallbackProbeToContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var httpClient = new HttpClient(new AsyncStubHttpMessageHandler(async (req, ct) =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;

            if (url.Equals("https://primary.mirror.test/filer/updates/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var size = primaryLatestTag == "v1.3.0" ? v130Bytes.Length : v120Bytes.Length;
                var sumsLen = primaryLatestTag == "v1.3.0" ? v130Sums.Length : v120Sums.Length;
                var json = BuildReleaseJson(primaryLatestTag, "https://primary.mirror.test/filer/updates", size, sumsLen);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            // Primary v1.2.0 asset download fails, triggering fallback; primary v1.3.0 download succeeds
            if (url.StartsWith("https://primary.mirror.test/filer/updates/releases/download/v1.2.0/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            if (url.Equals("https://primary.mirror.test/filer/updates/releases/download/v1.3.0/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(v130Sums, Encoding.UTF8, "text/plain"),
                };
            }

            if (url.Equals("https://primary.mirror.test/filer/updates/releases/download/v1.3.0/Filer-1.3.0-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(v130Bytes),
                };
            }

            // Pause fallback probe so a concurrent CheckForUpdatesAsync can publish v1.3.0 first
            if (url.Equals("https://api.github.com/repos/GaTTGeng/Filer/releases/tags/v1.2.0", StringComparison.OrdinalIgnoreCase))
            {
                enteredFallbackProbe.TrySetResult();
                await allowFallbackProbeToContinue.Task.WaitAsync(ct);

                var json = BuildReleaseJson("v1.2.0", "https://github.com/GaTTGeng/Filer", v120Bytes.Length, v120Sums.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.Equals("https://github.com/GaTTGeng/Filer/releases/download/v1.2.0/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(v120Sums, Encoding.UTF8, "text/plain"),
                };
            }

            if (url.Equals("https://github.com/GaTTGeng/Filer/releases/download/v1.2.0/Filer-1.2.0-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(v120Bytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var endpoints = new[]
        {
            "https://primary.mirror.test/filer/updates/releases/latest",
            "https://api.github.com/repos/GaTTGeng/Filer/releases/latest",
        };
        using var service = new AppUpdateService(store, env, httpClient, latestReleaseUrls: endpoints);

        // 1. Initial check discovers v1.2.0
        var initialCheck = await service.CheckForUpdatesAsync();
        Assert.Equal("1.2.0", initialCheck.Release?.Version);

        // 2. Start v1.2.0 download (enters fallback) while a concurrent check discovers v1.3.0
        var download120Task = service.DownloadUpdateAsync("1.2.0");
        await enteredFallbackProbe.Task;

        primaryLatestTag = "v1.3.0";
        var newerCheck = await service.CheckForUpdatesAsync();
        Assert.Equal("1.3.0", newerCheck.Release?.Version);

        allowFallbackProbeToContinue.TrySetResult();
        var downloaded120 = await download120Task;
        Assert.True(downloaded120.Verified);
        Assert.Equal("1.2.0", downloaded120.Version);

        // 3. Cached LastCheck must preserve the newer v1.3.0 check result so downloading v1.3.0 succeeds
        Assert.Equal("1.3.0", service.GetStatus().LastCheck?.Release?.Version);
        var downloaded130 = await service.DownloadUpdateAsync("1.3.0");
        Assert.True(downloaded130.Verified);
        Assert.Equal("1.3.0", downloaded130.Version);
    }

    [Fact]
    public async Task DownloadUpdate_AbortsWithoutFallback_WhenPrimaryFailsSha256IntegrityCheck()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var validBytes = Encoding.UTF8.GetBytes("authentic-installer-bytes");
        var tamperedBytes = Encoding.UTF8.GetBytes("tampered-installer-bytes!");
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();
        var sumsContent = $"{expectedSha256}  Filer-1.2.0-win-x64-setup.exe\n";
        var secondaryCalled = false;

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            {
                secondaryCalled = true;
            }

            if (url.Equals("https://primary.mirror.test/filer/updates/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                var json = BuildReleaseJson("v1.2.0", "https://primary.mirror.test/filer/updates", validBytes.Length, sumsContent.Length);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }

            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sumsContent, Encoding.UTF8, "text/plain"),
                };
            }

            if (url.EndsWith("/Filer-1.2.0-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(tamperedBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var endpoints = new[]
        {
            "https://primary.mirror.test/filer/updates/releases/latest",
            "https://api.github.com/repos/GaTTGeng/Filer/releases/latest",
        };
        using var service = new AppUpdateService(store, env, httpClient, latestReleaseUrls: endpoints);

        await service.CheckForUpdatesAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync("1.2.0"));
        Assert.Contains("SHA256", ex.Message);
        Assert.False(secondaryCalled);
        Assert.Empty(Directory.GetFiles(env.UpdatesCacheDirectory));
    }

    [Fact]
    public async Task BridgeDispatcher_ExposesUpdateRpcMethodsAndEmitsProgressEvents()
    {
        var store = AppConfigStore.CreateInMemory();
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var installerBytes = Encoding.UTF8.GetBytes("bridge-update-test-bytes");
        using var httpClient = new HttpClient(CreateMockReleaseHandler("v1.3.0", installerBytes));
        using var updateService = new AppUpdateService(store, env, httpClient);
        using var dispatcher = new BridgeDispatcher(appConfigStore: store, updateService: updateService);

        var emittedEvents = new List<string>();
        dispatcher.EventPublished += json => emittedEvents.Add(json);

        var checkResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("1"),
            Method = "app.checkForUpdates",
        });
        Assert.Null(checkResp.Error);

        var downloadResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("2"),
            Method = "app.downloadUpdate",
            Params = JsonSerializer.SerializeToElement(new { version = "1.3.0" }),
        });
        Assert.Null(downloadResp.Error);
        Assert.Contains(emittedEvents, e => e.Contains("\"app.updateProgress\"", StringComparison.Ordinal));

        var configResp = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("3"),
            Method = "config.updateUpdates",
            Params = JsonSerializer.SerializeToElement(new { autoCheckOnStartup = false, skippedVersion = "1.3.0" }),
        });
        Assert.Null(configResp.Error);
        Assert.False(store.GetSnapshot().Updates.AutoCheckOnStartup);
        Assert.Equal("1.3.0", store.GetSnapshot().Updates.SkippedVersion);
    }

    private const string PreviewVersion = "1.2.0-release.g0123456789ab";
    private const string PreviewSha = "0123456789abcdef0123456789abcdef01234567";
    private const string Mirror = "https://mirror.test/filer/updates";
    private static readonly byte[] PreviewBytes = "verified preview"u8.ToArray();

    private static JsonObject PreviewJson(string sha = PreviewSha, int days = -1, bool github = false,
        string versionBase = "1.2.0")
    {
        var root = github ? "https://github.com/GaTTGeng/Filer" : Mirror + "/preview";
        var dto = JsonNode.Parse(BuildReleaseJson($"v{versionBase}-release.g{sha[..12]}", root, PreviewBytes.Length, 90))!.AsObject();
        dto["id"] = 123L;
        dto["prerelease"] = true;
        dto["target_commitish"] = sha;
        dto["published_at"] = DateTimeOffset.UtcNow.AddDays(days);
        return dto;
    }

    private static HttpResponseMessage JsonReply(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage PreviewReply(HttpRequestMessage request)
    {
        var url = request.RequestUri!.AbsoluteUri;
        var installer = $"Filer-{PreviewVersion}-win-x64-setup.exe";
        var sha = Convert.ToHexString(SHA256.HashData(PreviewBytes)).ToLowerInvariant();
        return url switch
        {
            Mirror + "/preview/releases/latest" => JsonReply(PreviewJson()),
            _ when url.EndsWith("/SHA256SUMS.txt") => new(HttpStatusCode.OK)
                { Content = new StringContent($"{sha}  {installer}\n") },
            _ when url.EndsWith("/" + installer) => new(HttpStatusCode.OK)
                { Content = new ByteArrayContent(PreviewBytes) },
            _ => new(HttpStatusCode.NotFound),
        };
    }

    [Fact]
    public async Task PreviewUsesPublicationOrder_NotHashOrSemver_AndRejectsWrongChannelOrSha()
    {
        var env = new FakeUpdateEnvironment("1.1.0", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var old = PreviewJson(new string('f', 40), -2);
        var draft = PreviewJson(new string('9', 40), 0, github: true);
        draft["draft"] = true;
        var wrong = PreviewJson(new string('5', 40), 0, github: true);
        wrong["target_commitish"] = PreviewSha;
        var misplacedAsset = PreviewJson(new string('4', 40), 0, github: true);
        misplacedAsset["assets"]![0]!["browser_download_url"] = "https://mirror.test/releases/latest/setup.exe";
        var stable = JsonNode.Parse(BuildReleaseJson("v9.9.9", Mirror, 1, 1));
        var github = new JsonArray(draft, wrong, misplacedAsset, stable, PreviewJson(github: true));
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
            req.RequestUri!.AbsoluteUri switch
            {
                Mirror + "/preview/releases/latest" => JsonReply(old),
                "https://api.github.com/repos/GaTTGeng/Filer/releases?per_page=100" => JsonReply(github),
                _ => new(HttpStatusCode.NotFound),
            }));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client,
            latestReleaseUrls: [Mirror + "/releases/latest", AppUpdateService.DefaultGitHubLatestReleaseUrl]);
        service.UpdatePreferences(new() { PreviewEnabled = true });
        var result = await service.CheckForUpdatesAsync();
        Assert.True(result.UpdateAvailable);
        Assert.Equal(PreviewSha, result.Release!.CommitSha);
        Assert.Equal(PreviewVersion, result.Release.Version);
    }

    [Theory]
    [InlineData("1.3.1", "1.2.0")]
    [InlineData("1.3.1", "1.3.1")]
    [InlineData("1.3.2-release.gaaaaaaaaaaaa", "1.3.1")]
    public async Task PreviewRejectsDowngradeEvenIfPublishedLater(string current, string olderBase)
    {
        var env = new FakeUpdateEnvironment(current, _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var older = PreviewJson(new string('c', 40), 0, github: true, versionBase: olderBase);
        using var client = new HttpClient(new StubHttpMessageHandler(_ => JsonReply(new JsonArray(older.DeepClone()))));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client,
            AppUpdateService.DefaultGitHubLatestReleaseUrl);
        service.UpdatePreferences(new() { PreviewEnabled = true });

        var result = await service.CheckForUpdatesAsync();

        Assert.False(result.UpdateAvailable);
        Assert.Null(result.Release);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DownloadUpdateAsync($"v{olderBase}-release.gcccccccccccc"));
    }

    [Fact]
    public async Task OlderPreviewCannotHideTheNextReleaseLine()
    {
        var env = new FakeUpdateEnvironment("1.3.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var old = PreviewJson(new string('a', 40), 0, github: true, versionBase: "1.2.0");
        var next = PreviewJson(github: true, versionBase: "1.3.2");
        using var client = new HttpClient(new StubHttpMessageHandler(_ =>
            JsonReply(new JsonArray(old.DeepClone(), next.DeepClone()))));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client,
            AppUpdateService.DefaultGitHubLatestReleaseUrl);
        service.UpdatePreferences(new() { PreviewEnabled = true });

        var result = await service.CheckForUpdatesAsync();

        Assert.True(result.UpdateAvailable);
        Assert.Equal("1.3.2-release.g0123456789ab", result.Release!.Version);
    }

    [Fact]
    public async Task MachineCanRevealOnlyTheVerifiedCurrentPackageWithoutInstalling()
    {
        var env = new FakeUpdateEnvironment("1.1.0", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.Machine);
        using var client = new HttpClient(new StubHttpMessageHandler(PreviewReply));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client, Mirror + "/releases/latest");
        service.UpdatePreferences(new() { PreviewEnabled = true });
        await service.CheckForUpdatesAsync();
        var revealed = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevealDownloadedUpdateAsync(PreviewVersion, revealed.Add, default));

        var download = await service.DownloadUpdateAsync(PreviewVersion);
        Assert.True(download.Verified);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevealDownloadedUpdateAsync("1.2.1", revealed.Add, default));
        await service.RevealDownloadedUpdateAsync(PreviewVersion, revealed.Add, default);
        Assert.Equal(download.FilePath, Assert.Single(revealed));
        Assert.Null(env.LaunchedInstallerPath);

        await File.WriteAllTextAsync(download.FilePath, "changed after download");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevealDownloadedUpdateAsync(PreviewVersion, revealed.Add, default));
        service.UpdatePreferences(new() { PreviewEnabled = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevealDownloadedUpdateAsync(PreviewVersion, revealed.Add, default));
        Assert.Single(revealed);
    }

    [Fact]
    public async Task PreviewRpcPersistsSelectionAndNeverReinstallsCurrentBuild()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var store = new AppConfigStore(path);
        var env = new FakeUpdateEnvironment(PreviewVersion, _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        using var client = new HttpClient(new StubHttpMessageHandler(PreviewReply));
        using var service = new AppUpdateService(store, env, client, Mirror + "/releases/latest");
        using var dispatcher = new BridgeDispatcher(appConfigStore: store, updateService: service);
        var response = await dispatcher.DispatchAsync(new RpcRequest
        {
            Id = JsonSerializer.SerializeToElement("1"),
            Method = "config.updateUpdates",
            Params = JsonSerializer.SerializeToElement(new { previewEnabled = true }),
        });
        Assert.Null(response.Error);
        Assert.True(new AppConfigStore(path).GetSnapshot().Updates.PreviewEnabled);
        var check = await service.CheckForUpdatesAsync(includeSkipped: true);
        Assert.Equal(PreviewVersion, check.Release!.Version);
        Assert.False(check.UpdateAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync(PreviewVersion));
        Assert.Null(env.LaunchedInstallerPath);
    }

    [Theory]
    [InlineData(-1, 200)]
    [InlineData(0, 122)]
    public async Task ManuallyInstalledPreviewRemembersPublicationBeforeMirrorFallsBehind(int offset, int releaseId)
    {
        var path = Path.Combine(_tempDir, "config.json");
        var env = new FakeUpdateEnvironment(PreviewVersion, _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var current = PreviewJson(github: true);
        var mirror = PreviewJson(new string('f', 40));
        var published = DateTimeOffset.UtcNow.AddDays(-1);
        current["published_at"] = published;
        mirror["published_at"] = published.AddSeconds(offset);
        mirror["id"] = releaseId;
        var online = true;
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
            req.RequestUri!.Host == "mirror.test" ? JsonReply(mirror) :
            online ? JsonReply(new JsonArray(current.DeepClone())) : new(HttpStatusCode.ServiceUnavailable)));
        string[] sources = [Mirror + "/releases/latest", AppUpdateService.DefaultGitHubLatestReleaseUrl];
        using (var service = new AppUpdateService(new AppConfigStore(path), env, client, latestReleaseUrls: sources))
        {
            service.UpdatePreferences(new() { PreviewEnabled = true });
            var initial = await service.CheckForUpdatesAsync();
            Assert.Equal(PreviewVersion, initial.Release!.Version);
            Assert.False(initial.UpdateAvailable);
        }

        online = false;
        using var restarted = new AppUpdateService(new AppConfigStore(path), env, client, latestReleaseUrls: sources);
        var stale = await restarted.CheckForUpdatesAsync(includeSkipped: true);
        Assert.Null(stale.Error);
        Assert.False(stale.UpdateAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.DownloadUpdateAsync(stale.Release!.Version));

        mirror = PreviewJson(new string('4', 40));
        mirror["published_at"] = published;
        mirror["id"] = 124;
        Assert.True((await restarted.CheckForUpdatesAsync()).UpdateAvailable);
        Assert.Equal(123L, new AppConfigStore(path).GetSnapshot().Updates.PreviewReleaseId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreviewRemembersInstalledPublicationEvenWhenAnotherFeedHasANewerUpdate(bool installedOnMirror)
    {
        var path = Path.Combine(_tempDir, "config.json");
        var env = new FakeUpdateEnvironment(PreviewVersion, _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var published = DateTimeOffset.UtcNow.AddDays(-3);
        var running = PreviewJson(github: !installedOnMirror);
        running["published_at"] = published;
        var newer = PreviewJson(new string('d', 40), github: installedOnMirror);
        newer["published_at"] = published.AddDays(1);
        newer["id"] = 124;
        var mirror = installedOnMirror ? running : newer;
        var github = installedOnMirror ? newer : running;
        var online = true;
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
            req.RequestUri!.Host == "mirror.test" ? JsonReply(mirror) :
            online ? JsonReply(new JsonArray(github.DeepClone())) : new(HttpStatusCode.ServiceUnavailable)));
        string[] sources = [Mirror + "/releases/latest", AppUpdateService.DefaultGitHubLatestReleaseUrl];
        var store = new AppConfigStore(path);
        using (var service = new AppUpdateService(store, env, client, latestReleaseUrls: sources))
        {
            service.UpdatePreferences(new() { PreviewEnabled = true });
            var initial = await service.CheckForUpdatesAsync();
            Assert.True(initial.UpdateAvailable);
            Assert.Equal("1.2.0-release.gdddddddddddd", initial.Release!.Version);
        }

        online = false;
        mirror = PreviewJson(new string('c', 40));
        mirror["published_at"] = published.AddDays(-1);
        using var restarted = new AppUpdateService(new AppConfigStore(path), env, client, latestReleaseUrls: sources);
        var stale = await restarted.CheckForUpdatesAsync();
        Assert.False(stale.UpdateAvailable);
        Assert.Equal(published, store.GetSnapshot().Updates.PreviewPublishedAtUtc);
        Assert.Equal(123L, store.GetSnapshot().Updates.PreviewReleaseId);
    }

    [Fact]
    public async Task SwitchingOffInvalidatesInFlightDownloadAndRejectsPreviouslyVerifiedInstaller()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = true;
        using var client = new HttpClient(new AsyncStubHttpMessageHandler(async (req, ct) =>
        {
            if (block && req.RequestUri!.AbsolutePath.EndsWith("setup.exe"))
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return PreviewReply(req);
        }));
        var env = new FakeUpdateEnvironment("1.0.0", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client, Mirror + "/releases/latest");
        service.UpdatePreferences(new() { PreviewEnabled = true });
        await service.CheckForUpdatesAsync();
        var download = service.DownloadUpdateAsync(PreviewVersion);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.UpdatePreferences(new() { PreviewEnabled = false });
        service.UpdatePreferences(new() { PreviewEnabled = true });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Null(service.GetStatus().LastCheck);
        Assert.Equal(UpdateProgressPhases.Idle, service.GetStatus().Progress.Phase);
        block = false;
        await service.CheckForUpdatesAsync();
        Assert.True((await service.DownloadUpdateAsync(PreviewVersion)).Verified);
        service.UpdatePreferences(new() { PreviewEnabled = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InstallUpdateAsync(PreviewVersion));
        Assert.Null(env.LaunchedInstallerPath);
    }

    [Fact]
    public async Task StableReturnIgnoresOlderPublicationsAndClearsOnlyAfterRestartOnSelectedStableBuild()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var env = new FakeUpdateEnvironment("9.9.9-release.gffffffffffff", _tempDir,
            UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var stable = JsonNode.Parse(BuildReleaseJson("v1.3.1", Mirror, PreviewBytes.Length, 100))!;
        var assets = CreateMockReleaseHandler("v1.3.1", PreviewBytes);
        using var assetsClient = new HttpClient(assets);
        using var client = new HttpClient(new AsyncStubHttpMessageHandler((req, ct) =>
            req.RequestUri!.AbsolutePath.EndsWith("/releases/latest")
                ? Task.FromResult(JsonReply(stable))
                : assetsClient.GetAsync(req.RequestUri, ct)));
        using var service = new AppUpdateService(new AppConfigStore(path), env, client, Mirror + "/releases/latest");
        service.UpdatePreferences(new() { PreviewEnabled = true });
        var off = service.UpdatePreferences(new() { PreviewEnabled = false });
        Assert.NotNull(off.StableReturnAfterUtc);
        stable["published_at"] = off.StableReturnAfterUtc.Value.AddMinutes(-1);
        Assert.False((await service.CheckForUpdatesAsync(includeSkipped: true)).UpdateAvailable);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync("1.3.1"));
        stable["published_at"] = off.StableReturnAfterUtc.Value.AddSeconds(1);
        using var restarted = new AppUpdateService(new AppConfigStore(path), env, client, Mirror + "/releases/latest");
        Assert.True((await restarted.CheckForUpdatesAsync()).UpdateAvailable);
        await restarted.DownloadUpdateAsync("1.3.1");
        Assert.True((await restarted.InstallUpdateAsync("1.3.1")).Launched);
        Assert.NotNull(new AppConfigStore(path).GetSnapshot().Updates.StableReturnAfterUtc);
        var installed = new FakeUpdateEnvironment("1.3.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        installed.IsTrial = true;
        using var confirmed = new AppUpdateService(new AppConfigStore(path), installed, client);
        Assert.NotNull(confirmed.GetStatus().Preferences.StableReturnAfterUtc);
        confirmed.ConfirmStartup();
        Assert.Null(confirmed.GetStatus().Preferences.StableReturnAfterUtc);
        Assert.Null(confirmed.GetStatus().Preferences.StableInstallTarget);
    }

    [Fact]
    public async Task StableReturnAfterOfflinePeriodFindsFirstApplicableReleaseOnOlderPages()
    {
        var env = new FakeUpdateEnvironment("3.0.0-release.gaaaaaaaaaaaa", _tempDir,
            UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var store = AppConfigStore.CreateInMemory();
        store.UpdateUpdatePreferences(new() { PreviewEnabled = true });
        var cutoff = store.UpdateUpdatePreferences(new() { PreviewEnabled = false }).StableReturnAfterUtc!.Value;
        JsonObject Stable(string tag, int day)
        {
            var dto = JsonNode.Parse(BuildReleaseJson(tag, "https://github.com/GaTTGeng/Filer", 400, 100))!.AsObject();
            dto["published_at"] = cutoff.AddDays(day);
            return dto;
        }

        var draft = Stable("v1.1.0", 1);
        draft["draft"] = true;
        var incomplete = Stable("v1.1.1", 1);
        incomplete["assets"] = new JsonArray();
        var pages = new List<string>();
        using var client = new HttpClient(new StubHttpMessageHandler(request =>
        {
            var url = request.RequestUri!;
            pages.Add(url.AbsoluteUri);
            if (url.Query.EndsWith("page=1"))
            {
                var response = JsonReply(new JsonArray(Stable("v1.3.0", 3), PreviewJson()));
                response.Headers.TryAddWithoutValidation("Link", "<https://example.invalid/ignore>; rel=\"next\"");
                return response;
            }
            if (url.Query.EndsWith("page=2"))
            {
                return JsonReply(new JsonArray(draft, incomplete, Stable("v1.2.0", 2), Stable("v1.0.0", -1)));
            }
            return JsonReply(Stable("v1.3.0", 3));
        }));
        using var service = new AppUpdateService(store, env, client, AppUpdateService.DefaultGitHubLatestReleaseUrl);
        var check = await service.CheckForUpdatesAsync();
        Assert.True(check.UpdateAvailable);
        Assert.Equal("1.2.0", check.Release!.Version);
        Assert.Equal(2, pages.Count);
        Assert.All(pages, url => Assert.StartsWith("https://api.github.com/repos/GaTTGeng/Filer/releases?", url));
    }

    [Theory]
    [InlineData("1.4.2", "1.4.2")]
    [InlineData("1.4.0", null)]
    [InlineData("1.4.3", null)]
    public async Task MachineStableReturnSelectsOnlyTheAuthorizedReleaseFromHistory(
        string authorizedVersion, string? expected)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7);
        JsonObject Stable(string tag, int day)
        {
            var dto = JsonNode.Parse(BuildReleaseJson(tag, "https://github.com/GaTTGeng/Filer", 400, 100))!.AsObject();
            dto["published_at"] = cutoff.AddDays(day);
            return dto;
        }

        var pages = new List<string>();
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var query = req.RequestUri!.Query;
            pages.Add(query);
            if (query.EndsWith("page=1"))
            {
                var next = JsonReply(new JsonArray(Stable("v1.4.1", 1)));
                next.Headers.TryAddWithoutValidation("Link", "<https://example.invalid/ignored>; rel=\"next\"");
                return next;
            }
            return JsonReply(new JsonArray(Stable("v1.4.0", -1), Stable("v1.4.2", 2), Stable("v1.4.4", 3)));
        }));
        var endpoint = AppUpdateService.DefaultGitHubLatestReleaseUrl;
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), httpClient: client,
            latestReleaseUrl: endpoint);
        var current = new SemanticVersion(1, 4, 0, "release.gaaaaaaaaaaaa");
        var result = await service.ProbeStableReturnAsync(endpoint, cutoff, current, CancellationToken.None,
            authorizedVersion);
        Assert.Equal(expected, result.Release?.Version);
        Assert.Equal(2, pages.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinaryStableMachineUpdateLooksForTheExactSignedTag(bool authorizedAssetExists)
    {
        var endpoint = AppUpdateService.DefaultGitHubLatestReleaseUrl;
        const string tag = "v1.4.2";
        var calls = new List<string>();
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (path.EndsWith("/tags/" + tag, StringComparison.Ordinal))
                return authorizedAssetExists
                    ? JsonReply(JsonNode.Parse(BuildReleaseJson(tag, "https://github.com/GaTTGeng/Filer", 400, 100))!)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            return JsonReply(JsonNode.Parse(BuildReleaseJson("v1.4.3", "https://github.com/GaTTGeng/Filer", 400, 100))!);
        }));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), httpClient: client,
            latestReleaseUrl: endpoint);

        var result = await service.ProbeMachineReleaseAsync(endpoint, "1.4.2", new SemanticVersion(1, 4, 1),
            CancellationToken.None);
        Assert.EndsWith("/releases/tags/" + tag, calls[0]);
        if (authorizedAssetExists)
        {
            Assert.Equal("1.4.2", result.Release?.Version);
            Assert.Single(calls);
        }
        else
        {
            Assert.Null(result.Release);
            Assert.Equal(2, calls.Count);
            Assert.EndsWith("/releases/latest", calls[1]);
        }
    }

    [Fact]
    public async Task BusyTransferGateCanBeCancelledAndRetriedBeforeVerifiedHandoff()
    {
        var env = new FakeUpdateEnvironment("1.0.0", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        using var manager = new TransferManager(new StorageRegistry());
        using var client = new HttpClient(new StubHttpMessageHandler(PreviewReply));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client,
            Mirror + "/releases/latest", transfers: manager);
        service.UpdatePreferences(new() { PreviewEnabled = true });
        await service.CheckForUpdatesAsync();
        await service.DownloadUpdateAsync(PreviewVersion);
        Assert.True(manager.TryBeginUpdate());
        var pending = service.InstallUpdateAsync(PreviewVersion);
        Assert.Equal(UpdateProgressPhases.Waiting, service.GetStatus().Progress.Phase);
        Assert.False(env.ShutdownRequested);
        Assert.True(service.CancelDownload());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Null(env.LaunchedInstallerPath);
        manager.AbortUpdate();
        Assert.True((await service.InstallUpdateAsync(PreviewVersion)).Launched);
        Assert.True(env.ShutdownRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrOfflinePreviewDoesNotUseStable(bool offline)
    {
        var env = new FakeUpdateEnvironment("1.0.0", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        using var client = new HttpClient(new StubHttpMessageHandler(req =>
            offline ? throw new HttpRequestException("offline")
                : JsonReply(JsonNode.Parse(BuildReleaseJson("v2.4.0", Mirror, 1, 1))!)));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, client, Mirror + "/releases/latest");
        service.UpdatePreferences(new() { PreviewEnabled = true });
        var check = await service.CheckForUpdatesAsync();
        Assert.False(check.UpdateAvailable);
        Assert.Null(check.Release);
        Assert.NotNull(check.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync());
        Assert.Null(env.LaunchedInstallerPath);
    }

    [Fact]
    public async Task TransferQueuedDuringPreparation_DelaysRestartAndBlocksNewWorkAfterHandoff()
    {
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var registry = new StorageRegistry();
        registry.Register(new LocalStorageProvider(new LocalDriveSnapshot
        {
            VolumeId = "test", Name = "test", RootNativePath = _tempDir,
            DriveType = LocalDriveType.Fixed, FileSystem = "NTFS", IsReady = true,
            FreeBytes = 1_000_000, TotalBytes = 2_000_000,
        }));
        using var manager = new TransferManager(registry);
        using var http = new HttpClient(CreateMockReleaseHandler("v1.3.0", PreviewBytes));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, http, transfers: manager);
        await service.CheckForUpdatesAsync();
        await service.DownloadUpdateAsync();

        // Run the restart request while the new task is queued, before the worker can finish.
        Task<UpdateInstallResult>? restart = null;
        manager.TaskUpdated += (_, task) =>
        {
            if (task.Status == TransferTaskStatus.Pending) restart = service.InstallUpdateAsync();
        };
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "source.txt"), "complete me");
        TransferEnqueueRequest Copy(string path) => new()
        {
            Source = StorageAddress.Create("test", "/source.txt"),
            Destination = StorageAddress.Create("test", path),
            Operation = TransferOperationKind.Copy,
        };
        await manager.EnqueueAsync(Copy("/done.txt"));
        Assert.NotNull(restart);
        Assert.False(env.ShutdownRequested);
        Assert.Equal(UpdateProgressPhases.Waiting, service.GetStatus().Progress.Phase);
        await restart.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("complete me", await File.ReadAllTextAsync(Path.Combine(_tempDir, "done.txt")));
        Assert.True(env.ShutdownRequested);
        await Assert.ThrowsAsync<StorageException>(() => manager.EnqueueAsync(Copy("/late.txt")));
    }

    [Fact]
    public async Task UntrustedReleaseDirectory_IsNotDownloadedOrExecuted()
    {
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User);
        var calls = 0;
        using var http = new HttpClient(new StubHttpMessageHandler(_ =>
        {
            calls++;
            return JsonReply(JsonNode.Parse(BuildReleaseJson("v1.2.0", "https://other.invalid", 10, 20))!);
        }));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, http);
        await service.CheckForUpdatesAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadUpdateAsync());
        Assert.Contains("可信发布目录", error.Message);
        Assert.Equal(1, calls);
        Assert.False(env.ShutdownRequested);
    }

    [Fact]
    public async Task InterruptedPreviewIsReportedWithoutLosingManualRetry()
    {
        var env = new FakeUpdateEnvironment("1.0.1", _tempDir, UpdateInstallKinds.Installed, UpdateInstallScopes.User)
            { Interrupted = true };
        using var http = new HttpClient(new StubHttpMessageHandler(PreviewReply));
        using var service = new AppUpdateService(AppConfigStore.CreateInMemory(), env, http, Mirror + "/releases/latest");
        service.UpdatePreferences(new() { PreviewEnabled = true });
        var check = await service.CheckForUpdatesAsync();
        Assert.True(check.RestartInterrupted);
        Assert.True(check.UpdateAvailable);
        Assert.False(env.ShutdownRequested);
    }

    private static string BuildReleaseJson(
        string tagName,
        string baseUrl,
        int installerSize,
        int sumsSize)
    {
        var version = tagName.TrimStart('v', 'V');
        var installerName = $"Filer-{version}-win-x64-setup.exe";
        var portableName = $"Filer-{version}-win-x64-portable.zip";
        var trimmedBase = baseUrl.TrimEnd('/');

        return JsonSerializer.Serialize(new
        {
            tag_name = tagName,
            name = $"Filer {tagName}",
            body = $"## Release {tagName}",
            html_url = $"{trimmedBase}/releases/tag/{tagName}",
            draft = false,
            prerelease = false,
            published_at = DateTimeOffset.UtcNow,
            assets = new object[]
            {
                new
                {
                    name = installerName,
                    size = installerSize,
                    browser_download_url = $"{trimmedBase}/releases/download/{tagName}/{installerName}",
                },
                new
                {
                    name = portableName,
                    size = 1024,
                    browser_download_url = $"{trimmedBase}/releases/download/{tagName}/{portableName}",
                },
                new
                {
                    name = "SHA256SUMS.txt",
                    size = sumsSize,
                    browser_download_url = $"{trimmedBase}/releases/download/{tagName}/SHA256SUMS.txt",
                },
            },
        });
    }

    private static StubHttpMessageHandler CreateMockReleaseHandler(
        string tagName,
        byte[] installerBytes,
        string? overrideSha256 = null)
    {
        var version = tagName.TrimStart('v', 'V');
        var installerName = $"Filer-{version}-win-x64-setup.exe";
        var portableName = $"Filer-{version}-win-x64-portable.zip";
        var sha256 = overrideSha256 ?? Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        var sumsContent = $"{sha256}  {installerName}\n{new string('f', 64)}  {portableName}\n";

        var releaseJson = JsonSerializer.Serialize(new
        {
            tag_name = tagName,
            name = $"Filer {tagName}",
            body = "## What's New\n- Built-in auto-updater\n- Bug fixes",
            html_url = $"https://github.com/GaTTGeng/Filer/releases/tag/{tagName}",
            draft = false,
            prerelease = false,
            published_at = DateTimeOffset.UtcNow,
            assets = new object[]
            {
                new
                {
                    name = installerName,
                    size = installerBytes.Length,
                    browser_download_url = $"https://github.com/GaTTGeng/Filer/releases/download/{tagName}/{installerName}",
                },
                new
                {
                    name = portableName,
                    size = 1024,
                    browser_download_url = $"https://github.com/GaTTGeng/Filer/releases/download/{tagName}/{portableName}",
                },
                new
                {
                    name = "SHA256SUMS.txt",
                    size = sumsContent.Length,
                    browser_download_url = $"https://github.com/GaTTGeng/Filer/releases/download/{tagName}/SHA256SUMS.txt",
                },
            },
        });

        return new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri?.ToString() ?? string.Empty;
            if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json"),
                };
            }

            if (url.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sumsContent, Encoding.UTF8, "text/plain"),
                };
            }

            if (url.EndsWith(installerName, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(installerBytes),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }

    private sealed class AsyncStubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return responder(request, cancellationToken);
        }
    }

    private sealed class FakeUpdateEnvironment : IUpdateEnvironment
    {
        private readonly string _installKind;
        private readonly string _installScope;

        public FakeUpdateEnvironment(string currentVersion, string tempRoot, string installKind, string installScope)
        {
            CurrentVersion = currentVersion;
            InstallDirectory = Path.Combine(tempRoot, "app");
            UpdatesCacheDirectory = Path.Combine(tempRoot, "updates");
            Directory.CreateDirectory(InstallDirectory);
            Directory.CreateDirectory(UpdatesCacheDirectory);
            _installKind = installKind;
            _installScope = installScope;
        }

        public string CurrentVersion { get; }
        public string InstallDirectory { get; }
        public string UpdatesCacheDirectory { get; }

        public string? LaunchedInstallerPath { get; private set; }
        public string? OpenedUrl { get; private set; }
        public bool ShutdownRequested { get; private set; }

        public UpdateInstallationInfo DetectInstallation() => new(_installKind, _installScope, InstallDirectory);

        public bool IsTrial { get; set; }
        public bool Interrupted { get; set; }
        public void ConfirmStartup() => IsTrial = false;
        public string? ManualUpdateReason(string version, string? installerPath = null) =>
            _installScope == UpdateInstallScopes.User ? null : "手动更新";
        public bool BackgroundUpdateSupported { get; set; }
        public bool SupportsBackgroundUpdate(string installerPath) => BackgroundUpdateSupported;
        public bool RestartInterrupted(string version) => Interrupted;
        public void PrepareRestart(string installerPath, string version)
        {
            LaunchedInstallerPath = installerPath;
        }

        public void OpenUrl(string url) => OpenedUrl = url;

        public void RequestAppShutdown() => ShutdownRequested = true;
    }
}
