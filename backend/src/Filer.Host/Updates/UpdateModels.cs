using Filer.Host.Config;

namespace Filer.Host.Updates;

public static class UpdateInstallKinds
{
    public const string Installed = "installed";
    public const string Portable = "portable";
}

public static class UpdateInstallScopes
{
    public const string User = "user";
    public const string Machine = "machine";
    public const string Portable = "portable";
}

public static class UpdateProgressPhases
{
    public const string Idle = "idle";
    public const string Downloading = "downloading";
    public const string Verifying = "verifying";
    public const string Ready = "ready";
    public const string Waiting = "waiting";
    public const string Installing = "installing";
    public const string Cancelled = "cancelled";
    public const string Error = "error";
}

public sealed record UpdateInstallationInfo(
    string InstallKind,
    string InstallScope,
    string InstallDirectory);

public sealed record UpdateAssetInfo
{
    public string Name { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string? Sha256 { get; init; }
}

public sealed record UpdateReleaseInfo
{
    public string TagName { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string HtmlUrl { get; init; } = string.Empty;
    public DateTimeOffset? PublishedAtUtc { get; init; }
    public long ReleaseId { get; init; }
    public string? CommitSha { get; init; }
    public UpdateAssetInfo? InstallerAsset { get; init; }
    public UpdateAssetInfo? PortableAsset { get; init; }
    public UpdateAssetInfo? ChecksumsAsset { get; init; }
}

public sealed record UpdateCheckResult
{
    public string? ManualUpdateReason { get; init; }
    public bool ApplyOnExitSupported { get; init; }
    public bool RestartInterrupted { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string InstallKind { get; init; } = UpdateInstallKinds.Portable;
    public string InstallScope { get; init; } = UpdateInstallScopes.Portable;
    public bool UpdateAvailable { get; init; }
    public bool IsSkipped { get; init; }
    public DateTimeOffset CheckedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public UpdateReleaseInfo? Release { get; init; }
    public string? DownloadedFilePath { get; init; }
    public string? Error { get; init; }
}

public sealed record UpdateDownloadProgressEvent
{
    public string Version { get; init; } = string.Empty;
    public string Phase { get; init; } = UpdateProgressPhases.Idle;
    public long BytesReceived { get; init; }
    public long? TotalBytes { get; init; }
    public double Percent { get; init; }
    public string? DownloadedFilePath { get; init; }
    public bool Sha256Verified { get; init; }
    public string? Message { get; init; }
}

public sealed record UpdateDownloadResult
{
    public string? ManualUpdateReason { get; init; }
    public bool ApplyOnExitSupported { get; init; }
    public string Version { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public bool Verified { get; init; }
}

public sealed record UpdateInstallResult
{
    public bool Launched { get; init; }
    public string InstallerPath { get; init; } = string.Empty;
    public string InstallScope { get; init; } = UpdateInstallScopes.User;
    public string? Message { get; init; }
}

public sealed record UpdateStatusSnapshot
{
    public string CurrentVersion { get; init; } = string.Empty;
    public string InstallKind { get; init; } = UpdateInstallKinds.Portable;
    public string InstallScope { get; init; } = UpdateInstallScopes.Portable;
    public UpdatePreferencesDto Preferences { get; init; } = new();
    public UpdateCheckResult? LastCheck { get; init; }
    public UpdateDownloadProgressEvent Progress { get; init; } = new();
}
