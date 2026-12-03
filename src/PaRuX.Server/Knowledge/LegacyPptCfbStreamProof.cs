using System.Buffers.Binary;

namespace PaRuX.Server.Knowledge;

internal readonly record struct LegacyPptCfbStreams(
    ReadOnlyMemory<byte> CurrentUser, ReadOnlyMemory<byte> PowerPointDocument);

/// <summary>
/// A narrow MS-CFB v3 byte-only proof, not a generic compound-file reader or archive admission.
/// Exactly one FAT, directory and MiniFAT sector, two root streams, and a private copy
/// of each selected stream only after independent, disjoint allocation is proved.
/// </summary>
internal static class LegacyPptCfbStreamProof
{
    internal const int MaximumCompoundBytes = 64 * 1024;
    private const int SectorBytes = 512, MiniSectorBytes = 64, MiniCutoff = 4096;
    private const int MaximumCurrentUserBytes = 8 + 20 + 255 + 4 + 2 * 255;
    private const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF, FatSector = 0xFFFFFFFD;
    private static ReadOnlySpan<byte> Signature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    internal static LegacyPptRevisionStatus Read(ReadOnlySpan<byte> cfb, out LegacyPptCfbStreams streams,
        CancellationToken ct = default)
    {
        streams = default;
        ct.ThrowIfCancellationRequested();
        if (cfb.Length > MaximumCompoundBytes) return LegacyPptRevisionStatus.LimitReached;
        if (cfb.Length < 5 * SectorBytes || cfb.Length % SectorBytes != 0 || !cfb[..8].SequenceEqual(Signature))
            return LegacyPptRevisionStatus.Invalid;
        if (U16(cfb, 24) != 0x003E || U16(cfb, 26) != 3 || U16(cfb, 28) != 0xFFFE ||
            U16(cfb, 30) != 9 || U16(cfb, 32) != 6 || U32(cfb, 56) != MiniCutoff ||
            U32(cfb, 40) != 0 || U32(cfb, 44) != 1 || U32(cfb, 64) != 1 ||
            U32(cfb, 68) != End || U32(cfb, 72) != 0)
            return LegacyPptRevisionStatus.Unsupported;
        if (!Zero(cfb.Slice(8, 16)) || !Zero(cfb.Slice(34, 6)) || U32(cfb, 52) != 0)
            return LegacyPptRevisionStatus.Unsupported;
        for (int i = 80; i < SectorBytes; i += 4)
            if (U32(cfb, i) != Free) return LegacyPptRevisionStatus.Unsupported;

        int sectorCount = cfb.Length / SectorBytes - 1;
        uint fatId = U32(cfb, 76), directoryId = U32(cfb, 48), miniFatId = U32(cfb, 60);
        if (fatId >= sectorCount || directoryId >= sectorCount || miniFatId >= sectorCount)
            return LegacyPptRevisionStatus.Invalid;
        var regular = new HashSet<uint> { fatId, directoryId, miniFatId };
        ReadOnlySpan<byte> fat = Sector(cfb, fatId);
        if (regular.Count != 3 || Link(fat, fatId) != FatSector ||
            Link(fat, directoryId) != End || Link(fat, miniFatId) != End)
            return LegacyPptRevisionStatus.Invalid;
        for (int i = sectorCount; i < SectorBytes / sizeof(uint); i++)
            if (Link(fat, (uint)i) != Free) return LegacyPptRevisionStatus.Invalid;
        ct.ThrowIfCancellationRequested();

        ReadOnlySpan<byte> directory = Sector(cfb, directoryId);
        var root = directory[..128];
        if (!DirectoryName(root, "Root Entry", ignoreCase: false) || root[66] != 5 || root[67] != 1 ||
            U32(root, 68) != Free || U32(root, 72) != Free || !Zero(root.Slice(80, 36)) ||
            !IsUnusedDirectoryEntry(directory[384..]))
            return LegacyPptRevisionStatus.Unsupported;

        var first = directory.Slice(128, 128);
        var second = directory.Slice(256, 128);
        bool ordered = DirectoryName(first, "Current User") && DirectoryName(second, "PowerPoint Document");
        bool reversed = DirectoryName(second, "Current User") && DirectoryName(first, "PowerPoint Document");
        if (!ordered && !reversed) return LegacyPptRevisionStatus.Unsupported;
        var current = ordered ? first : second;
        var document = ordered ? second : first;
        uint currentSid = ordered ? 1U : 2U, documentSid = ordered ? 2U : 1U;
        if (!ValidStreamEntry(current) || !ValidStreamEntry(document) ||
            !ValidTwoNodeTree(U32(root, 76), current, document, currentSid, documentSid))
            return LegacyPptRevisionStatus.Invalid;

        ulong currentSize = U64(current, 120), documentSize = U64(document, 120), rootSize = U64(root, 120);
        if (currentSize > MaximumCurrentUserBytes || documentSize > MaximumCompoundBytes)
            return LegacyPptRevisionStatus.LimitReached;
        if (currentSize == 0 || documentSize == 0) return LegacyPptRevisionStatus.Invalid;

        // MS-CFB 2.6.3: the cutoff is inclusive for the regular FAT. Current
        // User is always small; neither regular stream may claim a sector held
        // by the other or by the allocation tables or directory.
        bool documentUsesFat = documentSize >= MiniCutoff;
        int currentCount = Ceiling((int)currentSize, MiniSectorBytes);
        int documentMiniCount = documentUsesFat ? 0 : Ceiling((int)documentSize, MiniSectorBytes);
        int usedMini = currentCount + documentMiniCount;
        if (rootSize != (ulong)usedMini * MiniSectorBytes) return LegacyPptRevisionStatus.Unsupported;
        int rootRegularCount = Ceiling((int)rootSize, SectorBytes);
        if (!TryClaimChain(fat, U32(root, 116), rootRegularCount, sectorCount, regular, ct, out var rootMap))
            return LegacyPptRevisionStatus.Invalid;

        var mini = new HashSet<uint>();
        ReadOnlySpan<byte> miniFat = Sector(cfb, miniFatId);
        if (!TryClaimChain(miniFat, U32(current, 116), currentCount, usedMini, mini, ct, out var currentMap))
            return LegacyPptRevisionStatus.Invalid;

        uint[] documentMap;
        uint documentStart = U32(document, 116);
        bool documentClaimed = documentUsesFat
            ? TryClaimChain(fat, documentStart, Ceiling((int)documentSize, SectorBytes), sectorCount, regular, ct, out documentMap)
            : TryClaimChain(miniFat, documentStart, documentMiniCount, usedMini, mini, ct, out documentMap);
        if (!documentClaimed || regular.Count != sectorCount || mini.Count != usedMini)
            return LegacyPptRevisionStatus.Invalid;
        for (int i = usedMini; i < SectorBytes / sizeof(uint); i++)
            if (Link(miniFat, (uint)i) != Free) return LegacyPptRevisionStatus.Invalid;

        var userBytes = CopyMiniStream(cfb, rootMap, currentMap, (int)currentSize, ct);
        var documentBytes = documentUsesFat
            ? CopyRegularStream(cfb, documentMap, (int)documentSize, ct)
            : CopyMiniStream(cfb, rootMap, documentMap, (int)documentSize, ct);
        ct.ThrowIfCancellationRequested();
        streams = new(userBytes, documentBytes);
        return LegacyPptRevisionStatus.Proven;
    }

