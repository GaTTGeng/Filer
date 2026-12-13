using System.Security.Cryptography;
using System.Text;

namespace Filer.Host.Storage.Local;

public sealed record LocalDriveSnapshot
{
    public string VolumeId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string RootNativePath { get; init; } = string.Empty;
    public string? DriveLetter { get; init; }
    public string? RemotePath { get; init; }
    public string VolumeLabel { get; init; } = string.Empty;
    public LocalDriveType DriveType { get; init; } = LocalDriveType.Fixed;
    public string FileSystem { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long AvailableFreeBytes { get; init; }
    public bool IsReady { get; init; }
    public bool IsReadOnly { get; init; }

    public long UsedBytes => TotalBytes <= 0
        ? 0
        : Math.Clamp(TotalBytes - FreeBytes, 0, TotalBytes);
}

public interface ILocalDriveEnumerator
{
    event Action<LocalDriveSnapshot>? DriveProbeCompletedLate
    {
        add { }
        remove { }
    }

    IReadOnlyList<LocalDriveSnapshot> GetDrives();

    LocalDriveSnapshot? GetDrive(string volumeId, string rootNativePath)
    {
        foreach (var drive in GetDrives())
        {
            var id = string.IsNullOrWhiteSpace(drive.VolumeId)
                ? LocalVolumeId.FromDriveRoot(drive.RootNativePath)
                : drive.VolumeId;

            if (string.Equals(id, volumeId, StringComparison.Ordinal))
            {
                return drive with { VolumeId = volumeId };
            }
        }

        return null;
    }

    bool IsDriveStillEligible(string volumeId, string rootNativePath) => true;
}

public static class LocalVolumeId
{
    public static string FromDriveRoot(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        var trimmed = rootPath.Trim();
        var driveLetter = ExtractDriveLetter(trimmed);
        if (driveLetter is not null)
        {
            return $"vol-local-{char.ToLowerInvariant(driveLetter[0])}";
        }

        if (trimmed is "/" or "\\")
        {
            return "vol-local-root";
        }

        var normalized = trimmed.TrimEnd('/', '\\');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var shortHash = Convert.ToHexString(hash)[..8].ToLowerInvariant();
        return $"vol-local-{shortHash}";
    }

    public static string? ExtractDriveLetter(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var trimmed = rootPath.Trim();
        if (trimmed.Length >= 2 &&
            char.IsAsciiLetter(trimmed[0]) &&
            trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:";
        }

        return null;
    }
}

public sealed class SystemLocalDriveEnumerator : ILocalDriveEnumerator
{
    public static readonly TimeSpan DefaultPerDriveTimeout = TimeSpan.FromSeconds(2);

    internal sealed record DriveCandidate(string VolumeId, string RootNativePath, LocalDriveType DriveType);

    public event Action<LocalDriveSnapshot>? DriveProbeCompletedLate;

    private readonly TimeSpan _perDriveTimeout;
    private readonly Func<IReadOnlyList<DriveCandidate>> _candidateProvider;
    private readonly Func<string, string, DriveCandidate?> _singleCandidateResolver;
    private readonly Func<DriveCandidate, LocalDriveSnapshot?> _driveProber;
    private readonly object _probeLock = new();
    private readonly Dictionary<string, Task<LocalDriveSnapshot?>> _inFlightProbes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalDriveSnapshot> _lastKnownSnapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _timedOutVolumeIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeCandidateIds = new(StringComparer.Ordinal);
    private bool _hasCandidateSnapshot;

    public SystemLocalDriveEnumerator(TimeSpan? perDriveTimeout = null)
        : this(
            perDriveTimeout ?? DefaultPerDriveTimeout,
            GetOsDriveCandidates,
            ResolveOsDriveCandidate,
            ProbeOsDrive)
    {
    }

