using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>The exact normalized PCM wire format used for local storyboard narration.</summary>
public static class StoryCanonicalPcm
{
    public const int MaximumSeconds = 20;
    public const int MaximumBytes = 4 * 1024 * 1024;
    public const int MinimumBytes = 46;

    public readonly record struct Witness(int Frames, int Rate, int Channels)
    {
        public double DurationSeconds => (double)Frames / Rate;
    }

    /// <summary>Recognizes only the canonical RIFF/fmt/data order, without copying samples or parsing arbitrary chunks.</summary>
    public static bool TryInspect(ReadOnlySpan<byte> bytes, out Witness witness)
    {
        witness = default;
        if (bytes.Length is < MinimumBytes or > MaximumBytes || !bytes[..4].SequenceEqual("RIFF"u8)
            || !bytes.Slice(8, 8).SequenceEqual("WAVEfmt "u8) || U32(bytes, 4) != bytes.Length - 8
            || U32(bytes, 16) != 16 || U16(bytes, 20) != 1 || U16(bytes, 34) != 16
            || !bytes.Slice(36, 4).SequenceEqual("data"u8) || U32(bytes, 40) != bytes.Length - 44)
            return false;

        int channels = U16(bytes, 22);
        uint rate = U32(bytes, 24);
        if (channels is not (1 or 2) || rate is not (16_000 or 24_000 or 44_100 or 48_000)) return false;
        int alignment = channels * 2;
        int dataBytes = bytes.Length - 44;
        if (U16(bytes, 32) != alignment || U32(bytes, 28) != rate * alignment
            || dataBytes % alignment != 0 || dataBytes / alignment > rate * MaximumSeconds)
            return false;
        witness = new(dataBytes / alignment, (int)rate, channels);
        return true;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, 2));
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));
}
