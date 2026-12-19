using Filer.Host.Config;

namespace Filer.Host.Bridge;

public interface ITrayController
{
    bool HideToTray();
    WindowStateSnapshot ShowFromTray();
    void SyncConfig(TrayPreferencesDto preferences);
    void SyncMenu(TrayMenuSnapshot snapshot);
    bool ShowBalloon(TrayBalloonRequest request);
    bool SetAutoStart(bool enabled);
}

public sealed record TrayMenuSnapshot(
    string? AppVersion,
    bool WindowVisible,
    bool LaunchAtStartup,
    string? CloseAction,
    int ActiveTransferCount,
    IReadOnlyList<TrayVolumeSnapshot>? MountedRemoteVolumes,
    string? UpdateAvailableVersion);

public sealed record TrayVolumeSnapshot(string? Id, string? Name, string? Category, bool Mounted);
public sealed record TrayBalloonRequest(string? Title, string? Message, string? Tone);
public sealed record TrayAutoStartRequest(bool Enabled);
