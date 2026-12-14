using Microsoft.Extensions.Logging;

namespace Filer.Host.Storage.Nfs;

public sealed partial class NfsVolumeManager
{
    private readonly INfsDriveHost? _driveHost;
    // The session pool gate serializes mappings, provider replacement and disposal.
    private readonly Dictionary<NfsStorageProvider, Mapping> _mappings = new();

    public async Task<StorageVolumeDto> SetDriveAsync(string volumeId, string driveLetter, bool map,
        CancellationToken cancellationToken = default, bool allowWrite = false)
    {
        var id = StoragePath.ValidateVolumeId(volumeId);
        if (driveLetter is not ("W:" or "V:" or "U:" or "T:"))
            throw new StorageException(StorageErrorCode.InvalidPath, "请选择 W:、V:、U: 或 T:。", id);

        await _poolGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!_sessions.TryGetValue(id, out var provider))
                throw new StorageException(StorageErrorCode.VolumeNotFound, "找不到已挂载的 NFS 卷。", id);

            if (map)
            {
                // Never infer write consent from a saved mount or a stale UI snapshot.
                if (allowWrite == provider.Config.ReadOnly)
                    throw new StorageException(StorageErrorCode.PermissionDenied, "请确认当前挂载的盘符读写权限。", id);
                if (allowWrite && provider.Config.DirectoryCache)
                    throw new StorageException(StorageErrorCode.UnsupportedOperation, "读写盘符需要关闭目录缓存后重新挂载。", id);
                AttachDrive(provider, driveLetter);
            }
            else
            {
                if (provider.MappedDriveLetter != driveLetter)
                    throw new StorageException(StorageErrorCode.InvalidOperation, "盘符与当前卷不匹配，请刷新后重试。", id);
                DetachDrive(provider);
            }

            _registry.NotifyUpdated(provider);
            return provider.ToVolumeDtoSnapshot();
        }
        finally
        {
            _poolGate.Release();
        }
    }

    private void AttachDrive(NfsStorageProvider provider, string letter)
    {
        var id = provider.VolumeId;
        if (_driveHost == null || provider.Config.Protocol != NfsConfigValidator.DefaultProtocol)
            throw new StorageException(StorageErrorCode.UnsupportedOperation, "仅 Windows 桌面端的 NFSv3 卷支持盘符映射。", id);
        if (!provider.IsMounted || provider.ConnectionState != VolumeConnectionState.Connected)
            throw new StorageException(StorageErrorCode.VolumeNotMounted, "请先重新连接 NFS 卷。", id);
        if (_mappings.ContainsKey(provider) || _mappings.Keys.Any(p => p.MappedDriveLetter == letter) ||
            _registry.TryGetProvider($"vol-local-{char.ToLowerInvariant(letter[0])}", out _))
            throw new StorageException(StorageErrorCode.AlreadyExists, "该卷或盘符已被占用。", id);

        var mapping = new Mapping(this, provider);
        try
        {
            mapping.Instance = _driveHost.Mount(provider, letter, mapping.Token, mapping.Stop);
            if (mapping.Token.IsCancellationRequested || !provider.IsMounted ||
                provider.ConnectionState != VolumeConnectionState.Connected)
                throw new StorageException(StorageErrorCode.VolumeNotMounted, "映射时 NFS 连接或盘符已断开。", id);

            _mappings.Add(provider, mapping);
            provider.MappedDriveLetter = letter;
        }
        catch
        {
            mapping.Dispose();
            throw;
        }
    }

    private void DetachDrive(NfsStorageProvider provider)
    {
        if (!_mappings.Remove(provider, out var mapping)) return;
        provider.MappedDriveLetter = null;
        mapping.Dispose();
    }

    private sealed class Mapping : IDisposable
    {
        private readonly NfsVolumeManager _owner;
        private readonly NfsStorageProvider _provider;
        private readonly CancellationTokenSource _lifetime = new();
        private bool _stopped;

        internal Mapping(NfsVolumeManager owner, NfsStorageProvider provider)
        {
            _owner = owner;
            _provider = provider;
            _provider.ConnectionStateChanged += OnStateChanged;
        }

        internal IDisposable? Instance { get; set; }
        internal CancellationToken Token => _lifetime.Token;

        private void OnStateChanged(NfsConnectionStateChangedEventDto evt)
        {
            if (evt.State != VolumeConnectionState.Connected) Stop();
        }

        // A disconnect can arrive inside a native read. Revoke access immediately but never
        // wait for the mounted instance to close from its own callback thread.
        private bool Revoke()
        {
            lock (_lifetime)
            {
                if (_stopped) return false;
                _stopped = true;
                _lifetime.Cancel();
                return true;
            }
        }

        internal void Stop()
        {
            if (!Revoke()) return;
            _ = Task.Run(async () =>
            {
                await _owner._poolGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_owner._mappings.GetValueOrDefault(_provider) != this) return;
                    _owner.DetachDrive(_provider);
                    _owner._registry.NotifyUpdated(_provider);
                }
                finally
                {
                    _owner._poolGate.Release();
                }
            });
        }

        public void Dispose()
        {
            _provider.ConnectionStateChanged -= OnStateChanged;
            Revoke();
            try { Instance?.Dispose(); }
            catch (Exception ex)
            {
                _owner._logger.LogWarning(ex, "Error closing drive for {Id}. Access revoked.", _provider.VolumeId);
            }
            _lifetime.Dispose();
        }
    }
}
