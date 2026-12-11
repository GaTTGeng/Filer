using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Filer.Host.Bridge;
using Filer.Host.Config;

namespace Filer.Host.Updates;

public interface IUpdateEnvironment
{
    string CurrentVersion { get; }
    string UpdatesCacheDirectory { get; }
    UpdateInstallationInfo DetectInstallation();
    void LaunchInstaller(string installerPath, string arguments, bool requireElevation);
    void OpenUrl(string url);
    void RequestAppShutdown();
}

public sealed class DefaultUpdateEnvironment : IUpdateEnvironment
{
    internal const string InstallScopeMetadataFileName = "install-scope.txt";
    private const string InnoUninstallSubKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8E9A7B2C-4D5F-4E1A-9B3C-6F2A1D8E5C70}_is1";
    private const string InnoUninstallWow64SubKey =
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{8E9A7B2C-4D5F-4E1A-9B3C-6F2A1D8E5C70}_is1";

    private readonly IWindowController? _windowController;
    private readonly string _installDirectory;
    private readonly string _updatesCacheDirectory;
    private readonly string _currentVersion;
    private readonly Func<string, string?>? _registryScopeResolver;

    public DefaultUpdateEnvironment(
        IWindowController? windowController = null,
        string? currentVersion = null,
        string? installDirectory = null,
        string? updatesCacheDirectory = null,
        Func<string, string?>? registryScopeResolver = null)
    {
        _windowController = windowController;
        _installDirectory = string.IsNullOrWhiteSpace(installDirectory)
            ? AppContext.BaseDirectory
            : installDirectory;
        _updatesCacheDirectory = string.IsNullOrWhiteSpace(updatesCacheDirectory)
            ? Path.Combine(AppConfigStore.DefaultConfigDirectory, "updates")
            : updatesCacheDirectory;
        _currentVersion = !string.IsNullOrWhiteSpace(currentVersion)
            ? NormalizeVersionString(currentVersion)
            : ResolveCurrentAssemblyVersion();
        _registryScopeResolver = registryScopeResolver;
    }

    public string CurrentVersion => _currentVersion;

    public string UpdatesCacheDirectory => _updatesCacheDirectory;

    public UpdateInstallationInfo DetectInstallation()
    {
        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_installDirectory));

        var hasUninstaller = false;
        try
        {
            if (Directory.Exists(normalizedDir))
            {
                hasUninstaller = Directory
                    .EnumerateFiles(normalizedDir, "unins*.exe", SearchOption.TopDirectoryOnly)
                    .Any();
            }
        }
        catch
        {
            hasUninstaller = false;
        }

        if (!hasUninstaller)
        {
            return new UpdateInstallationInfo(
                UpdateInstallKinds.Portable,
                UpdateInstallScopes.Portable,
                normalizedDir);
        }

        var scope = TryReadInstallScopeMetadata(normalizedDir)
            ?? TryDetectScopeFromRegistry(normalizedDir)
            ?? (IsMachineInstallDirectory(normalizedDir)
                ? UpdateInstallScopes.Machine
                : UpdateInstallScopes.User);

        return new UpdateInstallationInfo(
            UpdateInstallKinds.Installed,
            scope,
            normalizedDir);
    }

    public void LaunchInstaller(string installerPath, string arguments, bool requireElevation)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = arguments,
            UseShellExecute = true,
        };

        if (requireElevation && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            startInfo.Verb = "runas";
        }

        var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException($"无法启动安装程序：{installerPath}");
        }
    }

    public void OpenUrl(string url)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true,
        };
        Process.Start(startInfo);
    }

    public void RequestAppShutdown()
    {
        _windowController?.Close();
    }

    internal static string? TryReadInstallScopeMetadata(string normalizedDir)
    {
        try
        {
            var metadataPath = Path.Combine(normalizedDir, InstallScopeMetadataFileName);
            if (!File.Exists(metadataPath))
            {
                return null;
            }

            var value = File.ReadAllText(metadataPath).Trim();
            if (string.Equals(value, UpdateInstallScopes.Machine, StringComparison.OrdinalIgnoreCase))
            {
                return UpdateInstallScopes.Machine;
            }

            if (string.Equals(value, UpdateInstallScopes.User, StringComparison.OrdinalIgnoreCase))
            {
                return UpdateInstallScopes.User;
            }
        }
        catch
        {
            // Fall through to registry/heuristic detection.
        }

        return null;
    }

    private string? TryDetectScopeFromRegistry(string normalizedDir)
    {
        if (_registryScopeResolver is not null)
        {
            return _registryScopeResolver(normalizedDir);
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        // Check HKLM (all-users / machine scope) before HKCU (current-user scope).
        if (MatchesRegistryInstallLocation(HkeyLocalMachine, InnoUninstallSubKey, normalizedDir) ||
            MatchesRegistryInstallLocation(HkeyLocalMachine, InnoUninstallWow64SubKey, normalizedDir))
        {
            return UpdateInstallScopes.Machine;
        }

        if (MatchesRegistryInstallLocation(HkeyCurrentUser, InnoUninstallSubKey, normalizedDir) ||
            MatchesRegistryInstallLocation(HkeyCurrentUser, InnoUninstallWow64SubKey, normalizedDir))
        {
            return UpdateInstallScopes.User;
        }

        return null;
    }

    internal static bool IsMachineInstallDirectory(string normalizedDir)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        return IsUnderDirectory(normalizedDir, programFiles) ||
               IsUnderDirectory(normalizedDir, programFilesX86);
    }

    private static bool IsUnderDirectory(string candidatePath, string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return false;
        }

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (string.Equals(candidatePath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return candidatePath.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesRegistryInstallLocation(UIntPtr rootKey, string subKey, string normalizedDir)
    {
        var location = TryQueryWindowsRegistryString(rootKey, subKey, "InstallLocation");
        if (string.IsNullOrWhiteSpace(location))
        {
            return false;
        }

        try
        {
            var normalizedLocation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location.Trim()));
            return string.Equals(normalizedLocation, normalizedDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? TryQueryWindowsRegistryString(UIntPtr rootKey, string subKey, string valueName)
    {
        var openStatus = RegOpenKeyExW(rootKey, subKey, 0, KeyRead, out var hKey);
        if (openStatus != 0 || hKey == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            uint type = 0;
            uint byteLength = 0;
            var querySizeStatus = RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, null, ref byteLength);
            if (querySizeStatus != 0 || byteLength == 0 || (type != RegSz && type != RegExpandSz))
            {
                return null;
            }

            var buffer = new byte[byteLength];
            var queryDataStatus = RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, buffer, ref byteLength);
            if (queryDataStatus != 0)
            {
                return null;
            }

            return Encoding.Unicode.GetString(buffer, 0, (int)byteLength).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static readonly UIntPtr HkeyCurrentUser = new(0x80000001u);
    private static readonly UIntPtr HkeyLocalMachine = new(0x80000002u);
    private const uint KeyRead = 0x20019;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(
        UIntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        ref uint lpType,
        byte[]? lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr hKey);

    private static string ResolveCurrentAssemblyVersion()
    {
        var entryAssembly = Assembly.GetEntryAssembly() ?? typeof(DefaultUpdateEnvironment).Assembly;
        var informational = entryAssembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational) &&
            SemanticVersion.TryParse(informational, out var parsedInfo))
        {
            return parsedInfo.ToString();
        }

        var asmVersion = entryAssembly.GetName().Version;
        if (asmVersion is not null)
        {
            return $"{asmVersion.Major}.{asmVersion.Minor}.{Math.Max(0, asmVersion.Build)}";
        }

        return "1.0.0";
    }

    private static string NormalizeVersionString(string raw)
    {
        return SemanticVersion.TryParse(raw, out var parsed) ? parsed.ToString() : raw.Trim();
    }
}
