using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Header observations only; never certifies pixels, payload integrity, or a game's loader.</summary>
public readonly record struct DdsTextureHeader(int Width, int Height, string? RecognizedFormat);

/// <summary>Structurally plausible uncompressed true-color header; not a verified image.</summary>
public readonly record struct TgaTextureHeader(int Width, int Height, int BitsPerPixel);

public static class LocalGameTextureHeader
{
    private const int BaseHeaderBytes = 128;
    private const int TgaHeaderBytes = 18;
    private const int Dx10ExtensionBytes = 20;
    private const uint MaxDimension = 16_384;
    private const uint FourCcFlag = 0x4;

    /// <summary>
    /// Reads only the bounded DDS header at the stream's current position and leaves the stream open.
    /// Unknown pixel formats still have header-only dimensions. Invalid, truncated, or out-of-policy
    /// headers fail without opening or decoding pixel data.
    /// </summary>
    public static async ValueTask<DdsTextureHeader> InspectDdsAsync(Stream source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        byte[] header = new byte[BaseHeaderBytes];
        try
        {
            await source.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            if (!header.AsSpan(0, 4).SequenceEqual("DDS "u8) || ReadUInt(header, 4) != 124 ||
                ReadUInt(header, 76) != 32)
                throw new InvalidDataException("Invalid DDS header.");

            uint height = ReadUInt(header, 12), width = ReadUInt(header, 16);
            if (width is 0 or > MaxDimension || height is 0 or > MaxDimension)
                throw new InvalidDataException("DDS dimensions are absent or outside inspection limits.");

            string? format = null;
            if ((ReadUInt(header, 80) & FourCcFlag) != 0)
            {
                var fourCc = ReadUInt(header, 84);
                format = fourCc switch
                {
                    0x31545844 => "DXT1",
                    0x32545844 => "DXT2",
                    0x33545844 => "DXT3",
                    0x34545844 => "DXT4",
                    0x35545844 => "DXT5",
                    _ => null
                };
                if (fourCc == 0x30315844) // DX10 extension is mandatory, but DXGI formats are intentionally not decoded here.
                    await source.ReadExactlyAsync(header.AsMemory(0, Dx10ExtensionBytes), ct).ConfigureAwait(false);
            }
            return new DdsTextureHeader((int)width, (int)height, format);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Incomplete DDS header.", ex);
        }
    }

    /// <summary>
    /// Reads only the 18-byte TGA header at the stream's current position and checks its declared
    /// size against the stream length. Supports only uncompressed 24/32-bit true-color layouts
    /// without a color map. TGA has no mandatory signature; this is a plausibility check, not
    /// verification. No image ID, pixel, extension, or footer bytes are read.
    /// </summary>
    public static async ValueTask<TgaTextureHeader> InspectTgaAsync(Stream source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        if (!source.CanSeek)
            throw new InvalidDataException("TGA inspection requires a known file length.");
        long start = source.Position;
        byte[] header = new byte[TgaHeaderBytes];
        try
        {
            await source.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Incomplete TGA header.", ex);
        }

        // Truevision type 2: uncompressed true color, with no palette.
        int bits = header[16], descriptor = header[17], attributeBits = descriptor & 0x0f;
        if (header[1] != 0 || header[2] != 2 || header.AsSpan(3, 5).IndexOfAnyExcept((byte)0) >= 0 ||
            bits is not (24 or 32) || (descriptor & 0xc0) != 0 ||
            (bits == 24 ? attributeBits != 0 : attributeBits is not (0 or 8)))
            throw new InvalidDataException("The selected file does not describe a supported TGA layout.");

        int width = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14, 2));
        if (width == 0 || width > MaxDimension || height == 0 || height > MaxDimension)
            throw new InvalidDataException("TGA dimensions are absent or outside inspection limits.");

        long minimumBytes = TgaHeaderBytes + header[0] + (long)width * height * (bits / 8);
        if (source.Length - start < minimumBytes)
            throw new InvalidDataException("The file is shorter than its declared TGA layout.");

        return new TgaTextureHeader(width, height, bits);
    }

    private static uint ReadUInt(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, sizeof(uint)));
}
