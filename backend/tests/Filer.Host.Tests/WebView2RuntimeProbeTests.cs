using Filer.Host.Host;

namespace Filer.Host.Tests;

public sealed class WebView2RuntimeProbeTests
{
    [Fact]
    public void Check_ReturnsAvailable_WhenVersionStringIsPresent()
    {
        var status = WebView2RuntimeProbe.Check(() => "  131.0.2903.86  ");

        Assert.True(status.IsAvailable);
        Assert.Equal("131.0.2903.86", status.InstalledVersion);
        Assert.Null(status.ErrorMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Check_ReturnsUnavailable_WhenVersionStringIsEmpty(string? version)
    {
        var status = WebView2RuntimeProbe.Check(() => version);

        Assert.False(status.IsAvailable);
        Assert.Null(status.InstalledVersion);
        Assert.False(string.IsNullOrWhiteSpace(status.ErrorMessage));
    }

    [Fact]
    public void Check_ReturnsUnavailable_WhenProbeThrows()
    {
        var status = WebView2RuntimeProbe.Check(() => throw new FileNotFoundException("WebView2 Runtime not found"));

        Assert.False(status.IsAvailable);
        Assert.Null(status.InstalledVersion);
        Assert.Contains("WebView2 Runtime not found", status.ErrorMessage);
    }

    [Fact]
    public void BuildMissingRuntimeMessage_IncludesDownloadUrlAndOptionalDetail()
    {
        var title = WebView2RuntimeProbe.BuildMissingRuntimeTitle();
        var message = WebView2RuntimeProbe.BuildMissingRuntimeMessage("Unable to find runtime");

        Assert.Contains("WebView2", title);
        Assert.Contains(WebView2RuntimeProbe.OfficialDownloadPageUrl, message);
        Assert.Contains("Unable to find runtime", message);
    }

    [Fact]
    public void HostAssemblyVersion_IsAtLeastV1()
    {
        var version = typeof(WebView2RuntimeProbe).Assembly.GetName().Version;

        Assert.NotNull(version);
        Assert.True(version! >= new Version(1, 0, 0, 0), $"Expected >= 1.0.0.0, got {version}");
    }
}
