using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Config;

namespace Filer.Host.Storage.Cloud;

internal sealed class GoogleDriveGrant(
    string fingerprint,
    string refreshToken,
    string accessToken,
    int expiresIn,
    string email,
    string deviceId,
    string devicePrivateKeyPkcs8Base64)
{
    internal string Fingerprint { get; } = fingerprint;
    internal string RefreshToken { get; } = refreshToken;
    internal string AccessToken { get; } = accessToken;
    internal int ExpiresIn { get; } = expiresIn;
    internal string Email { get; } = email;
    internal string DeviceId { get; } = deviceId;
    internal string DevicePrivateKeyPkcs8Base64 { get; } = devicePrivateKeyPkcs8Base64;

    internal static Dictionary<string, object> BuildGatewayAddition(string handleId, string brokerRenewUrl) => new()
    {
        ["root_folder_id"] = "root",
        ["client_id"] = string.Empty,
        ["client_secret"] = string.Empty,
        ["refresh_token"] = $"{GoogleDriveTokenBroker.HandlePrefix}{handleId}",
        ["use_online_api"] = true,
        ["api_url_address"] = brokerRenewUrl,
        ["chunk_size"] = 5,
    };
}

/// <summary>
/// System-browser Google OAuth sign-in via Cloudflare relay (<c>https://oauth.filer.dpdns.org</c>).
/// Client never holds Google OAuth client_secret; refresh tokens are delivered encrypted to an
/// ephemeral ECDH P-256 key and stored locally via Windows DPAPI.
/// </summary>
internal sealed class GoogleDriveAuthorization
{
    internal const string PresetId = "googledrive";
    internal const string Driver = "GoogleDrive";
    internal const string DefaultRelayOrigin = "https://oauth.filer.dpdns.org";
    internal const string Unavailable = "Google Drive 授权服务不可用，请检查 Filer 桌面环境或网络配置。";
    internal const string DeviceIdentityKey = "cloud:google-device-identity";

    private static readonly byte[] ClaimHkdfInfo = Encoding.UTF8.GetBytes("filer-google-oauth-claim-v1");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly AppConfigStore _configStore;
    private readonly TimeSpan _pollInterval;

    internal string RelayOrigin { get; }

    private sealed record DeviceIdentity(string DeviceId, string PrivateKeyPkcs8Base64, string PublicKeySpkiBase64);

    internal GoogleDriveAuthorization(AppConfigStore configStore, string relayOrigin, TimeSpan? pollInterval = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        RelayOrigin = NormalizeRelayOrigin(relayOrigin)
            ?? throw new ArgumentException("Invalid relay origin.", nameof(relayOrigin));
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(1200);
    }

