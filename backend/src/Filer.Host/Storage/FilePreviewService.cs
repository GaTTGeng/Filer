using System.Text;
using Filer.Host.Server;

namespace Filer.Host.Storage;

/// <summary>
/// Provides safe, bounded QuickLook previews across registered <see cref="IStorageProvider"/> volumes:
/// bounded text/code reads with automatic encoding detection (UTF-8 / UTF-16 / GBK / GB18030),
/// and zero-copy loopback HTTP stream registration for images, video, and audio.
/// </summary>
public sealed class FilePreviewService
{
    public const int DefaultMaxTextBytes = 256 * 1024;
    public const int MinMaxTextBytes = 1024;
    public const int MaxAllowedTextBytes = 2 * 1024 * 1024;
    private const int BinarySniffSampleBytes = 8 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding StrictGbk;
    private static readonly Encoding StrictGb18030;

    static FilePreviewService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        StrictGbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        StrictGb18030 = Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private readonly StorageRegistry _storageRegistry;
    private readonly IStreamContentRegistry _streamRegistry;
    private readonly IThumbnailEncoder? _thumbnailEncoder;
    private readonly SemaphoreSlim _thumbnailSlots = new(2);

    public FilePreviewService(StorageRegistry storageRegistry, IStreamContentRegistry streamRegistry,
        IThumbnailEncoder? thumbnailEncoder = null)
    {
        _storageRegistry = storageRegistry ?? throw new ArgumentNullException(nameof(storageRegistry));
        _streamRegistry = streamRegistry ?? throw new ArgumentNullException(nameof(streamRegistry));
        _thumbnailEncoder = thumbnailEncoder;
    }

    private static bool AllowsAutomaticPreview(IStorageProvider provider) =>
        provider.Category is StorageCategory.Local or StorageCategory.Nfs &&
        provider is not Local.LocalStorageProvider { CurrentSnapshot.DriveType: LocalDriveType.Network };

