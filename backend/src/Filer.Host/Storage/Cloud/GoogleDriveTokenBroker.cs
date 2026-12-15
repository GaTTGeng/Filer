using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Filer.Host.Config;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Filer.Host.Storage.Cloud;

internal sealed record GoogleDriveRelayCredential(
    string HandleId,
    string Fingerprint,
    string DeviceId,
    string DevicePrivateKeyPkcs8Base64,
    string RefreshToken,
    string? Email);

/// <summary>
/// Per-process loopback token broker for OpenList's GoogleDrive driver (<c>use_online_api = true</c>).
/// OpenList holds only an opaque handle (<c>filer-gd:&lt;handleId&gt;</c>) and calls this loopback
/// endpoint to obtain short-lived access tokens. Real Google refresh tokens and device signing keys
/// stay encrypted in Windows DPAPI (<see cref="AppConfigStore"/>) and never enter OpenList SQLite.
/// </summary>
internal sealed class GoogleDriveTokenBroker : IDisposable
{
    internal const string HandlePrefix = "filer-gd:";
    internal const string RelayCredentialPrefix = "cloud:google-relay:";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppConfigStore _configStore;
    private readonly string _relayOrigin;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TcpListener _listener;
    private readonly string _secretPath;
    private readonly string _authority;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private bool _disposed;

    internal GoogleDriveTokenBroker(AppConfigStore configStore, string relayOrigin, HttpClient? httpClient = null,
        ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _relayOrigin = relayOrigin.TrimEnd('/');
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(25),
            MaxResponseContentBufferSize = 65536,
        };
        _secretPath = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        _listener.Start();
        _authority = _listener.LocalEndpoint.ToString()!;
        RenewUrl = $"http://{_authority}/oauth/google/renew/{_secretPath}";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    internal string RenewUrl { get; }

    internal static string CredentialKey(string handleId) => $"{RelayCredentialPrefix}{handleId}";

    internal static void SaveCredential(AppConfigStore store, GoogleDriveRelayCredential cred)
    {
        var json = JsonSerializer.Serialize(cred, JsonOptions);
        store.SetCredential(CredentialKey(cred.HandleId), json, $"Google Drive ({cred.Email ?? cred.HandleId})");
    }

