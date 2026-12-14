using System.Text.Json;
using System.Text.Json.Nodes;

namespace Filer.Host.Storage.Cloud;

internal sealed class GoogleDriveBinding(long id, string root, string fingerprint)
{
    internal long Id { get; } = id;
    internal string Root { get; } = root;
    internal string Fingerprint { get; } = fingerprint;
}

public sealed partial class CloudWebDavGatewayService
{
    internal async Task<string> GoogleDriveOperationAsync(
        GoogleDriveBinding mount, bool probe, GoogleDriveGrant? grant, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(grant is null ? 8 : 30));
        await _lifecycleGate.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            var status = GetStatus();
            if (!status.Running) return "Retry";
            GoogleDriveDeployment.CheckStorage(DataDirectory);
            using var client = CreateLocalAdminClient(status);
            client.MaxResponseContentBufferSize = 256 * 1024;
            var token = await SignInAdminAsync(client, timeout.Token).ConfigureAwait(false);
            return await GoogleDriveOperationAsync(client, token, mount, probe, grant, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal static async Task<string> GoogleDriveOperationAsync(HttpClient client, string token,
        GoogleDriveBinding mount, bool probe, GoogleDriveGrant? grant, CancellationToken cancellationToken)
    {
        if (grant is not null && grant.Fingerprint != mount.Fingerprint)
            throw new StorageException(StorageErrorCode.PermissionDenied,
                "请选择原来挂载的 Google 账号。若要使用其他账号，请新建挂载。");

        async Task<JsonObject> ReadAsync(CancellationToken ct)
        {
            var result = await SendAdminAsync(client, HttpMethod.Get, $"api/admin/storage/get?id={mount.Id}",
                token, null, ct).ConfigureAwait(false);
            if (result.Code == 200 && result.Data.ValueKind == JsonValueKind.Object &&
                result.Data.Deserialize<JsonObject>() is { } storage &&
                storage["id"]?.GetValue<long>() == mount.Id && storage["mount_path"]?.GetValue<string>() == mount.Root &&
                storage["driver"]?.GetValue<string>() == GoogleDriveAuthorization.Driver &&
                storage["disabled"]?.GetValue<bool>() == false && storage["webdav_policy"]?.GetValue<string>() == "native_proxy" &&
                JsonNode.Parse(storage["addition"]!.GetValue<string>()) is JsonObject addition &&
                addition["use_online_api"]?.GetValue<bool>() == false &&
                string.IsNullOrEmpty(addition["api_url_address"]?.GetValue<string>()) &&
                addition["root_folder_id"]?.GetValue<string>() == "root")
            {
                return storage;
            }
            throw new StorageException(StorageErrorCode.InvalidOperation, "网关挂载已变更，请检查后重试。");
        }

        async Task<string> ProbeAsync(CancellationToken ct)
        {
            // WebDAV flattens upstream failures into generic HTTP status text. OpenList
            // exposes the driver's original invalid_grant via its authenticated list API.
            var result = await SendAdminAsync(client, HttpMethod.Post, "api/fs/list", token,
                new { path = mount.Root, page = 1, per_page = 1, refresh = true }, ct).ConfigureAwait(false);
            if (result.Code == 500 && result.Message == "failed get objs: failed to list objs: invalid_grant")
                return "NeedsSignIn";
            return result.Code == 200 && result.Data.ValueKind == JsonValueKind.Object &&
                   result.Data.TryGetProperty("provider", out var provider) &&
                   provider.GetString() == GoogleDriveAuthorization.Driver ? "Connected" : "Retry";
        }

        var before = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            var status = before["status"]?.GetValue<string>();
            if (status == "invalid_grant") return "NeedsSignIn";
            return probe && status == "work" ? await ProbeAsync(cancellationToken).ConfigureAwait(false) : "Retry";
        }

        // Only replace the three local OAuth fields. Never recreate a storage on error.
        var next = before.DeepClone().AsObject();
        var fields = JsonNode.Parse(next["addition"]!.GetValue<string>())!.AsObject();
        foreach (var key in new[] { "client_id", "client_secret", "refresh_token" })
            fields[key] = (string)grant.Addition[key];
        next["addition"] = fields.ToJsonString();
        const string updatePath = "api/admin/storage/update";
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var update = await SendAdminAsync(client, HttpMethod.Post, updatePath, token, next, cancellationToken)
                .ConfigureAwait(false);
            if (update.Code == 200 &&
                await ReadAsync(cancellationToken).ConfigureAwait(false) is { } after &&
                SameSettings(after, next) && after["status"]?.GetValue<string>() == "work" &&
                await ProbeAsync(cancellationToken).ConfigureAwait(false) == "Connected") return "Connected";
        }
        catch (Exception) { /* The response may have been lost after a write. Reconcile below. */ }

        // OpenList writes before driver Init. Restore only a positively identified attempted
        // update, never unrelated changes. An old revoked grant can itself return an Init error.
        using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var restored = false;
        try
        {
            var observed = await ReadAsync(rollback.Token).ConfigureAwait(false);
            if (SameSettings(observed, next) && !SameSettings(observed, before))
            {
                await SendAdminAsync(client, HttpMethod.Post, updatePath, token, before, rollback.Token).ConfigureAwait(false);
                observed = await ReadAsync(rollback.Token).ConfigureAwait(false);
            }
            restored = SameSettings(observed, before);
        }
        catch (Exception) { /* Never return a raw admin or credential-bearing response. */ }

        throw new StorageException(StorageErrorCode.IoError, restored
            ? "未能验证新授权，原挂载配置已保留，请稍后重试。"
            : "已保留 Filer 挂载记录，但无法确认网关凭据，请检查后重试。");
    }

    private static bool SameSettings(JsonObject actual, JsonObject expected)
    {
        static JsonObject Normalize(JsonObject value)
        {
            var copy = value.DeepClone().AsObject();
            copy.Remove("modified");
            copy.Remove("status");
            copy["addition"] = JsonNode.Parse(copy["addition"]!.GetValue<string>());
            return copy;
        }

        return JsonNode.DeepEquals(Normalize(actual), Normalize(expected));
    }
}
