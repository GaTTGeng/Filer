namespace Filer.Host.Transfer;

/// <summary>
/// Zero-copy pass-through <see cref="Stream"/> that reports transferred byte deltas
/// on read or write operations for real-time progress and throughput tracking.
/// </summary>
internal sealed class ProgressTrackingStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _trackReads;
    private readonly bool _leaveOpen;
    private readonly Action<long> _onBytesTransferred;
    private bool _disposed;

    public ProgressTrackingStream(
        Stream inner,
        bool trackReads,
        Action<long> onBytesTransferred,
        bool leaveOpen = true)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _trackReads = trackReads;
        _onBytesTransferred = onBytesTransferred ?? throw new ArgumentNullException(nameof(onBytesTransferred));
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;

    public override long Position
    {
        get => _inner.Position;
        set => _inner.Position = value;
    }

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        if (_trackReads && read > 0)
        {
            _onBytesTransferred(read);
        }

        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        if (_trackReads && read > 0)
        {
            _onBytesTransferred(read);
        }

        return read;
    }

    public override async Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        if (_trackReads && read > 0)
        {
            _onBytesTransferred(read);
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (_trackReads && read > 0)
        {
            _onBytesTransferred(read);
        }

        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        if (!_trackReads && count > 0)
        {
            _onBytesTransferred(count);
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _inner.Write(buffer);
        if (!_trackReads && buffer.Length > 0)
        {
            _onBytesTransferred(buffer.Length);
        }
    }

    public override async Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        await _inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        if (!_trackReads && count > 0)
        {
            _onBytesTransferred(count);
        }
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (!_trackReads && buffer.Length > 0)
        {
            _onBytesTransferred(buffer.Length);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

    public override void SetLength(long value) => _inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing && !_leaveOpen)
        {
            _inner.Dispose();
        }

        _disposed = true;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed && !_leaveOpen)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }

        _disposed = true;
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
