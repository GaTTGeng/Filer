using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Filer.Host.Config;

namespace Filer.Host.Storage.Cloud;

/// <summary>Resolves the Google OAuth relay endpoint and validates local gateway isolation.</summary>
internal static class GoogleDriveDeployment
{
    internal static GoogleDriveAuthorization? Load(AppConfigStore store, string? relayOriginOverride = null)
    {
        var configured = relayOriginOverride ?? Environment.GetEnvironmentVariable("FILER_GOOGLE_OAUTH_URL");
        if (string.Equals(configured?.Trim(), "disabled", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var origin = string.IsNullOrWhiteSpace(configured)
            ? GoogleDriveAuthorization.DefaultRelayOrigin
            : GoogleDriveAuthorization.NormalizeRelayOrigin(configured);
        return origin is null ? null : new GoogleDriveAuthorization(store, origin);
    }

    internal static void CheckStorage(string dataDirectory)
    {
        try
        {
            var data = new DirectoryInfo(dataDirectory);
            var config = new FileInfo(Path.Combine(dataDirectory, "config.json"));
            var db = new FileInfo(Path.Combine(dataDirectory, "data.db"));
            if (OperatingSystem.IsWindows() &&
                data.FullName.Equals(Path.Combine(AppConfigStore.DefaultConfigDirectory, "gateway", "data"),
                    StringComparison.OrdinalIgnoreCase) &&
                IsPrivate(data.Parent!) && IsPrivate(data) && IsPrivate(config) && IsPrivate(db) &&
                !HasEnvironmentOverrides())
            {
                using var settings = JsonDocument.Parse(File.ReadAllBytes(config.FullName));
                if (UsesPrivateDatabase(settings.RootElement, db.FullName)) return;
            }
        }
        catch (Exception)
        {
            // Missing or unverifiable access controls disable only new Google Drive grants.
        }
        throw new StorageException(StorageErrorCode.PermissionDenied, "请确保内置网关使用当前 Windows 用户的私有本地数据库。");
    }

    internal static bool UsesPrivateDatabase(JsonElement settings, string expectedFile)
    {
        return settings.TryGetProperty("database", out var db) &&
               db.TryGetProperty("type", out var type) && type.GetString() == "sqlite3" &&
               db.TryGetProperty("db_file", out var file) &&
               string.Equals(file.GetString(), expectedFile, StringComparison.OrdinalIgnoreCase) &&
               settings.TryGetProperty("scheme", out var scheme) &&
               scheme.TryGetProperty("address", out var address) && address.GetString() == "127.0.0.1" &&
               (!settings.TryGetProperty("tls_insecure_skip_verify", out var insecure) ||
                insecure.ValueKind == JsonValueKind.False);
    }

    private static bool HasEnvironmentOverrides() =>
        new[] { "OPENLIST_DB_TYPE", "OPENLIST_DB_FILE", "OPENLIST_ADDR", "OPENLIST_TLS_INSECURE_SKIP_VERIFY" }
            .Any(key => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)));

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsPrivate(FileSystemInfo item)
    {
        if (!item.Exists || item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        FileSystemSecurity acl = item is DirectoryInfo directory
            ? directory.GetAccessControl()
            : ((FileInfo)item).GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        bool Trusted(SecurityIdentifier sid) => sid == identity.User ||
            sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

        var grants = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow &&
                           !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)).ToArray();
        return acl.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && Trusted(owner) &&
               grants.Length > 0 && grants.All(rule => Trusted((SecurityIdentifier)rule.IdentityReference));
    }
}
