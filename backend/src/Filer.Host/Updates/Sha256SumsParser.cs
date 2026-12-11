using System.Security.Cryptography;

namespace Filer.Host.Updates;

/// <summary>
/// Parses standard SHA256SUMS.txt manifests and verifies local file SHA256 digests.
/// </summary>
public static class Sha256SumsParser
{
    public static IReadOnlyDictionary<string, string> Parse(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content))
        {
            return map;
        }

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            // Format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
            var splitIndex = trimmed.IndexOfAny([' ', '\t']);
            if (splitIndex != 64)
            {
                continue;
            }

            var hash = trimmed[..64];
            if (!IsHexString(hash))
            {
                continue;
            }

            var filePart = trimmed[splitIndex..].TrimStart(' ', '\t');
            if (filePart.StartsWith('*'))
            {
                filePart = filePart[1..];
            }

            filePart = filePart.Trim();
            if (filePart.Length == 0)
            {
                continue;
            }

            var fileName = Path.GetFileName(filePart.Replace('\\', '/'));
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                map[fileName] = hash.ToLowerInvariant();
            }
        }

        return map;
    }

    public static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static bool IsHexString(string value)
    {
        foreach (var ch in value)
        {
            var isHex = (ch >= '0' && ch <= '9') ||
                        (ch >= 'a' && ch <= 'f') ||
                        (ch >= 'A' && ch <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
