using System.Security.Cryptography;
using System.Text;

namespace Filer.Host.Storage.Local;

public sealed record LocalDriveSnapshot
{
    public string VolumeId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string RootNativePath { get; init; } = string.Empty;
    public string? DriveLetter { get; init; }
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

    private readonly TimeSpan _perDriveTimeout;

    public SystemLocalDriveEnumerator(TimeSpan? perDriveTimeout = null)
    {
        var timeout = perDriveTimeout ?? DefaultPerDriveTimeout;
        _perDriveTimeout = timeout <= TimeSpan.Zero ? DefaultPerDriveTimeout : timeout;
    }

    public IReadOnlyList<LocalDriveSnapshot> GetDrives()
    {
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<LocalDriveSnapshot>();
        }

        var candidates = new List<(DriveInfo Drive, LocalDriveType MappedType)>(drives.Length);
        foreach (var drive in drives)
        {
            LocalDriveType? mappedType;
            try
            {
                mappedType = MapDriveType(drive.DriveType);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
            {
                continue;
            }

            if (mappedType.HasValue)
            {
                candidates.Add((drive, mappedType.Value));
            }
        }

        if (candidates.Count == 0)
        {
            return Array.Empty<LocalDriveSnapshot>();
        }

        // Probe candidate drives concurrently with a bounded timeout so a single slow or
        // disconnected network/removable drive cannot stall discovery for the entire machine.
        var probeTasks = new Task<LocalDriveSnapshot?>[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var (drive, mappedType) = candidates[i];
            probeTasks[i] = Task.Run(() => ProbeDrive(drive, mappedType));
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
        foreach (var task in probeTasks)
        {
            if (task.IsCompletedSuccessfully)
            {
                if (task.Result is not null)
                {
                    results.Add(task.Result);
                }
            }
            else if (!task.IsCompleted)
            {
                ObserveLaterFault(task);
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

        DriveInfo drive;
        LocalDriveType? mappedType;
        try
        {
            drive = new DriveInfo(rootNativePath);
            mappedType = MapDriveType(drive.DriveType);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
            return null;
        }

        if (!mappedType.HasValue)
        {
            return null;
        }

        var probeTask = Task.Run(() => ProbeDrive(drive, mappedType.Value));
        try
        {
            if (probeTask.Wait(_perDriveTimeout) && probeTask.IsCompletedSuccessfully && probeTask.Result is { } snapshot)
            {
                return snapshot with { VolumeId = volumeId };
            }
        }
        catch
        {
            return null;
        }

        if (!probeTask.IsCompleted)
        {
            ObserveLaterFault(probeTask);
        }

        return null;
    }

    private static LocalDriveSnapshot? ProbeDrive(DriveInfo drive, LocalDriveType mappedType)
    {
        try
        {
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
            var label = SafeGetString(() => drive.VolumeLabel);
            var format = SafeGetString(() => drive.DriveFormat);
            var driveLetter = LocalVolumeId.ExtractDriveLetter(rootPath)
                ?? LocalVolumeId.ExtractDriveLetter(drive.Name);

            return new LocalDriveSnapshot
            {
                VolumeId = LocalVolumeId.FromDriveRoot(rootPath),
                Name = drive.Name,
                RootNativePath = rootPath,
                DriveLetter = driveLetter,
                VolumeLabel = label,
                DriveType = mappedType,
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

    private static void ObserveLaterFault(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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
