using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Filer.Host.Bridge;
using NfsSharp.Protocol;

namespace Filer.Host.Storage;

[JsonConverter(typeof(StorageErrorCodeJsonConverter))]
public enum StorageErrorCode
{
    Unknown,
    InvalidPath,
    VolumeNotFound,
    VolumeAlreadyRegistered,
    VolumeNotMounted,
    PathNotFound,
    PermissionDenied,
    ReadOnlyVolume,
    AlreadyExists,
    NotADirectory,
    IsADirectory,
    DirectoryNotEmpty,
    InvalidOperation,
    UnsupportedOperation,
    InsufficientSpace,
    NetworkTimeout,
    NetworkUnreachable,
    Cancelled,
    IoError,
}

internal sealed class StorageErrorCodeJsonConverter : JsonStringEnumConverter<StorageErrorCode>
{
    public StorageErrorCodeJsonConverter()
        : base(JsonNamingPolicy.SnakeCaseUpper, allowIntegerValues: false)
    {
    }
}

public sealed record StorageErrorPayload
{
    public StorageErrorCode ErrorCode { get; init; }
    public int RpcCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? VolumeId { get; init; }
    public string? Path { get; init; }
    public bool Retryable { get; init; }
    public string? Details { get; init; }
}

public sealed class StorageException : Exception
{
    public StorageErrorCode ErrorCode { get; }
    public int RpcCode { get; }
    public string? VolumeId { get; }
    public string? Path { get; }
    public bool Retryable { get; }
    public string? Details { get; }

    public StorageException(
        StorageErrorCode errorCode,
        string message,
        string? volumeId = null,
        string? path = null,
        bool? retryable = null,
        string? details = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        RpcCode = StorageErrorMapper.GetRpcCode(errorCode);
        VolumeId = volumeId;
        Path = path;
        Retryable = retryable ?? StorageErrorMapper.IsRetryable(errorCode);
        Details = details;
    }

    public StorageErrorPayload ToErrorPayload() => new()
    {
        ErrorCode = ErrorCode,
        RpcCode = RpcCode,
        Message = Message,
        VolumeId = VolumeId,
        Path = Path,
        Retryable = Retryable,
        Details = Details,
    };

    public BridgeException ToBridgeException() =>
        new(RpcCode, Message, ToErrorPayload(), this);
}

public static class StorageErrorMapper
{
    private const int HResultErrorFileExists = unchecked((int)0x80070050);
    private const int HResultErrorAlreadyExists = unchecked((int)0x800700B7);
    private const int HResultErrorDiskFull = unchecked((int)0x80070070);
    private const int HResultErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int HResultErrorDirNotEmpty = unchecked((int)0x80070091);
    private const int HResultErrorWriteProtect = unchecked((int)0x80070013);

    public static int GetRpcCode(StorageErrorCode code) => code switch
    {
        StorageErrorCode.InvalidPath => RpcErrorCodes.InvalidParams,
        StorageErrorCode.VolumeNotFound => RpcErrorCodes.VolumeNotFound,
        StorageErrorCode.VolumeAlreadyRegistered => RpcErrorCodes.VolumeAlreadyRegistered,
        StorageErrorCode.VolumeNotMounted => RpcErrorCodes.VolumeNotMounted,
        StorageErrorCode.PathNotFound => RpcErrorCodes.PathNotFound,
        StorageErrorCode.PermissionDenied => RpcErrorCodes.PermissionDenied,
        StorageErrorCode.ReadOnlyVolume => RpcErrorCodes.ReadOnlyVolume,
        StorageErrorCode.AlreadyExists => RpcErrorCodes.AlreadyExists,
        StorageErrorCode.NotADirectory => RpcErrorCodes.NotADirectory,
        StorageErrorCode.IsADirectory => RpcErrorCodes.IsADirectory,
        StorageErrorCode.DirectoryNotEmpty => RpcErrorCodes.DirectoryNotEmpty,
        StorageErrorCode.InvalidOperation => RpcErrorCodes.InvalidOperation,
        StorageErrorCode.UnsupportedOperation => RpcErrorCodes.UnsupportedOperation,
        StorageErrorCode.InsufficientSpace => RpcErrorCodes.InsufficientSpace,
        StorageErrorCode.NetworkTimeout => RpcErrorCodes.NetworkTimeout,
        StorageErrorCode.NetworkUnreachable => RpcErrorCodes.NetworkUnreachable,
        StorageErrorCode.Cancelled => RpcErrorCodes.Cancelled,
        StorageErrorCode.IoError => RpcErrorCodes.IoError,
        _ => RpcErrorCodes.InternalError,
    };

