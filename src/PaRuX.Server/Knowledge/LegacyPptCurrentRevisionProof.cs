using System.Buffers.Binary;

namespace PaRuX.Server.Knowledge;

internal enum LegacyPptRevisionStatus { Proven, Invalid, Unsupported, LimitReached }

/// <summary>Values describing a complete current edit chain, not permission to index any member content.</summary>
internal readonly record struct LegacyPptRevisionEvidence(
    int CurrentEditOffset, int DocumentOffset, int DocumentLength, int RevisionCount, int LivePersistIdCount);

/// <summary>MS-PPT 2.1.2 and 2.3.1–2.3.5: inspect only headers and edit/directory metadata of two
/// already isolated streams. No fallback, text, structure below a persist object, or CFB admission.</summary>
internal static partial class LegacyPptCurrentRevisionProof
{
    internal const int MaxDocumentBytes = 8 * 1024 * 1024;
    private const int MaxCurrentUserBytes = 8 + 20 + 255 + 4 + 2 * 255;
    private const int MaxRecords = 16_384, MaxDirectoryEntries = 16_384, MaxRevisions = 512;
    private const ushort CurrentUserAtom = 0x0FF6, UserEditAtom = 0x0FF5, PersistDirectoryAtom = 0x1772;
    private const ushort DocumentContainer = 0x03E8;
    private const uint UnencryptedToken = 0xE391C05F, CurrentDocumentId = 1, MaxPersistId = 0xFFFFE;

    private readonly record struct Header(ushort VersionAndInstance, ushort Type, int BodyLength, int End);

    internal static LegacyPptRevisionStatus Read(ReadOnlySpan<byte> currentUser, ReadOnlySpan<byte> document,
        out LegacyPptRevisionEvidence proof, CancellationToken ct = default) =>
        ReadCore(currentUser, document, out proof, out _, ct);

