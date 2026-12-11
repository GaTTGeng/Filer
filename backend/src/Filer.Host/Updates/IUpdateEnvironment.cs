using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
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
    private readonly IWindowController? _windowController;
    private readonly string _installDirectory;
    private readonly string _updatesCacheDirectory;
    private readonly string _currentVersion;

    public DefaultUpdateEnvironment(
        IWindowController? windowController = null,
        string? currentVersion = null,
        string? installDirectory = null,
        string? updatesCacheDirectory = null)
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

        var scope = IsMachineInstallDirectory(normalizedDir)
            ? UpdateInstallScopes.Machine
            : UpdateInstallScopes.User;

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
