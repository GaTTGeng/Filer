using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;

namespace Filer.Host.Tests;

public sealed class WindowsGatewayProxyTests
{
    [Fact]
    public void UsesWindowsHttpsProxyAndPreservesLocalBypasses()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["HTTP_PROXY"] = "http://127.0.0.1:8001",
            ["NO_PROXY"] = "example.invalid",
        };

        Assert.True(WindowsGatewayProxy.ApplyStaticSettings(environment,
            "http=127.0.0.1:8881;https=127.0.0.1:8882", "localhost;127.*;192.168.*;*.corp.invalid"));
        Assert.Equal("http://127.0.0.1:8882", environment["HTTPS_PROXY"]);
        Assert.Equal("http://127.0.0.1:8001", environment["HTTP_PROXY"]);
        var bypass = environment["NO_PROXY"]!.Split(',');
        Assert.Contains("localhost", bypass);
        Assert.Contains("127.0.0.1", bypass);
        Assert.Contains("127.0.0.0/8", bypass);
        Assert.Contains("192.168.0.0/16", bypass);
        Assert.Contains(".corp.invalid", bypass);
        Assert.Contains("example.invalid", bypass);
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
