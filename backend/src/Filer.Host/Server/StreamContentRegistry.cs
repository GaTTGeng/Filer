namespace Filer.Host.Server;

public sealed record StreamContentDescriptor(
    string ContentType,
    long? Length,
    string? FileName,
    Func<CancellationToken, Task<Stream>> OpenStreamAsync,
    Func<Stream, CancellationToken, Task>? CopyToStreamAsync = null);

public interface IStreamContentRegistry
{
    string Register(StreamContentDescriptor descriptor);
    bool TryGet(string streamId, out StreamContentDescriptor? descriptor);
    bool TryGet(string streamId, out StreamContentDescriptor? descriptor, out CancellationToken cancellationToken)
    {
        cancellationToken = CancellationToken.None;
        return TryGet(streamId, out descriptor);
    }

    bool Unregister(string streamId);
}

public sealed class StreamContentRegistry : IStreamContentRegistry
{
    public const int DefaultMaxEntries = 128;

    private sealed record RegisteredStreamEntry(
        string Id,
        StreamContentDescriptor Descriptor,
        CancellationTokenSource Cancellation);

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<RegisteredStreamEntry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<RegisteredStreamEntry> _order = new();
    private readonly int _maxEntries;

    public StreamContentRegistry(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum stream entries must be positive.");
        }

        _maxEntries = maxEntries;
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public string Register(StreamContentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var streamId = Guid.NewGuid().ToString("N");
        List<CancellationTokenSource>? evicted = null;

        lock (_sync)
        {
            var entry = new RegisteredStreamEntry(streamId, descriptor, new CancellationTokenSource());
            var node = _order.AddLast(entry);
            _entries[streamId] = node;

            while (_entries.Count > _maxEntries && _order.First is not null)
            {
                var oldest = _order.First;
                _order.RemoveFirst();
                _entries.Remove(oldest.Value.Id);
                evicted ??= new List<CancellationTokenSource>();
                evicted.Add(oldest.Value.Cancellation);
            }
        }

        if (evicted is not null)
        {
            foreach (var cts in evicted)
            {
                CancelQuietly(cts);
            }
        }

        return streamId;
    }

    public bool TryGet(string streamId, out StreamContentDescriptor? descriptor) =>
        TryGet(streamId, out descriptor, out _);

    public bool TryGet(string streamId, out StreamContentDescriptor? descriptor, out CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            descriptor = null;
            cancellationToken = CancellationToken.None;
            return false;
        }

        lock (_sync)
        {
            if (_entries.TryGetValue(streamId, out var node))
            {
                descriptor = node.Value.Descriptor;
                cancellationToken = node.Value.Cancellation.Token;
                return true;
            }
        }

        descriptor = null;
        cancellationToken = CancellationToken.None;
        return false;
    }

    public bool Unregister(string streamId)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            return false;
        }

        CancellationTokenSource? removedCts = null;
        lock (_sync)
        {
            if (_entries.Remove(streamId, out var node))
            {
                _order.Remove(node);
                removedCts = node.Value.Cancellation;
            }
        }

        if (removedCts is not null)
        {
            CancelQuietly(removedCts);
            return true;
        }

        return false;
    }

    private static void CancelQuietly(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }
    }
}
