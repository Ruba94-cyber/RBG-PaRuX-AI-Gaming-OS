using System;
using System.Threading;
using System.Buffers.Binary;

namespace PaRuX.Server;

/// <summary>Bounded structural PNG validation. It does not decode pixels or attest where they came from.</summary>
internal static class LocalPngEnvelope
{
    internal static bool Matches(ReadOnlySpan<byte> bytes, int width, int height, long maximumBytes) =>
        width > 0 && height > 0 && IsComplete(bytes, maximumBytes)
        && BinaryPrimitives.ReadInt32BigEndian(bytes[16..]) == width
        && BinaryPrimitives.ReadInt32BigEndian(bytes[20..]) == height;

    internal static bool IsComplete(ReadOnlySpan<byte> bytes, long maximumBytes)
    {
        if (bytes.Length is < 58 || bytes.Length > maximumBytes
            || bytes[0] != 0x89 || !bytes.Slice(1, 7).SequenceEqual("PNG\r\n\u001a\n"u8)
            || BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13
            || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8)
            || BinaryPrimitives.ReadInt32BigEndian(bytes[16..]) <= 0
            || BinaryPrimitives.ReadInt32BigEndian(bytes[20..]) <= 0)
            return false;

        bool imageData = false;
        int offset = 33; // Signature and complete IHDR, including its CRC.
        for (int chunks = 0; chunks < 2048 && offset <= bytes.Length - 12; chunks++)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) return false;
            ReadOnlySpan<byte> name = bytes.Slice(offset + 4, 4);
            offset += (int)length + 12;
            if (name.SequenceEqual("IHDR"u8)) return false;
            if (name.SequenceEqual("IDAT"u8) && length > 0) imageData = true;
            if (name.SequenceEqual("IEND"u8))
            {
                if (imageData && length == 0 && offset == bytes.Length) return true;
                return false;
            }
        }
        return false;
    }
    // Existing generated-still consumers keep their envelope-only contract.
    // Previously retained stills may enter a new video job only with complete
    // chunk framing and all exact CRCs, not just a signature or metadata digest.
    internal static bool IsCompleteWithValidChecksums(ReadOnlySpan<byte> bytes, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsComplete(bytes, maximumBytes)) return false;
        for (int offset = 8; offset < bytes.Length;)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            ReadOnlySpan<byte> chunk = bytes.Slice(offset + 4, length + 4);
            uint expected = BinaryPrimitives.ReadUInt32BigEndian(bytes[(offset + 8 + length)..]);
            uint crc = uint.MaxValue;
            for (int i = 0; i < chunk.Length; i++)
            {
                if ((i & 0xffff) == 0) ct.ThrowIfCancellationRequested();
                crc = ChunkChecksums.Table[(byte)(crc ^ chunk[i])] ^ (crc >> 8);
            }
            if (~crc != expected) return false;
            offset += length + 12;
        }
        return true;
    }

    private static class ChunkChecksums
    {
        internal static readonly uint[] Table = BuildChunkCrcTable();
    }

    private static uint[] BuildChunkCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint entry = i;
            for (int bit = 0; bit < 8; bit++)
                entry = (entry >> 1) ^ ((entry & 1) != 0 ? 0xedb88320u : 0u);
            table[i] = entry;
        }
        return table;
    }
}
