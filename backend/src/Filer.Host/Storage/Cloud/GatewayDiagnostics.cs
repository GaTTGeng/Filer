using System.Globalization;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Storage.Cloud;

/// <summary>Strict reader for the bundled gateway's dedicated stderr records.
/// Ignore all provider text and unknown fields, including malformed records with the marker.</summary>
internal sealed class GatewayDiagnostics(ILogger logger)
{
    // Counter values only group events from one child. Never reuse a previous child's trace.
    private readonly string _prefix = Guid.NewGuid().ToString("N")[..24];

    internal void Observe(string line)
    {
        if (line.Length > 128 || !line.StartsWith("FILER_GATEWAY_V1 ", StringComparison.Ordinal)) return;
        var parts = line.Split(' ');
        if (parts.Length != 9 ||
            parts[1] is not ("proxy" or "dns" or "connect" or "tls" or "request" or "response" or "driver") ||
            parts[2] is not ("list" or "read" or "write" or "delete" or "refresh" or "other") ||
            parts[3] is not ("api" or "oauth" or "content" or "drive" or "cloud" or "broker" or "baidu" or "aliyun" or "onedrive") ||
            parts[4] is not ("direct" or "proxy" or "unknown") ||
            parts[5] is not ("none" or "resolve" or "timeout" or "canceled" or "dns" or "connect" or "tls" or "certificate"
                or "transport" or "http" or "provider" or "decode" or "auth" or "permission" or "quota" or "ratelimit" or "notfound") ||
            !Number(parts[6], out var status) || status is not (0 or >= 100 and <= 599) ||
            !Number(parts[7], out var elapsed) || elapsed > 600_000 ||
            !Number(parts[8], out var sequence) || sequence < 1)
            return;

        var provider = parts[3] is "api" or "oauth" or "content" or "drive" or "broker" ? "google" : "cloud";
        var outcome = parts[5] switch { "none" => "success", "canceled" => "canceled", _ => "failure" };
        OperationLog.Write(logger, "gateway_request", parts[2], parts[1], outcome, provider,
            parts[5] == "none" ? null : parts[5], status, elapsed, parts[4],
            _prefix + sequence.ToString("x8", CultureInfo.InvariantCulture), parts[3]);
    }

    private static bool Number(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
        text == value.ToString(CultureInfo.InvariantCulture);
}
