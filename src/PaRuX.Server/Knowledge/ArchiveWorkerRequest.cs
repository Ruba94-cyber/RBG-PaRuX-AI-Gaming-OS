using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Input-only transport prerequisite for a future independently contained worker.
/// This codec opens no file, invokes no decoder, and accepts no path or options.
/// The digest binds the transmitted bytes; it is not authorization, provenance or containment.
/// </summary>
internal static class ArchiveWorkerRequest
{
    // PRXQ V1: five magic/version bytes; one 7z kind byte; uint32 LE compressed length;
    // a 32-byte SHA-256 of exactly that body; the body; EOF. Empty requests are refused.
    private static ReadOnlySpan<byte> Preamble => "PRXQ\x01"u8;
    private const byte SevenZipKind = 1;
    private const int KindOffset = 5;
    private const int LengthOffset = KindOffset + 1;
    private const int DigestOffset = LengthOffset + sizeof(uint);
    private const int DigestBytes = 32;
    internal const int HeaderBytes = DigestOffset + DigestBytes;
    internal const int MaxCompressedBytes = 32 * 1024 * 1024;
    private const int BlockBytes = 64 * 1024;

    private static ReadOnlySpan<byte> SevenZipSignature => [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c];
    internal const int SevenZipSignatureBytes = 6;

    // Exact, private source bytes for one attempt. The magic is only a format
    // discriminator. No container headers are parsed and no decoder is loaded here.
    internal static async Task<ReadOnlyMemory<byte>> ReadSourceAsync(Stream source, int length, CancellationToken cancellationToken)
    {
        if (length is < SevenZipSignatureBytes or > MaxCompressedBytes) throw Invalid();
        cancellationToken.ThrowIfCancellationRequested();
        byte[] signature = new byte[SevenZipSignatureBytes];
        await ReadExactAsync(source, signature, cancellationToken).ConfigureAwait(false);
        if (!signature.AsSpan().SequenceEqual(SevenZipSignature)) throw Invalid();

        byte[] body = new byte[length];
        signature.CopyTo(body, 0);
        for (int offset = signature.Length; offset < body.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(BlockBytes, body.Length - offset);
            await ReadExactAsync(source, body.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            offset += count;
        }
        byte[] eof = new byte[1];
        if (await source.ReadAsync(eof, cancellationToken).ConfigureAwait(false) != 0) throw Invalid();
        cancellationToken.ThrowIfCancellationRequested();
        return body;
    }

    /// <summary>Return a privately allocated payload only after all framing and integrity checks.</summary>
    internal static async Task<ReadOnlyMemory<byte>> ReadAsync(Stream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] header = new byte[HeaderBytes];
        await ReadExactAsync(source, header, cancellationToken).ConfigureAwait(false);
        if (!header.AsSpan(0, KindOffset).SequenceEqual(Preamble) || header[KindOffset] != SevenZipKind)
            throw Invalid();
        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(LengthOffset));
        if (declared is 0 or > MaxCompressedBytes)
            throw Invalid();

        byte[] body = new byte[(int)declared]; // admitted length is the entire body allocation
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < body.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(BlockBytes, body.Length - offset);
            await ReadExactAsync(source, body.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            digest.AppendData(body, offset, count);
            offset += count;
        }
        if (!CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), header.AsSpan(DigestOffset)))
            throw Invalid();

        byte[] eofCheck = new byte[1];
        if (await source.ReadAsync(eofCheck, cancellationToken).ConfigureAwait(false) != 0)
            throw Invalid(); // A single probe, not a drain of extra input.
        cancellationToken.ThrowIfCancellationRequested();
        return body;
    }

    /// <summary>Write one request from caller-owned stable bytes; the caller must close its output to signal EOF.</summary>
    internal static async Task WriteAsync(Stream destination, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (body.Length is 0 or > MaxCompressedBytes)
            throw Invalid();

        byte[] header = new byte[HeaderBytes];
        Preamble.CopyTo(header);
        header[KindOffset] = SevenZipKind;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(LengthOffset), (uint)body.Length);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int offset = 0; offset < body.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(BlockBytes, body.Length - offset);
            digest.AppendData(body.Span.Slice(offset, count));
            offset += count;
        }
        if (!digest.TryGetHashAndReset(header.AsSpan(DigestOffset), out int written) || written != DigestBytes)
            throw Invalid();
        cancellationToken.ThrowIfCancellationRequested();
        await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        for (int offset = 0; offset < body.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(BlockBytes, body.Length - offset);
            await destination.WriteAsync(body.Slice(offset, count), cancellationToken).ConfigureAwait(false);
            offset += count;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task ReadExactAsync(Stream source, Memory<byte> target, CancellationToken cancellationToken)
    {
        try
        {
            await source.ReadExactlyAsync(target, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (EndOfStreamException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() => new("Invalid archive worker request.");
}
