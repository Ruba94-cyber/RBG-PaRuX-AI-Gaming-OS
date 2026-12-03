namespace PaRuX.Server.Knowledge;

/// <summary>Ownership of one bounded textbox record, not permission to inspect its payload.</summary>
internal readonly record struct LegacyPptDirectTextboxEvidence(uint SlideId, uint ShapeId, int ShapeOffset,
    int TextboxRecordOffset, int TextboxRecordLength);

internal static partial class LegacyPptCurrentRevisionProof
{
    private const ushort DrawingGroup = 0x040B, Drawing = 0x040C, ArtDrawingGroup = 0xF000,
        ArtDrawing = 0xF002, ArtGroup = 0xF003, ArtShape = 0xF004, ArtDrawingGroupData = 0xF006,
        ArtDrawingData = 0xF008, ArtGroupCoordinates = 0xF009, ArtShapeProperties = 0xF00A,
        ArtPrimaryOptions = 0xF00B, ArtClientTextbox = 0xF00D, ArtClientAnchor = 0xF010;
    private const ushort TextboxShape = 0x0CA2; // MSOSPT 0xCA, OfficeArtFSP recVer 2.
    private const uint GroupPatriarch = (1U << 0) | (1U << 2);
    private const uint AnchoredTypedShape = (1U << 9) | (1U << 11);
    private const ushort GroupShapeBooleans = 0x03BF;
    private const uint ExplicitShowing = (1U << 17) | (1U << 24) | (1U << 23) | (1U << 21);
    private const int MaxTextboxRecordBytes = 64 * 1024;