    public static bool IsRetryable(StorageErrorCode code) => code switch
    {
        StorageErrorCode.NetworkTimeout => true,
        StorageErrorCode.NetworkUnreachable => true,
        _ => false,
    };

    public static StorageException FromException(
        Exception exception,
        string? volumeId = null,
        string? path = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is StorageException storageEx)
        {
            return storageEx;
        }

        if (exception is OperationCanceledException)
        {
            return new StorageException(
                StorageErrorCode.Cancelled,
                "The storage operation was cancelled.",
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is TimeoutException)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                string.IsNullOrWhiteSpace(exception.Message)
                    ? "The storage operation timed out."
                    : exception.Message,
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is SocketException socketEx)
        {
            var code = socketEx.SocketErrorCode == SocketError.TimedOut
                ? StorageErrorCode.NetworkTimeout
                : StorageErrorCode.NetworkUnreachable;

            return new StorageException(
                code,
                socketEx.Message,
                volumeId,
                path,
                details: socketEx.SocketErrorCode.ToString(),
                innerException: socketEx);
        }

        if (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StorageException(
                StorageErrorCode.PathNotFound,
                exception.Message,
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is UnauthorizedAccessException)
        {
            return new StorageException(
                StorageErrorCode.PermissionDenied,
                exception.Message,
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is NotSupportedException)
        {
            return new StorageException(
                StorageErrorCode.UnsupportedOperation,
                exception.Message,
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is ArgumentException)
        {
            return new StorageException(
                StorageErrorCode.InvalidPath,
                exception.Message,
                volumeId,
                path,
                innerException: exception);
        }

        if (exception is NfsException nfsEx)
        {
            return FromNfsException(nfsEx, volumeId, path);
        }

        if (exception is IOException ioEx)
        {
            var mappedCode = ClassifyIoException(ioEx);
            return new StorageException(
                mappedCode,
                ioEx.Message,
                volumeId,
                path,
                details: $"HResult=0x{ioEx.HResult:X8}",
                innerException: ioEx);
        }

        return new StorageException(
            StorageErrorCode.Unknown,
            exception.Message,
            volumeId,
            path,
            details: exception.GetType().Name,
            innerException: exception);
    }

    private static StorageException FromNfsException(
        NfsException nfsEx,
        string? volumeId,
        string? path)
    {
        if (nfsEx.InnerException is OperationCanceledException)
        {
            return new StorageException(
                StorageErrorCode.Cancelled,
                "The NFS operation was cancelled.",
                volumeId,
                path,
                innerException: nfsEx);
        }

        if (nfsEx.InnerException is TimeoutException)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                nfsEx.Message,
                volumeId,
                path,
                details: "NfsTimeout",
                innerException: nfsEx);
        }

        if (nfsEx.InnerException is SocketException innerSocket)
        {
            var code = innerSocket.SocketErrorCode == SocketError.TimedOut
                ? StorageErrorCode.NetworkTimeout
                : StorageErrorCode.NetworkUnreachable;
            return new StorageException(
                code,
                nfsEx.Message,
                volumeId,
                path,
                details: innerSocket.SocketErrorCode.ToString(),
                innerException: nfsEx);
        }

        if (nfsEx.Status.HasValue)
        {
            var status = nfsEx.Status.Value;
            var code = status switch
            {
                NfsV3Status.Perm or 13u => StorageErrorCode.PermissionDenied,     // NFS3ERR_PERM / NFS3ERR_ACCES
                NfsV3Status.NoEnt => StorageErrorCode.PathNotFound,              // NFS3ERR_NOENT
                NfsV3Status.Io => StorageErrorCode.IoError,                      // NFS3ERR_IO
                NfsV3Status.Exist => StorageErrorCode.AlreadyExists,             // NFS3ERR_EXIST
                NfsV3Status.NotDir => StorageErrorCode.NotADirectory,            // NFS3ERR_NOTDIR
                NfsV3Status.IsDir => StorageErrorCode.IsADirectory,              // NFS3ERR_ISDIR
                NfsV3Status.Inval or 63u => StorageErrorCode.InvalidPath,        // NFS3ERR_INVAL / NFS3ERR_NAMETOOLONG
                25u => StorageErrorCode.InvalidOperation,                        // NFS3ERR_NOT_SYNC (guarded SETATTR ctime mismatch)
                NfsV3Status.NoSpc or 69u => StorageErrorCode.InsufficientSpace,  // NFS3ERR_NOSPC / NFS3ERR_DQUOT
                NfsV3Status.RoFs => StorageErrorCode.ReadOnlyVolume,             // NFS3ERR_ROFS
                NfsV3Status.NotEmpty => StorageErrorCode.DirectoryNotEmpty,      // NFS3ERR_NOTEMPTY
                NfsV3Status.NotSupp => StorageErrorCode.UnsupportedOperation,    // NFS3ERR_NOTSUPP
                _ => StorageErrorCode.IoError,
            };

            return new StorageException(
                code,
                nfsEx.Message,
                volumeId,
                path,
                details: $"NfsStatus={status}",
                innerException: nfsEx);
        }

        var message = nfsEx.Message;
        var fallbackCode =
            message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                ? StorageErrorCode.NetworkTimeout
                : message.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
                  message.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
                  message.Contains("portmap", StringComparison.OrdinalIgnoreCase) ||
                  message.Contains("connect", StringComparison.OrdinalIgnoreCase)
                    ? StorageErrorCode.NetworkUnreachable
                    : message.Contains("not mounted", StringComparison.OrdinalIgnoreCase)
                        ? StorageErrorCode.VolumeNotMounted
                        : StorageErrorCode.IoError;

        return new StorageException(
            fallbackCode,
            nfsEx.Message,
            volumeId,
            path,
            details: nameof(NfsException),
            innerException: nfsEx);
    }

