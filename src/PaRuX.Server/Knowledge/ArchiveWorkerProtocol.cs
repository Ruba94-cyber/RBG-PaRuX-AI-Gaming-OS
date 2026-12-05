using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PaRuX.Server.Knowledge;

internal enum ArchiveWorkerStatus : byte { Complete = 1, Truncated = 2, Failed = 3 }

/// <summary>One relative member pathname and (only when nested) a second relative member pathname.</summary>
internal sealed record ArchiveWorkerMemberPath(string Member, string? NestedMember = null);

internal sealed record ArchiveWorkerText(ArchiveWorkerMemberPath MemberPath, string Text)
{
    // Convenience for a single literal member. In particular, '!' is never a separator here.
    internal ArchiveWorkerText(string member, string text) : this(new ArchiveWorkerMemberPath(member), text) { }
}
internal sealed record ArchiveWorkerOutput(ArchiveWorkerStatus Status, IReadOnlyList<ArchiveWorkerText> Records);

/// <summary>
/// Output-only protocol prerequisite. The future host must enforce a deadline, close/kill on failure,
/// and separately verify worker exit before publishing records under its own trusted source identity.
/// This protocol does not start a worker or interpret a virtual path as a filesystem path.
/// </summary>
internal static class ArchiveWorkerProtocol
{
    // V2 magic/version, then (LE int32 payload size, payload) frames:
    // text = kind 1, byte member count (1 or 2), then each member and the text as
    // (LE int32 byte length, strict UTF-8). terminal = kind 2, one status byte, followed by EOF.
    // V1 is not accepted: its flattened path cannot attest typed per-member identity.
    private static readonly byte[] Preamble = "PRXA\x02"u8.ToArray();
    private const byte TextKind = 1;
    private const byte TerminalKind = 2;
    internal const int MaxFrameBytes = 256 * 1024;
    internal const int MaxTotalBytes = 4 * 1024 * 1024;
    internal const int MaxRecords = 4096;
    internal const int MaxPathBytes = 2048;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private const int TerminalPayloadBytes = 2;
    internal static int MaxTextWireBytes => MaxTotalBytes - Preamble.Length - sizeof(int) - TerminalPayloadBytes;

    internal static int TextPayloadBytes(int memberBytes, int nestedMemberBytes, int textBytes, bool nested) =>
        2 + (nested ? 3 : 2) * sizeof(int) + memberBytes + nestedMemberBytes + textBytes;

    internal static async Task<ArchiveWorkerOutput> ReadAsync(Stream input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var header = new byte[Preamble.Length];
        await ReadExactAsync(input, header, cancellationToken).ConfigureAwait(false);
        if (!header.AsSpan().SequenceEqual(Preamble)) throw InvalidOutput();

        int total = Preamble.Length;
        var length = new byte[sizeof(int)];
        var staged = new List<ArchiveWorkerText>();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReadExactAsync(input, length, cancellationToken).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadInt32LittleEndian(length);
            total = Charge(total, size);
            var payload = new byte[size];
            await ReadExactAsync(input, payload, cancellationToken).ConfigureAwait(false);

            if (payload[0] == TextKind)
            {
                if (staged.Count >= MaxRecords) throw InvalidOutput();
                staged.Add(DecodeText(payload));
                continue;
            }

            if (payload[0] != TerminalKind || payload.Length != TerminalPayloadBytes) throw InvalidOutput();
            var status = (ArchiveWorkerStatus)payload[1];
            ValidateTerminal(status, staged.Count);
            int trailingBytes = await input.ReadAsync(length.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (trailingBytes != 0) throw InvalidOutput();
            return new ArchiveWorkerOutput(status, staged.AsReadOnly());
        }
    }

    internal static async Task WriteAsync(Stream output, ArchiveWorkerOutput result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int count = result.Records.Count;
        if (count > MaxRecords) throw InvalidOutput();
        ValidateTerminal(result.Status, count);

        // Validate and stage before writing the preamble. A transport failure can still interrupt
        // a write, but the receiver rejects partial streams and never publishes provisional text.
        var frames = new List<byte[]>(count);
        int total = Preamble.Length;
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArchiveWorkerText record = result.Records[i];
            if (record.MemberPath is not { } path) throw InvalidOutput();
            ValidateMember(path.Member);
            if (path.NestedMember is not null) ValidateMember(path.NestedMember);
            ValidateText(record.Text);
            try
            {
                int firstSize = Utf8.GetByteCount(path.Member);
                int secondSize = path.NestedMember is null ? 0 : Utf8.GetByteCount(path.NestedMember);
                // As in the former cap, a nested boundary consumes one byte of the logical path budget.
                int boundary = path.NestedMember is null ? 0 : 1;
                if (firstSize + secondSize + boundary > MaxPathBytes) throw InvalidOutput();
                int textSize = Utf8.GetByteCount(record.Text);
                int size = TextPayloadBytes(firstSize, secondSize, textSize, boundary != 0);
                total = Charge(total, size);
                var frame = new byte[sizeof(int) + size];
                BinaryPrimitives.WriteInt32LittleEndian(frame, size);
                frame[sizeof(int)] = TextKind;
                frame[sizeof(int) + 1] = (byte)(1 + boundary);
                int offset = sizeof(int) + 2;
                WriteField(frame, ref offset, path.Member, firstSize);
                if (path.NestedMember is not null) WriteField(frame, ref offset, path.NestedMember, secondSize);
                WriteField(frame, ref offset, record.Text, textSize);
                frames.Add(frame);
            }
            catch (EncoderFallbackException) { throw InvalidOutput(); }
        }

