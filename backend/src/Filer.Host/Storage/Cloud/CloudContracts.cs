namespace Filer.Host.Storage.Cloud;

/// <summary>
/// Canonical identifiers for cloud storage providers.
/// Filer focuses on standard WebDAV with curated presets and in-app WebView2 login capture.
/// </summary>
public static class CloudProviderIds
{
    public const string WebDAV = "WebDAV";

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return WebDAV;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "webdav" or "dav" or "alist" or "openlist" or "jianguoyun" or "nextcloud" or "nas" => WebDAV,
            _ => raw.Trim(),
        };
    }

    public static string GetDisplayName(string? providerId) =>
        Normalize(providerId) switch
        {
            WebDAV => "WebDAV",
            var other => other,
        };
}

public sealed record CloudProviderDescriptorDto
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Supported { get; init; }
    public int Priority { get; init; }
    public IReadOnlyList<string> AuthModes { get; init; } = Array.Empty<string>();
    public string DefaultEndpoint { get; init; } = string.Empty;
    public string DefaultRoot { get; init; } = StoragePath.Root;
    public string Description { get; init; } = string.Empty;
}

/// <summary>
/// Curated WebDAV preset shown in the Cloud mount picker so users can select a service
/// and use either managed gateway authorization or direct WebDAV login.
/// </summary>
public sealed record WebDavPresetDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Badge { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string DefaultDisplayName { get; init; } = string.Empty;
    public string DefaultEndpoint { get; init; } = string.Empty;
    public string? EndpointPlaceholder { get; init; }
    public bool RequiresEndpointConfiguration { get; init; }
    public string DefaultRoot { get; init; } = StoragePath.Root;
    public string DefaultLoginUrl { get; init; } = string.Empty;
    public bool UsesBuiltInGateway { get; init; }
    public string? UnavailableReason { get; init; }
    public bool SupportsWebLogin { get; init; } = true;
    public string PreferredAuthMode { get; init; } = "web_login";
    public IReadOnlyList<string> CaptureCookieNames { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> CaptureTokenKeys { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Sensitive credential input supplied when mounting or testing a WebDAV connection.
/// Never logged or returned back to the frontend.
/// </summary>
public sealed record CloudCredentialsInputDto
{
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? BearerToken { get; init; }
    public string? CookieHeader { get; init; }
}

/// <summary>
/// Serialized and encrypted via <see cref="Filer.Host.Config.AppConfigStore.SetCredential"/> (DPAPI on Windows).
/// </summary>
public sealed record CloudCredentialPayload
{
    public string Provider { get; init; } = CloudProviderIds.WebDAV;
    public string? PresetId { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? BearerToken { get; init; }
    public string? CookieHeader { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record CloudMountRequest
{
    public string? VolumeId { get; init; }
    public string? DisplayName { get; init; }
    public CloudMountConfigDto Config { get; init; } = new();
    public CloudCredentialsInputDto? Credentials { get; init; }
    public string? CredentialKey { get; init; }
    public bool AutoMount { get; init; } = true;
}

public sealed record CloudTestConnectionRequest
{
    public CloudMountConfigDto Config { get; init; } = new();
    public CloudCredentialsInputDto? Credentials { get; init; }
    public string? CredentialKey { get; init; }
}

public sealed record CloudTestConnectionResult
{
    public bool Reachable { get; init; }
    public string Provider { get; init; } = CloudProviderIds.WebDAV;
    public string Endpoint { get; init; } = string.Empty;
    public string RootPath { get; init; } = StoragePath.Root;
    public string? ServerBanner { get; init; }
    public long TotalBytes { get; init; }
    public long UsedBytes { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Request to open an in-app WebView2 login window for a WebDAV gateway/cloud portal
/// and automatically capture session cookies or bearer/JWT tokens.
/// </summary>
public sealed record CloudWebLoginRequest
{
    public string? PresetId { get; init; }
    public string LoginUrl { get; init; } = string.Empty;
    public string? TargetEndpoint { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<string>? CaptureCookieNames { get; init; }
    public IReadOnlyList<string>? CaptureTokenKeys { get; init; }
    public string? CredentialKey { get; init; }
    public string? Label { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Uri? OAuthCallback { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<Uri>? OAuthIntermediateCallbacks { get; init; }

    // Only declared HTTPS callback endpoints may be promoted out of a login popup.
    public bool TryMatchOAuthCallback(string url, out bool isIntermediate)
    {
        isIntermediate = false;
        if (OAuthCallback is null ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var endpoint = uri.GetLeftPart(UriPartial.Path);
        if (string.Equals(endpoint, OAuthCallback.AbsoluteUri, StringComparison.Ordinal))
        {
            return true;
        }

        isIntermediate = OAuthIntermediateCallbacks?.Any(candidate =>
            string.Equals(endpoint, candidate.AbsoluteUri, StringComparison.Ordinal)) == true;
        return isIntermediate;
    }
}

/// <summary>
/// Raw capture result produced by the desktop <see cref="IWebLoginBroker"/> (kept internal to backend).
/// </summary>
public sealed record WebLoginCaptureOutput
{
    public bool Cancelled { get; init; }
    public string? FinalUrl { get; init; }
    public string? AccountHint { get; init; }
    public string? BearerToken { get; init; }
    public string? CookieHeader { get; init; }
    public int CookieCount { get; init; }
    public string? Message { get; init; }
}

/// <summary>
/// Sanitized result returned to the frontend after DPAPI-encrypting captured cookies/tokens.
/// Contains NO plaintext secrets.
/// </summary>
public sealed record CloudWebLoginResult
{
    public bool Captured { get; init; }
    public bool Cancelled { get; init; }
    public string? CredentialKey { get; init; }
    public string? AccountHint { get; init; }
    public bool HasBearerToken { get; init; }
    public bool HasCookie { get; init; }
    public int CookieCount { get; init; }
    public string? FinalUrl { get; init; }
    public string Message { get; init; } = string.Empty;
}

public sealed record CloudConnectionStateChangedEventDto
{
    public string VolumeId { get; init; } = string.Empty;
    public string Provider { get; init; } = string.Empty;
    public VolumeConnectionState State { get; init; }
    public string? Message { get; init; }
    public string? ErrorCode { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