    private static LegacyPptRevisionStatus ReadCore(ReadOnlySpan<byte> currentUser, ReadOnlySpan<byte> document,
        out LegacyPptRevisionEvidence proof, out Dictionary<uint, int>? liveObjects, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        proof = default;
        liveObjects = null;
        if (currentUser.Length > MaxCurrentUserBytes || document.Length > MaxDocumentBytes)
            return LegacyPptRevisionStatus.LimitReached;
        if (!TryHeader(currentUser, 0, out var current) || current.End != currentUser.Length ||
            current.Type != CurrentUserAtom || current.VersionAndInstance != 0 || current.BodyLength < 24 ||
            U32(currentUser, 8) != 20)
            return LegacyPptRevisionStatus.Invalid;
        if (U32(currentUser, 12) != UnencryptedToken) return LegacyPptRevisionStatus.Unsupported;
        if (U16(currentUser, 22) != 0x03F4 || currentUser[24] != 3 || currentUser[25] != 0)
            return LegacyPptRevisionStatus.Unsupported;

        // Only account for the unused name fields' lengths, never read their values.
        int nameLength = U16(currentUser, 20);
        int releaseOffset = 28 + nameLength;
        if (nameLength > 255 || (current.End != releaseOffset + 4 && current.End != releaseOffset + 4 + 2 * nameLength))
            return LegacyPptRevisionStatus.Invalid;
        if (U32(currentUser, releaseOffset) is not (8 or 9)) return LegacyPptRevisionStatus.Unsupported;

        uint currentEdit = U32(currentUser, 16);
        if (currentEdit == 0 || currentEdit >= document.Length) return LegacyPptRevisionStatus.Invalid;
        var records = new Dictionary<int, Header>();
        int editHeaders = 0, directoryHeaders = 0;
        for (int offset = 0; offset < document.Length;)
        {
            ct.ThrowIfCancellationRequested();
            if (records.Count == MaxRecords) return LegacyPptRevisionStatus.LimitReached;
            if (!TryHeader(document, offset, out var header)) return LegacyPptRevisionStatus.Invalid;
            records.Add(offset, header);
            if (header.Type == UserEditAtom) editHeaders++;
            if (header.Type == PersistDirectoryAtom) directoryHeaders++;
            offset = header.End;
        }

        // Support only a complete newest edit at the end of the stream, not ambiguous trailing saves.
        if (!records.TryGetValue((int)currentEdit, out var newest) || newest.End != document.Length)
            return LegacyPptRevisionStatus.Invalid;
        var effective = new Dictionary<uint, int>();
        int revisions = 0, entries = 0;
        uint editOffset = currentEdit, currentIdSeed = 0;
        while (editOffset != 0)
        {
            ct.ThrowIfCancellationRequested();
            if (revisions == MaxRevisions) return LegacyPptRevisionStatus.LimitReached;
            if (!records.TryGetValue((int)editOffset, out var edit) || edit.Type != UserEditAtom ||
                edit.VersionAndInstance != 0 || edit.BodyLength is not (28 or 32))
                return LegacyPptRevisionStatus.Invalid;
            int body = (int)editOffset + 8;
            // Deliberately do not handle even an optional encryption-session field.
            if (edit.BodyLength != 28 || document[body + 6] != 0 || document[body + 7] != 3)
                return LegacyPptRevisionStatus.Unsupported;
            uint prior = U32(document, body + 8), directory = U32(document, body + 12);
            uint documentId = U32(document, body + 16), idSeed = U32(document, body + 20);
            if (documentId != CurrentDocumentId || idSeed < CurrentDocumentId ||
                prior >= editOffset || directory <= prior || directory >= editOffset ||
                !records.TryGetValue((int)directory, out var dir) || dir.Type != PersistDirectoryAtom ||
                dir.VersionAndInstance != 0 || dir.End > editOffset || dir.BodyLength % 4 != 0)
                return LegacyPptRevisionStatus.Invalid;

            if (revisions++ == 0) currentIdSeed = idSeed;
            var idsInRevision = new HashSet<uint>();
            for (int pos = (int)directory + 8; pos < dir.End;)
            {
                ct.ThrowIfCancellationRequested();
                uint group = U32(document, pos);
                pos += 4;
                uint firstId = group & 0xFFFFF, count = group >> 20;
                if (firstId == 0 || firstId > MaxPersistId || count == 0 ||
                    count > (dir.End - pos) / 4 || firstId + count - 1 > Math.Min(MaxPersistId, Math.Min(idSeed, currentIdSeed)))
                    return LegacyPptRevisionStatus.Invalid;
                if (count > MaxDirectoryEntries - entries) return LegacyPptRevisionStatus.LimitReached;
                entries += (int)count;
                for (uint index = 0; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    uint id = firstId + index, objectOffset = U32(document, pos);
                    pos += 4;
                    if (!idsInRevision.Add(id) || objectOffset < prior || objectOffset >= directory ||
                        !records.TryGetValue((int)objectOffset, out var target) || target.End > directory ||
                        target.Type is UserEditAtom or PersistDirectoryAtom)
                        return LegacyPptRevisionStatus.Invalid;
                    // Walk from newest to oldest: retain the newest complete mapping.
                    effective.TryAdd(id, (int)objectOffset);
                }
            }

            editOffset = prior;
        }

        if (revisions != editHeaders || revisions != directoryHeaders ||
            !effective.TryGetValue(CurrentDocumentId, out int documentOffset) ||
            !records.TryGetValue(documentOffset, out var liveDocument) ||
            liveDocument.Type != DocumentContainer || liveDocument.VersionAndInstance != 0x000F ||
            liveDocument.BodyLength < 48)
            return LegacyPptRevisionStatus.Invalid;
        ct.ThrowIfCancellationRequested();
        proof = new((int)currentEdit, documentOffset, liveDocument.End - documentOffset, revisions, effective.Count);
        liveObjects = effective;
        return LegacyPptRevisionStatus.Proven;
    }

    private static bool TryHeader(ReadOnlySpan<byte> data, int offset, out Header header)
    {
        header = default;
        if (offset < 0 || data.Length - offset < 8) return false;
        uint length = U32(data, offset + 4);
        if (length > data.Length - offset - 8) return false;
        header = new(U16(data, offset), U16(data, offset + 2), (int)length, offset + 8 + (int)length);
        return true;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
}
