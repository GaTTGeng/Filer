using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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

/// <summary>
/// Optional contextual metadata (especially for NFS discovery, mount, reconnect, and file operations)
/// enabling <see cref="StorageErrorMapper"/> to produce actionable, localized user guidance.
/// </summary>
public sealed record StorageErrorContext
{
    public bool IsNfs { get; init; }
    public string? Host { get; init; }
    public int? PortmapPort { get; init; }
    public int? DirectNfsPort { get; init; }
    public string? ExportPath { get; init; }
    public int? Uid { get; init; }
    public int? Gid { get; init; }
    public bool? PrivilegedSourcePort { get; init; }
    public string? Operation { get; init; }

    public static StorageErrorContext FromNfsConfig(NfsMountConfigDto config, string? operation = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new StorageErrorContext
        {
            IsNfs = true,
            Host = config.Host,
            PortmapPort = config.PortmapPort,
            DirectNfsPort = config.Protocol == Nfs.NfsConfigValidator.Protocol41 ? config.Port : null,
            ExportPath = config.ExportPath,
            Uid = config.Uid,
            Gid = config.Gid,
            PrivilegedSourcePort = config.PrivilegedSourcePort,
            Operation = operation,
        };
    }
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

public static partial class StorageErrorMapper
{
    private const int HResultErrorFileExists = unchecked((int)0x80070050);
    private const int HResultErrorAlreadyExists = unchecked((int)0x800700B7);
    private const int HResultErrorDiskFull = unchecked((int)0x80070070);
    private const int HResultErrorHandleDiskFull = unchecked((int)0x80070027);
    private const int HResultErrorDirNotEmpty = unchecked((int)0x80070091);
    private const int HResultErrorWriteProtect = unchecked((int)0x80070013);
    private const int HResultErrorSharingViolation = unchecked((int)0x80070020);
    private const int HResultErrorLockViolation = unchecked((int)0x80070021);
    private const int HResultErrorFilenameExcedRange = unchecked((int)0x800700CE);

    // Standard NFSv3 / MountV3 status numbers (RFC 1813).
    private const uint NfsStatusAcces = 13u;
    private const uint NfsStatusNotSync = 25u;
    private const uint NfsStatusNameTooLong = 63u;
    private const uint NfsStatusDQuot = 69u;
    private const uint NfsStatusStale = 70u;
    private const uint NfsStatusJukebox = 10008u;

    [GeneratedRegex(@"mountstat3\s*=\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex MountStatRegex();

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

    /// <summary>
    /// Returns true if the given <see cref="StorageException"/> indicates that an NFS session
    /// has lost connectivity or has a stale server mount handle and should transition to disconnected.
    /// </summary>
    public static bool IsNfsConnectivityFailure(StorageException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex.ErrorCode is StorageErrorCode.NetworkUnreachable
            or StorageErrorCode.NetworkTimeout
            or StorageErrorCode.VolumeNotMounted;
    }

    public static StorageException FromException(
        Exception exception,
        string? volumeId = null,
        string? path = null,
        StorageErrorContext? context = null)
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
                "操作已取消。",
                volumeId,
                path,
                innerException: exception);
        }

