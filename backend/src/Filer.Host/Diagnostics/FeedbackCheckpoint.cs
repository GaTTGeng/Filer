using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Filer.Host.Diagnostics;

// A fatal error may stop the user submitting feedback in that process. Keep only
// one coded failure, not the surrounding activity, and revalidate it on restart.
internal sealed class FeedbackCheckpoint(string directory)
{
    internal const string FileName = "feedback-last-failure.json";
    private const int MaxBytes = 2048;
    private sealed record Failure(string Time, string Area, string Level, string Event,
        string? Operation, string? Stage, string? Error, string? Target);
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal FeedbackExceptionContext.Entry? Read(DateTimeOffset now, TimeSpan lifetime)
    {
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return null;
            var file = new FileInfo(Path.Combine(directory, FileName));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                file.Length is <= 0 or > MaxBytes) return null;
            using var input = file.OpenRead();
            var size = input.Length;
            if (size is <= 0 or > MaxBytes) return null;
            var bytes = new byte[(int)size];
            input.ReadExactly(bytes);
            var record = JsonSerializer.Deserialize<Failure>(bytes, Options);
            if (record is null || !DateTimeOffset.TryParseExact(record.Time, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ||
                time < now - lifetime || time > now ||
                record.Area is not ("Desktop" or "Frontend") || record.Level is not ("WRN" or "ERR" or "CRT") ||
                record.Event is not ("desktop_startup" or "desktop_renderer" or "frontend_failure" or "desktop_crash"))
                return null;
            return new(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                record.Area, record.Level, record.Event, FeedbackFields.Safe("error", record.Error),
                false, FeedbackFields.Safe("operation", record.Operation), Stage: FeedbackFields.Safe("stage", record.Stage),
                Outcome: "failure", Target: FeedbackFields.Safe("target", record.Target), PreviousRun: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal void Save(FeedbackExceptionContext.Entry entry)
    {
        if (entry.Area is not ("Desktop" or "Frontend") || entry.Level == "INF" ||
            entry.Event is not ("desktop_startup" or "desktop_renderer" or "frontend_failure" or "desktop_crash")) return;
        string? owned = null;
        try
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
            var path = Path.Combine(directory, FileName);
            if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Failure(entry.Time, entry.Area, entry.Level,
                entry.Event, entry.Operation, entry.Stage, entry.Error, entry.Target));
            if (bytes.Length > MaxBytes) return;
            var temporary = Path.Combine(directory, Path.GetRandomFileName());
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = temporary;
                stream.Write(bytes);
            }
            File.Move(temporary, path, overwrite: true);
            owned = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Local diagnostic storage is best effort and cannot block recovery.
        }
        finally
        {
            if (owned is not null)
            {
                try { File.Delete(owned); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