    internal static string? NormalizeRelayOrigin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/")
        {
            return null;
        }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal async Task<GoogleDriveGrant?> SignInAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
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
            // Browser and HTTP errors must not surface tokens or response bodies.
            throw Failure();
        }
    }

    internal async Task<GoogleDriveGrant?> SignInAsync(
        HttpClient http, Action<Uri> openBrowser, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var device = GetOrCreateDeviceIdentity();
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephemeralPubSpki = Convert.ToBase64String(eph.PublicKey.ExportSubjectPublicKeyInfo());
        var claimSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        var startPayload = JsonSerializer.Serialize(new
        {
            deviceId = device.DeviceId,
            devicePublicKeySpki = device.PublicKeySpkiBase64,
            ephemeralPublicKeySpki = ephemeralPubSpki,
            claimSecret,
            deviceLabel = $"Filer ({Environment.MachineName})",
        }, JsonOptions);

        using var startRes = await http.PostAsync(
            $"{RelayOrigin}/oauth/google/start",
            new StringContent(startPayload, Encoding.UTF8, "application/json"),
            cancellationToken).ConfigureAwait(false);

        if (startRes.StatusCode == HttpStatusCode.ServiceUnavailable)
            throw new StorageException(StorageErrorCode.UnsupportedOperation, "Google Drive 授权服务尚未配置完成，请联系管理员。");
        if (startRes.StatusCode == HttpStatusCode.TooManyRequests)
            throw new StorageException(StorageErrorCode.PermissionDenied, "登录请求过于频繁，请稍后再试。");
        if (startRes.StatusCode != HttpStatusCode.OK) throw Failure();

        using var startDoc = JsonDocument.Parse(await startRes.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        var sessionId = Text(startDoc.RootElement, "sessionId");
        var authorizeUrlRaw = Text(startDoc.RootElement, "authorizeUrl");
        if (sessionId is null || authorizeUrlRaw is null ||
            !Uri.TryCreate(authorizeUrlRaw, UriKind.Absolute, out var authorizeUri) ||
            authorizeUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(authorizeUri.Host, "accounts.google.com", StringComparison.OrdinalIgnoreCase))
        {
            throw Failure();
        }

        openBrowser(authorizeUri);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var claimBody = JsonSerializer.Serialize(new { sessionId, claimSecret }, JsonOptions);

        while (true)
        {
            await Task.Delay(_pollInterval, timeout.Token).ConfigureAwait(false);
            using var claimRes = await http.PostAsync(
                $"{RelayOrigin}/oauth/google/claim",
                new StringContent(claimBody, Encoding.UTF8, "application/json"),
                timeout.Token).ConfigureAwait(false);

            if (claimRes.StatusCode != HttpStatusCode.OK) throw Failure();

            using var claimDoc = JsonDocument.Parse(await claimRes.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            var status = Text(claimDoc.RootElement, "status");
            if (status == "pending") continue;

            if (status == "pending_approval")
            {
                var email = Text(claimDoc.RootElement, "email");
                var submitted = claimDoc.RootElement.TryGetProperty("requestSubmitted", out var subProp) &&
                                subProp.ValueKind == JsonValueKind.True;
                var msg = submitted
                    ? $"已收到 {email ?? "该 Google 账号"} 的使用申请，请等待管理员审批通过后再重新登录。"
                    : $"{email ?? "该 Google 账号"} 尚未在受邀名单中，请在浏览器页面提交使用申请，审批通过后即可在任意 Filer 客户端使用。";
                throw new StorageException(StorageErrorCode.PermissionDenied, msg);
            }

            if (status == "denied")
            {
                var errorCode = Text(claimDoc.RootElement, "error");
                if (errorCode == "access_denied") return null;
                if (errorCode == "user_revoked")
                    throw new StorageException(StorageErrorCode.PermissionDenied, "该 Google 账号的访问权限已被管理员停用，请联系管理员。");
                if (errorCode == "account_mismatch")
                    throw new StorageException(StorageErrorCode.PermissionDenied, "授权步骤中切换了不同的 Google 账号，请使用同一账号重试。");
                throw Failure();
            }

            if (status == "ready" &&
                claimDoc.RootElement.TryGetProperty("encrypted", out var encrypted) &&
                encrypted.ValueKind == JsonValueKind.Object)
            {
                return UnsealGrant(eph, sessionId, encrypted, device);
            }

            throw Failure();
        }
    }

    internal static GoogleDriveGrant UnsealGrant(
        ECDiffieHellman clientEph, string sessionId, JsonElement encrypted,
        string deviceId, string devicePrivateKeyPkcs8Base64)
    {
        var serverPubB64 = Text(encrypted, "serverPublicKeySpki");
        var ivB64 = Text(encrypted, "iv");
        var ciphertextB64 = Text(encrypted, "ciphertext");
        if (serverPubB64 is null || ivB64 is null || ciphertextB64 is null) throw Failure();

        using var serverPub = ECDiffieHellman.Create();
        serverPub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(serverPubB64), out _);
        var sharedSecret = clientEph.DeriveRawSecretAgreement(serverPub.PublicKey);
        var aesKey = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            sharedSecret,
            32,
            Encoding.UTF8.GetBytes(sessionId),
            ClaimHkdfInfo);

        var iv = Convert.FromBase64String(ivB64);
        var combined = Convert.FromBase64String(ciphertextB64);
        if (iv.Length != 12 || combined.Length < 17) throw Failure();

        var cipherBytes = combined.AsSpan(0, combined.Length - 16);
        var tagBytes = combined.AsSpan(combined.Length - 16);
        var plainBytes = new byte[cipherBytes.Length];
        using (var aes = new AesGcm(aesKey, 16))
        {
            aes.Decrypt(iv, cipherBytes, tagBytes, plainBytes, Encoding.UTF8.GetBytes(sessionId));
        }

        using var doc = JsonDocument.Parse(plainBytes);
        var root = doc.RootElement;
        var refreshToken = Text(root, "refreshToken");
        var accessToken = Text(root, "accessToken");
        var subject = Text(root, "subject");
        var email = Text(root, "email") ?? string.Empty;
        var expiresIn = root.TryGetProperty("expiresIn", out var expProp) && expProp.TryGetInt32(out var secs)
            ? secs : 3600;
        if (refreshToken is null || accessToken is null || subject is null) throw Failure();

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"https://accounts.google.com\n{subject}")));
        return new GoogleDriveGrant(fingerprint, refreshToken, accessToken, expiresIn, email, deviceId, devicePrivateKeyPkcs8Base64);
    }

    private static GoogleDriveGrant UnsealGrant(
        ECDiffieHellman clientEph, string sessionId, JsonElement encrypted, DeviceIdentity device) =>
        UnsealGrant(clientEph, sessionId, encrypted, device.DeviceId, device.PrivateKeyPkcs8Base64);

    private DeviceIdentity GetOrCreateDeviceIdentity()
    {
        if (_configStore.TryGetCredential(DeviceIdentityKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<DeviceIdentity>(raw, JsonOptions);
                if (existing is not null &&
                    Guid.TryParse(existing.DeviceId, out _) &&
                    !string.IsNullOrWhiteSpace(existing.PrivateKeyPkcs8Base64) &&
                    !string.IsNullOrWhiteSpace(existing.PublicKeySpkiBase64))
                {
                    return existing;
                }
            }
            catch { /* Regenerate corrupted identity. */ }
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var identity = new DeviceIdentity(
            Guid.NewGuid().ToString("D"),
            Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()),
            Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
        _configStore.SetCredential(DeviceIdentityKey, JsonSerializer.Serialize(identity, JsonOptions), "Filer Google OAuth Device Key");
        return identity;
    }

    private static string? Text(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String &&
        prop.GetString() is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static StorageException Failure() =>
        new(StorageErrorCode.PermissionDenied, "Google Drive 授权未完成，请检查网络及访问权限并重新登录。");
}
