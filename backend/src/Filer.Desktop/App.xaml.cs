using System.Windows;
using System.Windows.Threading;
using Filer.Host.Diagnostics;
using Filer.Host.Storage.Local;
using Microsoft.Extensions.Logging;

namespace Filer.Desktop;

public partial class App : Application
{
    private FilerLogHost? _logHost;
    private ILogger<App>? _logger;
    private int _isShowingFatalDialog;

    protected override void OnStartup(StartupEventArgs e)
    {
        _logHost = FilerLogHost.CreateRollingFile(new RollingFileLoggerOptions
        {
            LogDirectory = FilerLogging.DefaultLogDirectory,
            MinimumLevel = LogLevel.Information,
        });
        _logger = _logHost.CreateLogger<App>();

        RegisterGlobalExceptionHandlers();
        _logger.LogInformation(
            "Filer desktop starting. Version={Version}, LogDirectory={LogDirectory}, Args={Args}",
            typeof(App).Assembly.GetName().Version?.ToString() ?? "0.1.0",
            _logHost.LogDirectory,
            string.Join(' ', e.Args));

        base.OnStartup(e);

        try
        {
            var mainWindow = new MainWindow(e.Args, _logHost);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Fatal exception during MainWindow startup.");
            _logHost.Flush();
            ShowRecoveryDialog(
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
        _logHost?.Dispose();
        _logHost = null;
        base.OnExit(e);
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
        if (Interlocked.Exchange(ref _isShowingFatalDialog, 1) != 0)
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
                    WindowsShellFileOperations.Instance.OpenDirectory(_logHost?.LogDirectory ?? FilerLogging.DefaultLogDirectory);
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
