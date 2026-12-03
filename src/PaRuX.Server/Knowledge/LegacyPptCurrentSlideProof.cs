namespace PaRuX.Server.Knowledge;

internal enum LegacyPptSlideVisibility { Unknown, ExplicitlyVisible, Hidden }

/// <summary>Structural offsets and IDs, not permission to read drawing data or index text.</summary>
internal readonly record struct LegacyPptCurrentSlide(uint SlideId, uint PersistId, int Offset, int Length,
    LegacyPptSlideVisibility Visibility);

internal static partial class LegacyPptCurrentRevisionProof
{
    private const ushort DocumentAtom = 0x03E9, EndDocumentAtom = 0x03EA, SlideContainer = 0x03EE,
        SlideAtom = 0x03EF, SlidePersistAtom = 0x03F3, SlideShowSlideInfoAtom = 0x03F9, SlideListWithText = 0x0FF0;
    private const int MaxProofSlides = 4096;
    private const ushort HiddenSlide = 0x0004, SupportedTransitionFlags = 0x1555;
    private readonly record struct SlideReference(uint SlideId, uint PersistId);

    // MS-PPT 2.1.2, 2.4.1, 2.4.14.3, 2.4.14.5, 2.5.1 and 2.6.6.
    // Narrow, header-only scope: no CFB opening, drawing traversal, text or fallback.
    internal static LegacyPptRevisionStatus ReadCurrentSlides(ReadOnlySpan<byte> currentUser,
        ReadOnlySpan<byte> document, out IReadOnlyList<LegacyPptCurrentSlide> slides, CancellationToken ct = default) =>
        ReadCurrentSlidesCore(currentUser, document, out slides, out _, ct);

    private static LegacyPptRevisionStatus ReadCurrentSlidesCore(ReadOnlySpan<byte> currentUser,
        ReadOnlySpan<byte> document, out IReadOnlyList<LegacyPptCurrentSlide> slides,
        out LegacyPptRevisionEvidence revision, CancellationToken ct)
    {
        slides = Array.Empty<LegacyPptCurrentSlide>();
        var status = ReadCore(currentUser, document, out revision, out var liveObjects, ct);
        if (status != LegacyPptRevisionStatus.Proven) return status;
        if (liveObjects is null) return LegacyPptRevisionStatus.Invalid;

        int start = revision.DocumentOffset + 8;
        int end = revision.DocumentOffset + revision.DocumentLength;
        if (!TryChild(document, start, end, out var first) ||
            first.Type != DocumentAtom || first.VersionAndInstance != 1 || first.BodyLength != 40)
            return LegacyPptRevisionStatus.Invalid;

        int records = 0;
        var listed = new List<SlideReference>();
        var excluded = new HashSet<uint>();
        var listKinds = new HashSet<int>();
        bool finished = false, environment = false, drawingGroup = false;
        for (int offset = first.End; offset < end;)
        {
            ct.ThrowIfCancellationRequested();
            if (++records > MaxRecords) return LegacyPptRevisionStatus.LimitReached;
            if (!TryChild(document, offset, end, out var child)) return LegacyPptRevisionStatus.Invalid;
            if (child.Type == EndDocumentAtom)
            {
                if (child.VersionAndInstance != 0 || child.BodyLength != 0 || child.End != end)
                    return LegacyPptRevisionStatus.Unsupported;
                finished = true;
            }
            else if (child.Type == SlideListWithText)
            {
                int kind = child.VersionAndInstance >> 4;
                if ((child.VersionAndInstance & 15) != 15 || kind > 2 || !listKinds.Add(kind))
                    return LegacyPptRevisionStatus.Unsupported;
                status = ReadReferenceList(document, offset + 8, child.End, kind, listed, excluded, ref records, ct);
                if (status != LegacyPptRevisionStatus.Proven) return status;
            }
            else if (child.Type == 0x03F2) // opaque default text info
            {
                if (environment || child.VersionAndInstance != 0x000F) return LegacyPptRevisionStatus.Invalid;
                environment = true;
            }
            else if (child.Type == 0x040B) // opaque drawing group
            {
                if (drawingGroup || child.VersionAndInstance != 0x000F) return LegacyPptRevisionStatus.Invalid;
                drawingGroup = true;
            }
            else return LegacyPptRevisionStatus.Unsupported;
            offset = child.End;
        }
        if (!finished || !environment || !drawingGroup || !listKinds.Contains(0) || !listKinds.Contains(1) ||
            listed.Count == 0) return LegacyPptRevisionStatus.Unsupported;

        var offsets = new HashSet<int>();
        var aliasedOffsets = new HashSet<int>();
        foreach (int offset in liveObjects.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (!offsets.Add(offset)) aliasedOffsets.Add(offset);
        }
        var result = new List<LegacyPptCurrentSlide>(listed.Count);
        foreach (var reference in listed)
        {
            ct.ThrowIfCancellationRequested();
            if (excluded.Contains(reference.PersistId) || !liveObjects.TryGetValue(reference.PersistId, out int offset)
                || aliasedOffsets.Contains(offset) || !TryHeader(document, offset, out var slide)
                || slide.Type != SlideContainer || slide.VersionAndInstance != 0x000F)
                return LegacyPptRevisionStatus.Invalid;
            status = ReadSlideVisibility(document, offset + 8, slide.End, out var visibility, ref records, ct);
            if (status != LegacyPptRevisionStatus.Proven) return status;
            result.Add(new(reference.SlideId, reference.PersistId, offset, slide.End - offset, visibility));
        }
        ct.ThrowIfCancellationRequested();
        slides = result.AsReadOnly();
        return LegacyPptRevisionStatus.Proven;
    }

