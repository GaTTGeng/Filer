using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Storage.Cloud;

internal sealed record WebDavResourceEntry
{
    public string Href { get; init; } = string.Empty;
    public string NormalizedRemotePath { get; init; } = StoragePath.Root;
    public string Name { get; init; } = string.Empty;
    public bool IsCollection { get; init; }
    public long SizeBytes { get; init; }
    public bool HasKnownSize { get; init; }
    public DateTimeOffset ModifiedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? Etag { get; init; }
    public string? ContentType { get; init; }
    public long? QuotaUsedBytes { get; init; }
    public long? QuotaAvailableBytes { get; init; }
}

/// <summary>
/// RFC 4918 WebDAV HTTP client supporting PROPFIND (Depth 0/1), GET (streaming + Range),
/// PUT (streaming), MKCOL, MOVE, COPY, DELETE, Basic/Bearer/Anonymous auth, and optional self-signed TLS.
/// Compatible with AList/OpenList, Jianguoyun, Nextcloud, OwnCloud, Synology/fnOS NAS, and Apache/Nginx DAV.
/// </summary>
internal sealed class WebDavClient : IDisposable
{
    private static readonly HttpMethod PropfindMethod = new("PROPFIND");
    private static readonly HttpMethod MkcolMethod = new("MKCOL");
    private static readonly HttpMethod MoveMethod = new("MOVE");
    private static readonly HttpMethod CopyMethod = new("COPY");

    private const string PropfindRequestBody =
        """
        <?xml version="1.0" encoding="utf-8"?>
        <D:propfind xmlns:D="DAV:">
          <D:prop>
            <D:displayname/>
            <D:resourcetype/>
            <D:getcontentlength/>
            <D:getlastmodified/>
            <D:creationdate/>
            <D:getetag/>
            <D:getcontenttype/>
            <D:quota-used-bytes/>
            <D:quota-available-bytes/>
          </D:prop>
        </D:propfind>
        """;

    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultMetadataTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _httpClient;
    private readonly ILogger _logger;
    private readonly string _provider;
    private readonly bool _ownsHttpClient;
    private readonly Uri _baseUri;
    private readonly string _basePathPrefix;
    private readonly string _volumeId;
    private readonly AuthenticationHeaderValue? _authHeader;
    private readonly string? _cookieHeader;
    private readonly string? _googleUploadGrant;
    private bool _disposed;

    private bool IsManaged => _provider == "gateway";

    public Uri BaseUri => _baseUri;

    public WebDavClient(
        string volumeId,
        CloudMountConfigDto config,
        CloudCredentialPayload credentials,
        HttpClient? httpClient = null,
        ILogger<WebDavClient>? logger = null,
        string? googleUploadGrant = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(credentials);

        _logger = logger ?? NullLogger<WebDavClient>.Instance;
        _provider = credentials.PresetId == "builtin-gateway" ? "gateway" : "webdav";
        _volumeId = volumeId;
        _baseUri = ValidateAndNormalizeEndpoint(config.Endpoint, volumeId);
        _basePathPrefix = NormalizeUriPath(Uri.UnescapeDataString(_baseUri.AbsolutePath));
        _authHeader = BuildAuthHeader(credentials);
        if (_provider == "gateway" && !config.ReadOnly && _authHeader?.Scheme == "Basic" &&
            _baseUri.Scheme == "http" && _baseUri.Host == "127.0.0.1" && _baseUri.AbsolutePath == "/dav/")
            _googleUploadGrant = googleUploadGrant;
        _cookieHeader = string.IsNullOrWhiteSpace(credentials.CookieHeader)
            ? null
            : credentials.CookieHeader.Trim();

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            // Managed files stay behind the loopback gateway, including downloads.
            var managed = credentials.PresetId == "builtin-gateway";
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = !managed,
                UseProxy = !managed,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = DefaultConnectTimeout,
            };

