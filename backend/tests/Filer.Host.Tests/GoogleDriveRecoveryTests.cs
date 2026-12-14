using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Filer.Host.Storage;
using Filer.Host.Storage.Cloud;
using Xunit;

namespace Filer.Host.Tests;

public sealed class GoogleDriveRecoveryTests
{
    private const string Root = "/filer-1234567890abcdef1234567890abcdef";
    private const string InvalidGrant = "failed get objs: failed to list objs: invalid_grant";
    private static readonly GoogleDriveBinding Mount = new(47, Root, "original-subject");

    private static GoogleDriveGrant Grant(string subject = "original-subject") =>
        new(subject, new Dictionary<string, object>
        {
            ["client_id"] = "new-id",
            ["client_secret"] = "new-client-fixture",
            ["refresh_token"] = "new-grant-fixture",
            ["root_folder_id"] = "must-not-replace",
        });

    [Theory]
    [InlineData("invalid_grant", false, null, "NeedsSignIn", 0)]
    [InlineData("work", true, InvalidGrant, "NeedsSignIn", 1)]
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
            client, "admin-fixture", Mount, probe, null, CancellationToken.None);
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
            client, "admin-fixture", Mount, false, grant, CancellationToken.None));
        Assert.Equal(0, gateway.Probes);
        Assert.Equal(0, gateway.Writes);
    }

    [Fact]
    public async Task Reauthorize_ReplacesOnlyCredentialFieldsAndVerifiesRoot()
    {
        var gateway = new Gateway();
        using var client = gateway.Client();
        var result = await CloudWebDavGatewayService.GoogleDriveOperationAsync(
            client, "admin-fixture", Mount, false, Grant(), CancellationToken.None);
        Assert.Equal("Connected", result);
        Assert.Equal(1, gateway.Writes);
        Assert.Equal(1, gateway.Probes);
        Assert.Equal(47, gateway.Storage["id"]!.GetValue<int>());
        Assert.Equal(Root, gateway.Storage["mount_path"]!.GetValue<string>());
        Assert.Equal("private-label", gateway.Storage["remark"]!.GetValue<string>());
        var fields = gateway.Settings;
        Assert.Equal("new-grant-fixture", fields["refresh_token"]!.GetValue<string>());
        Assert.Equal("new-id", fields["client_id"]!.GetValue<string>());
        Assert.Equal("new-client-fixture", fields["client_secret"]!.GetValue<string>());
        Assert.Equal("root", fields["root_folder_id"]!.GetValue<string>());
        Assert.Equal(9, fields["chunk_size"]!.GetValue<int>());
        Assert.False(fields["use_online_api"]!.GetValue<bool>());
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
            client, "admin-fixture", Mount, false, Grant(), CancellationToken.None));
        Assert.Equal(writes, gateway.Writes);
        Assert.DoesNotContain("fixture", error.Message);
        if (restored)
        {
            Assert.Equal("old-grant-fixture", gateway.Settings["refresh_token"]!.GetValue<string>());
            Assert.Contains("原挂载配置已保留", error.Message);
        }
        else
        {
            Assert.Equal("edited-elsewhere", gateway.Storage["remark"]!.GetValue<string>());
            Assert.Contains("无法确认网关凭据", error.Message);
        }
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
            ["status"] = "invalid_grant",
            ["addition"] = JsonSerializer.Serialize(new
            {
                use_online_api = false, api_url_address = "", root_folder_id = "root",
                client_id = "old-id", client_secret = "old-client-fixture",
                refresh_token = "old-grant-fixture", chunk_size = 9,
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
                return Reply(200, Storage);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            if (request.RequestUri!.AbsolutePath == "/api/fs/list")
            {
                Probes++;
                Assert.Equal(Root, body["path"]!.GetValue<string>());
                Assert.Equal(1, body["per_page"]!.GetValue<int>());
                Assert.True(body["refresh"]!.GetValue<bool>());
                return ListingError is null ? Reply(200, new { provider = "GoogleDrive" }) : Reply(500, null, ListingError);
            }
            Assert.Equal("/api/admin/storage/update", request.RequestUri.AbsolutePath);
            Writes++;
            if (Scenario == "before-write") return Reply(500, null);
            Storage = body;
            if (Scenario == "concurrent-change") Storage["remark"] = "edited-elsewhere";
            var failed = Writes == 2 || Scenario == "init-failure";
            Storage["status"] = failed ? "invalid_grant" : "work";
            return Reply(failed ? 500 : 200, null);
        }

        private static HttpResponseMessage Reply(int code, object? data, string? message = null) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(new { code, message, data }) };
    }
}
