namespace Filer.Host.Storage.Local;

public sealed record LocalVolumeRefreshResult(
    IReadOnlyList<string> AddedVolumeIds,
    IReadOnlyList<string> RemovedVolumeIds,
    IReadOnlyList<string> UpdatedVolumeIds)
{
    public bool HasChanges =>
        AddedVolumeIds.Count > 0 ||
        RemovedVolumeIds.Count > 0 ||
        UpdatedVolumeIds.Count > 0;
}

/// <summary>
/// Synchronizes OS-discovered local disk drives into <see cref="StorageRegistry"/> and supports
/// debounced refresh triggered by Windows <c>WM_DEVICECHANGE</c> notifications.
/// </summary>
public sealed class LocalVolumeManager : IDisposable
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(250);

    private readonly StorageRegistry _registry;
    private readonly ILocalDriveEnumerator _driveEnumerator;
    private readonly ILocalShellFileOperations _shellOperations;
    private readonly object _syncLock = new();
    private readonly Dictionary<string, LocalStorageProvider> _managedProviders = new(StringComparer.Ordinal);
    private Timer? _debounceTimer;
    private bool _disposed;

    public LocalVolumeManager(
        StorageRegistry registry,
        ILocalDriveEnumerator? driveEnumerator = null,
        ILocalShellFileOperations? shellOperations = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _driveEnumerator = driveEnumerator ?? new SystemLocalDriveEnumerator();
        _shellOperations = shellOperations ?? WindowsShellFileOperations.Instance;
        _driveEnumerator.DriveProbeCompletedLate += OnLateDriveProbeCompleted;
    }

    public LocalVolumeRefreshResult RefreshVolumes()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new LocalVolumeRefreshResult(
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    Array.Empty<string>());
            }

            var discovered = _driveEnumerator.GetDrives();
            var discoveredById = new Dictionary<string, LocalDriveSnapshot>(StringComparer.Ordinal);
            foreach (var drive in discovered)
            {
                if (!drive.IsReady || string.IsNullOrWhiteSpace(drive.RootNativePath) ||
                    string.Equals(drive.FileSystem, Nfs.ReadOnlyNfsDrive.FileSystemName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var volumeId = string.IsNullOrWhiteSpace(drive.VolumeId)
                    ? LocalVolumeId.FromDriveRoot(drive.RootNativePath)
                    : StoragePath.ValidateVolumeId(drive.VolumeId);

                discoveredById[volumeId] = drive with { VolumeId = volumeId };
            }

            var added = new List<string>();
            var removed = new List<string>();
            var updated = new List<string>();

            // Remove volumes that are no longer mounted/ready.
            var staleIds = _managedProviders.Keys
                .Where(id => !discoveredById.ContainsKey(id))
                .ToArray();

            foreach (var staleId in staleIds)
            {
                _managedProviders.Remove(staleId);
                if (_registry.Unregister(staleId))
                {
                    removed.Add(staleId);
                }
            }

            // Register newly discovered volumes or refresh existing ones.
            foreach (var (volumeId, snapshot) in discoveredById)
            {
                if (_managedProviders.TryGetValue(volumeId, out var existing))
                {
                    var previous = existing.CurrentSnapshot;
                    existing.UpdateSnapshot(snapshot);

                    if (HasVolumeMetadataChanged(previous, snapshot))
                    {
                        _registry.Register(existing, replaceExisting: true);
                        updated.Add(volumeId);
                    }
                }
                else
                {
                    var rootNativePath = snapshot.RootNativePath;
                    var provider = new LocalStorageProvider(
                        snapshot,
                        () => FindDriveSnapshot(volumeId, rootNativePath),
                        _shellOperations,
                        snapshotCacheTtl: LocalStorageProvider.DefaultSnapshotCacheTtl);

                    _managedProviders[volumeId] = provider;
                    _registry.Register(provider, replaceExisting: true);
                    added.Add(volumeId);
                }
            }

            return new LocalVolumeRefreshResult(added, removed, updated);
        }
    }

    public void ScheduleRefresh(TimeSpan? debounce = null)
    {
        var delay = debounce ?? DefaultDebounce;
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(OnDebounceTimerElapsed, null, delay, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _debounceTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public bool TryResolveNativePath(string? nativePath, out StorageAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(nativePath))
        {
            return false;
        }

        var providers = _registry
            .GetProviders(StorageCategory.Local)
            .OfType<LocalStorageProvider>()
            .ToArray();

        if (providers.Length == 0)
        {
            return false;
        }

        var normalizedInput = NormalizeNativePath(nativePath);
        LocalStorageProvider? bestMatch = null;
        string? bestNormalizedRoot = null;

        foreach (var provider in providers)
        {
            var normalizedRoot = NormalizeNativeRoot(provider.RootNativePath);
            var comparison = IsWindowsStylePath(normalizedRoot) || IsWindowsStylePath(normalizedInput)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (!IsPathUnderRoot(normalizedInput, normalizedRoot, comparison))
            {
                continue;
            }

            if (bestNormalizedRoot is null || normalizedRoot.Length > bestNormalizedRoot.Length)
            {
                bestMatch = provider;
                bestNormalizedRoot = normalizedRoot;
            }
        }

        if (bestMatch is null || bestNormalizedRoot is null)
        {
            return false;
        }

        var relative = ExtractRelativePath(normalizedInput, bestNormalizedRoot);
        var virtualPath = StoragePath.FromNativeRelativePath(relative);
        address = StorageAddress.Create(bestMatch.VolumeId, virtualPath);
        return true;
    }

    private LocalDriveSnapshot? FindDriveSnapshot(string volumeId, string rootNativePath)
    {
        return _driveEnumerator.GetDrive(volumeId, rootNativePath);
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        try
        {
            RefreshVolumes();
        }
        catch
        {
            // Swallow background device refresh exceptions so the host process never crashes.
        }
    }

    private static bool HasVolumeMetadataChanged(LocalDriveSnapshot previous, LocalDriveSnapshot current) =>
        !string.Equals(previous.VolumeLabel, current.VolumeLabel, StringComparison.Ordinal) ||
        !string.Equals(previous.RemotePath, current.RemotePath, StringComparison.Ordinal) ||
        !string.Equals(previous.FileSystem, current.FileSystem, StringComparison.Ordinal) ||
        previous.DriveType != current.DriveType ||
        previous.TotalBytes != current.TotalBytes ||
        previous.FreeBytes != current.FreeBytes ||
        previous.IsReady != current.IsReady ||
        previous.IsReadOnly != current.IsReadOnly;

    private static bool IsWindowsStylePath(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static string NormalizeNativePath(string path)
    {
        var trimmed = path.Trim();
        var unified = trimmed.Replace('\\', '/');
        if (unified.Length > 1 && unified.EndsWith('/') && !(unified.Length == 3 && unified[1] == ':'))
        {
            unified = unified.TrimEnd('/');
        }

        return unified;
    }

    private static string NormalizeNativeRoot(string rootPath)
    {
        var unified = rootPath.Trim().Replace('\\', '/');
        if (unified == "/")
        {
            return "/";
        }

        if (unified.Length == 2 && unified[1] == ':')
        {
            return unified + "/";
        }

        return unified.EndsWith('/') ? unified : unified + "/";
    }

    private static bool IsPathUnderRoot(string normalizedPath, string normalizedRoot, StringComparison comparison)
    {
        if (normalizedRoot == "/")
        {
            return normalizedPath.StartsWith("/", StringComparison.Ordinal);
        }

        var rootWithoutTrailingSlash = normalizedRoot.TrimEnd('/');
        if (string.Equals(normalizedPath, rootWithoutTrailingSlash, comparison) ||
            string.Equals(normalizedPath, normalizedRoot, comparison))
        {
            return true;
        }

        return normalizedPath.StartsWith(normalizedRoot, comparison);
    }

    private static string ExtractRelativePath(string normalizedPath, string normalizedRoot)
    {
        if (normalizedRoot == "/")
        {
            return normalizedPath.TrimStart('/');
        }

        if (normalizedPath.Length <= normalizedRoot.Length)
        {
            return string.Empty;
        }

        return normalizedPath[normalizedRoot.Length..];
    }

    private void OnLateDriveProbeCompleted(LocalDriveSnapshot snapshot)
    {
        if (snapshot is null || !snapshot.IsReady || string.IsNullOrWhiteSpace(snapshot.RootNativePath) ||
            string.Equals(snapshot.FileSystem, Nfs.ReadOnlyNfsDrive.FileSystemName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            var volumeId = string.IsNullOrWhiteSpace(snapshot.VolumeId)
                ? LocalVolumeId.FromDriveRoot(snapshot.RootNativePath)
                : StoragePath.ValidateVolumeId(snapshot.VolumeId);
            var normalized = snapshot with { VolumeId = volumeId };

            if (!_driveEnumerator.IsDriveStillEligible(volumeId, normalized.RootNativePath))
            {
                return;
            }

            if (_managedProviders.TryGetValue(volumeId, out var existing))
            {
                var previous = existing.CurrentSnapshot;
                existing.UpdateSnapshot(normalized);
                if (HasVolumeMetadataChanged(previous, normalized))
                {
                    _registry.Register(existing, replaceExisting: true);
                }
            }
            else
            {
                var rootNativePath = normalized.RootNativePath;
                var provider = new LocalStorageProvider(
                    normalized,
                    () => FindDriveSnapshot(volumeId, rootNativePath),
                    _shellOperations,
                    snapshotCacheTtl: LocalStorageProvider.DefaultSnapshotCacheTtl);

                _managedProviders[volumeId] = provider;
                _registry.Register(provider, replaceExisting: true);
            }
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _driveEnumerator.DriveProbeCompletedLate -= OnLateDriveProbeCompleted;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
