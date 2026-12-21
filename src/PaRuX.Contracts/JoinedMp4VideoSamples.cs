using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Checks the sample counts and in-file sample byte extents of an owned, silent libx264 MP4 result without decoding.</summary>
internal static class JoinedMp4VideoSamples
{
    // Bounded above the largest supported saved clip count/size (128 * 97).
    internal const int MaximumSamples = 16384;
    internal const int MaximumMovieBytes = 1024 * 1024;

    private const uint Trak = 0x7472616b, Mdia = 0x6d646961, Hdlr = 0x68646c72, Minf = 0x6d696e66, Stbl = 0x7374626c;
    private const uint Stsd = 0x73747364, Stsz = 0x7374737a, Stts = 0x73747473;
    private const uint Stsc = 0x73747363, Stco = 0x7374636f, Co64 = 0x636f3634;
    private const uint Dinf = 0x64696e66, Dref = 0x64726566, Url = 0x75726c20;

    internal readonly record struct MediaExtent(long Start, long End);

    // Independent pairs are currently limited to the approved short-video canvas
    // envelope and its exact 16 fps clock; they do not raise any model cap.
    internal readonly record struct ShortSilentClock(int Width, int Height)
    {
        internal const int Fps = 16;
        internal const int MaximumFrames = 34;
        internal bool IsSupported => Width is >= 16 and <= 640 && Height is >= 16 and <= 640
            && Width % 16 == 0 && Height % 16 == 0 && Width * Height <= 640 * 352;
    }

    internal readonly record struct ShortSilentShape(int Width, int Height, int Frames);

    internal static void RequireExact(ReadOnlySpan<byte> movie, IReadOnlyList<MediaExtent> mediaExtents, int expected,
        CancellationToken ct) => _ = Require(movie, mediaExtents, expected, inspectShortSilent: false, ct);

    internal static ShortSilentShape InspectShortSilent(ReadOnlySpan<byte> movie, IReadOnlyList<MediaExtent> mediaExtents,
        CancellationToken ct) => Require(movie, mediaExtents, expectedSamples: null, inspectShortSilent: true, ct)
            ?? throw InvalidOutput();

    internal readonly record struct ObservedSilentAvc(int Frames, int? DeclaredWidth, int? DeclaredHeight);

    internal static ObservedSilentAvc ObserveSilentAvc(ReadOnlySpan<byte> movie, IReadOnlyList<MediaExtent> mediaExtents,
        CancellationToken ct)
    {
        ShortSilentShape shape = Require(movie, mediaExtents, expectedSamples: null, inspectShortSilent: false, ct,
            observeEncodedShape: true) ?? throw InvalidOutput();
        return new(shape.Frames, shape.Width > 0 ? shape.Width : null, shape.Height > 0 ? shape.Height : null);
    }

