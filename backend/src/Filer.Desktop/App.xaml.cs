using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Filer.Host.Diagnostics;
using Filer.Host.Host;
using Filer.Host.Updates;
using Filer.Host.Storage.Local;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace Filer.Desktop;

public partial class App : Application
{
    /// <summary>
    /// Named mutex referenced by the Windows installer (Inno Setup AppMutex) to detect running instances
    /// during upgrade and uninstall so no residual process remains.
    /// </summary>
    public const string RunningInstanceMutexName = "Filer.Desktop.Running";

    private const string BackgroundUpdateMutexName = "Filer.Desktop.BackgroundUpdate";
    private RestartTransaction? _restart;
    private Mutex? _backgroundUpdateMutex;
    internal bool BackgroundUpdateTrial { get; private set; }
    internal bool ExitingWindows { get; private set; }
    internal bool ApplyUpdateWithoutReopening { get; private set; }

    internal void BeginBackgroundUpdate()
    {
        ApplyUpdateWithoutReopening = true;
        // Keep the named object open until OnExit completes. A new start waits
        // for the commit without letting the hidden trial wait on itself.
        _backgroundUpdateMutex = new Mutex(initiallyOwned: true, name: BackgroundUpdateMutexName, out var created);
        if (!created)
        {
            _backgroundUpdateMutex.Dispose();
            _backgroundUpdateMutex = null;
            _logger?.LogInformation("A background update is already in progress.");
            Interlocked.Exchange(ref _restart, null)?.Dispose();
        }
    }

    private static bool WaitForBackgroundUpdate()
    {
        if (!Mutex.TryOpenExisting(BackgroundUpdateMutexName, out var mutex)) return false;
        using (mutex)
        {
            try
            {
                if (mutex.WaitOne(TimeSpan.FromMinutes(8))) mutex.ReleaseMutex();
            }
            catch (AbandonedMutexException) { mutex.ReleaseMutex(); }
        }
        return true;
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        ExitingWindows = true;
        base.OnSessionEnding(e);
        if (e.Cancel) ExitingWindows = false;
    }

    internal void SetRestart(RestartTransaction transaction)
    {
        if (Interlocked.CompareExchange(ref _restart, transaction, null) is not null)
            throw new InvalidOperationException("已安排重启更新。");
    }

    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _activationWait;
    internal bool RestartPending => _restart is not null;