        _ = Charge(total, TerminalPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();
        await output.WriteAsync(Preamble, cancellationToken).ConfigureAwait(false);
        foreach (var frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await output.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        byte[] terminal = [2, 0, 0, 0, TerminalKind, (byte)result.Status];
        await output.WriteAsync(terminal, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static int Charge(int total, int payloadBytes)
    {
        if (payloadBytes is <= 0 or > MaxFrameBytes || payloadBytes > MaxTotalBytes - total - sizeof(int))
            throw InvalidOutput();
        return total + sizeof(int) + payloadBytes;
    }

    private static ArchiveWorkerText DecodeText(byte[] payload)
    {
        if (payload.Length < 2 || payload[1] is not (1 or 2)) throw InvalidOutput();
        int offset = 2;
        ReadOnlySpan<byte> first = ReadField(payload, ref offset, MaxPathBytes);
        ReadOnlySpan<byte> second = payload[1] == 2
            ? ReadField(payload, ref offset, MaxPathBytes - first.Length - 1)
            : default;
        ReadOnlySpan<byte> textBytes = ReadField(payload, ref offset, MaxFrameBytes);
        if (offset != payload.Length) throw InvalidOutput();
        try
        {
            string member = Utf8.GetString(first);
            string? nested = second.IsEmpty ? null : Utf8.GetString(second);
            string text = Utf8.GetString(textBytes);
            ValidateMember(member);
            if (nested is not null) ValidateMember(nested);
            ValidateText(text);
            return new ArchiveWorkerText(new ArchiveWorkerMemberPath(member, nested), text);
        }
        catch (DecoderFallbackException) { throw InvalidOutput(); }
    }

    private static ReadOnlySpan<byte> ReadField(ReadOnlySpan<byte> payload, ref int offset, int maxBytes)
    {
        if (payload.Length - offset < sizeof(int)) throw InvalidOutput();
        int size = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]);
        offset += sizeof(int);
        if (size <= 0 || size > maxBytes || size > payload.Length - offset) throw InvalidOutput();
        ReadOnlySpan<byte> value = payload.Slice(offset, size);
        offset += size;
        return value;
    }

    private static void WriteField(Span<byte> frame, ref int offset, string value, int size)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame[offset..], size);
        offset += sizeof(int);
        Utf8.GetBytes(value, frame.Slice(offset, size));
        offset += size;
    }

    private static void ValidateMember(string? path)
    {
        if (path is not { Length: > 0 and <= MaxPathBytes }) throw InvalidOutput();
        // Reject unpaired UTF-16 before normalization. Only '/' separates components of this relative member path.
        // Literal '!' is an ordinary character; the explicit wire member count carries archive nesting.
        try
        {
            _ = Utf8.GetByteCount(path);
            if (!path.IsNormalized(NormalizationForm.FormC)) throw InvalidOutput();
        }
        catch (EncoderFallbackException) { throw InvalidOutput(); }

        foreach (Rune rune in path.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw InvalidOutput();

        foreach (var segment in path.Split('/'))
            if (segment.Length == 0 || segment is "." or ".." || char.IsWhiteSpace(segment[0])
                || char.IsWhiteSpace(segment[^1]) || segment.EndsWith('.')
                || segment.AsSpan().ContainsAny("\\:\"<>|?*#"))
                throw InvalidOutput();
    }

    private static void ValidateText(string text)
    {
        if (text.Length is 0 or > MaxFrameBytes || text.Contains('\0')) throw InvalidOutput();
    }

    private static void ValidateTerminal(ArchiveWorkerStatus status, int recordCount)
    {
        if (status is not (ArchiveWorkerStatus.Complete or ArchiveWorkerStatus.Truncated or ArchiveWorkerStatus.Failed)
            || (status == ArchiveWorkerStatus.Failed && recordCount != 0))
            throw InvalidOutput();
    }

    private static async Task ReadExactAsync(Stream input, Memory<byte> output, CancellationToken cancellationToken)
    {
        try { await input.ReadExactlyAsync(output, cancellationToken).ConfigureAwait(false); }
        catch (EndOfStreamException) { cancellationToken.ThrowIfCancellationRequested(); throw InvalidOutput(); }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static InvalidDataException InvalidOutput() => new("Invalid archive worker output.");
}
