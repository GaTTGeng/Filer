using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Web;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class ManagedCloudAuthorizationTests
{
    [Theory]
    [InlineData("https://api.oplist.org/quarkyun/callback?nonce=sample", true, false)]
    [InlineData("https://oauth.fnnas.com/api/v1/redirect/fromQuark?code=sample", true, true)]
    [InlineData("https://api.oplist.org/quarkyun/callback/extra", false, false)]
    [InlineData("https://api.oplist.org:8443/quarkyun/callback", false, false)]
    [InlineData("https://user@api.oplist.org/quarkyun/callback", false, false)]
    [InlineData("https://api.oplist.org.example.com/quarkyun/callback", false, false)]
    [InlineData("http://api.oplist.org/quarkyun/callback", false, false)]
    [InlineData("about:blank", false, false)]
    public void BrowserCallback_OnlyMatchesDeclaredHttpsEndpoints(string url, bool accepted, bool intermediate)
    {
        var request = new CloudWebLoginRequest
        {
            OAuthCallback = new Uri("https://api.oplist.org/quarkyun/callback"),
            OAuthIntermediateCallbacks = [new Uri("https://oauth.fnnas.com/api/v1/redirect/fromQuark")],
        };

        Assert.Equal(accepted, request.TryMatchOAuthCallback(url, out var actualIntermediate));
        Assert.Equal(intermediate, actualIntermediate);
    }

    [Theory]
    [InlineData("baidu", "BaiduNetdisk", "baiduyun", "openapi.baidu.com", "baiduyun_go")]
    [InlineData("aliyun", "AliyundriveOpen", "alicloud", "openapi.aliyundrive.com", "alicloud_go")]
    [InlineData("onedrive", "Onedrive", "onedrive", "login.microsoftonline.com", "onedrive_go")]
    [InlineData("nextcloud", "139Yun", "139yun", "yun.139.com", "139yun_go")]
    [InlineData("quark", "QuarkOpen", "quarkyun", "pan.quark.cn", "quarkyun_fn")]
    public async Task SignIn_ExchangesProviderCodeForRefreshToken(string preset, string driver, string route, string loginHost, string driverText)
    {
        var relay = new RelayHandler(route, loginHost);
        Assert.Equal(driver, ManagedCloudAuthorization.ForPreset(preset).Driver);
        using var client = new HttpClient(relay);
        var broker = new CallbackBroker(quark: preset == "quark");

        var result = await ManagedCloudAuthorization.ForPreset(preset)
            .SignInAsync(client, broker, "Cloud drive", CancellationToken.None);

        Assert.Equal("test-refresh-token", result);
        Assert.Equal(1, relay.ExchangeCount);
    }

    [Fact]
    public async Task Quark_MissingNonceDoesNotExchangeToken()
    {
        var relay = new RelayHandler("quarkyun", "pan.quark.cn");
        using var client = new HttpClient(relay);
        var broker = new CallbackBroker(quark: true, missingNonce: true);
        var authorization = ManagedCloudAuthorization.ForPreset("quark");

        var exception = await Assert.ThrowsAsync<StorageException>(
            () => authorization.SignInAsync(client, broker, "Quark", CancellationToken.None));

        Assert.Equal(StorageErrorCode.PermissionDenied, exception.ErrorCode);
        Assert.Equal(0, relay.ExchangeCount);
    }

    [Fact]
    public async Task Quark_MismatchedNonceDoesNotExchangeToken()
    {
        var relay = new RelayHandler("quarkyun", "pan.quark.cn");
        using var client = new HttpClient(relay);
        var broker = new CallbackBroker(quark: true, wrongNonce: true);
        var authorization = ManagedCloudAuthorization.ForPreset("quark");

        var exception = await Assert.ThrowsAsync<StorageException>(
            () => authorization.SignInAsync(client, broker, "Quark", CancellationToken.None));

        Assert.Equal(StorageErrorCode.PermissionDenied, exception.ErrorCode);
        Assert.Equal(0, relay.ExchangeCount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SignIn_AbortedOrInvalidCallbackDoesNotExchangeCode(bool cancelled, bool wrongState)
    {
        var relay = new RelayHandler("alicloud", "openapi.aliyundrive.com");
        using var client = new HttpClient(relay);
        var broker = new CallbackBroker(cancelled, wrongState);
        var authorization = ManagedCloudAuthorization.ForPreset("aliyun");

        if (cancelled)
        {
            Assert.Null(await authorization.SignInAsync(client, broker, "Cloud drive", CancellationToken.None));
        }
        else
        {
            var exception = await Assert.ThrowsAsync<StorageException>(
                () => authorization.SignInAsync(client, broker, "Cloud drive", CancellationToken.None));
            Assert.Equal(StorageErrorCode.PermissionDenied, exception.ErrorCode);
        }
        Assert.Equal(0, relay.ExchangeCount);
    }

    private sealed class CallbackBroker(bool cancelled = false, bool wrongState = false, bool quark = false, bool missingNonce = false, bool wrongNonce = false) : IWebLoginBroker
    {
        public bool IsSupported => true;

        public Task<WebLoginCaptureOutput> CaptureAsync(CloudWebLoginRequest request, CancellationToken cancellationToken)
        {
            var login = new Uri(request.LoginUrl);
            var state = HttpUtility.ParseQueryString(login.Query)["state"];
            Assert.NotNull(request.OAuthCallback);
            var finalUrl = quark
                ? $"{request.OAuthCallback}{(missingNonce ? string.Empty : $"?nonce={Uri.EscapeDataString(wrongNonce ? "wrong-nonce" : state![("com.trim.cloudstorage--trimNonce__").Length..])}")}"
                : $"{request.OAuthCallback}?code=some%2Bcode&state={(wrongState ? "wrong" : state)}";
            if (quark)
            {
                Assert.Equal("https://api.oplist.org/quarkyun/callback", request.OAuthCallback!.AbsoluteUri);
                Assert.Contains(request.OAuthIntermediateCallbacks!, callback =>
                    callback.AbsoluteUri == "https://oauth.fnnas.com/api/v1/redirect/fromQuark");
                Assert.Equal("com.trim.cloudstorage--trimNonce__relay-nonce", state);
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(state));
            }
            return Task.FromResult(new WebLoginCaptureOutput
            {
                Cancelled = cancelled,
                FinalUrl = finalUrl,
            });
        }
    }

    private sealed class RelayHandler(string route, string loginHost) : HttpMessageHandler
    {
        public int ExchangeCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.oplist.org", uri.Host);
            var query = HttpUtility.ParseQueryString(uri.Query);
            if (uri.AbsolutePath == $"/{route}/requests")
            {
                Assert.Equal("true", query["server_use"]);
                Assert.Equal(route == "quarkyun" ? "quarkyun_fn" : route + "_go", query["driver_txt"]);
                var redirect = route == "quarkyun"
                    ? "https://oauth.fnnas.com/api/v1/redirect/fromQuark"
                    : $"https://api.oplist.org/{route}/callback";
                var state = route == "quarkyun"
                    ? "&state=" + Uri.EscapeDataString("com.trim.cloudstorage--trimNonce__relay-nonce")
                    : string.Empty;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        text = $"https://{loginHost}/authorize?redirect_uri={Uri.EscapeDataString(redirect)}{state}"
                    }),
                });
            }

            Assert.Equal($"/{route}/callback", uri.AbsolutePath);
            if (route == "quarkyun")
            {
                Assert.Equal("relay-nonce", query["nonce"]);
            }
            else
            {
                Assert.Equal("some+code", query["code"]);
            }
            ExchangeCount++;
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"refresh_token":"test-refresh-token"}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri($"/#{token}", UriKind.Relative) },
            });
        }
    }
}
