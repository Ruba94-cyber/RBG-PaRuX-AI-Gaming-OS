using System.Buffers.Binary;
using System.Globalization;

namespace PaRuX.Contracts;

/// <summary>Shared bounded format and dimension checks; this does not decode image pixels or check a fitted graph.</summary>
internal static class VideoStartImageHeader
{
    internal const int MinimumSide = 64;
    internal const int MaximumSide = 8192;
    private const long MaximumBytes = VideoStartImageUpload.MaximumBytes;
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    internal readonly record struct ImageInfo(int Width, int Height, string Format, string Extension);

    /// <summary>Rejects unrecognized headers, oversized buffers or out-of-range dimensions before downstream work.</summary>
    internal static ImageInfo Inspect(byte[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Length == 0) throw new InvalidDataException("The start image is empty.");
        if (image.LongLength > MaximumBytes) throw new InvalidDataException("The start image is larger than the 25 MB limit.");

        ImageInfo info = ReadPng(image) ?? ReadJpeg(image) ?? ReadWebp(image)
            ?? throw new InvalidDataException("The start image must be a PNG, JPEG or WebP file.");
        if (info.Width < MinimumSide || info.Height < MinimumSide)
            throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                "The start image is {0}x{1}; each side must be at least {2} px.", info.Width, info.Height, MinimumSide));
        if (info.Width > MaximumSide || info.Height > MaximumSide)
            throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                "The start image is {0}x{1}; each side must be at most {2} px.", info.Width, info.Height, MaximumSide));
        return info;
    }

    /// <summary>Header-only size and format of a PNG, JPEG or WebP file, or null when it is none of them. No range checks.</summary>
    internal static ImageInfo? TryReadInfo(byte[] image) =>
        image == null || image.Length == 0 ? null : ReadPng(image) ?? ReadJpeg(image) ?? ReadWebp(image);

    private static ImageInfo? ReadPng(byte[] data)
    {
        if (data.Length < 24 || !data.AsSpan(0, 8).SequenceEqual(PngSignature.AsSpan())) return null;
        if (!data.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return null;
        int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        return new ImageInfo(width, height, "png", ".png");
    }

    private static ImageInfo? ReadJpeg(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        int position = 2;
        while (position + 4 <= data.Length)
        {
            if (data[position] != 0xFF) return null;
            byte marker = data[position + 1];
            if (marker == 0xFF)
            {
                position++; // fill byte
                continue;
            }
            // Standalone markers carry no length field.
            if (marker is 0x01 or 0xD8 or >= 0xD0 and <= 0xD7)
            {
                position += 2;
                continue;
            }
            if (marker is 0xD9 or 0xDA) return null; // end of image or scan before any frame header

            int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 2, 2));
            if (length < 2 || length > data.Length - position - 2) return null;

            // SOF dimensions are only evidence when the complete declared frame
            // segment, including its component table, fits the observed header.
            // Start-of-frame markers exclude DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 11) return null;
                int components = data[position + 9];
                if (components == 0 || length != 8 + 3 * components) return null;
                int height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 5, 2));
                int width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position + 7, 2));
                return new ImageInfo(width, height, "jpeg", ".jpg");
            }

            position += 2 + length;
        }
        return null;
    }

    private static ImageInfo? ReadWebp(byte[] data)
    {
        if (data.Length < 25 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return null;
        ReadOnlySpan<byte> chunk = data.AsSpan(12, 4);
        if (chunk.SequenceEqual("VP8X"u8))
        {
            if (data.Length < 30) return null;
            int width = ReadUInt24LittleEndian(data.AsSpan(24, 3)) + 1;
            int height = ReadUInt24LittleEndian(data.AsSpan(27, 3)) + 1;
            return new ImageInfo(width, height, "webp", ".webp");
        }
        if (chunk.SequenceEqual("VP8L"u8))
        {
            if (data[20] != 0x2F) return null;
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(21, 4));
            int width = (int)(bits & 0x3FFF) + 1;
            int height = (int)((bits >> 14) & 0x3FFF) + 1;
            return new ImageInfo(width, height, "webp", ".webp");
        }
        if (chunk.SequenceEqual("VP8 "u8))
        {
            if (data.Length < 30 || data[23] != 0x9D || data[24] != 0x01 || data[25] != 0x2A) return null;
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(26, 2)) & 0x3FFF;
            int height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28, 2)) & 0x3FFF;
            return new ImageInfo(width, height, "webp", ".webp");
        }
        return null;
    }

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> bytes) =>
        bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
}
