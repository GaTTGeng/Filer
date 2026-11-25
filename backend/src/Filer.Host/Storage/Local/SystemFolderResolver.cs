using System.Runtime.InteropServices;

namespace Filer.Host.Storage.Local;

public interface ISystemFolderPathProvider
{
    string? GetDesktopPath();
    string? GetDocumentsPath();
    string? GetDownloadsPath();
}

public interface ISystemFolderResolver
{
    IReadOnlyList<SystemFolderDto> GetSystemFolders();
}

public sealed class EnvironmentSystemFolderPathProvider : ISystemFolderPathProvider
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public string? GetDesktopPath() =>
        NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

    public string? GetDocumentsPath() =>
        NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

    public string? GetDownloadsPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var knownFolder = TryGetWindowsKnownFolder(FolderIdDownloads);
            if (!string.IsNullOrWhiteSpace(knownFolder))
            {
                return knownFolder;
            }
        }

        var userProfile = NonEmptyOrNull(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return userProfile is null ? null : Path.Combine(userProfile, "Downloads");
    }

    private static string? TryGetWindowsKnownFolder(Guid folderId)
    {
        try
        {
            var hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out var pathPtr);
            if (hr != 0 || pathPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return NonEmptyOrNull(Marshal.PtrToStringUni(pathPtr));
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? NonEmptyOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);
}

public sealed class SystemFolderResolver : ISystemFolderResolver
{
    private readonly LocalVolumeManager _localVolumeManager;
    private readonly ISystemFolderPathProvider _pathProvider;
    private readonly Func<string, bool> _directoryExists;

    public SystemFolderResolver(
        LocalVolumeManager localVolumeManager,
        ISystemFolderPathProvider? pathProvider = null,
        Func<string, bool>? directoryExists = null)
    {
        _localVolumeManager = localVolumeManager ?? throw new ArgumentNullException(nameof(localVolumeManager));
        _pathProvider = pathProvider ?? new EnvironmentSystemFolderPathProvider();
        _directoryExists = directoryExists ?? Directory.Exists;
    }

    public IReadOnlyList<SystemFolderDto> GetSystemFolders()
    {
        var specs = new (string Key, string Name, Func<string?> ResolvePath)[]
        {
            ("desktop", "桌面", _pathProvider.GetDesktopPath),
            ("documents", "文稿", _pathProvider.GetDocumentsPath),
            ("downloads", "下载", _pathProvider.GetDownloadsPath),
        };

        var result = new List<SystemFolderDto>(specs.Length);
        foreach (var (key, name, resolvePath) in specs)
        {
            string? nativePath;
            try
            {
                nativePath = resolvePath();
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(nativePath))
            {
                continue;
            }

            if (!_localVolumeManager.TryResolveNativePath(nativePath, out var address) || address is null)
            {
                continue;
            }

            var exists = false;
            try
            {
                exists = _directoryExists(nativePath);
            }
            catch
            {
                exists = false;
            }

            result.Add(new SystemFolderDto
            {
                Key = key,
                Name = name,
                NativePath = nativePath,
                Address = address,
                NodeId = address.ToNodeId(),
                Exists = exists,
            });
        }

        return result;
    }
}
