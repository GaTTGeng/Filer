using Filer.Host.Storage;

namespace Filer.Host.Config;

public static class AppConfigSchema
{
    public const int CurrentVersion = 1;
    public const int MaxRecentsCount = 24;
    public const int MaxFavoritesCount = 200;
    public const int MaxSavedTabsCount = 24;
}

public sealed record SidebarSectionCollapsedDto
{
    public bool Favorites { get; init; }
    public bool Local { get; init; }
    public bool Cloud { get; init; }
    public bool Nfs { get; init; }
}

public sealed record TrayPreferencesDto
{
    public bool ShowTrayIcon { get; init; } = true;
    public string CloseAction { get; init; } = "minimize_to_tray";
    public bool MinimizeToTrayOnMinimize { get; init; }
    public bool StartMinimizedToTray { get; init; }
    public bool LaunchAtStartup { get; init; }
    public string TrayClickAction { get; init; } = "toggle_window";
    public bool ShowTrayBalloonNotifications { get; init; } = true;
    public bool KeepMountsAliveInTray { get; init; } = true;
    public bool PromptOnFirstCloseAfterUpdate { get; init; } = true;
    public string? LastPromptedVersion { get; init; }

    internal static TrayPreferencesDto Merge(TrayPreferencesDto? current, TrayPreferencesPatchDto? patch)
    {
        current ??= new();
        var version = patch?.LastPromptedVersion ?? default;
        var versionText = version.ValueKind == System.Text.Json.JsonValueKind.String ? version.GetString() : null;
        var lastVersion = version.ValueKind == System.Text.Json.JsonValueKind.Null ? null
            : versionText is { Length: > 0 and <= 128 } ? versionText
            : current.LastPromptedVersion is { Length: > 0 and <= 128 } ? current.LastPromptedVersion : null;
        var close = patch?.CloseAction ?? current.CloseAction;
        var click = patch?.TrayClickAction ?? current.TrayClickAction;
        return current with
        {
            ShowTrayIcon = patch?.ShowTrayIcon ?? current.ShowTrayIcon,
            CloseAction = close is "ask" or "exit" or "minimize_to_tray" ? close : "minimize_to_tray",
            MinimizeToTrayOnMinimize = patch?.MinimizeToTrayOnMinimize ?? current.MinimizeToTrayOnMinimize,
            StartMinimizedToTray = patch?.StartMinimizedToTray ?? current.StartMinimizedToTray,
            LaunchAtStartup = patch?.LaunchAtStartup ?? current.LaunchAtStartup,
            TrayClickAction = click is "toggle_window" or "show_window" or "new_tab" ? click : "toggle_window",
            ShowTrayBalloonNotifications = patch?.ShowTrayBalloonNotifications ?? current.ShowTrayBalloonNotifications,
            KeepMountsAliveInTray = patch?.KeepMountsAliveInTray ?? current.KeepMountsAliveInTray,
            PromptOnFirstCloseAfterUpdate = patch?.PromptOnFirstCloseAfterUpdate ?? current.PromptOnFirstCloseAfterUpdate,
            LastPromptedVersion = lastVersion,
        };
    }
}