            if (config.AllowInsecureTls)
            {
                handler.SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                };
            }

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                // Avoid a fixed total transfer timeout so large streaming uploads/downloads
                // via TransferManager can run to completion under caller cancellation.
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttpClient = true;
        }
    }

    public static Uri ValidateAndNormalizeEndpoint(string? endpoint, string? volumeId = null)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "请填写 WebDAV 服务地址（例如 https://dav.example.com/dav 或 http://192.168.1.10:5244/dav）。",
                volumeId: volumeId);
        }

        var trimmed = endpoint.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                $"无效的 WebDAV 地址 '{trimmed}'，必须以 http:// 或 https:// 开头。",
                volumeId: volumeId);
        }

        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith("/", StringComparison.Ordinal))
        {
            builder.Path += "/";
        }

        return builder.Uri;
    }

    public async Task<(WebDavResourceEntry Self, string? ServerBanner)> ProbeRootAsync(
        string remoteRootPath,
        CancellationToken cancellationToken = default,
        bool verifyListing = false)
    {
        var requestUri = BuildResourceUri(remoteRootPath, isDirectoryHint: true);
        using var response = await SendAsync(
            () => CreatePropfindRequest(requestUri, depth: verifyListing ? "1" : "0"),
            remoteRootPath,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.MultiStatus)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw MapHttpStatusToStorageException(response.StatusCode, verifyListing ? "托管云盘根目录读取失败" : "WebDAV 连接探测失败", remoteRootPath, verifyListing ? "验证挂载根目录" : "检查挂载属性");
            }

            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? $"检查云盘挂载失败：本机网关未返回预期的 DAV 207（HTTP {(int)response.StatusCode}）。" :
                    $"服务端未返回有效的 WebDAV Multi-Status (207) 响应（实际状态码 HTTP {(int)response.StatusCode}），请确认地址为正确的 WebDAV 端点且已完成登录认证。",
                _volumeId,
                remoteRootPath,
                retryable: false);
        }

        var serverBanner = IsManaged ? null : response.Headers.Server?.ToString();
        if (!IsManaged && string.IsNullOrWhiteSpace(serverBanner) && response.Headers.TryGetValues("DAV", out var davValues))
        {
            serverBanner = $"DAV {string.Join(", ", davValues)}";
        }

        var decodeStarted = Stopwatch.GetTimestamp();
        var xml = await ReadDavXmlAsync(response, remoteRootPath, "检查挂载目录", cancellationToken).ConfigureAwait(false);
        if (!TryParseResponseMultistatus(xml, out var entries, out var failures))
        {
            OperationLog.Write(_logger, "webdav", "propfind", "decode", "failure", _provider, "decode", 207,
                (long)Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? "检查云盘挂载失败：本机网关返回了无效的目录响应，请重试。" :
                    "WebDAV 服务端返回了无效的目录响应（非标准 DAV multistatus XML），请检查服务地址与认证状态。",
                _volumeId,
                remoteRootPath,
                retryable: false);
        }

        var normalizedTarget = StoragePath.Normalize(remoteRootPath);
        if (verifyListing && failures.FirstOrDefault(f => f.NormalizedRemotePath == normalizedTarget) is { } failure)
        {
            throw MapHttpStatusToStorageException(failure.StatusCode, "托管云盘根目录读取失败", remoteRootPath, "验证挂载根目录", resourceStatus: true);
        }
        if (!verifyListing && entries.Count == 0)
        {
            ThrowIfMultistatusHasFailures(xml, "WebDAV 连接探测", remoteRootPath, "检查挂载属性");
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                "WebDAV 服务端未返回有效的根目录属性，请检查服务地址与访问权限。",
                _volumeId,
                remoteRootPath,
                retryable: false);
        }

        var self = verifyListing
            ? entries.FirstOrDefault(e => string.Equals(ExtractDecodedPathFromHref(e.Href),
                NormalizeUriPath(Uri.UnescapeDataString(requestUri.AbsolutePath)), StringComparison.Ordinal))
            : entries.FirstOrDefault(e => e.NormalizedRemotePath == normalizedTarget) ?? entries.FirstOrDefault(e => e.IsCollection);

        if (self is null)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"WebDAV 响应中未找到有效的根目录集合 '{remoteRootPath}'。",
                _volumeId,
                remoteRootPath,
                retryable: false);
        }

        if (!self.IsCollection)
        {
            throw new StorageException(
                StorageErrorCode.NotADirectory,
                $"WebDAV 根目录 '{remoteRootPath}' 不是一个集合目录（Collection）。",
                _volumeId,
                remoteRootPath);
        }

        return (self, serverBanner);
    }

    public async Task<WebDavResourceEntry?> TryGetEntryAsync(
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(remotePath);
        var requestUri = BuildResourceUri(normalized, isDirectoryHint: StoragePath.IsRoot(normalized));
        using var response = await SendAsync(
            () => CreatePropfindRequest(requestUri, depth: "0"),
            normalized,
            cancellationToken, allowMissing: true).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode != HttpStatusCode.MultiStatus)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw MapHttpStatusToStorageException(response.StatusCode, "获取 WebDAV 属性失败", normalized, "读取文件属性");
            }

            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? $"读取文件属性失败：本机网关返回非标准 DAV 响应（HTTP {(int)response.StatusCode}）。" :
                    $"获取 WebDAV 属性时收到非标准响应（HTTP {(int)response.StatusCode}），请确认认证状态有效。",
                _volumeId,
                normalized,
                retryable: false);
        }

        var decodeStarted = Stopwatch.GetTimestamp();
        var xml = await ReadDavXmlAsync(response, normalized, "读取文件属性", cancellationToken).ConfigureAwait(false);
        if (!TryParseResponseMultistatus(xml, out var entries, out var failures))
        {
            OperationLog.Write(_logger, "webdav", "propfind", "decode", "failure", _provider, "decode", 207,
                (long)Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? "读取文件属性失败：本机网关返回了无效的 DAV 响应。" :
                    "无法解析 WebDAV 属性响应（非标准 DAV multistatus XML）。",
                _volumeId,
                normalized,
                retryable: false);
        }

        if (IsManaged && failures.FirstOrDefault(f => f.NormalizedRemotePath == normalized) is { } failure)
        {
            if (failure.StatusCode == HttpStatusCode.NotFound) return null;
            throw MapHttpStatusToStorageException(failure.StatusCode, "获取 WebDAV 属性失败", normalized,
                "读取文件属性", resourceStatus: true);
        }

        return entries.FirstOrDefault(e => string.Equals(e.NormalizedRemotePath, normalized, StringComparison.Ordinal))
            ?? entries.FirstOrDefault();
    }

    public Task<IReadOnlyList<WebDavResourceEntry>> ListDirectoryAsync(
        string remoteDirPath,
        CancellationToken cancellationToken = default) =>
        ListDirectoryAsync(remoteDirPath, strict: false, cancellationToken);

    public async Task<IReadOnlyList<WebDavResourceEntry>> ListDirectoryAsync(
        string remoteDirPath,
        bool strict,
        CancellationToken cancellationToken = default)
    {
        var normalizedDir = StoragePath.Normalize(remoteDirPath);
        var requestUri = BuildResourceUri(normalizedDir, isDirectoryHint: true);
        using var response = await SendAsync(
            () => CreatePropfindRequest(requestUri, depth: "1"),
            normalizedDir,
            cancellationToken).ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.MultiStatus)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw MapHttpStatusToStorageException(response.StatusCode, $"列出 WebDAV 目录 '{normalizedDir}' 失败", normalizedDir, "读取目录");
            }

            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? $"读取目录失败：本机网关返回非标准 DAV 响应（HTTP {(int)response.StatusCode}）。" :
                    $"列出 WebDAV 目录 '{normalizedDir}' 时收到非标准响应（HTTP {(int)response.StatusCode}），可能已跳转至登录页或地址无效。",
                _volumeId,
                normalizedDir,
                retryable: false);
        }

        var decodeStarted = Stopwatch.GetTimestamp();
        var xml = await ReadDavXmlAsync(response, normalizedDir, "读取目录", cancellationToken).ConfigureAwait(false);
        if (!TryParseResponseMultistatus(xml, out var entries, out var failedResources))
        {
            OperationLog.Write(_logger, "webdav", "propfind", "decode", "failure", _provider, "decode", 207,
                (long)Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
            throw new StorageException(
                StorageErrorCode.InvalidOperation,
                IsManaged ? "读取目录失败：本机网关返回了无效的 DAV 目录响应。" :
                    $"列出 WebDAV 目录 '{normalizedDir}' 时返回了无效的 DAV multistatus XML。",
                _volumeId,
                normalizedDir,
                retryable: false);
        }

        var rootFailure = IsManaged ? failedResources.FirstOrDefault(f => f.NormalizedRemotePath == normalizedDir) : null;
        if (rootFailure is not null || (strict && failedResources.Count > 0))
        {
            var firstFailure = rootFailure ?? failedResources[0];
            OperationLog.Write(_logger, "webdav", "propfind", "decode", "failure",
                _provider, "http", (int)firstFailure.StatusCode, (long)Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
            if (firstFailure.ErrorCodeOverride.HasValue)
            {
                throw new StorageException(
                    firstFailure.ErrorCodeOverride.Value,
                    IsManaged ? "读取云盘目录失败：网关返回了不受支持的路径字符。" :
                        $"无法完整读取 WebDAV 目录 '{normalizedDir}'：资源 '{firstFailure.NormalizedRemotePath}' 包含不受支持的路径字符（{firstFailure.RawStatus}）。",
                    _volumeId,
                    IsManaged ? normalizedDir : firstFailure.NormalizedRemotePath,
                    retryable: false);
            }

            throw MapHttpStatusToStorageException(
                firstFailure.StatusCode,
                $"无法完整读取 WebDAV 目录 '{normalizedDir}'：资源 '{firstFailure.NormalizedRemotePath}' 元数据读取失败（{firstFailure.RawStatus}）",
                IsManaged ? normalizedDir : firstFailure.NormalizedRemotePath, "读取目录", resourceStatus: true);
        }

        if (IsJianguoyunEndpoint(_baseUri) && (entries.Count + failedResources.Count) >= JianguoyunSingleRequestEntryLimit)
        {
            throw new StorageException(
                StorageErrorCode.UnsupportedOperation,
                $"坚果云 WebDAV 单次请求最多返回 {JianguoyunSingleRequestEntryLimit} 个条目，目录 '{normalizedDir}' 的列表可能已被截断；为避免文件遗漏，已中止列出，请拆分目录或使用坚果云客户端。",
                _volumeId,
                normalizedDir,
                retryable: false);
        }

        // Filter out the directory self entry so callers only receive direct children.
        var children = new List<WebDavResourceEntry>(Math.Max(0, entries.Count - 1));
        foreach (var entry in entries)
        {
            if (string.Equals(entry.NormalizedRemotePath, normalizedDir, StringComparison.Ordinal))
            {
                continue;
            }

            children.Add(entry);
        }

        return children;
    }

    internal const int JianguoyunSingleRequestEntryLimit = 750;

    internal static bool IsJianguoyunEndpoint(Uri endpoint)
    {
        var host = endpoint.Host;
        return host.Equals("dav.jianguoyun.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".jianguoyun.com", StringComparison.OrdinalIgnoreCase);
    }

    public async Task CreateDirectoryAsync(string remotePath, CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(remotePath);
        var requestUri = BuildResourceUri(normalized, isDirectoryHint: true);
        using var response = await SendAsync(
            () => CreateRequest(MkcolMethod, requestUri),
            normalized,
            cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
        {
            throw new StorageException(
                StorageErrorCode.AlreadyExists,
                $"目标目录 '{normalized}' 已存在。",
                _volumeId,
                normalized);
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new StorageException(
                StorageErrorCode.PathNotFound,
                $"无法创建目录 '{normalized}'：父目录不存在。",
                _volumeId,
                normalized);
        }

        throw MapHttpStatusToStorageException(response.StatusCode, $"创建 WebDAV 目录 '{normalized}' 失败", normalized, "新建文件夹");
    }

    public async Task PutStreamAsync(
        string remotePath,
        Stream source,
        bool overwrite,
        long? expectedLength = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var normalized = StoragePath.Normalize(remotePath);
        var requestUri = BuildResourceUri(normalized, isDirectoryHint: false);

        using var request = CreateRequest(HttpMethod.Put, requestUri);
        if (!overwrite)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        }

        var streamContent = new StreamContent(source, 64 * 1024);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (source.CanSeek)
        {
            streamContent.Headers.ContentLength = Math.Max(0, source.Length - source.Position);
        }
        else if (expectedLength.HasValue && expectedLength.Value > 0)
        {
            streamContent.Headers.ContentLength = expectedLength.Value;
        }

        // Get the gateway's authorization result before streaming a large
        // body: an early 403 can otherwise surface as a socket write failure.
        if (_provider == "gateway" && streamContent.Headers.ContentLength >= 256 * 1024)
            request.Headers.ExpectContinue = true;

        request.Content = streamContent;

        HttpResponseMessage response;
        try
        {
            response = await SendObservedAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StorageException(
                StorageErrorCode.NetworkTimeout,
                IsManaged ? "上传文件失败：本机网关或上游云盘响应超时，请稍后重试。" : $"上传 WebDAV 文件 '{normalized}' 超时。",
                _volumeId,
                normalized,
                retryable: true);
        }
        catch (Exception ex) when (ex is HttpRequestException || (IsManaged && ex is IOException))
        {
            if (IsManaged) cancellationToken.ThrowIfCancellationRequested();
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                IsManaged ? "上传文件失败：与本机网关的数据传输中断，请检查网关状态及源文件后重试。" : $"上传 WebDAV 文件 '{normalized}' 失败：{ex.Message}",
                _volumeId,
                normalized,
                retryable: true,
                innerException: IsManaged ? null : ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                throw new StorageException(
                    StorageErrorCode.AlreadyExists,
                    $"目标文件 '{normalized}' 已存在。",
                    _volumeId,
                    normalized);
            }

            throw MapHttpStatusToStorageException(response.StatusCode, $"上传 WebDAV 文件 '{normalized}' 失败", normalized, "上传文件");
        }
    }

    public async Task<Stream> OpenGetStreamAsync(
        string remotePath,
        long? rangeStart = null,
        long? rangeEnd = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(remotePath);
        var requestUri = BuildResourceUri(normalized, isDirectoryHint: false);
        var request = CreateRequest(HttpMethod.Get, requestUri);
        if (rangeStart.HasValue || rangeEnd.HasValue)
        {
            request.Headers.Range = new RangeHeaderValue(rangeStart ?? 0, rangeEnd);
        }

        HttpResponseMessage response;
        try
        {
            response = await SendObservedAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            request.Dispose();
            throw new StorageException(
                StorageErrorCode.NetworkTimeout,
                IsManaged ? "下载文件失败：本机网关或上游云盘响应超时，请稍后重试。" : $"读取 WebDAV 文件 '{normalized}' 超时。",
                _volumeId,
                normalized,
                retryable: true);
        }
        catch (Exception ex) when (ex is HttpRequestException || (IsManaged && ex is IOException))
        {
            request.Dispose();
            if (IsManaged) cancellationToken.ThrowIfCancellationRequested();
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                IsManaged ? "下载文件失败：无法完成与本机网关的数据传输，请检查网关状态后重试。" : $"读取 WebDAV 文件 '{normalized}' 失败：{ex.Message}",
                _volumeId,
                normalized,
                retryable: true,
                innerException: IsManaged ? null : ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            request.Dispose();
            throw MapHttpStatusToStorageException(status, $"读取 WebDAV 文件 '{normalized}' 失败", normalized, "下载文件");
        }

        try
        {
            var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (rangeStart is > 0 && response.StatusCode == HttpStatusCode.OK)
            {
                var remainingToSkip = rangeStart.Value;
                var discardBuffer = new byte[16 * 1024];
                while (remainingToSkip > 0)
                {
                    var toRead = (int)Math.Min(discardBuffer.Length, remainingToSkip);
                    var read = await contentStream.ReadAsync(discardBuffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    remainingToSkip -= read;
                }
            }

            return new HttpResponseOwnedStream(contentStream, response, request,
                IsManaged ? error => ManagedDownloadFailure(normalized, error) : null);
        }
        catch (Exception ex)
        {
            response.Dispose();
            request.Dispose();
            if (IsManaged && IsContentTransportFailure(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw ManagedDownloadFailure(normalized, ex);
            }
            throw;
        }
    }

    public async Task MoveAsync(
        string sourceRemotePath,
        string destRemotePath,
        bool overwrite,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        var normSource = StoragePath.Normalize(sourceRemotePath);
        var normDest = StoragePath.Normalize(destRemotePath);
        var sourceUri = BuildResourceUri(normSource, isDirectory);
        var destUri = BuildResourceUri(normDest, isDirectory);

        using var response = await SendAsync(
            () =>
            {
                var req = CreateRequest(MoveMethod, sourceUri);
                req.Headers.TryAddWithoutValidation("Destination", destUri.AbsoluteUri);
                req.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
                return req;
            },
            normSource,
            cancellationToken).ConfigureAwait(false);

        await EnsureMutationSucceededAsync(
            response,
            operationLabel: "移动/重命名 WebDAV 项目",
            managedAction: "移动或重命名",
            contextPath: normSource,
            conflictDestPath: normDest,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CopyAsync(
        string sourceRemotePath,
        string destRemotePath,
        bool overwrite,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        var normSource = StoragePath.Normalize(sourceRemotePath);
        var normDest = StoragePath.Normalize(destRemotePath);
        var sourceUri = BuildResourceUri(normSource, isDirectory);
        var destUri = BuildResourceUri(normDest, isDirectory);

        using var response = await SendAsync(
            () =>
            {
                var req = CreateRequest(CopyMethod, sourceUri);
                req.Headers.TryAddWithoutValidation("Destination", destUri.AbsoluteUri);
                req.Headers.TryAddWithoutValidation("Overwrite", overwrite ? "T" : "F");
                req.Headers.TryAddWithoutValidation("Depth", "infinity");
                return req;
            },
            normSource,
            cancellationToken).ConfigureAwait(false);

        await EnsureMutationSucceededAsync(
            response,
            operationLabel: "复制 WebDAV 项目",
            managedAction: "复制文件",
            contextPath: normSource,
            conflictDestPath: normDest,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(
        string remotePath,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        var normalized = StoragePath.Normalize(remotePath);
        var requestUri = BuildResourceUri(normalized, isDirectory);
        using var response = await SendAsync(
            () => CreateRequest(HttpMethod.Delete, requestUri),
            normalized,
            cancellationToken).ConfigureAwait(false);

        await EnsureMutationSucceededAsync(
            response,
            operationLabel: $"删除 WebDAV 项目 '{normalized}'",
            managedAction: "删除文件",
            contextPath: normalized,
            conflictDestPath: null,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureMutationSucceededAsync(
        HttpResponseMessage response,
        string operationLabel,
        string managedAction,
        string contextPath,
        string? conflictDestPath,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.MultiStatus)
        {
            var xml = await ReadDavXmlAsync(response, contextPath, managedAction, cancellationToken).ConfigureAwait(false);
            ThrowIfMultistatusHasFailures(xml, operationLabel, contextPath, managedAction);
            return;
        }

        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.PreconditionFailed && conflictDestPath is not null)
        {
            throw new StorageException(
                StorageErrorCode.AlreadyExists,
                $"目标位置已存在同名项目 '{StoragePath.GetFileName(conflictDestPath)}'。",
                _volumeId,
                conflictDestPath);
        }

        throw MapHttpStatusToStorageException(response.StatusCode, $"{operationLabel}失败", contextPath, managedAction);
    }

    private void ThrowIfMultistatusHasFailures(string xmlContent, string operationLabel, string contextPath, string managedAction)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xmlContent);
        }
        catch (Exception ex)
        {
            throw new StorageException(
                StorageErrorCode.IoError,
                $"{operationLabel}返回了无法解析的 HTTP 207 Multi-Status 响应。",
                _volumeId,
                contextPath,
                innerException: IsManaged ? null : ex);
        }

        var responseElements = doc.Descendants()
            .Where(e => e.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));

        foreach (var respEl in responseElements)
        {
            var hrefRaw = respEl.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
            var failedPath = IsManaged || string.IsNullOrWhiteSpace(hrefRaw)
                ? contextPath
                : StripBasePrefix(ExtractDecodedPathFromHref(hrefRaw), _basePathPrefix);

            var statusElements = respEl.Elements()
                .Where(e => e.Name.LocalName.Equals("status", StringComparison.OrdinalIgnoreCase))
                .Concat(
                    respEl.Elements()
                        .Where(e => e.Name.LocalName.Equals("propstat", StringComparison.OrdinalIgnoreCase))
                        .SelectMany(ps => ps.Elements()
                            .Where(e => e.Name.LocalName.Equals("status", StringComparison.OrdinalIgnoreCase))));

            foreach (var statusEl in statusElements)
            {
                if (TryParseHttpStatusCode(statusEl.Value, out var statusCode) &&
                    ((int)statusCode < 200 || (int)statusCode >= 300))
                {
                    throw MapHttpStatusToStorageException(
                        statusCode,
                        $"{operationLabel}部分失败（资源 '{failedPath}'）",
                        failedPath, managedAction, resourceStatus: true);
                }
            }
        }
    }

    private static bool TryParseHttpStatusCode(string? statusLine, out HttpStatusCode statusCode)
    {
        statusCode = default;
        if (string.IsNullOrWhiteSpace(statusLine))
        {
            return false;
        }

        // Standard RFC 4918 status line format: "HTTP/1.1 423 Locked"
        var parts = statusLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
        {
            statusCode = (HttpStatusCode)code;
            return true;
        }

        return false;
    }

    internal Uri BuildResourceUri(string normalizedRemotePath, bool isDirectoryHint)
    {
        var normalized = StoragePath.Normalize(normalizedRemotePath);
        if (StoragePath.IsRoot(normalized))
        {
            return _baseUri;
        }

        var segments = StoragePath.GetSegments(normalized);
        var encodedRelative = string.Join("/", segments.Select(EscapePathSegment));
        if (isDirectoryHint && !encodedRelative.EndsWith("/", StringComparison.Ordinal))
        {
            encodedRelative += "/";
        }

        return new Uri(_baseUri, encodedRelative);
    }

    private static string EscapePathSegment(string segment) =>
        Uri.EscapeDataString(segment)
            .Replace("%28", "(", StringComparison.Ordinal)
            .Replace("%29", ")", StringComparison.Ordinal)
            .Replace("%21", "!", StringComparison.Ordinal)
            .Replace("%27", "'", StringComparison.Ordinal)
            .Replace("%2A", "*", StringComparison.Ordinal);

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        if (_authHeader is not null)
        {
            request.Headers.Authorization = _authHeader;
        }

        if (_googleUploadGrant is not null && (method == HttpMethod.Put || method == MkcolMethod))
            request.Headers.Add("X-Filer-Upload", _googleUploadGrant);

        if (_cookieHeader is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", _cookieHeader);
        }

        return request;
    }

    private HttpRequestMessage CreatePropfindRequest(Uri uri, string depth)
    {
        var request = CreateRequest(PropfindMethod, uri);
        request.Headers.TryAddWithoutValidation("Depth", depth);
        request.Content = new StringContent(PropfindRequestBody, Encoding.UTF8, "application/xml");
        return request;
    }

    // Preserve the original cancellation, redirect, buffering and streaming semantics. A
    // gateway HTTP status is distinct from the provider status emitted by the child process.
    private async Task<HttpResponseMessage> SendObservedAsync(
        HttpRequestMessage request, HttpCompletionOption completion, CancellationToken timeoutToken,
        CancellationToken callerToken, bool allowMissing = false)
    {
        var started = Stopwatch.GetTimestamp();
        var operation = request.Method.Method switch
        {
            "GET" => "get", "PUT" => "put", "MKCOL" => "mkcol", "PROPFIND" => "propfind",
            "MOVE" => "move", "COPY" => "copy", "DELETE" => "delete", _ => "other",
        };

        try
        {
            var response = await _httpClient.SendAsync(request, completion, timeoutToken).ConfigureAwait(false);
            var expected = (allowMissing && response.StatusCode == HttpStatusCode.NotFound) ||
                (request.Method == PropfindMethod ? response.StatusCode == HttpStatusCode.MultiStatus : response.IsSuccessStatusCode);
            OperationLog.Write(_logger, "webdav", operation, "response", expected ? "success" : "failure",
                _provider, expected ? null : "http", (int)response.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (Exception ex)
        {
            var failure = ex is OperationCanceledException && !callerToken.IsCancellationRequested
                ? "timeout" : OperationLog.Failure(ex);
            OperationLog.Write(_logger, "webdav", operation, OperationLog.NetworkStage(failure),
                failure == "canceled" ? "canceled" : "failure", _provider, failure,
                (int?)(ex as HttpRequestException)?.StatusCode, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        string? contextPath,
        CancellationToken cancellationToken,
        bool allowMissing = false)
    {
        using var request = requestFactory();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultMetadataTimeout);
        try
        {
            return await SendObservedAsync(request, HttpCompletionOption.ResponseContentRead,
                timeoutCts.Token, cancellationToken, allowMissing).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StorageException(
                StorageErrorCode.NetworkTimeout,
                IsManaged ? $"{ManagedRequestAction(request)}失败：本机网关或上游云盘响应超时，请稍后重试。" :
                    "请求 WebDAV 服务器超时，请检查网络或服务地址后重试。",
                _volumeId,
                contextPath,
                retryable: true);
        }
        catch (Exception ex) when (ex is HttpRequestException || (IsManaged && ex is IOException))
        {
            if (IsManaged) cancellationToken.ThrowIfCancellationRequested();
            throw new StorageException(
                StorageErrorCode.NetworkUnreachable,
                IsManaged ? $"{ManagedRequestAction(request)}失败：无法完成与本机网关的通信，请检查网关状态后重试。" :
                    $"无法连接 WebDAV 服务器（{ex.Message}）。",
                _volumeId,
                contextPath,
                retryable: true,
                innerException: IsManaged ? null : ex);
        }
    }

    private static string ManagedRequestAction(HttpRequestMessage request) => request.Method.Method switch
    {
        "PROPFIND" when request.Headers.TryGetValues("Depth", out var depths) && depths.Contains("1") => "读取目录",
        "PROPFIND" => "读取属性",
        "MKCOL" => "新建文件夹",
        "MOVE" => "移动或重命名",
        "COPY" => "复制文件",
        "DELETE" => "删除文件",
        _ => "访问云盘",
    };

    private StorageException MapHttpStatusToStorageException(HttpStatusCode statusCode, string message, string? path,
        string managedAction, bool resourceStatus = false)
    {
        var mapped = MapDirectDavStatus(statusCode, message, path);
        if (!IsManaged) return mapped;

        // A DAV status describes the boundary that answered this request. Neither
        // local authentication failures nor remote permission failures prove expired consent.
        var guidance = statusCode switch
        {
            HttpStatusCode.Unauthorized => resourceStatus
                ? "网关报告该资源未通过认证；不能据此判断云盘登录已过期。"
                : "本机网关的 WebDAV 认证失败；这不代表云盘账号授权已过期。",
            HttpStatusCode.Forbidden => "网关或云盘拒绝此次操作，请检查该挂载及目标的访问权限。",
            HttpStatusCode.NotFound => "网关未找到目标，请检查挂载位置或刷新目录。",
            HttpStatusCode.InsufficientStorage => "网关报告存储空间不足。",
            HttpStatusCode.Locked => "网关报告目标已锁定，请稍后重试。",
            HttpStatusCode.TooManyRequests => "网关或上游云盘限制了请求，请稍后重试。",
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => "网关或上游云盘响应超时，请稍后重试。",
            _ when (int)statusCode >= 500 => "本机网关或上游云盘处理失败，请检查网关状态和网络后重试。",
            _ => "本机网关拒绝或未完成此次请求，请检查操作和挂载状态。",
        };
        return new StorageException(mapped.ErrorCode, $"{managedAction}失败（HTTP {(int)statusCode}）：{guidance}",
            _volumeId, path, retryable: mapped.Retryable);
    }

    private StorageException MapDirectDavStatus(HttpStatusCode statusCode, string message, string? path) =>
        statusCode switch
        {
            HttpStatusCode.Unauthorized => new StorageException(
                StorageErrorCode.PermissionDenied,
                $"{message}（HTTP 401）：认证失败，请检查用户名、密码或访问令牌。",
                _volumeId,
                path,
                retryable: false),
            HttpStatusCode.Forbidden => new StorageException(
                StorageErrorCode.PermissionDenied,
                $"{message}（HTTP 403）：当前账号无权访问该路径。",
                _volumeId,
                path,
                retryable: false),
            HttpStatusCode.NotFound => new StorageException(
                StorageErrorCode.PathNotFound,
                $"{message}（HTTP 404）：找不到目标路径。",
                _volumeId,
                path,
                retryable: false),
            HttpStatusCode.InsufficientStorage => new StorageException(
                StorageErrorCode.InsufficientSpace,
                $"{message}（HTTP 507）：WebDAV 服务端存储空间不足。",
                _volumeId,
                path,
                retryable: false),
            HttpStatusCode.Locked => new StorageException(
                StorageErrorCode.PermissionDenied,
                $"{message}（HTTP 423）：目标资源已被服务端锁定。",
                _volumeId,
                path,
                retryable: true),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout or HttpStatusCode.TooManyRequests => new StorageException(
                StorageErrorCode.NetworkTimeout,
                $"{message}（HTTP {(int)statusCode}），请稍后重试。",
                _volumeId,
                path,
                retryable: true),
            _ => new StorageException(
                StorageErrorCode.IoError,
                $"{message}（HTTP {(int)statusCode}）。",
                _volumeId,
                path,
                retryable: (int)statusCode >= 500),
        };

    private static AuthenticationHeaderValue? BuildAuthHeader(CloudCredentialPayload credentials)
    {
        if (!string.IsNullOrWhiteSpace(credentials.BearerToken))
        {
            return new AuthenticationHeaderValue("Bearer", credentials.BearerToken.Trim());
        }

        if (!string.IsNullOrWhiteSpace(credentials.Username) || !string.IsNullOrEmpty(credentials.Password))
        {
            var raw = $"{credentials.Username ?? string.Empty}:{credentials.Password ?? string.Empty}";
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            return new AuthenticationHeaderValue("Basic", encoded);
        }

        return null;
    }

    internal sealed record WebDavFailedResource(
        string NormalizedRemotePath,
        HttpStatusCode StatusCode,
        string RawStatus,
        StorageErrorCode? ErrorCodeOverride = null);

    private async Task<string> ReadDavXmlAsync(HttpResponseMessage response, string path, string managedAction,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsManaged && ex is InvalidOperationException or ArgumentException or IOException or HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new StorageException(StorageErrorCode.InvalidOperation,
                $"{managedAction}失败：本机网关返回了无法读取的 DAV 响应。", _volumeId, path);
        }
    }

    private bool TryParseResponseMultistatus(string xml, out IReadOnlyList<WebDavResourceEntry> entries,
        out IReadOnlyList<WebDavFailedResource> failures)
    {
        try
        {
            return TryParseMultistatus(xml, _basePathPrefix, out entries, out failures);
        }
        catch (Exception ex) when (IsManaged && ex is StorageException or UriFormatException or ArgumentException)
        {
            // Malformed remote paths may appear in parser exceptions. Treat them
            // as an invalid managed response without forwarding their contents.
            entries = Array.Empty<WebDavResourceEntry>();
            failures = Array.Empty<WebDavFailedResource>();
            return false;
        }
    }

    internal static bool TryParseMultistatus(
        string xmlContent,
        string basePathPrefix,
        out IReadOnlyList<WebDavResourceEntry> entries) =>
        TryParseMultistatus(xmlContent, basePathPrefix, out entries, out _);

    internal static bool TryParseMultistatus(
        string xmlContent,
        string basePathPrefix,
        out IReadOnlyList<WebDavResourceEntry> entries,
        out IReadOnlyList<WebDavFailedResource> failedResources)
    {
        entries = Array.Empty<WebDavResourceEntry>();
        failedResources = Array.Empty<WebDavFailedResource>();
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            return false;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xmlContent);
        }
        catch (Exception)
        {
            return false;
        }

        if (doc.Root is null || !doc.Root.Name.LocalName.Equals("multistatus", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        (entries, failedResources) = ParseMultistatusDocument(doc, basePathPrefix);
        return true;
    }

    internal static IReadOnlyList<WebDavResourceEntry> ParseMultistatus(string xmlContent, string basePathPrefix) =>
        TryParseMultistatus(xmlContent, basePathPrefix, out var entries) ? entries : Array.Empty<WebDavResourceEntry>();

    private static (IReadOnlyList<WebDavResourceEntry> Entries, IReadOnlyList<WebDavFailedResource> FailedResources)
        ParseMultistatusDocument(XDocument doc, string basePathPrefix)
    {
        var results = new List<WebDavResourceEntry>();
        var failures = new List<WebDavFailedResource>();
        var responseElements = doc.Descendants().Where(e => e.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase));

        foreach (var respEl in responseElements)
        {
            var hrefRaw = respEl.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            if (string.IsNullOrWhiteSpace(hrefRaw))
            {
                continue;
            }

            var hrefPath = ExtractDecodedPathFromHref(hrefRaw);
            // Reject resource names containing literal backslashes rather than letting StoragePath.Normalize
            // convert '\\' into '/' and silently alias the entry onto a different path.
            if (hrefPath.Contains('\\'))
            {
                failures.Add(new WebDavFailedResource(
                    hrefPath,
                    HttpStatusCode.BadRequest,
                    "literal backslash '\\' is not supported in cloud path names",
                    StorageErrorCode.InvalidPath));
                continue;
            }

            var relativeRemotePath = StripBasePrefix(hrefPath, basePathPrefix);

            // Honor resource-level <status> (e.g. HTTP/1.1 403 Forbidden or 404 Not Found).
            var resourceStatusText = respEl.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("status", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(resourceStatusText))
            {
                var parsed = TryParseHttpStatusCode(resourceStatusText, out var resourceStatusCode);
                if (!parsed || (int)resourceStatusCode < 200 || (int)resourceStatusCode >= 300)
                {
                    failures.Add(new WebDavFailedResource(
                        relativeRemotePath,
                        parsed ? resourceStatusCode : HttpStatusCode.InternalServerError,
                        resourceStatusText));
                    continue;
                }
            }

            // Collect properties from ALL 2xx propstat blocks; do not fall back to failed propstats (e.g. 403 Forbidden).
            // Optional properties that return 404 in a separate propstat are ignored as long as at least one 2xx propstat exists.
            var propstats = respEl.Elements()
                .Where(e => e.Name.LocalName.Equals("propstat", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var okProps = new List<XElement>();
            HttpStatusCode? firstFailedCode = null;
            string? firstFailedStatusText = null;
            foreach (var ps in propstats)
            {
                var statusText = ps.Elements()
                    .FirstOrDefault(e => e.Name.LocalName.Equals("status", StringComparison.OrdinalIgnoreCase))
                    ?.Value?.Trim() ?? string.Empty;

                if (TryParseHttpStatusCode(statusText, out var psCode))
                {
                    if ((int)psCode >= 200 && (int)psCode < 300)
                    {
                        var propEl = ps.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("prop", StringComparison.OrdinalIgnoreCase));
                        if (propEl is not null)
                        {
                            okProps.Add(propEl);
                        }
                    }
                    else if (firstFailedCode is null)
                    {
                        firstFailedCode = psCode;
                        firstFailedStatusText = statusText;
                    }
                }
                else if (firstFailedCode is null && !string.IsNullOrWhiteSpace(statusText))
                {
                    firstFailedCode = HttpStatusCode.InternalServerError;
                    firstFailedStatusText = statusText;
                }
            }

            if (okProps.Count == 0)
            {
                failures.Add(new WebDavFailedResource(
                    relativeRemotePath,
                    firstFailedCode ?? HttpStatusCode.InternalServerError,
                    firstFailedStatusText ?? "missing 2xx propstat"));
                continue;
            }

            XElement? FindProp(string localName)
            {
                foreach (var propBlock in okProps)
                {
                    var match = propBlock.Elements()
                        .FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        return match;
                    }
                }

                return null;
            }

            var resourceTypeEl = FindProp("resourcetype");
            var isCollection = resourceTypeEl?.Elements()
                .Any(e => e.Name.LocalName.Equals("collection", StringComparison.OrdinalIgnoreCase)) == true
                || hrefRaw.EndsWith("/", StringComparison.Ordinal);

            var displayName = FindProp("displayname")?.Value?.Trim();

            var derivedName = StoragePath.IsRoot(relativeRemotePath)
                ? "/"
                : StoragePath.GetFileName(relativeRemotePath);
            var effectiveName = !string.IsNullOrWhiteSpace(derivedName) && derivedName != "/"
                ? derivedName
                : (!string.IsNullOrWhiteSpace(displayName) ? displayName : "/");

            var sizeStr = FindProp("getcontentlength")?.Value?.Trim();
            long parsedSize = 0;
            var hasKnownSize = !isCollection &&
                long.TryParse(sizeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedSize) &&
                parsedSize >= 0;
            var sizeBytes = hasKnownSize ? parsedSize : 0;

            var createdStr = FindProp("creationdate")?.Value?.Trim();
            var parsedCreated = TryParseDate(createdStr);

            var modifiedStr = FindProp("getlastmodified")?.Value?.Trim();
            // Do not synthesize UtcNow when getlastmodified is omitted; use a stable fallback so
            // unchanged files retain a consistent fingerprint across metadata queries.
            var modifiedAt = TryParseDate(modifiedStr) ?? parsedCreated ?? DateTimeOffset.UnixEpoch;
            var createdAt = parsedCreated ?? modifiedAt;

            var rawEtag = FindProp("getetag")?.Value?.Trim();
            var cleanedEtag = CleanEtag(rawEtag);

            var contentType = FindProp("getcontenttype")?.Value?.Trim();

            var quotaUsedStr = FindProp("quota-used-bytes")?.Value?.Trim();
            long? quotaUsed = long.TryParse(quotaUsedStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var qu) && qu >= 0
                ? qu
                : null;

            var quotaAvailStr = FindProp("quota-available-bytes")?.Value?.Trim();
            long? quotaAvail = long.TryParse(quotaAvailStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var qa) && qa >= 0
                ? qa
                : null;

            results.Add(new WebDavResourceEntry
            {
                Href = hrefRaw,
                NormalizedRemotePath = relativeRemotePath,
                Name = effectiveName,
                IsCollection = isCollection,
                SizeBytes = sizeBytes,
                HasKnownSize = hasKnownSize,
                ModifiedAt = modifiedAt,
                CreatedAt = createdAt,
                Etag = cleanedEtag,
                ContentType = contentType,
                QuotaUsedBytes = quotaUsed,
                QuotaAvailableBytes = quotaAvail,
            });
        }

        return (results, failures);
    }

    private static string ExtractDecodedPathFromHref(string href)
    {
        var pathPart = href;
        if ((href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            Uri.TryCreate(href, UriKind.Absolute, out var absUri))
        {
            pathPart = absUri.AbsolutePath;
        }
        else
        {
            var queryIdx = pathPart.IndexOf('?', StringComparison.Ordinal);
            if (queryIdx >= 0)
            {
                pathPart = pathPart[..queryIdx];
            }
        }

        var decoded = Uri.UnescapeDataString(pathPart);
        return NormalizeUriPath(decoded);
    }

    private static string StripBasePrefix(string decodedPath, string basePathPrefix)
    {
        if (basePathPrefix == StoragePath.Root)
        {
            return StoragePath.Normalize(decodedPath);
        }

        if (string.Equals(decodedPath, basePathPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return StoragePath.Root;
        }

        var prefixWithSlash = basePathPrefix + "/";
        if (decodedPath.StartsWith(prefixWithSlash, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = decodedPath[basePathPrefix.Length..];
            return StoragePath.Normalize(remainder);
        }

        return StoragePath.Normalize(decodedPath);
    }

    private static string NormalizeUriPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath == "/")
        {
            return StoragePath.Root;
        }

        var trimmed = rawPath.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return StoragePath.Root;
        }

        return trimmed.StartsWith("/", StringComparison.Ordinal) ? trimmed : "/" + trimmed;
    }

    private static DateTimeOffset? TryParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? CleanEtag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[2..].Trim();
        }

        trimmed = trimmed.Trim('"');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static bool IsContentTransportFailure(Exception error) =>
        error is IOException or HttpRequestException or OperationCanceledException;

    private StorageException ManagedDownloadFailure(string path, Exception error) =>
        error is OperationCanceledException
            ? new StorageException(StorageErrorCode.NetworkTimeout, "下载文件失败：本机网关或上游云盘响应超时，请稍后重试。",
                _volumeId, path, retryable: true)
            : new StorageException(StorageErrorCode.NetworkUnreachable, "下载文件失败：本机网关的数据传输中断或响应不完整，请重试。",
                _volumeId, path, retryable: true);

    private sealed class HttpResponseOwnedStream : Stream
    {
        private readonly Stream _inner;
        private readonly HttpResponseMessage _response;
        private readonly HttpRequestMessage _request;
        private readonly Func<Exception, StorageException>? _managedFailure;
        private bool _disposed;

        public HttpResponseOwnedStream(Stream inner, HttpResponseMessage response, HttpRequestMessage request,
            Func<Exception, StorageException>? managedFailure)
        {
            _inner = inner;
            _response = response;
            _request = request;
            _managedFailure = managedFailure;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return _inner.Read(buffer, offset, count); }
            catch (Exception ex) when (_managedFailure is not null && IsContentTransportFailure(ex))
            { throw _managedFailure(ex); }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try { return await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (_managedFailure is not null && IsContentTransportFailure(ex))
            { cancellationToken.ThrowIfCancellationRequested(); throw _managedFailure(ex); }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (_managedFailure is not null && IsContentTransportFailure(ex))
            { cancellationToken.ThrowIfCancellationRequested(); throw _managedFailure(ex); }
        }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _inner.Dispose();
                _response.Dispose();
                _request.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                await _inner.DisposeAsync().ConfigureAwait(false);
                _response.Dispose();
                _request.Dispose();
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
