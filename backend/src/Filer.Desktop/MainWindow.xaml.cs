using System.IO;
using System.Net;
using System.Text.Json;
using System.Windows;
using Filer.Desktop.Interop;
using Filer.Host.Bridge;
using Filer.Host.Host;
using Filer.Host.Server;
using Filer.Host.Storage;
using Filer.Host.Storage.Local;
using Filer.Host.Storage.Nfs;
using Microsoft.Web.WebView2.Core;

namespace Filer.Desktop;

public partial class MainWindow : Window
{
    private readonly string[] _launchArgs;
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

    public MainWindow(string[]? launchArgs = null)
    {
        InitializeComponent();

        _launchArgs = launchArgs ?? [];
        Win32WindowInterop.AttachWorkAreaMaximizationHook(this);

        _windowController = new WpfWindowController(this);
        _storageRegistry = new StorageRegistry();
        _localVolumeManager = new LocalVolumeManager(_storageRegistry);
        _localVolumeManager.RefreshVolumes();
        _nfsVolumeManager = new NfsVolumeManager(_storageRegistry);
        _systemFolderResolver = new SystemFolderResolver(_localVolumeManager);

        _streamRegistry = new StreamContentRegistry();
        _dispatcher = new BridgeDispatcher(
            _windowController,
            _storageRegistry,
            _localVolumeManager,
            _systemFolderResolver,
            streamRegistry: _streamRegistry,
            nfsVolumeManager: _nfsVolumeManager);
        _deviceChangeMonitor = new DeviceChangeMonitor(this, () => _localVolumeManager.ScheduleRefresh());
        _loopbackServer = new LoopbackBridgeServer(_dispatcher, _streamRegistry);

        _dispatcher.EventPublished += OnBridgeEventPublished;

        Loaded += OnLoadedAsync;
        Closed += OnClosed;
    }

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

            var bootstrapPayload = JsonSerializer.Serialize(new
            {
                transport = "webview2",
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
                    RenderStartupError(
                        "未找到前端打包产物（dist/index.html）",
                        "请先在仓库根目录执行 <code>npm run build</code>，或使用 <code>--dev</code> 启动参数连接 Vite 开发服务器。");
                    return;
                }

                core.SetVirtualHostNameToFolderMapping(
                    _frontendTarget.VirtualHostName,
                    _frontendTarget.DistDirectory,
                    CoreWebView2HostResourceAccessKind.Allow);
            }

            core.Navigate(_frontendTarget.EntryUri.ToString());
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"初始化 Filer 桌面宿主失败：\n{ex.Message}",
                "Filer 启动错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private static void ConfigureWebViewSettings(CoreWebView2 core, bool isDebugBuild)
    {
        var settings = core.Settings;
        settings.IsWebMessageEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = true;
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
        catch
        {
            // Ignore errors if the window is closing during an in-flight RPC call.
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

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess || _frontendTarget is null)
        {
            return;
        }

        if (_frontendTarget.ResolvedMode == FrontendMode.Development)
        {
            var encodedUrl = WebUtility.HtmlEncode(_frontendTarget.EntryUri.ToString());
            RenderStartupError(
                "无法连接到 Vite 开发服务器",
                $"当前目标地址：<code>{encodedUrl}</code>（错误状态：{e.WebErrorStatus}）。<br/>请先在仓库根目录运行 <code>npm run dev</code>，然后点击下方重试按钮。");
        }
    }

    private void RenderStartupError(string title, string detailHtml)
    {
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
        _dispatcher.EventPublished -= OnBridgeEventPublished;
        if (WebView.CoreWebView2 is not null)
        {
            WebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceivedAsync;
            WebView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
        }

        _deviceChangeMonitor.Dispose();
        _localVolumeManager.Dispose();
        _nfsVolumeManager.Dispose();
        _loopbackServer.Dispose();
        _dispatcher.Dispose();
        _windowController.Dispose();
    }
}
