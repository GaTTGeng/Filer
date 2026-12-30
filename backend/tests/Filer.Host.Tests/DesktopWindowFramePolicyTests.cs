using Filer.Host.Config;
using Filer.Host.Host;
using Xunit;

namespace Filer.Host.Tests;

public sealed class DesktopWindowFramePolicyTests
{
    [Theory]
    [InlineData(false, false, false, 0xFFFFFFFEu, 0u, 0u)] // normal light, Win11 and WPF fallback
    [InlineData(false, true, false, 0x004D433Fu, 0x14FFFFFFu, 0x38FFFFFFu)]
    [InlineData(false, false, true, 0xFFFFFFFFu, 0u, 0x280F172Au)]
    [InlineData(false, true, true, 0xFFFFFFFFu, 0u, 0x280F172Au)] // glass takes precedence over dark
    [InlineData(true, false, false, 0xFFFFFFFEu, 0u, 0u)]
    [InlineData(true, true, false, 0xFFFFFFFEu, 0u, 0u)]
    [InlineData(true, false, true, 0xFFFFFFFEu, 0u, 0u)]
    [InlineData(true, true, true, 0xFFFFFFFEu, 0u, 0u)]
    public void ResolveFrameStroke_MatchesNativeAndFallbackEdges(
        bool maximized, bool dark, bool glass, uint nativeColor, uint appliedArgb, uint fallbackArgb)
    {
        var stroke = DesktopWindowFramePolicy.ResolveFrameStroke(maximized, dark, glass);

        Assert.Equal(nativeColor, stroke.NativeColorRef);
        Assert.Equal(appliedArgb, stroke.WpfArgbWhenApplied);
        Assert.Equal(fallbackArgb, stroke.WpfArgbWhenUnsupported);
    }

    [Fact]
    public void ResolveFrameMetrics_NormalState_LeavesResizeBorderExposedAroundWebView()
    {
        var metrics = DesktopWindowFramePolicy.ResolveFrameMetrics(isMaximized: false);

        Assert.Equal(6, metrics.ResizeBorderThickness);
        Assert.Equal(1, metrics.OuterBorderThickness);
        Assert.Equal(4, metrics.ContentPadding);
        Assert.Equal(8, metrics.CornerRadius);
        Assert.Equal(1, metrics.GlassFrameThickness);
        Assert.InRange(metrics.TotalWebViewInset, 4, 6);
        Assert.True(
            metrics.TotalWebViewInset <= metrics.ResizeBorderThickness,
            "Total WebView inset must fit within WindowChrome ResizeBorderThickness so all perimeter pixels are active resize hit-test targets.");
    }

    [Fact]
    public void ResolveFrameMetrics_MaximizedState_RemovesAllFramePaddingAndBorders()
    {
        var metrics = DesktopWindowFramePolicy.ResolveFrameMetrics(isMaximized: true);

        Assert.Equal(0, metrics.ResizeBorderThickness);
        Assert.Equal(0, metrics.OuterBorderThickness);
        Assert.Equal(0, metrics.ContentPadding);
        Assert.Equal(0, metrics.CornerRadius);
        Assert.Equal(0, metrics.GlassFrameThickness);
        Assert.Equal(0, metrics.TotalWebViewInset);
    }

    [Theory]
    [InlineData(960, 620, 1.0, 1.0, 960, 620)]
    [InlineData(960, 620, 1.25, 1.25, 1200, 775)]
    [InlineData(960, 620, 1.5, 1.5, 1440, 930)]
    [InlineData(960, 620, 2.0, 2.0, 1920, 1240)]
    [InlineData(960, 620, 0.0, -1.0, 960, 620)]
    public void ComputeMinTrackSizePixels_ScalesMinDimensionsAcrossDpi(
        double minWidthDip,
        double minHeightDip,
        double dpiX,
        double dpiY,
        int expectedWidthPx,
        int expectedHeightPx)
    {
        var result = DesktopWindowFramePolicy.ComputeMinTrackSizePixels(
            minWidthDip,
            minHeightDip,
            dpiX,
            dpiY);

        Assert.Equal(expectedWidthPx, result.Width);
        Assert.Equal(expectedHeightPx, result.Height);
    }

    [Fact]
    public void ClampRestoredBounds_EnforcesMinWidthAndMinHeight_AndKeepsWindowOnScreen()
    {
        var persistedTooSmall = new WindowBoundsDto
        {
            Left = -500,
            Top = 4000,
            Width = 700,
            Height = 450,
            IsMaximized = false,
        };

        var clamped = DesktopWindowFramePolicy.ClampRestoredBounds(
            persistedTooSmall,
            virtualLeft: 0,
            virtualTop: 0,
            virtualWidth: 1920,
            virtualHeight: 1080,
            minWidth: DesktopWindowFramePolicy.DefaultMinWidth,
            minHeight: DesktopWindowFramePolicy.DefaultMinHeight);

        Assert.Equal(960, clamped.Width);
        Assert.Equal(620, clamped.Height);
        Assert.Equal(0, clamped.Left);
        Assert.Equal(1080 - 120, clamped.Top);
    }

    [Fact]
    public void ClampRestoredBounds_PreservesValidMultiMonitorNegativeOriginBounds()
    {
        var secondMonitorBounds = new WindowBoundsDto
        {
            Left = -1400,
            Top = 120,
            Width = 1280,
            Height = 800,
            IsMaximized = false,
        };

        var clamped = DesktopWindowFramePolicy.ClampRestoredBounds(
            secondMonitorBounds,
            virtualLeft: -1920,
            virtualTop: 0,
            virtualWidth: 3840,
            virtualHeight: 1080,
            minWidth: 960,
            minHeight: 620);

        Assert.Equal(-1400, clamped.Left);
        Assert.Equal(120, clamped.Top);
        Assert.Equal(1280, clamped.Width);
        Assert.Equal(800, clamped.Height);
    }
}
