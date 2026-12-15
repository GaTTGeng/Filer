using System.Globalization;
using System.Text.Json;
using Filer.Host.Storage;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Diagnostics;

// The client and inbox use one closed vocabulary. Never infer safe text from an
// arbitrary logger value or copy rendered messages/scopes/stack traces.
internal static class FeedbackFields
{
    private static readonly Dictionary<string, HashSet<string>> Fields = ReadFields();

    private static Dictionary<string, HashSet<string>> ReadFields()
    {
        using var stream = typeof(FeedbackFields).Assembly.GetManifestResourceStream("Filer.DiagnosticFields.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, HashSet<string>>>(stream)!;
    }

    internal static string? Safe(string key, object? value) =>
        value is string text && text.Length <= 80 && Fields[key].Contains(text) ? text : null;
}

internal sealed class FeedbackExceptionContext
{
    private const int Limit = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    internal sealed record Entry(
        string Time, string Area, string Level, string? Event, string? Error, bool Anchor,
        string? Operation = null, string? Provider = null, string? Stage = null, string? Outcome = null,
        int? HttpStatus = null, int? ElapsedMs = null, string? Route = null, string? Target = null, int? Trace = null,
        bool? PreviousRun = null);
    internal sealed record Capture(IReadOnlyList<Entry> Entries, string State);
    private sealed record Buffered(DateTimeOffset Time, Entry Item, string? Trace);
    private readonly Queue<Buffered> _recent = new();
    private readonly object _gate = new();
    private Buffered[] _failureWindow = [];
    private DateTimeOffset? _evicted;
    private readonly FeedbackCheckpoint _checkpoint;

    internal FeedbackExceptionContext(string directory, DateTimeOffset now)
    {
        _checkpoint = new FeedbackCheckpoint(directory);
        if (_checkpoint.Read(now, Lifetime) is { } previous)
        {
            var item = new Buffered(DateTimeOffset.Parse(previous.Time, CultureInfo.InvariantCulture), previous, null);
            _recent.Enqueue(item);
            _failureWindow = [item];
        }
    }

    private static int? Number(object? value, int min, int max) => value switch
    {
        int i when i >= min && i <= max => i,
        long n when n >= min && n <= max => (int)n,
        _ => null,
    };

