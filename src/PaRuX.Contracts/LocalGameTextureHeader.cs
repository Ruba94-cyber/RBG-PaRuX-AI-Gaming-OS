using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Header observations only; never certifies pixels, payload integrity, or a game's loader.</summary>
public readonly record struct DdsTextureHeader(int Width, int Height, string? RecognizedFormat);

public static class LocalGameTextureHeader
{
    private const int BaseHeaderBytes = 128;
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

    private static uint ReadUInt(byte[] buffer, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, sizeof(uint)));
}
