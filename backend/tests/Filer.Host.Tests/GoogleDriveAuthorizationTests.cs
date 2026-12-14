using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Host.Config;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class GoogleDriveAuthorizationTests
{
    private const string RelayOrigin = "https://oauth.filer.dpdns.org";
    private const string RefreshFixture = "rt_google_secret_fixture";
    private const string AccessFixture = "at_google_initial_fixture";

    [Fact]
    public async Task DisabledRelay_DisablesPickerAndCannotStartGateway()
    {
        var store = AppConfigStore.CreateInMemory();
        using var gateway = new CloudWebDavGatewayService(store);
        using var manager = new CloudVolumeManager(new StorageRegistry(), store,
            webLoginBroker: NoOpWebLoginBroker.Instance, gatewayService: gateway);

        var google = manager.GetPresets()[0];
        Assert.Equal(GoogleDriveAuthorization.Unavailable, google.UnavailableReason);
        var error = await Assert.ThrowsAsync<StorageException>(() =>
            manager.SignInAndMountAsync(google.Id, CancellationToken.None));
        Assert.Equal(StorageErrorCode.UnsupportedOperation, error.ErrorCode);
        Assert.Empty(store.GetSnapshot().SavedCloudMounts);
    }

    [Theory]
    [InlineData(null, RelayOrigin)]
    [InlineData("", RelayOrigin)]
    [InlineData("https://custom.example.invalid/", "https://custom.example.invalid")]
    [InlineData("http://insecure.example.invalid", null)]
    [InlineData("https://custom.example.invalid/subpath", null)]
    [InlineData("disabled", null)]
    public void DeploymentLoad_ValidatesRelayOrigin(string? configured, string? expectedOrigin)
    {
        var store = AppConfigStore.CreateInMemory();
        var loaded = GoogleDriveDeployment.Load(store, configured ?? string.Empty);
        if (expectedOrigin is null) Assert.Null(loaded);
        else Assert.Equal(expectedOrigin, loaded?.RelayOrigin);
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
    [InlineData("ready")]
    [InlineData("pending_approval")]
    [InlineData("access_denied")]
    [InlineData("user_revoked")]
    [InlineData("account_mismatch")]
    public async Task RelaySignIn_HandlesSealedGrantAndApprovalStates(string scenario)
    {
        var store = AppConfigStore.CreateInMemory();
        var auth = new GoogleDriveAuthorization(store, RelayOrigin, pollInterval: TimeSpan.FromMilliseconds(10));
        var relay = new FakeRelayHandler(scenario);
        using var http = new HttpClient(relay);
        Uri? opened = null;

        if (scenario == "access_denied")
        {
            var cancelled = await auth.SignInAsync(http, uri => opened = uri, CancellationToken.None);
            Assert.Null(cancelled);
            Assert.Equal("accounts.google.com", opened?.Host);
            return;
        }

        if (scenario != "ready")
        {
            var err = await Assert.ThrowsAsync<StorageException>(() =>
                auth.SignInAsync(http, uri => opened = uri, CancellationToken.None));
            Assert.Equal(StorageErrorCode.PermissionDenied, err.ErrorCode);
            Assert.DoesNotContain(RefreshFixture, err.Message);
            if (scenario == "pending_approval") Assert.Contains("受邀名单", err.Message);
            if (scenario == "user_revoked") Assert.Contains("停用", err.Message);
            return;
        }

        var grant = await auth.SignInAsync(http, uri => opened = uri, CancellationToken.None);
        Assert.NotNull(grant);
        Assert.Equal("accounts.google.com", opened?.Host);
        Assert.Equal(RefreshFixture, grant.RefreshToken);
        Assert.Equal(AccessFixture, grant.AccessToken);
        Assert.Equal("alice@gmail.com", grant.Email);
        var expectedFp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("https://accounts.google.com\nsub-alice")));
        Assert.Equal(expectedFp, grant.Fingerprint);

        var addition = GoogleDriveGrant.BuildGatewayAddition("handle123", "http://127.0.0.1:45678/oauth/google/renew/abc");
        Assert.Equal(true, addition["use_online_api"]);
        Assert.Equal("filer-gd:handle123", addition["refresh_token"]);
        Assert.Equal(string.Empty, addition["client_secret"]);
        Assert.DoesNotContain(RefreshFixture, JsonSerializer.Serialize(addition));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reauthorization_UpdatesCredentialOnlyForTheMountedAccount(bool matchingAccount)
    {
        var store = AppConfigStore.CreateInMemory();
        var mount = new GoogleDriveBinding(47, "/filer-test", "original-account", "existing-handle");
        const string handle = "existing-handle";
        using var device = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = Convert.ToBase64String(device.ExportPkcs8PrivateKey());
        var original = new GoogleDriveRelayCredential(
            handle, mount.Fingerprint, "device", key, "old-refresh", "original@example.test");
        GoogleDriveTokenBroker.SaveCredential(store, original);
        var relay = new FakeRefreshHandler(device.ExportSubjectPublicKeyInfo(), "device",
            matchingAccount ? RefreshFixture : "old-refresh");
        using var relayClient = new HttpClient(relay);
        using var broker = new GoogleDriveTokenBroker(store, RelayOrigin, relayClient);
        var grant = new GoogleDriveGrant(
            matchingAccount ? mount.Fingerprint : "different-account",
            RefreshFixture, AccessFixture, 3600, "login@example.test", "device", key);

        if (matchingAccount)
        {
            CloudVolumeManager.PublishReauthorizedGoogleDriveCredential(store, mount, handle, grant);
            Assert.Equal(RefreshFixture, GoogleDriveTokenBroker.TryLoadCredential(store, handle)?.RefreshToken);
        }
        else
        {
            var error = Assert.Throws<StorageException>(() =>
                CloudVolumeManager.PublishReauthorizedGoogleDriveCredential(store, mount, handle, grant));
            Assert.Equal(StorageErrorCode.PermissionDenied, error.ErrorCode);
            Assert.Equal(original, GoogleDriveTokenBroker.TryLoadCredential(store, handle));
        }

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var json = JsonDocument.Parse(await client.GetStringAsync(
            $"{broker.RenewUrl}?refresh_ui=filer-gd:{handle}"));
        Assert.Equal("fresh_at_1", json.RootElement.GetProperty("access_token").GetString());
        Assert.Equal(1, relay.Calls);
    }

    [Fact]
    public async Task TokenBroker_VerifiesSecretSignsRefreshAndNeverExposesRefreshToken()
    {
        var store = AppConfigStore.CreateInMemory();
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubSpki = ecdsa.ExportSubjectPublicKeyInfo();
        var deviceId = Guid.NewGuid().ToString("D");
        var cred = new GoogleDriveRelayCredential(
            "hdl001", "fp", deviceId, Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()), RefreshFixture, "alice@gmail.com");
        GoogleDriveTokenBroker.SaveCredential(store, cred);

        var refreshHandler = new FakeRefreshHandler(pubSpki, deviceId);
        using var relayClient = new HttpClient(refreshHandler);
        using var broker = new GoogleDriveTokenBroker(store, RelayOrigin, relayClient);
        using var localClient = new HttpClient(new HttpClientHandler { UseProxy = false });

        // Wrong secret path rejected
        var badPath = broker.RenewUrl[..broker.RenewUrl.LastIndexOf('/')] + "/wrongsecret?refresh_ui=filer-gd:hdl001";
        Assert.Equal(HttpStatusCode.Forbidden, (await localClient.GetAsync(badPath)).StatusCode);

        // Valid request refreshes via signed relay call and returns opaque handle
        var okRes = await localClient.GetAsync($"{broker.RenewUrl}?refresh_ui=filer-gd:hdl001&server_use=true");
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        var okJson = await okRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain(RefreshFixture, okJson);
        using var okDoc = JsonDocument.Parse(okJson);
        Assert.Equal("fresh_at_1", okDoc.RootElement.GetProperty("access_token").GetString());
        Assert.Equal("filer-gd:hdl001", okDoc.RootElement.GetProperty("refresh_token").GetString());
        Assert.Equal(1, refreshHandler.Calls);

        // Each renewal asks the relay, even when the previous access token has not expired.
        var second = await localClient.GetStringAsync($"{broker.RenewUrl}?refresh_ui=filer-gd:hdl001");
        Assert.Contains("fresh_at_2", second);
        Assert.Equal(2, refreshHandler.Calls);

        // Revocation surfaces immediately without manual cache invalidation.
        refreshHandler.Revoked = true;
        var revJson = await localClient.GetStringAsync($"{broker.RenewUrl}?refresh_ui=filer-gd:hdl001");
        Assert.Contains("invalid_grant", revJson);
        Assert.Equal(3, refreshHandler.Calls);
    }

    private sealed class FakeRelayHandler(string scenario) : HttpMessageHandler
    {
        private string? _sessionId;
        private string? _ephPubSpki;
        private int _claims;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (request.RequestUri!.AbsolutePath == "/oauth/google/start")
            {
                _sessionId = Guid.NewGuid().ToString("D");
                _ephPubSpki = doc.RootElement.GetProperty("ephemeralPublicKeySpki").GetString();
                return Json(HttpStatusCode.OK, new
                {
                    sessionId = _sessionId,
                    authorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth?state=fake",
                });
            }

            if (request.RequestUri.AbsolutePath == "/oauth/google/claim")
            {
                if (++_claims == 1) return Json(HttpStatusCode.OK, new { status = "pending" });
                if (scenario == "pending_approval")
                    return Json(HttpStatusCode.OK, new { status = "pending_approval", email = "alice@gmail.com", requestSubmitted = false });
                if (scenario is "access_denied" or "user_revoked" or "account_mismatch")
                    return Json(HttpStatusCode.OK, new { status = "denied", error = scenario });

                var sealedPayload = Seal(_ephPubSpki!, _sessionId!, new
                {
                    refreshToken = RefreshFixture,
                    accessToken = AccessFixture,
                    expiresIn = 3600,
                    subject = "sub-alice",
                    email = "alice@gmail.com",
                });
                return Json(HttpStatusCode.OK, new { status = "ready", encrypted = sealedPayload });
            }

            return Json(HttpStatusCode.NotFound, new { });
        }

        private static object Seal(string clientPubSpkiB64, string sessionId, object payload)
        {
            using var serverEph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var clientPub = ECDiffieHellman.Create();
            clientPub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(clientPubSpkiB64), out _);
            var shared = serverEph.DeriveRawSecretAgreement(clientPub.PublicKey);
            var key = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                shared,
                32,
                Encoding.UTF8.GetBytes(sessionId),
                Encoding.UTF8.GetBytes("filer-google-oauth-claim-v1"));
            var iv = RandomNumberGenerator.GetBytes(12);
            var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(iv, plain, cipher, tag, Encoding.UTF8.GetBytes(sessionId));
            }
            var combined = new byte[cipher.Length + tag.Length];
            Buffer.BlockCopy(cipher, 0, combined, 0, cipher.Length);
            Buffer.BlockCopy(tag, 0, combined, cipher.Length, tag.Length);
            return new
            {
                serverPublicKeySpki = Convert.ToBase64String(serverEph.PublicKey.ExportSubjectPublicKeyInfo()),
                iv = Convert.ToBase64String(iv),
                ciphertext = Convert.ToBase64String(combined),
            };
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private sealed class FakeRefreshHandler(byte[] expectedPubSpki, string expectedDeviceId, string expectedToken = RefreshFixture) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Revoked { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("/oauth/google/refresh", request.RequestUri!.AbsolutePath);
            var deviceId = request.Headers.GetValues("X-Filer-Device-Id").Single();
            var ts = request.Headers.GetValues("X-Filer-Timestamp").Single();
            var sig = Convert.FromBase64String(request.Headers.GetValues("X-Filer-Signature").Single());
            Assert.Equal(expectedDeviceId, deviceId);

            var body = await request.Content!.ReadAsStringAsync(ct);
            using var requestJson = JsonDocument.Parse(body);
            Assert.Equal(expectedToken, requestJson.RootElement.GetProperty("refreshToken").GetString());
            var bodyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
            var msg = Encoding.UTF8.GetBytes($"{ts}\nPOST\n/oauth/google/refresh\n{bodyHash}");
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(expectedPubSpki, out _);
            Assert.True(verifier.VerifyData(msg, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            if (Revoked)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"access_token":"fresh_at_{{Calls}}","expires_in":3600,"token_type":"Bearer"}""",
                    Encoding.UTF8, "application/json"),
            };
        }
    }
}
