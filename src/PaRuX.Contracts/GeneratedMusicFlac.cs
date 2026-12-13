using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Facts declared by the exact FLAC STREAMINFO block, not decoded audio or a playback receipt.</summary>
public readonly record struct GeneratedMusicFlacInfo(int SampleRate, int Channels, int BitsPerSample, long TotalSamples)
{
    public double DeclaredDurationSeconds => TotalSamples / (double)SampleRate;
}

/// <summary>Bounded structural admission for the managed ACE-Step FLAC, shared by Core and Desktop.</summary>
public static class GeneratedMusicFlac
{
    public const int MaximumBytes = 96 * 1024 * 1024;
    public const int MaximumBase64Characters = ((MaximumBytes + 2) / 3) * 4;
    private const int MaximumMetadataBytes = 1024 * 1024;
    private const int MaximumMetadataBlocks = 128;
    private const int MinimumFrameBytes = 8;
    private static readonly ushort[] FrameCrcTable = CreateCrcTable();

    public static GeneratedMusicFlacInfo Inspect(ReadOnlySpan<byte> bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Native FLAC marker, first metadata header, exactly 34 STREAMINFO bytes, then audio.
        if (bytes.Length is < 42 + MinimumFrameBytes or > MaximumBytes || !bytes[..4].SequenceEqual("fLaC"u8)
            || (bytes[4] & 127) != 0 || MetadataLength(bytes[4..]) != 34)
            throw Invalid();
        ReadOnlySpan<byte> info = bytes.Slice(8, 34);
        int minimumBlock = BinaryPrimitives.ReadUInt16BigEndian(info);
        int maximumBlock = BinaryPrimitives.ReadUInt16BigEndian(info[2..]);
        ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info[10..]);
        int rate = (int)(packed >> 44);
        int channels = (int)((packed >> 41) & 7) + 1;
        int bits = (int)((packed >> 36) & 31) + 1;
        long samples = (long)(packed & 0xFFFFFFFFFUL);
        // Keep the accepted declared sample count in a bounded window. The
        // engine's 240 s requested limit can include encoding/transport padding.
        if (minimumBlock < 16 || maximumBlock < minimumBlock || rate <= 0
            || bits < 4 || samples < 1 || samples > rate * 300L)
            throw Invalid();

        int offset = 42, blockCount = 1;
        bool last = (bytes[4] & 128) != 0;
        while (!last)
        {
            if (++blockCount > MaximumMetadataBlocks || offset > bytes.Length - 4)
                throw Invalid();
            ReadOnlySpan<byte> header = bytes[offset..];
            int type = header[0] & 127;
            int length = MetadataLength(header);
            if (type is 0 or 127 || length > bytes.Length - offset - 4 || offset + 4 + length > MaximumMetadataBytes)
                throw Invalid();
            last = (header[0] & 128) != 0;
            offset += 4 + length;
        }

        ReadOnlySpan<byte> audio = bytes[offset..];
        if (audio.Length < MinimumFrameBytes || audio[0] != 0xff || (audio[1] & 0xfe) != 0xf8
            || (audio[2] >> 4) == 0 || (audio[2] & 15) == 15 || (audio[3] >> 4) > 10 || (audio[3] & 1) != 0)
            throw Invalid();
        int assignment = audio[3] >> 4;
        if ((assignment < 8 ? assignment + 1 : 2) != channels) throw Invalid();

        // RFC 9639 frame CRC-16 has a zero remainder over a complete frame
        // including its footer. Concatenating such frames keeps a zero remainder.
        // This rejects common corruption/partial tails, not whole-frame omission,
        // per-frame correctness, true sample count or a decoded playback failure.
        ushort crc = 0;
        for (int i = 0; i < audio.Length; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            crc = (ushort)((crc << 8) ^ FrameCrcTable[(crc >> 8) ^ audio[i]]);
        }
        ct.ThrowIfCancellationRequested();
        if (crc != 0) throw Invalid();
        return new(rate, channels, bits, samples);
    }

    private static int MetadataLength(ReadOnlySpan<byte> header) => (header[1] << 16) | (header[2] << 8) | header[3];

    private static ushort[] CreateCrcTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < table.Length; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x8005 : 0));
            table[i] = crc;
        }
        return table;
    }

    private static InvalidDataException Invalid() =>
        new("The managed music output did not contain a supported FLAC envelope with a declared sample count.");
}
