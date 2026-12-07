using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Bridge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Server;

public sealed class LoopbackBridgeServer : IAsyncDisposable, IDisposable
{
    private const int StreamCopyBufferSize = 64 * 1024;

    private readonly BridgeDispatcher _dispatcher;
    private readonly IStreamContentRegistry _streamRegistry;
    private readonly ILogger<LoopbackBridgeServer> _logger;
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _webSockets = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly byte[] _authTokenBytes;

    private Task? _acceptLoopTask;
    private bool _started;
    private bool _disposed;

    public int Port { get; }
    public Uri BaseUri { get; }
    public Uri WebSocketUri { get; }
    public string AuthToken { get; }

    public LoopbackBridgeServer(
        BridgeDispatcher dispatcher,
        IStreamContentRegistry? streamRegistry = null,
        int port = 0,
        string? authToken = null,
        ILogger<LoopbackBridgeServer>? logger = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _streamRegistry = streamRegistry ?? _dispatcher.StreamRegistry;
        _logger = logger ?? _dispatcher.LogHost.CreateLogger<LoopbackBridgeServer>();

        Port = port > 0 ? port : AllocateEphemeralPort();
        BaseUri = new Uri($"http://127.0.0.1:{Port}/");
        WebSocketUri = new Uri($"ws://127.0.0.1:{Port}/ws");
        AuthToken = string.IsNullOrWhiteSpace(authToken)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(24))
            : authToken;
        _authTokenBytes = Encoding.UTF8.GetBytes(AuthToken);

