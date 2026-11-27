namespace Filer.Host.Storage;

/// <summary>
/// Unified virtual filesystem provider abstraction implemented by Local, NFS, and future storage backends.
/// All path parameters use canonical virtual paths starting with '/' where '/' is the volume root.
/// </summary>
public interface IStorageProvider
{
    string VolumeId { get; }
    StorageCategory Category { get; }
    StorageCapabilities Capabilities { get; }

    Task<StorageVolumeDto> GetVolumeInfoAsync(CancellationToken cancellationToken = default);

    Task<DirectoryListingDto> ListDirectoryAsync(
        string path,
        ListDirectoryOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<FileNodeDto> GetNodeAsync(
        string path,
        CancellationToken cancellationToken = default);

    Task<FileNodeDto> CreateDirectoryAsync(
        string path,
        CreateDirectoryOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<FileNodeDto> CreateFileAsync(
        string path,
        CreateFileOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<FileNodeDto> MoveAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default);

    Task<FileNodeDto> CopyAsync(
        string sourcePath,
        string destinationPath,
        ConflictResolution conflictResolution = ConflictResolution.Fail,
        CancellationToken cancellationToken = default) =>
        throw new StorageException(
            StorageErrorCode.UnsupportedOperation,
            $"Storage volume '{VolumeId}' does not support same-volume copy.",
            VolumeId,
            sourcePath);

    Task DeleteAsync(
        string path,
        DeleteOptions? options = null,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenReadAsync(
        string path,
        CancellationToken cancellationToken = default);

    Task<Stream> OpenWriteAsync(
        string path,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for providers that can read a bounded prefix directly (e.g., NFSv3 READ at offset)
/// without buffering or transferring the entire remote file.
/// </summary>
public interface IBoundedReadStorageProvider
{
    Task<(byte[] Buffer, int BytesRead, bool Truncated)> ReadBoundedAsync(
        string path,
        int maxBytes,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for providers that can forward file content directly into a destination stream
/// (e.g., NFSv3 ReadAsync into an HTTP loopback response stream) with cancellation support.
/// </summary>
public interface IStreamForwardStorageProvider
{
    Task CopyToStreamAsync(
        string path,
        Stream destination,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional capability for providers that can consume a source stream directly into a target file
/// (e.g., NFSv3 WriteSafelyAsync / WriteAsync + COMMIT) with constant memory usage and cancellation support.
/// </summary>
public interface IStreamSinkStorageProvider
{
    Task WriteFromStreamAsync(
        string path,
        Stream source,
        WriteFileOptions? options = null,
        CancellationToken cancellationToken = default);
}
