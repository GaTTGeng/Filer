using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Filer.Host.Storage.Cloud;

namespace Filer.Host.Tests;

[SupportedOSPlatform("windows")]
public sealed class GoogleDriveGatewayPermissionsTests
{
    [WindowsFact]
    public void RepairsInheritedSharingWithoutChangingTheDatabaseOrParent()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        WithInheritedSharing((parent, data, shared) =>
        {
            var before = GetDacl(parent);
            File.WriteAllText(Path.Combine(data.FullName, "data.db-wal"), "existing sidecar");
            Assert.False(GoogleDriveDeployment.CheckManagedStoragePermissions(data, repairInheritedPermissions: false));
            Assert.True(GoogleDriveDeployment.CheckManagedStoragePermissions(data, repairInheritedPermissions: true));
            Assert.True(GoogleDriveDeployment.CheckManagedStoragePermissions(data, repairInheritedPermissions: false));
            Assert.Equal(before, GetDacl(parent));
            Assert.Equal("existing database", File.ReadAllText(Path.Combine(data.FullName, "data.db")));
            Assert.Equal("existing sidecar", File.ReadAllText(Path.Combine(data.FullName, "data.db-wal")));

            File.WriteAllText(Path.Combine(data.FullName, "data.db-shm"), "new sidecar");
            Assert.True(GoogleDriveDeployment.CheckManagedStoragePermissions(data, repairInheritedPermissions: false));
        });
    }

    [WindowsFact]
    public void ExplicitSharingIsNotRewritten()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        WithInheritedSharing((_, data, shared) =>
        {
            var file = new FileInfo(Path.Combine(data.FullName, "data.db"));
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(shared, FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(acl);
            var before = GetDacl(data.Parent!);

            Assert.False(GoogleDriveDeployment.CheckManagedStoragePermissions(data, repairInheritedPermissions: true));

            Assert.Equal(before, GetDacl(data.Parent!));
            Assert.Contains(file.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>(), rule => rule.IdentityReference.Equals(shared));
        });
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows filesystem ACLs.";
        }
    }

    [SupportedOSPlatform("windows")]
    private static string GetDacl(DirectoryInfo item) =>
        item.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

    [SupportedOSPlatform("windows")]
    private static void WithInheritedSharing(Action<DirectoryInfo, DirectoryInfo, SecurityIdentifier> test)
    {
        var parent = Directory.CreateTempSubdirectory("filer-gateway-acl-");
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User!;
            var shared = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(shared, FileSystemRights.Read,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            parent.SetAccessControl(acl);

            var data = Directory.CreateDirectory(Path.Combine(parent.FullName, "gateway", "data"));
            File.WriteAllText(Path.Combine(data.FullName, "config.json"), "{}");
            File.WriteAllText(Path.Combine(data.FullName, "data.db"), "existing database");
            test(parent, data, shared);
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }
}
