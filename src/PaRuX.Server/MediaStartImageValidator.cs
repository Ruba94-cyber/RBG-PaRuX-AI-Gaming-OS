using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Header-only checks for the optional start image of a video job. The image becomes the first frame
/// of clip one. PNG, JPEG and WebP sizes are read from the file header, so an unsupported or oversized
/// file is refused before any GPU time is spent. The image is never decoded here.
/// </summary>
internal static class MediaStartImageValidator
{
    internal const long MaximumBytes = PaRuX.Contracts.VideoStartImageUpload.MaximumBytes;
    internal const int MinimumSide = VideoStartImageHeader.MinimumSide;
    internal const int MaximumSide = VideoStartImageHeader.MaximumSide;

    // Base64 turns every 3 bytes into 4 characters. The limit is checked on the encoded text before decoding.
    private const long MaximumBase64Characters = (MaximumBytes + 2) / 3 * 4;

    internal readonly record struct ImageInfo(int Width, int Height, string Format, string Extension);

    /// <summary>Decodes raw base64 or a data: URL. Throws InvalidDataException with the reason on failure.</summary>
    internal static byte[] DecodePayload(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("The start image is empty.");
        string encoded = text.Trim();
        if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = encoded.IndexOf(',');
            if (comma < 0) throw new InvalidDataException("The start image data URL has no payload.");
            encoded = encoded[(comma + 1)..];
        }
        if (encoded.Length > MaximumBase64Characters)
            throw new InvalidDataException("The start image is larger than the 25 MB limit.");
        try
        {
            return Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("The start image is not valid base64 data.");
        }
    }

    /// <summary>Reads the image header. Rejects unsupported formats and sizes outside the supported range.</summary>
    internal static ImageInfo Inspect(byte[] image) => Project(VideoStartImageHeader.Inspect(image));

    /// <summary>Header-only size and format of a PNG, JPEG or WebP file, or null when it is none of them. No range checks.</summary>
    internal static ImageInfo? TryReadInfo(byte[] image) =>
        VideoStartImageHeader.TryReadInfo(image) is { } info ? Project(info) : null;

    private static ImageInfo Project(VideoStartImageHeader.ImageInfo info) =>
        new(info.Width, info.Height, info.Format, info.Extension);

    /// <summary>Checks the start image against the requested video size. The aspect ratio must match.</summary>
    internal static ImageInfo ValidateForVideo(byte[] image, int videoWidth, int videoHeight)
    {
        if (videoWidth <= 0 || videoHeight <= 0)
            throw new InvalidDataException("The video size must be positive to check the start image.");
        ImageInfo info = Inspect(image);
        if (!PaRuX.Contracts.VideoStartImageUpload.MatchesAspectRatio(info.Width, info.Height, videoWidth, videoHeight))
            throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                "The start image is {0}x{1}, which does not match the {2}x{3} video aspect ratio. "
                + "Use an image with the same proportions; PaRuX does not stretch or crop it.",
                info.Width, info.Height, videoWidth, videoHeight));
        return info;
    }

}
