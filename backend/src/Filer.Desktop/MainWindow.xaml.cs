using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Filer.Desktop.Interop;
using Filer.Host.Bridge;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Filer.Host.Host;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace Filer.Desktop;

public partial class MainWindow : Window
{
    private readonly string[] _launchArgs;
    private readonly FilerLogHost _logHost;
    private readonly bool _ownsLogHost;
    private readonly ILogger<MainWindow> _logger;
    private readonly AppConfigStore _appConfigStore;
    private readonly WpfWindowController _windowController;
    private readonly StorageRegistry _storageRegistry;
    private readonly LocalVolumeManager _localVolumeManager;
    private readonly NfsVolumeManager _nfsVolumeManager;
    private readonly SystemFolderResolver _systemFolderResolver;
    private readonly DeviceChangeMonitor _deviceChangeMonitor;
    private readonly BridgeDispatcher _dispatcher;
    private readonly StreamContentRegistry _streamRegistry;
    private readonly LoopbackBridgeServer _loopbackServer;

    private readonly WebViewRecoveryState _webViewRecovery = new();
    private FrontendTarget? _frontendTarget;
    private bool _restoreMaximizedOnInit;
    private bool _isDarkMode;
    private bool _isGlassMode;
    private bool _modalBackdropVisible;
    // Match ModalOverlay's light theme black/42 scrim on the native resize gutter.
    private static readonly Brush LightModalFrameScrim = new SolidColorBrush(Color.FromArgb(107, 0, 0, 0));
    private bool _nativeBorderColorApplied;
    private bool _nativeBackdropApplied;
    private readonly bool _backgroundUpdateTrial;
    private readonly DispatcherTimer? _trialDeadline;
    private bool _preparingUpdateOnExit;
    private bool _allowClose;
    private bool _hostCloseRequested;
    private bool _hiddenToTray;
    private bool _startingInTray;
    private bool _trayStartupSignalPending;
    private NativeTray? _nativeTray;
    private TrayPreferencesDto _trayPreferences = new();
    private WindowState _lastVisibleWindowState = WindowState.Normal;

    public MainWindow(string[]? launchArgs = null, FilerLogHost? logHost = null)
    {
        InitializeComponent();

        _backgroundUpdateTrial = (Application.Current as App)?.BackgroundUpdateTrial == true;
        if (_backgroundUpdateTrial)
        {
            Opacity = 0;
            ShowActivated = false;
            ShowInTaskbar = false;
            _trialDeadline = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            _trialDeadline.Tick += OnTrialDeadline;
            _trialDeadline.Start();
        }

        _launchArgs = launchArgs ?? [];
        _ownsLogHost = logHost is null;
        _logHost = logHost ?? FilerLogHost.CreateRollingFile();
        _logger = _logHost.CreateLogger<MainWindow>();

        _appConfigStore = new AppConfigStore();
        ApplyInitialConfig();

        Win32WindowInterop.AttachWorkAreaMaximizationHook(this);

        _windowController = new WpfWindowController(this);
        _storageRegistry = new StorageRegistry();
        _localVolumeManager = new LocalVolumeManager(_storageRegistry);
        var refreshSw = System.Diagnostics.Stopwatch.StartNew();
        var initialRefresh = _localVolumeManager.RefreshVolumes();
        _logger.LogInformation(
            "Initial local volume discovery completed in {ElapsedMs}ms. Discovered={Count}",
            refreshSw.ElapsedMilliseconds,
            initialRefresh.AddedVolumeIds.Count);
        _nfsVolumeManager = new NfsVolumeManager(
            _storageRegistry,
            clientFactory: new NfsSharpClientFactory(loggerFactory: _logHost.LoggerFactory),
            loggerFactory: _logHost.LoggerFactory,
            healthCheckInterval: NfsVolumeManager.DefaultHealthCheckInterval,
            driveHost: new DokanDriveHost());
        _systemFolderResolver = new SystemFolderResolver(_localVolumeManager);

        _streamRegistry = new StreamContentRegistry();
        var webLoginBroker = new WebView2WebLoginBroker(this, _logHost.CreateLogger<WebView2WebLoginBroker>());
        _dispatcher = new BridgeDispatcher(
            _windowController,
            _storageRegistry,
            _localVolumeManager,
            _systemFolderResolver,
            streamRegistry: _streamRegistry,
            nfsVolumeManager: _nfsVolumeManager,
            appConfigStore: _appConfigStore,
            logHost: _logHost,
            webLoginBroker: webLoginBroker,
            thumbnailEncoder: new WpfThumbnailEncoder());
        if (!_backgroundUpdateTrial)
        {
            _nativeTray = new NativeTray(
                (action, payload) => _dispatcher.PublishEvent("tray.action", new { action, payload }),
                RestoreFromTray, CloseFromHost,
                () => !_hiddenToTray && WindowState != WindowState.Minimized,
                () => !_webViewRecovery.BrowserExited && RecoveryHost.Visibility != Visibility.Visible);
            ConfigureTray(_appConfigStore.GetSnapshot().Ui.Tray);
            _startingInTray = _trayPreferences.StartMinimizedToTray && _nativeTray.Visible;
            if (_startingInTray)
            {
                ShowActivated = false;
                ShowInTaskbar = false;
                Opacity = 0;
                Loaded += OnLoadedIntoTray;
            }
        }

        _deviceChangeMonitor = new DeviceChangeMonitor(this, () => _localVolumeManager.ScheduleRefresh());
        _loopbackServer = new LoopbackBridgeServer(
            _dispatcher,
            _streamRegistry,
            logger: _logHost.CreateLogger<LoopbackBridgeServer>());

        _dispatcher.EventPublished += OnBridgeEventPublished;
        if (_backgroundUpdateTrial)
            _dispatcher.UpdateService.StartupTrialConfirmed += OnStartupTrialConfirmed;
        _appConfigStore.UiPreferencesUpdated += OnUiPreferencesUpdated;

        StateChanged += OnWindowStateChanged;
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoadedAsync;
        Closing += OnClosing;
        Closed += OnClosed;

        UpdateWindowChromeFrame();
    }