    // Keep the previously admitted zero slot and the exact MS-CFB 2.6.3 unused
    // entry, whose three directory links are NOSTREAM and other bytes are zero.
    private static bool IsUnusedDirectoryEntry(ReadOnlySpan<byte> entry) =>
        Zero(entry) || (Zero(entry[..68]) && U32(entry, 68) == Free &&
            U32(entry, 72) == Free && U32(entry, 76) == Free && Zero(entry[80..]));

    private static bool ValidStreamEntry(ReadOnlySpan<byte> entry) =>
        entry[66] == 2 && U32(entry, 76) == Free && Zero(entry.Slice(80, 36));

    // MS-CFB compares names by length first. With two entries the black root
    // of the sibling tree has one red leaf, on its correct ordering side.
    private static bool ValidTwoNodeTree(uint child, ReadOnlySpan<byte> current, ReadOnlySpan<byte> document,
        uint currentSid, uint documentSid) =>
        child == currentSid && current[67] == 1 && document[67] == 0 &&
            U32(current, 68) == Free && U32(current, 72) == documentSid && U32(document, 68) == Free && U32(document, 72) == Free ||
        child == documentSid && document[67] == 1 && current[67] == 0 &&
            U32(document, 68) == currentSid && U32(document, 72) == Free && U32(current, 68) == Free && U32(current, 72) == Free;

