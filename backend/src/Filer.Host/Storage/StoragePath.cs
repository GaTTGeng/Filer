using System.Text.Json.Serialization;

namespace Filer.Host.Storage;

public static class StoragePath
{
    public const string Root = "/";
    public const char Separator = '/';

    public static string ValidateVolumeId(string? volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                "Volume ID must not be null or empty.");
        }

        var trimmed = volumeId.Trim();
        if (trimmed.Contains('\0') ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':'))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                $"Volume ID '{volumeId}' contains invalid delimiter or control characters.",
                volumeId: volumeId);
        }

        return trimmed;
    }

    public static bool TryNormalize(string? path, out string normalized, out string? error) =>
        TryNormalizeCore(path, replaceBackslashes: true, out normalized, out error);

    public static bool TryNormalizePosix(string? path, out string normalized, out string? error) =>
        TryNormalizeCore(path, replaceBackslashes: false, out normalized, out error);

    private static bool TryNormalizeCore(
        string? path,
        bool replaceBackslashes,
        out string normalized,
        out string? error)
    {
        if (string.IsNullOrEmpty(path))
        {
            normalized = Root;
            error = null;
            return true;
        }

        if (path.Contains('\0'))
        {
            normalized = string.Empty;
            error = "Path must not contain null characters.";
            return false;
        }

        var unified = replaceBackslashes ? path.Replace('\\', Separator) : path;
        if (unified.Length == 0 || unified == Root)
        {
            normalized = Root;
            error = null;
            return true;
        }

        var rawSegments = unified.Split(Separator, StringSplitOptions.RemoveEmptyEntries);
        var resolved = new List<string>(rawSegments.Length);

        foreach (var segment in rawSegments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (resolved.Count == 0)
                {
                    normalized = string.Empty;
                    error = $"Path '{path}' attempts to traverse above the volume root.";
                    return false;
                }

                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }

            resolved.Add(segment);
        }

        normalized = resolved.Count == 0
            ? Root
            : Separator + string.Join(Separator, resolved);
        error = null;
        return true;
    }

    public static string Normalize(string? path, string? volumeId = null)
    {
        if (!TryNormalize(path, out var normalized, out var error))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                error ?? $"Path '{path}' is invalid.",
                volumeId: volumeId,
                path: path);
        }

        return normalized;
    }

    public static string NormalizePosix(string? path, string? volumeId = null)
    {
        if (!TryNormalizePosix(path, out var normalized, out var error))
        {
            throw new StorageException(
                StorageErrorCode.InvalidPath,
                error ?? $"Path '{path}' is invalid.",
                volumeId: volumeId,
                path: path);
        }

        return normalized;
    }

    public static bool IsRoot(string? path) =>
        string.Equals(Normalize(path), Root, StringComparison.Ordinal);

    public static bool IsRootPosix(string? path) =>
        string.Equals(NormalizePosix(path), Root, StringComparison.Ordinal);

    public static IReadOnlyList<string> GetSegments(string? path)
    {
        var normalized = Normalize(path);
        if (normalized == Root)
        {
            return Array.Empty<string>();
        }

        return normalized[1..].Split(Separator, StringSplitOptions.RemoveEmptyEntries);
    }

    public static string? GetParentPath(string? path)
    {
        var normalized = Normalize(path);
        if (normalized == Root)
        {
            return null;
        }

        var lastSlash = normalized.LastIndexOf(Separator);
        return lastSlash <= 0 ? Root : normalized[..lastSlash];
    }

    public static string? GetParentPathPosix(string? path)
    {
        var normalized = NormalizePosix(path);
        if (normalized == Root)
        {
            return null;
        }

        var lastSlash = normalized.LastIndexOf(Separator);
        return lastSlash <= 0 ? Root : normalized[..lastSlash];
    }

    public static string GetFileName(string? path)
    {
        var normalized = Normalize(path);
        if (normalized == Root)
        {
            return string.Empty;
        }

        var lastSlash = normalized.LastIndexOf(Separator);
        return lastSlash < 0 ? normalized : normalized[(lastSlash + 1)..];
    }

    public static string GetFileNamePosix(string? path)
    {
        var normalized = NormalizePosix(path);
        if (normalized == Root)
        {
            return string.Empty;
        }

        var lastSlash = normalized.LastIndexOf(Separator);
        return lastSlash < 0 ? normalized : normalized[(lastSlash + 1)..];
    }

    public static string Combine(string? basePath, params string[] segments)
    {
        var current = Normalize(basePath);
        if (segments is null || segments.Length == 0)
        {
            return current;
        }

        var combined = current;
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
            {
                continue;
            }

            var cleaned = segment.Replace('\\', Separator);
            combined = combined == Root
                ? Separator + cleaned.TrimStart(Separator)
                : combined + Separator + cleaned.TrimStart(Separator);
            combined = Normalize(combined);
        }

        return combined;
    }

    public static string CombinePosix(string? basePath, params string[] segments)
    {
        var current = NormalizePosix(basePath);
        if (segments is null || segments.Length == 0)
        {
            return current;
        }

        var combined = current;
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
            {
                continue;
            }

            var cleaned = segment.TrimStart(Separator);
            combined = combined == Root
                ? Separator + cleaned
                : combined + Separator + cleaned;
            combined = NormalizePosix(combined);
        }

        return combined;
    }

    public static string ToNativeRelativePath(string? virtualPath, char directorySeparator)
    {
        var normalized = Normalize(virtualPath);
        if (normalized == Root)
        {
            return string.Empty;
        }

        var relative = normalized[1..];
        return directorySeparator == Separator
            ? relative
            : relative.Replace(Separator, directorySeparator);
    }

    public static string FromNativeRelativePath(string? nativeRelativePath)
    {
        if (string.IsNullOrEmpty(nativeRelativePath))
        {
            return Root;
        }

        return Normalize(nativeRelativePath);
    }
}

