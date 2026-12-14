using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Filer.Host.Diagnostics;

internal static class FeedbackDiagnostics
{
    internal sealed record Entry(string Day, string Area, string Level, int Count);

    private static readonly Regex Header = new(
        @"^(?<day>\d{4}-\d{2}-\d{2}) \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[(?<level>WRN|ERR|CRT)\] Filer\.(?:Host\.)?(?<area>Desktop|Frontend|Bridge|Storage|Transfer|Updates|Server|Config)(?:\.| )",
        RegexOptions.CultureInvariant);

    internal static async Task<List<Entry>> CollectAsync(FilerLogHost logHost, DateTime today, CancellationToken ct)
    {
        var counts = new Dictionary<(string Day, string Area, string Level), int>();
        var directory = new DirectoryInfo(logHost.LogDirectory);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        logHost.Flush();

        // Read only bounded slices of owned rolling files. Only allowlisted fields can leave the device:
        // never raw messages, exception text, structured properties, file paths, or exact times.
        var buffer = new byte[1024 * 1024];
        for (var i = 0; i < 3; i++)
        {
            var date = today.AddDays(-i);
            var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var stem = "filer-" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var remaining = buffer.Length;
            var files = directory.EnumerateFiles(stem + "*.log", SearchOption.TopDirectoryOnly)
                .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                               Regex.IsMatch(file.Name, "^" + stem + @"(?:\.[0-9]+)?\.log\z"))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(RollingFileLoggerOptions.DefaultMaxRetainedFiles);
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (remaining == 0) break;
                await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                var bytes = (int)Math.Min(remaining, stream.Length);
                stream.Seek(-bytes, SeekOrigin.End);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, bytes), ct).ConfigureAwait(false);
                remaining -= bytes;
                using var lines = new StringReader(Encoding.UTF8.GetString(buffer, 0, bytes));
                while (lines.ReadLine() is { } line)
                {
                    var header = Header.Match(line);
                    if (!header.Success || header.Groups["day"].Value != day) continue;
                    var key = (day, header.Groups["area"].Value, header.Groups["level"].Value);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }
        return counts.Select(pair => new Entry(pair.Key.Day, pair.Key.Area, pair.Key.Level, pair.Value)).ToList();
    }
}
