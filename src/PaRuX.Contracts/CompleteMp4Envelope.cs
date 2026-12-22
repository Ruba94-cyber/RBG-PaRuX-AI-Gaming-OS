using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Checks bounded MP4 framing on one seekable handle, optionally requiring declared narration tracks without decoding.</summary>
internal static class CompleteMp4Envelope
{
    internal readonly record struct ReviewedStoryShape(int Width, int Height, int EncodedSamples);

    internal static async Task RequireCompleteAsync(Stream stream, CancellationToken ct, bool requireNarration = false,
        int? expectedJoinedSamples = null, bool requirePortraitCanvas = false, ReviewedStoryShape? reviewedStoryShape = null,
        bool refuseKnownAudioOnly = false) =>
        _ = await InspectAsync(stream, ct, requireNarration, expectedJoinedSamples, requirePortraitCanvas,
            inspectShortSilent: false, reviewedStoryShape, refuseKnownAudioOnly).ConfigureAwait(false);

    internal static async Task<JoinedMp4VideoSamples.ShortSilentShape> InspectShortSilentAsync(Stream stream, CancellationToken ct) =>
        await InspectAsync(stream, ct, requireNarration: false, expectedJoinedSamples: null,
            requirePortraitCanvas: false, inspectShortSilent: true).ConfigureAwait(false)
        ?? throw JoinedMp4VideoSamples.InvalidOutput();