        if (context?.DirectNfsPort is { } port)
        {
            var host = FormatHost(context, path);
            if (exception is TimeoutException or SocketException or EndOfStreamException or Nfs.Nfs41DisconnectedException)
                return new StorageException(
                    exception is TimeoutException ? StorageErrorCode.NetworkTimeout : StorageErrorCode.NetworkUnreachable,
                    $"NFSv4.1 连接失败或已中断，请确认 {host} 的 TCP {port} 可达，然后重新连接。",
                    volumeId, path, details: exception.Message, innerException: exception);

            if (exception is NfsException { Status: { } status })
            {
                var code = status switch
                {
                    NfsV4Status.Perm or NfsV4Status.Access or NfsV4Status.WrongSec => StorageErrorCode.PermissionDenied,
                    NfsV4Status.MinorVersMismatch or NfsV4Status.NotSupp or NfsV4Status.AttrNotSupp => StorageErrorCode.UnsupportedOperation,
                    NfsV4Status.NoEnt => StorageErrorCode.PathNotFound,
                    NfsV4Status.RoFs => StorageErrorCode.ReadOnlyVolume,
                    NfsV4Status.NotSame => StorageErrorCode.InvalidOperation,
                    NfsV4Status.Stale or NfsV4Status.FhExpired or NfsV4Status.Expired => StorageErrorCode.NetworkUnreachable,
                    NfsV4Status.Exist => StorageErrorCode.AlreadyExists,
                    NfsV4Status.NotDir => StorageErrorCode.NotADirectory,
                    NfsV4Status.IsDir => StorageErrorCode.IsADirectory,
                    NfsV4Status.NotEmpty => StorageErrorCode.DirectoryNotEmpty,
                    NfsV4Status.NoSpc or NfsV4Status.Dquot => StorageErrorCode.InsufficientSpace,
                    NfsV4Status.BadName or NfsV4Status.NamTooLong or NfsV4Status.Inval => StorageErrorCode.InvalidPath,
                    _ => StorageErrorCode.IoError,
                };
                var message = code switch
                {
                    StorageErrorCode.PermissionDenied => "NFSv4.1 拒绝访问，请确认目录权限、AUTH_SYS 身份和非特权源端口是否获准。",
                    StorageErrorCode.UnsupportedOperation => "服务端不支持此 NFSv4.1 操作，请核对协议版本或导出设置。",
                    StorageErrorCode.PathNotFound => "未找到 NFSv4.1 路径，请核对伪根下的目录名。",
                    StorageErrorCode.ReadOnlyVolume => "NFSv4.1 目录只读，无法修改。",
                    StorageErrorCode.InvalidOperation => "文件属性已变化，请刷新后重试。",
                    StorageErrorCode.NetworkUnreachable => "NFSv4.1 句柄已失效，请重新连接。",
                    StorageErrorCode.AlreadyExists => "NFSv4.1 目标已存在。",
                    _ => $"NFSv4.1 操作失败：{NfsV4Status.Describe(status)}。",
                };
                return new StorageException(code, message, volumeId, path,
                    details: exception.Message, innerException: exception);
            }
        }

        if (exception is NfsException nfsEx)
        {
            return FromNfsException(nfsEx, volumeId, path, context);
        }