    internal void Observe<T>(DateTimeOffset time, string category, LogLevel level, T state, Exception? exception)
    {
        const string host = "Filer.Host.";
        const string filer = "Filer.";
        var suffix = category.StartsWith(host, StringComparison.Ordinal) ? category[host.Length..] :
            category.StartsWith(filer, StringComparison.Ordinal) ? category[filer.Length..] : string.Empty;
        var area = FeedbackFields.Safe("area", suffix.Split('.', 2)[0]);
        if (area is null || level is not (LogLevel.Information or LogLevel.Warning or LogLevel.Error or LogLevel.Critical)) return;

        var props = state as IReadOnlyList<KeyValuePair<string, object?>>;
        var format = props is { Count: > 0 } && props[^1].Key == "{OriginalFormat}" ? props[^1].Value as string : null;
        object? Field(string key)
        {
            if (props is not null)
                for (var i = 0; i < props.Count; i++)
                    if (props[i].Key == key) return props[i].Value;
            return null;
        }
        // The client-error handler also emits a separate structured frontend_failure event.
        if (area == "Frontend" && format?.StartsWith("Client error [{Source}]", StringComparison.Ordinal) == true) return;
        // These local WebView details immediately follow their coded diagnostic.
        if (area == "Desktop" && format is "Microsoft Edge WebView2 Runtime is not installed."
            or "Failed to initialize Filer desktop host / WebView2."
            or "WebView2 process failed: Kind={ProcessFailedKind}, Reason={Reason}, ExitCode={ExitCode}, Source={Source}") return;
        const string desktopTemplate = "Diagnostic {Event} operation={Operation} stage={Stage} outcome={Outcome} error={ErrorType} elapsed={ElapsedMs} trace={CorrelationId}";
        var structured = format == OperationLog.Template || (area == "Desktop" && format == desktopTemplate);
        var kind = structured ? FeedbackFields.Safe("event", Field("Event")) : (area, format) switch
        {
            ("Desktop", _) when level == LogLevel.Critical => "desktop_crash",
            ("Storage", "Google Drive authorization completed.") => "google_authorized",
            ("Storage", "Google Drive storage registration completed.") => "google_registered",
            ("Storage", "Google Drive authorization failed ({ErrorType}).") => "google_auth_failed",
            ("Storage", "Google Drive storage registration failed ({ErrorType}).") => "google_registration_failed",
            ("Storage", "Google Drive mount verification failed ({ErrorType}).") => "google_mount_failed",
            ("Bridge", "RPC method {Method} failed with BridgeException code={RpcCode} in {ElapsedMs}ms: {Message}") => "rpc_failed",
            ("Bridge", "RPC method {Method} failed with StorageException [{ErrorCode}] volumeId={VolumeId} path={Path} in {ElapsedMs}ms: {Message}") => "storage_failed",
            ("Bridge", "Unhandled exception in RPC method {Method} after {ElapsedMs}ms: {Message}") => "rpc_unhandled",
            ("Bridge", "RPC method {Method} completed slowly in {ElapsedMs}ms.") => "rpc_slow",
            _ => null,
        };
        var error = structured || kind is "google_auth_failed" or "google_registration_failed" or "google_mount_failed"
            ? FeedbackFields.Safe("error", Field("ErrorType")) : null;
        error ??= exception switch
        {
            StorageException storage => FeedbackFields.Safe("error", Enum.GetName(storage.ErrorCode)),
            _ => FeedbackFields.Safe("error", exception?.GetType().Name),
        };
        var severity = level switch
        {
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "INF",
        };
        var entry = new Entry(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            area, severity, kind, error, false);
        string? trace = kind is not null ? OperationLog.CurrentId : null;
        if (structured)
        {
            entry = entry with
            {
                Operation = FeedbackFields.Safe("operation", Field("Operation")),
                Provider = FeedbackFields.Safe("provider", Field("Provider")),
                Stage = FeedbackFields.Safe("stage", Field("Stage")),
                Outcome = FeedbackFields.Safe("outcome", Field("Outcome")),
                HttpStatus = Number(Field("HttpStatus"), 100, 599),
                ElapsedMs = Number(Field("ElapsedMs"), 0, 600_000),
                Route = FeedbackFields.Safe("route", Field("Route")),
                Target = FeedbackFields.Safe("target", Field("Target")),
            };
            if (Field("CorrelationId") is string id && id.Length is 16 or 32 && id.All(char.IsAsciiHexDigit))
                trace = id;
        }
        else if (area == "Desktop" && format == "Microsoft Edge WebView2 Runtime was not found: {ErrorMessage}")
        {
            entry = entry with { Event = "desktop_startup", Operation = "desktop.start", Stage = "webview_initialize",
                Outcome = "failure", Error = "RuntimeMissing" };
        }
        else if (area == "Bridge" && kind is not null)
        {
            entry = entry with
            {
                Operation = FeedbackFields.Safe("operation", Field("Method")),
                ElapsedMs = Number(Field("ElapsedMs"), 0, 600_000),
            };
        }

        _checkpoint.Save(entry);
        lock (_gate)
        {
            while (_recent.TryPeek(out var first) && first.Time < time - Lifetime) _recent.Dequeue();
            if (_recent.Count >= Limit) _evicted = _recent.Dequeue().Time;
            _recent.Enqueue(new Buffered(time, entry, trace));
            // Successful background polling must not flush the last failure's lead-up.
            if (level >= LogLevel.Warning) _failureWindow = _recent.TakeLast(Limit / 2).ToArray();
            else if (_failureWindow.Length > 0 && _failureWindow[^1].Time < time - Lifetime) _failureWindow = [];
        }
    }

    internal Capture Snapshot(DateTimeOffset now)
    {
        Buffered[] items;
        bool truncated;
        lock (_gate)
        {
            bool Recent(Buffered x) => x.Time >= now - Lifetime && x.Time <= now;
            items = _recent.Where(Recent).ToArray();
            truncated = _evicted >= now - Lifetime;
            if (truncated && _failureWindow.Length > 0 && Recent(_failureWindow[^1]))
            {
                var before = _failureWindow.Where(Recent).ToArray();
                // Compare by reference: repeated identical entries are distinct events.
                if (!items.Any(x => ReferenceEquals(x, before[0])))
                {
                    var overlap = Array.FindLastIndex(items, x => ReferenceEquals(x, before[^1]));
                    items = [.. before, .. items.Skip(overlap + 1).TakeLast(Limit - before.Length)];
                }
            }
        }

        var anchor = Array.FindLastIndex(items, x => x.Item.Level != "INF");
        if (anchor >= 0)
        {
            // Prefer a specific cause to a contemporaneous generic bridge failure.
            var failure = items[anchor];
            if (failure.Item.Area == "Bridge")
                for (var i = anchor - 1; i >= 0 && failure.Time - items[i].Time <= TimeSpan.FromSeconds(10); i--)
                {
                    var candidate = items[i];
                    if (candidate.Item.Level == "INF" || candidate.Item.Area == "Bridge") continue;
                    if (candidate.Trace is not null && candidate.Trace == failure.Trace ||
                        failure.Trace is null && candidate.Item.Event is "google_auth_failed" or "google_registration_failed" or "google_mount_failed")
                    {
                        anchor = i;
                        break;
                    }
                }
        }
        var traces = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<Entry>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            int? ordinal = null;
            if (item.Trace is { } id)
            {
                traces.TryAdd(id, traces.Count + 1);
                ordinal = traces[id];
            }
            result.Add(item.Item with { Anchor = i == anchor, Trace = ordinal });
        }
        return new Capture(result, result.Count == 0 ? "empty" : truncated ? "partial" : "captured");
    }
}
