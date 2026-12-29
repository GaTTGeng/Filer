using System.Text.Json;
using System.Text.Json.Serialization;

namespace Filer.Host.Storage;

[JsonConverter(typeof(CamelCaseEnumJsonConverter<StorageCategory>))]
public enum StorageCategory
{
    Local,
    Cloud,
    Nfs,
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<FileKind>))]
public enum FileKind
{
    Folder,
    Code,
    Image,
    Document,
    Archive,
    Video,
    Audio,
    Config,
    Symlink,
    Binary,
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<TransferTaskStatus>))]
public enum TransferTaskStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<ConflictResolution>))]
public enum ConflictResolution
{
    Fail,
    Overwrite,
    KeepBoth,
    Skip,
}

internal sealed class CamelCaseEnumJsonConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public CamelCaseEnumJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<ManagedDavWriteAccess>))]
public enum ManagedDavWriteAccess { Unverified, ReadOnly, UploadOnly, Manage }

public sealed record StorageCapabilities
{
    public ManagedDavWriteAccess? ManagedDavAccess { get; init; }
    public bool SupportsPosixMode { get; init; }
    public bool SupportsRecycleBin { get; init; }
    public bool SupportsSymlinks { get; init; }
    public bool SupportsDirectoryWatch { get; init; }
    public bool SupportsStreamingRead { get; init; } = true;
    public bool SupportsStreamingWrite { get; init; } = true;
    public bool SupportsCaseSensitiveNames { get; init; }
    public bool IsReadOnly { get; init; }
}

public sealed record NfsMountConfigDto
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 2049;
    public int PortmapPort { get; init; } = 111;
    public string ExportPath { get; init; } = StoragePath.Root;
    public string Protocol { get; init; } = "NFSv3 (TCP)";
    public int Uid { get; init; }
    public int Gid { get; init; }
    public bool PrivilegedSourcePort { get; init; }
    public bool DirectoryCache { get; init; } = true;
    public bool ReadOnly { get; init; }
    public string AuthMode { get; init; } = "AUTH_SYS";
    public string? DriveLetter { get; init; }
}

public sealed record NfsExportDto
{
    public string Path { get; init; } = StoragePath.Root;
    public IReadOnlyList<string> Groups { get; init; } = Array.Empty<string>();
}

public sealed record NfsDiscoverExportsRequest
{
    /// <summary>NFSv4.1 only. List immediate children of this directory in the server's pseudo-filesystem.</summary>
    public string? PseudoPath { get; init; }
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 2049;
    public int PortmapPort { get; init; } = 111;
    public string Protocol { get; init; } = "NFSv3 (TCP)";
    public int Uid { get; init; }
    public int Gid { get; init; }
    public bool PrivilegedSourcePort { get; init; }
}

public sealed record NfsDiscoverExportsResult
{
    public string Host { get; init; } = string.Empty;
    public string Protocol { get; init; } = "NFSv3 (TCP)";
    public IReadOnlyList<NfsExportDto> Exports { get; init; } = Array.Empty<NfsExportDto>();
}

public sealed record NfsMountRequest
{
    public string? VolumeId { get; init; }
    public string? DisplayName { get; init; }
    public NfsMountConfigDto Config { get; init; } = new();
}

public sealed record NfsVolumeStatDto
{
    public string VolumeId { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long AvailableBytes { get; init; }
    public long UsedBytes { get; init; }
    public long TotalFiles { get; init; }
    public long FreeFiles { get; init; }
    public long AvailableFiles { get; init; }
}

public sealed record NfsAceDto(uint Type, uint Flags, uint Mask, string Who);

public sealed record NfsAclDto(string? Owner, string? Group, IReadOnlyList<NfsAceDto>? Entries);

public sealed record NfsSetPosixModeRequest
{
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public int PosixMode { get; init; }
    public uint? GuardCtimeSeconds { get; init; }
    public uint? GuardCtimeNanoseconds { get; init; }
}

public sealed record NfsResolvedSymlinkDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string LinkPath { get; init; } = StoragePath.Root;
    public string RawTarget { get; init; } = string.Empty;
    public string TargetPath { get; init; } = StoragePath.Root;
    public FileNodeDto TargetNode { get; init; } = new();
}

