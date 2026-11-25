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
    private readonly ConcurrentDictionary<string, StreamContentDescriptor> _streams = new(StringComparer.Ordinal);

    public string Register(StreamContentDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var streamId = Guid.NewGuid().ToString("N");
        _streams[streamId] = descriptor;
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
}