public sealed record TrayPreferencesPatchDto
{
    public bool? ShowTrayIcon { get; init; }
    public string? CloseAction { get; init; }
    public bool? MinimizeToTrayOnMinimize { get; init; }
    public bool? StartMinimizedToTray { get; init; }
    public bool? LaunchAtStartup { get; init; }
    public string? TrayClickAction { get; init; }
    public bool? ShowTrayBalloonNotifications { get; init; }
    public bool? KeepMountsAliveInTray { get; init; }
    public bool? PromptOnFirstCloseAfterUpdate { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public System.Text.Json.JsonElement LastPromptedVersion { get; init; }
}

public sealed record UiPreferencesDto
{
    public string ViewMode { get; init; } = "list";
    public string SortField { get; init; } = "name";
    public string SortDirection { get; init; } = "asc";
    public bool DarkMode { get; init; }
    // Absent until the first UI save: older WebViews kept glass and density locally.
    public string? AppearanceTheme { get; init; }
    public string? UiDensity { get; init; }
    public bool SidebarCollapsed { get; init; }
    public SidebarSectionCollapsedDto SidebarSections { get; init; } = new();
    public bool InspectorOpen { get; init; } = true;
    public bool ShowJunctions { get; init; }
    public bool ShowHiddenFiles { get; init; }
    public bool RestoreTabsOnStartup { get; init; } = true;
    public bool RememberWindowBounds { get; init; } = true;
    public TrayPreferencesDto Tray { get; init; } = new();
}

public sealed record UiPreferencesPatchDto
{
    public string? ViewMode { get; init; }
    public string? SortField { get; init; }
    public string? SortDirection { get; init; }
    public bool? DarkMode { get; init; }
    public string? AppearanceTheme { get; init; }
    public string? UiDensity { get; init; }
    public bool? SidebarCollapsed { get; init; }
    public SidebarSectionCollapsedDto? SidebarSections { get; init; }
    public bool? InspectorOpen { get; init; }
    public bool? ShowJunctions { get; init; }
    public bool? ShowHiddenFiles { get; init; }
    public bool? RestoreTabsOnStartup { get; init; }
    public bool? RememberWindowBounds { get; init; }
    public TrayPreferencesPatchDto? Tray { get; init; }
}

public sealed record SavedNfsMountDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public NfsMountConfigDto Config { get; init; } = new();
    public bool AutoMount { get; init; } = true;
    public string? CredentialKey { get; init; }
    public DateTimeOffset? LastMountedAtUtc { get; init; }
}

public sealed record SavedCloudMountDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public CloudMountConfigDto Config { get; init; } = new();
    public bool AutoMount { get; init; } = true;
    public string? CredentialKey { get; init; }
    public DateTimeOffset? LastMountedAtUtc { get; init; }
}

