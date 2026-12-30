using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class GoogleDriveRecoveryTests
{
    private const string Root = "/filer-1234567890abcdef1234567890abcdef";
    private const string InvalidGrant = "failed get objs: failed to list objs: failed to refresh token: invalid_grant";
    private const string RenewUrl = "http://127.0.0.1:54321/oauth/google/renew/0123456789abcdef0123456789abcdef";
    private static readonly GoogleDriveBinding Mount = new(47, Root, "original-subject", "oldhandle");

    private static GoogleDriveGrant Grant(string subject = "original-subject") =>
        new(subject, "new-refresh-fixture", "new-access-fixture", 3600, "alice@gmail.com", "dev-1", "pk-fixture");

    [Fact]
    public async Task BrokerReadiness_DistinguishesExplicitReauthorizationFromGatewayFailureAndCancellation()
    {
        var denied = await Assert.ThrowsAsync<StorageException>(() =>
            CloudVolumeManager.EnsureGoogleDriveBrokerReadyAsync("fixture", (_, _) =>
                Task.FromResult(GoogleDriveBrokerState.NeedsSignIn), CancellationToken.None));
        Assert.Contains("授权已失效，请重新登录", denied.Message);
        Assert.Equal(StorageErrorCode.PermissionDenied, denied.ErrorCode);
        var retry = await Assert.ThrowsAsync<StorageException>(() =>
            CloudVolumeManager.EnsureGoogleDriveBrokerReadyAsync("fixture", (_, _) =>
                Task.FromResult(GoogleDriveBrokerState.Retry), CancellationToken.None));
        Assert.Contains("请重试", retry.Message);
        Assert.DoesNotContain("重新登录", retry.Message);
        var failure = await Assert.ThrowsAsync<StorageException>(() =>
            CloudVolumeManager.EnsureGoogleDriveBrokerReadyAsync("fixture", (_, _) =>
                throw new HttpRequestException("private fixture token"), CancellationToken.None));
        Assert.Contains("本机网关或授权服务", failure.Message);
        Assert.DoesNotContain("private fixture token", failure.ToString());
        Assert.DoesNotContain("重新登录", failure.Message);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CloudVolumeManager.EnsureGoogleDriveBrokerReadyAsync("fixture", (_, _) =>
                Task.FromResult(GoogleDriveBrokerState.Ready), cancel.Token));
    }

    [Theory]
    [InlineData("invalid_grant", false, null, "NeedsSignIn", 0)]
    [InlineData("failed to refresh token: invalid_grant", false, null, "NeedsSignIn", 0)]
    [InlineData("work", true, InvalidGrant, "NeedsSignIn", 1)]
    [InlineData("work", true, "failed get objs: failed to list objs: invalid_grant", "NeedsSignIn", 1)]
    [InlineData("work", false, InvalidGrant, "Retry", 0)]
    [InlineData("work", true, "invalid_grant in file name", "Retry", 1)]
    [InlineData("work", true, "HTTP 401", "Retry", 1)]
    [InlineData("work", true, "network timeout", "Retry", 1)]
    [InlineData("work", true, null, "Connected", 1)]
    [InlineData("network timeout", true, null, "Retry", 0)]
    public async Task Status_RequiresExplicitEvidenceAndNeverWrites(
        string status, bool probe, string? error, string expected, int probes)
    {
        var gateway = new Gateway { ListingError = error };
        gateway.Storage["status"] = status;
        using var client = gateway.Client();
        var result = await CloudWebDavGatewayService.GoogleDriveOperationAsync(
            client, "admin-fixture", Mount, probe, null, Mount.HandleId, null, CancellationToken.None);
        Assert.Equal(expected, result);
        Assert.Equal(probes, gateway.Probes);
        Assert.Equal(0, gateway.Writes);
    }

    [Theory]
    [InlineData("different-account")]
    [InlineData("different-root")]
    [InlineData("other-provider")]
    [InlineData("unmanaged")]
    public async Task MismatchedBinding_DoesNotTouchStorage(string scenario)
    {
        var gateway = new Gateway();
        if (scenario == "different-root") gateway.Storage["mount_path"] = "/other";
        if (scenario == "other-provider") gateway.Storage["driver"] = "Onedrive";
        if (scenario == "unmanaged") gateway.Storage["webdav_policy"] = "302_redirect";
        using var client = gateway.Client();
        var grant = scenario == "different-account" ? Grant("other-subject") : Grant();
        await Assert.ThrowsAsync<StorageException>(() => CloudWebDavGatewayService.GoogleDriveOperationAsync(
            client, "admin-fixture", Mount, false, grant, "newhandle", RenewUrl, CancellationToken.None));
        Assert.Equal(0, gateway.Probes);
        Assert.Equal(0, gateway.Writes);
    }

    [Fact]
    public async Task Reauthorize_WritesRelayHandleAndVerifiesRootWithoutSecrets()
    {
        var gateway = new Gateway();
        using var client = gateway.Client();
        var result = await CloudWebDavGatewayService.GoogleDriveOperationAsync(
            client, "admin-fixture", Mount, false, Grant(), "newhandle", RenewUrl, CancellationToken.None);
        Assert.Equal("Connected", result);
        Assert.Equal(1, gateway.Writes);
        Assert.Equal(1, gateway.Probes);
        Assert.Equal(47, gateway.Storage["id"]!.GetValue<int>());
        Assert.Equal(Root, gateway.Storage["mount_path"]!.GetValue<string>());
        Assert.Equal("private-label", gateway.Storage["remark"]!.GetValue<string>());
        var fields = gateway.Settings;
        Assert.Equal("filer-gd:newhandle", fields["refresh_token"]!.GetValue<string>());
        Assert.Equal(string.Empty, fields["client_id"]!.GetValue<string>());
        Assert.Equal(string.Empty, fields["client_secret"]!.GetValue<string>());
        Assert.Equal(RenewUrl, fields["api_url_address"]!.GetValue<string>());
        Assert.True(fields["use_online_api"]!.GetValue<bool>());
        Assert.Equal("root", fields["root_folder_id"]!.GetValue<string>());
        Assert.Equal(9, fields["chunk_size"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("before-write", 1, true)]
    [InlineData("init-failure", 2, true)]
    [InlineData("read-failure", 2, true)]
    [InlineData("concurrent-change", 1, false)]
    public async Task FailedUpdate_OnlyRestoresAnUnchangedAttempt(string scenario, int writes, bool restored)
    {
        var gateway = new Gateway { Scenario = scenario, ListingError = "network timeout" };
        using var client = gateway.Client();
        var error = await Assert.ThrowsAsync<StorageException>(() => CloudWebDavGatewayService.GoogleDriveOperationAsync(
            client, "admin-fixture", Mount, false, Grant(), "newhandle", RenewUrl, CancellationToken.None));
        Assert.Equal(writes, gateway.Writes);
        Assert.DoesNotContain("fixture", error.Message);
        if (restored)
        {
            Assert.Equal("filer-gd:oldhandle", gateway.Settings["refresh_token"]!.GetValue<string>());
            Assert.Contains("原挂载配置已保留", error.Message);
        }
        else
        {
            Assert.Equal("edited-elsewhere", gateway.Storage["remark"]!.GetValue<string>());
            Assert.Contains("无法确认网关凭据", error.Message);
        }
    }

    [Theory]
    [InlineData(false, "connection refused", null, "Ready", 1)]
    [InlineData(true, "connection refused", null, "Ready", 1)]
    [InlineData(true, "work", null, "Ready", 0)]
    [InlineData(false, "work", "rejected", "Retry", 1)]
    [InlineData(false, "work", "ignored", "Retry", 1)]
    [InlineData(false, "work", "init-network-failure", "Retry", 1)]
    [InlineData(false, "work", "init-failure", "NeedsSignIn", 1)]
    [InlineData(true, "invalid_grant", null, "NeedsSignIn", 0)]
    public async Task RestartSync_RequiresCurrentAddressAndInitializedDriver(
        bool currentAddress, string status, string? scenario, string expected, int writes)
    {
        var gateway = new Gateway { Scenario = scenario };
        gateway.Storage["status"] = status;
        if (currentAddress)
        {
            var settings = gateway.Settings;
            settings["api_url_address"] = RenewUrl;
            gateway.Storage["addition"] = settings.ToJsonString();
        }
        using var client = gateway.Client();
        var state = await CloudWebDavGatewayService.SyncGoogleDriveBrokerUrlAsync(
            client, "admin-fixture", Mount, RenewUrl, CancellationToken.None);
        Assert.Equal(expected, state.ToString());
        Assert.Equal(writes, gateway.Writes);
        Assert.Equal("filer-gd:oldhandle", gateway.Settings["refresh_token"]!.GetValue<string>());
        if (state == GoogleDriveBrokerState.Ready)
            Assert.Equal(RenewUrl, gateway.Settings["api_url_address"]!.GetValue<string>());
    }

    [Fact]
    public async Task RestartSync_DoesNotChangeAnotherCredential()
    {
        var gateway = new Gateway();
        var settings = gateway.Settings;
        settings["refresh_token"] = "filer-gd:another";
        gateway.Storage["addition"] = settings.ToJsonString();
        using var client = gateway.Client();
        Assert.Equal(GoogleDriveBrokerState.Retry, await CloudWebDavGatewayService.SyncGoogleDriveBrokerUrlAsync(
            client, "admin-fixture", Mount, RenewUrl, CancellationToken.None));
        Assert.Equal(0, gateway.Writes);
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public string? Scenario { get; init; }
        public string? ListingError { get; init; }
        public int Probes { get; private set; }
        public int Writes { get; private set; }
        public JsonObject Storage { get; private set; } = new()
        {
            ["driver"] = "GoogleDrive", ["id"] = 47, ["mount_path"] = Root,
            ["remark"] = "private-label", ["disabled"] = false, ["webdav_policy"] = "native_proxy",
            ["status"] = "failed to refresh token: invalid_grant",
            ["addition"] = JsonSerializer.Serialize(new
            {
                use_online_api = true,
                api_url_address = "http://127.0.0.1:50001/oauth/google/renew/oldsecret00000000",
                root_folder_id = "root",
                client_id = "",
                client_secret = "",
                refresh_token = "filer-gd:oldhandle",
                chunk_size = 9,
            }),
        };
        public JsonObject Settings => JsonNode.Parse(Storage["addition"]!.GetValue<string>())!.AsObject();
        public HttpClient Client() => new(this) { BaseAddress = new Uri("http://127.0.0.1:54444/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("admin-fixture", request.Headers.GetValues("Authorization").Single());
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/admin/storage/get?id=47", request.RequestUri!.PathAndQuery);
                return Response(200, "", Storage);
            }
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (request.RequestUri!.AbsolutePath == "/api/fs/list")
            {
                Probes++;
                Assert.Equal(Root, JsonDocument.Parse(body).RootElement.GetProperty("path").GetString());
                return ListingError is null
                    ? Response(200, "", new { provider = "GoogleDrive", content = Array.Empty<object>() })
                    : Response(500, ListingError, null);
            }
            Assert.Equal("/api/admin/storage/update", request.RequestUri.AbsolutePath);
            Writes++;
            var incoming = JsonNode.Parse(body)!.AsObject();
            if (Scenario == "before-write" && Writes == 1) throw new HttpRequestException("lost before write");
            if (Scenario == "concurrent-change" && Writes == 1)
            {
                Storage["remark"] = "edited-elsewhere";
                return Response(500, "conflict", null);
            }
            if (Scenario == "rejected") return Response(500, "update rejected", null);
            if (Scenario == "ignored") return Response(200, "", null);
            Storage = incoming;
            Storage["status"] = Scenario switch
            {
                "init-failure" when Writes == 1 => "failed to refresh token: invalid_grant",
                "init-network-failure" => "connection refused",
                _ => "work",
            };
            if (Scenario == "read-failure" && Writes == 1) throw new HttpRequestException("lost after write");
            return Response(200, "", null);
        }

        private static HttpResponseMessage Response(int code, string message, object? data) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { code, message, data }),
                    Encoding.UTF8,
                    "application/json"),
            };
    }
}