    private static ShortSilentShape? Require(ReadOnlySpan<byte> movie, IReadOnlyList<MediaExtent> mediaExtents,
        int? expectedSamples, bool inspectShortSilent, CancellationToken ct, bool observeEncodedShape = false)
    {
        if (expectedSamples is < 1 or > MaximumSamples || movie.Length > MaximumMovieBytes || mediaExtents.Count == 0)
            throw InvalidOutput();
        int remainingBoxes = 4096;
        // FFmpeg maps one plain video track with -an. Extra/fragmented tracks do not
        // supply a comparable count for this specifically owned output format.
        var track = RequireOnly(movie, Trak, 0x6d766578 /* mvex */, ref remainingBoxes, ct);
        var media = RequireOnly(track, Mdia, 0, ref remainingBoxes, ct);
        var handler = RequireOnly(media, Hdlr, 0, ref remainingBoxes, ct);
        if (handler.Length < 24 || Read32(handler) != 0 || Read32(handler[4..]) != 0
            || Read32(handler[8..]) != 0x76696465 /* vide */)
            throw InvalidOutput();
        var info = RequireOnly(media, Minf, 0, ref remainingBoxes, ct);
        var table = RequireOnly(info, Stbl, 0, ref remainingBoxes, ct);
        // FFmpeg uses exactly one self-contained URL entry (flag 1, no location).
        // A numeric chunk offset is not local if the sample entry selects an external data source.
        var dataInfo = RequireOnly(info, Dinf, 0, ref remainingBoxes, ct);
        var dataReference = RequireOnly(dataInfo, Dref, 0, ref remainingBoxes, ct);
        if (dataReference.Length < 8 || Read32(dataReference) != 0 || Read32(dataReference[4..]) != 1)
            throw InvalidOutput();
        var reference = ReadBox(dataReference[8..], ref remainingBoxes, ct);
        if (reference.Type != Url || reference.Size != dataReference.Length - 8
            || reference.Size - reference.Header != 4 || Read32(dataReference[(8 + reference.Header)..]) != 1)
            throw InvalidOutput();

        ReadOnlySpan<byte> description = default, sizes = default, timing = default, chunkMap = default, chunkOffsets = default, composition = default;
        int offsetWidth = 0;
        while (!table.IsEmpty)
        {
            var atom = ReadBox(table, ref remainingBoxes, ct);
            var box = table[atom.Header..atom.Size];
            table = table[atom.Size..];
            switch (atom.Type)
            {
                case Stsd: description = OnlyValue(description, box); break;
                case Stsz: sizes = OnlyValue(sizes, box); break;
                case Stts: timing = OnlyValue(timing, box); break;
                case 0x63747473 /* ctts */ when inspectShortSilent:
                    composition = OnlyValue(composition, box);
                    break;
                case Stsc: chunkMap = OnlyValue(chunkMap, box); break;
                case Stco:
                case Co64:
                    chunkOffsets = OnlyValue(chunkOffsets, box);
                    offsetWidth = atom.Type == Stco ? 4 : 8;
                    break;
                case 0x73747a32: // stz2: compact size is not the selected encoder contract
                case 0x73656e63: // senc: encrypted samples
                case 0x7361697a: // saiz
                case 0x7361696f: // saio
                    throw InvalidOutput();
            }
        }

        // stsd FullBox header and exactly one ordinary AVC visual entry. The 78-byte
        // visual entry header precedes its child configuration boxes.
        if (description.Length < 8 || Read32(description) != 0 || Read32(description[4..]) != 1)
            throw InvalidOutput();
        description = description[8..];
        var entry = ReadBox(description, ref remainingBoxes, ct);
        var avc = description[entry.Header..entry.Size];
        if (description.Length != entry.Size || entry.Type != 0x61766331 /* avc1 */ || avc.Length < 78
            || BinaryPrimitives.ReadUInt16BigEndian(avc[6..]) != 1)
            throw InvalidOutput();
        _ = RequireOnly(avc[78..], 0x61766343 /* avcC */, 0x73696e66 /* sinf */, ref remainingBoxes, ct);
        // stsz either declares one constant positive size or exactly one entry per sample.
        if (sizes.Length < 12 || Read32(sizes) != 0) throw InvalidOutput();
        uint actual = Read32(sizes[8..]);
        if (actual is 0 or > MaximumSamples || (expectedSamples is int required && actual != required)
            || (inspectShortSilent && actual > ShortSilentClock.MaximumFrames)) throw InvalidOutput();
        int expected = (int)actual;
        var shape = new ShortSilentShape(BinaryPrimitives.ReadUInt16BigEndian(avc[24..]),
            BinaryPrimitives.ReadUInt16BigEndian(avc[26..]), expected);
        if (inspectShortSilent && !new ShortSilentClock(shape.Width, shape.Height).IsSupported) throw InvalidOutput();
        uint clockStep = 0;
        if (inspectShortSilent)
        {
            ReadOnlySpan<byte> mediaHeader = RequireOnly(media, 0x6d646864 /* mdhd */, 0, ref remainingBoxes, ct);
            if (mediaHeader.Length is not (24 or 36) || (Read32(mediaHeader) & 0x00ffffff) != 0
                || (mediaHeader.Length == 24 ? mediaHeader[0] != 0 : mediaHeader[0] != 1)) throw InvalidOutput();
            int clockField = mediaHeader[0] == 0 ? 12 : 20;
            uint scale = Read32(mediaHeader[clockField..]);
            ulong duration = mediaHeader[0] == 0 ? Read32(mediaHeader[(clockField + 4)..])
                : BinaryPrimitives.ReadUInt64BigEndian(mediaHeader[(clockField + 4)..]);
            if (scale == 0 || scale % ShortSilentClock.Fps != 0) throw InvalidOutput();
            clockStep = scale / ShortSilentClock.Fps;
            if (duration != (ulong)clockStep * (uint)expected) throw InvalidOutput();
        }
        uint uniform = Read32(sizes[4..]);
        if (sizes.Length != 12 + (uniform == 0 ? 4 * expected : 0)) throw InvalidOutput();
        // stts aggregates decode timing by run, so sum the sample counts, not
        // the number of timing rows or the decode/presentation duration.
        if (timing.Length < 8 || Read32(timing) != 0) throw InvalidOutput();
        uint rows = Read32(timing[4..]);
        if (rows is 0 || rows > (uint)expected || timing.Length != 8 + 8 * (int)rows)
            throw InvalidOutput();
        uint samples = 0;
        for (int i = 8; i < timing.Length; i += 8)
        {
            ct.ThrowIfCancellationRequested();
            uint countHere = Read32(timing[i..]);
            uint delta = Read32(timing[(i + 4)..]);
            if (countHere is 0 || countHere > (uint)expected - samples || delta is 0
                || (inspectShortSilent && delta != clockStep)) throw InvalidOutput();
            samples += countHere;
        }
        if (samples != (uint)expected) throw InvalidOutput();
        if (inspectShortSilent)
        {
            long firstPresentation = composition.IsEmpty ? 0 : RequireSimplePresentationClock(composition, expected, clockStep, ct);
            RequireSimpleEditTimeline(movie, track, firstPresentation, expected, ref remainingBoxes, ct);
        }
        RequireChunkExtents(chunkMap, chunkOffsets, offsetWidth, sizes, uniform, mediaExtents, expected, ct);
        if (observeEncodedShape && !HasConsistentUntransformedCanvas(track, avc, shape, ref remainingBoxes, ct))
            return new(0, 0, expected);
        return (inspectShortSilent || observeEncodedShape) ? shape : null;
    }