public sealed record PersistedPathEntryDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;
    public string? DisplayName { get; init; }
    public FileKind? Kind { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record PersistedTabDto
{
    public string Type { get; init; } = "recents";
    public string? VolumeId { get; init; }
    public string? Path { get; init; }
}

public sealed record SessionStateDto
{
    public IReadOnlyList<PersistedTabDto> Tabs { get; init; } = Array.Empty<PersistedTabDto>();
    public int ActiveTabIndex { get; init; }
}

public sealed record WindowBoundsDto
{
    public double Left { get; init; }
    public double Top { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public bool IsMaximized { get; init; }
}

/// <summary>
/// On-disk encrypted credential record stored inside config.json.
/// Plaintext secrets are never persisted directly.
/// </summary>
public sealed record ProtectedCredentialRecord
{
    public string Ciphertext { get; init; } = string.Empty;
    public string Scheme { get; init; } = string.Empty;
    public string? Label { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Non-sensitive metadata about a stored credential returned to the frontend.
/// </summary>
public sealed record CredentialSummaryDto
{
    public string Key { get; init; } = string.Empty;
    public string? Label { get; init; }
    public string Scheme { get; init; } = string.Empty;
    public DateTimeOffset UpdatedAtUtc { get; init; }
}

public sealed record UpdatePreferencesDto
{
    public bool AutoCheckOnStartup { get; init; } = true;
    public bool PreviewEnabled { get; init; }
    public DateTimeOffset? StableReturnAfterUtc { get; init; }
    public string? StableInstallTarget { get; init; }
    public DateTimeOffset? PreviewPublishedAtUtc { get; init; }
    public long PreviewReleaseId { get; init; }
    public DateTimeOffset? LastCheckedAtUtc { get; init; }
    public string? SkippedVersion { get; init; }
}

public sealed record UpdatePreferencesPatchDto
{
    public bool? AutoCheckOnStartup { get; init; }
    public bool? PreviewEnabled { get; init; }
    public DateTimeOffset? LastCheckedAtUtc { get; init; }
    public string? SkippedVersion { get; init; }
    public bool? ClearSkippedVersion { get; init; }
}

public sealed record CloudGatewayPreferencesDto
{
    public bool AutoStart { get; init; } = true;
    public int Port { get; init; } = 15244;
    public string? CustomBinaryPath { get; init; }
}

public sealed record CloudGatewayPreferencesPatchDto
{
    public bool? AutoStart { get; init; }
    public int? Port { get; init; }
    public string? CustomBinaryPath { get; init; }
    public bool? ClearCustomBinaryPath { get; init; }
}

/// <summary>
/// Root JSON document persisted at %LOCALAPPDATA%\Filer\config.json.
/// </summary>
public sealed record AppConfigDocument
{
    public int SchemaVersion { get; init; } = AppConfigSchema.CurrentVersion;
    public UiPreferencesDto Ui { get; init; } = new();
    public UpdatePreferencesDto Updates { get; init; } = new();
    public CloudGatewayPreferencesDto CloudGateway { get; init; } = new();
    public IReadOnlyList<SavedNfsMountDto> SavedNfsMounts { get; init; } = Array.Empty<SavedNfsMountDto>();
    public IReadOnlyList<SavedCloudMountDto> SavedCloudMounts { get; init; } = Array.Empty<SavedCloudMountDto>();
    public IReadOnlyList<PersistedPathEntryDto> Favorites { get; init; } = Array.Empty<PersistedPathEntryDto>();
    public IReadOnlyList<PersistedPathEntryDto> Recents { get; init; } = Array.Empty<PersistedPathEntryDto>();
    public SessionStateDto Session { get; init; } = new();
    public WindowBoundsDto? WindowBounds { get; init; }
    public Dictionary<string, ProtectedCredentialRecord> Credentials { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Sanitized configuration snapshot returned to callers and frontend via RPC.
/// </summary>
public sealed record AppConfigSnapshotDto
{
    public int SchemaVersion { get; init; } = AppConfigSchema.CurrentVersion;
    public UiPreferencesDto Ui { get; init; } = new();
    public UpdatePreferencesDto Updates { get; init; } = new();
    public CloudGatewayPreferencesDto CloudGateway { get; init; } = new();
    public IReadOnlyList<SavedNfsMountDto> SavedNfsMounts { get; init; } = Array.Empty<SavedNfsMountDto>();
    public IReadOnlyList<SavedCloudMountDto> SavedCloudMounts { get; init; } = Array.Empty<SavedCloudMountDto>();
    public IReadOnlyList<PersistedPathEntryDto> Favorites { get; init; } = Array.Empty<PersistedPathEntryDto>();
    public IReadOnlyList<PersistedPathEntryDto> Recents { get; init; } = Array.Empty<PersistedPathEntryDto>();
    public SessionStateDto Session { get; init; } = new();
    public WindowBoundsDto? WindowBounds { get; init; }
    public IReadOnlyList<CredentialSummaryDto> Credentials { get; init; } = Array.Empty<CredentialSummaryDto>();
    public bool RecoveredFromCorruption { get; init; }
    public string? BackupFilePath { get; init; }
    public string? WarningMessage { get; init; }
}

public sealed record InvalidPersistedPathDto
{
    public PersistedPathEntryDto Entry { get; init; } = new();
    public string Reason { get; init; } = "not_found";
    public string? Message { get; init; }
}

public sealed record ResolvePersistedPathsResult
{
    public IReadOnlyList<FileNodeDto> Valid { get; init; } = Array.Empty<FileNodeDto>();
    public IReadOnlyList<InvalidPersistedPathDto> Invalid { get; init; } = Array.Empty<InvalidPersistedPathDto>();
}
