using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Filer.Host.Host;

namespace Filer.Desktop.Interop;

internal static class Win32WindowInterop
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 0x0002;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;

    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;
    private const uint DwmwaColorNone = 0xFFFFFFFEu;

    // COLORREF format: 0x00BBGGRR
    private const uint LightModeBorderColorRef = 0x00D4CBC5u; // #C5CBD4
    private const uint DarkModeBorderColorRef = 0x004D433Fu;  // #3F434D

    public readonly record struct NativeFrameAppearanceResult(
        bool NativeRoundedCornersApplied,
        bool NativeBorderColorApplied);

    public static NativeFrameAppearanceResult ApplyWindowFrameAppearance(
        Window window,
        bool darkMode,
        bool isMaximized)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return new NativeFrameAppearanceResult(false, false);
        }

        try
        {
            var useDarkMode = darkMode ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));

            var cornerPreference = isMaximized ? DwmwcpDoNotRound : DwmwcpRound;
            var cornersApplied =
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int)) == 0;

            var borderColor = isMaximized
                ? DwmwaColorNone
                : (darkMode ? DarkModeBorderColorRef : LightModeBorderColorRef);
            var borderApplied =
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(uint)) == 0;

            return new NativeFrameAppearanceResult(cornersApplied, borderApplied);
        }
        catch (DllNotFoundException)
        {
            return new NativeFrameAppearanceResult(false, false);
        }
        catch (EntryPointNotFoundException)
        {
            return new NativeFrameAppearanceResult(false, false);
        }
    }

    public static void BeginTitleBarDrag(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        ReleaseCapture();
        SendMessage(hwnd, WmNcLButtonDown, new IntPtr(HtCaption), IntPtr.Zero);
    }

    public static void AttachWorkAreaMaximizationHook(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                WindowProc(window, h, msg, wParam, lParam, ref handled));
        };
    }

    private static IntPtr WindowProc(Window window, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo)
        {
            AdjustMinMaxInfo(window, hwnd, lParam);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private static void AdjustMinMaxInfo(Window window, IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);

        if (monitor != IntPtr.Zero)
        {
            var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref monitorInfo))
            {
                var work = monitorInfo.WorkArea;
                var full = monitorInfo.MonitorArea;

                mmi.MaxPosition.X = Math.Abs(work.Left - full.Left);
                mmi.MaxPosition.Y = Math.Abs(work.Top - full.Top);
                mmi.MaxSize.X = Math.Abs(work.Right - work.Left);
                mmi.MaxSize.Y = Math.Abs(work.Bottom - work.Top);
            }
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        var minTrack = DesktopWindowFramePolicy.ComputeMinTrackSizePixels(
            window.MinWidth,
            window.MinHeight,
            dpi.DpiScaleX,
            dpi.DpiScaleY);
        mmi.MinTrackSize.X = Math.Max(mmi.MinTrackSize.X, minTrack.Width);
        mmi.MinTrackSize.Y = Math.Max(mmi.MinTrackSize.Y, minTrack.Height);

        Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointStruct Reserved;
        public PointStruct MaxSize;
        public PointStruct MaxPosition;
        public PointStruct MinTrackSize;
        public PointStruct MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public RectStruct MonitorArea;
        public RectStruct WorkArea;
        public uint Flags;
    }
}
