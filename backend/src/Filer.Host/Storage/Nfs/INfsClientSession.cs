using NfsSharp.Client;
using NfsSharp.Protocol;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// Abstraction over <see cref="NfsClient"/> enabling deterministic unit testing of NFS discovery,
/// mount/unmount lifecycle, and FSSTAT capacity queries without requiring a live NFS server.
/// </summary>
public interface INfsClientSession : IAsyncDisposable
{
    bool IsConnected { get; }
    bool IsMounted { get; }

    Task ConnectAsync(string server, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default);

    Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default);

    Task UnMountDeviceAsync(CancellationToken cancellationToken = default);

    Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default);

    Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default);

    Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default);

    Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default);

    Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default);

    Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default);

    Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);

    Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default);

    Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default);

    Task DeleteFileAsync(string path, CancellationToken cancellationToken = default);

    Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default);

    Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default);

    Task<(int BytesRead, bool Eof)> ReadAtAsync(
        byte[] fileHandle,
        ulong offset,
        byte[] buffer,
        int bufferOffset,
        int count,
        CancellationToken cancellationToken = default);

    Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default);

    Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default);

    Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default);

    Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default);
}

public interface INfsClientFactory
{
    INfsClientSession CreateSession(NfsMountConfigDto config);
}

/// <summary>
/// Default <see cref="INfsClientSession"/> backed by <see cref="NfsSharp.Client.NfsClient"/>.
/// </summary>
public sealed class NfsSharpClientSession : INfsClientSession, INfsDriveWriter
{
    private readonly NfsClient _client;
    private int _disposed;

    public NfsSharpClientSession(NfsClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public NfsClient InnerClient => _client;

    Task<NfsAccessMode> INfsDriveWriter.AccessAsync(string path, NfsAccessMode desired, CancellationToken ct) =>
        _client.AccessAsync(path, desired, ct);

    Task<NfsWriteResult> INfsDriveWriter.WriteAsync(byte[] handle, ulong offset, ReadOnlyMemory<byte> data, CancellationToken ct) =>
        _client.WriteAtWithResultAsync(handle, offset, data, ct);

    Task<NfsCommitResult> INfsDriveWriter.CommitAsync(string path, ulong offset, uint count, CancellationToken ct) =>
        _client.CommitWithResultAsync(path, offset, count, ct);

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _client.IsConnected;

    public bool IsMounted => Volatile.Read(ref _disposed) == 0 && _client.IsMounted;

    public Task ConnectAsync(string server, CancellationToken cancellationToken = default) =>
        _client.ConnectAsync(server, cancellationToken);

    public Task<IReadOnlyList<NfsExport>> GetExportedDevicesAsync(CancellationToken cancellationToken = default) =>
        _client.GetExportedDevicesAsync(cancellationToken);

    public Task MountDeviceAsync(string exportPath, CancellationToken cancellationToken = default) =>
        _client.MountDeviceAsync(exportPath, cancellationToken);

    public Task UnMountDeviceAsync(CancellationToken cancellationToken = default) =>
        _client.UnMountDeviceAsync(cancellationToken);

    public Task<NfsFileSystemStat> GetFileSystemStatAsync(string path = ".", CancellationToken cancellationToken = default) =>
        _client.GetFileSystemStatAsync(path, cancellationToken);

    public async Task<IReadOnlyList<NfsEntryPlus>> ReadDirPlusAsync(string path, CancellationToken cancellationToken = default) =>
        await _client.ReadDirPlusAsync(path, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<NfsEntry>> GetItemListAsync(string path, CancellationToken cancellationToken = default) =>
        await _client.GetItemListAsync(path, cancellationToken).ConfigureAwait(false);

    public Task<NfsFattr> GetItemAttributesAsync(string path, CancellationToken cancellationToken = default) =>
        _client.GetItemAttributesAsync(path, cancellationToken);

    public Task<string> ReadLinkAsync(string path, CancellationToken cancellationToken = default) =>
        _client.ReadLinkAsync(path, cancellationToken);

    public Task ChmodAsync(string path, uint mode, CancellationToken cancellationToken = default) =>
        _client.ChmodAsync(path, mode, cancellationToken);

    public Task SetAttributesAsync(string path, NfsSetAttributes attributes, CancellationToken cancellationToken = default) =>
        _client.SetAttributesAsync(path, attributes, cancellationToken);

    public Task SetAttributesGuardedAsync(string path, NfsSetAttributes attributes, NfsTimestamp guardCtime, CancellationToken cancellationToken = default) =>
        _client.SetAttributesGuardedAsync(path, attributes, guardCtime, cancellationToken);

    public Task<NfsLookup> CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        _client.CreateDirectoryAsync(path, cancellationToken);

    public Task<NfsLookup> CreateFileAsync(string path, CancellationToken cancellationToken = default) =>
        _client.CreateFileAsync(path, cancellationToken);

    public Task MoveAsync(string sourcePath, string targetPath, CancellationToken cancellationToken = default) =>
        _client.MoveAsync(sourcePath, targetPath, cancellationToken);

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) =>
        _client.DeleteFileAsync(path, cancellationToken);

    public Task DeleteDirectoryAsync(string path, bool recursive = false, CancellationToken cancellationToken = default) =>
        _client.DeleteDirectoryAsync(path, recursive, cancellationToken);

    public Task<NfsLookup> OpenFileAsync(string path, CancellationToken cancellationToken = default) =>
        _client.OpenFileAsync(path, cancellationToken);

    public Task<(int BytesRead, bool Eof)> ReadAtAsync(
        byte[] fileHandle,
        ulong offset,
        byte[] buffer,
        int bufferOffset,
        int count,
        CancellationToken cancellationToken = default) =>
        _client.ReadAtAsync(fileHandle, offset, buffer, bufferOffset, count, cancellationToken);

    public Task ReadAsync(string sourceRemotePath, Stream destination, CancellationToken cancellationToken = default) =>
        _client.ReadAsync(sourceRemotePath, destination, cancellationToken);

    public Task WriteSafelyAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) =>
        _client.WriteSafelyAsync(targetRemotePath, source, cancellationToken);