public sealed record StorageAddress
{
    public string VolumeId { get; init; } = string.Empty;
    public string Path { get; init; } = StoragePath.Root;

    [JsonIgnore]
    public bool IsRoot => StoragePath.IsRoot(Path);

    [JsonIgnore]
    public string Name => StoragePath.GetFileName(Path);

    [JsonIgnore]
    public StorageAddress? Parent
    {
        get
        {
            var parentPath = StoragePath.GetParentPath(Path);
            return parentPath is null ? null : Create(VolumeId, parentPath);
        }
    }

    public static StorageAddress Create(string volumeId, string? path = StoragePath.Root)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        var normalizedPath = StoragePath.Normalize(path, validVolumeId);
        return new StorageAddress
        {
            VolumeId = validVolumeId,
            Path = normalizedPath,
        };
    }

    public static StorageAddress CreatePosix(string volumeId, string? path = StoragePath.Root)
    {
        var validVolumeId = StoragePath.ValidateVolumeId(volumeId);
        var normalizedPath = StoragePath.NormalizePosix(path, validVolumeId);
        return new StorageAddress
        {
            VolumeId = validVolumeId,
            Path = normalizedPath,
        };
    }

    public static StorageAddress Root(string volumeId) => Create(volumeId, StoragePath.Root);

    public StorageAddress Normalize() => Create(VolumeId, Path);

    public StorageAddress NormalizePosix() => CreatePosix(VolumeId, Path);

    public StorageAddress Combine(params string[] segments) =>
        Create(VolumeId, StoragePath.Combine(Path, segments));

    public string ToNodeId()
    {
        var normalized = Normalize();
        return $"{normalized.VolumeId}:{normalized.Path}";
    }

    public string ToPosixNodeId()
    {
        var normalized = NormalizePosix();
        return $"{normalized.VolumeId}:{normalized.Path}";
    }

    public static bool TryParseNodeId(string? nodeId, out StorageAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return false;
        }

        var separatorIndex = nodeId.IndexOf(':');
        if (separatorIndex <= 0)
        {
            return false;
        }

        var volumeId = nodeId[..separatorIndex];
        var rawPath = nodeId[(separatorIndex + 1)..];
        if (!StoragePath.TryNormalize(rawPath, out var normalizedPath, out _))
        {
            return false;
        }

        try
        {
            address = Create(volumeId, normalizedPath);
            return true;
        }
        catch (StorageException)
        {
            return false;
        }
    }
}
