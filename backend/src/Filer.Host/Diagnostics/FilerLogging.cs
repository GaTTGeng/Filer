using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Diagnostics;

public sealed record FilerLogDiagnosticsDto
{
    public string LogDirectory { get; init; } = string.Empty;
    public string? CurrentLogFilePath { get; init; }
    public int RetainedFileCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public bool LoggingEnabled { get; init; }
}

public sealed record ClientErrorReportDto
{
    public string Source { get; init; } = "frontend";
    public string Message { get; init; } = string.Empty;
    public string? Stack { get; init; }
    public string? ComponentStack { get; init; }
    public string? Url { get; init; }
    public string? Severity { get; init; }
    public string? ErrorKind { get; init; }
    public string? Extra { get; init; }
}

/// <summary>
/// Hosts Filer's <see cref="ILoggerFactory"/> and rolling file provider under
/// <c>%LOCALAPPDATA%\Filer\logs\</c>.
/// </summary>
public sealed class FilerLogHost : IDisposable
{
    private readonly RollingFileLoggerProvider? _fileProvider;
    private readonly bool _ownsLoggerFactory;
    private bool _disposed;

    public ILoggerFactory LoggerFactory { get; }
    public string LogDirectory { get; }

    private FilerLogHost(
        ILoggerFactory loggerFactory,
        RollingFileLoggerProvider? fileProvider,
        string logDirectory,
        bool ownsLoggerFactory)
    {
        LoggerFactory = loggerFactory;
        _fileProvider = fileProvider;
        LogDirectory = logDirectory;
        _ownsLoggerFactory = ownsLoggerFactory;
    }

    public static FilerLogHost CreateRollingFile(
        RollingFileLoggerOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        var resolved = options ?? new RollingFileLoggerOptions();
        var provider = new RollingFileLoggerProvider(resolved, clock);
        var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(resolved.MinimumLevel);
            builder.AddProvider(provider);
        });

        return new FilerLogHost(factory, provider, provider.LogDirectory, ownsLoggerFactory: true);
    }

    public static FilerLogHost CreateNull(string? logDirectory = null) =>
        new(
            NullLoggerFactory.Instance,
            fileProvider: null,
            logDirectory: string.IsNullOrWhiteSpace(logDirectory) ? FilerLogging.DefaultLogDirectory : logDirectory.Trim(),
            ownsLoggerFactory: false);

    public ILogger<T> CreateLogger<T>() => LoggerFactory.CreateLogger<T>();

    public ILogger CreateLogger(string categoryName) => LoggerFactory.CreateLogger(categoryName);

    public FilerLogDiagnosticsDto GetDiagnostics()
    {
        if (_fileProvider is not null)
        {
            return _fileProvider.GetDiagnosticsSnapshot();
        }

        return new FilerLogDiagnosticsDto
        {
            LogDirectory = LogDirectory,
            CurrentLogFilePath = null,
            RetainedFileCount = 0,
            TotalSizeBytes = 0,
            LoggingEnabled = false,
        };
    }

    internal FeedbackExceptionContext.Capture GetFeedbackCapture() => _fileProvider?.GetFeedbackCapture() ?? new([], "unavailable");
    internal IReadOnlyList<FeedbackExceptionContext.Entry> GetFeedbackContext() => GetFeedbackCapture().Entries;

    public void Flush()
    {
        _fileProvider?.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _fileProvider?.Flush();

        if (_ownsLoggerFactory)
        {
            LoggerFactory.Dispose();
        }
        else
        {
            _fileProvider?.Dispose();
        }
    }
}

public static class FilerLogging
{
    public static string DefaultLogDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Filer",
            "logs");
}