    internal static GoogleDriveRelayCredential? TryLoadCredential(AppConfigStore store, string handleId)
    {
        if (!store.TryGetCredential(CredentialKey(handleId), out var json) || string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<GoogleDriveRelayCredential>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal static void DeleteCredential(AppConfigStore store, string handleId)
    {
        var key = CredentialKey(handleId);
        if (store.HasCredential(key)) store.DeleteCredential(key);
    }

    internal static (string Timestamp, string SignatureBase64) SignRefreshRequest(
        string privateKeyPkcs8Base64, string bodyText, long? unixSecondsOverride = null)
    {
        var ts = (unixSecondsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
        var bodyHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bodyText))).ToLowerInvariant();
        var signingInput = Encoding.UTF8.GetBytes($"{ts}\nPOST\n/oauth/google/refresh\n{bodyHashHex}");
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyPkcs8Base64), out _);
        var signature = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return (ts, Convert.ToBase64String(signature));
    }

    internal static bool IsLoopbackRenewUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttp &&
               string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) &&
               !uri.IsDefaultPort &&
               uri.AbsolutePath.StartsWith("/oauth/google/renew/", StringComparison.Ordinal);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = HandleConnectionAsync(client);
            }
            catch (OperationCanceledException) { client?.Dispose(); break; }
            catch (ObjectDisposedException) { client?.Dispose(); break; }
            catch (SocketException) { client?.Dispose(); if (_cts.IsCancellationRequested) break; }
            catch { client?.Dispose(); }
        }
    }

    private async Task HandleConnectionAsync(TcpClient connection)
    {
        using (connection)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var stream = connection.GetStream();
                var buffer = new byte[8192];
                var length = 0;
                while (length < buffer.Length)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                    if (count == 0) return;
                    length += count;
                    if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0) break;
                }

                var headerEnd = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
                if (headerEnd < 0)
                {
                    await WriteJsonAsync(stream, 400, """{"text":"bad_request"}""", timeout.Token).ConfigureAwait(false);
                    return;
                }

                var headers = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                var lines = headers.Split("\r\n");
                var first = lines[0].Split(' ');
                var expectedPath = $"/oauth/google/renew/{_secretPath}";
                if (first.Length != 3 || first[0] != "GET" ||
                    !lines.Any(l => l.Equals($"Host: {_authority}", StringComparison.OrdinalIgnoreCase)))
                {
                    await WriteJsonAsync(stream, 403, """{"text":"forbidden"}""", timeout.Token).ConfigureAwait(false);
                    return;
                }

                var target = first[1];
                var qIdx = target.IndexOf('?');
                var path = qIdx >= 0 ? target[..qIdx] : target;
                var pathBytes = Encoding.ASCII.GetBytes(path);
                var expectedBytes = Encoding.ASCII.GetBytes(expectedPath);
                if (pathBytes.Length != expectedBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(pathBytes, expectedBytes))
                {
                    await WriteJsonAsync(stream, 403, """{"text":"forbidden"}""", timeout.Token).ConfigureAwait(false);
                    return;
                }

                var query = qIdx >= 0 ? HttpUtility.ParseQueryString(target[(qIdx + 1)..]) : null;
                var rawHandle = query?["refresh_ui"] ?? string.Empty;
                if (!rawHandle.StartsWith(HandlePrefix, StringComparison.Ordinal))
                {
                    await WriteJsonAsync(stream, 200, """{"text":"invalid_grant"}""", timeout.Token).ConfigureAwait(false);
                    return;
                }

                var handleId = rawHandle[HandlePrefix.Length..];
                var responseJson = await ResolveTokenJsonAsync(handleId, rawHandle, timeout.Token).ConfigureAwait(false);
                await WriteJsonAsync(stream, 200, responseJson, timeout.Token).ConfigureAwait(false);
            }
            catch { /* Ignore aborted loopback connections. */ }
        }
    }

    private async Task<string> ResolveTokenJsonAsync(string handleId, string rawHandle, CancellationToken ct)
    {
        // A long-lived listener must not inherit the trace of the RPC that started it.
        using var trace = OperationLog.Begin();
        var started = Stopwatch.GetTimestamp();
        int? status = null;
        void Report(string stage, string? error = null) =>
            OperationLog.Write(_logger, "token_refresh", "refresh", stage, error is null ? "success" : "failure",
                "google", error, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, target: "broker");

        // OpenList calls this renewal endpoint when Drive rejects its current access token.
        // Returning a cached token could return the exact rejected token again.
        var cred = TryLoadCredential(_configStore, handleId);
        if (cred is null || string.IsNullOrWhiteSpace(cred.RefreshToken) ||
            string.IsNullOrWhiteSpace(cred.DeviceId) || string.IsNullOrWhiteSpace(cred.DevicePrivateKeyPkcs8Base64))
        {
            Report("request", "auth");
            return """{"text":"invalid_grant"}""";
        }

        try
        {
            var bodyText = JsonSerializer.Serialize(new { refreshToken = cred.RefreshToken });
            var (ts, sig) = SignRefreshRequest(cred.DevicePrivateKeyPkcs8Base64, bodyText);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_relayOrigin}/oauth/google/refresh")
            {
                Content = new StringContent(bodyText, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Filer-Device-Id", cred.DeviceId);
            req.Headers.TryAddWithoutValidation("X-Filer-Timestamp", ts);
            req.Headers.TryAddWithoutValidation("X-Filer-Signature", sig);

            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            status = (int)res.StatusCode;
            var payloadText = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadText) ? "{}" : payloadText);
            var root = doc.RootElement;

            if (res.StatusCode == HttpStatusCode.OK &&
                root.TryGetProperty("access_token", out var atProp) &&
                atProp.GetString() is { Length: > 0 } accessToken)
            {
                if (TryLoadCredential(_configStore, handleId) != cred)
                {
                    Report("response", "auth");
                    return """{"text":"invalid_grant"}""";
                }
                Report("response");
                return JsonSerializer.Serialize(new { access_token = accessToken, refresh_token = rawHandle });
            }

            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Report("response", "auth");
                return """{"text":"invalid_grant"}""";
            }

            Report("response", res.IsSuccessStatusCode ? "decode" : "http");
            return """{"text":"temporary_refresh_error"}""";
        }
        catch (Exception ex)
        {
            var failure = ex is OperationCanceledException ? "timeout" : OperationLog.Failure(ex);
            Report(OperationLog.NetworkStage(failure), failure);
            return """{"text":"temporary_refresh_error"}""";
        }
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int statusCode, string json, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        var reason = statusCode switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", _ => "Error" };
        var head = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: application/json; charset=utf-8\r\n" +
                   $"Cache-Control: no-store\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
