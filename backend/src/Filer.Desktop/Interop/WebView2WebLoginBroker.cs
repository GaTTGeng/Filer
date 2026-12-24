using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Filer.Host.Storage.Cloud;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Filer.Desktop.Interop;

/// <summary>
/// Desktop <see cref="IWebLoginBroker"/> that opens an in-app WebView2 modal login window,
/// monitors navigation and storage changes, and automatically captures session cookies and/or tokens.
/// </summary>
public sealed class WebView2WebLoginBroker : IWebLoginBroker
{
    private readonly Window _owner;
    private readonly ILogger _logger;

    public WebView2WebLoginBroker(Window owner, ILogger logger)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsSupported => true;

    public Task<WebLoginCaptureOutput> CaptureAsync(
        CloudWebLoginRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var tcs = new TaskCompletionSource<WebLoginCaptureOutput>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = _owner.Dispatcher.BeginInvoke(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                var dialog = new CloudWebLoginWindow(_owner, request, _logger);
                using var cancelReg = cancellationToken.Register(() =>
                {
                    _ = dialog.Dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            dialog.Close();
                        }
                        catch
                        {
                        }
                    });
                });

                dialog.ShowDialog();
                tcs.TrySetResult(dialog.Result);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "In-app WebView2 cloud login failed.");
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }

    private sealed class CloudWebLoginWindow : Window
    {
        private readonly CloudWebLoginRequest _request;
        private readonly ILogger _logger;
        private readonly WebView2 _webView;
        private readonly TextBlock _statusText;
        private readonly Button _captureButton;
        private readonly DispatcherTimer _pollTimer;
        private readonly HashSet<string> _targetCookieNames;
        private readonly IReadOnlyList<string> _targetTokenKeys;

        private bool _completed;
        private bool _probing;
        private bool _initialNavigationDone;
        private HashSet<string> _initialCookieSnapshot = new(StringComparer.OrdinalIgnoreCase);
        private string? _initialTokenSnapshot;

        public WebLoginCaptureOutput Result { get; private set; } = new()
        {
            Cancelled = true,
            Message = "已取消登录。",
        };

        public CloudWebLoginWindow(Window owner, CloudWebLoginRequest request, ILogger logger)
        {
            _request = request;
            _logger = logger;
            _targetCookieNames = new HashSet<string>(
                request.CaptureCookieNames ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            _targetTokenKeys = request.CaptureTokenKeys is { Count: > 0 }
                ? request.CaptureTokenKeys
                : ["token", "access_token", "auth_token", "jwt"];

            Owner = owner;
            Title = string.IsNullOrWhiteSpace(request.Title) ? "登录云盘账号" : request.Title;
            Width = 960;
            Height = 700;
            MinWidth = 640;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFA));

            var rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Top status & action bar
            var headerBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0xE7, 0xEB)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(14, 10, 14, 10),
            };

            var headerDock = new DockPanel { LastChildFill = true };

            _captureButton = new Button
            {
                Content = "已完成登录，立即连接",
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(12, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x00, 0x7A, 0xFF)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                FontSize = 12.5,
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            _captureButton.Click += async (_, _) => await TryCaptureCredentialsAsync(manualTrigger: true);
            if (request.OAuthCallback is not null)
            {
                _captureButton.Visibility = Visibility.Collapsed;
            }
            DockPanel.SetDock(_captureButton, Dock.Right);

            _statusText = new TextBlock
            {
                Text = request.OAuthCallback is not null
                    ? "请在下方登录。若需手机验证，验证后请等待页面自动跳转并挂载云盘。"
                    : "请在下方页面中完成登录，登录成功后将自动连接云盘…",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            headerDock.Children.Add(_captureButton);
            headerDock.Children.Add(_statusText);
            headerBorder.Child = headerDock;
            Grid.SetRow(headerBorder, 0);

            _webView = new WebView2();
            Grid.SetRow(_webView, 1);

            rootGrid.Children.Add(headerBorder);
            rootGrid.Children.Add(_webView);
            Content = rootGrid;

            _pollTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1200),
            };
            _pollTimer.Tick += async (_, _) =>
            {
                if (_initialNavigationDone && !_completed)
                {
                    await TryCaptureCredentialsAsync(manualTrigger: false);
                }
            };

            Loaded += OnLoadedAsync;
            Closed += OnClosed;
        }

        private async void OnLoadedAsync(object sender, RoutedEventArgs e)
        {
            try
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Filer",
                    "WebView2-CloudLogin");

                var env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: userDataFolder);

                var options = _request.OAuthCallback is null ? null : env.CreateCoreWebView2ControllerOptions();
                if (options is not null)
                {
                    options.IsInPrivateModeEnabled = true;
                }

                await _webView.EnsureCoreWebView2Async(env, options);
                var core = _webView.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;

                if (_request.OAuthCallback is not null)
                {
                    void CompleteCallback(string url)
                    {
                        if (_completed) return;
                        _completed = true;
                        Result = new WebLoginCaptureOutput { FinalUrl = url };
                        _ = Dispatcher.BeginInvoke(Close);
                    }

                    core.NewWindowRequested += (_, args) =>
                    {
                        args.Handled = true;
                        if (_completed || !_request.TryMatchOAuthCallback(args.Uri, out var intermediate))
                            return;

                        var url = args.Uri;
                        if (intermediate)
                        {
                            // Keep the provider redirect in the current private login session.
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (!_completed) core.Navigate(url);
                            });
                        }
                        else
                        {
                            CompleteCallback(url);
                        }
                    };
                    core.NavigationStarting += (_, args) =>
                    {
                        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) ||
                            uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
                        {
                            args.Cancel = true;
                            return;
                        }

                        if (!_request.TryMatchOAuthCallback(args.Uri, out var intermediate))
                            return;

                        if (intermediate)
                        {
                            _statusText.Text = "正在完成云盘授权，请等待跳转…";
                            return;
                        }

                        args.Cancel = true;
                        CompleteCallback(args.Uri);
                    };
                    core.Navigate(_request.LoginUrl);
                    return;
                }

                // Snapshot existing cookies so auto-capture only triggers on freshly established login state
                // (or when user explicitly clicks "已完成登录，立即连接").
                var existingCookies = await core.CookieManager.GetCookiesAsync(_request.LoginUrl);
                _initialCookieSnapshot = new HashSet<string>(
                    existingCookies.Select(c => $"{c.Name}={c.Value}"),
                    StringComparer.Ordinal);

                core.NavigationCompleted += async (_, args) =>
                {
                    if (!args.IsSuccess || _completed)
                    {
                        return;
                    }

                    if (!_initialNavigationDone)
                    {
                        _initialTokenSnapshot = await TryExtractStorageTokenAsync(core);
                        _initialNavigationDone = true;
                        _pollTimer.Start();
                        return;
                    }

                    await TryCaptureCredentialsAsync(manualTrigger: false);
                };

                core.Navigate(_request.LoginUrl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize WebView2 cloud login window.");
                Result = new WebLoginCaptureOutput
                {
                    Cancelled = false,
                    Message = $"无法启动内置登录窗口：{ex.Message}",
                };
                Close();
            }
        }

        private async Task TryCaptureCredentialsAsync(bool manualTrigger)
        {
            if (_completed || _probing || _webView.CoreWebView2 is null)
            {
                return;
            }

            _probing = true;
            try
            {
                var core = _webView.CoreWebView2;
                var currentUrl = core.Source ?? _request.LoginUrl;

                var cookieList = await core.CookieManager.GetCookiesAsync(currentUrl);
                var distinctCookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in cookieList)
                {
                    if (!string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrEmpty(c.Value))
                    {
                        distinctCookies[c.Name] = c.Value;
                    }
                }

                // Also inspect localStorage/sessionStorage for SPA tokens (e.g., AList/OpenList JWT).
                var extractedToken = await TryExtractStorageTokenAsync(core);

                var hasNewToken = !string.IsNullOrWhiteSpace(extractedToken) &&
                    !string.Equals(extractedToken, _initialTokenSnapshot, StringComparison.Ordinal);

                var hasNewTargetCookie = _targetCookieNames.Count > 0 && distinctCookies.Any(kv =>
                    _targetCookieNames.Contains(kv.Key) &&
                    !_initialCookieSnapshot.Contains($"{kv.Key}={kv.Value}"));

                var hasAnyCapturedMaterial = !string.IsNullOrWhiteSpace(extractedToken) || distinctCookies.Count > 0;
                var shouldComplete = manualTrigger
                    ? hasAnyCapturedMaterial
                    : (hasNewToken || hasNewTargetCookie);

                if (!shouldComplete)
                {
                    if (manualTrigger)
                    {
                        _statusText.Text = "暂未检测到登录状态，请先完成账号登录后再点击连接。";
                    }

                    return;
                }

                var cookieHeader = distinctCookies.Count > 0
                    ? string.Join("; ", distinctCookies.Select(kv => $"{kv.Key}={kv.Value}"))
                    : null;

                _completed = true;
                _pollTimer.Stop();
                Result = new WebLoginCaptureOutput
                {
                    Cancelled = false,
                    FinalUrl = currentUrl,
                    BearerToken = extractedToken,
                    CookieHeader = cookieHeader,
                    CookieCount = distinctCookies.Count,
                    Message = "登录成功，正在连接云盘…",
                };
                Close();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error probing WebView2 cloud login credentials.");
            }
            finally
            {
                _probing = false;
            }
        }

        private async Task<string?> TryExtractStorageTokenAsync(CoreWebView2 core)
        {
            try
            {
                var keysJson = JsonSerializer.Serialize(_targetTokenKeys);
                var script = $$"""
                    (() => {
                      const keys = {{keysJson}};
                      const pick = (store) => {
                        if (!store) return null;
                        for (const k of keys) {
                          try {
                            const v = store.getItem(k);
                            if (v && v.length >= 8) return v;
                          } catch {}
                        }
                        return null;
                      };
                      return pick(window.localStorage) || pick(window.sessionStorage) || null;
                    })();
                    """;

                var raw = await core.ExecuteScriptAsync(script);
                if (string.IsNullOrWhiteSpace(raw) || raw == "null")
                {
                    return null;
                }

                var token = JsonSerializer.Deserialize<string>(raw);
                return string.IsNullOrWhiteSpace(token) ? null : token.Trim();
            }
            catch
            {
                return null;
            }
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            _completed = true;
            _pollTimer.Stop();
            try
            {
                _webView.Dispose();
            }
            catch
            {
            }
        }
    }
}