    private static bool DirectoryName(ReadOnlySpan<byte> entry, string expected, bool ignoreCase = true)
    {
        int length = (expected.Length + 1) * sizeof(ushort);
        if (U16(entry, 64) != length || !Zero(entry.Slice(length - sizeof(ushort), 64 - length + sizeof(ushort))))
            return false;
        for (int i = 0; i < expected.Length; i++)
        {
            int value = U16(entry, i * sizeof(ushort)), name = expected[i];
            if (ignoreCase)
            {
                if (value is >= 'a' and <= 'z') value -= 'a' - 'A';
                if (name is >= 'a' and <= 'z') name -= 'a' - 'A';
            }
            if (value != name) return false;
        }
        return true;
    }

    private static bool TryClaimChain(ReadOnlySpan<byte> table, uint start, int count, int limit,
        HashSet<uint> allocations, CancellationToken ct, out uint[] map)
    {
        map = new uint[count];
        uint id = start;
        foreach (ref uint slot in map.AsSpan())
        {
            ct.ThrowIfCancellationRequested();
            if (id >= limit || !allocations.Add(id)) return false;
            slot = id;
            id = Link(table, id);
        }
        return id == End;
    }

    private static byte[] CopyMiniStream(ReadOnlySpan<byte> cfb, uint[] root, uint[] chain, int length, CancellationToken ct)
    {
        byte[] result = new byte[length];
        int copied = 0;
        foreach (uint miniId in chain)
        {
            ct.ThrowIfCancellationRequested();
            int offset = (int)miniId * MiniSectorBytes;
            int take = Math.Min(MiniSectorBytes, length - copied);
            Sector(cfb, root[offset / SectorBytes]).Slice(offset % SectorBytes, take).CopyTo(result.AsSpan(copied));
            copied += take;
        }
        return result;
    }

    private static byte[] CopyRegularStream(ReadOnlySpan<byte> cfb, uint[] chain, int length, CancellationToken ct)
    {
        byte[] result = new byte[length];
        int copied = 0;
        foreach (uint sectorId in chain)
        {
            ct.ThrowIfCancellationRequested();
            int take = Math.Min(SectorBytes, length - copied);
            Sector(cfb, sectorId)[..take].CopyTo(result.AsSpan(copied));
            copied += take;
        }
        return result;
    }

    private static int Ceiling(int size, int unit) => (size + unit - 1) / unit;
    private static ReadOnlySpan<byte> Sector(ReadOnlySpan<byte> cfb, uint id) =>
        cfb.Slice(((int)id + 1) * SectorBytes, SectorBytes);
    private static uint Link(ReadOnlySpan<byte> table, uint id) => U32(table, (int)id * sizeof(uint));
    private static bool Zero(ReadOnlySpan<byte> value) => value.IndexOfAnyExcept((byte)0) < 0;
    private static ushort U16(ReadOnlySpan<byte> value, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(value[offset..]);
    private static uint U32(ReadOnlySpan<byte> value, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(value[offset..]);
    private static ulong U64(ReadOnlySpan<byte> value, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(value[offset..]);
}
