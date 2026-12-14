using System.Collections.Concurrent;

namespace Filer.Host.Storage.Cloud;

public sealed partial class CloudVolumeManager
{
    private readonly ConcurrentDictionary<string, byte> _signingIn = new(StringComparer.Ordinal);

    internal const string GoogleSubjectPrefix = "cloud:google-subject:";
    private static string SubjectKey(long id, string root) => $"{GoogleSubjectPrefix}{id}:{root}";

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
        return new GoogleDriveBinding(id, root, subject);
    }

    internal async Task<string?> GoogleDriveStatusAsync(string volumeId, bool probe, CancellationToken cancellationToken)
    {
        var mount = FindGoogleDrive(volumeId);
        if (mount is null) return null;
        try
        {
            return await _gatewayService!.GoogleDriveOperationAsync(mount, probe, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "Retry"; }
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
                var result = await _gatewayService.GoogleDriveOperationAsync(current, false, grant, cancellationToken)
                    .ConfigureAwait(false);
                if (result != "Connected") throw new StorageException(StorageErrorCode.IoError, "本机网关未连接，请重试。");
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
