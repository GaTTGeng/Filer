using Filer.Host.Config;

namespace Filer.Host.Host;

/// <summary>
/// Platform-independent desktop window frame metrics and bounds clamping rules shared between
/// the WPF desktop shell and host unit tests.
/// </summary>
public static class DesktopWindowFramePolicy
{
    public const double DefaultMinWidth = 960;
    public const double DefaultMinHeight = 620;

    /// <summary>
    /// Active Win32/WindowChrome resize border hit-test thickness (in DIPs) when the window is normal.
    /// </summary>
    public const double NormalResizeBorderThickness = 6;

    /// <summary>
    /// Reserved outer border thickness (in DIPs), even when the stroke is transparent.
    /// </summary>
    public const double NormalOuterBorderThickness = 1;

    /// <summary>
    /// Inner padding (in DIPs) between the 1px outer frame and the native WebView2 HWND in normal state.
    /// Combined with <see cref="NormalOuterBorderThickness"/> (1 + 4 = 5 DIPs &lt;= 6 DIPs),
    /// this keeps all four edges and corners exposed to WPF WindowChrome WM_NCHITTEST messages.
    /// </summary>
    public const double NormalContentPadding = 4;

    /// <summary>
    /// Outer window corner radius (in DIPs) when the window is in normal state,
    /// matching Windows 11 native DWM rounded corners (DWMWCP_ROUND).
    /// </summary>
    public const double NormalCornerRadius = 8;

    /// <summary>
    /// Non-zero DWM glass frame thickness (in DIPs) in normal state so Windows renders
    /// a native hardware-accelerated drop shadow around the borderless window.
    /// </summary>
    public const double NormalGlassFrameThickness = 1;

    // DWM uses COLORREF (BGR); WPF uses ARGB. Keep the native and fallback strokes
    // together so an unsupported DWMWA_BORDER_COLOR cannot reintroduce a light outline.
    public readonly record struct FrameStroke(uint NativeColorRef, uint WpfArgbWhenApplied, uint WpfArgbWhenUnsupported);

    public static FrameStroke ResolveFrameStroke(bool isMaximized, bool darkMode, bool glassMode)
    {
        const uint noNativeStroke = 0xFFFFFFFE; // DWMWA_COLOR_NONE, not DWMWA_COLOR_DEFAULT
        if (isMaximized || (!darkMode && !glassMode))
        {
            return new(noNativeStroke, 0, 0);
        }

        return glassMode
            ? new(0xFFFFFFFF, 0, 0x280F172A) // glass: use system-selected DWM color
            : new(0x004D433F, 0x14FFFFFF, 0x38FFFFFF); // dark: native #3F434D with a subtle inner stroke
    }

    public readonly record struct FrameMetrics(
        double ResizeBorderThickness,
        double OuterBorderThickness,
        double ContentPadding,
        double CornerRadius = 0,
        double GlassFrameThickness = 0)
    {
        public double TotalWebViewInset => OuterBorderThickness + ContentPadding;
    }

    public readonly record struct ClampedWindowRect(
        double Left,
        double Top,
        double Width,
        double Height);

    public readonly record struct MinTrackSizePixels(
        int Width,
        int Height);

    public static FrameMetrics ResolveFrameMetrics(bool isMaximized)
    {
        if (isMaximized)
        {
            return new FrameMetrics(
                ResizeBorderThickness: 0,
                OuterBorderThickness: 0,
                ContentPadding: 0,
                CornerRadius: 0,
                GlassFrameThickness: 0);
        }

        return new FrameMetrics(
            ResizeBorderThickness: NormalResizeBorderThickness,
            OuterBorderThickness: NormalOuterBorderThickness,
            ContentPadding: NormalContentPadding,
            CornerRadius: NormalCornerRadius,
            GlassFrameThickness: NormalGlassFrameThickness);
    }

    public static MinTrackSizePixels ComputeMinTrackSizePixels(
        double minWidthDip,
        double minHeightDip,
        double dpiScaleX,
        double dpiScaleY)
    {
        var safeScaleX = double.IsFinite(dpiScaleX) && dpiScaleX > 0 ? dpiScaleX : 1.0;
        var safeScaleY = double.IsFinite(dpiScaleY) && dpiScaleY > 0 ? dpiScaleY : 1.0;
        var safeMinWidth = double.IsFinite(minWidthDip) && minWidthDip > 0 ? minWidthDip : DefaultMinWidth;
        var safeMinHeight = double.IsFinite(minHeightDip) && minHeightDip > 0 ? minHeightDip : DefaultMinHeight;

        return new MinTrackSizePixels(
            Width: (int)Math.Ceiling(safeMinWidth * safeScaleX),
            Height: (int)Math.Ceiling(safeMinHeight * safeScaleY));
    }

    public static ClampedWindowRect ClampRestoredBounds(
        WindowBoundsDto bounds,
        double virtualLeft,
        double virtualTop,
        double virtualWidth,
        double virtualHeight,
        double minWidth = DefaultMinWidth,
        double minHeight = DefaultMinHeight)
    {
        ArgumentNullException.ThrowIfNull(bounds);

        var safeMinWidth = double.IsFinite(minWidth) && minWidth > 0 ? minWidth : DefaultMinWidth;
        var safeMinHeight = double.IsFinite(minHeight) && minHeight > 0 ? minHeight : DefaultMinHeight;
        var safeVirtualWidth = Math.Max(double.IsFinite(virtualWidth) ? virtualWidth : safeMinWidth, safeMinWidth);
        var safeVirtualHeight = Math.Max(double.IsFinite(virtualHeight) ? virtualHeight : safeMinHeight, safeMinHeight);
        var safeVirtualLeft = double.IsFinite(virtualLeft) ? virtualLeft : 0;
        var safeVirtualTop = double.IsFinite(virtualTop) ? virtualTop : 0;

        var width = Math.Clamp(bounds.Width, safeMinWidth, safeVirtualWidth);
        var height = Math.Clamp(bounds.Height, safeMinHeight, safeVirtualHeight);
        var maxLeft = safeVirtualLeft + safeVirtualWidth - Math.Min(width, 200);
        var maxTop = safeVirtualTop + safeVirtualHeight - Math.Min(height, 120);
        var left = Math.Clamp(bounds.Left, safeVirtualLeft, Math.Max(safeVirtualLeft, maxLeft));
        var top = Math.Clamp(bounds.Top, safeVirtualTop, Math.Max(safeVirtualTop, maxTop));

        return new ClampedWindowRect(left, top, width, height);
    }
}
