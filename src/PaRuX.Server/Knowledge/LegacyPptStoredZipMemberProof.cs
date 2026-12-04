using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PaRuX.Server.Knowledge;

internal enum LegacyPptStoredZipStatus { Proven, Invalid, Unsupported, LimitReached }
internal readonly record struct LegacyPptStoredZipMember(string Name, ReadOnlyMemory<byte> Bytes);

internal readonly record struct LegacyPptRootZipHeaders(bool Deflated, bool NewRootName)
{
    // v9 also predates method 8. v10 misses only the newly admitted spelling variants.
    internal bool IsAdditiveCandidate(bool previousWasV9) => NewRootName || (previousWasV9 && Deflated);
}

/// <summary>In-memory admission for a single ordinary root .ppt in a classic STORED or exact DEFLATED ZIP. No path access.</summary>
internal static class LegacyPptStoredZipMemberProof
{
    internal const int MaximumMemberBytes = 64 * 1024;
    internal static bool SupportsDeflateRuntime => Environment.Version.Major == 10;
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
        var status = LocateCentral(source[endOffset..], endOffset, out int centralOffset);
        if (status != LegacyPptStoredZipStatus.Proven) return status;
        var central = source[centralOffset..endOffset];
        status = AdmitCentral(central, out ushort method, out int nameLength, out _);
        if (status != LegacyPptStoredZipStatus.Proven) return status;
        int headerLength = LocalSize + nameLength;
        if (centralOffset < headerLength || !LocalMatches(source[..headerLength], central, centralOffset))
            return LegacyPptStoredZipStatus.Invalid;

