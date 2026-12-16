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
    private const int DwmwaSystemBackdropType = 38;

    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;
    private const uint DwmwaColorNone = 0xFFFFFFFEu;
    private const uint DwmwaColorDefault = 0xFFFFFFFFu;

    private const int DwmsbtNone = 1;
    private const int DwmsbtTransientWindow = 3; // Desktop Acrylic (blurs actual Windows desktop & windows behind)

    private const int WcaAccentPolicy = 19;
    private const int AccentDisabled = 0;
    private const int AccentEnableBlurBehind = 3;
    private const int AccentEnableAcrylicBlurBehind = 4;
    private const int AccentFlagGradient = 2;
    private const uint LegacyGlassAcrylicTintColor = 0x26FFFFFFu; // AABBGGRR (~15% translucent white)

    // COLORREF format: 0x00BBGGRR
    private const uint LightModeBorderColorRef = 0x00D4CBC5u; // #C5CBD4
    private const uint DarkModeBorderColorRef = 0x004D433Fu;  // #3F434D

    public readonly record struct NativeFrameAppearanceResult(
        bool NativeRoundedCornersApplied,
        bool NativeBorderColorApplied,
        bool NativeBackdropApplied = false);

    public static NativeFrameAppearanceResult ApplyWindowFrameAppearance(
        Window window,
        bool darkMode,
        bool isMaximized,
        bool isGlassMode = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return new NativeFrameAppearanceResult(false, false, false);
        }

        try
        {
            var useDarkMode = !isGlassMode && darkMode ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));

            var cornerPreference = isMaximized ? DwmwcpDoNotRound : DwmwcpRound;
            var cornersApplied =
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int)) == 0;

            var borderColor = isMaximized
                ? DwmwaColorNone
                : isGlassMode
                    ? DwmwaColorDefault
                    : (darkMode ? DarkModeBorderColorRef : LightModeBorderColorRef);
            var borderApplied =
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(uint)) == 0;

            var backdropApplied = ApplyWindowBackdrop(hwnd, isGlassMode, isMaximized);

            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } compositionTarget)
            {
                compositionTarget.BackgroundColor = isGlassMode && backdropApplied
                    ? Colors.Transparent
                    : (!isGlassMode && darkMode
                        ? Color.FromRgb(0x14, 0x15, 0x17)
                        : Color.FromRgb(0xF8, 0xF9, 0xFA));
            }

            return new NativeFrameAppearanceResult(cornersApplied, borderApplied, backdropApplied);
        }
        catch (DllNotFoundException)
        {
            return new NativeFrameAppearanceResult(false, false, false);
        }
        catch (EntryPointNotFoundException)
        {
            return new NativeFrameAppearanceResult(false, false, false);
        }
    }

    private static bool ApplyWindowBackdrop(IntPtr hwnd, bool isGlassMode, bool isMaximized)
    {
        if (isGlassMode)
        {
            var fullGlass = new DwmMargins { LeftWidth = -1, RightWidth = -1, TopHeight = -1, BottomHeight = -1 };
            _ = DwmExtendFrameIntoClientArea(hwnd, ref fullGlass);

            var acrylicBackdrop = DwmsbtTransientWindow;
            if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref acrylicBackdrop, sizeof(int)) == 0)
            {
                return true;
            }

            if (TryApplyLegacyAccent(hwnd, AccentEnableAcrylicBlurBehind, AccentFlagGradient, LegacyGlassAcrylicTintColor))
            {
                return true;
            }

            return TryApplyLegacyAccent(hwnd, AccentEnableBlurBehind, 0, 0);
        }

        var noBackdrop = DwmsbtNone;
        if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noBackdrop, sizeof(int)) != 0)
        {
            _ = TryApplyLegacyAccent(hwnd, AccentDisabled, 0, 0);
        }

        var edge = isMaximized ? 0 : 1;
        var frameMargins = new DwmMargins { LeftWidth = edge, RightWidth = edge, TopHeight = edge, BottomHeight = edge };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref frameMargins);
        return false;
    }

    private static bool TryApplyLegacyAccent(IntPtr hwnd, int accentState, int accentFlags, uint gradientColor)
    {
        var policy = new AccentPolicy
        {
            AccentState = accentState,
            AccentFlags = accentFlags,
            GradientColor = gradientColor,
            AnimationId = 0,
        };

        var size = Marshal.SizeOf<AccentPolicy>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, buffer, fDeleteOld: false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WcaAccentPolicy,
                Data = buffer,
                SizeOfData = size,
            };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins pMarInset);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins
    {
        public int LeftWidth;
        public int RightWidth;
        public int TopHeight;
        public int BottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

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