        if (exception is TimeoutException)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                BuildTimeoutMessage(context, path),
                volumeId,
                path,
                details: BuildDetails("TimeoutException", exception.Message),
                innerException: exception);
        }

        if (exception is SocketException socketEx)
        {
            return FromSocketException(socketEx, volumeId, path, context, rawMessage: socketEx.Message, rootException: socketEx);
        }

        if (exception is PathTooLongException)
        {
            return new StorageException(
                StorageErrorCode.InvalidPath,
                $"路径过长，超出文件系统限制：{FormatPathTarget(path)}。",
                volumeId,
                path,
                details: BuildDetails(nameof(PathTooLongException), exception.Message),
                innerException: exception);
        }

        if (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StorageException(
                StorageErrorCode.PathNotFound,
                $"找不到指定的文件或目录：{FormatPathTarget(path)}，可能已被移动或删除。",
                volumeId,
                path,
                details: BuildDetails(exception.GetType().Name, exception.Message),
                innerException: exception);
        }

        if (exception is UnauthorizedAccessException)
        {
            var message = context?.IsNfs == true
                ? BuildNfsPermissionMessage(context, path, isMountStage: IsMountOrDiscoverStage(context))
                : $"没有足够权限访问「{FormatPathTarget(path)}」。请检查文件或目录权限，或尝试以管理员身份运行 Filer。";

            return new StorageException(
                StorageErrorCode.PermissionDenied,
                message,
                volumeId,
                path,
                details: BuildDetails(nameof(UnauthorizedAccessException), exception.Message),
                innerException: exception);
        }

        if (exception is NotSupportedException)
        {
            return new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"当前存储卷或运行环境不支持此操作：{exception.Message}",
                volumeId,
                path,
                details: BuildDetails(nameof(NotSupportedException), exception.Message),
                innerException: exception);
        }

        if (exception is ArgumentException)
        {
            return new StorageException(
                StorageErrorCode.InvalidPath,
                $"路径或参数无效：{exception.Message}",
                volumeId,
                path,
                details: BuildDetails(exception.GetType().Name, exception.Message),
                innerException: exception);
        }

        if (exception is IOException ioEx)
        {
            if (FindInnerException<SocketException>(ioEx) is { } innerSocket)
            {
                return FromSocketException(innerSocket, volumeId, path, context, rawMessage: ioEx.Message, rootException: ioEx);
            }

            if (FindInnerException<TimeoutException>(ioEx) is not null)
            {
                return new StorageException(
                    StorageErrorCode.NetworkTimeout,
                    BuildTimeoutMessage(context, path),
                    volumeId,
                    path,
                    details: BuildDetails($"IOException;HResult=0x{ioEx.HResult:X8}", ioEx.Message),
                    innerException: ioEx);
            }

            var mappedCode = ClassifyIoException(ioEx);
            var message = BuildIoExceptionMessage(ioEx, mappedCode, path, context);
            return new StorageException(
                mappedCode,
                message,
                volumeId,
                path,
                details: BuildDetails($"HResult=0x{ioEx.HResult:X8}", ioEx.Message),
                innerException: ioEx);
        }

        if (FindInnerException<SocketException>(exception) is { } nestedSocket)
        {
            return FromSocketException(nestedSocket, volumeId, path, context, rawMessage: exception.Message, rootException: exception);
        }

        if (FindInnerException<TimeoutException>(exception) is not null)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                BuildTimeoutMessage(context, path),
                volumeId,
                path,
                details: BuildDetails(exception.GetType().Name, exception.Message),
                innerException: exception);
        }

        return new StorageException(
            StorageErrorCode.Unknown,
            string.IsNullOrWhiteSpace(exception.Message)
                ? "发生未知存储错误，请查看本地日志获取详细信息。"
                : $"操作失败：{exception.Message}",
            volumeId,
            path,
            details: exception.GetType().Name,
            innerException: exception);
    }

    private static StorageException FromNfsException(
        NfsException nfsEx,
        string? volumeId,
        string? path,
        StorageErrorContext? context)
    {
        var effectiveContext = context is null
            ? new StorageErrorContext { IsNfs = true }
            : context with { IsNfs = true };

        if (FindInnerException<OperationCanceledException>(nfsEx) is not null)
        {
            return new StorageException(
                StorageErrorCode.Cancelled,
                "NFS 操作已取消。",
                volumeId,
                path,
                innerException: nfsEx);
        }

        if (FindInnerException<TimeoutException>(nfsEx) is not null)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                BuildTimeoutMessage(effectiveContext, path),
                volumeId,
                path,
                details: BuildDetails("NfsTimeout", nfsEx.Message),
                innerException: nfsEx);
        }

        if (FindInnerException<SocketException>(nfsEx) is { } innerSocket)
        {
            return FromSocketException(innerSocket, volumeId, path, effectiveContext, rawMessage: nfsEx.Message, rootException: nfsEx);
        }

        var message = nfsEx.Message ?? string.Empty;

        // Check MOUNT v3 status embedded in NfsSharp message: MOUNT "/export" failed (mountstat3=13)
        var mountMatch = MountStatRegex().Match(message);
        if (mountMatch.Success && uint.TryParse(mountMatch.Groups[1].Value, out var mountStat))
        {
            return FromMountStatus(mountStat, nfsEx, volumeId, path, effectiveContext);
        }

        if (nfsEx.Status.HasValue)
        {
            return FromNfsV3Status(nfsEx.Status.Value, nfsEx, volumeId, path, effectiveContext);
        }

        // Check Portmap / RPC / Connection / Auth diagnostics from NfsSharp messages.
        if (message.Contains("service is not registered in portmap", StringComparison.OrdinalIgnoreCase))
        {
            var host = FormatHost(effectiveContext, path);
            var portmapPort = effectiveContext.PortmapPort ?? 111;
            return new StorageException(
                StorageErrorCode.NetworkUnreachable,
                $"NFS 服务端 {host} 的 Portmap（端口 {portmapPort}）未注册对应的 TCP 服务（mountd/nfsd）。请确认服务端已启动 nfs-server 并启用 NFSv3 over TCP。",
                volumeId,
                path,
                details: BuildDetails("PortmapServiceNotRegistered", message),
                innerException: nfsEx);
        }

        if (message.Contains("portmap", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("prog=100000", StringComparison.OrdinalIgnoreCase))
        {
            var host = FormatHost(effectiveContext, path);
            var portmapPort = effectiveContext.PortmapPort ?? 111;
            return new StorageException(
                StorageErrorCode.NetworkUnreachable,
                $"无法连接 NFS 服务端 {host} 的 Portmap（端口 {portmapPort}）。请确认服务端已启动 rpcbind/portmap 服务、防火墙已放行 TCP {portmapPort}/2049 及 mountd 端口，并检查网络连通性。",
                volumeId,
                path,
                details: BuildDetails($"PortmapUnreachable:{portmapPort}", message),
                innerException: nfsEx);
        }

        if (message.Contains("AUTH_TOOWEAK", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("AUTH_BADCRED", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("AUTH_REJECTEDCRED", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("AUTH_ERROR", StringComparison.OrdinalIgnoreCase))
        {
            return new StorageException(
                StorageErrorCode.PermissionDenied,
                BuildNfsPermissionMessage(effectiveContext, path, isMountStage: true),
                volumeId,
                path,
                details: BuildDetails("RpcAuthRejected", message),
                innerException: nfsEx);
        }

        if (message.Contains("privileged", StringComparison.OrdinalIgnoreCase) &&
            (message.Contains("port", StringComparison.OrdinalIgnoreCase) ||
             message.Contains("bind", StringComparison.OrdinalIgnoreCase)))
        {
            return new StorageException(
                StorageErrorCode.PermissionDenied,
                BuildPrivilegedPortBindMessage(),
                volumeId,
                path,
                details: BuildDetails("PrivilegedSourcePortBindFailed", message),
                innerException: nfsEx);
        }

        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                BuildTimeoutMessage(effectiveContext, path),
                volumeId,
                path,
                details: BuildDetails("NfsRpcTimeout", message),
                innerException: nfsEx);
        }

        if (message.Contains("not connected", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not established", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("connection closed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("reset by peer", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("broken pipe", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("connect", StringComparison.OrdinalIgnoreCase))
        {
            var host = FormatHost(effectiveContext, path);
            var hint = IsMountOrDiscoverStage(effectiveContext)
                ? $"无法连接 NFS 服务端 {host}（Portmap 端口 {effectiveContext.PortmapPort ?? 111}）。请确认服务端已运行、网络可达且防火墙已放行 TCP {effectiveContext.PortmapPort ?? 111}/2049 及 mountd 端口。"
                : $"与 NFS 服务端 {host} 的连接已断开（可能因服务端重启或网络抖动）。请在侧边栏点击一键重连。";

            return new StorageException(
                StorageErrorCode.NetworkUnreachable,
                hint,
                volumeId,
                path,
                details: BuildDetails("NfsConnectionLost", message),
                innerException: nfsEx);
        }

        if (message.Contains("not mounted", StringComparison.OrdinalIgnoreCase))
        {
            return new StorageException(
                StorageErrorCode.VolumeNotMounted,
                "当前 NFS 共享卷未处于挂载状态，请在侧边栏点击一键重连。",
                volumeId,
                path,
                retryable: true,
                details: BuildDetails("NfsNotMounted", message),
                innerException: nfsEx);
        }

        return new StorageException(
            StorageErrorCode.IoError,
            string.IsNullOrWhiteSpace(message)
                ? "NFS 协议调用失败，请检查服务端状态或查看本地日志。"
                : $"NFS 操作失败：{message}",
            volumeId,
            path,
            details: BuildDetails(nameof(NfsException), message),
            innerException: nfsEx);
    }

    private static StorageException FromMountStatus(
        uint mountStat,
        NfsException nfsEx,
        string? volumeId,
        string? path,
        StorageErrorContext context)
    {
        var exportTarget = string.IsNullOrWhiteSpace(context.ExportPath)
            ? FormatPathTarget(path)
            : context.ExportPath;

        return mountStat switch
        {
            1u or 13u => new StorageException( // MNT3ERR_PERM / MNT3ERR_ACCES
                StorageErrorCode.PermissionDenied,
                BuildNfsPermissionMessage(context, exportTarget, isMountStage: true),
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
            2u => new StorageException( // MNT3ERR_NOENT
                StorageErrorCode.PathNotFound,
                $"NFS 服务端不存在导出目录「{exportTarget}」。请点击“自动探测导出”核对服务端已发布的导出路径。",
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
            20u => new StorageException( // MNT3ERR_NOTDIR
                StorageErrorCode.NotADirectory,
                $"指定的 NFS 导出路径「{exportTarget}」不是有效目录。",
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
            22u or 63u => new StorageException( // MNT3ERR_INVAL / MNT3ERR_NAMETOOLONG
                StorageErrorCode.InvalidPath,
                $"NFS 导出路径「{exportTarget}」格式无效或长度超限。",
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
            10004u => new StorageException( // MNT3ERR_NOTSUPP
                StorageErrorCode.UnsupportedOperation,
                "NFS 服务端不支持当前的 MOUNT v3 请求，请确认服务端已启用 NFSv3。",
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
            _ => new StorageException(
                StorageErrorCode.IoError,
                $"挂载 NFS 导出「{exportTarget}」失败（MOUNT 状态码：{mountStat}）。请检查服务端导出配置与日志。",
                volumeId,
                path,
                details: BuildDetails($"MountStatus={mountStat}", nfsEx.Message),
                innerException: nfsEx),
        };
    }

    private static StorageException FromNfsV3Status(
        uint status,
        NfsException nfsEx,
        string? volumeId,
        string? path,
        StorageErrorContext context)
    {
        var target = FormatPathTarget(path);
        var exportTarget = string.IsNullOrWhiteSpace(context.ExportPath) ? target : context.ExportPath;

        var (code, userMessage, retryable) = status switch
        {
            NfsV3Status.Perm or NfsStatusAcces => (
                StorageErrorCode.PermissionDenied,
                BuildNfsPermissionMessage(context, path, isMountStage: IsMountOrDiscoverStage(context)),
                false),
            NfsV3Status.NoEnt => (
                StorageErrorCode.PathNotFound,
                $"NFS 服务端找不到指定路径「{target}」，可能已被移动、重命名或删除。",
                false),
            NfsV3Status.RoFs => (
                StorageErrorCode.ReadOnlyVolume,
                $"NFS 导出「{exportTarget}」为只读文件系统（NFS3ERR_ROFS），禁止写入、修改或删除。请在服务端 /etc/exports 中配置 rw 权限并确认客户端未开启只读挂载。",
                false),
            NfsV3Status.Exist => (
                StorageErrorCode.AlreadyExists,
                $"NFS 目标位置已存在同名项目「{target}」。",
                false),
            NfsV3Status.NotDir => (
                StorageErrorCode.NotADirectory,
                $"路径「{target}」不是目录。",
                false),
            NfsV3Status.IsDir => (
                StorageErrorCode.IsADirectory,
                $"路径「{target}」是一个目录，无法按普通文件执行此操作。",
                false),
            NfsV3Status.Inval or NfsStatusNameTooLong => (
                StorageErrorCode.InvalidPath,
                $"NFS 路径或文件名「{target}」无效或超出服务端长度限制。",
                false),
            NfsStatusNotSync => (
                StorageErrorCode.InvalidOperation,
                $"文件「{target}」属性已被其他客户端更新（NFS3ERR_NOT_SYNC），请刷新后重试。",
                false),
            NfsV3Status.NoSpc or NfsStatusDQuot => (
                StorageErrorCode.InsufficientSpace,
                "NFS 服务端存储空间不足或已达到用户配额上限。",
                false),
            NfsV3Status.NotEmpty => (
                StorageErrorCode.DirectoryNotEmpty,
                $"目录「{target}」非空，无法执行非递归删除。",
                false),
            NfsV3Status.NotSupp => (
                StorageErrorCode.UnsupportedOperation,
                "NFS 服务端不支持当前协议操作（NFS3ERR_NOTSUPP）。",
                false),
            NfsStatusStale => (
                StorageErrorCode.NetworkUnreachable,
                "NFS 文件句柄已失效（NFS3ERR_STALE），通常由服务端重启或导出目录重新发布导致。请在侧边栏点击一键重连以刷新会话。",
                true),
            NfsStatusJukebox => (
                StorageErrorCode.NetworkTimeout,
                "NFS 服务端正忙（NFS3ERR_JUKEBOX），请稍后重试。",
                true),
            NfsV3Status.Io => (
                StorageErrorCode.IoError,
                "NFS 服务端返回底层 I/O 错误（NFS3ERR_IO），请检查服务端磁盘状态及系统日志。",
                false),
            _ => (
                StorageErrorCode.IoError,
                $"NFS 服务端返回错误状态码 {status}：{nfsEx.Message}",
                false),
        };

        return new StorageException(
            code,
            userMessage,
            volumeId,
            path,
            retryable: retryable,
            details: BuildDetails($"NfsStatus={status}", nfsEx.Message),
            innerException: nfsEx);
    }

    private static StorageException FromSocketException(
        SocketException socketEx,
        string? volumeId,
        string? path,
        StorageErrorContext? context,
        string? rawMessage,
        Exception rootException)
    {
        var isNfs = context?.IsNfs == true;
        var host = FormatHost(context, path);
        var portmapPort = context?.PortmapPort ?? 111;

        // Binding a privileged source port (< 1024) without admin rights raises SocketError.AccessDenied.
        if (isNfs &&
            context?.PrivilegedSourcePort == true &&
            socketEx.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
        {
            return new StorageException(
                StorageErrorCode.PermissionDenied,
                BuildPrivilegedPortBindMessage(),
                volumeId,
                path,
                details: BuildDetails($"SocketError={socketEx.SocketErrorCode}", rawMessage),
                innerException: rootException);
        }

        if (socketEx.SocketErrorCode == SocketError.TimedOut)
        {
            return new StorageException(
                StorageErrorCode.NetworkTimeout,
                BuildTimeoutMessage(context, path),
                volumeId,
                path,
                details: BuildDetails($"SocketError={socketEx.SocketErrorCode}", rawMessage),
                innerException: rootException);
        }

        var message = socketEx.SocketErrorCode switch
        {
            SocketError.ConnectionRefused when isNfs && IsMountOrDiscoverStage(context) =>
                $"无法连接 NFS 服务端 {host} 的 Portmap（端口 {portmapPort}）或 NFS 服务（连接被拒绝）。请确认服务端已启动 rpcbind/nfs-server，且防火墙已放行 TCP {portmapPort}/2049 及 mountd 端口。",
            SocketError.ConnectionRefused when isNfs =>
                $"NFS 服务端 {host} 拒绝连接（可能正在重启或服务已停止）。请在服务端恢复后于侧边栏点击一键重连。",
            SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData =>
                $"无法解析主机名「{host}」。请检查主机名拼写、DNS 配置或直接填写 IP 地址。",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown =>
                isNfs
                    ? $"无法到达 NFS 服务端 {host}（Portmap 端口 {portmapPort}）。请检查网络连接、VPN/子网路由与防火墙设置。"
                    : $"网络不可达，无法访问目标位置：{host}。",
            SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown or SocketError.NotConnected =>
                isNfs
                    ? $"与 NFS 服务端 {host} 的网络连接已中断（可能由服务端重启或网络抖动导致）。请在侧边栏点击一键重连。"
                    : "网络连接已意外中断，请检查网络后重试。",
            SocketError.AccessDenied =>
                isNfs
                    ? $"网络套接字访问被拒绝（可能是本机防火墙拦截，或未以管理员权限绑定特权源端口）。"
                    : "网络访问被系统策略或防火墙拦截。",
            _ => isNfs
                ? $"连接 NFS 服务端 {host} 失败（{socketEx.SocketErrorCode}）。请确认网络连通性及 Portmap（端口 {portmapPort}）/ NFS 端口可达。"
                : $"网络连接失败（{socketEx.SocketErrorCode}）：{socketEx.Message}",
        };

        return new StorageException(
            StorageErrorCode.NetworkUnreachable,
            message,
            volumeId,
            path,
            details: BuildDetails($"SocketError={socketEx.SocketErrorCode}", rawMessage),
            innerException: rootException);
    }

    private static string BuildNfsPermissionMessage(StorageErrorContext context, string? path, bool isMountStage)
    {
        var uid = context.Uid ?? 0;
        var gid = context.Gid ?? 0;

        if (isMountStage)
        {
            var exportTarget = string.IsNullOrWhiteSpace(context.ExportPath)
                ? FormatPathTarget(path)
                : context.ExportPath;

            if (context.PrivilegedSourcePort == false)
            {
                return $"NFS 服务端拒绝挂载「{exportTarget}」：服务端可能要求特权源端口（<1024）或客户端 IP 未在白名单中。请在服务端 /etc/exports 为该导出添加 insecure 参数（或以管理员身份运行 Filer 并勾选“特权源端口”），同时确认客户端 IP 与 UID={uid}/GID={gid} 已获授权。";
            }

            return $"NFS 服务端拒绝挂载「{exportTarget}」：当前客户端 IP 或身份（UID={uid} / GID={gid}）未获服务端授权。请检查服务端 /etc/exports 导出权限配置。";
        }

        return $"NFS 权限被拒绝（当前挂载身份 UID={uid} / GID={gid}）：无权访问或修改「{FormatPathTarget(path)}」。请检查远端文件 POSIX 权限、服务端 root_squash/all_squash 策略，或调整挂载配置中的 UID/GID。";
    }

    private static string BuildPrivilegedPortBindMessage() =>
        "启用「特权源端口 (<1024)」时本地端口绑定失败：Windows 下绑定 1024 以下端口需要以管理员身份运行 Filer；或取消勾选该选项并在 NFS 服务端 /etc/exports 中添加 insecure 参数。";

    private static string BuildTimeoutMessage(StorageErrorContext? context, string? path)
    {
        if (context?.IsNfs == true)
        {
            var host = FormatHost(context, path);
            var portmapPort = context.PortmapPort ?? 111;
            return $"连接或请求 NFS 服务端 {host} 超时。请检查网络连通性、防火墙是否拦截 TCP {portmapPort}/2049 及 mountd 端口，或稍后在侧边栏点击重连。";
        }

        return "存储操作超时，请检查设备或网络状态后重试。";
    }

    private static string BuildIoExceptionMessage(
        IOException ioEx,
        StorageErrorCode mappedCode,
        string? path,
        StorageErrorContext? context)
    {
        var target = FormatPathTarget(path);

        if (ioEx.HResult is HResultErrorSharingViolation or HResultErrorLockViolation)
        {
            return $"文件「{target}」正被其他程序占用或锁定，请关闭占用该文件的程序后重试。";
        }

        if (ioEx.HResult == HResultErrorFilenameExcedRange)
        {
            return $"路径「{target}」长度超出系统限制。";
        }

        return mappedCode switch
        {
            StorageErrorCode.AlreadyExists => $"目标位置已存在同名项目「{target}」。",
            StorageErrorCode.InsufficientSpace => "目标磁盘或存储卷剩余空间不足，无法完成操作。",
            StorageErrorCode.DirectoryNotEmpty => $"目录「{target}」非空，无法删除。",
            StorageErrorCode.ReadOnlyVolume => context?.IsNfs == true
                ? $"NFS 导出「{context.ExportPath ?? target}」为只读模式，无法执行写入操作。"
                : $"目标存储卷或文件「{target}」受写保护（只读），无法修改。",
            _ => string.IsNullOrWhiteSpace(ioEx.Message)
                ? $"读写「{target}」时发生 I/O 错误。"
                : $"读写「{target}」失败：{ioEx.Message}",
        };
    }

    private static bool IsMountOrDiscoverStage(StorageErrorContext? context) =>
        string.Equals(context?.Operation, "mount", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(context?.Operation, "discover", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(context?.Operation, "reconnect", StringComparison.OrdinalIgnoreCase);

    private static string FormatHost(StorageErrorContext? context, string? path)
    {
        if (!string.IsNullOrWhiteSpace(context?.Host))
        {
            return context.Host.Trim();
        }

        if (!string.IsNullOrWhiteSpace(path))
        {
            return path.Trim();
        }

        return "目标主机";
    }

    private static string FormatPathTarget(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "目标路径" : path.Trim();

    private static string? BuildDetails(string tag, string? rawMessage)
    {
        if (string.IsNullOrWhiteSpace(rawMessage))
        {
            return tag;
        }

        var trimmed = rawMessage.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (trimmed.Length > 240)
        {
            trimmed = trimmed[..240] + "...";
        }

        return $"{tag} | {trimmed}";
    }

    private static TException? FindInnerException<TException>(Exception exception)
        where TException : Exception
    {
        var current = exception.InnerException;
        var depth = 0;
        while (current is not null && depth++ < 8)
        {
            if (current is TException match)
            {
                return match;
            }

            current = current.InnerException;
        }

        return null;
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

        if (ioEx.HResult == HResultErrorFilenameExcedRange)
        {
            return StorageErrorCode.InvalidPath;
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