    public async Task<ThumbnailDto?> GetThumbnailAsync(StorageAddress address, CancellationToken cancellationToken)
    {
        if (_thumbnailEncoder is null) return null;
        var provider = _storageRegistry.GetProvider(address.VolumeId);
        if (!AllowsAutomaticPreview(provider)) return null;
        var remote = provider.Category == StorageCategory.Nfs;
        var limit = (remote ? 2 : 8) * 1024 * 1024;
        await _thumbnailSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var node = await _storageRegistry.GetNodeAsync(address, cancellationToken).ConfigureAwait(false);
            if (node.Kind != FileKind.Image || node.IsSymlink == true || node.IsJunction == true ||
                node.SizeBytes <= 0 || node.SizeBytes > limit ||
                ResolveExtension(node) is not ("jpg" or "jpeg" or "png" or "gif" or "bmp" or "webp"))
                return null;

            var (buffer, length, truncated) = await ReadBoundedAsync(provider, address, (int)node.SizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (truncated || length != node.SizeBytes) return null;

            // WIC is synchronous: keep decoding off the WebView/UI thread.
            using var source = new MemoryStream(buffer, 0, length, writable: false);
            var result = await Task.Run(() => _thumbnailEncoder.Encode(source, 160, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return result is { Jpeg.Length: > 0 and <= 65536, Width: > 0, Height: > 0 } ? result : null;
        }
        finally
        {
            _thumbnailSlots.Release();
        }
    }

    public async Task<FilePreviewDto> GetPreviewAsync(
        StorageAddress address,
        int? maxTextBytes = null,
        CancellationToken cancellationToken = default,
        bool inline = false)
    {
        ArgumentNullException.ThrowIfNull(address);
        var provider = _storageRegistry.GetProvider(address.VolumeId);
        if (inline && !AllowsAutomaticPreview(provider))
            return new FilePreviewDto { Kind = FilePreviewKind.Unsupported };
        var normalized = provider.Category == StorageCategory.Nfs
            ? StorageAddress.CreatePosix(provider.VolumeId, address.Path)
            : StorageAddress.Create(provider.VolumeId, address.Path);
        var node = await _storageRegistry.GetNodeAsync(normalized, cancellationToken).ConfigureAwait(false);

        if (node.Kind == FileKind.Folder)
        {
            return new FilePreviewDto
            {
                Kind = FilePreviewKind.Unsupported,
                MimeType = "inode/directory",
                SizeBytes = 0,
                Reason = "文件夹不支持内容预览。",
            };
        }

        if (node.Kind == FileKind.Symlink || (inline && (node.IsSymlink == true || node.IsJunction == true)))
        {
            return new FilePreviewDto
            {
                Kind = FilePreviewKind.Unsupported,
                MimeType = "inode/symlink",
                SizeBytes = node.SizeBytes,
                Reason = string.IsNullOrWhiteSpace(node.SymlinkTarget)
                    ? "符号链接不支持直接预览。"
                    : $"符号链接指向 {node.SymlinkTarget}，可跳转至目标位置查看。",
            };
        }

        var ext = ResolveExtension(node);
        var (category, mimeType) = ClassifyPreviewTarget(node.Name, ext);
        if (inline && category == FilePreviewKind.Image &&
            (ext == "svg" || node.SizeBytes <= 0 ||
             node.SizeBytes > (provider.Category == StorageCategory.Nfs ? 8 : 16) * 1024 * 1024))
            return new FilePreviewDto { Kind = FilePreviewKind.Unsupported };

        if (category is FilePreviewKind.Image or FilePreviewKind.Video or FilePreviewKind.Audio)
        {
            Func<Stream, CancellationToken, Task>? copyToStream = provider is IStreamForwardStorageProvider streamForwarder
                ? (dest, ct) => streamForwarder.CopyToStreamAsync(normalized.Path, dest, ct)
                : null;

            var streamId = _streamRegistry.Register(new StreamContentDescriptor(
                ContentType: mimeType,
                Length: node.SizeBytes >= 0 ? node.SizeBytes : null,
                FileName: node.Name,
                OpenStreamAsync: ct => _storageRegistry.OpenReadAsync(normalized, ct),
                CopyToStreamAsync: copyToStream));

            return new FilePreviewDto
            {
                Kind = category,
                MimeType = mimeType,
                SizeBytes = node.SizeBytes,
                StreamId = streamId,
            };
        }

        if (category == FilePreviewKind.Unsupported)
        {
            return new FilePreviewDto
            {
                Kind = FilePreviewKind.Unsupported,
                MimeType = mimeType,
                SizeBytes = node.SizeBytes,
                Reason = provider.Category == StorageCategory.Local
                    ? "当前文件类型不支持内嵌预览，可使用系统默认程序打开。"
                    : "当前远程文件类型不支持内嵌预览。",
            };
        }

        var byteLimit = ClampTextLimit(maxTextBytes);
        if (inline) byteLimit = Math.Min(byteLimit, 8 * 1024);
        var (buffer, totalRead, truncated) = await ReadBoundedAsync(provider, normalized, byteLimit, cancellationToken)
            .ConfigureAwait(false);

        if (!TryDecodeText(buffer, totalRead, truncated, out var textContent, out var encodingName))
        {
            return new FilePreviewDto
            {
                Kind = FilePreviewKind.Unsupported,
                MimeType = "application/octet-stream",
                SizeBytes = node.SizeBytes,
                Reason = "检测到二进制内容，无法以文本方式预览。",
            };
        }

        return new FilePreviewDto
        {
            Kind = FilePreviewKind.Text,
            MimeType = mimeType,
            SizeBytes = node.SizeBytes,
            TextContent = textContent,
            Encoding = encodingName,
            Truncated = truncated,
            BytesRead = totalRead,
            Language = node.Language,
        };
    }

    public bool ReleasePreview(string streamId)
    {
        return _streamRegistry.Unregister(streamId);
    }

    private async Task<(byte[] Buffer, int BytesRead, bool Truncated)> ReadBoundedAsync(
        IStorageProvider provider,
        StorageAddress address,
        int byteLimit,
        CancellationToken cancellationToken)
    {
        if (provider is IBoundedReadStorageProvider boundedProvider)
        {
            return await boundedProvider.ReadBoundedAsync(address.Path, byteLimit, cancellationToken)
                .ConfigureAwait(false);
        }

        await using var stream = await _storageRegistry.OpenReadAsync(address, cancellationToken).ConfigureAwait(false);
        var buffer = new byte[byteLimit + 1];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        var truncated = totalRead > byteLimit;
        var effectiveLength = truncated ? byteLimit : totalRead;
        return (buffer, effectiveLength, truncated);
    }

    internal static bool TryDecodeText(
        byte[] buffer,
        int length,
        bool truncated,
        out string text,
        out string encodingName)
    {
        if (length == 0)
        {
            text = string.Empty;
            encodingName = "UTF-8";
            return true;
        }

        // 1. BOM detection (UTF-32 must be checked before UTF-16 LE).
        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            var payloadLen = truncated ? TrimTrailingIncompleteUtf8(buffer, 3, length - 3) : length - 3;
            text = Encoding.UTF8.GetString(buffer, 3, payloadLen);
            encodingName = "UTF-8 (BOM)";
            return true;
        }

        if (length >= 4 && buffer[0] == 0xFF && buffer[1] == 0xFE && buffer[2] == 0x00 && buffer[3] == 0x00)
        {
            var payloadLen = AlignDown(length - 4, 4);
            text = Encoding.UTF32.GetString(buffer, 4, payloadLen);
            encodingName = "UTF-32 LE";
            return true;
        }

        if (length >= 4 && buffer[0] == 0x00 && buffer[1] == 0x00 && buffer[2] == 0xFE && buffer[3] == 0xFF)
        {
            var payloadLen = AlignDown(length - 4, 4);
            var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: false);
            text = utf32Be.GetString(buffer, 4, payloadLen);
            encodingName = "UTF-32 BE";
            return true;
        }

        if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            var payloadLen = TrimTrailingIncompleteUtf16(buffer, 2, length - 2, truncated, bigEndian: false);
            text = Encoding.Unicode.GetString(buffer, 2, payloadLen);
            encodingName = "UTF-16 LE";
            return true;
        }

