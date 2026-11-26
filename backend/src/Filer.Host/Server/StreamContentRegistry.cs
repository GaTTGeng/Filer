using System.Collections.Concurrent;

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

    private readonly ConcurrentDictionary<string, StreamContentDescriptor> _streams = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _insertionOrder = new();
    private readonly int _maxEntries;

    public StreamContentRegistry(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum stream entries must be positive.");
        }

        _maxEntries = maxEntries;
    }

    public int Count => _streams.Count;

    public string Register(StreamContentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var streamId = Guid.NewGuid().ToString("N");
        _streams[streamId] = descriptor;
        _insertionOrder.Enqueue(streamId);
        EvictOverflow();
        return streamId;
    }

    public bool TryGet(string streamId, out StreamContentDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            descriptor = null;
            return false;
        }

        return _streams.TryGetValue(streamId, out descriptor);
    }

    public bool Unregister(string streamId)
    {
        if (string.IsNullOrWhiteSpace(streamId))
        {
            return false;
        }

        return _streams.TryRemove(streamId, out _);
    }

    private void EvictOverflow()
    {
        while (_streams.Count > _maxEntries && _insertionOrder.TryDequeue(out var oldestId))
        {
            _streams.TryRemove(oldestId, out _);
        }
    }
}