    private void ApplyInitialConfig()
    {
        var snapshot = _appConfigStore.GetSnapshot();
        if (snapshot.RecoveredFromCorruption)
        {
            _logger.LogWarning(
                "Configuration recovered from corruption. Backup={BackupPath}, Warning={Warning}",
                snapshot.BackupFilePath ?? "-",
                snapshot.WarningMessage ?? "-");
        }

        ApplyWindowThemeBrushes(snapshot.Ui.DarkMode, snapshot.Ui.AppearanceTheme);

        // A hidden trial must not schedule maximization after App places it off-screen.
        if (_backgroundUpdateTrial || !snapshot.Ui.RememberWindowBounds ||
            snapshot.WindowBounds is not { } bounds)
        {
            return;
        }

        var clamped = DesktopWindowFramePolicy.ClampRestoredBounds(
            bounds,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight,
            MinWidth,
            MinHeight);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = clamped.Left;
        Top = clamped.Top;
        Width = clamped.Width;
        Height = clamped.Height;
        _restoreMaximizedOnInit = bounds.IsMaximized;
    }

    private void ApplyWindowThemeBrushes(bool darkMode, string? appearanceTheme = null)
    {
        _isGlassMode = string.Equals(appearanceTheme, "glass", StringComparison.OrdinalIgnoreCase);
        _isDarkMode = !_isGlassMode && darkMode;
        UpdateWindowChromeFrame();
    }

    internal void SetModalBackdrop(bool visible)
    {
        _modalBackdropVisible = visible;
        UpdateFrameScrim();
    }

    private void UpdateFrameScrim()
    {
        RootFrameBorder.Background = _modalBackdropVisible && !_isDarkMode && !_isGlassMode
            ? LightModalFrameScrim : Brushes.Transparent;
    }

