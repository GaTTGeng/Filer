using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Filer.Host.Bridge;
using Filer.Host.Storage;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Diagnostics;

/// <summary>Only fixed operation labels, bounded metrics and locally generated correlation IDs.
/// Never pass request IDs, exception messages, paths, endpoints or payloads to this logger.</summary>
internal static class OperationLog
{
    internal const string Template =
        "Diagnostic {Event} operation={Operation} provider={Provider} stage={Stage} outcome={Outcome} error={ErrorType} http={HttpStatus} elapsed={ElapsedMs} route={Route} trace={CorrelationId} target={Target}";

    private static readonly AsyncLocal<string?> Trace = new();
    internal static string? CurrentId => Trace.Value;

    // The async execution context flows through storage providers and queued transfer tasks.
    // No trace is sent to external servers or trusted from an incoming RPC.
    internal static IDisposable Begin()
    {
        var previous = Trace.Value;
        Trace.Value = Guid.NewGuid().ToString("N");
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Trace.Value = previous;
    }

    internal static void Write(ILogger logger, string eventName, string operation, string stage, string outcome,
        string? provider = null, string? errorType = null, int? httpStatus = null, long? elapsedMs = null,
        string? route = null, string? correlationId = null, string? target = null)
    {
        try
        {
            var level = eventName == "rpc_unhandled" ? LogLevel.Error :
                outcome == "failure" || eventName == "rpc_slow" ? LogLevel.Warning : LogLevel.Information;
            if (!logger.IsEnabled(level)) return;
            logger.Log(level, Template, eventName, operation, provider, stage, outcome, errorType,
                httpStatus is >= 100 and <= 599 ? httpStatus : null,
                elapsedMs is { } ms ? (int?)Math.Clamp(ms, 0, 600_000) : null,
                route, correlationId ?? CurrentId, target);
        }
        catch (Exception)
        {
            // A broken logging provider must not change an RPC result or stop the stderr reader.
        }
    }

    internal static string Failure(Exception ex) => ex switch
    {
        StorageException storage => Enum.GetName(storage.ErrorCode) ?? "unknown",
        BridgeException { Code: RpcErrorCodes.InvalidParams } => "invalid_params",
        BridgeException { Code: RpcErrorCodes.Cancelled } => "canceled",
        BridgeException => "BridgeException",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "dns",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "connect",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or AuthenticationException => "tls",
        HttpRequestException { StatusCode: not null } => "http",
        HttpRequestException => "transport",
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain } => "dns",
        SocketException { SocketErrorCode: SocketError.TimedOut } or TimeoutException => "timeout",
        SocketException => "connect",
        OperationCanceledException => "canceled",
        JsonException => "JsonException",
        UnauthorizedAccessException => "UnauthorizedAccessException",
        IOException => "IOException",
        InvalidOperationException => "InvalidOperationException",
        _ => "unknown",
    };

    internal static string NetworkStage(string failure) => failure switch
    {
        "dns" or "connect" or "tls" => failure,
        "http" => "response",
        "decode" or "JsonException" => "decode",
        _ => "request",
    };
}