        if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
        {
            var payloadLen = TrimTrailingIncompleteUtf16(buffer, 2, length - 2, truncated, bigEndian: true);
            text = Encoding.BigEndianUnicode.GetString(buffer, 2, payloadLen);
            encodingName = "UTF-16 BE";
            return true;
        }

        // 2. Binary content sniffing (NUL bytes or excessive control characters).
        if (LooksBinary(buffer, length))
        {
            text = string.Empty;
            encodingName = string.Empty;
            return false;
        }

        // 3. Strict UTF-8 (trimming split trailing multi-byte sequence when truncated).
        var utf8Length = truncated ? TrimTrailingIncompleteUtf8(buffer, 0, length) : length;
        try
        {
            text = StrictUtf8.GetString(buffer, 0, utf8Length);
            encodingName = "UTF-8";
            return true;
        }
        catch (DecoderFallbackException)
        {
            // Continue to GBK / GB18030 detection.
        }

        // 4. Strict GBK (CP936), with 1-byte tail retry if truncated mid-character.
        if (TryDecodeStrictWithTailTrim(StrictGbk, buffer, length, maxTrim: truncated ? 1 : 0, out text))
        {
            encodingName = "GBK";
            return true;
        }

        // 5. Strict GB18030 (CP54936), with up to 3-byte tail retry if truncated mid-character.
        if (TryDecodeStrictWithTailTrim(StrictGb18030, buffer, length, maxTrim: truncated ? 3 : 0, out text))
        {
            encodingName = "GB18030";
            return true;
        }

