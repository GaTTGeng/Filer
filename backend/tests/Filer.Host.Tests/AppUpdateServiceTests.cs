using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Host;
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
    public async Task DownloadAndInstall_VerifiesSha256AndLaunchesSilentInstallerWithMatchingScope()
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

        var installResult = await service.InstallUpdateAsync("1.2.0");
        Assert.True(installResult.Launched);
        Assert.Equal(UpdateInstallScopes.Machine, installResult.InstallScope);
        Assert.Equal(downloaded.FilePath, env.LaunchedInstallerPath);
        Assert.True(env.LaunchedWithElevation);
        Assert.Contains("/SILENT", env.LaunchedArguments);
        Assert.Contains("/CLOSEAPPLICATIONS", env.LaunchedArguments);
        Assert.Contains("/FILER_AUTOSTART", env.LaunchedArguments);
        Assert.Contains("/ALLUSERS", env.LaunchedArguments);
        Assert.Contains($"/DIR=\"{env.InstallDirectory}\"", env.LaunchedArguments);
        Assert.True(env.ShutdownRequested);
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
                    browser_download_url = $"https://example.invalid/downloads/{installerName}",
                },
                new
                {
                    name = portableName,
                    size = 1024,
                    browser_download_url = $"https://example.invalid/downloads/{portableName}",
                },
                new
                {
                    name = "SHA256SUMS.txt",
                    size = sumsContent.Length,
                    browser_download_url = "https://example.invalid/downloads/SHA256SUMS.txt",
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
        public string? LaunchedArguments { get; private set; }
        public bool LaunchedWithElevation { get; private set; }
        public string? OpenedUrl { get; private set; }
        public bool ShutdownRequested { get; private set; }

        public UpdateInstallationInfo DetectInstallation() => new(_installKind, _installScope, InstallDirectory);

        public void LaunchInstaller(string installerPath, string arguments, bool requireElevation)
        {
            LaunchedInstallerPath = installerPath;
            LaunchedArguments = arguments;
            LaunchedWithElevation = requireElevation;
        }

        public void OpenUrl(string url) => OpenedUrl = url;

        public void RequestAppShutdown() => ShutdownRequested = true;
    }
}
