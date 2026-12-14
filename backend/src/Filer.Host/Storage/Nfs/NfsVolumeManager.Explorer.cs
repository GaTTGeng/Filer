namespace Filer.Host.Storage.Nfs;

public sealed partial class NfsVolumeManager
{
    // Resolve only a live mapping owned by this exact provider. Never use a
    // saved drive preference, host/export string or client-supplied native path.
    internal async Task<(string NativePath, CancellationToken Lifetime)> ResolveMappedDirectoryAsync(
        NfsStorageProvider provider, string path, CancellationToken cancellationToken)
    {
        if (!path.StartsWith('/') ||
            (path != StoragePath.Root && !path[1..].Split('/').All(ReadOnlyNfsDrive.Representable)))
            throw new StorageException(StorageErrorCode.InvalidPath,
                "此目录名无法映射到 Windows 盘符。", provider.VolumeId, path);

        await _poolGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            var letter = provider.MappedDriveLetter;
            if (letter is null || !provider.IsMounted || provider.ConnectionState != VolumeConnectionState.Connected ||
                !_sessions.TryGetValue(provider.VolumeId, out var current) || current != provider ||
                !_mappings.TryGetValue(provider, out var mapping) || mapping.Token.IsCancellationRequested)
            {
                throw new StorageException(StorageErrorCode.UnsupportedOperation,
                    "当前 NFS 卷没有可用的 Windows 盘符映射。", provider.VolumeId, path);
            }

            return (letter + path.Replace('/', '\\'), mapping.Token);
        }
        finally
        {
            _poolGate.Release();
        }
    }
}