    internal SystemLocalDriveEnumerator(
        TimeSpan perDriveTimeout,
        Func<IReadOnlyList<DriveCandidate>> candidateProvider,
        Func<string, string, DriveCandidate?> singleCandidateResolver,
        Func<DriveCandidate, LocalDriveSnapshot?> driveProber)
    {
        _perDriveTimeout = perDriveTimeout <= TimeSpan.Zero ? DefaultPerDriveTimeout : perDriveTimeout;
        _candidateProvider = candidateProvider ?? throw new ArgumentNullException(nameof(candidateProvider));
        _singleCandidateResolver = singleCandidateResolver ?? throw new ArgumentNullException(nameof(singleCandidateResolver));
        _driveProber = driveProber ?? throw new ArgumentNullException(nameof(driveProber));
    }

    public IReadOnlyList<LocalDriveSnapshot> GetDrives()
    {
        IReadOnlyList<DriveCandidate> candidates;
        try
        {
            candidates = _candidateProvider();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<LocalDriveSnapshot>();
        }

        var candidateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            candidateIds.Add(candidate.VolumeId);
        }

        // Purge cached snapshots and pending late-notifications for drives confirmed absent from the OS drive table.
        lock (_probeLock)
        {
            _hasCandidateSnapshot = true;
            _activeCandidateIds.Clear();
            foreach (var id in candidateIds)
            {
                _activeCandidateIds.Add(id);
            }

            foreach (var knownId in _lastKnownSnapshots.Keys.ToArray())
            {
                if (!candidateIds.Contains(knownId))
                {
                    _lastKnownSnapshots.Remove(knownId);
                }
            }

            _timedOutVolumeIds.RemoveWhere(id => !candidateIds.Contains(id));
        }

        if (candidates.Count == 0)
        {
            return Array.Empty<LocalDriveSnapshot>();
        }

        // Probe candidate drives concurrently, reusing any still-running probe per volumeId so
        // a stalled drive never accumulates duplicate blocked workers.
        var probeEntries = new (DriveCandidate Candidate, Task<LocalDriveSnapshot?> Task)[candidates.Count];
        var probeTasks = new Task<LocalDriveSnapshot?>[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var task = GetOrStartProbeTask(candidate);
            probeEntries[i] = (candidate, task);
            probeTasks[i] = task;
        }

        try
        {
            Task.WhenAll(probeTasks).Wait(_perDriveTimeout);
        }
        catch
        {
            // Individual task states are inspected below.
        }

        var results = new List<LocalDriveSnapshot>(candidates.Count);
        foreach (var (candidate, task) in probeEntries)
        {
            if (task.IsCompletedSuccessfully)
            {
                if (task.Result is not null)
                {
                    results.Add(task.Result);
                }

                continue;
            }

            // Synchronize with ProbeDriveAndCache so a probe that completed right after the check
            // above is still captured, while a still-running probe preserves its cached snapshot
            // and registers for late-completion notification without any TOCTOU gap.
            lock (_probeLock)
            {
                var status = task.Status;
                if (status == TaskStatus.RanToCompletion)
                {
                    if (task.Result is not null)
                    {
                        results.Add(task.Result);
                    }
                }
                else if (status is not (TaskStatus.Faulted or TaskStatus.Canceled))
                {
                    if (_lastKnownSnapshots.TryGetValue(candidate.VolumeId, out var cached))
                    {
                        results.Add(cached);
                    }

                    _timedOutVolumeIds.Add(candidate.VolumeId);
                }
            }
        }

