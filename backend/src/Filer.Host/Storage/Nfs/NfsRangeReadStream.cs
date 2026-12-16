using System.Buffers;

namespace Filer.Host.Storage.Nfs;

/// <summary>
/// Seekable, read-only <see cref="Stream"/> backed by NFSv3 <see cref="INfsClientSession.ReadAtAsync"/>.
/// Reads remote files in bounded chunks on demand without buffering the entire file in memory,
/// enabling HTTP Range requests (206 Partial Content) for media previews and cancellation propagation.
/// </summary>
internal sealed class NfsRangeReadStream : Stream
{
    public const int DefaultChunkSize = 64 * 1024;

    private readonly INfsClientSession _session;
    private readonly byte[] _fileHandle;
    private readonly long _length;
    private readonly string _volumeId;
    private readonly string _virtualPath;
    private readonly int _chunkSize;
    private long _position;
    private bool _disposed;

    public NfsRangeReadStream(
        INfsClientSession session,
        byte[] fileHandle,
        long length,
        string volumeId,
        string virtualPath,
        int chunkSize = DefaultChunkSize)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _fileHandle = fileHandle ?? throw new ArgumentNullException(nameof(fileHandle));
        _length = Math.Max(0, length);
        _volumeId = volumeId;
        _virtualPath = virtualPath;
        _chunkSize = Math.Max(1024, chunkSize);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _length;
        }
    }

    public override long Position
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _position;
        }
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Stream position cannot be negative.");
            }

            _position = value;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        if (target < 0)
        {
            throw new IOException("Attempted to seek before the beginning of the NFS file stream.");
        }

        _position = target;
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer, offset, count, cancellationToken);
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0 || _position >= _length)
        {
            return 0;
        }

        var toRead = (int)Math.Min(Math.Min(buffer.Length, _chunkSize), _length - _position);
        var rented = ArrayPool<byte>.Shared.Rent(toRead);
        try
        {
            var bytesRead = await ReadCoreAsync(rented, 0, toRead, cancellationToken).ConfigureAwait(false);
            if (bytesRead > 0)
            {
                rented.AsSpan(0, bytesRead).CopyTo(buffer.Span);
            }

            return bytesRead;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task<int> ReadCoreAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (count == 0 || _position >= _length)
        {
            return 0;
        }

        var toRead = (int)Math.Min(Math.Min(count, _chunkSize), _length - _position);
        try
        {
            var (bytesRead, eof) = await _session.ReadAtAsync(
                _fileHandle,
                (ulong)_position,
                buffer,
                offset,
                toRead,
                cancellationToken).ConfigureAwait(false);

            // The consumer may publish the stream and delete the source on a normal EOF.
            // A short chunk is valid, but premature EOF or no progress is not.
            if (bytesRead <= 0 || bytesRead > toRead || (eof && bytesRead < _length - _position))
            {
                throw new StorageException(StorageErrorCode.IoError,
                    "NFS 读取未达到预期文件长度，已中止传输。", _volumeId, _virtualPath);
            }

            _position += bytesRead;
            return bytesRead;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not StorageException)
        {
            throw StorageErrorMapper.FromException(ex, _volumeId, _virtualPath);
        }
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) =>
        throw new NotSupportedException("NFS read stream does not support SetLength.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("NFS read stream does not support Write.");

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}