    private static LegacyPptRevisionStatus ReadReferenceList(ReadOnlySpan<byte> document, int offset, int end, int kind,
        List<SlideReference> listed, HashSet<uint> excluded, ref int records, CancellationToken ct)
    {
        var ids = new HashSet<uint>();
        var persists = new HashSet<uint>();
        int outlineRemaining = 0;
        bool inOutline = false;
        bool contentSeen = false;
        while (offset < end)
        {
            ct.ThrowIfCancellationRequested();
            if (++records > MaxRecords) return LegacyPptRevisionStatus.LimitReached;
            if (!TryChild(document, offset, end, out var child)) return LegacyPptRevisionStatus.Invalid;
            int body = offset + 8;
            if (child.Type == SlidePersistAtom)
            {
                if (child.VersionAndInstance != 0 || child.BodyLength != 20 || outlineRemaining != 0)
                    return LegacyPptRevisionStatus.Invalid;
                uint persist = U32(document, body);
                if (persist == 0 || persist > MaxPersistId) return LegacyPptRevisionStatus.Invalid;
                if (kind == 0)
                {
                    uint id = U32(document, body + 12);
                    uint outline = U32(document, body + 8);
                    if (id is < 0x100 or > 0x7FFFFFFF || outline > 8 || !ids.Add(id) || !persists.Add(persist))
                        return LegacyPptRevisionStatus.Invalid;
                    if (listed.Count >= MaxProofSlides) return LegacyPptRevisionStatus.LimitReached;
                    listed.Add(new(id, persist));
                    outlineRemaining = (int)outline;
                    inOutline = false;
                    contentSeen = false;
                }
                else excluded.Add(persist); // Note/master membership is never returned.
            }
            else if (kind == 0 && child.Type == 0x0F9F) // TextHeaderAtom: inspect only its record header.
            {
                if (outlineRemaining <= 0 || child.BodyLength != 4 ||
                    (child.VersionAndInstance & 15) != 0 || (child.VersionAndInstance >> 4) > 5)
                    return LegacyPptRevisionStatus.Invalid;
                outlineRemaining--;
                inOutline = true;
                contentSeen = false;
            }
            else if (kind == 0 && inOutline && child.Type is 0x0FA0 or 0x0FA8)
            {
                if (contentSeen || child.VersionAndInstance != 0 || (child.Type == 0x0FA0 && child.BodyLength % 2 != 0))
                    return LegacyPptRevisionStatus.Invalid;
                contentSeen = true; // Jump over the atom payload without examining or decoding it.
            }
            else return LegacyPptRevisionStatus.Unsupported;
            offset = child.End;
        }
        return outlineRemaining == 0 ? LegacyPptRevisionStatus.Proven : LegacyPptRevisionStatus.Invalid;
    }

    private static LegacyPptRevisionStatus ReadSlideVisibility(ReadOnlySpan<byte> document, int offset, int end,
        out LegacyPptSlideVisibility visibility, ref int records, CancellationToken ct)
    {
        visibility = default;
        if (!TryChild(document, offset, end, out var first) ||
            first.Type != SlideAtom || first.VersionAndInstance != 2 || first.BodyLength != 24)
            return LegacyPptRevisionStatus.Invalid;
        bool known = false, drawing = false, colors = false;
        for (offset = first.End; offset < end;)
        {
            ct.ThrowIfCancellationRequested();
            if (++records > MaxRecords) return LegacyPptRevisionStatus.LimitReached;
            if (!TryChild(document, offset, end, out var child)) return LegacyPptRevisionStatus.Invalid;
            if (child.Type == SlideShowSlideInfoAtom)
            {
                if (known || offset != first.End || child.VersionAndInstance != 0 || child.BodyLength != 16)
                    return LegacyPptRevisionStatus.Invalid;
                ushort flags = U16(document, offset + 8 + 10);
                if ((flags & ~SupportedTransitionFlags) != 0) return LegacyPptRevisionStatus.Unsupported;
                visibility = (flags & HiddenSlide) != 0
                    ? LegacyPptSlideVisibility.Hidden : LegacyPptSlideVisibility.ExplicitlyVisible;
                known = true;
            }
            else if (child.Type == 0x040C) // Verified header only; this does not authorize shape admission.
            {
                if (drawing || colors || child.VersionAndInstance != 0x000F) return LegacyPptRevisionStatus.Invalid;
                drawing = true;
            }
            else if (child.Type == 0x07F0)
            {
                if (!drawing || colors || child.VersionAndInstance != 0x0010 || child.BodyLength != 32)
                    return LegacyPptRevisionStatus.Invalid;
                colors = true;
            }
            else return LegacyPptRevisionStatus.Unsupported;
            offset = child.End;
        }
        return known && drawing && colors ? LegacyPptRevisionStatus.Proven : LegacyPptRevisionStatus.Unsupported;
    }

    private static bool TryChild(ReadOnlySpan<byte> document, int offset, int end, out Header child) =>
        TryHeader(document, offset, out child) && child.End <= end;
}
