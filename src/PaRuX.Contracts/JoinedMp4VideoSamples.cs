using System.Buffers.Binary;

namespace PaRuX.Contracts;

/// <summary>Reads only the sample counts of an owned, silent libx264/MP4 concat result, not decoded frames.</summary>
internal static class JoinedMp4VideoSamples
{
    // Bounded above the largest supported saved clip count/size (128 * 97).
    internal const int MaximumSamples = 16384;
    internal const int MaximumMovieBytes = 1024 * 1024;

    private const uint Trak = 0x7472616b, Mdia = 0x6d646961, Hdlr = 0x68646c72, Minf = 0x6d696e66, Stbl = 0x7374626c;
    private const uint Stsd = 0x73747364, Stsz = 0x7374737a, Stts = 0x73747473;

    internal static void RequireExact(ReadOnlySpan<byte> movie, long mediaBytes, int expected, CancellationToken ct)
    {
        if (expected is < 1 or > MaximumSamples || movie.Length > MaximumMovieBytes || mediaBytes <= 0)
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

        ReadOnlySpan<byte> description = default, sizes = default, timing = default;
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
        if (description.Length != entry.Size || entry.Type != 0x61766331 /* avc1 */ || avc.Length < 78)
            throw InvalidOutput();
        _ = RequireOnly(avc[78..], 0x61766343 /* avcC */, 0x73696e66 /* sinf */, ref remainingBoxes, ct);

        // stsz either declares one constant positive size or exactly one entry per sample.
        if (sizes.Length < 12 || Read32(sizes) != 0 || Read32(sizes[8..]) != (uint)expected)
            throw InvalidOutput();
        uint uniform = Read32(sizes[4..]);
        if (sizes.Length != 12 + (uniform == 0 ? 4 * expected : 0)) throw InvalidOutput();
        long bytes = (long)uniform * expected;
        if (uniform == 0)
            for (int i = 12; i < sizes.Length; i += 4)
            {
                ct.ThrowIfCancellationRequested();
                uint bytesHere = Read32(sizes[i..]);
                if (bytesHere == 0) throw InvalidOutput();
                bytes += bytesHere;
            }
        if (bytes > mediaBytes) throw InvalidOutput();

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
            if (countHere is 0 || countHere > (uint)expected - samples || Read32(timing[(i + 4)..]) is 0)
                throw InvalidOutput();
            samples += countHere;
        }
        if (samples != (uint)expected) throw InvalidOutput();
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