    private static bool HasConsistentUntransformedCanvas(ReadOnlySpan<byte> track, ReadOnlySpan<byte> avc,
        ShortSilentShape sample, ref int budget, CancellationToken ct)
    {
        // These are agreeing container declarations, not decoded pixel geometry.
        // Leave canvas unknown when an edit to its display geometry is possible.
        if (sample.Width <= 0 || sample.Height <= 0) return false;
        try
        {
            var header = RequireOnly(track, 0x746b6864 /* tkhd */, 0, ref budget, ct);
            if (header.Length is not (84 or 96) || (header.Length == 84 ? header[0] != 0 : header[0] != 1))
                return false;
            int matrix = header[0] == 0 ? 40 : 52;
            for (int i = 0; i < 9; i++)
                if (Read32(header[(matrix + 4 * i)..]) != (i == 8 ? 0x40000000u : i is 0 or 4 ? 0x00010000u : 0))
                    return false;
            if (Read32(header[(matrix + 36)..]) != (uint)sample.Width << 16
                || Read32(header[(matrix + 40)..]) != (uint)sample.Height << 16) return false;

            bool sawAspect = false;
            var fields = avc[78..];
            while (!fields.IsEmpty)
            {
                var field = ReadBox(fields, ref budget, ct);
                if (field.Type == 0x636c6170 /* clap */) return false;
                if (field.Type == 0x70617370 /* pasp */)
                {
                    ReadOnlySpan<byte> ratio = fields[field.Header..field.Size];
                    if (sawAspect || ratio.Length != 8 || Read32(ratio) == 0 || Read32(ratio) != Read32(ratio[4..]))
                        return false;
                    sawAspect = true;
                }
                fields = fields[field.Size..];
            }
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    private static long RequireSimplePresentationClock(ReadOnlySpan<byte> offsets, int frames, uint step, CancellationToken ct)
    {
        if (offsets.Length < 8 || offsets[0] > 1 || (Read32(offsets) & 0x00ffffff) != 0) throw InvalidOutput();
        uint rows = Read32(offsets[4..]);
        if (rows is 0 || rows > (uint)frames || offsets.Length != 8 + 8 * (int)rows) throw InvalidOutput();
        Span<long> times = stackalloc long[ShortSilentClock.MaximumFrames];
        int sample = 0;
        for (int i = 8; i < offsets.Length; i += 8)
        {
            ct.ThrowIfCancellationRequested();
            uint countHere = Read32(offsets[i..]), raw = Read32(offsets[(i + 4)..]);
            long offset = offsets[0] == 0 ? raw : (int)raw;
            if (countHere is 0 || countHere > (uint)(frames - sample) || offset % step != 0) throw InvalidOutput();
            for (int j = 0; j < (int)countHere; j++, sample++) times[sample] = (long)sample * step + offset;
        }
        if (sample != frames) throw InvalidOutput();
        times = times[..frames];
        times.Sort();
        for (int i = 1; i < times.Length; i++)
            if (times[i] - times[i - 1] != step) throw InvalidOutput();
        return times[0];
    }

    private static void RequireSimpleEditTimeline(ReadOnlySpan<byte> movie, ReadOnlySpan<byte> track, long firstPresentation,
        int frames, ref int budget, CancellationToken ct)
    {
        const uint mvhd = 0x6d766864, tkhd = 0x746b6864, edts = 0x65647473, elst = 0x656c7374;
        var movieClock = RequireOnly(movie, mvhd, 0, ref budget, ct);
        var trackHeader = RequireOnly(track, tkhd, 0, ref budget, ct);
        if (movieClock.Length < 20 || trackHeader.Length < 76 || movieClock[0] > 1 || trackHeader[0] > 1)
            throw InvalidOutput();
        int scaleAt = movieClock[0] == 0 ? 12 : 20;
        int matrixAt = trackHeader[0] == 0 ? 40 : 52;
        if (movieClock.Length < scaleAt + 4 || trackHeader.Length < matrixAt + 36) throw InvalidOutput();
        uint scale = Read32(movieClock[scaleAt..]);
        if (scale == 0) throw InvalidOutput();
        // For this narrow operation exclude any display rotation/mirroring
        // or perspective transforms that could be interpreted differently.
        for (int i = 0; i < 9; i++)
            if (Read32(trackHeader[(matrixAt + 4 * i)..]) != (i == 8 ? 0x40000000u : i is 0 or 4 ? 0x00010000u : 0))
                throw InvalidOutput();

        ReadOnlySpan<byte> edits = default;
        while (!track.IsEmpty)
        {
            var box = ReadBox(track, ref budget, ct);
            if (box.Type == edts) edits = OnlyValue(edits, track[box.Header..box.Size]);
            track = track[box.Size..];
        }
        if (edits.IsEmpty)
        {
            if (firstPresentation != 0) throw InvalidOutput();
            return;
        }
        var edit = RequireOnly(edits, elst, 0, ref budget, ct);
        if (edit.Length is not (20 or 28) || (Read32(edit) & 0x00ffffff) != 0
            || (edit.Length == 20 ? edit[0] != 0 : edit[0] != 1) || Read32(edit[4..]) != 1
            || Read32(edit[^4..]) != 0x00010000u) throw InvalidOutput();
        ulong duration = edit[0] == 0 ? Read32(edit[8..]) : BinaryPrimitives.ReadUInt64BigEndian(edit[8..]);
        long mediaStart = edit[0] == 0 ? BinaryPrimitives.ReadInt32BigEndian(edit[12..])
            : BinaryPrimitives.ReadInt64BigEndian(edit[16..]);
        // ISO-BMFF's movie clock may quantize the total (usually milliseconds).
        // One movie tick is tolerated; no empty, repeated or speed-adjusted edits.
        if (mediaStart < 0 || mediaStart != firstPresentation || duration == 0 || duration > (ulong)scale * 3
            || Math.Abs((long)duration * ShortSilentClock.Fps - (long)frames * scale) > ShortSilentClock.Fps)
            throw InvalidOutput();
    }

    // Exact shape for the dedicated silent owned AVC portrait export only.
    // Read the visual sample description; a track header or HTTP label is not sufficient.
    internal static void RequirePortraitCanvas(ReadOnlySpan<byte> movie, CancellationToken ct, bool narrated = false)
    {
        int budget = 4096;
        if (!narrated)
        {
            var track = RequireOnly(movie, Trak, 0x6d766578 /* mvex */, ref budget, ct);
            if (ReadStoryHandler(track, ref budget, ct, out var media) != 0x76696465 /* vide */) throw InvalidOutput();
            RequirePortraitVisual(media, ref budget, ct);
            return;
        }

        bool video = false, audio = false;
        while (!movie.IsEmpty)
        {
            var box = ReadBox(movie, ref budget, ct);
            var track = movie[box.Header..box.Size];
            movie = movie[box.Size..];
            if (box.Type == 0x6d766578 /* mvex */) throw InvalidOutput();
            if (box.Type != Trak) continue;
            uint kind = ReadStoryHandler(track, ref budget, ct, out var media);
            if (kind == 0x76696465 && !video)
            {
                RequirePortraitVisual(media, ref budget, ct);
                video = true;
            }
            else if (kind == 0x736f756e && !audio)
            {
                RequireOwnedAacNarration(media, ref budget, ct);
                audio = true;
            }
            else throw InvalidOutput();
        }
        if (!video || !audio) throw InvalidOutput();
    }

    private static uint ReadStoryHandler(ReadOnlySpan<byte> track, ref int budget, CancellationToken ct,
        out ReadOnlySpan<byte> media)
    {
        media = RequireOnly(track, Mdia, 0, ref budget, ct);
        var handler = RequireOnly(media, Hdlr, 0, ref budget, ct);
        if (handler.Length < 24 || Read32(handler) != 0 || Read32(handler[4..]) != 0) throw InvalidOutput();
        return Read32(handler[8..]);
    }

    private static void RequirePortraitVisual(ReadOnlySpan<byte> media, ref int budget, CancellationToken ct)
    {
        var table = RequireOnly(RequireOnly(media, Minf, 0, ref budget, ct), Stbl, 0, ref budget, ct);
        var description = RequireOnly(table, Stsd, 0, ref budget, ct);
        if (description.Length < 8 || Read32(description) != 0 || Read32(description[4..]) != 1)
            throw InvalidOutput();
        description = description[8..];
        var entry = ReadBox(description, ref budget, ct);
        var visual = description[entry.Header..entry.Size];
        if (description.Length != entry.Size || entry.Type != 0x61766331 /* avc1 */ || visual.Length < 78
            || BinaryPrimitives.ReadUInt16BigEndian(visual[6..]) != 1
            || BinaryPrimitives.ReadUInt16BigEndian(visual[24..]) != 720
            || BinaryPrimitives.ReadUInt16BigEndian(visual[26..]) != 1280) throw InvalidOutput();
        _ = RequireOnly(visual[78..], 0x61766343 /* avcC */, 0x73696e66 /* sinf */, ref budget, ct);
    }

    // The pinned producer encodes one AAC-LC track. A generic mp4a label is
    // insufficient: MPEG audio can also use that sample-entry FourCC.
    private static void RequireOwnedAacNarration(ReadOnlySpan<byte> media, ref int budget, CancellationToken ct)
    {
        var table = RequireOnly(RequireOnly(media, Minf, 0, ref budget, ct), Stbl, 0, ref budget, ct);
        var description = RequireOnly(table, Stsd, 0, ref budget, ct);
        if (description.Length < 8 || Read32(description) != 0 || Read32(description[4..]) != 1) throw InvalidOutput();
        description = description[8..];
        var entry = ReadBox(description, ref budget, ct);
        var audio = description[entry.Header..entry.Size];
        if (description.Length != entry.Size || entry.Type != 0x6d703461 /* mp4a */ || audio.Length < 28
            || BinaryPrimitives.ReadUInt16BigEndian(audio[6..]) != 1
            || BinaryPrimitives.ReadUInt16BigEndian(audio[8..]) != 0) throw InvalidOutput();
        var esds = RequireOnly(audio[28..], 0x65736473 /* esds */, 0x73696e66 /* sinf */, ref budget, ct);
        if (esds.Length < 4 || esds.Length > 256 || Read32(esds) != 0) throw InvalidOutput();
        var stream = ReadExpectedDescriptor(esds[4..], 3, out int streamSize);
        if (streamSize != esds.Length - 4 || stream.Length < 3 || stream[2] != 0) throw InvalidOutput();
        var decoder = ReadExpectedDescriptor(stream[3..], 4, out int decoderSize);
        if (decoder.Length < 13 || decoder[0] != 0x40 || decoder[1] != 0x15) throw InvalidOutput();
        var specific = ReadExpectedDescriptor(decoder[13..], 5, out int configSize);
        if (configSize != decoder.Length - 13 || specific.Length is < 2 or > 16 || (specific[0] >> 3) != 2)
            throw InvalidOutput();
        var sl = ReadExpectedDescriptor(stream[(3 + decoderSize)..], 6, out int slSize);
        if (slSize != stream.Length - 3 - decoderSize || sl.Length != 1 || sl[0] != 2) throw InvalidOutput();
    }

    private static ReadOnlySpan<byte> ReadExpectedDescriptor(ReadOnlySpan<byte> bytes, byte tag, out int used)
    {
        if (bytes.Length < 2 || bytes[0] != tag) throw InvalidOutput();
        int length = 0;
        for (int i = 1; i < bytes.Length && i <= 4; i++)
        {
            length = (length << 7) | (bytes[i] & 127);
            if ((bytes[i] & 128) != 0) continue;
            if (length > bytes.Length - i - 1) throw InvalidOutput();
            used = i + 1 + length;
            return bytes[(i + 1)..used];
        }
        throw InvalidOutput();
    }

    private static void RequireChunkExtents(ReadOnlySpan<byte> map, ReadOnlySpan<byte> offsets, int offsetWidth,
        ReadOnlySpan<byte> sizes, uint uniform, IReadOnlyList<MediaExtent> media, int expected, CancellationToken ct)
    {
        if (map.Length < 8 || offsets.Length < 8 || Read32(map) != 0 || Read32(offsets) != 0)
            throw InvalidOutput();
        uint chunks = Read32(offsets[4..]), rows = Read32(map[4..]);
        if (chunks is 0 || chunks > (uint)expected || rows is 0 || rows > chunks
            || map.Length != 8 + 12 * (int)rows || offsets.Length != 8 + offsetWidth * (int)chunks)
            throw InvalidOutput();

        // stsc selects one positive samples-per-chunk run until the next first_chunk.
        // Validate the entire mapping before using it, including runs beyond the first.
        uint previous = 0;
        for (int row = 8; row < map.Length; row += 12)
        {
            ct.ThrowIfCancellationRequested();
            uint first = Read32(map[row..]), samples = Read32(map[(row + 4)..]);
            if (first <= previous || first > chunks || previous == 0 && first != 1
                || samples is 0 || samples > (uint)expected || Read32(map[(row + 8)..]) != 1)
                throw InvalidOutput();
            previous = first;
        }

        int run = 8, sample = 0, mediaIndex = 0;
        long lastEnd = 0;
        for (int chunk = 1; chunk <= chunks; chunk++)
        {
            ct.ThrowIfCancellationRequested();
            if (run + 12 < map.Length && Read32(map[(run + 12)..]) == (uint)chunk) run += 12;
            int samplesHere = (int)Read32(map[(run + 4)..]);
            if (samplesHere > expected - sample) throw InvalidOutput();
            long bytes = (long)uniform * samplesHere;
            if (uniform == 0)
                for (int index = 0; index < samplesHere; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    uint size = Read32(sizes[(12 + 4 * (sample + index))..]);
                    if (size == 0) throw InvalidOutput();
                    bytes += size;
                }
            sample += samplesHere;

            var encodedOffset = offsets[(8 + offsetWidth * (chunk - 1))..];
            ulong chunkOffset = offsetWidth == 4 ? Read32(encodedOffset) : BinaryPrimitives.ReadUInt64BigEndian(encodedOffset);
            if (chunkOffset > long.MaxValue) throw InvalidOutput();
            long start = (long)chunkOffset;
            // Each chunk is contiguous in one actual top-level mdat payload. The
            // owned one-track muxer writes chunks in increasing, non-overlapping order.
            while (mediaIndex < media.Count && start >= media[mediaIndex].End) mediaIndex++;
            if (start < lastEnd || mediaIndex == media.Count || start < media[mediaIndex].Start
                || bytes > media[mediaIndex].End - start) throw InvalidOutput();
            lastEnd = start + bytes;
        }
        if (sample != expected) throw InvalidOutput();
    }

    private static ReadOnlySpan<byte> RequireOnly(ReadOnlySpan<byte> children, uint required, uint rejected,
        scoped ref int remainingBoxes, CancellationToken ct)
    {
        ReadOnlySpan<byte> found = default;
        while (!children.IsEmpty)
        {
            var atom = ReadBox(children, ref remainingBoxes, ct);
            var child = children[atom.Header..atom.Size];
            children = children[atom.Size..];
            if (atom.Type == rejected) throw InvalidOutput();
            if (atom.Type == required) found = OnlyValue(found, child);
        }
        if (found.IsEmpty) throw InvalidOutput();
        return found;
    }

    private static ReadOnlySpan<byte> OnlyValue(ReadOnlySpan<byte> found, ReadOnlySpan<byte> value) =>
        !found.IsEmpty || value.IsEmpty ? throw InvalidOutput() : value;

    private readonly record struct Atom(int Header, int Size, uint Type);

    private static Atom ReadBox(ReadOnlySpan<byte> parent, ref int remainingBoxes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (--remainingBoxes < 0 || parent.Length < 8) throw InvalidOutput();
        ulong size = Read32(parent);
        uint type = Read32(parent[4..]);
        int header = size == 1 ? 16 : 8;
        if (parent.Length < header) throw InvalidOutput();
        if (header == 16) size = BinaryPrimitives.ReadUInt64BigEndian(parent[8..]);
        if (size < (ulong)header || size > (ulong)parent.Length) throw InvalidOutput();
        return new(header, (int)size, type);
    }

    private static uint Read32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);

    internal static InvalidDataException InvalidOutput() =>
        new("The assembled video does not contain the exact planned video sample count in a supported MP4. No final video was published.");
}
