using System.Globalization;
using Filer.Host.Storage;
using Filer.Host.Bridge;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Diagnostics;

// Only fixed event labels and allowlisted values enter the buffer. No rendered log
// messages, scopes, stack traces or arbitrary structured values are stored here.
internal sealed class FeedbackExceptionContext
{
    private const int Capacity = 128;
    private const int Radius = 10;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    internal sealed record Entry(string Time, string Area, string Level, string? Event, string? Error, bool Anchor);
    private sealed record Buffered(DateTimeOffset Time, string Area, LogLevel Level, string? Event, string? Error);
    private readonly Queue<Buffered> _recent = new();
    private readonly object _gate = new();

    internal void Observe<T>(DateTimeOffset time, string category, LogLevel level, T state, Exception? exception)
    {
        const string host = "Filer.Host.";
        const string filer = "Filer.";
        var suffix = category.StartsWith(host, StringComparison.Ordinal) ? category[host.Length..] :
            category.StartsWith(filer, StringComparison.Ordinal) ? category[filer.Length..] : string.Empty;
        var area = suffix.Split('.', 2)[0];
        if (area is not ("Desktop" or "Frontend" or "Bridge" or "Storage" or "Transfer" or "Updates" or "Server" or "Config") ||
            level is not (LogLevel.Information or LogLevel.Warning or LogLevel.Error or LogLevel.Critical)) return;

        var format = state is IReadOnlyList<KeyValuePair<string, object?>> { Count: > 0 } props &&
            props[^1].Key == "{OriginalFormat}" ? props[^1].Value as string : null;
        var kind = (area, format) switch
        {
            ("Storage", "Google Drive authorization completed.") => "google_authorized",
            ("Storage", "Google Drive storage registration completed.") => "google_registered",
            ("Storage", "Google Drive authorization failed ({ErrorType}).") => "google_auth_failed",
            ("Storage", "Google Drive storage registration failed ({ErrorType}).") => "google_registration_failed",
            ("Storage", "Google Drive mount verification failed ({ErrorType}).") => "google_mount_failed",
            ("Bridge", "RPC method {Method} failed with BridgeException code={RpcCode} in {ElapsedMs}ms: {Message}") => "rpc_failed",
            ("Bridge", "RPC method {Method} failed with StorageException [{ErrorCode}] volumeId={VolumeId} path={Path} in {ElapsedMs}ms: {Message}") => "storage_failed",
            ("Bridge", "Unhandled exception in RPC method {Method} after {ElapsedMs}ms: {Message}") => "rpc_unhandled",
            _ => null,
        };
        var error = exception switch
        {
            StorageException storage => Enum.IsDefined(storage.ErrorCode) ? storage.ErrorCode.ToString() : null,
            BridgeException => "BridgeException",
            HttpRequestException => "HttpRequestException",
            TimeoutException => "TimeoutException",
            OperationCanceledException => "OperationCanceledException",
            System.Text.Json.JsonException => "JsonException",
            UnauthorizedAccessException => "UnauthorizedAccessException",
            IOException => "IOException",
            InvalidOperationException => "InvalidOperationException",
            _ => null,
        };

        if (error is null && kind is ("google_auth_failed" or "google_registration_failed" or "google_mount_failed") &&
            state is IReadOnlyList<KeyValuePair<string, object?>> entries)
        {
            // Cloud mount logs use the exception type only, never its message.
            foreach (var pair in entries)
            {
                if (pair.Key != "ErrorType" || pair.Value is not string value) continue;
                if (value is "HttpRequestException" or "TimeoutException" or "TaskCanceledException" or "OperationCanceledException"
                    or "JsonException" or "UnauthorizedAccessException" or "IOException" or "InvalidOperationException" or "StorageException" ||
                    (Enum.TryParse<StorageErrorCode>(value, out var code) && Enum.GetName(code) == value))
                    error = value;
            }
        }

        lock (_gate)
        {
            if (_recent.Count >= Capacity) _recent.Dequeue();
            _recent.Enqueue(new Buffered(time, area, level, kind, error));
        }
    }

    internal IReadOnlyList<Entry> Snapshot(DateTimeOffset now)
    {
        Buffered[] items;
        lock (_gate)
            items = _recent.Where(x => x.Time >= now - Lifetime && x.Time <= now).ToArray();
        var anchor = Array.FindLastIndex(items, x => x.Level >= LogLevel.Warning);
        // Prefer the causal Google Drive event over the adjacent generic RPC failure.
        var known = anchor < 0 ? -1 : Array.FindLastIndex(items, anchor, Math.Min(anchor + 1, Radius + 1),
            x => x.Event is "google_auth_failed" or "google_registration_failed" or "google_mount_failed");
        if (known >= 0 && items[anchor].Time - items[known].Time <= TimeSpan.FromSeconds(10)) anchor = known;
        if (anchor < 0) return [];
        var start = Math.Max(0, anchor - Radius);
        var end = Math.Min(items.Length, anchor + Radius + 1);
        var result = new List<Entry>(end - start);
        for (var i = start; i < end; i++)
        {
            var item = items[i];
            var level = item.Level switch
            {
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "INF",
            };
            result.Add(new Entry(item.Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                item.Area, level, item.Event, item.Error, i == anchor));
        }
        return result;
    }
}
