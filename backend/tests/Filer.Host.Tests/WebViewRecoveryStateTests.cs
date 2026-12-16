using Filer.Host.Host;

namespace Filer.Host.Tests;

public sealed class WebViewRecoveryStateTests
{
    [Fact]
    public void BrowserExit_DisablesReloadAndIgnoresLateEvents()
    {
        var state = new WebViewRecoveryState();
        var page = state.OnProcessFailed("BrowserProcessExited", "Crashed");

        Assert.NotNull(page);
        Assert.False(page.AllowRetry);
        Assert.Contains("重新启动", page.Detail);
        Assert.True(state.BrowserExited);
        Assert.Null(state.OnProcessFailed("RenderProcessExited", "Crashed"));
        Assert.Null(state.OnProcessFailed("BrowserProcessExited", "Crashed"));
    }

    [Theory]
    [InlineData("RenderProcessExited")]
    [InlineData("RenderProcessUnresponsive")]
    public void RendererFailure_AllowsReloadUntilBrowserExits(string kind)
    {
        var state = new WebViewRecoveryState();
        var page = state.OnProcessFailed(kind, "Unknown");

        Assert.NotNull(page);
        Assert.True(page.AllowRetry);
        Assert.False(state.BrowserExited);
        var terminal = state.OnProcessFailed("BrowserProcessExited", "Crashed");
        Assert.NotNull(terminal);
        Assert.False(terminal.AllowRetry);
    }

    [Theory]
    [InlineData("FrameRenderProcessExited")]
    [InlineData("GpuProcessExited")]
    [InlineData("UtilityProcessExited")]
    public void AuxiliaryProcessExit_LeavesMainViewAlone(string kind)
    {
        var state = new WebViewRecoveryState();
        Assert.Null(state.OnProcessFailed(kind, "Crashed"));
        Assert.False(state.BrowserExited);
    }
}