public sealed record CloudMountConfigDto
{
    public string Provider { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string BucketOrRoot { get; init; } = StoragePath.Root;
    public string Account { get; init; } = string.Empty;
    public string SyncMode { get; init; } = "直连挂载";
    public bool ReadOnly { get; init; }
    public bool AllowInsecureTls { get; init; }
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<LocalDriveType>))]
public enum LocalDriveType
{
    Fixed,
    Removable,
    Network,
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<VolumeConnectionState>))]
public enum VolumeConnectionState
{
    Connected,
    Disconnected,
    Reconnecting,
}

public sealed record NfsConnectionStateChangedEventDto
{
    public string VolumeId { get; init; } = string.Empty;
    public VolumeConnectionState State { get; init; }
    public string? Message { get; init; }
    public string? ErrorCode { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record StorageVolumeDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public StorageCategory Category { get; init; }
    public string RootFolderId { get; init; } = string.Empty;
    public string RootPath { get; init; } = StoragePath.Root;
    public bool Mounted { get; init; }
    public bool TraySuspended { get; init; }
    public bool ReadOnly { get; init; }
    public long UsedBytes { get; init; }
    public long TotalBytes { get; init; }
    public string FileSystem { get; init; } = string.Empty;
    public string? DriveLetter { get; init; }
    public LocalDriveType? DriveType { get; init; }
    public NfsMountConfigDto? NfsConfig { get; init; }
    public CloudMountConfigDto? CloudConfig { get; init; }
    public StorageCapabilities Capabilities { get; init; } = new();
    public VolumeConnectionState? ConnectionState { get; init; }
    public string? ConnectionError { get; init; }
    public DateTimeOffset? LastCheckedAtUtc { get; init; }
}

public sealed record SystemFolderDto
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string NativePath { get; init; } = string.Empty;
    public StorageAddress Address { get; init; } = new();
    public string NodeId { get; init; } = string.Empty;
    public bool Exists { get; init; }
}

public sealed record FileNodeDto
{
    // Only regular files and directories are representable on a read-only Windows drive.
    internal bool IsRegularDriveEntry { get; init; }
    internal ulong NfsFileSystemId { get; init; }
    public string Id { get; init; } = string.Empty;
    public string? ParentId { get; init; }
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public string? ParentPath { get; init; }
    public string Name { get; init; } = string.Empty;
    public FileKind Kind { get; init; }
    public string KindLabel { get; init; } = string.Empty;
    public string? Extension { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? AccessedAt { get; init; }
    public DateTimeOffset? ChangedAt { get; init; }
    public bool? Starred { get; init; }
    public bool? Trashed { get; init; }
    public string? OriginalParentId { get; init; }
    public bool? IsHidden { get; init; }
    public bool? IsReadOnly { get; init; }
    public bool? IsSystem { get; init; }

    // Preview payloads
    public string? ImageUrl { get; init; }
    public string? ImageDimensions { get; init; }
    public string? TextContent { get; init; }
    public string? Language { get; init; }
    public string? SymlinkTarget { get; init; }
    public bool? IsSymlink { get; init; }
    public bool? IsJunction { get; init; }

    // Protocol metadata
    public int? PosixMode { get; init; }
    public int? Uid { get; init; }
    public int? Gid { get; init; }
    public ulong? Inode { get; init; }
    public string? CloudStatus { get; init; }
    public bool? CloudShareEnabled { get; init; }
    public string? Etag { get; init; }
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<TransferOperationKind>))]
public enum TransferOperationKind
{
    Copy,
    Move,
}

public sealed record TransferEnqueueRequest
{
    public StorageAddress Source { get; init; } = new();
    public StorageAddress Destination { get; init; } = new();
    public TransferOperationKind Operation { get; init; } = TransferOperationKind.Copy;
    public ConflictResolution ConflictResolution { get; init; } = ConflictResolution.Fail;
    public string? Title { get; init; }
    public string? SourceLabel { get; init; }
    public string? TargetLabel { get; init; }
}

