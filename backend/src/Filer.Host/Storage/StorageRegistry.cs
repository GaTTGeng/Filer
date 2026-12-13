using System.Collections.Concurrent;

namespace Filer.Host.Storage;

public sealed class StorageVolumesChangedEventArgs : EventArgs
{
    public string VolumeId { get; }
    public string Action { get; }

    public StorageVolumesChangedEventArgs(string volumeId, string action)
    {
        VolumeId = volumeId;
        Action = action;
    }
}

/// <summary>
/// Thread-safe registry and dispatcher for mounted Local, NFS, and Cloud <see cref="IStorageProvider"/> instances.
/// Normalizes virtual paths, enforces volume capabilities (e.g., read-only, recycle bin),
/// and translates provider exceptions into structured <see cref="StorageException"/> errors.
/// </summary>
public sealed class StorageRegistry
{
    private readonly ConcurrentDictionary<string, IStorageProvider> _providers = new(StringComparer.Ordinal);

    public event EventHandler<StorageVolumesChangedEventArgs>? VolumesChanged;

    public int Count => _providers.Count;

    public void Register(IStorageProvider provider, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var volumeId = StoragePath.ValidateVolumeId(provider.VolumeId);

        if (replaceExisting)
        {
            var existed = _providers.ContainsKey(volumeId);
            _providers[volumeId] = provider;
            VolumesChanged?.Invoke(this, new StorageVolumesChangedEventArgs(volumeId, existed ? "updated" : "registered"));
            return;
        }

        if (!_providers.TryAdd(volumeId, provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeAlreadyRegistered,
                $"Storage volume '{volumeId}' is already registered.",
                volumeId: volumeId);
        }

        VolumesChanged?.Invoke(this, new StorageVolumesChangedEventArgs(volumeId, "registered"));
    }

    internal void NotifyUpdated(IStorageProvider provider)
    {
        if (_providers.TryGetValue(provider.VolumeId, out var current) && ReferenceEquals(current, provider))
            VolumesChanged?.Invoke(this, new StorageVolumesChangedEventArgs(provider.VolumeId, "updated"));
    }

    public bool Unregister(string volumeId)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (_providers.TryRemove(validVolumeId, out _))
        {
            VolumesChanged?.Invoke(this, new StorageVolumesChangedEventArgs(validVolumeId, "unregistered"));
            return true;
        }

