using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Filer.Host.Storage;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Diagnostics;

/// <summary>
/// Options controlling local daily + size-capped rolling log files written under
/// <c>%LOCALAPPDATA%\Filer\logs\</c>.
/// </summary>
public sealed record RollingFileLoggerOptions
{
    public const long DefaultMaxFileSizeBytes = 10 * 1024 * 1024; // 10 MiB
    public const int DefaultMaxRetainedFiles = 14;
    public const string DefaultFilePrefix = "filer";

    public string LogDirectory { get; init; } = FilerLogging.DefaultLogDirectory;
    public string FilePrefix { get; init; } = DefaultFilePrefix;
    public LogLevel MinimumLevel { get; init; } = LogLevel.Information;
    public long MaxFileSizeBytes { get; init; } = DefaultMaxFileSizeBytes;
    public int MaxRetainedFiles { get; init; } = DefaultMaxRetainedFiles;
}

/// <summary>
/// Thread-safe <see cref="ILoggerProvider"/> that writes structured, timestamped log entries
/// with scope properties and exception diagnostics to daily + size-rolled UTF-8 log files.
/// Never throws to callers if filesystem I/O fails.
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly RollingFileLoggerOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, RollingFileLogger> _loggers = new(StringComparer.Ordinal);
    private readonly object _writeGate = new();
    internal FeedbackExceptionContext FeedbackContext { get; }
    private IExternalScopeProvider _scopeProvider = new LoggerExternalScopeProvider();

    private StreamWriter? _writer;
    private string? _currentDateStamp;
    private int _currentPartIndex;
    private string? _currentFilePath;
    private long _currentFileBytes;
    private bool _disposed;

    public RollingFileLoggerProvider(
        RollingFileLoggerOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        var resolved = options ?? new RollingFileLoggerOptions();
        _options = resolved with
        {
            LogDirectory = string.IsNullOrWhiteSpace(resolved.LogDirectory)
                ? FilerLogging.DefaultLogDirectory
                : resolved.LogDirectory.Trim(),
            FilePrefix = string.IsNullOrWhiteSpace(resolved.FilePrefix)
                ? RollingFileLoggerOptions.DefaultFilePrefix
                : resolved.FilePrefix.Trim(),
            MaxFileSizeBytes = Math.Max(4 * 1024, resolved.MaxFileSizeBytes),
            MaxRetainedFiles = Math.Max(1, resolved.MaxRetainedFiles),
        };
        _clock = clock ?? (() => DateTimeOffset.Now);

        TryEnsureDirectoryExists();
        FeedbackContext = new FeedbackExceptionContext(_options.LogDirectory, _clock());
    }

    public string LogDirectory => _options.LogDirectory;
    public LogLevel MinimumLevel => _options.MinimumLevel;

    public string? CurrentLogFilePath
    {
        get
        {
            lock (_writeGate)
            {
                return _currentFilePath;
            }
        }
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new RollingFileLogger(this, name));

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopeProvider = scopeProvider ?? new LoggerExternalScopeProvider();
    }

    public FilerLogDiagnosticsDto GetDiagnosticsSnapshot()
    {
        lock (_writeGate)
        {
            var files = EnumerateOwnedLogFilesUnsafe();
            long totalBytes = 0;
            foreach (var file in files)
            {
                try
                {
                    totalBytes += file.Length;
                }
                catch
                {
                    // Ignore transient file metadata errors.
                }
            }

            return new FilerLogDiagnosticsDto
            {
                LogDirectory = _options.LogDirectory,
                CurrentLogFilePath = _currentFilePath ?? files.LastOrDefault()?.FullName,
                RetainedFileCount = files.Count,
                TotalSizeBytes = totalBytes,
                LoggingEnabled = !_disposed,
            };
        }
    }

    internal FeedbackExceptionContext.Capture GetFeedbackCapture() => FeedbackContext.Snapshot(_clock());

    public void Flush()
    {
        lock (_writeGate)
        {
            try
            {
                _writer?.Flush();
            }
            catch
            {
                // Logging must never disrupt application execution.
            }
        }
    }

    internal bool IsEnabled(LogLevel logLevel) =>
        !_disposed && logLevel != LogLevel.None && logLevel >= _options.MinimumLevel;

    internal void WriteEntry<TState>(
        string categoryName,
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        string message;
        try
        {
            message = formatter(state, exception);
        }
        catch
        {
            message = state?.ToString() ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(message) && exception is null)
        {
            return;
        }

        var now = _clock();
        FeedbackContext.Observe(now, categoryName, logLevel, state, exception);
        var line = FormatEntry(now, logLevel, categoryName, eventId, state, message, exception);
        var byteCount = Encoding.UTF8.GetByteCount(line);

        lock (_writeGate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriterForTimestampUnsafe(now, byteCount);
                if (_writer is null)
                {
                    return;
                }

                _writer.Write(line);
                _writer.Flush();
                _currentFileBytes += byteCount;
            }
            catch
            {
                // Swallow I/O exceptions so logging failures never crash storage or UI flows.
                CloseWriterUnsafe();
            }
        }
    }

    private string FormatEntry<TState>(
        DateTimeOffset timestamp,
        LogLevel logLevel,
        string categoryName,
        EventId eventId,
        TState state,
        string message,
        Exception? exception)
    {
        var sb = new StringBuilder(256);
        sb.Append(timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
        sb.Append(" [");
        sb.Append(ToShortLevel(logLevel));
        sb.Append("] ");
        sb.Append(categoryName);

        if (eventId.Id != 0 || !string.IsNullOrWhiteSpace(eventId.Name))
        {
            sb.Append(" (");
            sb.Append(string.IsNullOrWhiteSpace(eventId.Name)
                ? eventId.Id.ToString(CultureInfo.InvariantCulture)
                : $"{eventId.Id}:{eventId.Name}");
            sb.Append(')');
        }

        // Append structured scope properties if present.
        var scopes = new List<string>();
        _scopeProvider.ForEachScope((scope, acc) =>
        {
            if (scope is null)
            {
                return;
            }

            if (scope is IEnumerable<KeyValuePair<string, object?>> kvps)
            {
                foreach (var kv in kvps)
                {
                    if (!string.Equals(kv.Key, "{OriginalFormat}", StringComparison.Ordinal))
                    {
                        acc.Add($"{kv.Key}={SanitizeInlineValue(kv.Value)}");
                    }
                }
            }
            else
            {
                acc.Add(SanitizeInlineValue(scope));
            }
        }, scopes);

        if (scopes.Count > 0)
        {
            sb.Append(" {");
            sb.Append(string.Join(", ", scopes));
            sb.Append('}');
        }

        sb.Append(" - ");
        sb.AppendLine(message);

        // Append structured properties from state when helpful (excluding OriginalFormat).
        if (state is IEnumerable<KeyValuePair<string, object?>> stateProperties)
        {
            List<string>? extras = null;
            foreach (var kv in stateProperties)
            {
                if (string.Equals(kv.Key, "{OriginalFormat}", StringComparison.Ordinal))
                {
                    continue;
                }

                extras ??= new List<string>();
                extras.Add($"{kv.Key}={SanitizeInlineValue(kv.Value)}");
            }

            if (extras is { Count: > 0 } && logLevel >= LogLevel.Warning)
            {
                sb.Append("  Context: ");
                sb.AppendLine(string.Join(", ", extras));
            }
        }

        if (exception is not null)
        {
            AppendExceptionDetails(sb, exception);
        }

        return sb.ToString();
    }

    private static void AppendExceptionDetails(StringBuilder sb, Exception exception)
    {
        if (exception is StorageException storageEx)
        {
            sb.Append("  StorageError: code=").Append(storageEx.ErrorCode)
                .Append(", rpcCode=").Append(storageEx.RpcCode)
                .Append(", retryable=").Append(storageEx.Retryable);
            if (!string.IsNullOrWhiteSpace(storageEx.VolumeId))
            {
                sb.Append(", volumeId=").Append(storageEx.VolumeId);
            }

            if (!string.IsNullOrWhiteSpace(storageEx.Path))
            {
                sb.Append(", path=").Append(storageEx.Path);
            }

            if (!string.IsNullOrWhiteSpace(storageEx.Details))
            {
                sb.Append(", details=").Append(storageEx.Details);
            }

            sb.AppendLine();
        }

        sb.Append("  Exception: ");
        sb.AppendLine(exception.ToString());
    }

    private static string SanitizeInlineValue(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return text.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string ToShortLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "LOG",
    };

    private void EnsureWriterForTimestampUnsafe(DateTimeOffset now, int incomingByteCount)
    {
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var dateChanged = !string.Equals(_currentDateStamp, dateStamp, StringComparison.Ordinal);
        var sizeExceeded = _writer is not null &&
                           _currentFileBytes > 0 &&
                           (_currentFileBytes + incomingByteCount) > _options.MaxFileSizeBytes;

        if (_writer is not null && !dateChanged && !sizeExceeded)
        {
            return;
        }

        CloseWriterUnsafe();
        Directory.CreateDirectory(_options.LogDirectory);

        if (dateChanged)
        {
            _currentDateStamp = dateStamp;
            _currentPartIndex = FindResumePartIndexUnsafe(dateStamp, incomingByteCount);
        }
        else if (sizeExceeded)
        {
            _currentPartIndex++;
        }

        var path = BuildLogFilePath(dateStamp, _currentPartIndex);
        while (File.Exists(path))
        {
            var existingLength = new FileInfo(path).Length;
            if (existingLength == 0 || (existingLength + incomingByteCount) <= _options.MaxFileSizeBytes)
            {
                break;
            }

            _currentPartIndex++;
            path = BuildLogFilePath(dateStamp, _currentPartIndex);
        }

        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.SequentialScan);

        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false,
        };
        _currentFilePath = path;
        _currentFileBytes = stream.Length;

        PruneOldLogFilesUnsafe();
    }

    private int FindResumePartIndexUnsafe(string dateStamp, int incomingByteCount)
    {
        var highestPartIndex = -1;
        FileInfo? highestFile = null;

        foreach (var file in EnumerateOwnedLogFilesUnsafe())
        {
            if (TryParseOwnedLogFileName(file.Name, out var fileDateStamp, out var partIndex) &&
                string.Equals(fileDateStamp, dateStamp, StringComparison.Ordinal) &&
                partIndex > highestPartIndex)
            {
                highestPartIndex = partIndex;
                highestFile = file;
            }
        }

        if (highestPartIndex < 0 || highestFile is null)
        {
            return 0;
        }

        var existingLength = highestFile.Length;
        if (existingLength == 0 || (existingLength + incomingByteCount) <= _options.MaxFileSizeBytes)
        {
            return highestPartIndex;
        }

        return highestPartIndex + 1;
    }

    private string BuildLogFilePath(string dateStamp, int partIndex)
    {
        var fileName = partIndex == 0
            ? $"{_options.FilePrefix}-{dateStamp}.log"
            : $"{_options.FilePrefix}-{dateStamp}.{partIndex}.log";
        return Path.Combine(_options.LogDirectory, fileName);
    }

    private void PruneOldLogFilesUnsafe()
    {
        var files = EnumerateOwnedLogFilesUnsafe();
        if (files.Count <= _options.MaxRetainedFiles)
        {
            return;
        }

        var toDeleteCount = files.Count - _options.MaxRetainedFiles;
        for (var i = 0; i < toDeleteCount; i++)
        {
            var file = files[i];
            if (string.Equals(file.FullName, _currentFilePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                file.Delete();
            }
            catch
            {
                // Best-effort retention cleanup.
            }
        }
    }

    private List<FileInfo> EnumerateOwnedLogFilesUnsafe()
    {
        if (!Directory.Exists(_options.LogDirectory))
        {
            return new List<FileInfo>();
        }

        try
        {
            var pattern = $"{_options.FilePrefix}-*.log";
            var matches = new List<(FileInfo File, string DateStamp, int PartIndex)>();

            foreach (var file in new DirectoryInfo(_options.LogDirectory)
                         .EnumerateFiles(pattern, SearchOption.TopDirectoryOnly))
            {
                if (TryParseOwnedLogFileName(file.Name, out var dateStamp, out var partIndex))
                {
                    matches.Add((file, dateStamp, partIndex));
                }
            }

            matches.Sort(static (a, b) =>
            {
                var dateCompare = string.CompareOrdinal(a.DateStamp, b.DateStamp);
                if (dateCompare != 0)
                {
                    return dateCompare;
                }

                var partCompare = a.PartIndex.CompareTo(b.PartIndex);
                if (partCompare != 0)
                {
                    return partCompare;
                }

                return a.File.LastWriteTimeUtc.CompareTo(b.File.LastWriteTimeUtc);
            });

            return matches.Select(m => m.File).ToList();
        }
        catch
        {
            return new List<FileInfo>();
        }
    }

    private bool TryParseOwnedLogFileName(string fileName, out string dateStamp, out int partIndex)
    {
        dateStamp = string.Empty;
        partIndex = 0;

        var prefixWithDash = $"{_options.FilePrefix}-";
        const string suffix = ".log";
        if (!fileName.StartsWith(prefixWithDash, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var middle = fileName.AsSpan(
            prefixWithDash.Length,
            fileName.Length - prefixWithDash.Length - suffix.Length);

        if (middle.Length < 8)
        {
            return false;
        }

        var dateSpan = middle[..8];
        for (var i = 0; i < 8; i++)
        {
            if (!char.IsAsciiDigit(dateSpan[i]))
            {
                return false;
            }
        }

        if (middle.Length == 8)
        {
            dateStamp = dateSpan.ToString();
            partIndex = 0;
            return true;
        }

        if (middle[8] != '.' || middle.Length < 10)
        {
            return false;
        }

        var partSpan = middle[9..];
        if (!int.TryParse(partSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPart) ||
            parsedPart < 0)
        {
            return false;
        }

        dateStamp = dateSpan.ToString();
        partIndex = parsedPart;
        return true;
    }

    private void TryEnsureDirectoryExists()
    {
        try
        {
            Directory.CreateDirectory(_options.LogDirectory);
        }
        catch
        {
            // Defer directory creation until first write.
        }
    }

    private void CloseWriterUnsafe()
    {
        if (_writer is null)
        {
            return;
        }

        try
        {
            _writer.Flush();
            _writer.Dispose();
        }
        catch
        {
            // Ignore disposal failures.
        }
        finally
        {
            _writer = null;
        }
    }

    public void Dispose()
    {
        lock (_writeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseWriterUnsafe();
        }
    }

    private sealed class RollingFileLogger : ILogger
    {
        private readonly RollingFileLoggerProvider _provider;
        private readonly string _categoryName;

        public RollingFileLogger(RollingFileLoggerProvider provider, string categoryName)
        {
            _provider = provider;
            _categoryName = categoryName;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            _provider._scopeProvider.Push(state);

        public bool IsEnabled(LogLevel logLevel) => _provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            _provider.WriteEntry(_categoryName, logLevel, eventId, state, exception, formatter);
        }
    }
}
