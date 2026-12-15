using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;

namespace Filer.Host.Tests;

public sealed class WindowsGatewayProxyTests
{
    [Theory]
    [InlineData(null, "1")]
    [InlineData("HTTP_PROXY", "1")]
    [InlineData("https_proxy", "0")]
    [InlineData("ALL_PROXY", "0")]
    public void EnablesPerTargetGoogleRoutingUnlessAnExplicitHttpsProxyIsPresent(string? key, string expected)
    {
        var environment = new Dictionary<string, string?>();
        if (key is not null) environment[key] = "http://127.0.0.1:7890";

        WindowsGatewayProxy.ConfigureGoogleRouting(environment);

        Assert.Equal(expected, environment["FILER_GOOGLE_WINDOWS_PROXY"]);
        if (key is not null) Assert.Equal("http://127.0.0.1:7890", environment[key]);
    }

    [Fact]
    public void UsesWindowsHttpsProxyAndPreservesLocalBypasses()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["NO_PROXY"] = "example.invalid",
        };

        Assert.True(WindowsGatewayProxy.ApplyStaticSettings(environment,
            "http=127.0.0.1:8881;https=127.0.0.1:8882", "localhost;127.*;192.168.*;*.corp.invalid"));
        Assert.Equal("http://127.0.0.1:8882", environment["HTTPS_PROXY"]);
        Assert.False(environment.ContainsKey("HTTP_PROXY"));
        var bypass = environment["NO_PROXY"]!.Split(',');
        Assert.Contains("localhost", bypass);
        Assert.Contains("127.0.0.1", bypass);
        Assert.Contains("127.0.0.0/8", bypass);
        Assert.Contains("192.168.0.0/16", bypass);
        Assert.Contains(".corp.invalid", bypass);
        Assert.Contains("example.invalid", bypass);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "http://config.invalid/proxy.pac")]
    public void AutomaticWindowsSettingsPreventStaticFallback(bool autoDetect, string? autoConfigUrl)
    {
        var environment = new Dictionary<string, string?>();
        Assert.False(WindowsGatewayProxy.ApplyWindowsSettings(environment, autoDetect, autoConfigUrl,
            "127.0.0.1:8888", null));
        Assert.Empty(environment);
    }

    [Fact]
    public void EffectiveManualWindowsSettingsEnableStaticProxy()
    {
        var environment = new Dictionary<string, string?>();
        Assert.True(WindowsGatewayProxy.ApplyWindowsSettings(environment, false, null, "127.0.0.1:8888", null));
        Assert.Equal("http://127.0.0.1:8888", environment["HTTPS_PROXY"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("localhost,127.0.0.1,::1")]
    public void DeclinesNewHttpsBypassesWhenHttpProxyIsExplicit(string? existingBypass)
    {
        var environment = new Dictionary<string, string?> { ["http_proxy"] = "http://127.0.0.1:8001" };
        if (existingBypass is not null) environment["no_proxy"] = existingBypass;
        var original = environment.ToArray();

        Assert.False(WindowsGatewayProxy.ApplyStaticSettings(environment, "127.0.0.1:8888", "192.168.*"));
        Assert.Equal(original, environment.ToArray());
    }

    [Fact]
    public void KeepsExistingHttpProxyAndBypassesWhenTheyAlreadyCoverTheImport()
    {
        const string existingBypass = "localhost, 127.0.0.1, ::1, 192.168.0.0/16, .existing.invalid";
        var environment = new Dictionary<string, string?>
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:8001",
            ["no_proxy"] = existingBypass,
        };

        Assert.True(WindowsGatewayProxy.ApplyStaticSettings(environment, "127.0.0.1:8888", "192.168.*"));
        Assert.Equal("http://127.0.0.1:8888", environment["HTTPS_PROXY"]);
        Assert.Equal("http://127.0.0.1:8001", environment["HTTP_PROXY"]);
        Assert.Equal(existingBypass, environment["no_proxy"]);
        Assert.False(environment.ContainsKey("NO_PROXY"));
    }

    [Theory]
    [InlineData("https_proxy")]
    [InlineData("ALL_PROXY")]
    public void ExplicitProxyOverridesTakePrecedence(string key)
    {
        var environment = new Dictionary<string, string?> { [key] = "http://127.0.0.1:9999" };
        Assert.False(WindowsGatewayProxy.ApplyStaticSettings(environment, "127.0.0.1:8888", null));
        Assert.Single(environment);
        Assert.Equal("http://127.0.0.1:9999", environment[key]);
    }

    [Theory]
    [InlineData("127.0.0.1:8888", "<local>")]
    [InlineData("127.0.0.1:8888", "private.example")]
    [InlineData("http=userhost:8080", null)]
    [InlineData("http://user:password@127.0.0.1:8888", null)]
    [InlineData("https://127.0.0.1:8888/path", null)]
    [InlineData("socks=127.0.0.1:8888", null)]
    public void UnsupportedRulesDoNotSilentlyChangeRouting(string server, string? bypass)
    {
        var environment = new Dictionary<string, string?> { ["NO_PROXY"] = ".safe.invalid" };
        Assert.False(WindowsGatewayProxy.ApplyStaticSettings(environment, server, bypass));
        Assert.Single(environment);
        Assert.Equal(".safe.invalid", environment["NO_PROXY"]);
    }

    [Theory]
    [InlineData(StorageErrorCode.NetworkTimeout)]
    [InlineData(StorageErrorCode.NetworkUnreachable)]
    public void GoogleDirectoryConnectivityFailurePreservesErrorAndOmitsRawDetails(StorageErrorCode code)
    {
        var original = new StorageException(code, "synthetic private endpoint");
        var google = CloudVolumeManager.CreateManagedMountError("Google Drive", verifyingGoogleDirectory: true, original);
        var other = CloudVolumeManager.CreateManagedMountError("其他云盘", verifyingGoogleDirectory: false, original);

        Assert.Equal(code, google.ErrorCode);
        Assert.Contains("已授权", google.Message);
        Assert.Contains("代理", google.Message);
        Assert.DoesNotContain(original.Message, google.Message);
        Assert.Equal(StorageErrorCode.IoError, other.ErrorCode);
        Assert.DoesNotContain("Google Drive", other.Message);
    }
}