        return false;
    }

    public bool TryGetProvider(string volumeId, out IStorageProvider? provider)
    {
        provider = null;
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            return false;
        }

        return _providers.TryGetValue(volumeId.Trim(), out provider);
    }

    public IStorageProvider GetProvider(string volumeId)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        if (!_providers.TryGetValue(validVolumeId, out var provider))
        {
            throw new StorageException(
                StorageErrorCode.VolumeNotFound,
                $"Storage volume '{validVolumeId}' was not found.",
                volumeId: validVolumeId);
        }

        return provider;
    }

    public IReadOnlyList<IStorageProvider> GetProviders(StorageCategory? category = null)
    {
        IEnumerable<IStorageProvider> query = _providers.Values;
        if (category.HasValue)
        {
            query = query.Where(p => p.Category == category.Value);
        }

        return query.OrderBy(p => p.VolumeId, StringComparer.Ordinal).ToArray();
    }

    public async Task<IReadOnlyList<StorageVolumeDto>> ListVolumesAsync(
        StorageCategory? category = null,
        CancellationToken cancellationToken = default)
    {
        var providers = GetProviders(category);
        if (providers.Count == 0)
        {
            return Array.Empty<StorageVolumeDto>();
        }

        var tasks = providers.Select(provider =>
            ExecuteAsync(
                provider.VolumeId,
                StoragePath.Root,
                () => provider.GetVolumeInfoAsync(cancellationToken)));

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public Task<StorageVolumeDto> GetVolumeInfoAsync(
        string volumeId,
        CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(volumeId);
        return ExecuteAsync(
            provider.VolumeId,
            StoragePath.Root,
            () => provider.GetVolumeInfoAsync(cancellationToken));
    }

    public Task<DirectoryListingDto> ListDirectoryAsync(
        StorageAddress address,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.ListDirectoryAsync(normalized.Path, options, cancellationToken));
    }

    public Task<FileNodeDto> GetNodeAsync(
        StorageAddress address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.GetNodeAsync(normalized.Path, cancellationToken));
    }

    private static StorageAddress NormalizeForProvider(IStorageProvider provider, StorageAddress address) =>
        provider.Category == StorageCategory.Nfs
            ? StorageAddress.CreatePosix(provider.VolumeId, address.Path)
            : StorageAddress.Create(provider.VolumeId, address.Path);

    private static bool IsNormalizedRoot(StorageAddress normalized) =>
        string.Equals(normalized.Path, StoragePath.Root, StringComparison.Ordinal);

    public Task<FileNodeDto> CreateDirectoryAsync(
        StorageAddress address,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);
        EnsureWritable(provider, normalized.Path);

        if (IsNormalizedRoot(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot create the volume root directory.",
                normalized.VolumeId,
                normalized.Path);
        }

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.CreateDirectoryAsync(normalized.Path, options, cancellationToken));
    }

    public Task<FileNodeDto> CreateFileAsync(
        StorageAddress address,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);
        EnsureWritable(provider, normalized.Path);

        if (IsNormalizedRoot(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot create a file at the volume root path.",
                normalized.VolumeId,
                normalized.Path);
        }

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.CreateFileAsync(normalized.Path, options, cancellationToken));
    }

    public Task<FileNodeDto> MoveAsync(
        StorageAddress source,
        StorageAddress destination,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var sourceVolumeId = StoragePath.ValidateVolumeId(source.VolumeId);
        var destVolumeId = StoragePath.ValidateVolumeId(destination.VolumeId);

        if (!string.Equals(sourceVolumeId, destVolumeId, StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Cross-volume move from '{sourceVolumeId}' to '{destVolumeId}' must be handled by the transfer engine.",
                sourceVolumeId,
                source.Path);
        }

        var provider = GetProvider(sourceVolumeId);
        var normalizedSource = NormalizeForProvider(provider, source);
        var normalizedDest = NormalizeForProvider(provider, destination);
        EnsureWritable(provider, normalizedDest.Path);

        if (IsNormalizedRoot(normalizedSource) || IsNormalizedRoot(normalizedDest))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot move from or to the volume root path.",
                normalizedSource.VolumeId,
                normalizedSource.Path);
        }

        return ExecuteAsync(
            normalizedSource.VolumeId,
            normalizedSource.Path,
            () => provider.MoveAsync(normalizedSource.Path, normalizedDest.Path, conflictResolution, cancellationToken));
    }

    public Task<FileNodeDto> CopyAsync(
        StorageAddress source,
        StorageAddress destination,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var sourceVolumeId = StoragePath.ValidateVolumeId(source.VolumeId);
        var destVolumeId = StoragePath.ValidateVolumeId(destination.VolumeId);

        if (!string.Equals(sourceVolumeId, destVolumeId, StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Cross-volume copy from '{sourceVolumeId}' to '{destVolumeId}' must be handled by the transfer engine.",
                sourceVolumeId,
                source.Path);
        }

        var provider = GetProvider(sourceVolumeId);
        var normalizedSource = NormalizeForProvider(provider, source);
        var normalizedDest = NormalizeForProvider(provider, destination);
        EnsureWritable(provider, normalizedDest.Path);

        if (IsNormalizedRoot(normalizedSource) || IsNormalizedRoot(normalizedDest))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot copy from or to the volume root path.",
                normalizedSource.VolumeId,
                normalizedSource.Path);
        }

        return ExecuteAsync(
            normalizedSource.VolumeId,
            normalizedSource.Path,
            () => provider.CopyAsync(normalizedSource.Path, normalizedDest.Path, conflictResolution, cancellationToken));
    }

    public Task DeleteAsync(
        StorageAddress address,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);
        EnsureWritable(provider, normalized.Path);

        if (IsNormalizedRoot(normalized))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "Cannot delete the volume root directory.",
                normalized.VolumeId,
                normalized.Path);
        }

        if (options?.UseRecycleBin == true && !provider.Capabilities.SupportsRecycleBin)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Storage volume '{normalized.VolumeId}' does not support recycle bin deletion.",
                normalized.VolumeId,
                normalized.Path);
        }

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            async () =>
            {
                await provider.DeleteAsync(normalized.Path, options, cancellationToken).ConfigureAwait(false);
                return true;
            });
    }

    public Task<Stream> OpenReadAsync(
        StorageAddress address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);

        if (!provider.Capabilities.SupportsStreamingRead)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Storage volume '{normalized.VolumeId}' does not support streaming reads.",
                normalized.VolumeId,
                normalized.Path);
        }

        if (IsNormalizedRoot(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "Cannot open the volume root directory as a file stream.",
                normalized.VolumeId,
                normalized.Path);
        }

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.OpenReadAsync(normalized.Path, cancellationToken));
    }

    public Task<Stream> OpenWriteAsync(
        StorageAddress address,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = GetProvider(address.VolumeId);
        var normalized = NormalizeForProvider(provider, address);
        EnsureWritable(provider, normalized.Path);

        if (!provider.Capabilities.SupportsStreamingWrite)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"Storage volume '{normalized.VolumeId}' does not support streaming writes.",
                normalized.VolumeId,
                normalized.Path);
        }

        if (IsNormalizedRoot(normalized))
        {
            throw new StorageException(
                StorageErrorCode.IsADirectory,
                "Cannot open the volume root directory as a writable file stream.",
                normalized.VolumeId,
                normalized.Path);
        }

        return ExecuteAsync(
            normalized.VolumeId,
            normalized.Path,
            () => provider.OpenWriteAsync(normalized.Path, options, cancellationToken));
    }

    private static void EnsureWritable(IStorageProvider provider, string path)
    {
        if (provider.Capabilities.IsReadOnly)
        {
            throw new StorageException(
                StorageErrorCode.ReadOnlyVolume,
                $"Storage volume '{provider.VolumeId}' is mounted read-only.",
                provider.VolumeId,
                path);
        }
    }

    private static async Task<T> ExecuteAsync<T>(string volumeId, string path, Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (StorageException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw StorageErrorMapper.FromException(ex, volumeId, path);
        }
    }
}
