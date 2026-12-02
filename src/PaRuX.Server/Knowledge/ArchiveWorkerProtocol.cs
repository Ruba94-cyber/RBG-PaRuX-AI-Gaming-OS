using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PaRuX.Server.Knowledge;

internal enum ArchiveWorkerStatus : byte { Complete = 1, Truncated = 2, Failed = 3 }

internal sealed record ArchiveWorkerText(string VirtualPath, string Text);
internal sealed record ArchiveWorkerOutput(ArchiveWorkerStatus Status, IReadOnlyList<ArchiveWorkerText> Records);

/// <summary>
/// Output-only protocol prerequisite. The future host must enforce a deadline, close/kill on failure,
/// and separately verify worker exit before publishing records under its own trusted source identity.
/// This protocol does not start a worker or interpret a virtual path as a filesystem path.
/// </summary>
internal static class ArchiveWorkerProtocol
{
    // Magic/version, then (LE int32 payload size, payload) frames:
    // text = kind 1, LE int32 path byte length, strict UTF-8 path, strict UTF-8 text;
    // terminal = kind 2, one status byte. Terminal must be followed by EOF.
    private static readonly byte[] Preamble = "PRXA\x01"u8.ToArray();
    private const byte TextKind = 1;
    private const byte TerminalKind = 2;
    internal const int MaxFrameBytes = 256 * 1024;
    internal const int MaxTotalBytes = 4 * 1024 * 1024;
    internal const int MaxRecords = 4096;
    internal const int MaxPathBytes = 2048;
    private static readonly UTF8Encoding Utf8 = new(false, true);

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

            if (payload[0] != TerminalKind || payload.Length != 2) throw InvalidOutput();
            var status = (ArchiveWorkerStatus)payload[1];
            ValidateTerminal(status, staged.Count);
            if (await input.ReadAsync(length.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                throw InvalidOutput();
            cancellationToken.ThrowIfCancellationRequested();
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
            var record = result.Records[i];
            ValidatePath(record.VirtualPath);
            ValidateText(record.Text);
            try
            {
                int pathSize = Utf8.GetByteCount(record.VirtualPath);
                if (pathSize is <= 0 or > MaxPathBytes || record.Text.Length > MaxFrameBytes)
                    throw InvalidOutput();
                int textSize = Utf8.GetByteCount(record.Text);
                int size = 1 + sizeof(int) + pathSize + textSize;
                total = Charge(total, size);
                var frame = new byte[sizeof(int) + size];
                BinaryPrimitives.WriteInt32LittleEndian(frame, size);
                frame[sizeof(int)] = TextKind;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(sizeof(int) + 1), pathSize);
                Utf8.GetBytes(record.VirtualPath, frame.AsSpan(2 * sizeof(int) + 1, pathSize));
                Utf8.GetBytes(record.Text, frame.AsSpan(2 * sizeof(int) + 1 + pathSize));
                frames.Add(frame);
            }
            catch (EncoderFallbackException) { throw InvalidOutput(); }
        }

        _ = Charge(total, 2);
        await output.WriteAsync(Preamble, cancellationToken).ConfigureAwait(false);
        foreach (var frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await output.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        byte[] terminal = [2, 0, 0, 0, TerminalKind, (byte)result.Status];
        await output.WriteAsync(terminal, cancellationToken).ConfigureAwait(false);
    }

    private static int Charge(int total, int payloadBytes)
    {
        if (payloadBytes is <= 0 or > MaxFrameBytes || payloadBytes > MaxTotalBytes - total - sizeof(int))
            throw InvalidOutput();
        return total + sizeof(int) + payloadBytes;
    }

    private static ArchiveWorkerText DecodeText(byte[] payload)
    {
        const int offset = 1 + sizeof(int);
        if (payload.Length <= offset) throw InvalidOutput();
        int pathSize = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(1));
        if (pathSize is <= 0 or > MaxPathBytes || pathSize >= payload.Length - offset) throw InvalidOutput();
        try
        {
            string path = Utf8.GetString(payload.AsSpan(offset, pathSize));
            string text = Utf8.GetString(payload.AsSpan(offset + pathSize));
            ValidatePath(path);
            ValidateText(text);
            return new ArchiveWorkerText(path, text);
        }
        catch (DecoderFallbackException) { throw InvalidOutput(); }
    }

    private static void ValidatePath(string path)
    {
        if (path.Length is 0 or > MaxPathBytes) throw InvalidOutput();
        // Reject unpaired UTF-16 from the writer before normalization; the reader's UTF-8 decoder
        // already guarantees valid scalars. Controls, spoofing format marks and drive/path aliases
        // are not permitted. '!' is a boundary between nested relative member paths.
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

        foreach (var segment in path.Split('/', '!'))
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
        catch (EndOfStreamException) { throw InvalidOutput(); }
    }

    private static InvalidDataException InvalidOutput() => new("Invalid archive worker output.");
}
