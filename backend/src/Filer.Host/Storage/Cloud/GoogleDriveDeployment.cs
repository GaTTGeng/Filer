using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Filer.Host.Config;
using Microsoft.Win32.SafeHandles;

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

    internal static void CheckStorage(string dataDirectory, bool repairInheritedPermissions = false)
    {
        try
        {
            var data = new DirectoryInfo(dataDirectory);
            var config = new FileInfo(Path.Combine(dataDirectory, "config.json"));
            var db = new FileInfo(Path.Combine(dataDirectory, "data.db"));
            if (OperatingSystem.IsWindows() &&
                data.FullName.Equals(Path.Combine(AppConfigStore.DefaultConfigDirectory, "gateway", "data"),
                    StringComparison.OrdinalIgnoreCase) &&
                !HasEnvironmentOverrides() && IsOrdinary(data.Parent!.Parent!) &&
                IsOrdinary(data.Parent) && IsOrdinary(data) && IsOrdinary(config))
            {
                // Do not change ACLs for unsupported gateway configurations. Re-read
                // under the verified permissions before allowing a grant to proceed.
                bool ConfigIsSupported()
                {
                    using var settings = JsonDocument.Parse(File.ReadAllBytes(config.FullName));
                    return UsesPrivateDatabase(settings.RootElement, db.FullName);
                }
                if ((!repairInheritedPermissions || ConfigIsSupported()) &&
                    CheckManagedStoragePermissions(data, repairInheritedPermissions) && ConfigIsSupported())
                    return;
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

    // The production caller above pins this to the default user-local gateway.
    // Passing a DirectoryInfo here also allows isolated Windows filesystem tests.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool CheckManagedStoragePermissions(DirectoryInfo data, bool repairInheritedPermissions)
    {
        var gateway = data.Parent!;
        var appDirectory = gateway.Parent!;
        var files = new[] { "config.json", "data.db", "data.db-wal", "data.db-shm", "data.db-journal" }
            .Select(name => new FileInfo(Path.Combine(data.FullName, name))).ToArray();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        if (user is null || !IsOrdinary(appDirectory) || !IsOrdinary(gateway) || !IsOrdinary(data))
            return false;

        bool IncludeFile(FileInfo file)
        {
            if (file.Exists || file.Name is "config.json" or "data.db") return true;
            // Exists can return false on errors; only a genuinely absent sidecar is optional.
            try { _ = File.GetAttributes(file.FullName); return true; }
            catch (FileNotFoundException) { return false; }
        }

        var protectedItems = new FileSystemInfo[] { gateway, data }.Concat(files.Where(IncludeFile)).ToArray();
        if (protectedItems.Any(item => !IsOrdinary(item))) return false;
        if (protectedItems.All(item => IsPrivate(ReadAcl(item), user))) return true;
        if (!repairInheritedPermissions) return false;

        // Do not interpret explicit sharing as accidental inheritance or change an
        // unexpected owner. Directory ACL writes can propagate down the gateway tree.
        if (protectedItems.Any(item => !CanRepair(ReadAcl(item), user)) ||
            !HasOnlyLocalEntries(gateway))
            return false;

        // Repair directories, not database/config file ACLs. Existing inheriting
        // files pick up the corrected rules, as do newly created SQLite sidecars.
        foreach (var directory in new[] { gateway, data })
        {
            var acl = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (!CanRepair(acl, user)) return false;
            if (IsPrivate(acl, user)) continue;

            var inherited = Rules(acl).Where(rule => rule.IsInherited).ToArray();
            // Converting an inherited deny to an explicit deny can change its precedence.
            if (inherited.Any(rule => rule.AccessControlType == AccessControlType.Deny)) return false;
            var trustedInherited = inherited.Where(rule => IsTrusted(rule.IdentityReference, user));
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var rule in trustedInherited)
                acl.AddAccessRule(new FileSystemAccessRule(rule.IdentityReference, rule.FileSystemRights,
                    rule.InheritanceFlags, rule.PropagationFlags, rule.AccessControlType));
            if (!IsPrivate(acl, user)) return false;
            directory.SetAccessControl(acl);
        }

        return new FileSystemInfo[] { gateway, data }.Concat(files.Where(IncludeFile))
            .All(item => IsOrdinary(item) && IsPrivate(ReadAcl(item), user));
    }

    private static bool IsOrdinary(FileSystemInfo item)
    {
        item.Refresh();
        return item.Exists && !item.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasOnlyLocalEntries(DirectoryInfo directory)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            foreach (var child in current.EnumerateFileSystemInfos())
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (child is DirectoryInfo nested)
                {
                    pending.Push(nested);
                    continue;
                }

                // Do not propagate ACL changes to an inode shared outside the gateway.
                using var handle = File.OpenHandle(child.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                const int fileStandardInfo = 1;
                if (!GetFileInformationByHandleEx(handle, fileStandardInfo, out var info,
                        (uint)Marshal.SizeOf<FileStandardInfo>()) || info.NumberOfLinks != 1 || info.DeletePending != 0)
                    return false;
            }
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        out FileStandardInfo info, uint bufferSize);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileSystemSecurity ReadAcl(FileSystemInfo item)
    {
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
        return item is DirectoryInfo directory ? directory.GetAccessControl(sections) :
            ((FileInfo)item).GetAccessControl(sections);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsTrusted(IdentityReference? identity, SecurityIdentifier user) =>
        identity is SecurityIdentifier sid && (sid == user || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IEnumerable<FileSystemAccessRule> Rules(FileSystemSecurity acl) =>
        acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool CanRepair(FileSystemSecurity acl, SecurityIdentifier user) =>
        acl.AreAccessRulesCanonical && IsTrusted(acl.GetOwner(typeof(SecurityIdentifier)), user) &&
        Rules(acl).All(rule => rule.IsInherited || rule.AccessControlType != AccessControlType.Allow ||
            IsTrusted(rule.IdentityReference, user));

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsPrivate(FileSystemSecurity acl, SecurityIdentifier user)
    {
        var grants = Rules(acl).Where(rule => rule.AccessControlType == AccessControlType.Allow).ToArray();
        return IsTrusted(acl.GetOwner(typeof(SecurityIdentifier)), user) &&
            grants.Any(rule => !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)) &&
            grants.All(rule => IsTrusted(rule.IdentityReference, user));
    }
}