        _listener.Prefixes.Add(BaseUri.ToString());
        _dispatcher.EventPublished += OnDispatcherEventPublished;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started)
        {
            return;
        }

        _listener.Start();
        _started = true;
        _logger.LogInformation("LoopbackBridgeServer started on {BaseUri}", BaseUri);
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(context, cancellationToken), cancellationToken);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        try
        {
            ApplyCorsHeaders(context.Request, context.Response);

            if (string.Equals(context.Request.HttpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                context.Response.Close();
                return;
            }

            var path = context.Request.Url?.AbsolutePath ?? "/";

            if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
            {
                var payload = JsonSerializer.Serialize(
                    new { status = "ok", serverTimeUtc = DateTimeOffset.UtcNow },
                    BridgeJsonOptions.Default);
                await WriteJsonAsync(context.Response, HttpStatusCode.OK, payload, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(context.Request))
            {
                var error = JsonSerializer.Serialize(
                    RpcResponse.Fail(null, RpcErrorCodes.Unauthorized, "Missing or invalid bridge token."),
                    BridgeJsonOptions.Default);
                await WriteJsonAsync(context.Response, HttpStatusCode.Unauthorized, error, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/rpc", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await HandleRpcPostAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/ws", StringComparison.OrdinalIgnoreCase) &&
                context.Request.IsWebSocketRequest)
            {
                await HandleWebSocketAsync(context, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/stream/", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase)))
            {
                var streamId = Uri.UnescapeDataString(path["/stream/".Length..]);
                var isHead = string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase);
                await HandleStreamGetAsync(context, streamId, isHead, cancellationToken).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            context.Response.Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unhandled exception in LoopbackBridgeServer for {Method} {Path}",
                context.Request.HttpMethod,
                context.Request.Url?.AbsolutePath ?? "/");
            try
            {
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                context.Response.Close();
            }
            catch
            {
                // Ignore response cleanup failures on aborted connections.
            }
        }
    }

    private async Task HandleRpcPostAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        var responseJson = await _dispatcher.DispatchJsonAsync(body, cancellationToken).ConfigureAwait(false);
        await WriteJsonAsync(context.Response, HttpStatusCode.OK, responseJson, cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleWebSocketAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        HttpListenerWebSocketContext wsContext;
        try
        {
            wsContext = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
        }
        catch
        {
            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
            context.Response.Close();
            return;
        }

        var clientId = Guid.NewGuid();
        var client = new WebSocketClient(wsContext.WebSocket);
        _webSockets[clientId] = client;

        try
        {
            var buffer = new byte[16 * 1024];
            using var messageStream = new MemoryStream();

            while (wsContext.WebSocket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                messageStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await wsContext.WebSocket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await client.CloseQuietlyAsync(cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    if (result.Count > 0)
                    {
                        messageStream.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    continue;
                }

                var requestJson = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                var responseJson = await _dispatcher.DispatchJsonAsync(requestJson, cancellationToken).ConfigureAwait(false);
                await client.SendTextAsync(responseJson, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (WebSocketException)
        {
            // Peer disconnected.
        }
        finally
        {
            _webSockets.TryRemove(clientId, out _);
            client.Dispose();
        }
    }

    private async Task HandleStreamGetAsync(HttpListenerContext context, string streamId, bool isHead, CancellationToken cancellationToken)
    {
        if (!_streamRegistry.TryGet(streamId, out var descriptor, out var streamToken) || descriptor is null)
        {
            context.Response.StatusCode = (int)HttpStatusCode.NotFound;
            context.Response.Close();
            return;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, streamToken);
        var linkedToken = linkedCts.Token;

        context.Response.ContentType = string.IsNullOrWhiteSpace(descriptor.ContentType)
            ? "application/octet-stream"
            : descriptor.ContentType;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Cache-Control"] = "private, no-store";

        if (!string.IsNullOrWhiteSpace(descriptor.FileName))
        {
            context.Response.Headers["Content-Disposition"] = BuildInlineContentDisposition(descriptor.FileName);
        }

        var rangeHeader = context.Request.Headers["Range"];

        try
        {
            // Fast path: when no Range is requested and the descriptor supports direct push forwarding
            // (e.g., NFSv3 ReadAsync), stream directly to the HTTP output stream with zero full-file buffering.
            if (string.IsNullOrWhiteSpace(rangeHeader) && descriptor.CopyToStreamAsync is not null)
            {
                if (descriptor.Length.HasValue)
                {
                    context.Response.Headers["Accept-Ranges"] = "bytes";
                    context.Response.ContentLength64 = descriptor.Length.Value;
                }

                context.Response.StatusCode = (int)HttpStatusCode.OK;
                if (!isHead)
                {
                    await descriptor.CopyToStreamAsync(context.Response.OutputStream, linkedToken).ConfigureAwait(false);
                }

                context.Response.Close();
                return;
            }

            await using var sourceStream = await descriptor.OpenStreamAsync(linkedToken).ConfigureAwait(false);
            var totalLength = descriptor.Length ?? (sourceStream.CanSeek ? sourceStream.Length : (long?)null);

            if (totalLength.HasValue && sourceStream.CanSeek)
            {
                context.Response.Headers["Accept-Ranges"] = "bytes";

                if (!string.IsNullOrWhiteSpace(rangeHeader))
                {
                    if (!TryParseSingleByteRange(rangeHeader, totalLength.Value, out var start, out var end))
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
                        context.Response.Headers["Content-Range"] = $"bytes */{totalLength.Value}";
                        context.Response.Close();
                        return;
                    }

                    var rangeLength = end - start + 1;
                    context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                    context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{totalLength.Value}";
                    context.Response.ContentLength64 = rangeLength;

                    if (!isHead)
                    {
                        sourceStream.Seek(start, SeekOrigin.Begin);
                        await CopyRangeAsync(sourceStream, context.Response.OutputStream, rangeLength, linkedToken).ConfigureAwait(false);
                    }

                    context.Response.Close();
                    return;
                }

                context.Response.ContentLength64 = totalLength.Value;
            }

            context.Response.StatusCode = (int)HttpStatusCode.OK;
            if (!isHead)
            {
                await sourceStream.CopyToAsync(context.Response.OutputStream, StreamCopyBufferSize, linkedToken).ConfigureAwait(false);
            }
            context.Response.Close();
        }
        catch (OperationCanceledException)
        {
            AbortQuietly(context.Response);
        }
        catch (HttpListenerException)
        {
            AbortQuietly(context.Response);
        }
        catch (IOException)
        {
            AbortQuietly(context.Response);
        }
    }

    private static void AbortQuietly(HttpListenerResponse response)
    {
        try
        {
            response.Abort();
        }
        catch
        {
            // Ignore cleanup failures on already-closed connections.
        }
    }

    private static string BuildInlineContentDisposition(string fileName)
    {
        var asciiBuilder = new StringBuilder(fileName.Length);
        foreach (var ch in fileName)
        {
            if (ch >= 0x20 && ch <= 0x7E && ch is not '"' and not '\\' and not ';')
            {
                asciiBuilder.Append(ch);
            }
            else
            {
                asciiBuilder.Append('_');
            }
        }

        var asciiName = asciiBuilder.Length == 0 ? "file" : asciiBuilder.ToString();
        var encodedName = Uri.EscapeDataString(fileName);
        return $"inline; filename=\"{asciiName}\"; filename*=UTF-8''{encodedName}";
    }

    private void OnDispatcherEventPublished(string eventJson)
    {
        if (_disposed || _webSockets.IsEmpty)
        {
            return;
        }

        foreach (var pair in _webSockets)
        {
            _ = pair.Value.SendTextAsync(eventJson, _shutdownCts.Token);
        }
    }

    private bool IsAuthorized(HttpListenerRequest request)
    {
        var token = request.Headers["X-Filer-Token"] ?? request.QueryString["token"];
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var candidateBytes = Encoding.UTF8.GetBytes(token);
        return candidateBytes.Length == _authTokenBytes.Length &&
               CryptographicOperations.FixedTimeEquals(candidateBytes, _authTokenBytes);
    }

    private static void ApplyCorsHeaders(HttpListenerRequest request, HttpListenerResponse response)
    {
        var origin = request.Headers["Origin"];
        if (!string.IsNullOrWhiteSpace(origin) && IsAllowedOrigin(origin))
        {
            response.Headers["Access-Control-Allow-Origin"] = origin;
            response.Headers["Vary"] = "Origin";
            response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            response.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-Filer-Token, Range";
            response.Headers["Access-Control-Expose-Headers"] = "Content-Range, Accept-Ranges, Content-Length";
        }
    }

    private static bool IsAllowedOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback ||
               string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "app.filer.local", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteJsonAsync(
        HttpListenerResponse response,
        HttpStatusCode statusCode,
        string json,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.StatusCode = (int)statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        response.Close();
    }

    private static bool TryParseSingleByteRange(string header, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;

        if (totalLength <= 0 || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spec = header["bytes=".Length..].Split(',')[0].Trim();
        var dashIndex = spec.IndexOf('-');
        if (dashIndex < 0)
        {
            return false;
        }

        var startPart = spec[..dashIndex].Trim();
        var endPart = spec[(dashIndex + 1)..].Trim();

        if (string.IsNullOrEmpty(startPart))
        {
            if (!long.TryParse(endPart, out var suffixLength) || suffixLength <= 0)
            {
                return false;
            }

            start = Math.Max(0, totalLength - suffixLength);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(startPart, out start) || start < 0 || start >= totalLength)
        {
            return false;
        }

        if (string.IsNullOrEmpty(endPart))
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(endPart, out end) || end < start)
        {
            return false;
        }

        end = Math.Min(end, totalLength - 1);
        return true;
    }

    private static async Task CopyRangeAsync(
        Stream source,
        Stream destination,
        long bytesToCopy,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(StreamCopyBufferSize, (int)Math.Min(bytesToCopy, int.MaxValue))];
        var remaining = bytesToCopy;

        while (remaining > 0)
        {
            var chunkSize = (int)Math.Min(buffer.Length, remaining);
            var read = await source.ReadAsync(buffer.AsMemory(0, chunkSize), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            remaining -= read;
        }
    }

    private static int AllocateEphemeralPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dispatcher.EventPublished -= OnDispatcherEventPublished;

        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        foreach (var pair in _webSockets)
        {
            await pair.Value.CloseQuietlyAsync(CancellationToken.None).ConfigureAwait(false);
            pair.Value.Dispose();
        }
        _webSockets.Clear();

        if (_listener.IsListening)
        {
            _listener.Stop();
        }
        _listener.Close();

        if (_acceptLoopTask is not null)
        {
            try
            {
                await _acceptLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation during shutdown.
            }
        }

        _shutdownCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class WebSocketClient : IDisposable
    {
        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public WebSocketClient(WebSocket socket)
        {
            _socket = socket;
        }

        public async Task SendTextAsync(string text, CancellationToken cancellationToken)
        {
            if (_socket.State != WebSocketState.Open)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore send errors for disconnecting clients.
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task CloseQuietlyAsync(CancellationToken cancellationToken)
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Ignore close handshake errors.
                }
            }
        }

        public void Dispose()
        {
            _sendLock.Dispose();
            _socket.Dispose();
        }
    }
}