    // MS-ODRAW 2.2.12–2.2.17, 2.2.40, 2.3.4.44 and MS-PPT 2.5.13, 2.7.1, 2.9.76.
    // The supported drawing has an empty patriarch group and one direct (ungrouped) textbox shape.
    // No document default property tables or unknown/group/deleted/master/alternate shapes are admitted.
    internal static LegacyPptRevisionStatus ReadDirectTextbox(ReadOnlySpan<byte> currentUser,
        ReadOnlySpan<byte> document, uint slideId, out LegacyPptDirectTextboxEvidence proof, CancellationToken ct = default)
    {
        proof = default;
        var status = ReadCurrentSlidesCore(currentUser, document, out var slides, out var revision, ct);
        if (status != LegacyPptRevisionStatus.Proven) return status;
        var slide = slides.FirstOrDefault(entry => entry.SlideId == slideId);
        if (slide.SlideId == 0 || slide.Visibility != LegacyPptSlideVisibility.ExplicitlyVisible)
            return LegacyPptRevisionStatus.Unsupported;

        if (!TryFindDirectRecord(document, revision.DocumentOffset + 8,
                revision.DocumentOffset + revision.DocumentLength, DrawingGroup, out int global, out var globalRecord, ct) ||
            !TryChild(document, global + 8, globalRecord.End, out var dgg) ||
            !IsRecord(dgg, ArtDrawingGroup, 0x000F) || dgg.End != globalRecord.End ||
            !TryChild(document, global + 16, dgg.End, out var defaults) ||
            !IsRecord(defaults, ArtDrawingGroupData, 0) || defaults.End != dgg.End ||
            defaults.BodyLength < 16 || (defaults.BodyLength - 16) % 8 != 0)
            return LegacyPptRevisionStatus.Unsupported;

        if (!TryFindDirectRecord(document, slide.Offset + 8, slide.Offset + slide.Length,
                Drawing, out int wrapper, out var drawing, ct) ||
            !TryChild(document, wrapper + 8, drawing.End, out var dg) ||
            !IsRecord(dg, ArtDrawing, 0x000F) || dg.End != drawing.End)
            return LegacyPptRevisionStatus.Invalid;

        int dataOffset = wrapper + 16;
        if (!TryChild(document, dataOffset, dg.End, out var data) || data.Type != ArtDrawingData ||
            (data.VersionAndInstance & 15) != 0 || (data.VersionAndInstance >> 4) == 0 ||
            data.BodyLength != 8 || U32(document, dataOffset + 8) != 2)
            return LegacyPptRevisionStatus.Unsupported;
        uint finalShapeId = U32(document, dataOffset + 12);
        ct.ThrowIfCancellationRequested();

        int groupOffset = data.End;
        if (!TryChild(document, groupOffset, dg.End, out var group) || !IsRecord(group, ArtGroup, 0x000F)
            || !TryChild(document, groupOffset + 8, group.End, out var patriarch) || !IsRecord(patriarch, ArtShape, 0x000F)
            || patriarch.End != group.End || !TryChild(document, groupOffset + 16, patriarch.End, out var coordinates)
            || !IsRecord(coordinates, ArtGroupCoordinates, 1) || coordinates.BodyLength != 16
            || !TryChild(document, coordinates.End, patriarch.End, out var rootShape) ||
            !IsRecord(rootShape, ArtShapeProperties, 2) || rootShape.BodyLength != 8 || rootShape.End != patriarch.End
            || U32(document, coordinates.End + 12) != GroupPatriarch)
            return LegacyPptRevisionStatus.Unsupported;
        uint patriarchId = U32(document, coordinates.End + 8);

        int shapeOffset = group.End;
        if (!TryChild(document, shapeOffset, dg.End, out var shape) || !IsRecord(shape, ArtShape, 0x000F)
            || shape.End != dg.End)
            return LegacyPptRevisionStatus.Unsupported;
        if (!TryChild(document, shapeOffset + 8, shape.End, out var properties)
            || !IsRecord(properties, ArtShapeProperties, TextboxShape) || properties.BodyLength != 8
            || U32(document, shapeOffset + 20) != AnchoredTypedShape)
            return LegacyPptRevisionStatus.Unsupported;
        uint shapeId = U32(document, shapeOffset + 16);
        if (patriarchId < 1024 || shapeId <= patriarchId || shapeId != finalShapeId)
            return LegacyPptRevisionStatus.Invalid;

        int optionsOffset = properties.End;
        if (!TryChild(document, optionsOffset, shape.End, out var options)
            || !IsRecord(options, ArtPrimaryOptions, 0x0013) || options.BodyLength != 6
            || U16(document, optionsOffset + 8) != GroupShapeBooleans
            || U32(document, optionsOffset + 10) != ExplicitShowing)
            return LegacyPptRevisionStatus.Unsupported;

        if (!TryChild(document, options.End, shape.End, out var anchor)
            || !IsRecord(anchor, ArtClientAnchor, 0) || anchor.BodyLength is not (8 or 16)
            || !TryChild(document, anchor.End, shape.End, out var textbox)
            || !IsRecord(textbox, ArtClientTextbox, 0x000F) || textbox.BodyLength == 0 || textbox.End != shape.End)
            return LegacyPptRevisionStatus.Invalid;
        if (textbox.BodyLength > MaxTextboxRecordBytes) return LegacyPptRevisionStatus.LimitReached;

        // The entire payload is opaque (including any outline reference, format, or text).
        ct.ThrowIfCancellationRequested();
        proof = new(slide.SlideId, shapeId, shapeOffset, anchor.End, textbox.End - anchor.End);
        return LegacyPptRevisionStatus.Proven;
    }

    private static bool IsRecord(Header record, ushort type, ushort versionAndInstance) =>
        record.Type == type && record.VersionAndInstance == versionAndInstance;

    private static bool TryFindDirectRecord(ReadOnlySpan<byte> document, int offset, int end, ushort type,
        out int match, out Header result, CancellationToken ct)
    {
        match = -1;
        result = default;
        int scanned = 0;
        while (offset < end)
        {
            ct.ThrowIfCancellationRequested();
            if (++scanned > MaxRecords || !TryChild(document, offset, end, out var child)) return false;
            if (child.Type == type)
            {
                if (match >= 0) return false;
                match = offset;
                result = child;
            }
            offset = child.End;
        }
        return match >= 0;
    }
}