    private void UpdateWindowBackgroundBrush()
    {
        Background = _isGlassMode
            ? (_nativeBackdropApplied
                ? Brushes.Transparent
                : new SolidColorBrush(Color.FromRgb(0xDC, 0xE6, 0xF5)))
            : _isDarkMode
                ? new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x17))
                : new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFA));
    }

    private void ApplyNativeFrameAppearance()
    {
        var result = Win32WindowInterop.ApplyWindowFrameAppearance(
            this,
            _isDarkMode,
            WindowState == WindowState.Maximized,
            _isGlassMode);
        _nativeBorderColorApplied = result.NativeBorderColorApplied;
        _nativeBackdropApplied = result.NativeBackdropApplied;
    }

    private void UpdateRootFrameBorderBrush()
    {
        if (_isGlassMode)
        {
            RootFrameBorder.BorderBrush = _nativeBorderColorApplied
                ? Brushes.Transparent
                : new SolidColorBrush(Color.FromArgb(0x28, 0x0F, 0x17, 0x2A));
            return;
        }

        if (_nativeBorderColorApplied)
        {
            // Windows 11 DWM renders the outer crisp 1px rounded border via DWMWA_BORDER_COLOR;
            // light mode needs no second stroke inside that edge.
            RootFrameBorder.BorderBrush = _isDarkMode
                ? new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF))
                : Brushes.Transparent;
            return;
        }

        // Windows 10 fallback stroke (paired with DWM drop shadow from GlassFrameThickness=1).
        RootFrameBorder.BorderBrush = _isDarkMode
            ? new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
    }

    private void UpdateWindowChromeFrame()
    {
        var metrics = DesktopWindowFramePolicy.ResolveFrameMetrics(WindowState == WindowState.Maximized);
        RootFrameBorder.BorderThickness = new Thickness(metrics.OuterBorderThickness);
        RootFrameBorder.Padding = new Thickness(metrics.ContentPadding);
        RootFrameBorder.CornerRadius = new CornerRadius(metrics.CornerRadius);
        MainWindowChrome.ResizeBorderThickness = new Thickness(metrics.ResizeBorderThickness);
        MainWindowChrome.CornerRadius = new CornerRadius(metrics.CornerRadius);
        MainWindowChrome.GlassFrameThickness = _isGlassMode
            ? new Thickness(-1)
            : new Thickness(metrics.GlassFrameThickness);

        ApplyNativeFrameAppearance();
        UpdateWindowBackgroundBrush();
        UpdateRootFrameBorderBrush();
        UpdateFrameScrim();
    }

    private void OnLoadedIntoTray(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedIntoTray;
        if (_startingInTray)
        {
            _startingInTray = false;
            _trayStartupSignalPending = TryHideToTray();
        }
        Opacity = 1;
        if (!_hiddenToTray) ShowInTaskbar = true;
    }

    internal void ConfigureTray(TrayPreferencesDto preferences)
    {
        _trayPreferences = preferences;
        if (!preferences.ShowTrayIcon && _hiddenToTray) RestoreFromTray();
        _nativeTray?.Configure(preferences);
        if (_hiddenToTray && _nativeTray?.Ready == true)
            _dispatcher.SetTrayMountPolicy(!preferences.KeepMountsAliveInTray);
    }

    internal void SyncTrayMenu(TrayMenuSnapshot snapshot)
    {
        _nativeTray?.SyncMenu(snapshot with { WindowVisible = !_hiddenToTray && WindowState != WindowState.Minimized });
        if (_trayStartupSignalPending)
        {
            _trayStartupSignalPending = false;
            PublishTrayVisibility();
        }
    }

    internal bool ShowTrayBalloon(TrayBalloonRequest request) => _nativeTray?.ShowBalloon(request) == true;

    internal bool TryHideToTray()
    {
        if (_nativeTray?.Visible != true || _hostCloseRequested || _preparingUpdateOnExit) return false;
        if (_hiddenToTray) return true;
        _hiddenToTray = true;
        Hide();
        ShowInTaskbar = false;
        PublishTrayVisibility();
        return true;
    }

    internal void RestoreFromTray()
    {
        var wasHidden = _hiddenToTray;
        _startingInTray = false;
        _trayStartupSignalPending = false;
        _hiddenToTray = false;
        ShowInTaskbar = true;
        ShowActivated = true;
        Opacity = 1;
        if (WindowState == WindowState.Minimized) WindowState = _lastVisibleWindowState;
        if (!IsVisible) Show();
        Activate();
        if (wasHidden) PublishTrayVisibility();
    }

    private void PublishTrayVisibility()
    {
        _dispatcher.PublishEvent("window.hiddenToTrayChanged", new { hidden = _hiddenToTray });
        if (_nativeTray?.Ready == true)
            _dispatcher.SetTrayMountPolicy(_hiddenToTray && !_trayPreferences.KeepMountsAliveInTray);
    }

    internal void CloseFromHost()
    {
        _hostCloseRequested = true;
        Close();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) _lastVisibleWindowState = WindowState;
        else if (_trayPreferences.MinimizeToTrayOnMinimize && !_hiddenToTray)
            Dispatcher.BeginInvoke(new Action(() => { if (WindowState == WindowState.Minimized) TryHideToTray(); }));
        UpdateWindowChromeFrame();
    }

    private void OnUiPreferencesUpdated(object? sender, UiPreferencesDto preferences)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            ApplyWindowThemeBrushes(preferences.DarkMode, preferences.AppearanceTheme);
        });
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_restoreMaximizedOnInit)
        {
            _restoreMaximizedOnInit = false;
            WindowState = WindowState.Maximized;
        }

        UpdateWindowChromeFrame();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_backgroundUpdateTrial) return;
        if (Application.Current is App { ExitingWindows: false } app && !_allowClose && !e.Cancel)
        {
            if (_preparingUpdateOnExit)
            {
                e.Cancel = true;
                return;
            }
            if (!_hostCloseRequested && !app.RestartPending && _nativeTray?.Ready == true &&
                !_webViewRecovery.BrowserExited && RecoveryHost.Visibility != Visibility.Visible)
            {
                e.Cancel = true;
                _dispatcher.PublishEvent("window.closeRequested", new { source = "system" });
                return;
            }
            if (_dispatcher.UpdateService.ReadyVersionOnExit is { } version)
            {
                e.Cancel = true;
                _preparingUpdateOnExit = true;
                // Defer until the current Closing event has returned (even if staging fails immediately).
                Dispatcher.BeginInvoke(new Action(() => PrepareUpdateAndCloseAsync(app, version)));
                return;
            }
        }

        try
        {
            var snapshot = _appConfigStore.GetSnapshot();
            if (!snapshot.Ui.RememberWindowBounds)
            {
                return;
            }

            var isMaximized = WindowState == WindowState.Maximized ||
                (WindowState == WindowState.Minimized && _lastVisibleWindowState == WindowState.Maximized);
            var rect = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height)
                : RestoreBounds;

            if (rect.IsEmpty || rect.Width < 400 || rect.Height < 300)
            {
                return;
            }

            _appConfigStore.UpdateWindowBounds(new WindowBoundsDto
            {
                Left = Math.Round(rect.Left, 1),
                Top = Math.Round(rect.Top, 1),
                Width = Math.Round(rect.Width, 1),
                Height = Math.Round(rect.Height, 1),
                IsMaximized = isMaximized,
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist window bounds on shutdown.");
        }
    }

    private async void PrepareUpdateAndCloseAsync(App app, string version)
    {
        try
        {
            if (await _dispatcher.UpdateService.PrepareUpdateOnExitAsync(version))
                app.BeginBackgroundUpdate();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not prepare the downloaded update on exit.");
        }
        finally
        {
            _preparingUpdateOnExit = false;
            _allowClose = true;
            Close();
        }
    }

    private void OnTrialDeadline(object? sender, EventArgs e) => Close();

    private void OnStartupTrialConfirmed(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(Close));

    private readonly string _startupTrace = Guid.NewGuid().ToString("N");
    private readonly Stopwatch _startupClock = Stopwatch.StartNew();

    private void LogDesktopDiagnostic(string eventName, string operation, string stage, string? failure = null)
    {
        _logger.Log(failure is null ? LogLevel.Information : LogLevel.Warning,
            "Diagnostic {Event} operation={Operation} stage={Stage} outcome={Outcome} error={ErrorType} elapsed={ElapsedMs} trace={CorrelationId}",
            eventName, operation, stage, failure is null ? "success" : "failure", failure,
            eventName == "desktop_startup" ? _startupClock.ElapsedMilliseconds : (long?)null, _startupTrace);
    }

    private void LogStartupStage(string stage, string? failure = null) =>
        LogDesktopDiagnostic("desktop_startup", "desktop.start", stage, failure);

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedAsync;
        var stage = "loopback_start";
        try
        {
            _loopbackServer.Start();
            LogStartupStage(stage);

            stage = "frontend_resolve";
            var options = FrontendTargetResolver.ParseOptions(_launchArgs);
#if DEBUG
            const bool isDebugBuild = true;
#else
            const bool isDebugBuild = false;
#endif
            _frontendTarget = FrontendTargetResolver.Resolve(options, isDebugBuild, AppContext.BaseDirectory);
            _logger.LogInformation(
                "Resolved frontend target: Mode={Mode}, EntryUri={EntryUri}, UseVirtualHost={UseVirtualHost}",
                _frontendTarget.ResolvedMode,
                _frontendTarget.EntryUri,
                _frontendTarget.UseVirtualHostMapping);
            LogStartupStage(stage);

            stage = "webview_initialize";
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Filer",
                "WebView2");

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            await WebView.EnsureCoreWebView2Async(environment);
            LogStartupStage(stage);

            stage = "webview_configure";
            var core = WebView.CoreWebView2;
            ConfigureWebViewSettings(core, isDebugBuild);

            core.WebMessageReceived += OnWebMessageReceivedAsync;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += OnWebViewProcessFailed;

            var bootstrapPayload = JsonSerializer.Serialize(new
            {
                transport = "webview2",
                backgroundUpdateTrial = _backgroundUpdateTrial,
                platform = "win32",
                mode = _frontendTarget.ResolvedMode.ToString().ToLowerInvariant(),
                loopbackBaseUrl = _loopbackServer.BaseUri.ToString().TrimEnd('/'),
                wsUrl = _loopbackServer.WebSocketUri.ToString(),
                token = _loopbackServer.AuthToken,
            });

            var frontendOrigin = JsonSerializer.Serialize(_frontendTarget.EntryUri.GetLeftPart(UriPartial.Authority));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                $"if (window === window.top && window.location.origin === {frontendOrigin}) " +
                $"window.__FILER_HOST__ = Object.freeze({bootstrapPayload});");

            if (_webViewRecovery.BrowserExited) return;
            LogStartupStage(stage);
            stage = "frontend_assets";
            if (_frontendTarget.UseVirtualHostMapping)
            {
                if (string.IsNullOrWhiteSpace(_frontendTarget.DistDirectory) ||
                    !Directory.Exists(_frontendTarget.DistDirectory))
                {
                    _logger.LogError(
                        "Frontend production dist directory was not found: {DistDirectory}",
                        _frontendTarget.DistDirectory ?? "<null>");
                    LogStartupStage(stage, "AssetsMissing");
                    RenderStartupError(
                        "未找到前端打包产物（dist/index.html）",
                        "开发环境请先在 frontend/ 运行 npm run build，或使用 --dev 连接开发服务器。");
                    return;
                }

                core.SetVirtualHostNameToFolderMapping(
                    _frontendTarget.VirtualHostName,
                    _frontendTarget.DistDirectory,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            LogStartupStage(stage);
            stage = "webview_navigate";
            core.Navigate(_frontendTarget.EntryUri.ToString());
            LogStartupStage(stage);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            LogStartupStage(stage, "RuntimeMissing");
            _logger.LogCritical(ex, "Microsoft Edge WebView2 Runtime is not installed.");
            _logHost.Flush();
            if (!_backgroundUpdateTrial) App.PromptInstallWebView2Runtime(ex.Message, _logger);
            Close();
        }
        catch (Exception ex)
        {
            if (_webViewRecovery.BrowserExited) return;
            LogStartupStage(stage, "StartupFailed");
            _logger.LogCritical(ex, "Failed to initialize Filer desktop host / WebView2.");
            _logHost.Flush();
            if (_backgroundUpdateTrial)
            {
                Close();
                return;
            }
            RenderStartupError(
                "初始化 Filer 界面失败",
                "可以打开反馈提交问题；也可以关闭 Filer 后重新启动。",
                allowRetry: false);
        }
    }

    private void ConfigureWebViewSettings(CoreWebView2 core, bool isDebugBuild)
    {
        var settings = core.Settings;
        settings.IsWebMessageEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = !_backgroundUpdateTrial;
        settings.AreDevToolsEnabled = isDebugBuild;
        settings.IsStatusBarEnabled = false;
        settings.AreDefaultContextMenusEnabled = isDebugBuild;
        settings.IsZoomControlEnabled = false;
    }

    private async void OnWebMessageReceivedAsync(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_frontendTarget is null || !Uri.TryCreate(e.Source, UriKind.Absolute, out var source) ||
            Uri.Compare(source, _frontendTarget.EntryUri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) != 0)
            return;
        try
        {
            var rawMessage = e.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(rawMessage))
            {
                return;
            }

            // WebView2 may deliver a JSON string if the page called postMessage(JSON.stringify(...)).
            if (rawMessage.StartsWith('"'))
            {
                rawMessage = JsonSerializer.Deserialize<string>(rawMessage) ?? rawMessage;
            }

            var responseJson = await _dispatcher.DispatchJsonAsync(rawMessage);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_webViewRecovery.BrowserExited) WebView.CoreWebView2?.PostWebMessageAsJson(responseJson);
            });
        }
        catch (Exception ex)
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _logger.LogWarning(ex, "Error while processing incoming WebView2 bridge message.");
            }
        }
    }

    private void OnBridgeEventPublished(string eventJson)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!_webViewRecovery.BrowserExited) WebView.CoreWebView2?.PostWebMessageAsJson(eventJson);
            }
            catch
            {
                // Ignore if WebView2 is already disposed.
            }
        });
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        LogDesktopDiagnostic("desktop_renderer", "desktop.render", "webview_process",
            e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                ? "RendererUnresponsive" : "ProcessExited");
        _logger.LogCritical(
            "WebView2 process failed: Kind={ProcessFailedKind}, Reason={Reason}, ExitCode={ExitCode}, Source={Source}",
            e.ProcessFailedKind,
            e.Reason,
            e.ExitCode,
            e.ProcessDescription ?? "-");
        _logHost.Flush();

        var page = _webViewRecovery.OnProcessFailed(e.ProcessFailedKind.ToString(), e.Reason.ToString());
        if (page is null) return;
        _dispatcher.ResetTransferSubmissions();
        try
        {
            RenderStartupError(page.Title, page.Detail, page.AllowRetry);
        }
        catch (Exception renderEx)
        {
            _logger.LogError(renderEx, "Failed to display the native WebView2 recovery page.");
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        SetModalBackdrop(false);
        _dispatcher.ResetTransferSubmissions();
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_webViewRecovery.BrowserExited) return;
        if (e.IsSuccess)
        {
            if (_frontendTarget is not null &&
                Uri.TryCreate(WebView.CoreWebView2?.Source, UriKind.Absolute, out var loaded) &&
                Uri.Compare(loaded, _frontendTarget.EntryUri, UriComponents.SchemeAndServer | UriComponents.Path,
                    UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
            {
                LogStartupStage("webview_ready");
                RecoveryHost.Content = null;
                RecoveryHost.Visibility = Visibility.Collapsed;
                WebView.Visibility = Visibility.Visible;
            }
            return;
        }
        if (_frontendTarget is null || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
            return;

        _logger.LogWarning(
            "WebView2 navigation failed: Mode={Mode}, Uri={Uri}, Status={WebErrorStatus}",
            _frontendTarget.ResolvedMode,
            _frontendTarget.EntryUri,
            e.WebErrorStatus);
        LogStartupStage("webview_ready", "NavigationFailed");
        var isDevelopment = _frontendTarget.ResolvedMode == FrontendMode.Development;
        RenderStartupError(
            isDevelopment ? "无法连接到 Vite 开发服务器" : "无法加载 Filer 界面",
            isDevelopment
                ? $"错误状态：{e.WebErrorStatus}。请先在 frontend/ 运行 npm run dev，再重新加载。"
                : $"错误状态：{e.WebErrorStatus}。可以重新加载界面，也可以打开反馈。");
    }

    private void RenderStartupError(string title, string detail, bool allowRetry = true)
    {
        if (_backgroundUpdateTrial)
        {
            Close();
            return;
        }

        SetModalBackdrop(false);
        var core = allowRetry ? WebView.CoreWebView2 : null;
        var retryUri = _frontendTarget?.EntryUri;
        WebView.Visibility = Visibility.Collapsed;
        RecoveryHost.Content = new NativeRecoveryView(
            owner: this,
            title,
            detail,
            retry: core is not null && retryUri is not null
                ? () => core.Navigate(retryUri.AbsoluteUri)
                : null,
            submitFeedback: _dispatcher.DispatchJsonAsync);
        RecoveryHost.Visibility = Visibility.Visible;
        if (_hiddenToTray) RestoreFromTray();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_trialDeadline is not null)
        {
            _trialDeadline.Stop();
            _trialDeadline.Tick -= OnTrialDeadline;
            _dispatcher.UpdateService.StartupTrialConfirmed -= OnStartupTrialConfirmed;
        }
        _nativeTray?.Dispose();
        _logger.LogInformation("MainWindow closed; disposing desktop host services.");
        StateChanged -= OnWindowStateChanged;
        _appConfigStore.UiPreferencesUpdated -= OnUiPreferencesUpdated;
        _dispatcher.EventPublished -= OnBridgeEventPublished;
        if (!_webViewRecovery.BrowserExited && WebView.CoreWebView2 is not null)
        {
            WebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceivedAsync;
            WebView.CoreWebView2.NavigationStarting -= OnNavigationStarting;
            WebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
            WebView.CoreWebView2.ProcessFailed -= OnWebViewProcessFailed;
        }

        WebView.Dispose();
        _deviceChangeMonitor.Dispose();
        _localVolumeManager.Dispose();
        _nfsVolumeManager.Dispose();
        _loopbackServer.Dispose();
        _dispatcher.Dispose();
        _windowController.Dispose();

        if (_ownsLogHost)
        {
            _logHost.Dispose();
        }
    }
}
