using System.Buffers.Binary;
using System.Text;

namespace PaRuX.Server.Knowledge;

internal enum LegacyPptStoredZipStatus { Proven, Invalid, Unsupported, LimitReached }
internal readonly record struct LegacyPptStoredZipMember(string Name, ReadOnlyMemory<byte> Bytes);

/// <summary>In-memory admission for a single ordinary root .ppt in a classic STORED ZIP. No decoder or path access.</summary>
internal static class LegacyPptStoredZipMemberProof
{
    internal const int MaximumMemberBytes = 64 * 1024;
    private const int MaxName = 120, LocalSize = 30, CentralSize = 46, EndSize = 22;
    internal const int MaximumZipBytes = MaximumMemberBytes + 2 * MaxName + LocalSize + CentralSize + EndSize;

    // PKWARE APPNOTE §4.3.7, §4.3.12 and §4.3.16. Caller keeps source stable for the duration.
    internal static LegacyPptStoredZipStatus Read(ReadOnlySpan<byte> source, out LegacyPptStoredZipMember proof,
        CancellationToken ct = default)
    {
        proof = default;
        ct.ThrowIfCancellationRequested();
        if (source.Length > MaximumZipBytes) return LegacyPptStoredZipStatus.LimitReached;
        if (source.Length < LocalSize + CentralSize + EndSize) return LegacyPptStoredZipStatus.Invalid;

        int endOffset = source.Length - EndSize;
        var end = source[endOffset..];
        if (U32(end, 0) != 0x06054B50) return LegacyPptStoredZipStatus.Invalid;
        if (U16(end, 4) != 0 || U16(end, 6) != 0 || U16(end, 8) != 1 || U16(end, 10) != 1 || U16(end, 20) != 0)
            return LegacyPptStoredZipStatus.Unsupported;
        uint centralOffset = U32(end, 16);
        if (centralOffset < LocalSize || centralOffset > endOffset - CentralSize || U32(end, 12) != endOffset - centralOffset)
            return LegacyPptStoredZipStatus.Invalid;
        var central = source[(int)centralOffset..endOffset];
        if (U32(central, 0) != 0x02014B50) return LegacyPptStoredZipStatus.Invalid;

        ushort creator = U16(central, 4), needed = U16(central, 6), flags = U16(central, 8);
        if ((creator >> 8) != 3 || (creator & 0xFF) is not (10 or 20) || needed is not (10 or 20) ||
            flags is not (0 or 0x0800) || U16(central, 10) != 0 ||
            U16(central, 30) != 0 || U16(central, 32) != 0 || U16(central, 34) != 0 || U16(central, 36) != 0 ||
            U32(central, 42) != 0)
            return LegacyPptStoredZipStatus.Unsupported;
        uint attributes = U32(central, 38);
        // Positive Unix regular mode without special permissions; only ordinary DOS flags.
        if ((attributes >> 16 & 0xFE00) != 0x8000 || (attributes & 0xFFFFU & ~0xA1U) != 0)
            return LegacyPptStoredZipStatus.Unsupported;

        int nameLength = U16(central, 28);
        if (nameLength > MaxName) return LegacyPptStoredZipStatus.LimitReached;
        if (central.Length != CentralSize + nameLength) return LegacyPptStoredZipStatus.Invalid;
        var name = central[CentralSize..];
        if (!IsCanonicalName(name)) return LegacyPptStoredZipStatus.Unsupported;

        uint length = U32(central, 24), compressed = U32(central, 20), checksum = U32(central, 16);
        if (length > MaximumMemberBytes || compressed > MaximumMemberBytes) return LegacyPptStoredZipStatus.LimitReached;
        if (length == 0 || compressed != length) return LegacyPptStoredZipStatus.Invalid;
        var local = source[..(int)centralOffset];
        if (U32(local, 0) != 0x04034B50 || local.Length != LocalSize + nameLength + length ||
            U16(local, 4) != needed || U16(local, 6) != flags || U16(local, 8) != 0 ||
            U32(local, 10) != U32(central, 12) || U32(local, 14) != checksum ||
            U32(local, 18) != compressed || U32(local, 22) != length ||
            U16(local, 26) != nameLength || U16(local, 28) != 0 ||
            !local.Slice(LocalSize, nameLength).SequenceEqual(name))
            return LegacyPptStoredZipStatus.Invalid;

        ct.ThrowIfCancellationRequested();
        byte[] owned = local[(LocalSize + nameLength)..].ToArray();
        if (Crc32(owned, ct) != checksum) return LegacyPptStoredZipStatus.Invalid;
        ct.ThrowIfCancellationRequested();
        proof = new(Encoding.ASCII.GetString(name), owned);
        return LegacyPptStoredZipStatus.Proven;
    }

    private static bool IsCanonicalName(ReadOnlySpan<byte> name)
    {
        if (name.Length < 5 || !IsLetterOrDigit(name[0]) || !name[^4..].SequenceEqual(".ppt"u8) || name[^5] == ' ')
            return false;
        foreach (byte value in name[..^4])
            if (!IsLetterOrDigit(value) && value is not ((byte)'_' or (byte)'-' or (byte)' ')) return false;
        return true;
    }

    private static bool IsLetterOrDigit(byte value) =>
        value is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9';

    private static uint Crc32(ReadOnlySpan<byte> bytes, CancellationToken ct)
    {
        uint crc = uint.MaxValue;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            crc ^= bytes[i];
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0U : 0xEDB88320U);
        }
        return ~crc;
    }

    private static ushort U16(ReadOnlySpan<byte> value, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(value[offset..]);
    private static uint U32(ReadOnlySpan<byte> value, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(value[offset..]);
}
