using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Filer.Host.Config;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class GoogleDriveAuthorizationTests
{
    private const string Scope = "https://www.googleapis.com/auth/drive";
    private const string ClientId = "desktop-fixture.apps.googleusercontent.com";
    private const string ClientSecret = "client-fixture";
    private const string Refresh = "refresh-fixture";

    [Fact]
    public async Task UnconfiguredClient_DisablesPickerAndCannotStartWebViewOrGateway()
    {
        var store = AppConfigStore.CreateInMemory();
        using var gateway = new CloudWebDavGatewayService(store);
        using var manager = new CloudVolumeManager(new StorageRegistry(), store,
            webLoginBroker: new NoCapture(), gatewayService: gateway);

        var google = manager.GetPresets()[0];
        Assert.Equal(GoogleDriveAuthorization.Unavailable, google.UnavailableReason);
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            manager.SignInAndMountAsync(google.Id, CancellationToken.None));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, error.ErrorCode);
        Assert.Empty(store.GetSnapshot().SavedCloudMounts);
        Assert.False(store.HasCredential(CloudWebDavGatewayService.ManagedCredentialKey));
    }

    [Theory]
    [InlineData(false, "installed", ClientId, ClientSecret)]
    [InlineData(true, "web", ClientId, ClientSecret)]
    [InlineData(true, "installed", "invalid", ClientSecret)]
    [InlineData(true, "installed", ClientId, "")]
    public void Client_RequiresDeploymentOptInAndCompleteDesktopCredentials(bool enabled, string kind, string id, string secret)
    {
        var settings = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["verifiedProduction"] = enabled,
            [kind] = new { client_id = id, client_secret = secret },
        });
        Assert.Null(GoogleDriveAuthorization.ParseClient(settings));
    }

    [Theory]
    [InlineData("sqlite3", "local/data.db", "127.0.0.1", false, true)]
    [InlineData("mysql", "local/data.db", "127.0.0.1", false, false)]
    [InlineData("sqlite3", "shared/data.db", "127.0.0.1", false, false)]
    [InlineData("sqlite3", "local/data.db", "0.0.0.0", false, false)]
    [InlineData("sqlite3", "local/data.db", "127.0.0.1", true, false)]
    public void Storage_MustBeLocalAndPrivate(string type, string file, string address, bool insecure, bool expected)
    {
        var settings = JsonSerializer.SerializeToElement(new
        {
            database = new { type, db_file = file },
            scheme = new { address },
            tls_insecure_skip_verify = insecure,
        });
        Assert.Equal(expected, GoogleDriveDeployment.UsesPrivateDatabase(settings, "local/data.db"));
    }

    [Theory]
    [InlineData("granted")]
    [InlineData("denied")]
    [InlineData("cancelled")]
    [InlineData("missing-refresh")]
    [InlineData("partial-scope")]
    [InlineData("revoked")]
    public async Task SystemBrowserConsent_ExchangesBoundCodeOnlyForLocalGateway(string outcome)
    {
        var google = GoogleDriveAuthorization.ParseClient(JsonSerializer.SerializeToElement(new
        {
            verifiedProduction = true,
            installed = new { client_id = ClientId, client_secret = ClientSecret, token_uri = "https://example.invalid/" },
        }));
        Assert.NotNull(google);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var relay = new TokenEndpoint(outcome);
        using var tokenClient = new HttpClient(relay);
        var opened = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = google.SignInAsync(tokenClient, opened.SetResult, timeout.Token);
        var login = await opened.Task.WaitAsync(timeout.Token);
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", login.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(login.Query);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("consent", query["prompt"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("openid " + Scope, query["scope"]);
        Assert.Equal(ClientId, query["client_id"]);
        Assert.DoesNotContain(ClientSecret, login.AbsoluteUri);
        Assert.Null(query["code_verifier"]);
        var redirect = new Uri(query["redirect_uri"]!);
        Assert.Equal("127.0.0.1", redirect.Host);
        Assert.Equal("http", redirect.Scheme);
        Assert.False(redirect.IsDefaultPort);
        var state = query["state"];
        Assert.False(string.IsNullOrEmpty(state));
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });

        if (outcome == "cancelled")
        {
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(0, relay.RequestCount);
            return;
        }

        if (outcome == "granted")
        {
            using var wrongPath = await browser.GetAsync($"{redirect}other?state={state}&code=ignored", timeout.Token);
            Assert.Equal(HttpStatusCode.BadRequest, wrongPath.StatusCode);
            using var rejected = await browser.GetAsync($"{redirect}?state=wrong&code=ignored", timeout.Token);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(0, relay.RequestCount);
        }

        var result = outcome == "denied" ? "error=access_denied" : "code=callback%2Bfixture";
        var page = await browser.GetStringAsync($"{redirect}?state={state}&{result}", timeout.Token);
        Assert.DoesNotContain(state, page);
        Assert.DoesNotContain("callback", page);
        if (outcome == "denied")
        {
            Assert.Null(await pending);
            Assert.Equal(0, relay.RequestCount);
            return;
        }
        if (outcome != "granted")
        {
            var error = await Assert.ThrowsAsync<StorageException>(() => pending);
            Assert.Equal(StorageErrorCode.PermissionDenied, error.ErrorCode);
            Assert.DoesNotContain(Refresh, error.Message);
            return;
        }

        var grant = await pending;
        Assert.NotNull(grant);
        Assert.Equal(1, relay.RequestCount);
        Assert.Equal(redirect.AbsoluteUri, relay.Redirect);
        Assert.Equal(query["code_challenge"], relay.Challenge);
        var storage = JsonSerializer.SerializeToElement(CloudWebDavGatewayService.CreateStorageRequest(
            GoogleDriveAuthorization.Driver, "/filer-test", grant.Addition));
        Assert.Equal("GoogleDrive", storage.GetProperty("driver").GetString());
        Assert.Equal("native_proxy", storage.GetProperty("webdav_policy").GetString());
        Assert.Equal("/filer-test", storage.GetProperty("mount_path").GetString());
        using var addition = JsonDocument.Parse(storage.GetProperty("addition").GetString()!);
        var fields = addition.RootElement;
        Assert.False(fields.GetProperty("use_online_api").GetBoolean());
        Assert.Equal(string.Empty, fields.GetProperty("api_url_address").GetString());
        Assert.Equal("root", fields.GetProperty("root_folder_id").GetString());
        Assert.Equal(ClientId, fields.GetProperty("client_id").GetString());
        Assert.Equal(ClientSecret, fields.GetProperty("client_secret").GetString());
        Assert.Equal(Refresh, fields.GetProperty("refresh_token").GetString());
        Assert.False(fields.TryGetProperty("access_token", out _));
        Assert.DoesNotContain("oplist.org", storage.GetRawText());
        Assert.DoesNotContain("subject-fixture", storage.GetRawText());
        Assert.DoesNotContain(grant.Fingerprint, storage.GetRawText());
    }

    [Theory]
    [InlineData("baidu", "baiduyun")]
    [InlineData("aliyun", "alicloud")]
    [InlineData("onedrive", "onedrive")]
    public void ExistingManagedDrivers_RetainTheirOwnRenewalRoute(string preset, string route)
    {
        var provider = ManagedCloudAuthorization.ForPreset(preset);
        var settings = CloudWebDavGatewayService.RelayAddition(provider, Refresh);
        Assert.Equal(true, settings["use_online_api"]);
        Assert.Equal($"https://api.oplist.org/{route}/renewapi", settings["api_url_address"]);
        Assert.False(settings.ContainsKey("client_secret"));
    }

    private sealed class NoCapture : IWebLoginBroker
    {
        public bool IsSupported => true;
        public Task<WebLoginCaptureOutput> CaptureAsync(CloudWebLoginRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Google consent must not use WebView2.");
    }

    private sealed class TokenEndpoint(string outcome) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? Redirect { get; private set; }
        public string? Challenge { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("https://openidconnect.googleapis.com/v1/userinfo", request.RequestUri!.AbsoluteUri);
                Assert.Equal("Bearer discard-fixture", request.Headers.Authorization!.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { sub = "subject-fixture" }),
                };
            }
            RequestCount++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri!.AbsoluteUri);
            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal(ClientId, form["client_id"]);
            Assert.Equal(ClientSecret, form["client_secret"]);
            Assert.Equal("authorization_code", form["grant_type"]);
            Assert.Equal("callback+fixture", form["code"]);
            Redirect = form["redirect_uri"];
            var verifier = form["code_verifier"]!;
            Assert.InRange(verifier.Length, 43, 128);
            Challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return new HttpResponseMessage(outcome == "revoked" ? HttpStatusCode.BadRequest : HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    scope = outcome == "partial-scope" ? $"openid {Scope}.file" : $"openid {Scope}",
                    refresh_token = outcome == "missing-refresh" ? null : Refresh,
                    access_token = "discard-fixture",
                }),
            };
        }
    }
}