        return results
            .OrderBy(d => d.DriveLetter ?? d.RootNativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public LocalDriveSnapshot? GetDrive(string volumeId, string rootNativePath)
    {
        if (string.IsNullOrWhiteSpace(rootNativePath))
        {
            return null;
        }

        var candidate = _singleCandidateResolver(volumeId, rootNativePath);
        if (candidate is null)
        {
            lock (_probeLock)
            {
                _lastKnownSnapshots.Remove(volumeId);
                _timedOutVolumeIds.Remove(volumeId);
            }

            return null;
        }

        var probeTask = GetOrStartProbeTask(candidate);
        try
        {
            if (probeTask.Wait(_perDriveTimeout) && probeTask.IsCompletedSuccessfully)
            {
                return probeTask.Result is { } snapshot
                    ? snapshot with { VolumeId = volumeId }
                    : null;
            }
        }
        catch
        {
            return null;
        }

        // Probe is still running: keep the single underlying worker alive so its late result
        // updates _lastKnownSnapshots and notifies listeners, and return the cached snapshot for now.
        lock (_probeLock)
        {
            if (!probeTask.IsCompleted)
            {
                _timedOutVolumeIds.Add(volumeId);
            }

            return _lastKnownSnapshots.TryGetValue(volumeId, out var cached)
                ? cached with { VolumeId = volumeId }
                : null;
        }
    }

    public bool IsDriveStillEligible(string volumeId, string rootNativePath)
    {
        lock (_probeLock)
        {
            if (_hasCandidateSnapshot && !_activeCandidateIds.Contains(volumeId))
            {
                return false;
            }

            return _lastKnownSnapshots.ContainsKey(volumeId);
        }
    }

    private Task<LocalDriveSnapshot?> GetOrStartProbeTask(DriveCandidate candidate)
    {
        lock (_probeLock)
        {
            if (_inFlightProbes.TryGetValue(candidate.VolumeId, out var existing) && !existing.IsCompleted)
            {
                return existing;
            }

            var task = Task.Run(() => ProbeDriveAndCache(candidate));
            _inFlightProbes[candidate.VolumeId] = task;
            return task;
        }
    }

    private LocalDriveSnapshot? ProbeDriveAndCache(DriveCandidate candidate)
    {
        LocalDriveSnapshot? snapshot;
        try
        {
            snapshot = _driveProber(candidate);
        }
        catch
        {
            lock (_probeLock)
            {
                _timedOutVolumeIds.Remove(candidate.VolumeId);
            }

            return null;
        }

        LocalDriveSnapshot? lateNotification = null;
        lock (_probeLock)
        {
            if (_hasCandidateSnapshot && !_activeCandidateIds.Contains(candidate.VolumeId))
            {
                // Drive was confirmed removed by a newer discovery pass while this probe was running.
                _lastKnownSnapshots.Remove(candidate.VolumeId);
                _timedOutVolumeIds.Remove(candidate.VolumeId);
                return null;
            }

            if (snapshot is not null)
            {
                var normalized = snapshot with { VolumeId = candidate.VolumeId };
                _lastKnownSnapshots[candidate.VolumeId] = normalized;
                if (_timedOutVolumeIds.Remove(candidate.VolumeId))
                {
                    lateNotification = normalized;
                }

                snapshot = normalized;
            }
            else
            {
                _lastKnownSnapshots.Remove(candidate.VolumeId);
                _timedOutVolumeIds.Remove(candidate.VolumeId);
            }
        }

        if (lateNotification is not null)
        {
            try
            {
                DriveProbeCompletedLate?.Invoke(lateNotification);
            }
            catch
            {
                // Isolate subscriber exceptions so background probe completion never faults.
            }
        }

        return snapshot;
    }

    private static IReadOnlyList<DriveCandidate> GetOsDriveCandidates()
    {
        var drives = DriveInfo.GetDrives();
        var candidates = new List<DriveCandidate>(drives.Length);
        foreach (var drive in drives)
        {
            try
            {
                var mappedType = MapDriveType(drive.DriveType);
                if (!mappedType.HasValue)
                {
                    continue;
                }

                var rootPath = drive.RootDirectory.FullName;
                if (string.IsNullOrWhiteSpace(rootPath))
                {
                    continue;
                }

                var volumeId = LocalVolumeId.FromDriveRoot(rootPath);
                candidates.Add(new DriveCandidate(volumeId, rootPath, mappedType.Value));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
            {
                // Skip drives that fail basic root/type inspection.
            }
        }

        return candidates;
    }

    private static DriveCandidate? ResolveOsDriveCandidate(string volumeId, string rootNativePath)
    {
        try
        {
            var drive = new DriveInfo(rootNativePath);
            var mappedType = MapDriveType(drive.DriveType);
            if (!mappedType.HasValue)
            {
                return null;
            }

            var rootPath = drive.RootDirectory.FullName;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return null;
            }

            return new DriveCandidate(volumeId, rootPath, mappedType.Value);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            return null;
        }
    }

    private static LocalDriveSnapshot? ProbeOsDrive(DriveCandidate candidate)
    {
        try
        {
            var drive = new DriveInfo(candidate.RootNativePath);
            if (!drive.IsReady)
            {
                return null;
            }

            var rootPath = drive.RootDirectory.FullName;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return null;
            }

            // On non-Windows platforms, filter out pseudo/virtual mount points when enumerating.
            if (!OperatingSystem.IsWindows() && ShouldSkipUnixMount(rootPath, drive.DriveFormat))
            {
                return null;
            }

            var totalBytes = SafeGetLong(() => drive.TotalSize);
            var freeBytes = SafeGetLong(() => drive.TotalFreeSpace);
            var availableFreeBytes = SafeGetLong(() => drive.AvailableFreeSpace);
            var format = SafeGetString(() => drive.DriveFormat);
            var driveLetter = LocalVolumeId.ExtractDriveLetter(rootPath)
                ?? LocalVolumeId.ExtractDriveLetter(drive.Name);

            // Resolve a mapping only inside the time-bounded drive probe. Never use its
            // UNC target for local I/O, volume identity or the virtual root.
            var remotePath = candidate.DriveType == LocalDriveType.Network && driveLetter is not null
                ? SafeGetString(() => WindowsMappedDrive.GetRemotePath(driveLetter))
                : null;

            // A remote disk's physical label can be identical across multiple shares.
            // Prefer Explorer's per-user label, then let the formatter use the share name.
            var label = !string.IsNullOrEmpty(remotePath)
                ? SafeGetString(() => WindowsMappedDrive.GetCustomLabel(remotePath))
                : SafeGetString(() => drive.VolumeLabel);

            return new LocalDriveSnapshot
            {
                VolumeId = candidate.VolumeId,
                Name = drive.Name,
                RootNativePath = rootPath,
                DriveLetter = driveLetter,
                RemotePath = remotePath,
                VolumeLabel = label,
                DriveType = candidate.DriveType,
                FileSystem = format,
                TotalBytes = totalBytes,
                FreeBytes = freeBytes,
                AvailableFreeBytes = availableFreeBytes,
                IsReady = true,
                IsReadOnly = false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            // Skip drives that disconnect or fail readiness checks during enumeration.
            return null;
        }
    }

    internal static LocalDriveType? MapDriveType(DriveType driveType) => driveType switch
    {
        DriveType.Fixed => LocalDriveType.Fixed,
        DriveType.Removable => LocalDriveType.Removable,
        DriveType.Network => LocalDriveType.Network,
        _ => null,
    };

    private static bool ShouldSkipUnixMount(string rootPath, string? driveFormat)
    {
        if (rootPath == "/")
        {
            return false;
        }

        if (rootPath.StartsWith("/proc", StringComparison.Ordinal) ||
            rootPath.StartsWith("/sys", StringComparison.Ordinal) ||
            rootPath.StartsWith("/dev", StringComparison.Ordinal) ||
            rootPath.StartsWith("/run", StringComparison.Ordinal) ||
            rootPath.StartsWith("/snap", StringComparison.Ordinal))
        {
            return true;
        }

        return driveFormat is "tmpfs" or "devtmpfs" or "squashfs" or "overlay" or "proc" or "sysfs" or "cgroup2";
    }

    private static long SafeGetLong(Func<long> getter)
    {
        try
        {
            return Math.Max(0, getter());
        }
        catch
        {
            return 0;
        }
    }

    private static string SafeGetString(Func<string> getter)
    {
        try
        {
            return getter()?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
