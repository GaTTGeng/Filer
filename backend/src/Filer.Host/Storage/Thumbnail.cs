namespace Filer.Host.Storage;

// The desktop shell supplies a Windows Imaging Component encoder; the host stays portable.
public interface IThumbnailEncoder
{
    ThumbnailDto? Encode(Stream source, int maxEdge, CancellationToken cancellationToken);
}

public sealed record ThumbnailDto(byte[] Jpeg, int Width, int Height);