    private bool RegisterInstance(bool launchAtLogin)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var name = @"Local\Filer.Desktop.Activate." + identity.User?.Value;
        _activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var created);
        if (!created)
        {
            if (!launchAtLogin) _activationEvent.Set();
            return false;
        }
        _activationWait = ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(() => (MainWindow as MainWindow)?.RestoreFromTray())),
            null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }

    private Mutex? _runningInstanceMutex;
    private FilerLogHost? _logHost;
    private ILogger<App>? _logger;
    private int _isShowingFatalDialog;

    protected override void OnStartup(StartupEventArgs e)
    {
        var updates = new DefaultUpdateEnvironment();
        BackgroundUpdateTrial = updates.IsTrial &&
            e.Args.Contains(RestartTransaction.BackgroundTrialArgument, StringComparer.Ordinal);
        var waitedForUpdate = !updates.IsTrial &&
            !e.Args.Contains("--recovery", StringComparer.OrdinalIgnoreCase) && WaitForBackgroundUpdate();
        if (updates.TryStartActive(e.Args, allowRedirectFromSlot: waitedForUpdate))
        {
            Shutdown();
            return;
        }

        if (!BackgroundUpdateTrial && !RegisterInstance(e.Args.Contains("--startup", StringComparer.OrdinalIgnoreCase)))
        {
            Shutdown();
            return;
        }

        _runningInstanceMutex = new Mutex(initiallyOwned: false, name: RunningInstanceMutexName);

        _logHost = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions
        {
            LogDirectory = FilerLogging.DefaultLogDirectory,
            MinimumLevel = LogLevel.Information,
        });
        _logger = _logHost.CreateLogger<App>();

        RegisterGlobalExceptionHandlers();
        _logger.LogInformation(
            "Filer desktop starting. Version={Version}, LogDirectory={LogDirectory}, Args={Args}",
            typeof(App).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            _logHost.LogDirectory,
            string.Join(' ', e.Args));

        base.OnStartup(e);

        if (!EnsureWebView2RuntimeAvailable())
        {
            Shutdown(2);
            return;
        }

        try
        {
            var mainWindow = new MainWindow(e.Args, _logHost);
            MainWindow = mainWindow;
            if (BackgroundUpdateTrial)
            {
                // WebView2 owns a child HWND. Keep it off-screen even if it
                // does not honor WPF opacity.
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                mainWindow.Left = SystemParameters.VirtualScreenLeft - 8192;
                mainWindow.Top = SystemParameters.VirtualScreenTop - 8192;
            }
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Fatal exception during MainWindow startup.");
            _logHost.Flush();
            if (!BackgroundUpdateTrial) ShowRecoveryDialog(
                "Filer 启动失败",
                $"初始化主窗口时遇到未处理异常：{ex.Message}\n\n详细诊断信息已记录到本地日志目录：\n{_logHost.LogDirectory}\n\n是否立即打开日志目录以协助排查？");
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _logger?.LogInformation("Filer desktop exiting with code {ExitCode}.", e.ApplicationExitCode);
        UnregisterGlobalExceptionHandlers();
        _logHost?.Flush();
        _activationWait?.Unregister(null);
        _activationEvent?.Dispose();
        _runningInstanceMutex?.Dispose();
        _runningInstanceMutex = null;
        base.OnExit(e);

        using var restart = Interlocked.Exchange(ref _restart, null);
        if (restart is not null && e.ApplicationExitCode == 0)
        {
            try
            {
                if (!ExitingWindows) restart.CompleteShutdown(reopen: !ApplyUpdateWithoutReopening);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Update did not complete; the previous version remains available.");
                if (!ApplyUpdateWithoutReopening)
                    MessageBox.Show(ex.Message, "Filer 更新未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        _backgroundUpdateMutex?.ReleaseMutex();
        _backgroundUpdateMutex?.Dispose();
        _backgroundUpdateMutex = null;
        _logHost?.Dispose();
        _logHost = null;
    }

    private bool EnsureWebView2RuntimeAvailable()
    {
        var status = WebView2RuntimeProbe.Check(() => CoreWebView2Environment.GetAvailableBrowserVersionString());
        if (status.IsAvailable)
        {
            _logger?.LogInformation(
                "Detected Microsoft Edge WebView2 Runtime version: {WebView2Version}",
                status.InstalledVersion);
            return true;
        }

        _logger?.LogCritical(
            "Microsoft Edge WebView2 Runtime was not found: {ErrorMessage}",
            status.ErrorMessage ?? "<none>");
        _logHost?.Flush();

        if (!BackgroundUpdateTrial) PromptInstallWebView2Runtime(status.ErrorMessage);
        return false;
    }

    internal static void PromptInstallWebView2Runtime(string? detail = null, ILogger? logger = null)
    {
        var result = MessageBox.Show(
            WebView2RuntimeProbe.BuildMissingRuntimeMessage(detail),
            WebView2RuntimeProbe.BuildMissingRuntimeTitle(),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                Process.Start(new ProcessStartInfo(WebView2RuntimeProbe.OfficialDownloadPageUrl)
                {
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to open Microsoft Edge WebView2 Runtime download page.");
            }
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void UnregisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogCritical(
            e.Exception,
            "Unhandled WPF Dispatcher exception caught by global handler: {Message}",
            e.Exception.Message);
        _logHost?.Flush();

        // Prevent immediate silent crash / white screen by keeping the UI message pump alive.
        e.Handled = true;

        var logDir = _logHost?.LogDirectory ?? FilerLogging.DefaultLogDirectory;
        ShowRecoveryDialog(
            "Filer 捕获到未处理异常",
            $"应用程序遇到了意外错误，已尝试拦截以避免闪退：\n{e.Exception.Message}\n\n错误堆栈已自动写入本地日志目录：\n{logDir}\n\n点击“是”可立即打开日志目录，点击“否”继续运行。");
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.LogCritical(
                ex,
                "Unhandled AppDomain exception (IsTerminating={IsTerminating}): {Message}",
                e.IsTerminating,
                ex.Message);
        }
        else
        {
            _logger?.LogCritical(
                "Unhandled non-Exception AppDomain error (IsTerminating={IsTerminating}): {ErrorObject}",
                e.IsTerminating,
                e.ExceptionObject?.ToString() ?? "<null>");
        }

        _logHost?.Flush();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.LogError(
            e.Exception,
            "Unobserved background task exception intercepted: {Message}",
            e.Exception.Message);
        _logHost?.Flush();
        e.SetObserved();
    }

    private void ShowRecoveryDialog(string title, string message)
    {
        if (BackgroundUpdateTrial || Interlocked.Exchange(ref _isShowingFatalDialog, 1) != 0)
        {
            return;
        }

        try
        {
            var result = MessageBox.Show(
                message,
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Error);

            if (result == MessageBoxResult.Yes)
            {
                try
                {
                    var logDirectory = _logHost?.LogDirectory ?? FilerLogging.DefaultLogDirectory;
                    System.IO.Directory.CreateDirectory(WindowsLongPath.ToIoPath(logDirectory));
                    WindowsShellFileOperations.Instance.OpenDirectory(logDirectory);
                }
                catch (Exception openEx)
                {
                    _logger?.LogWarning(openEx, "Failed to open log directory from global recovery dialog.");
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isShowingFatalDialog, 0);
        }
    }
}