    private static StorageErrorCode ClassifyIoException(IOException ioEx)
    {
        if (ioEx.InnerException is SocketException innerSocket)
        {
            return innerSocket.SocketErrorCode == SocketError.TimedOut
                ? StorageErrorCode.NetworkTimeout
                : StorageErrorCode.NetworkUnreachable;
        }

        if (ioEx.HResult is HResultErrorFileExists or HResultErrorAlreadyExists)
        {
            return StorageErrorCode.AlreadyExists;
        }

        if (ioEx.HResult is HResultErrorDiskFull or HResultErrorHandleDiskFull)
        {
            return StorageErrorCode.InsufficientSpace;
        }

        if (ioEx.HResult == HResultErrorDirNotEmpty)
        {
            return StorageErrorCode.DirectoryNotEmpty;
        }

        if (ioEx.HResult == HResultErrorWriteProtect)
        {
            return StorageErrorCode.ReadOnlyVolume;
        }

        var message = ioEx.Message;
        if (message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return StorageErrorCode.AlreadyExists;
        }

        if (message.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("no space left", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("disk full", StringComparison.OrdinalIgnoreCase))
        {
            return StorageErrorCode.InsufficientSpace;
        }

        if (message.Contains("directory is not empty", StringComparison.OrdinalIgnoreCase))
        {
            return StorageErrorCode.DirectoryNotEmpty;
        }

        if (message.Contains("read-only", StringComparison.OrdinalIgnoreCase))
        {
            return StorageErrorCode.ReadOnlyVolume;
        }

        return StorageErrorCode.IoError;
    }
}
