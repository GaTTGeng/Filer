using System.Collections.Concurrent;
using Filer.Host.Config;
using Filer.Host.Diagnostics;

namespace Filer.Host.Storage.Cloud;

public sealed partial class CloudVolumeManager
{
    private readonly ConcurrentDictionary<string, byte> _signingIn = new(StringComparer.Ordinal);
    private readonly object _googleBrokerLock = new();
    private GoogleDriveTokenBroker? _googleTokenBroker;

    internal const string GoogleSubjectPrefix = "cloud:google-subject:";
    internal const string GoogleHandlePrefix = "cloud:google-handle:";
    private static string SubjectKey(long id, string root) => $"{GoogleSubjectPrefix}{id}:{root}";
    private static string HandleKey(long id, string root) => $"{GoogleHandlePrefix}{id}:{root}";

    private GoogleDriveTokenBroker EnsureGoogleTokenBroker(string relayOrigin)
    {
        lock (_googleBrokerLock)
        {
            ThrowIfDisposed();
            _googleTokenBroker ??= new GoogleDriveTokenBroker(_configStore, relayOrigin, _httpClientFactory?.Invoke(), _logger);
            return _googleTokenBroker;
        }
    }

    private string? PrepareGoogleBrokerForStartup()
    {
        if (_disposed || _gatewayService is null) return null;
        var stage = "endpoint_validate";
        try
        {
            var google = GoogleClient;
            if (google is null || !_configStore.GetSnapshot().SavedCloudMounts.Any(saved =>
                FindGoogleDrive(saved.VolumeId)?.HandleId is { } handle &&
                _configStore.HasCredential(GoogleDriveTokenBroker.CredentialKey(handle))))
                return null;

            GoogleDriveDeployment.CheckStorage(_gatewayService.DataDirectory);
            stage = "loopback_start";
            var renewUrl = EnsureGoogleTokenBroker(google.RelayOrigin).RenewUrl;
            OperationLog.Write(_logger, "connection", "cloud.reconnect", stage, "success", "google", target: "broker");
            return renewUrl;
        }
        catch (Exception ex)
        {
            // Keep other cloud drives available if this Google-specific check fails.
            OperationLog.Write(_logger, "connection", "cloud.reconnect", stage, "failure", "google",
                OperationLog.Failure(ex), target: "broker");
            return null;
        }
    }

    private void DisposeGoogleTokenBroker()
    {
        GoogleDriveTokenBroker? broker;
        lock (_googleBrokerLock)
        {
            broker = _googleTokenBroker;
            _googleTokenBroker = null;
        }
        broker?.Dispose();
    }

