using System.Diagnostics;

namespace Filer.Host.Storage;

/// <summary>
/// Performs asynchronous breadth-first directory and volume search across registered
/// <see cref="IStorageProvider"/> instances with depth, result-count, and scan budgets
/// plus cooperative cancellation.
/// </summary>
public sealed class StorageSearchService
{
    public const int DefaultMaxResults = 120;
    public const int MaxAllowedResults = 500;
    public const int DefaultMaxDepth = 6;
    public const int MaxAllowedDepth = 16;
    public const int DefaultLocalDirectoryBudget = 1_500;
    public const int DefaultRemoteDirectoryBudget = 200;

    private readonly StorageRegistry _storageRegistry;

    public StorageSearchService(StorageRegistry storageRegistry)
    {
        ArgumentNullException.ThrowIfNull(storageRegistry);
        _storageRegistry = storageRegistry;
    }

    public async Task<StorageSearchResultDto> SearchAsync(
        StorageSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stopwatch = Stopwatch.StartNew();
        var trimmedQuery = request.Query?.Trim() ?? string.Empty;
        var hasVolumeScope = !string.IsNullOrWhiteSpace(request.VolumeId);
        var normalizedVolumeId = hasVolumeScope ? StoragePath.ValidateVolumeId(request.VolumeId!) : null;
        string? normalizedBasePath = null;

        if (hasVolumeScope)
        {
            var scopedProvider = _storageRegistry.GetProvider(normalizedVolumeId!);
            normalizedBasePath = scopedProvider.Category == StorageCategory.Nfs
                ? StoragePath.NormalizePosix(request.Path)
                : StoragePath.Normalize(request.Path);
        }

        if (string.IsNullOrEmpty(trimmedQuery))
        {
            return new StorageSearchResultDto
            {
                Query = string.Empty,
                VolumeId = normalizedVolumeId,
                BasePath = normalizedBasePath,
                Entries = Array.Empty<FileNodeDto>(),
                Truncated = false,
                ScannedDirectories = 0,
                DurationMs = stopwatch.ElapsedMilliseconds,
            };
        }

        var maxResults = Math.Clamp(request.MaxResults ?? DefaultMaxResults, 1, MaxAllowedResults);
        var maxDepth = Math.Clamp(request.MaxDepth ?? DefaultMaxDepth, 0, MaxAllowedDepth);
        var includeHidden = request.IncludeHidden ?? false;

        var listOptions = new ListDirectoryOptions
        {
            IncludeHidden = includeHidden,
            ResolveSymlinks = false,
        };

        var queue = new Queue<(IStorageProvider Provider, string Path, int Depth)>();
        var isSingleRootScoped = false;

        if (hasVolumeScope)
        {
            var provider = _storageRegistry.GetProvider(normalizedVolumeId!);
            queue.Enqueue((provider, normalizedBasePath!, 0));
            isSingleRootScoped = true;
        }
        else
        {
            foreach (var provider in _storageRegistry.GetProviders())
            {
                queue.Enqueue((provider, StoragePath.Root, 0));
            }
        }

        var results = new List<FileNodeDto>();
        var truncated = false;
        var scannedDirectories = 0;
        var attemptedDirectories = 0;

        var totalBudget = hasVolumeScope
            ? (queue.Peek().Provider.Category == StorageCategory.Local
                ? DefaultLocalDirectoryBudget
                : DefaultRemoteDirectoryBudget)
            : DefaultLocalDirectoryBudget;

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (results.Count >= maxResults)
            {
                truncated = true;
                break;
            }

            if (attemptedDirectories >= totalBudget)
            {
                truncated = true;
                break;
            }

            var (provider, currentPath, depth) = queue.Dequeue();
            var address = provider.Category == StorageCategory.Nfs
                ? StorageAddress.CreatePosix(provider.VolumeId, currentPath)
                : StorageAddress.Create(provider.VolumeId, currentPath);

            attemptedDirectories++;

            DirectoryListingDto listing;
            try
            {
                listing = await _storageRegistry
                    .ListDirectoryAsync(address, listOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (StorageException ex) when (
                !(isSingleRootScoped && depth == 0) &&
                ex.ErrorCode is StorageErrorCode.PermissionDenied
                    or StorageErrorCode.PathNotFound
                    or StorageErrorCode.NotADirectory
                    or StorageErrorCode.VolumeNotMounted
                    or StorageErrorCode.NetworkTimeout
                    or StorageErrorCode.NetworkUnreachable
                    or StorageErrorCode.IoError)
            {
                continue;
            }

            scannedDirectories++;

            foreach (var entry in listing.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!includeHidden && entry.IsHidden == true)
                {
                    continue;
                }

                if (MatchesQuery(entry, trimmedQuery))
                {
                    results.Add(entry);
                    if (results.Count >= maxResults)
                    {
                        truncated = true;
                        break;
                    }
                }

                var isTraversableDirectory =
                    entry.Kind == FileKind.Folder &&
                    entry.IsSymlink != true &&
                    entry.IsJunction != true;

                if (isTraversableDirectory && depth < maxDepth)
                {
                    queue.Enqueue((provider, entry.Path, depth + 1));
                }
            }

            if (truncated)
            {
                break;
            }
        }

        stopwatch.Stop();

        return new StorageSearchResultDto
        {
            Query = trimmedQuery,
            VolumeId = normalizedVolumeId,
            BasePath = normalizedBasePath,
            Entries = results,
            Truncated = truncated,
            ScannedDirectories = scannedDirectories,
            DurationMs = stopwatch.ElapsedMilliseconds,
        };
    }

    private static bool MatchesQuery(FileNodeDto entry, string query)
    {
        if (entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(entry.KindLabel) &&
            entry.KindLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
