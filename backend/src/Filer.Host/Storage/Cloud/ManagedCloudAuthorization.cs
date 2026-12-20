using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;

namespace Filer.Host.Storage.Cloud;

internal sealed record ManagedCloudAuthorization(string Driver, string OAuthRoute, string LoginHost)
{
    private static readonly Uri Relay = new("https://api.oplist.org/");

    internal static ManagedCloudAuthorization ForPreset(string presetId) => presetId switch
    {
        "baidu" => new("BaiduNetdisk", "baiduyun", "openapi.baidu.com"),
        "aliyun" => new("AliyundriveOpen", "alicloud", "openapi.aliyundrive.com"),
        "onedrive" => new("Onedrive", "onedrive", "login.microsoftonline.com"),
        "nextcloud" => new("139Yun", "139yun", "yun.139.com"),
        "quark" => new("QuarkOpen", "quarkyun", "pan.quark.cn"),
        _ => throw new StorageException(StorageErrorCode.InvalidOperation, "请选择要登录的云盘。"),
    };

    internal async Task<string?> SignInAsync(
        IWebLoginBroker broker, string displayName, CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45),
        };
        return await SignInAsync(client, broker, displayName, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string?> SignInAsync(
        HttpClient client, IWebLoginBroker broker, string displayName, CancellationToken cancellationToken)
    {
        var callback = new Uri(Relay, $"{OAuthRoute}/callback");
        var start = new Uri(Relay, $"{OAuthRoute}/requests?server_use=true&server_set=true&driver_txt={OAuthRoute}_go");
        using var response = await client.GetAsync(start, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw AuthorizationFailed();
        }

        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken).ConfigureAwait(false);
        if (body is null || !body.RootElement.TryGetProperty("text", out var link) ||
            link.ValueKind != JsonValueKind.String || !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var login) ||
            login.Scheme != Uri.UriSchemeHttps || login.Host != LoginHost || !login.IsDefaultPort ||
            !string.IsNullOrEmpty(login.UserInfo))
        {
            throw AuthorizationFailed();
        }

        var loginQuery = HttpUtility.ParseQueryString(login.Query);
        if (!string.Equals(loginQuery["redirect_uri"], callback.AbsoluteUri, StringComparison.Ordinal))
        {
            throw AuthorizationFailed();
        }

        // Keep the relay's cookies in this client. The WebView only visits the provider.
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        loginQuery["state"] = state;
        var authorized = await broker.CaptureAsync(new CloudWebLoginRequest
        {
            LoginUrl = new UriBuilder(login) { Query = loginQuery.ToString() }.Uri.AbsoluteUri,
            Title = $"登录 {displayName}",
            OAuthCallback = callback,
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (authorized.Cancelled)
        {
            return null;
        }

        if (!Uri.TryCreate(authorized.FinalUrl, UriKind.Absolute, out var returned) ||
            !MatchesCallback(callback, returned))
        {
            throw AuthorizationFailed();
        }

        var authorization = HttpUtility.ParseQueryString(returned.Query);
        if (!string.Equals(authorization["state"], state, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(authorization["code"]))
        {
            throw AuthorizationFailed();
        }

        var exchange = new UriBuilder(callback)
        {
            Query = $"code={Uri.EscapeDataString(authorization["code"]!)}",
        }.Uri;
        using var tokenResponse = await client.GetAsync(exchange, cancellationToken).ConfigureAwait(false);
        var location = tokenResponse.Headers.Location;
        if (tokenResponse.StatusCode != HttpStatusCode.Found || location is null ||
            !Uri.TryCreate(callback, location, out var result) ||
            result.GetLeftPart(UriPartial.Query) != Relay.AbsoluteUri || result.Fragment.Length < 2)
        {
            throw AuthorizationFailed();
        }

        try
        {
            using var tokens = JsonDocument.Parse(Convert.FromBase64String(Uri.UnescapeDataString(result.Fragment[1..])));
            if (tokens.RootElement.TryGetProperty("refresh_token", out var refresh) &&
                refresh.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(refresh.GetString()))
            {
                return refresh.GetString();
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw AuthorizationFailed();
        }

        throw AuthorizationFailed();
    }

    private static bool MatchesCallback(Uri expected, Uri actual) =>
        string.Equals(expected.AbsoluteUri, actual.GetLeftPart(UriPartial.Path), StringComparison.Ordinal) &&
        string.IsNullOrEmpty(actual.UserInfo);

    private static StorageException AuthorizationFailed() =>
        new(StorageErrorCode.PermissionDenied, "云盘授权未完成，请重新登录。");
}
