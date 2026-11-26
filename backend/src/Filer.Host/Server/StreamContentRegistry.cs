namespace Filer.Host.Server;

public sealed record StreamContentDescriptor(
    string ContentType,
    long? Length,
    string? FileName,
    Func<CancellationToken, Task<Stream>> OpenStreamAsync);

public interface IStreamContentRegistry
{
    string Register(StreamContentDescriptor descriptor);
    bool TryGet(string streamId, out StreamContentDescriptor? descriptor);
    bool Unregister(string streamId);
}

public sealed class StreamContentRegistry : IStreamContentRegistry
{
    public const int DefaultMaxEntries = 128;

    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<(string Id, StreamContentDescriptor Descriptor)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Id, StreamContentDescriptor Descriptor)> _order = new();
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

        lock (_sync)
        {
            var node = _order.AddLast((streamId, descriptor));
            _entries[streamId] = node;

            while (_entries.Count > _maxEntries && _order.First is not null)
            {
                var oldest = _order.First;
                _order.RemoveFirst();
                _entries.Remove(oldest.Value.Id);
            }
        }

        return streamId;
    }

    public bool TryGet(string streamId, out StreamContentDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            descriptor = null;
            return false;
        }

        lock (_sync)
        {
            if (_entries.TryGetValue(streamId, out var node))
            {
                descriptor = node.Value.Descriptor;
                return true;
            }
        }

        descriptor = null;
        return false;
    }

    public bool Unregister(string streamId)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            return false;
        }

        lock (_sync)
        {
            if (_entries.Remove(streamId, out var node))
            {
                _order.Remove(node);
                return true;
            }
        }

        return false;
    }
}
