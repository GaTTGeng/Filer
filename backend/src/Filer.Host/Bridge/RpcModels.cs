using System.Text.Json;
using System.Text.Json.Serialization;

namespace Filer.Host.Bridge;

public static class BridgeJsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

public static class RpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int Unauthorized = -32001;

    // Storage subsystem server errors (-32010 .. -32026)
    public const int VolumeNotFound = -32010;
    public const int VolumeAlreadyRegistered = -32011;
    public const int VolumeNotMounted = -32012;
    public const int PathNotFound = -32013;
    public const int PermissionDenied = -32014;
    public const int ReadOnlyVolume = -32015;
    public const int AlreadyExists = -32016;
    public const int NotADirectory = -32017;
    public const int IsADirectory = -32018;
    public const int DirectoryNotEmpty = -32019;
    public const int InvalidOperation = -32020;
    public const int UnsupportedOperation = -32021;
    public const int InsufficientSpace = -32022;
    public const int NetworkTimeout = -32023;
    public const int NetworkUnreachable = -32024;
    public const int Cancelled = -32025;
    public const int IoError = -32026;
}

public sealed record RpcRequest
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("params")]
    public JsonElement? Params { get; init; }
}

public sealed record RpcResponse
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; init; }

    [JsonPropertyName("result")]
    public object? Result { get; init; }

    [JsonPropertyName("error")]
    public RpcError? Error { get; init; }

    public static RpcResponse Ok(JsonElement? id, object? result) => new()
    {
        Id = id,
        Result = result,
    };

    public static RpcResponse Fail(JsonElement? id, int code, string message, object? data = null) => new()
    {
        Id = id,
        Error = new RpcError
        {
            Code = code,
            Message = message,
            Data = data,
        },
    };
}

public sealed record RpcError
{
    [JsonPropertyName("code")]
    public int Code { get; init; }

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("data")]
    public object? Data { get; init; }
}

public sealed record RpcEvent
{
    [JsonPropertyName("jsonrpc")]
    public string JsonRpc { get; init; } = "2.0";

    [JsonPropertyName("event")]
    public string Event { get; init; } = string.Empty;

    [JsonPropertyName("payload")]
    public object? Payload { get; init; }

    [JsonPropertyName("timestampUtc")]
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class BridgeException : Exception
{
    public int Code { get; }
    public object? ErrorData { get; }

    public BridgeException(int code, string message, object? errorData = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        ErrorData = errorData;
    }
}

public sealed record PingResult(
    bool Pong,
    DateTimeOffset ServerTimeUtc,
    string Runtime,
    string HostPlatform,
    string NfsClientVersion,
    string BridgeVersion,
    string[] Capabilities);