public sealed record TransferTaskDto
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string SourceLabel { get; init; } = string.Empty;
    public string TargetLabel { get; init; } = string.Empty;
    public StorageAddress? Source { get; init; }
    public StorageAddress? Target { get; init; }
    public TransferOperationKind Operation { get; init; } = TransferOperationKind.Copy;
    public ConflictResolution ConflictResolution { get; init; } = ConflictResolution.Fail;
    public long TotalBytes { get; init; }
    public long TransferredBytes { get; init; }
    public double? BytesPerSecond { get; init; }
    public string SpeedLabel { get; init; } = string.Empty;
    public TransferTaskStatus Status { get; init; }
    public string ProtocolHint { get; init; } = string.Empty;
    public StorageErrorPayload? Error { get; init; }
    public int? TotalItems { get; init; }
    public int? CompletedItems { get; init; }
    public string? CurrentItemName { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

public sealed record DirectoryListingDto
{
    public StorageAddress Address { get; init; } = new();
    public IReadOnlyList<FileNodeDto> Entries { get; init; } = Array.Empty<FileNodeDto>();
    public DateTimeOffset ListedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ListDirectoryOptions
{
    public bool BypassCache { get; init; }
    public bool IncludeHidden { get; init; } = true;
    public bool ResolveSymlinks { get; init; } = true;
    public bool StrictAttributes { get; init; }
}

public sealed record CreateDirectoryOptions
{
    public bool CreateParents { get; init; }
    public int? PosixMode { get; init; }
}

public sealed record CreateFileOptions
{
    public string? TemplateId { get; init; }
    public bool Overwrite { get; init; }
    public int? PosixMode { get; init; }
}

public sealed record DeleteOptions
{
    public bool Recursive { get; init; }
    public bool UseRecycleBin { get; init; }
}

public sealed record WriteFileOptions
{
    public bool Overwrite { get; init; } = true;
    public long? ExpectedLength { get; init; }
    public int? PosixMode { get; init; }
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<DirectoryChangeKind>))]
public enum DirectoryChangeKind
{
    Created,
    Deleted,
    Changed,
    Renamed,
}

public sealed record DirectoryChangeItemDto
{
    public DirectoryChangeKind Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public string? OldName { get; init; }
    public string? OldPath { get; init; }
}

public sealed record DirectoryChangedEventDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public string FolderId { get; init; } = string.Empty;
    public IReadOnlyList<DirectoryChangeItemDto> Changes { get; init; } = Array.Empty<DirectoryChangeItemDto>();
    public int RawEventCount { get; init; }
    public bool Overflowed { get; init; }
    public bool RequiresFullRefresh { get; init; }
    public DateTimeOffset EmittedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record DirectoryWatchResultDto
{
    public bool Watching { get; init; }
    public string WatchKey { get; init; } = string.Empty;
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public string FolderId { get; init; } = string.Empty;
}

public sealed record RecycleBinInfoDto
{
    public bool Supported { get; init; }
    public long ItemCount { get; init; }
    public long TotalBytes { get; init; }
}

[JsonConverter(typeof(CamelCaseEnumJsonConverter<FilePreviewKind>))]
public enum FilePreviewKind
{
    Text,
    Image,
    Video,
    Audio,
    Unsupported,
}

public sealed record FilePreviewDto
{
    public FilePreviewKind Kind { get; init; }
    public string MimeType { get; init; } = "application/octet-stream";
    public long SizeBytes { get; init; }
    public string? TextContent { get; init; }
    public string? Encoding { get; init; }
    public bool Truncated { get; init; }
    public long BytesRead { get; init; }
    public string? Language { get; init; }
    public string? StreamId { get; init; }
    public string? Reason { get; init; }
}

public sealed record StorageSearchRequest
{
    public string Query { get; init; } = string.Empty;
    public string? VolumeId { get; init; }
    public string? Path { get; init; }
    public int? MaxResults { get; init; }
    public int? MaxDepth { get; init; }
    public bool? IncludeHidden { get; init; }
    public string? SearchId { get; init; }
}

public sealed record StorageSearchResultDto
{
    public string Query { get; init; } = string.Empty;
    public string? VolumeId { get; init; }
    public string? BasePath { get; init; }
    public IReadOnlyList<FileNodeDto> Entries { get; init; } = Array.Empty<FileNodeDto>();
    public bool Truncated { get; init; }
    public int ScannedDirectories { get; init; }
    public long DurationMs { get; init; }
}
