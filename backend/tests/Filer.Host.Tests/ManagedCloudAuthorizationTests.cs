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
    [InlineData("baidu", "BaiduNetdisk", "baiduyun", "openapi.baidu.com")]
    [InlineData("aliyun", "AliyundriveOpen", "alicloud", "openapi.aliyundrive.com")]
    [InlineData("onedrive", "Onedrive", "onedrive", "login.microsoftonline.com")]
    [InlineData("nextcloud", "139Yun", "139yun", "yun.139.com")]
    [InlineData("quark", "QuarkOpen", "quarkyun", "pan.quark.cn")]
    public async Task SignIn_ExchangesProviderCodeForRefreshToken(string preset, string driver, string route, string loginHost)
    {
        var relay = new RelayHandler(route, loginHost);\n        Assert.Equal(driver, ManagedCloudAuthorization.ForPreset(preset).Driver);
        using var client = new HttpClient(relay);
        var broker = new CallbackBroker();

        var result = await ManagedCloudAuthorization.ForPreset(preset)
            .SignInAsync(client, broker, "Cloud drive", CancellationToken.None);

        Assert.Equal("test-refresh-token", result);
        Assert.Equal(1, relay.ExchangeCount);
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

    private sealed class CallbackBroker(bool cancelled = false, bool wrongState = false) : IWebLoginBroker
    {
        public bool IsSupported => true;

        public Task<WebLoginCaptureOutput> CaptureAsync(CloudWebLoginRequest request, CancellationToken cancellationToken)
        {
            var login = new Uri(request.LoginUrl);
            var state = HttpUtility.ParseQueryString(login.Query)["state"];
            Assert.False(string.IsNullOrWhiteSpace(state));
            Assert.NotNull(request.OAuthCallback);
            return Task.FromResult(new WebLoginCaptureOutput
            {
                Cancelled = cancelled,
                FinalUrl = $"{request.OAuthCallback}?code=some%2Bcode&state={(wrongState ? "wrong" : state)}",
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
                Assert.Equal(route + "_go", query["driver_txt"]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { text = $"https://{loginHost}/authorize?redirect_uri=https%3A%2F%2Fapi.oplist.org%2F{route}%2Fcallback" }),
                });
            }

            Assert.Equal($"/{route}/callback", uri.AbsolutePath);
            Assert.Equal("some+code", query["code"]);
            ExchangeCount++;
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"refresh_token":"test-refresh-token"}"""));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri($"/#{token}", UriKind.Relative) },
            });
        }
    }
}