        ct.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> body = source[headerLength..centralOffset];
        byte[]? owned = method == 0 ? body.ToArray() : ExpandExactFrame(body, (int)U32(central, 24), ct);
        if (owned is null || Crc32(owned, ct) != U32(central, 16)) return LegacyPptStoredZipStatus.Invalid;
        ct.ThrowIfCancellationRequested();
        proof = new(Encoding.ASCII.GetString(central[CentralSize..]), owned);
        return LegacyPptStoredZipStatus.Proven;
    }

    internal static bool HasDeflatedRootMemberHeaders(Stream stream, long expectedLength, CancellationToken ct) =>
        ReadRootMemberHeaders(stream, expectedLength, ct) is { Deflated: true };

    // Scan hint only: read at most the EOCD and two headers (338 bytes). Never inflate,
    // inspect CFB, or infer content; normal extraction independently revalidates the snapshot.
    internal static LegacyPptRootZipHeaders? ReadRootMemberHeaders(Stream stream, long expectedLength, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanSeek || expectedLength < LocalSize + CentralSize + EndSize ||
            expectedLength > MaximumZipBytes || stream.Length != expectedLength) return null;
        int endOffset = (int)expectedLength - EndSize;
        Span<byte> end = stackalloc byte[EndSize];
        stream.Position = endOffset;
        stream.ReadExactly(end);
        if (LocateCentral(end, endOffset, out int centralOffset) != LegacyPptStoredZipStatus.Proven ||
            endOffset - centralOffset > CentralSize + MaxName) return null;
        Span<byte> central = stackalloc byte[endOffset - centralOffset];
        stream.Position = centralOffset;
        stream.ReadExactly(central);
        if (AdmitCentral(central, out ushort method, out int nameLength, out bool newRootName) != LegacyPptStoredZipStatus.Proven ||
            centralOffset < LocalSize + nameLength) return null;
        Span<byte> local = stackalloc byte[LocalSize + nameLength];
        stream.Position = 0;
        stream.ReadExactly(local);
        ct.ThrowIfCancellationRequested();
        return stream.Length == expectedLength && LocalMatches(local, central, centralOffset)
            ? new(method == 8, newRootName) : null;
    }

    private static LegacyPptStoredZipStatus LocateCentral(ReadOnlySpan<byte> end, int endOffset, out int centralOffset)
    {
        centralOffset = 0;
        if (U32(end, 0) != 0x06054B50) return LegacyPptStoredZipStatus.Invalid;
        if (U16(end, 4) != 0 || U16(end, 6) != 0 || U16(end, 8) != 1 || U16(end, 10) != 1 || U16(end, 20) != 0)
            return LegacyPptStoredZipStatus.Unsupported;
        uint offset = U32(end, 16);
        if (offset < LocalSize || offset > endOffset - CentralSize || U32(end, 12) != endOffset - offset)
            return LegacyPptStoredZipStatus.Invalid;
        centralOffset = (int)offset;
        return LegacyPptStoredZipStatus.Proven;
    }

    private static LegacyPptStoredZipStatus AdmitCentral(ReadOnlySpan<byte> central, out ushort method, out int nameLength,
        out bool newRootName)
    {
        method = 0;
        nameLength = 0;
        newRootName = false;
        if (U32(central, 0) != 0x02014B50) return LegacyPptStoredZipStatus.Invalid;

        ushort creator = U16(central, 4), needed = U16(central, 6), flags = U16(central, 8);
        method = U16(central, 10);
        if ((creator >> 8) != 3 || (creator & 0xFF) is not (10 or 20) || needed is not (10 or 20) ||
            flags is not (0 or 0x0800) || method is not (0 or 8) ||
            (method == 8 && (needed != 20 || !SupportsDeflateRuntime)) ||
            U16(central, 30) != 0 || U16(central, 32) != 0 || U16(central, 34) != 0 || U16(central, 36) != 0 ||
            U32(central, 42) != 0)
            return LegacyPptStoredZipStatus.Unsupported;
        uint attributes = U32(central, 38);
        // Positive Unix regular mode without special permissions; only ordinary DOS flags.
        if ((attributes >> 16 & 0xFE00) != 0x8000 || (attributes & 0xFFFFU & ~0xA1U) != 0)
            return LegacyPptStoredZipStatus.Unsupported;

        nameLength = U16(central, 28);
        if (nameLength > MaxName) return LegacyPptStoredZipStatus.LimitReached;
        if (central.Length != CentralSize + nameLength) return LegacyPptStoredZipStatus.Invalid;
        var name = central[CentralSize..];
        if (!IsCanonicalName(name, out newRootName)) return LegacyPptStoredZipStatus.Unsupported;

        uint length = U32(central, 24), compressed = U32(central, 20);
        if (length > MaximumMemberBytes || compressed > MaximumMemberBytes) return LegacyPptStoredZipStatus.LimitReached;
        if (length == 0 || compressed == 0 || (method == 0 && compressed != length))
            return LegacyPptStoredZipStatus.Invalid;
        return LegacyPptStoredZipStatus.Proven;
    }

    private static bool LocalMatches(ReadOnlySpan<byte> local, ReadOnlySpan<byte> central, int centralOffset)
    {
        int nameLength = U16(central, 28);
        uint compressed = U32(central, 20);
        return U32(local, 0) == 0x04034B50 && local.Length == LocalSize + nameLength &&
            centralOffset == local.Length + compressed &&
            U16(local, 4) == U16(central, 6) && U16(local, 6) == U16(central, 8) && U16(local, 8) == U16(central, 10) &&
            U32(local, 10) == U32(central, 12) && U32(local, 14) == U32(central, 16) &&
            U32(local, 18) == compressed && U32(local, 22) == U32(central, 24) &&
            U16(local, 26) == nameLength && U16(local, 28) == 0 &&
            local[LocalSize..].SequenceEqual(central[CentralSize..]);
    }

    private static byte[]? ExpandExactFrame(ReadOnlySpan<byte> compressed, int expandedSize, CancellationToken ct)
    {
        // .NET 10 DeflateStream.ReadCore (raw, not GZip): a nonempty read returns zero only
        // after the inflater reaches its terminal state or the source returned zero. The
        // private source refuses physical EOF instead and supplies only one byte at a time,
        // so a terminal read cannot hide unread whole trailing bytes in a prefetched buffer.
        // The caller declines this path on another runtime major; audit before extending it.
        // Neither lengths nor normal Stream.Position alone can attest the DEFLATE terminal.
        using var source = new ExactFrameInput(compressed.ToArray(), ct);
        using var deflate = new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
        byte[] expanded = new byte[expandedSize];
        try
        {
            for (int offset = 0; offset < expanded.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int count = deflate.Read(expanded.AsSpan(offset, Math.Min(4096, expanded.Length - offset)));
                if (count == 0) return null;
                offset += count;
            }
            Span<byte> probe = stackalloc byte[1];
            bool exact = deflate.Read(probe) == 0 && source.BytesSupplied == compressed.Length;
            ct.ThrowIfCancellationRequested();
            return exact ? expanded : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            return null;
        }
    }

    private sealed class ExactFrameInput(byte[] bytes, CancellationToken ct) : Stream
    {
        internal int BytesSupplied { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> destination)
        {
            ct.ThrowIfCancellationRequested();
            if (destination.IsEmpty) return 0;
            if (BytesSupplied == bytes.Length)
                throw new EndOfStreamException("ZIP member decoder required input after its declared frame.");
            destination[0] = bytes[BytesSupplied++];
            return 1;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static bool IsCanonicalName(ReadOnlySpan<byte> name, out bool newRootName)
    {
        newRootName = false;
        // Match only the ASCII extension case-insensitively. Preserve the original bytes for
        // local/central matching and citations; this is not a filesystem name normalizer.
        if (name.Length < 5 || !IsLetterOrDigit(name[0]) || name[^5] is (byte)' ' or (byte)'.'
            || name[^4] != (byte)'.' || (name[^3] | 0x20) != 'p' || (name[^2] | 0x20) != 'p'
            || (name[^1] | 0x20) != 't')
            return false;
        bool previousDot = false, newPunctuation = false;
        foreach (byte value in name[..^4])
        {
            if (!IsLetterOrDigit(value) &&
                value is not ((byte)'_' or (byte)'-' or (byte)' ' or (byte)'.' or (byte)'(' or (byte)')'))
                return false;
            // Version separators are allowed, but not empty dot-separated parts.
            if (value == (byte)'.' && previousDot) return false;
            previousDot = value == (byte)'.';
            newPunctuation |= previousDot || value is (byte)'(' or (byte)')';
        }
        newRootName = newPunctuation || !name[^4..].SequenceEqual(".ppt"u8);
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
