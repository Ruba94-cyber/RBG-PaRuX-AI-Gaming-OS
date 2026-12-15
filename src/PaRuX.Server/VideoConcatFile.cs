using System.Buffers.Binary;
using System.Text;

namespace PaRuX.Server;

/// <summary>Writes exact local clip filenames for FFmpeg's concat demuxer.</summary>
internal static class VideoConcatFile
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static Task WriteAsync(string manifestPath, IEnumerable<string> clipPaths, CancellationToken ct) =>
        File.WriteAllLinesAsync(manifestPath, clipPaths.Select(FileEntry).ToArray(), Utf8, ct);

    /// <summary>After the assembler exits, publish only a finished file with complete
    /// top-level MP4 framing. This neither decodes tracks nor checks frame count.</summary>
    internal static async Task PublishCompletedMp4Async(string stagedPath, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((File.GetAttributes(stagedPath)
            & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw InvalidOutput();
        await using (var stream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous | FileOptions.RandomAccess))
        {
            await RequireCompleteMp4EnvelopeAsync(stream, ct).ConfigureAwait(false);
        }

        // Staging is private to this operation. This check is not atomic
        // with cancellation or native filesystem replacement at File.Move.
        ct.ThrowIfCancellationRequested();
        File.Move(stagedPath, destination);
    }

    internal static async Task RequireCompleteMp4EnvelopeAsync(Stream stream, CancellationToken ct)
    {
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

    private static string FileEntry(string path)
    {
        if (string.IsNullOrEmpty(path) || path.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException("A video clip filename cannot be represented in the concat manifest.");

        // av_get_token: close the quoted segment, escape the literal apostrophe,
        // then reopen the segment. Backslashes inside the quotes remain literal.
        return "file '" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