    private static async Task<JoinedMp4VideoSamples.ShortSilentShape?> InspectAsync(Stream stream, CancellationToken ct,
        bool requireNarration, int? expectedJoinedSamples, bool requirePortraitCanvas, bool inspectShortSilent,
        ReviewedStoryShape? reviewedStoryShape = null, bool refuseKnownAudioOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!stream.CanRead || !stream.CanSeek) throw InvalidOutput();
        long openedLength = stream.Length;
        const int maxBoxes = 1024;
        bool sawMovie = false, sawMedia = false;
        long movieStart = 0, movieEnd = 0;
        List<JoinedMp4VideoSamples.MediaExtent>? media =
            expectedJoinedSamples.HasValue || inspectShortSilent || reviewedStoryShape.HasValue ? [] : null;
        bool fragmented = false;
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
                movieStart = offset + headerSize;
                movieEnd = offset + (long)declaredLength;
            }
            if (type is (0x6d6f6f66 or 0x6d667261)) // moof or mfra
            {
                fragmented = true;
                if (expectedJoinedSamples.HasValue || requirePortraitCanvas || inspectShortSilent)
                    throw JoinedMp4VideoSamples.InvalidOutput();
            }
            if (type == mdat)
            {
                if (payload == 0) throw InvalidOutput();
                sawMedia = true;
                media?.Add(new(offset + headerSize, offset + (long)declaredLength));
            }
            offset += (long)declaredLength;
        }
        if (!sawMovie || !sawMedia) throw InvalidOutput();
        if (requireNarration)
        {
            var tracks = await InspectTrackHandlersAsync(stream, movieStart, movieEnd, header, ct).ConfigureAwait(false);
            // The narrated assembler explicitly maps one video and one audio input.
            if (tracks.Video != 1 || tracks.Audio != 1)
                throw new InvalidDataException("The generated story does not declare exactly one video and one narration track.");
        }
        else if (refuseKnownAudioOnly && !fragmented &&
            await DeclaresOnlyAudioAsync(stream, movieStart, movieEnd, ct).ConfigureAwait(false))
        {
            throw new InvalidDataException("The completed result declares only audio tracks. No final video was published.");
        }
        JoinedMp4VideoSamples.ShortSilentShape? result = null;
        bool observeStory = reviewedStoryShape.HasValue && !fragmented
            && movieEnd - movieStart <= JoinedMp4VideoSamples.MaximumMovieBytes;
        if (expectedJoinedSamples.HasValue || requirePortraitCanvas || inspectShortSilent || observeStory)
        {
            long length = movieEnd - movieStart;
            if (length > JoinedMp4VideoSamples.MaximumMovieBytes
                || expectedJoinedSamples is < 1 or > JoinedMp4VideoSamples.MaximumSamples)
                throw JoinedMp4VideoSamples.InvalidOutput();
            var movie = new byte[(int)length];
            stream.Position = movieStart;
            await ReadHeaderAsync(stream, movie, ct).ConfigureAwait(false);
            if (expectedJoinedSamples is int exact) JoinedMp4VideoSamples.RequireExact(movie, media!, exact, ct);
            if (inspectShortSilent) result = JoinedMp4VideoSamples.InspectShortSilent(movie, media!, ct);
            if (requirePortraitCanvas) JoinedMp4VideoSamples.RequirePortraitCanvas(movie, ct, narrated: requireNarration);
            if (observeStory)
                CheckReviewedStoryObservation(movie, media!, reviewedStoryShape!.Value, ct);
        }
        ct.ThrowIfCancellationRequested();
        if (stream.Length != openedLength) throw InvalidOutput();
        return result;
    }

    // Only positive disagreement from supported, in-file silent AVC sample tables
    // refuses a new story result. Unsupported layouts keep existing envelope behavior.
    // The sample count is not playback timing; this check does not decode or attest FPS.
    private static void CheckReviewedStoryObservation(ReadOnlySpan<byte> movie,
        IReadOnlyList<JoinedMp4VideoSamples.MediaExtent> media, ReviewedStoryShape expected, CancellationToken ct)
    {
        JoinedMp4VideoSamples.ObservedSilentAvc observed;
        try { observed = JoinedMp4VideoSamples.ObserveSilentAvc(movie, media, ct); }
        catch (InvalidDataException) { return; }
        if (observed.Frames != expected.EncodedSamples)
            throw new InvalidDataException("The generated story video contains a different encoded sample count than the reviewed plan. No story result was published.");
        if ((observed.DeclaredWidth is int width && width != expected.Width)
            || (observed.DeclaredHeight is int height && height != expected.Height))
            throw new InvalidDataException("The generated story video declares a different untransformed canvas than the reviewed plan. No story result was published.");
    }

    // This optional check proves an audio-only declaration, not codec support, samples or decode.
    // Unknown or unsupported inner layouts retain the generic framing result above.
    private static async Task<bool> DeclaresOnlyAudioAsync(Stream stream, long movieStart, long movieEnd,
        CancellationToken ct)
    {
        try
        {
            var tracks = await InspectTrackHandlersAsync(stream, movieStart, movieEnd, new byte[24], ct,
                requireCanonicalReservedFields: true).ConfigureAwait(false);
            return tracks.Total > 0 && tracks.Audio == tracks.Total;
        }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>Inspect only moov/trak/mdia/hdlr; sample data and unknown children are never buffered or scanned.</summary>
    private static async Task<(int Total, int Video, int Audio)> InspectTrackHandlersAsync(
        Stream stream, long movieStart, long movieEnd, byte[] header,
        CancellationToken ct, bool requireCanonicalReservedFields = false)
    {
        const uint trak = 0x7472616b, mdia = 0x6d646961, hdlr = 0x68646c72;
        const uint video = 0x76696465, audio = 0x736f756e;
        int boxesRemaining = 4096;
        int totalTracks = 0, videoTracks = 0, audioTracks = 0;
        for (long offset = movieStart; offset < movieEnd;)
        {
            var child = await ReadChildAsync(offset, movieEnd).ConfigureAwait(false);
            offset = child.End;
            if (child.Type != trak) continue;

            bool sawMedia = false;
            uint? handler = null;
            for (long part = child.Start; part < child.End;)
            {
                var trackChild = await ReadChildAsync(part, child.End).ConfigureAwait(false);
                part = trackChild.End;
                if (trackChild.Type != mdia) continue;
                if (sawMedia) throw InvalidOutput();
                sawMedia = true;

                for (long field = trackChild.Start; field < trackChild.End;)
                {
                    var mediaChild = await ReadChildAsync(field, trackChild.End).ConfigureAwait(false);
                    field = mediaChild.End;
                    if (mediaChild.Type != hdlr) continue;
                    // FullBox version/flags, pre_defined, handler type and three reserved words.
                    if (handler.HasValue || mediaChild.End - mediaChild.Start < 24) throw InvalidOutput();
                    stream.Position = mediaChild.Start;
                    await ReadHeaderAsync(stream, header.AsMemory(0, requireCanonicalReservedFields ? 24 : 12), ct).ConfigureAwait(false);
                    if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0
                        || BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4)) != 0
                        || requireCanonicalReservedFields && header.AsSpan(12, 12).ContainsAnyExcept((byte)0))
                        throw InvalidOutput();
                    handler = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
                }
            }

            if (!handler.HasValue) throw InvalidOutput();
            totalTracks++;
            if (handler == video) videoTracks++;
            if (handler == audio) audioTracks++;
        }

        return (totalTracks, videoTracks, audioTracks);

        async Task<(uint Type, long Start, long End)> ReadChildAsync(long offset, long end)
        {
            ct.ThrowIfCancellationRequested();
            long remaining = end - offset;
            if (--boxesRemaining < 0 || remaining < 8) throw InvalidOutput();
            stream.Position = offset;
            await ReadHeaderAsync(stream, header.AsMemory(0, 8), ct).ConfigureAwait(false);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            int headerSize = size == 1 ? 16 : 8;
            if (size == 0 || remaining < headerSize) throw InvalidOutput();
            ulong length = size;
            if (size == 1)
            {
                await ReadHeaderAsync(stream, header.AsMemory(8, 8), ct).ConfigureAwait(false);
                length = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8, 8));
            }
            if (length < (ulong)headerSize || length > (ulong)remaining) throw InvalidOutput();
            return (type, offset + headerSize, offset + (long)length);
        }
    }

    private static async Task ReadHeaderAsync(Stream stream, Memory<byte> header, CancellationToken ct)
    {
        try { await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw InvalidOutput(); }
    }

    private static InvalidDataException InvalidOutput() =>
        new("The assembled video does not have a complete MP4 container. No final video was published.");
}