        // 6. Lossy UTF-8 fallback for rare single-byte legacy encodings.
        text = Encoding.UTF8.GetString(buffer, 0, length);
        encodingName = "UTF-8 (兼容)";
        return true;
    }

    private static bool TryDecodeStrictWithTailTrim(
        Encoding encoding,
        byte[] buffer,
        int length,
        int maxTrim,
        out string decoded)
    {
        for (var trim = 0; trim <= maxTrim && length - trim > 0; trim++)
        {
            try
            {
                decoded = encoding.GetString(buffer, 0, length - trim);
                return true;
            }
            catch (DecoderFallbackException)
            {
                // Try trimming a trailing incomplete multi-byte sequence when truncated.
            }
        }

        decoded = string.Empty;
        return false;
    }

    private static bool LooksBinary(byte[] buffer, int length)
    {
        var sampleSize = Math.Min(length, BinarySniffSampleBytes);
        var controlCount = 0;

        for (var i = 0; i < sampleSize; i++)
        {
            var b = buffer[i];
            if (b == 0x00)
            {
                return true;
            }

            if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B))
            {
                controlCount++;
            }
        }

        return sampleSize > 0 && controlCount * 10 > sampleSize;
    }

    private static int TrimTrailingIncompleteUtf8(byte[] buffer, int offset, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        var end = offset + length;
        var scanLimit = Math.Min(3, length);
        for (var back = 1; back <= scanLimit; back++)
        {
            var b = buffer[end - back];
            if ((b & 0x80) == 0)
            {
                // ASCII byte: previous sequence is complete.
                return length;
            }

            if ((b & 0xC0) == 0xC0)
            {
                // Found a UTF-8 lead byte; check expected sequence length.
                var expectedLength = b switch
                {
                    >= 0xF0 => 4,
                    >= 0xE0 => 3,
                    >= 0xC0 => 2,
                    _ => 1,
                };

                return back < expectedLength ? length - back : length;
            }
        }

        return length;
    }

    private static int TrimTrailingIncompleteUtf16(
        byte[] buffer,
        int offset,
        int length,
        bool truncated,
        bool bigEndian)
    {
        var aligned = AlignDown(length, 2);
        if (!truncated || aligned < 2)
        {
            return aligned;
        }

        var lastPos = offset + aligned - 2;
        var lastCodeUnit = bigEndian
            ? (ushort)((buffer[lastPos] << 8) | buffer[lastPos + 1])
            : (ushort)(buffer[lastPos] | (buffer[lastPos + 1] << 8));

        // Trim an unpaired trailing high surrogate (U+D800..U+DBFF) split at the truncation boundary.
        if (lastCodeUnit is >= 0xD800 and <= 0xDBFF)
        {
            return aligned - 2;
        }

        return aligned;
    }

    private static int AlignDown(int value, int alignment) =>
        value <= 0 ? 0 : value - (value % alignment);

    private static int ClampTextLimit(int? requested)
    {
        if (!requested.HasValue)
        {
            return DefaultMaxTextBytes;
        }

        return Math.Clamp(requested.Value, MinMaxTextBytes, MaxAllowedTextBytes);
    }

    private static string? ResolveExtension(FileNodeDto node)
    {
        if (!string.IsNullOrWhiteSpace(node.Extension))
        {
            return node.Extension.TrimStart('.').ToLowerInvariant();
        }

        var ext = Path.GetExtension(node.Name).TrimStart('.').ToLowerInvariant();
        return string.IsNullOrEmpty(ext) ? null : ext;
    }

    internal static (FilePreviewKind Kind, string MimeType) ClassifyPreviewTarget(string name, string? ext)
    {
        // Images streamed over loopback HTTP
        var imageMime = ext switch
        {
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif" => "image/gif",
            "webp" => "image/webp",
            "svg" => "image/svg+xml",
            "bmp" => "image/bmp",
            "ico" => "image/x-icon",
            "avif" => "image/avif",
            _ => null,
        };
        if (imageMime is not null)
        {
            return (FilePreviewKind.Image, imageMime);
        }

        // Videos streamed with Range support
        var videoMime = ext switch
        {
            "mp4" or "m4v" => "video/mp4",
            "webm" => "video/webm",
            "mov" => "video/quicktime",
            "ogv" => "video/ogg",
            _ => null,
        };
        if (videoMime is not null)
        {
            return (FilePreviewKind.Video, videoMime);
        }

        // Audio streamed with Range support
        var audioMime = ext switch
        {
            "mp3" => "audio/mpeg",
            "wav" => "audio/wav",
            "ogg" or "opus" => "audio/ogg",
            "flac" => "audio/flac",
            "m4a" => "audio/mp4",
            "aac" => "audio/aac",
            _ => null,
        };
        if (audioMime is not null)
        {
            return (FilePreviewKind.Audio, audioMime);
        }

        // Known binary / Office / archive formats that should not be text-previewed
        var unsupportedMime = ext switch
        {
            "pdf" => "application/pdf",
            "doc" => "application/msword",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "xls" => "application/vnd.ms-excel",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "ppt" => "application/vnd.ms-powerpoint",
            "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            "zip" or "nupkg" => "application/zip",
            "rar" => "application/vnd.rar",
            "7z" => "application/x-7z-compressed",
            "tar" => "application/x-tar",
            "gz" or "tgz" => "application/gzip",
            "bz2" => "application/x-bzip2",
            "xz" => "application/x-xz",
            "zst" => "application/zstd",
            "exe" or "dll" or "msi" or "cab" or "iso" or "dmg" => "application/octet-stream",
            "psd" or "raw" or "heic" or "heif" or "tif" or "tiff" => "application/octet-stream",
            "mkv" or "avi" or "wmv" or "flv" or "mpeg" or "mpg" or "wma" or "aiff" => "application/octet-stream",
            "epub" or "odt" or "ods" or "odp" => "application/octet-stream",
            _ => null,
        };
        if (unsupportedMime is not null)
        {
            return (FilePreviewKind.Unsupported, unsupportedMime);
        }

        // Text / code / config (including unknown extensions that pass binary sniffing)
        var textMime = ext switch
        {
            "json" or "jsonc" => "application/json",
            "xml" or "xaml" or "csproj" or "props" or "targets" => "application/xml",
            "html" or "htm" => "text/html",
            "css" => "text/css",
            "md" or "markdown" => "text/markdown",
            "csv" => "text/csv",
            "tsv" => "text/tab-separated-values",
            _ => "text/plain",
        };
        return (FilePreviewKind.Text, textMime);
    }
}
