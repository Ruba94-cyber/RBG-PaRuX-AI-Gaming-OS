using System.Buffers.Binary;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Bounds the source sent to the depth worker before staging or loading its runtime.
/// Pillow separately checks the dimensions it actually reads before decoding pixels.</summary>
internal sealed record ThreedImageSource(byte[] Bytes, string Extension)
{
    internal const int MaximumSide = 12_000;
    internal const int MaximumPixels = 36_000_000;
    internal const int RasterEdge = 512;

    internal static ThreedImageSource Read(string? payload)
    {
        if (payload is null || payload.Length == 0) throw new InvalidDataException("sourceImageBase64 is required.");
        if (payload.Length > ThreedGenerateRequest.MaximumSourceBase64Characters)
            throw new InvalidDataException("The 3D source image exceeds the 16 MiB limit.");

        byte[] bytes;
        try { bytes = Convert.FromBase64String(payload); }
        catch (FormatException) { throw new InvalidDataException("sourceImageBase64 is not valid Base64 image data."); }
        if (bytes.Length == 0) throw new InvalidDataException("sourceImageBase64 decoded to an empty image payload.");
        if (bytes.Length > ThreedGenerateRequest.MaximumSourceBytes)
            throw new InvalidDataException("The 3D source image exceeds the 16 MiB limit.");

        string? kind = CutoutImageInspector.Sniff(bytes);
        int width, height;
        bool bmp = kind is null && bytes.Length >= 2 && bytes[0] == 'B' && bytes[1] == 'M';
        if (bmp)
        {
            if (!ReadBmpSize(bytes, out width, out height)) throw Unreadable();
        }
        else
        {
            if (kind is null) throw new InvalidDataException("Image-to-3D accepts PNG, JPEG, WebP or BMP images.");
            if (!CutoutImageInspector.TryReadSize(bytes, kind, out width, out height)) throw Unreadable();
        }

        if (width < 2 || height < 2 || width > MaximumSide || height > MaximumSide || (long)width * height > MaximumPixels)
            throw new InvalidDataException("The 3D source image dimensions are outside the supported range.");
        if (Math.Min(width, height) * RasterEdge < 2 * Math.Max(width, height))
            throw new InvalidDataException("The 3D source image is too narrow to form a mesh.");

        string extension = bmp ? ".bmp" : kind == "jpeg" ? ".jpg" : "." + kind;
        return new ThreedImageSource(bytes, extension);
    }

    private static InvalidDataException Unreadable() => new("The 3D source image header is unreadable or truncated.");

    private static bool ReadBmpSize(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = height = 0;
        if (bytes.Length < 26) return false;
        uint dib = BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]);
        if (dib is not (12 or 40 or 52 or 56 or 64 or 108 or 124) || dib > bytes.Length - 14) return false;
        if (dib == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]);
        }
        else
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(bytes[18..]);
            int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes[22..]);
            if (signedHeight == int.MinValue) return false;
            height = Math.Abs(signedHeight);
        }
        return true;
    }
}
