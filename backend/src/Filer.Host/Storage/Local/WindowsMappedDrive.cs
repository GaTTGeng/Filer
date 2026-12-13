using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Filer.Host.Storage.Local;

internal static class WindowsMappedDrive
{
    private const int ErrorMoreData = 234;
    private const int MaxPathChars = 32_768;

    internal delegate int ConnectionQuery(string localName, StringBuilder remoteName, ref int length);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);

    internal static string GetRemotePath(string driveLetter) =>
        OperatingSystem.IsWindows() ? GetRemotePath(driveLetter, WNetGetConnectionW) : string.Empty;

    internal static string GetRemotePath(string driveLetter, ConnectionQuery query)
    {
        var length = 260;
        var buffer = new StringBuilder(length);
        var status = query(driveLetter, buffer, ref length);
        if (status == ErrorMoreData && length > buffer.Capacity && length <= MaxPathChars)
        {
            buffer = new StringBuilder(length);
            status = query(driveLetter, buffer, ref length);
        }

        if (status != 0) return string.Empty;

        var unc = WindowsLongPath.StripExtendedPrefix(buffer.ToString()).TrimEnd('\\');
        return unc.StartsWith(@"\\", StringComparison.Ordinal) && unc.IndexOf('\\', 2) > 2
            ? unc
            : string.Empty;
    }

    internal static string GetCustomLabel(string remotePath)
    {
        if (!OperatingSystem.IsWindows()) return string.Empty;

        // MountPoints2 uses "##server#share" for a UNC target. Read only the
        // user's override; querying the Shell for a display name can touch the share.
        var keyName = remotePath.Replace('\\', '#');
        using var key = Registry.CurrentUser.OpenSubKey(
            $@"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2\{keyName}");
        return key?.GetValue("_LabelFromReg", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            as string ?? string.Empty;
    }
}
