namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Unified interface implemented by all cloud drive and object storage providers
/// (WebDAV first, extensible to OneDrive, AliyunDrive, S3, etc.).
/// </summary>
public interface ICloudStorageProvider : IStorageProvider, IAsyncDisposable, IDisposable
{
    string ProviderId { get; }
    string DisplayName { get; }
    string CredentialKey { get; }
    CloudMountConfigDto Config { get; }
    VolumeConnectionState ConnectionState { get; }
    string? LastConnectionError { get; }

    event EventHandler<CloudConnectionStateChangedEventDto>? ConnectionStateChanged;

    StorageVolumeDto ToVolumeDtoSnapshot();

    Task<StorageVolumeDto> RefreshQuotaAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Context passed to an <see cref="ICloudProviderFactory"/> when testing or creating a cloud volume.
/// </summary>
public sealed record CloudProviderMountContext
{
    public string VolumeId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string CredentialKey { get; init; } = string.Empty;
    public CloudMountConfigDto Config { get; init; } = new();
    public CloudCredentialPayload Credentials { get; init; } = new();
    public Func<CloudCredentialPayload, Task>? PersistCredentialsAsync { get; init; }
    public HttpClient? HttpClient { get; init; }
    internal bool VerifyManagedRootListing { get; init; }
    internal ManagedDavWriteAccess? ManagedDavAccess { get; init; }
    internal string? GoogleUploadGrant { get; init; }
}

/// <summary>
/// Pluggable factory abstraction for cloud storage providers so new backends
/// can be registered cleanly without changing core manager code.
/// </summary>
public interface ICloudProviderFactory
{
    string ProviderId { get; }
    CloudProviderDescriptorDto Descriptor { get; }

    Task<CloudTestConnectionResult> TestConnectionAsync(
        CloudProviderMountContext context,
        CancellationToken cancellationToken = default);

    Task<ICloudStorageProvider> CreateAndVerifyAsync(
        CloudProviderMountContext context,
        CancellationToken cancellationToken = default);
}
