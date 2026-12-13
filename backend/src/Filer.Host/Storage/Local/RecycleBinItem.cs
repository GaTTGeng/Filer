namespace Filer.Host.Storage.Local;

/// <summary>Display metadata only. No physical recycle-bin path is exposed to the client.</summary>
public sealed record RecycleBinItemDto(
    string Id,
    string Name,
    string? OriginalPath,
    DateTimeOffset? DeletedAtUtc,
    long? SizeBytes,
    bool IsFolder,
    string? TypeName);

internal static class RecycleBinSelection
{
    internal static HashSet<string> Validate(IReadOnlyList<string>? ids)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        if (ids is null || ids.Count == 0 ||
            ids.Any(id => id is not { Length: 64 } || !id.All(char.IsAsciiHexDigit) || !unique.Add(id)))
        {
            throw new StorageException(StorageErrorCode.InvalidOperation, "回收站项目标识无效或重复，请刷新后重试。");
        }

        return unique;
    }

    internal static void CheckTargets(
        IReadOnlyList<RecycleBinItemDto> items,
        HashSet<string> requested,
        bool restore)
    {
        if (items.Count != requested.Count || !requested.SetEquals(items.Select(i => i.Id)))
        {
            throw new StorageException(StorageErrorCode.PathNotFound, "所选回收站项目已变化，请刷新后重新选择。");
        }

        if (!restore) return;
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var path = item.OriginalPath;
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
                !Directory.Exists(Path.GetDirectoryName(path)))
            {
                throw new StorageException(StorageErrorCode.PathNotFound,
                    $"无法访问「{item.Name}」的原目录，请先创建该目录或在系统回收站中还原。");
            }

            if (!destinations.Add(path) || Path.Exists(path))
            {
                throw new StorageException(StorageErrorCode.AlreadyExists,
                    $"原位置存在同名项目或所选项目目标重复：{path}。请先解决冲突或在系统回收站中还原。");
            }
        }
    }
}
