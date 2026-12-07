using Filer.Host.Storage;

namespace Filer.Host.Config;

/// <summary>
/// Resolves persisted favorites/recents path indexes against currently mounted storage providers,
/// cleanly separating accessible nodes from unmounted volumes or deleted/inaccessible paths.
/// </summary>
public sealed class PersistedPathResolver
{
    private const int MaxConcurrency = 4;
    private readonly StorageRegistry _registry;

    public PersistedPathResolver(StorageRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public async Task<ResolvePersistedPathsResult> ResolveAsync(
        IReadOnlyList<PersistedPathEntryDto> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return new ResolvePersistedPathsResult();
        }

        var results = new (FileNodeDto? Node, InvalidPersistedPathDto? Invalid)[entries.Count];
        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);

        var tasks = new Task[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var index = i;
            var entry = entries[i];
            tasks[i] = Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    results[index] = await ResolveSingleAsync(entry, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var valid = new List<FileNodeDto>();
        var invalid = new List<InvalidPersistedPathDto>();
        foreach (var (node, invalidEntry) in results)
        {
            if (node is not null)
            {
                valid.Add(node);
            }
            else if (invalidEntry is not null)
            {
                invalid.Add(invalidEntry);
            }
        }

        return new ResolvePersistedPathsResult
        {
            Valid = valid,
            Invalid = invalid,
        };
    }

    private async Task<(FileNodeDto? Node, InvalidPersistedPathDto? Invalid)> ResolveSingleAsync(
        PersistedPathEntryDto entry,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(entry.VolumeId))
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "not_found",
                Message = "缺少存储卷标识。",
            });
        }

        var volumeId = entry.VolumeId.Trim();
        if (!_registry.TryGetProvider(volumeId, out var provider) || provider is null)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "volume_not_mounted",
                Message = $"存储卷 '{volumeId}' 当前未挂载。",
            });
        }

        StorageAddress address;
        try
        {
            address = provider.Category == StorageCategory.Nfs
                ? StorageAddress.CreatePosix(volumeId, entry.Path)
                : StorageAddress.Create(volumeId, entry.Path);
        }
        catch (Exception ex)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "not_found",
                Message = ex.Message,
            });
        }

        try
        {
            var node = await provider.GetNodeAsync(address.Path, cancellationToken).ConfigureAwait(false);
            return (node, null);
        }
        catch (StorageException ex) when (ex.ErrorCode is StorageErrorCode.PathNotFound or StorageErrorCode.VolumeNotFound)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "not_found",
                Message = ex.Message,
            });
        }
        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.VolumeNotMounted)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "volume_not_mounted",
                Message = ex.Message,
            });
        }
        catch (StorageException ex) when (ex.ErrorCode == StorageErrorCode.PermissionDenied)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "permission_denied",
                Message = ex.Message,
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (null, new InvalidPersistedPathDto
            {
                Entry = entry,
                Reason = "error",
                Message = ex.Message,
            });
        }
    }
}
