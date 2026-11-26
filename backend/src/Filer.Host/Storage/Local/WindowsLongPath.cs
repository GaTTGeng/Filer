namespace Filer.Host.Storage.Local;

/// <summary>
/// Helpers for Windows extended-length (<c>\\?\</c>) path formatting and local entry name validation.
/// </summary>
public static class WindowsLongPath
{
    public const string ExtendedPrefix = @"\\?\";
    public const string ExtendedUncPrefix = @"\\?\UNC\";
    public const string DevicePrefix = @"\\.\";
    public const int DefaultThreshold = 248;

    private static readonly char[] WindowsInvalidFileNameChars =
    [
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
    ];

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Converts a full native path into a Windows extended-length path (<c>\\?\</c>) when running on Windows
    /// and the path reaches or exceeds <paramref name="threshold"/> characters.
    /// </summary>
    public static string ToIoPath(string fullPath, int threshold = DefaultThreshold) =>
        ToExtendedPath(fullPath, OperatingSystem.IsWindows(), threshold);

    /// <summary>
    /// Platform-parameterized implementation of <see cref="ToIoPath"/> for deterministic cross-platform testing.
    /// </summary>
    public static string ToExtendedPath(string fullPath, bool isWindows, int threshold = DefaultThreshold)
    {
        if (string.IsNullOrEmpty(fullPath) || !isWindows)
        {
            return fullPath;
        }

        if (fullPath.StartsWith(ExtendedPrefix, StringComparison.Ordinal) ||
            fullPath.StartsWith(DevicePrefix, StringComparison.Ordinal))
        {
            return fullPath;
        }

        if (fullPath.Length < threshold)
        {
            return fullPath;
        }

        var normalized = fullPath.Replace('/', '\\');
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return ExtendedUncPrefix + normalized[2..];
        }

        if (normalized.Length >= 3 &&
            char.IsAsciiLetter(normalized[0]) &&
            normalized[1] == ':' &&
            normalized[2] == '\\')
        {
            return ExtendedPrefix + normalized;
        }

        return fullPath;
    }

    /// <summary>
    /// Removes Windows extended-length prefixes (<c>\\?\</c> or <c>\\?\UNC\</c>) for Shell APIs or UI display.
    /// </summary>
    public static string StripExtendedPrefix(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[ExtendedUncPrefix.Length..];
        }

        if (path.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            return path[ExtendedPrefix.Length..];
        }

        return path;
    }

    /// <summary>
    /// Validates a single file or directory name segment according to OS rules.
    /// </summary>
    public static void ValidateEntryName(
        string name,
        string? volumeId = null,
        string? virtualPath = null) =>
        ValidateEntryName(name, OperatingSystem.IsWindows(), volumeId, virtualPath);

    /// <summary>
    /// Platform-parameterized entry name validator for cross-platform testing.
    /// </summary>
    public static void ValidateEntryName(
        string name,
        bool isWindows,
        string? volumeId = null,
        string? virtualPath = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "文件或文件夹名称不能为空。",
                volumeId,
                virtualPath);
        }

        if (name is "." or "..")
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"名称 '{name}' 为系统保留路径段。",
                volumeId,
                virtualPath);
        }

        if (name.Contains('\0') || name.Contains('/') || name.Contains('\\'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"名称 '{name}' 包含非法路径分隔符或控制字符。",
                volumeId,
                virtualPath);
        }

        if (!isWindows)
        {
            return;
        }

        foreach (var ch in name)
        {
            if (ch < 0x20 || Array.IndexOf(WindowsInvalidFileNameChars, ch) >= 0)
            {
                throw new StorageException(
                    StorageErrorCode.InvalidPath,
                    $"名称 '{name}' 包含 Windows 不允许的字符。",
                    volumeId,
                    virtualPath);
            }
        }

        if (name.EndsWith(' ') || name.EndsWith('.'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"Windows 文件或文件夹名称不能以空格或句点结尾：'{name}'。",
                volumeId,
                virtualPath);
        }

        var stem = name;
        var dotIdx = name.IndexOf('.');
        if (dotIdx >= 0)
        {
            stem = name[..dotIdx];
        }

        if (WindowsReservedDeviceNames.Contains(stem))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"名称 '{name}' 为 Windows 系统保留设备名。",
                volumeId,
                virtualPath);
        }
    }
}