    private GoogleDriveBinding? FindGoogleDrive(string volumeId)
    {
        if (_gatewayService is null || !volumeId.StartsWith(ManagedVolumePrefix, StringComparison.Ordinal) ||
            !long.TryParse(volumeId.AsSpan(ManagedVolumePrefix.Length), out var id) || id <= 0 ||
            volumeId != $"{ManagedVolumePrefix}{id}") return null;

        var saved = _configStore.GetSnapshot().SavedCloudMounts.FirstOrDefault(m => m.VolumeId == volumeId);
        if (saved?.CredentialKey != CloudWebDavGatewayService.ManagedCredentialKey ||
            !_gatewayService.IsGatewayEndpoint(saved.Config.Endpoint) ||
            saved.Config.BucketOrRoot is not { } root || !root.StartsWith("/filer-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(root.AsSpan(7), "N", out var suffix) || root != $"/filer-{suffix:N}" ||
            !_configStore.TryGetCredential(SubjectKey(id, root), out var subject) || subject is not { Length: 64 })
            return null;

        _configStore.TryGetCredential(HandleKey(id, root), out var handleId);
        return new GoogleDriveBinding(id, root, subject, string.IsNullOrWhiteSpace(handleId) ? null : handleId);
    }

    private async Task<GoogleDriveBrokerState> GetGoogleDriveBrokerStateAsync(string volumeId, CancellationToken cancellationToken)
    {
        var mount = FindGoogleDrive(volumeId);
        if (mount?.HandleId is null || _gatewayService is null) return GoogleDriveBrokerState.Ready;
        var google = GoogleClient;
        if (google is null) return GoogleDriveBrokerState.Retry;
        var broker = EnsureGoogleTokenBroker(google.RelayOrigin);
        return await _gatewayService.SyncGoogleDriveBrokerUrlAsync(mount, broker.RenewUrl, cancellationToken)
            .ConfigureAwait(false);
    }

    private Task EnsureGoogleDriveBrokerReadyAsync(string volumeId, CancellationToken cancellationToken) =>
        EnsureGoogleDriveBrokerReadyAsync(volumeId, GetGoogleDriveBrokerStateAsync, cancellationToken);

    internal static async Task EnsureGoogleDriveBrokerReadyAsync(string volumeId,
        Func<string, CancellationToken, Task<GoogleDriveBrokerState>> check, CancellationToken cancellationToken)
    {
        GoogleDriveBrokerState state;
        try
        {
            state = await check(volumeId, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var code = ex is StorageException storage ? storage.ErrorCode :
                ex is OperationCanceledException ? StorageErrorCode.NetworkTimeout : StorageErrorCode.IoError;
            throw new StorageException(code, "无法检查 Google Drive 授权：本机网关或授权服务暂不可用，请重试。",
                volumeId, retryable: true);
        }

        switch (state)
        {
            case GoogleDriveBrokerState.NeedsSignIn:
                throw new StorageException(StorageErrorCode.PermissionDenied, "Google Drive 授权已失效，请重新登录。", volumeId);
            case GoogleDriveBrokerState.Retry:
                throw new StorageException(StorageErrorCode.IoError, "本机网关未能确认 Google Drive 授权状态，请重试。", volumeId, retryable: true);
        }
    }

    private void DeleteGoogleDriveCredentials(long storageId, string root)
    {
        var subject = SubjectKey(storageId, root);
        if (_configStore.HasCredential(subject)) _configStore.DeleteCredential(subject);

        var handleKey = HandleKey(storageId, root);
        if (_configStore.TryGetCredential(handleKey, out var handleId) && !string.IsNullOrWhiteSpace(handleId))
        {
            GoogleDriveTokenBroker.DeleteCredential(_configStore, handleId);
        }
        if (_configStore.HasCredential(handleKey)) _configStore.DeleteCredential(handleKey);
    }

    internal async Task<string?> GoogleDriveStatusAsync(string volumeId, bool probe, CancellationToken cancellationToken)
    {
        var mount = FindGoogleDrive(volumeId);
        if (mount is null) return null;
        try
        {
            var brokerState = await GetGoogleDriveBrokerStateAsync(volumeId, cancellationToken).ConfigureAwait(false);
            var status = brokerState switch
            {
                GoogleDriveBrokerState.NeedsSignIn => "NeedsSignIn",
                GoogleDriveBrokerState.Retry => "Retry",
                _ => await _gatewayService!.GoogleDriveOperationAsync(mount, probe, null, mount.HandleId, null, cancellationToken)
                    .ConfigureAwait(false),
            };
            if (status == "NeedsSignIn" || (probe && status == "Retry"))
                OperationLog.Write(_logger, "connection", "cloud.googleDriveStatus", "connection", "failure",
                    "google", status == "NeedsSignIn" ? "auth" : "provider");
            return status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            OperationLog.Write(_logger, "connection", "cloud.googleDriveStatus", "connection", "failure",
                "google", ex is OperationCanceledException ? "timeout" : OperationLog.Failure(ex));
            return "Retry";
        }
    }

    internal static void PublishReauthorizedGoogleDriveCredential(AppConfigStore store,
        GoogleDriveBinding mount, string handleId, GoogleDriveGrant grant)
    {
        // OpenList can renew without the mount gate. Check the account before replacing its credential.
        mount.RequireMatchingGrant(grant);
        GoogleDriveTokenBroker.SaveCredential(store, new GoogleDriveRelayCredential(
            handleId, grant.Fingerprint, grant.DeviceId, grant.DevicePrivateKeyPkcs8Base64,
            grant.RefreshToken, grant.Email));
    }

    internal async Task<bool> SignInAgainAsync(string volumeId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var mount = FindGoogleDrive(volumeId)
            ?? throw new StorageException(StorageErrorCode.InvalidOperation, "未找到原 Google Drive 挂载。");
        var google = GoogleClient
            ?? throw new StorageException(StorageErrorCode.UnsupportedOperation, GoogleDriveAuthorization.Unavailable);
        if (!_signingIn.TryAdd(volumeId, 0))
            throw new StorageException(StorageErrorCode.InvalidOperation, "正在登录，请稍候。");
        try
        {
            await _gatewayService!.EnsureRunningAsync(autoInstall: false, cancellationToken).ConfigureAwait(false);
            GoogleDriveDeployment.CheckStorage(_gatewayService.DataDirectory);
            var grant = await google.SignInAsync(cancellationToken).ConfigureAwait(false);
            if (grant is null) return false;

            // Leave other mounts usable during consent. Serialize the actual mutation with
            // removal and refuse to update a different mount after a delayed callback.
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var current = FindGoogleDrive(volumeId);
                if (current?.Root != mount.Root || current.Fingerprint != mount.Fingerprint)
                    throw new StorageException(StorageErrorCode.InvalidOperation, "挂载已变更，请检查后重试。");

                var broker = EnsureGoogleTokenBroker(google.RelayOrigin);
                var handleId = current.HandleId ?? Guid.NewGuid().ToString("N");
                var previousCred = GoogleDriveTokenBroker.TryLoadCredential(_configStore, handleId);
                PublishReauthorizedGoogleDriveCredential(_configStore, current, handleId, grant);
                try
                {
                    var result = await _gatewayService.GoogleDriveOperationAsync(
                        current, false, grant, handleId, broker.RenewUrl, cancellationToken).ConfigureAwait(false);
                    if (result != "Connected") throw new StorageException(StorageErrorCode.IoError, "本机网关未连接，请重试。");
                    if (current.HandleId != handleId)
                    {
                        _configStore.SetCredential(HandleKey(current.Id, current.Root), handleId);
                    }
                }
                catch
                {
                    if (previousCred is not null) GoogleDriveTokenBroker.SaveCredential(_configStore, previousCred);
                    else GoogleDriveTokenBroker.DeleteCredential(_configStore, handleId);
                    throw;
                }
            }
            finally
            {
                _gate.Release();
            }

            if (!_providers.ContainsKey(volumeId))
            {
                await ReconnectCoreAsync(volumeId, preserveAutoMount: true, cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (StorageException) { throw; }
        catch (Exception)
        {
            throw new StorageException(StorageErrorCode.IoError, "未能确认 Google Drive 连接，请检查网络后重试。");
        }
        finally
        {
            _signingIn.TryRemove(volumeId, out _);
        }
    }
}