    public Task WriteAsync(string targetRemotePath, Stream source, CancellationToken cancellationToken = default) =>
        _client.WriteAsync(targetRemotePath, source, cancellationToken);

    public Task CommitAsync(string remotePath, ulong offset = 0, uint count = 0, CancellationToken cancellationToken = default) =>
        _client.CommitAsync(remotePath, offset, count, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _client.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Creates configured <see cref="NfsClient"/> instances using <see cref="NfsClientBuilder"/>.
/// </summary>
public sealed class NfsSharpClientFactory : INfsClientFactory
{
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(20);

    private readonly TimeSpan _commandTimeout;
    private readonly Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;

    public NfsSharpClientFactory(
        TimeSpan? commandTimeout = null,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null)
    {
        _commandTimeout = commandTimeout ?? DefaultCommandTimeout;
        _loggerFactory = loggerFactory;
    }

    public INfsClientSession CreateSession(NfsMountConfigDto config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var normalized = NfsConfigValidator.NormalizeAndValidate(config, requireExportPath: false);

        if (normalized.Protocol == NfsConfigValidator.Protocol41)
            return new Nfs41Session(normalized, _commandTimeout);

        var builder = new NfsClientBuilder()
            .WithVersion(NfsVersion.V3)
            .WithCredentials((uint)normalized.Uid, (uint)normalized.Gid)
            .WithPrivilegedSourcePort(normalized.PrivilegedSourcePort)
            .WithPortmapPort(normalized.PortmapPort)
            .WithDirectoryCache(normalized.DirectoryCache)
            .WithCommandTimeout(_commandTimeout);

        if (_loggerFactory is not null)
        {
            builder.WithLogger(_loggerFactory.CreateLogger("NfsSharp.Client"));
        }

        return new NfsSharpClientSession(builder.Build());
    }
}

/// <summary>
/// Keep the NFSv3 Portmap configuration separate from direct NFSv4.1 TCP sessions.
/// </summary>
public static class NfsConfigValidator
{
    public const string DefaultProtocol = "NFSv3 (TCP)";
    public const string Protocol41 = "NFSv4.1 (实验)";
    public const int DefaultNfsPort = 2049;
    public const int DefaultPortmapPort = 111;

    public static NfsMountConfigDto NormalizeAndValidate(
        NfsMountConfigDto config,
        bool requireExportPath,
        string? volumeId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        var host = config.Host?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "NFS 服务端主机名或 IP 不能为空。",
                volumeId: volumeId);
        }

        var normalizedProtocol = ValidateProtocol(config.Protocol, volumeId);
        var direct = normalizedProtocol == Protocol41;
        if (direct && config.PrivilegedSourcePort)
            throw new StorageException(StorageErrorCode.UnsupportedOperation,
                "NFSv4.1 仅支持非特权源端口。", volumeId);

        var port = config.Port == 0 ? DefaultNfsPort : config.Port;
        if (port is < 1 or > 65535)
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"NFS TCP 端口无效：{port}（有效范围 1-65535）。",
                volumeId: volumeId);
        }

        if (!direct && port != DefaultNfsPort)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"当前 NFSv3 客户端通过 Portmap（默认端口 111）自动发现 mountd/nfsd 端口，暂不支持自定义直连 NFS TCP 端口（收到 {port}，请保持默认 {DefaultNfsPort}，或通过 portmapPort 指定 Portmap 端口）。",
                volumeId: volumeId,
                details: $"UnsupportedNfsPortOverride={port}");
        }

        var portmapPort = direct || config.PortmapPort == 0 ? DefaultPortmapPort : config.PortmapPort;
        if (portmapPort is < 1 or > 65535)
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"Portmap 端口无效：{portmapPort}（有效范围 1-65535）。",
                volumeId: volumeId);
        }

        if (config.Uid < 0 || config.Gid < 0)
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "AUTH_SYS 的 UID 与 GID 必须为非负整数。",
                volumeId: volumeId);
        }

        var normalizedAuthMode = ValidateAuthMode(config.AuthMode, volumeId);

        var exportPath = StoragePath.Root;
        if (requireExportPath)
        {
            var rawExport = config.ExportPath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawExport))
            {
                throw new StorageException(
                    StorageErrorCode.InvalidPath,
                    "NFS 导出路径（Export Path）不能为空。",
                    volumeId: volumeId);
            }

            exportPath = NormalizeExportPath(rawExport, volumeId);
        }
        else if (!string.IsNullOrWhiteSpace(config.ExportPath))
        {
            exportPath = NormalizeExportPath(config.ExportPath.Trim(), volumeId);
        }

        if (direct && exportPath.Split('/').Any(part => part is "." or ".."))
            throw new StorageException(StorageErrorCode.InvalidPath, "请填写不含 . 或 .. 的 NFSv4.1 伪根路径。", volumeId);

        return config with
        {
            Host = host,
            Port = port,
            PortmapPort = portmapPort,
            ExportPath = exportPath,
            Protocol = normalizedProtocol,
            DirectoryCache = !direct && config.DirectoryCache,
            AuthMode = normalizedAuthMode,
            DriveLetter = null, // Drive mappings are opt-in and never restored from saved mounts.
        };
    }

    public static string ValidateProtocol(string? protocol, string? volumeId = null)
    {
        if (string.IsNullOrWhiteSpace(protocol))
        {
            return DefaultProtocol;
        }

        var trimmed = protocol.Trim();
        if (trimmed.Equals("NFSv3 (TCP)", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("NFSv3", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("v3", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultProtocol;
        }

        if (trimmed.Equals(Protocol41, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("NFSv4.1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("NFSv4.1 (TCP)", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("v4.1", StringComparison.OrdinalIgnoreCase))
            return Protocol41;

        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            $"不支持的 NFS 协议版本 '{trimmed}'，请使用 NFSv3 (TCP) 或 NFSv4.1 (实验)。",
            volumeId: volumeId,
            details: $"UnsupportedProtocol={trimmed}");
    }

    public static string ValidateAuthMode(string? authMode, string? volumeId = null)
    {
        if (string.IsNullOrWhiteSpace(authMode) ||
            authMode.Trim().Equals("AUTH_SYS", StringComparison.OrdinalIgnoreCase))
        {
            return "AUTH_SYS";
        }

        var trimmed = authMode.Trim();
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            $"当前版本仅支持 AUTH_SYS 身份认证（暂不支持 RPCSEC_GSS/Kerberos），收到：{trimmed}。",
            volumeId: volumeId,
            details: $"UnsupportedAuthMode={trimmed}");
    }

    public static string NormalizeExportPath(string rawExportPath, string? volumeId = null)
    {
        if (rawExportPath.Contains('\0'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "NFS 导出路径包含非法空字符。",
                volumeId: volumeId,
                path: rawExportPath);
        }

        var unified = rawExportPath.Replace('\\', '/').Trim();
        if (!unified.StartsWith('/'))
        {
            unified = "/" + unified;
        }

        while (unified.Length > 1 && unified.EndsWith('/'))
        {
            unified = unified[..^1];
        }

        return unified;
    }
}
