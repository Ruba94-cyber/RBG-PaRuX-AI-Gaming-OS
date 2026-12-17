using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Checks bounded top-level MP4 framing on one seekable handle, without decoding tracks.</summary>
internal static class CompleteMp4Envelope
{
    internal static async Task RequireCompleteAsync(Stream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanSeek) throw InvalidOutput();
        long openedLength = stream.Length;
        const int maxBoxes = 1024;
        bool sawMovie = false, sawMedia = false;
        var header = new byte[16];
        long offset = 0;
        for (int box = 0; offset < openedLength; box++)
        {
            ct.ThrowIfCancellationRequested();
            long remaining = openedLength - offset;
            if (box == maxBoxes || remaining < 8) throw InvalidOutput();
            stream.Position = offset;
            await ReadHeaderAsync(stream, header.AsMemory(0, 8), ct).ConfigureAwait(false);
            uint shortSize = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = shortSize == 1 ? 16 : 8;
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            if (shortSize == 0 || remaining < headerSize) throw InvalidOutput();
            ulong declaredLength = shortSize;
            if (shortSize == 1)
            {
                await ReadHeaderAsync(stream, header.AsMemory(8, 8), ct).ConfigureAwait(false);
                declaredLength = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8, 8));
            }
            if (declaredLength < (ulong)headerSize || declaredLength > (ulong)remaining) throw InvalidOutput();
            ulong payload = declaredLength - (ulong)headerSize;

            const uint ftyp = 0x66747970, moov = 0x6d6f6f76, mdat = 0x6d646174;
            if (box == 0)
            {
                if (type != ftyp || payload < 8 || (payload & 3) != 0) throw InvalidOutput();
            }
            else if (type == ftyp) throw InvalidOutput();
            if (type == moov)
            {
                if (sawMovie || payload < 8) throw InvalidOutput();
                sawMovie = true;
            }
            if (type == mdat)
            {
                if (payload == 0) throw InvalidOutput();
                sawMedia = true;
            }
            offset += (long)declaredLength;
        }
        ct.ThrowIfCancellationRequested();
        if (!sawMovie || !sawMedia || stream.Length != openedLength) throw InvalidOutput();
    }

    private static async Task ReadHeaderAsync(Stream stream, Memory<byte> header, CancellationToken ct)
    {
        try { await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw InvalidOutput(); }
    }

    private static InvalidDataException InvalidOutput() =>
        new("The assembled video does not have a complete MP4 container. No final video was published.");
}
