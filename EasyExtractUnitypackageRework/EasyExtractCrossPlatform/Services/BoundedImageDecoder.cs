using StbImageSharp;

namespace EasyExtractCrossPlatform.Services;

/// <summary>
///     Decodes images with an upper bound on the decoded width, so a single huge image cannot
///     exhaust memory. Nothing renders wider than the bound, so the visual result is unchanged.
///     Every image decode belongs here: the background wallpaper, which is the user's own file,
///     and asset previews, which come out of downloaded packages and are not trusted at all.
/// </summary>
internal static class BoundedImageDecoder
{
    internal const int MaxDecodeWidth = 3840;

    // The width bound alone let tall images decode at full size (2000 x 200000 is about 1.6 GB),
    // so the pixel count is capped as well, at the budget of a 3840 x 3840 image.
    internal const long MaxDecodePixels = (long)MaxDecodeWidth * MaxDecodeWidth;

    public static Bitmap DecodeFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Decode(stream);
    }

    public static Bitmap Decode(Stream stream)
    {
        var size = TryProbeImageSize(stream);
        var boundedWidth = SelectBoundedDecodeWidth(size?.Width, size?.Height, MaxDecodeWidth, MaxDecodePixels);
        return boundedWidth is { } width
            ? Bitmap.DecodeToWidth(stream, width)
            : new Bitmap(stream);
    }

    internal static int? SelectBoundedDecodeWidth(int? sourceWidth, int maxWidth)
    {
        return SelectBoundedDecodeWidth(sourceWidth, null, maxWidth, long.MaxValue);
    }

    /// <summary>
    ///     Width to decode at so the result is at most <paramref name="maxWidth" /> wide and holds
    ///     at most <paramref name="maxPixels" /> pixels; null when the image already fits. Decoding
    ///     to a width keeps the aspect ratio, so the height follows.
    /// </summary>
    internal static int? SelectBoundedDecodeWidth(int? sourceWidth, int? sourceHeight, int maxWidth, long maxPixels)
    {
        if (sourceWidth is not > 0)
            return null;

        var width = sourceWidth.Value;
        var target = Math.Min(width, maxWidth);
        if (sourceHeight is > 0 and var height && (long)target * height / width * target > maxPixels)
            target = Math.Max(1, (int)Math.Floor(Math.Sqrt((double)maxPixels * width / height)));

        return target < width ? target : null;
    }

    internal static int? TryProbeImageWidth(Stream stream)
    {
        return TryProbeImageSize(stream)?.Width;
    }

    /// <summary>
    ///     Reads the dimensions from the image header without decoding the pixels, and puts the
    ///     stream back where it was. Null for unseekable streams and data StbImageSharp cannot read.
    /// </summary>
    internal static (int Width, int Height)? TryProbeImageSize(Stream stream)
    {
        if (!stream.CanSeek)
            return null;

        var position = stream.Position;
        try
        {
            var info = ImageInfo.FromStream(stream);
            return info is { } found ? (found.Width, found.Height) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try
            {
                stream.Position = position;
            }
            catch
            {
                // If the stream refuses to rewind, the caller's decode fails and is handled there.
            }
        }
    }
}
