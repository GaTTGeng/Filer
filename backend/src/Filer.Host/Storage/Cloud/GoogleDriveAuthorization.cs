using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace Filer.Host.Storage.Cloud;

internal sealed class GoogleDriveGrant(string fingerprint, Dictionary<string, object> addition)
{
    internal string Fingerprint { get; } = fingerprint;
    internal Dictionary<string, object> Addition { get; } = addition;
}

/// <summary>Desktop consent only. OpenList owns the refresh grant and all Drive operations.</summary>
internal sealed class GoogleDriveAuthorization
{
    internal const string PresetId = "googledrive";
    internal const string Driver = "GoogleDrive";
    internal const string Unavailable = "尚未配置经验证的 Google Drive 正式版授权，请联系发行方。";
    private const string DriveScope = "https://www.googleapis.com/auth/drive";
    private readonly string _clientId;
    private readonly string _clientSecret;

    private GoogleDriveAuthorization(string clientId, string clientSecret)
    {
        _clientId = clientId;
        _clientSecret = clientSecret;
    }

    internal static GoogleDriveAuthorization? ParseClient(JsonElement root)
    {
        // An explicit deployment attestation, not a verification check against Google.
        // Never use endpoints supplied by a client file or by the renderer.
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("verifiedProduction", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object ||
            Text(installed, "client_id") is not { } id || !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) ||
            Text(installed, "client_secret") is not { } secret)
        {
            return null;
        }
        return new GoogleDriveAuthorization(id, secret);
    }

    internal async Task<GoogleDriveGrant?> SignInAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 65536,
        };
        try
        {
            return await SignInAsync(http, uri =>
            {
                using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (StorageException) { throw; }
        catch (Exception)
        {
            // Browser, listener and HTTP errors must not surface callback URLs, tokens, or response bodies.
            throw Failure();
        }
    }

    internal async Task<GoogleDriveGrant?> SignInAsync(
        HttpClient http, Action<Uri> openBrowser, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string redirect;
        string? code;
        using (var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true })
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            listener.Start();
            var authority = listener.LocalEndpoint.ToString()!;
            redirect = $"http://{authority}/";
            var query = HttpUtility.ParseQueryString(string.Empty);
            query["client_id"] = _clientId;
            query["redirect_uri"] = redirect;
            query["response_type"] = "code";
            query["scope"] = "openid " + DriveScope;
            query["access_type"] = "offline";
            query["prompt"] = "consent";
            query["state"] = state;
            query["code_challenge_method"] = "S256";
            query["code_challenge"] = challenge;
            openBrowser(new UriBuilder("https://accounts.google.com/o/oauth2/v2/auth") { Query = query.ToString() }.Uri);
            code = await WaitForConsentAsync(listener, authority, state, timeout.Token).ConfigureAwait(false);
        }
        if (code is null) return null;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["client_secret"] = _clientSecret,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect,
            ["grant_type"] = "authorization_code",
        });
        using var response = await http.PostAsync("https://oauth2.googleapis.com/token", form, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw Failure();
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        var fields = result.RootElement;
        if (fields.ValueKind != JsonValueKind.Object || Text(fields, "refresh_token") is not { } refresh ||
            Text(fields, "access_token") is not { } access || Text(fields, "scope") is not { } scope ||
            !scope.Split(' ').Contains(DriveScope, StringComparer.Ordinal) || !scope.Split(' ').Contains("openid", StringComparer.Ordinal))
        {
            throw Failure();
        }

        // Bind future consent to this Google account, not to a mutable email or display name.
        // Ask for openid only; never persist the response or give the access token to OpenList.
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new("Bearer", access);
        using var user = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (user.StatusCode != HttpStatusCode.OK) throw Failure();
        using var info = JsonDocument.Parse(await user.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        if (info.RootElement.ValueKind != JsonValueKind.Object || Text(info.RootElement, "sub") is not { } subject)
            throw Failure();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"https://accounts.google.com\n{subject}")));

        return new GoogleDriveGrant(fingerprint, new Dictionary<string, object>
        {
            ["root_folder_id"] = "root",
            ["client_id"] = _clientId,
            ["client_secret"] = _clientSecret,
            ["refresh_token"] = refresh,
            ["use_online_api"] = false,
            ["api_url_address"] = string.Empty,
            ["chunk_size"] = 5,
        });
    }

    // Bind the ephemeral port once. Never expose the main bridge or register a machine-wide URL prefix.
    private static async Task<string?> WaitForConsentAsync(
        TcpListener listener, string authority, string state, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            request.CancelAfter(TimeSpan.FromSeconds(5));
            using var stream = connection.GetStream();
            try
            {
                var length = 0;
                while (length < buffer.Length)
                {
                    var count = await stream.ReadAsync(buffer.AsMemory(length), request.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    length += count;
                    if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0) break;
                }
                var headers = Encoding.ASCII.GetString(buffer, 0, length);
                if (!headers.EndsWith("\r\n\r\n", StringComparison.Ordinal)) continue;
                var lines = headers.Split("\r\n");
                var first = lines[0].Split(' ');
                var target = first.Length == 3 && first[0] == "GET" && first[1].StartsWith("/?", StringComparison.Ordinal) &&
                    first[2] == "HTTP/1.1" && lines.Contains($"Host: {authority}", StringComparer.OrdinalIgnoreCase) &&
                    lines.Count(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) == 1;
                var query = target ? HttpUtility.ParseQueryString(first[1][1..]) : null;
                if (query is null || query["state"] != state)
                {
                    await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), request.Token)
                        .ConfigureAwait(false);
                    continue;
                }
                var code = query.GetValues("code");
                var denied = query["error"] == "access_denied" && code is null;
                if (!denied && (query["error"] is not null || code is not [var value] || string.IsNullOrWhiteSpace(value)))
                    throw Failure();

                // Consume the matching attempt once, even if its browser tab has already closed.
                listener.Stop();
                try
                {
                    const string page = "HTTP/1.1 200 OK\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
                        "Content-Type: text/plain; charset=utf-8\r\nConnection: close\r\n\r\nReturn to Filer. You may close this tab.";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(page), request.Token).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                return denied ? null : code![0];
            }
            catch (IOException) { /* A browser may open and discard a speculative connection. */ }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    private static string? Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String &&
        prop.GetString() is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static StorageException Failure() =>
        new(StorageErrorCode.PermissionDenied, "Google Drive 授权未完成，请检查网络及访问权限并重新登录。");
}
