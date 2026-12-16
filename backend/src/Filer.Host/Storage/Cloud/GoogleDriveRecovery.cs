using Filer.Host.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Filer.Host.Storage.Cloud;

internal sealed class GoogleDriveBinding(long id, string root, string fingerprint, string? handleId = null)
{
    internal long Id { get; } = id;
    internal string Root { get; } = root;
    internal string Fingerprint { get; } = fingerprint;
    internal string? HandleId { get; } = handleId;

    internal void RequireMatchingGrant(GoogleDriveGrant grant)
    {
        if (!string.Equals(grant.Fingerprint, Fingerprint, StringComparison.Ordinal))
            throw new StorageException(StorageErrorCode.PermissionDenied,
                "请选择原来挂载的 Google 账号。若要使用其他账号，请新建挂载。");
    }
}

internal enum GoogleDriveBrokerState { Ready, Retry, NeedsSignIn }

public sealed partial class CloudWebDavGatewayService
{
    internal async Task<string> GoogleDriveOperationAsync(
        GoogleDriveBinding mount, bool probe, GoogleDriveGrant? grant, string? handleId, string? brokerRenewUrl,
        CancellationToken cancellationToken)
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
            return await GoogleDriveOperationAsync(client, token, mount, probe, grant, handleId, brokerRenewUrl, timeout.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    internal async Task<GoogleDriveBrokerState> SyncGoogleDriveBrokerUrlAsync(
        GoogleDriveBinding mount, string brokerRenewUrl, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stage = "connect";
        var locked = false;
        void Report(string outcome, string? error = null) =>
            OperationLog.Write(_logger, "connection", "cloud.reconnect", stage, outcome, "google", error, target: "broker");
        try
        {
            await _lifecycleGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            locked = true;
            var status = GetStatus();
            if (!status.Running)
            {
                Report("failure", "connect");
                return GoogleDriveBrokerState.Retry;
            }

            stage = "endpoint_validate";
            GoogleDriveDeployment.CheckStorage(DataDirectory);
            stage = "request";
            using var client = CreateLocalAdminClient(status);
            client.MaxResponseContentBufferSize = 256 * 1024;
            var token = await SignInAdminAsync(client, timeout.Token).ConfigureAwait(false);
            var result = await SyncGoogleDriveBrokerUrlAsync(client, token, mount, brokerRenewUrl, timeout.Token, s => stage = s)
                .ConfigureAwait(false);
            if (result == GoogleDriveBrokerState.Retry) Report("failure", "provider");
            else if (result == GoogleDriveBrokerState.NeedsSignIn) Report("failure", "auth");
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Report("failure", ex is OperationCanceledException ? "timeout" : OperationLog.Failure(ex));
            throw;
        }
        finally
        {
            if (locked) _lifecycleGate.Release();
        }
    }

    internal static async Task<GoogleDriveBrokerState> SyncGoogleDriveBrokerUrlAsync(HttpClient client, string token,
        GoogleDriveBinding mount, string brokerRenewUrl, CancellationToken cancellationToken, Action<string>? stage = null)
    {
        stage?.Invoke("decode");
        if (string.IsNullOrWhiteSpace(mount.HandleId) || !GoogleDriveTokenBroker.IsLoopbackRenewUrl(brokerRenewUrl))
            return GoogleDriveBrokerState.Retry;

        var storage = await ReadGoogleDriveStorageAsync(client, token, mount, cancellationToken).ConfigureAwait(false);
        var fields = JsonNode.Parse(storage["addition"]!.GetValue<string>())!.AsObject();
        var expectedHandle = $"{GoogleDriveTokenBroker.HandlePrefix}{mount.HandleId}";
        if (fields["use_online_api"]?.GetValue<bool>() != true ||
            !string.Equals(fields["refresh_token"]?.GetValue<string>(), expectedHandle, StringComparison.Ordinal))
            return GoogleDriveBrokerState.Retry;

        var currentAddress = string.Equals(fields["api_url_address"]?.GetValue<string>(), brokerRenewUrl, StringComparison.Ordinal);
        var status = storage["status"]?.GetValue<string>();
        if (currentAddress && status == "work") return GoogleDriveBrokerState.Ready;
        if (currentAddress && IsInvalidGrantStatus(status)) return GoogleDriveBrokerState.NeedsSignIn;

        // An old address may have been loaded when OpenList initialized the driver.
        // Even with the new address persisted, a failed Init can leave it unusable.
        fields["api_url_address"] = brokerRenewUrl;
        fields["client_id"] = string.Empty;
        fields["client_secret"] = string.Empty;
        storage["addition"] = fields.ToJsonString();

        stage?.Invoke("driver");
        var result = await SendAdminAsync(client, HttpMethod.Post, "api/admin/storage/update", token, storage, cancellationToken)
            .ConfigureAwait(false);
        stage?.Invoke("verify");
        var observed = await ReadGoogleDriveStorageAsync(client, token, mount, cancellationToken).ConfigureAwait(false);
        var observedFields = JsonNode.Parse(observed["addition"]!.GetValue<string>())!.AsObject();
        if (observedFields["use_online_api"]?.GetValue<bool>() != true ||
            !string.Equals(observedFields["api_url_address"]?.GetValue<string>(), brokerRenewUrl, StringComparison.Ordinal) ||
            !string.Equals(observedFields["refresh_token"]?.GetValue<string>(), expectedHandle, StringComparison.Ordinal))
            return GoogleDriveBrokerState.Retry;

        status = observed["status"]?.GetValue<string>();
        if (IsInvalidGrantStatus(status)) return GoogleDriveBrokerState.NeedsSignIn;
        return result.Code == 200 && status == "work" ? GoogleDriveBrokerState.Ready : GoogleDriveBrokerState.Retry;
    }

    private static async Task<JsonObject> ReadGoogleDriveStorageAsync(HttpClient client, string token,
        GoogleDriveBinding mount, CancellationToken ct)
    {
        var result = await SendAdminAsync(client, HttpMethod.Get, $"api/admin/storage/get?id={mount.Id}",
            token, null, ct).ConfigureAwait(false);
        if (result.Code == 200 && result.Data.ValueKind == JsonValueKind.Object &&
            result.Data.Deserialize<JsonObject>() is { } storage &&
            storage["id"]?.GetValue<long>() == mount.Id && storage["mount_path"]?.GetValue<string>() == mount.Root &&
            storage["driver"]?.GetValue<string>() == GoogleDriveAuthorization.Driver &&
            storage["disabled"]?.GetValue<bool>() == false && storage["webdav_policy"]?.GetValue<string>() == "native_proxy" &&
            JsonNode.Parse(storage["addition"]!.GetValue<string>()) is JsonObject addition &&
            addition["root_folder_id"]?.GetValue<string>() == "root" &&
            IsValidGoogleDriveAddition(addition))
        {
            return storage;
        }
        throw new StorageException(StorageErrorCode.InvalidOperation, "网关挂载已变更，请检查后重试。");
    }


    internal static async Task<string> GoogleDriveOperationAsync(HttpClient client, string token,
        GoogleDriveBinding mount, bool probe, GoogleDriveGrant? grant, string? handleId, string? brokerRenewUrl,
        CancellationToken cancellationToken)
    {
        if (grant is not null) mount.RequireMatchingGrant(grant);

        async Task<string> ProbeAsync(CancellationToken ct)
        {
            // WebDAV flattens upstream failures into generic HTTP status text. OpenList
            // exposes the driver's original invalid_grant via its authenticated list API.
            var result = await SendAdminAsync(client, HttpMethod.Post, "api/fs/list", token,
                new { path = mount.Root, page = 1, per_page = 1, refresh = true }, ct).ConfigureAwait(false);
            if (result.Code == 500 && IsInvalidGrantMessage(result.Message))
                return "NeedsSignIn";
            return result.Code == 200 && result.Data.ValueKind == JsonValueKind.Object &&
                   result.Data.TryGetProperty("provider", out var provider) &&
                   provider.GetString() == GoogleDriveAuthorization.Driver ? "Connected" : "Retry";
        }

        var before = await ReadGoogleDriveStorageAsync(client, token, mount, cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            var status = before["status"]?.GetValue<string>();
            if (IsInvalidGrantStatus(status)) return "NeedsSignIn";
            return probe && status == "work" ? await ProbeAsync(cancellationToken).ConfigureAwait(false) : "Retry";
        }

        if (string.IsNullOrWhiteSpace(handleId) || !GoogleDriveTokenBroker.IsLoopbackRenewUrl(brokerRenewUrl))
            throw new StorageException(StorageErrorCode.InvalidOperation, "本地令牌刷新代理未就绪，请重试。");

        var next = before.DeepClone().AsObject();
        var fields = JsonNode.Parse(next["addition"]!.GetValue<string>())!.AsObject();
        fields["use_online_api"] = true;
        fields["api_url_address"] = brokerRenewUrl;
        fields["client_id"] = string.Empty;
        fields["client_secret"] = string.Empty;
        fields["refresh_token"] = $"{GoogleDriveTokenBroker.HandlePrefix}{handleId}";
        next["addition"] = fields.ToJsonString();
        const string updatePath = "api/admin/storage/update";
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var update = await SendAdminAsync(client, HttpMethod.Post, updatePath, token, next, cancellationToken)
                .ConfigureAwait(false);
            if (update.Code == 200 &&
                await ReadGoogleDriveStorageAsync(client, token, mount, cancellationToken).ConfigureAwait(false) is { } after &&
                SameSettings(after, next) && after["status"]?.GetValue<string>() == "work" &&
                await ProbeAsync(cancellationToken).ConfigureAwait(false) == "Connected") return "Connected";
        }
        catch (Exception) { /* The response may have been lost after a write. Reconcile below. */ }

        using var rollback = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var restored = false;
        try
        {
            var observed = await ReadGoogleDriveStorageAsync(client, token, mount, rollback.Token).ConfigureAwait(false);
            if (SameSettings(observed, next) && !SameSettings(observed, before))
            {
                await SendAdminAsync(client, HttpMethod.Post, updatePath, token, before, rollback.Token).ConfigureAwait(false);
                observed = await ReadGoogleDriveStorageAsync(client, token, mount, rollback.Token).ConfigureAwait(false);
            }
            restored = SameSettings(observed, before);
        }
        catch (Exception) { /* Never return a raw admin or credential-bearing response. */ }

        throw new StorageException(StorageErrorCode.IoError, restored
            ? "未能验证新授权，原挂载配置已保留，请稍后重试。"
            : "已保留 Filer 挂载记录，但无法确认网关凭据，请检查后重试。");
    }

    private static bool IsValidGoogleDriveAddition(JsonObject addition)
    {
        var online = addition["use_online_api"]?.GetValue<bool>() == true;
        var apiUrl = addition["api_url_address"]?.GetValue<string>();
        if (online)
        {
            return GoogleDriveTokenBroker.IsLoopbackRenewUrl(apiUrl);
        }
        return string.IsNullOrEmpty(apiUrl);
    }

    private static bool IsInvalidGrantStatus(string? status) =>
        status is "invalid_grant" or "failed to refresh token: invalid_grant";

    private static bool IsInvalidGrantMessage(string? message) =>
        message is "failed get objs: failed to list objs: invalid_grant"
            or "failed get objs: failed to list objs: failed to refresh token: invalid_grant";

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
