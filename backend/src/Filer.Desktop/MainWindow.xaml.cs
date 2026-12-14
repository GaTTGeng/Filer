using System.ComponentModel;
using System.IO;
using System.Net;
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

    private FrontendTarget? _frontendTarget;
    private bool _restoreMaximizedOnInit;
    private bool _isDarkMode;
    private bool _nativeBorderColorApplied;
    private readonly bool _backgroundUpdateTrial;
    private readonly DispatcherTimer? _trialDeadline;
    private bool _preparingUpdateOnExit;
    private bool _allowClose;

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

        ApplyWindowThemeBrushes(snapshot.Ui.DarkMode);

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

    private void ApplyWindowThemeBrushes(bool darkMode)
    {
        _isDarkMode = darkMode;
        Background = darkMode
            ? new SolidColorBrush(Color.FromRgb(0x14, 0x15, 0x17))
            : new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFA));

        ApplyNativeFrameAppearance();
        UpdateRootFrameBorderBrush();
    }

    private void ApplyNativeFrameAppearance()
    {
        var result = Win32WindowInterop.ApplyWindowFrameAppearance(
            this,
            _isDarkMode,
            WindowState == WindowState.Maximized);
        _nativeBorderColorApplied = result.NativeBorderColorApplied;
    }

    private void UpdateRootFrameBorderBrush()
    {
        if (_nativeBorderColorApplied)
        {
            // Windows 11 DWM renders the outer crisp 1px rounded border via DWMWA_BORDER_COLOR;
            // keep a delicate inner hairline highlight here to avoid a heavy double stroke.
            RootFrameBorder.BorderBrush = _isDarkMode
                ? new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF))
                : new SolidColorBrush(Color.FromArgb(0x0C, 0x00, 0x00, 0x00));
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
        MainWindowChrome.GlassFrameThickness = new Thickness(metrics.GlassFrameThickness);

        ApplyNativeFrameAppearance();
        UpdateRootFrameBorderBrush();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateWindowChromeFrame();
    }

    private void OnUiPreferencesUpdated(object? sender, UiPreferencesDto preferences)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() => ApplyWindowThemeBrushes(preferences.DarkMode));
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

            var isMaximized = WindowState == WindowState.Maximized;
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

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            _loopbackServer.Start();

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

            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Filer",
                "WebView2");

            var environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            await WebView.EnsureCoreWebView2Async(environment);

            var core = WebView.CoreWebView2;
            ConfigureWebViewSettings(core, isDebugBuild);

            core.WebMessageReceived += OnWebMessageReceivedAsync;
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

            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                $"window.__FILER_HOST__ = Object.freeze({bootstrapPayload});");

            if (_frontendTarget.UseVirtualHostMapping)
            {
                if (string.IsNullOrWhiteSpace(_frontendTarget.DistDirectory) ||
                    !Directory.Exists(_frontendTarget.DistDirectory))
                {
                    _logger.LogError(
                        "Frontend production dist directory was not found: {DistDirectory}",
                        _frontendTarget.DistDirectory ?? "<null>");
                    RenderStartupError(
                        "未找到前端打包产物（dist/index.html）",
                        "请先进入 <code>frontend/</code> 目录，执行 <code>npm run build</code>，或使用 <code>--dev</code> 启动参数连接 Vite 开发服务器。");
                    return;
                }

                core.SetVirtualHostNameToFolderMapping(
                    _frontendTarget.VirtualHostName,
                    _frontendTarget.DistDirectory,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            core.Navigate(_frontendTarget.EntryUri.ToString());
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            _logger.LogCritical(ex, "Microsoft Edge WebView2 Runtime is not installed.");
            _logHost.Flush();
            if (!_backgroundUpdateTrial) App.PromptInstallWebView2Runtime(ex.Message, _logger);
            Close();
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Failed to initialize Filer desktop host / WebView2.");
            _logHost.Flush();
            if (_backgroundUpdateTrial)
            {
                Close();
                return;
            }
            MessageBox.Show(
                this,
                $"初始化 Filer 桌面宿主失败：\n{ex.Message}\n\n诊断日志目录：{_logHost.LogDirectory}",
                "Filer 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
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
                WebView.CoreWebView2?.PostWebMessageAsJson(responseJson);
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
                WebView.CoreWebView2?.PostWebMessageAsJson(eventJson);
            }
            catch
            {
                // Ignore if WebView2 is already disposed.
            }
        });
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        _logger.LogCritical(
            "WebView2 process failed: Kind={ProcessFailedKind}, Reason={Reason}, ExitCode={ExitCode}, Source={Source}",
            e.ProcessFailedKind,
            e.Reason,
            e.ExitCode,
            e.ProcessDescription ?? "-");
        _logHost.Flush();

        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
            e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            try
            {
                RenderStartupError(
                    "界面渲染进程意外中断",
                    $"WebView2 渲染进程已异常退出（原因：{WebUtility.HtmlEncode(e.Reason.ToString())}，日志目录：<code>{WebUtility.HtmlEncode(_logHost.LogDirectory)}</code>）。<br/>点击下方按钮即可重新加载界面，您的后台挂载与配置不受影响。");
            }
            catch (Exception renderEx)
            {
                _logger.LogError(renderEx, "Failed to render WebView2 recovery page after RenderProcessExited.");
            }
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess || _frontendTarget is null)
        {
            return;
        }

        _logger.LogWarning(
            "WebView2 navigation failed: Mode={Mode}, Uri={Uri}, Status={WebErrorStatus}",
            _frontendTarget.ResolvedMode,
            _frontendTarget.EntryUri,
            e.WebErrorStatus);

        if (_frontendTarget.ResolvedMode == FrontendMode.Development)
        {
            var encodedUrl = WebUtility.HtmlEncode(_frontendTarget.EntryUri.ToString());
            RenderStartupError(
                "无法连接到 Vite 开发服务器",
                $"当前目标地址：<code>{encodedUrl}</code>（错误状态：{e.WebErrorStatus}）。<br/>请先进入 <code>frontend/</code> 目录，运行 <code>npm run dev</code>，然后点击下方重试按钮。");
        }
    }

    private void RenderStartupError(string title, string detailHtml)
    {
        if (_backgroundUpdateTrial)
        {
            Close();
            return;
        }
        var retryUrl = _frontendTarget?.EntryUri.ToString() ?? FrontendTargetResolver.DefaultDevServerUrl;
        var safeRetryUrl = JsonSerializer.Serialize(retryUrl);
        var html = $$"""
            <!doctype html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8" />
              <style>
                body { font-family: "Segoe UI", system-ui, sans-serif; margin: 0; background: #f8f9fa; color: #1f2328; display: flex; align-items: center; justify-content: center; height: 100vh; }
                .card { max-width: 520px; background: #fff; border: 1px solid #d0d7de; border-radius: 12px; padding: 28px; box-shadow: 0 10px 30px rgba(0,0,0,0.08); }
                h1 { margin: 0 0 12px; font-size: 18px; }
                p { margin: 0 0 20px; font-size: 13.5px; line-height: 1.6; color: #57606a; }
                code { background: #f3f4f6; padding: 2px 6px; border-radius: 4px; font-family: Consolas, monospace; font-size: 12.5px; }
                button { background: #007aff; color: #fff; border: 0; border-radius: 8px; padding: 8px 16px; font-size: 13px; cursor: pointer; }
                button:hover { background: #0066d6; }
              </style>
            </head>
            <body>
              <div class="card">
                <h1>{{WebUtility.HtmlEncode(title)}}</h1>
                <p>{{detailHtml}}</p>
                <button id="retry-btn" type="button">重新连接</button>
              </div>
              <script>
                document.getElementById('retry-btn').addEventListener('click', function () {
                  window.location.href = {{safeRetryUrl}};
                });
              </script>
            </body>
            </html>
            """;

        WebView.NavigateToString(html);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_trialDeadline is not null)
        {
            _trialDeadline.Stop();
            _trialDeadline.Tick -= OnTrialDeadline;
            _dispatcher.UpdateService.StartupTrialConfirmed -= OnStartupTrialConfirmed;
        }
        _logger.LogInformation("MainWindow closed; disposing desktop host services.");
        StateChanged -= OnWindowStateChanged;
        _appConfigStore.UiPreferencesUpdated -= OnUiPreferencesUpdated;
        _dispatcher.EventPublished -= OnBridgeEventPublished;
        if (WebView.CoreWebView2 is not null)
        {
            WebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceivedAsync;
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
