using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Filer.Host.Diagnostics;

internal static class FeedbackDiagnostics
{
    internal sealed record Entry(string Day, string Area, string Level, int Count);
    internal sealed record Capture(List<Entry> Entries, string State);

    private static readonly Regex Header = new(
        @"^(?<day>\d{4}-\d{2}-\d{2}) \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[(?<level>WRN|ERR|CRT)\] Filer\.(?:Host\.)?(?<area>[A-Za-z]{1,32})(?:\.| )",
        RegexOptions.CultureInvariant);

    internal static async Task<Capture> CollectAsync(FilerLogHost logHost, DateTime today, CancellationToken ct)
    {
        var counts = new Dictionary<(string Day, string Area, string Level), int>();
        var partial = false;
        try
        {
            var directory = new DirectoryInfo(logHost.LogDirectory);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return new([], "unavailable");
            logHost.Flush();

            // Read bounded slices of owned rolling files. Never forward the lines themselves.
            var buffer = new byte[1024 * 1024];
            for (var i = 0; i < 3; i++)
            {
                ct.ThrowIfCancellationRequested();
                var date = today.AddDays(-i);
                var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var stem = "filer-" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var remaining = buffer.Length;
                var files = directory.EnumerateFiles(stem + "*.log", SearchOption.TopDirectoryOnly)
                    .Where(file => Regex.IsMatch(file.Name, "^" + stem + @"(?:\.[0-9]+)?\.log\z"))
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .Take(RollingFileLoggerOptions.DefaultMaxRetainedFiles + 1).ToArray();
                if (files.Length > RollingFileLoggerOptions.DefaultMaxRetainedFiles) partial = true;
                foreach (var file in files.Take(RollingFileLoggerOptions.DefaultMaxRetainedFiles))
                {
                    ct.ThrowIfCancellationRequested();
                    if (remaining == 0) { partial = true; break; }
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) { partial = true; continue; }
                        await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                        var length = stream.Length;
                        if (length > remaining) partial = true;
                        var bytes = (int)Math.Min(remaining, length);
                        remaining -= bytes;
                        stream.Seek(length - bytes, SeekOrigin.Begin);
                        await stream.ReadExactlyAsync(buffer.AsMemory(0, bytes), ct).ConfigureAwait(false);
                        using var lines = new StringReader(Encoding.UTF8.GetString(buffer, 0, bytes));
                        while (lines.ReadLine() is { } line)
                        {
                            var header = Header.Match(line);
                            if (!header.Success || header.Groups["day"].Value != day ||
                                FeedbackFields.Safe("area", header.Groups["area"].Value) is not { } area) continue;
                            var key = (day, area, header.Groups["level"].Value);
                            counts[key] = counts.GetValueOrDefault(key) + 1;
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // A concurrent roll, file lock or access denial must not discard the report.
                        partial = true;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (counts.Count == 0) return new([], "unavailable");
            partial = true;
        }

        var entries = counts.Select(pair => new Entry(pair.Key.Day, pair.Key.Area, pair.Key.Level, pair.Value)).ToList();
        return new(entries, partial ? "partial" : entries.Count == 0 ? "empty" : "captured");
    }
}
