using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using Filer.Host.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Filer.Host.Storage.Cloud;

internal sealed record ManagedCloudAuthorization(string Driver, string OAuthRoute, string LoginHost, string DriverText)
{
    private const string QuarkProviderRedirect = "https://oauth.fnnas.com/api/v1/redirect/fromQuark";
    private const string QuarkStatePrefix = "com.trim.cloudstorage--trimNonce__";
    private static readonly Uri Relay = new("https://api.oplist.org/");

    internal static ManagedCloudAuthorization ForPreset(string presetId) => presetId switch
    {
        "baidu" => new("BaiduNetdisk", "baiduyun", "openapi.baidu.com", "baiduyun_go"),
        "aliyun" => new("AliyundriveOpen", "alicloud", "openapi.aliyundrive.com", "alicloud_go"),
        "onedrive" => new("Onedrive", "onedrive", "login.microsoftonline.com", "onedrive_go"),
        "nextcloud" => new("139Yun", "139yun", "yun.139.com", "139yun_go"),
        "quark" => new("QuarkOpen", "quarkyun", "pan.quark.cn", "quarkyun_fn"),
        _ => throw new StorageException(StorageErrorCode.InvalidOperation, "请选择要登录的云盘。"),
    };

    internal async Task<string?> SignInAsync(
        IWebLoginBroker broker, string displayName, CancellationToken cancellationToken, ILogger? logger = null)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45),
        };
        return await SignInAsync(client, broker, displayName, cancellationToken, logger).ConfigureAwait(false);
    }

    internal async Task<string?> SignInAsync(
        HttpClient client, IWebLoginBroker broker, string displayName, CancellationToken cancellationToken, ILogger? logger = null)
    {
        var callback = new Uri(Relay, $"{OAuthRoute}/callback");
        var start = new Uri(Relay, $"{OAuthRoute}/requests?server_use=true&server_set=true&driver_txt={DriverText}");
        var started = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync(start, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailure(logger, "start_request", ex, started.ElapsedMilliseconds);
            throw;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw AuthorizationFailed(
                    logger, "start_response", "http", response.StatusCode, started.ElapsedMilliseconds);
            }

            Uri? login = null;
            try
            {
                using var body = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken)
                    .ConfigureAwait(false);

                if (body is null || !body.RootElement.TryGetProperty("text", out var link) ||
                    link.ValueKind != JsonValueKind.String ||
                    !Uri.TryCreate(link.GetString(), UriKind.Absolute, out var parsedLogin) ||
                    parsedLogin.Scheme != Uri.UriSchemeHttps || parsedLogin.Host != LoginHost ||
                    !parsedLogin.IsDefaultPort || !string.IsNullOrEmpty(parsedLogin.UserInfo))
                {
                    throw AuthorizationFailed(logger, "login_url_validation", "invalid_login_url",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                login = parsedLogin;
            }
            catch (JsonException ex)
            {
                LogFailure(logger, "start_decode", ex, started.ElapsedMilliseconds);
                throw AuthorizationFailed(logger, "start_decode", "invalid_json", elapsedMs: started.ElapsedMilliseconds);
            }

            if (login is null)
            {
                throw AuthorizationFailed(logger, "login_url_validation", "invalid_login_url",
                    elapsedMs: started.ElapsedMilliseconds);
            }

            var loginQuery = HttpUtility.ParseQueryString(login.Query);
            var redirectUri = loginQuery["redirect_uri"];
            var quark = OAuthRoute.Equals("quarkyun", StringComparison.Ordinal);
            string? expectedQuarkNonce = null;
            if (quark)
            {
                if (!string.Equals(redirectUri, QuarkProviderRedirect, StringComparison.Ordinal))
                {
                    throw AuthorizationFailed(logger, "login_url_validation", "invalid_provider_redirect",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                var providerState = loginQuery["state"];
                if (string.IsNullOrWhiteSpace(providerState) ||
                    !providerState.StartsWith(QuarkStatePrefix, StringComparison.Ordinal) ||
                    providerState.Length == QuarkStatePrefix.Length)
                {
                    throw AuthorizationFailed(logger, "login_url_validation", "invalid_provider_state",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                expectedQuarkNonce = providerState[QuarkStatePrefix.Length..];
            }
            else if (!string.Equals(redirectUri, callback.AbsoluteUri, StringComparison.Ordinal))
            {
                throw AuthorizationFailed(logger, "login_url_validation", "invalid_callback_redirect",
                    elapsedMs: started.ElapsedMilliseconds);
            }

            // Quark's relay supplies its own state containing the nonce used by the exchange.
            // Do not overwrite it with a client-generated OAuth state.
            var state = quark ? null : Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (state is not null)
            {
                loginQuery["state"] = state;
            }

            var captureCallback = quark ? new Uri(QuarkProviderRedirect) : callback;
            WebLoginCaptureOutput authorized;
            try
            {
                authorized = await broker.CaptureAsync(new CloudWebLoginRequest
                {
                    LoginUrl = new UriBuilder(login) { Query = loginQuery.ToString() }.Uri.AbsoluteUri,
                    Title = $"登录 {displayName}",
                    OAuthCallback = captureCallback,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogFailure(logger, "callback_capture", ex, started.ElapsedMilliseconds);
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (authorized.Cancelled)
            {
                Log(logger, "callback_capture", "canceled", elapsedMs: started.ElapsedMilliseconds);
                return null;
            }

            if (!Uri.TryCreate(authorized.FinalUrl, UriKind.Absolute, out var returned) ||
                !MatchesCallback(captureCallback, returned))
            {
                throw AuthorizationFailed(logger, "callback_validation", "invalid_callback",
                    elapsedMs: started.ElapsedMilliseconds);
            }

            var authorization = HttpUtility.ParseQueryString(returned.Query);
            Uri exchange;
            if (quark)
            {
                var providerState = authorization["state"];
                if (string.IsNullOrWhiteSpace(providerState) ||
                    !providerState.StartsWith(QuarkStatePrefix, StringComparison.Ordinal))
                {
                    throw AuthorizationFailed(logger, "callback_validation", "invalid_provider_state",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                var nonce = providerState[QuarkStatePrefix.Length..];
                if (string.IsNullOrWhiteSpace(nonce) ||
                    !string.Equals(nonce, expectedQuarkNonce, StringComparison.Ordinal))
                {
                    throw AuthorizationFailed(logger, "callback_validation", "nonce_mismatch",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                if (string.IsNullOrWhiteSpace(authorization["code"]))
                {
                    throw AuthorizationFailed(logger, "callback_validation", "missing_provider_code",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                exchange = new UriBuilder(callback)
                {
                    Query = $"nonce={Uri.EscapeDataString(nonce)}",
                }.Uri;
            }
            else
            {
                if (!string.Equals(authorization["state"], state, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(authorization["code"]))
                {
                    throw AuthorizationFailed(logger, "callback_validation", "invalid_code_callback",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                exchange = new UriBuilder(callback)
                {
                    Query = $"code={Uri.EscapeDataString(authorization["code"]!)}",
                }.Uri;
            }

            HttpResponseMessage tokenResponse;
            try
            {
                tokenResponse = await client.GetAsync(exchange, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogFailure(logger, "token_exchange", ex, started.ElapsedMilliseconds);
                throw;
            }

            using (tokenResponse)
            {
                var location = tokenResponse.Headers.Location;
                if (tokenResponse.StatusCode != HttpStatusCode.Found || location is null ||
                    !Uri.TryCreate(callback, location, out var result) ||
                    result.GetLeftPart(UriPartial.Query) != Relay.AbsoluteUri ||
                    result.Fragment.Length < 2)
                {
                    throw AuthorizationFailed(logger, "token_exchange", "invalid_relay_response",
                        tokenResponse.StatusCode, started.ElapsedMilliseconds);
                }

                try
                {
                    using var tokens = JsonDocument.Parse(
                        Convert.FromBase64String(Uri.UnescapeDataString(result.Fragment[1..])));
                    if (tokens.RootElement.TryGetProperty("refresh_token", out var refresh) &&
                        refresh.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(refresh.GetString()))
                    {
                        Log(logger, "token_decode", "success", elapsedMs: started.ElapsedMilliseconds);
                        return refresh.GetString();
                    }
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    LogFailure(logger, "token_decode", ex, started.ElapsedMilliseconds);
                    throw AuthorizationFailed(logger, "token_decode", "invalid_token_payload",
                        elapsedMs: started.ElapsedMilliseconds);
                }

                throw AuthorizationFailed(logger, "token_decode", "missing_refresh_token",
                    elapsedMs: started.ElapsedMilliseconds);
            }
        }
    }

    private void LogFailure(ILogger? logger, string stage, Exception error, long elapsedMs)
    {
        Log(logger, stage, "failure", OperationLog.Failure(error), elapsedMs: elapsedMs);
    }

    private void Log(
        ILogger? logger, string stage, string outcome, string? errorType = null,
        HttpStatusCode? status = null, long? elapsedMs = null)
    {
        if (logger is null)
        {
            return;
        }

        OperationLog.Write(
            logger,
            "cloud_authorization",
            OAuthRoute,
            stage,
            outcome,
            provider: OAuthRoute,
            errorType: errorType,
            httpStatus: status is { } value ? (int)value : null,
            elapsedMs: elapsedMs,
            route: OAuthRoute);
    }

    private StorageException AuthorizationFailed(
        ILogger? logger, string stage, string reason, HttpStatusCode? status = null, long? elapsedMs = null)
    {
        Log(logger, stage, "failure", reason, status, elapsedMs);
        return new StorageException(StorageErrorCode.PermissionDenied, "云盘授权未完成，请重新登录。");
    }

    private static bool MatchesCallback(Uri expected, Uri actual) =>
        string.Equals(expected.AbsoluteUri, actual.GetLeftPart(UriPartial.Path), StringComparison.Ordinal) &&
        string.IsNullOrEmpty(actual.UserInfo);
}
