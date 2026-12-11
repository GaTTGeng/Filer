namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Lifecycle state of the built-in local cloud WebDAV gateway (OpenList).
/// </summary>
public enum CloudGatewayState
{
    NotInstalled,
    Installing,
    Stopped,
    Starting,
    Running,
    Stopping,
    Error,
}

public static class CloudGatewayStateNames
{
    public static string ToWireString(CloudGatewayState state) => state switch
    {
        CloudGatewayState.NotInstalled => "not_installed",
        CloudGatewayState.Installing => "installing",
        CloudGatewayState.Stopped => "stopped",
        CloudGatewayState.Starting => "starting",
        CloudGatewayState.Running => "running",
        CloudGatewayState.Stopping => "stopping",
        CloudGatewayState.Error => "error",
        _ => "stopped",
    };
}

/// <summary>
/// Snapshot of the built-in cloud WebDAV gateway status returned via RPC and events.
/// Never contains plaintext credentials.
/// </summary>
public sealed record CloudGatewayStatusDto
{
    public string State { get; init; } = "not_installed";
    public bool Installed { get; init; }
    public bool Running { get; init; }
    public string EngineName { get; init; } = "OpenList";
    public string? Version { get; init; }
    public string? BinaryPath { get; init; }
    public string DataDirectory { get; init; } = string.Empty;
    public int Port { get; init; }
    public string Endpoint { get; init; } = string.Empty;
    public string WebUiUrl { get; init; } = string.Empty;
    public string ManagedCredentialKey { get; init; } = CloudWebDavGatewayService.ManagedCredentialKey;
    public bool AutoStart { get; init; } = true;
    public int? ProcessId { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Progress payload pushed while installing or preparing the built-in cloud WebDAV gateway binary.
/// </summary>
public sealed record CloudGatewayProgressEventDto
{
    public string Stage { get; init; } = "checking";
    public double? Percent { get; init; }
    public long DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record CloudGatewayEnsureRequest
{
    public bool AutoInstall { get; init; } = true;
}

public sealed record CloudGatewayOpenAdminResult
{
    public bool Opened { get; init; }
    public string Url { get; init; } = string.Empty;
    public string AdminUsername { get; init; } = CloudWebDavGatewayService.ManagedAdminUsername;
    public string? AdminPassword { get; init; }
    public CloudGatewayStatusDto Status { get; init; } = new();
}
