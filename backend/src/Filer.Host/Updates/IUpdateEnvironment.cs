using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Principal;
using Filer.Host.Bridge;
using Filer.Host.Config;

namespace Filer.Host.Updates;

public interface IUpdateEnvironment
{
    string CurrentVersion { get; }
    string UpdatesCacheDirectory { get; }
    UpdateInstallationInfo DetectInstallation();
    string? ManualUpdateReason(string version, string? installerPath = null);
    bool RestartInterrupted(string version);
    bool SupportsBackgroundUpdate(string installerPath) => false;
    void PrepareRestart(string installerPath, string version);
    bool IsTrial { get; }
    void ConfirmStartup();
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
    private readonly string _runningDirectory;
    private string? _trial = Environment.GetEnvironmentVariable(RestartLayout.TrialVariable);
    private readonly string _updatesCacheDirectory;
    private readonly string _currentVersion;
    private readonly Func<string, string?>? _registryScopeResolver;
    private readonly ILogger? _logger;

    public DefaultUpdateEnvironment(
        IWindowController? windowController = null,
        string? currentVersion = null,
        string? installDirectory = null,
        string? updatesCacheDirectory = null,
        Func<string, string?>? registryScopeResolver = null,
        ILogger? logger = null)
    {
        _windowController = windowController;
        _runningDirectory = string.IsNullOrWhiteSpace(installDirectory)
            ? AppContext.BaseDirectory
            : installDirectory;
        _installDirectory = RestartLayout.InstallationRoot(_runningDirectory);
        _updatesCacheDirectory = string.IsNullOrWhiteSpace(updatesCacheDirectory)
            ? Path.Combine(AppConfigStore.DefaultConfigDirectory, "updates")
            : updatesCacheDirectory;
        _currentVersion = !string.IsNullOrWhiteSpace(currentVersion)
            ? NormalizeVersionString(currentVersion)
            : ResolveCurrentAssemblyVersion();
        _registryScopeResolver = registryScopeResolver;
        _logger = logger;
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

    internal static bool IsRecovery(IEnumerable<string> args) =>
        args.Contains("--recovery", StringComparer.OrdinalIgnoreCase);

    private RestartLayout? SupportedLayout()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || IsRecovery(Environment.GetCommandLineArgs()) ||
            _installDirectory.StartsWith(@"\\", StringComparison.Ordinal) ||
            IsMachineInstallDirectory(_installDirectory) ||
            TryReadInstallScopeMetadata(_installDirectory) != UpdateInstallScopes.User ||
            TryDetectScopeFromRegistry(_installDirectory) != UpdateInstallScopes.User)
            return null;

        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return null;
        var layout = new RestartLayout(_installDirectory);
        return layout.IsSupportedBase() ? layout : null;
    }

    internal bool HasMachineUpdater
    {
        get
        {
            try
            {
                return !IsRecovery(Environment.GetCommandLineArgs()) &&
                    MachineUpdateProtocol.IsManagedRoot(_installDirectory) &&
                    TryDetectScopeFromRegistry(_installDirectory) == UpdateInstallScopes.Machine &&
                    new RestartLayout(_installDirectory).IsSupportedBase();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }

    internal async Task<MachineUpdateReply> MachineStatusAsync(bool preview, CancellationToken ct)
    {
        try { return await new MachineUpdateClient(_logger).CallAsync(new("status", Channel: preview ? "preview" : "stable"), ct: ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new("unavailable"); }
    }

    public string? ManualUpdateReason(string version, string? installerPath = null)
    {
        try
        {
            if (DetectInstallation().InstallScope == UpdateInstallScopes.Machine)
            {
                if (HasMachineUpdater && _windowController is IRestartUpdateHost &&
                    RestartLayout.ValidVersion(version) &&
                    (installerPath is null || SupportsPackage(installerPath, version)))
                    return null;
                return "当前系统安装未启用签名更新服务。请使用可信的安装包，按原范围手动更新。";
            }
            if (_windowController is not IRestartUpdateHost || SupportedLayout() is null)
                return "仅非管理员运行的新版当前用户安装支持重启更新；请下载安装包，按原安装范围手动更新。";
            if (!RestartLayout.ValidVersion(version) ||
                (installerPath is not null && !SupportsPackage(installerPath, version)))
                return "此安装包不支持隔离更新，请按原安装范围手动安装。";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return "无法确认安装范围或更新包格式，请手动更新。";
        }
    }

    private static bool SupportsPackage(string package, string version)
    {
        var info = FileVersionInfo.GetVersionInfo(package);
        return Path.GetFileName(package) == $"Filer-{version}-win-x64-setup.exe" &&
            HasInstallerIdentity(info.FileDescription, info.ProductVersion, version);
    }

    // Inno Setup 6.7 fills fixed-width version resource strings with trailing ASCII spaces.
    internal static bool HasInstallerIdentity(string? description, string? productVersion, string expectedVersion) =>
        description?.TrimEnd(' ') == RestartLayout.Protocol && productVersion?.TrimEnd(' ') == expectedVersion;

    public bool SupportsBackgroundUpdate(string installerPath)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(installerPath).OriginalFilename?.TrimEnd(' ') ==
                "Filer-setup-background-update-v1.exe";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public bool RestartInterrupted(string version) => new RestartLayout(_installDirectory).InterruptedVersion == version;

    public void PrepareRestart(string installerPath, string version)
    {
        if (ManualUpdateReason(version, installerPath) is { } reason)
            throw new InvalidOperationException(reason);
        var transaction = new RestartTransaction(new RestartLayout(_installDirectory), installerPath, version, machine: HasMachineUpdater, logger: _logger);
        try
        {
            ((IRestartUpdateHost)_windowController!).PrepareRestart(transaction);
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    public bool IsTrial => !string.IsNullOrEmpty(_trial);

    public void ConfirmStartup()
    {
        if (!IsTrial) return;
        if (HasMachineUpdater)
        {
            var machineLayout = new RestartLayout(_installDirectory);
            var slot = machineLayout.PendingSlot;
            if (slot is null || slot.Id != _trial || slot.Version != _currentVersion ||
                !string.Equals(machineLayout.SlotDirectory(slot),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(_runningDirectory)), StringComparison.OrdinalIgnoreCase) ||
                new MachineUpdateClient(_logger).CallAsync(new("confirm", _currentVersion, slot.Id))
                    .GetAwaiter().GetResult().Result != "confirmed")
                throw new InvalidOperationException("系统级更新未能确认，原安装仍可使用。");
        }
        else
        {
            var layout = SupportedLayout();
            if (layout is null || !layout.Confirm(_runningDirectory, _currentVersion, _trial))
                throw new InvalidOperationException("更新未能确认，原安装仍可使用。");
        }
        _trial = null;
        Environment.SetEnvironmentVariable(RestartLayout.TrialVariable, null);
    }

    public bool TryStartActive(string[] args, bool allowRedirectFromSlot = false)
    {
        var running = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_runningDirectory));
        if (IsTrial || IsRecovery(args) || (!allowRedirectFromSlot &&
                !string.Equals(running, _installDirectory, StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            var layout = HasMachineUpdater ? new RestartLayout(_installDirectory) : SupportedLayout();
            if (layout?.ActiveExecutable() is not { } entry ||
                string.Equals(Path.GetDirectoryName(entry), running, StringComparison.OrdinalIgnoreCase)) return false;
            var start = RestartTransaction.StartInfo(entry);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start);
            // A bad runtime or damaged payload can fail before the UI is created.
            return child is not null && (!child.WaitForExit(1500) || child.ExitCode == 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false; // The original installed copy is always a usable fallback.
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

    public static string GetBootstrapExecutable(string runningDirectory) =>
        new RestartLayout(RestartLayout.InstallationRoot(runningDirectory)).Bootstrap;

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
