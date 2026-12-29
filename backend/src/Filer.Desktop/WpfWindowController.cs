using System.Windows;
using Filer.Desktop.Interop;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Updates;

namespace Filer.Desktop;

internal sealed class WpfWindowController : IWindowController, ITrayController, IRestartUpdateHost, IDisposable
{
    private readonly MainWindow _window;
    private bool _disposed;

    public event EventHandler<WindowStateSnapshot>? StateChanged;

    public WpfWindowController(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _window.StateChanged += OnWindowChanged;
        _window.Activated += OnWindowChanged;
        _window.Deactivated += OnWindowChanged;
    }

    public WindowStateSnapshot GetState()
    {
        return InvokeOnUiThread(ReadStateUnsafe);
    }

    public void Minimize()
    {
        InvokeOnUiThread(() =>
        {
            _window.WindowState = WindowState.Minimized;
        });
    }

    public WindowStateSnapshot ToggleMaximize()
    {
        return InvokeOnUiThread(() =>
        {
            _window.WindowState = _window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return ReadStateUnsafe();
        });
    }

    public void PrepareRestart(RestartTransaction transaction)
    {
        if (_disposed || _window.Dispatcher.HasShutdownStarted || _window.Dispatcher.HasShutdownFinished)
            throw new InvalidOperationException("窗口正在关闭，已中止更新。");
        ((App)Application.Current).SetRestart(transaction);
    }

    public void Close()
    {
        InvokeOnUiThread(() =>
        {
            _window.CloseFromHost();
        });
    }

    public bool HideToTray() => InvokeOnUiThread(_window.TryHideToTray);
    public WindowStateSnapshot ShowFromTray() => InvokeOnUiThread(() =>
    {
        _window.RestoreFromTray();
        return ReadStateUnsafe();
    });
    public void SyncConfig(TrayPreferencesDto preferences) => InvokeOnUiThread(() => _window.ConfigureTray(preferences));
    public void SyncMenu(TrayMenuSnapshot snapshot) => InvokeOnUiThread(() => _window.SyncTrayMenu(snapshot));
    public bool ShowBalloon(TrayBalloonRequest request) => InvokeOnUiThread(() => _window.ShowTrayBalloon(request));
    public bool SetAutoStart(bool enabled) => InvokeOnUiThread(() => NativeTray.SetAutoStart(enabled));

    public void SetModalBackdrop(bool visible) => InvokeOnUiThread(() => _window.SetModalBackdrop(visible));

    public void StartDrag()
    {
        InvokeOnUiThread(() =>
        {
            Win32WindowInterop.BeginTitleBarDrag(_window);
        });
    }

    private WindowStateSnapshot ReadStateUnsafe()
    {
        return new WindowStateSnapshot(
            IsMaximized: _window.WindowState == WindowState.Maximized,
            IsMinimized: _window.WindowState == WindowState.Minimized,
            IsFocused: _window.IsActive);
    }

    private void OnWindowChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        StateChanged?.Invoke(this, ReadStateUnsafe());
    }

    private void InvokeOnUiThread(Action action)
    {
        if (_window.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _window.Dispatcher.Invoke(action);
    }

    private T InvokeOnUiThread<T>(Func<T> func)
    {
        if (_window.Dispatcher.CheckAccess())
        {
            return func();
        }

        return _window.Dispatcher.Invoke(func);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _window.StateChanged -= OnWindowChanged;
        _window.Activated -= OnWindowChanged;
        _window.Deactivated -= OnWindowChanged;
    }
}
