using System.IO;
using System.Windows.Media.Imaging;
using Filer.Host.Storage;

namespace Filer.Desktop;

internal sealed class WpfThumbnailEncoder : IThumbnailEncoder
{
    public ThumbnailDto? Encode(Stream source, int maxEdge, CancellationToken cancellationToken)
    {
        try
        {
            // Inspect dimensions before requesting pixels. Never construct a URI from file data.
            var header = BitmapFrame.Create(source,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            int width = header.PixelWidth, height = header.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > 24_000_000) return null;

            cancellationToken.ThrowIfCancellationRequested();
            source.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = source;
            if (width >= height) image.DecodePixelWidth = Math.Min(width, maxEdge);
            else image.DecodePixelHeight = Math.Min(height, maxEdge);
            image.EndInit();
            if (image.PixelWidth > maxEdge || image.PixelHeight > maxEdge) return null;

            cancellationToken.ThrowIfCancellationRequested();
            var jpeg = new JpegBitmapEncoder { QualityLevel = 80 };
            jpeg.Frames.Add(BitmapFrame.Create(image));
            using var result = new MemoryStream();
            jpeg.Save(result);
            return new ThumbnailDto(result.ToArray(), width, height);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FormatException
            or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // A malformed image or missing codec should leave the regular icon in place.
            return null;
        }
    }
}
