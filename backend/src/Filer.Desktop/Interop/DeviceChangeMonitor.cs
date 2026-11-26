using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Filer.Desktop.Interop;

/// <summary>
/// Hooks a WPF top-level window's message loop to listen for Windows <c>WM_DEVICECHANGE</c>
/// volume arrival/removal broadcasts and invoke a callback when drives change.
/// </summary>
internal sealed class DeviceChangeMonitor : IDisposable
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDevNodesChanged = 0x0007;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const uint DbtDevTypVolume = 0x00000002;

    private readonly Window _window;
    private readonly Action _onVolumesChanged;
    private HwndSource? _hwndSource;
    private bool _disposed;

    public DeviceChangeMonitor(Window window, Action onVolumesChanged)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _onVolumesChanged = onVolumesChanged ?? throw new ArgumentNullException(nameof(onVolumesChanged));

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            AttachHook(hwnd);
        }
        else
        {
            _window.SourceInitialized += OnWindowSourceInitialized;
        }
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        _window.SourceInitialized -= OnWindowSourceInitialized;
        if (_disposed)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            AttachHook(hwnd);
        }
    }

    private void AttachHook(IntPtr hwnd)
    {
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WindowProc);
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange && !_disposed)
        {
            var eventCode = unchecked((int)wParam.ToInt64());
            if (IsVolumeChangeEvent(eventCode, lParam))
            {
                _onVolumesChanged();
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsVolumeChangeEvent(int eventCode, IntPtr lParam)
    {
        if (eventCode == DbtDevNodesChanged)
        {
            return true;
        }

        if (eventCode is not (DbtDeviceArrival or DbtDeviceRemoveComplete))
        {
            return false;
        }

        if (lParam == IntPtr.Zero)
        {
            return true;
        }

        try
        {
            var header = Marshal.PtrToStructure<DevBroadcastHeader>(lParam);
            return header.DeviceType == DbtDevTypVolume;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _window.SourceInitialized -= OnWindowSourceInitialized;
        _hwndSource?.RemoveHook(WindowProc);
        _hwndSource = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevBroadcastHeader
    {
        public uint Size;
        public uint DeviceType;
        public uint Reserved;
    }
}
