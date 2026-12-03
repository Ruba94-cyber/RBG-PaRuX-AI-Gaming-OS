using System.Text;

namespace PaRuX.Server.Knowledge;

internal static partial class LegacyPptCurrentRevisionProof
{
    internal const int MaximumAuthoredTextboxCharacters = 4096;
    private const ushort TextHeaderAtom = 0x0F9F, TextCharsAtom = 0x0FA0;
    private const uint OtherText = 4;
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false,
        throwOnInvalidBytes: true);

    // MS-PPT 2.9.41, 2.9.42 and 2.9.76. Only the exact directly authored Unicode
    // body is supported; outline references, styling and other atoms are not admitted.
    // These are already isolated caller-owned streams, never a file/CFB/archive loader.
    internal static LegacyPptRevisionStatus ReadAuthoredTextboxText(ReadOnlySpan<byte> currentUser,
        ReadOnlySpan<byte> document, uint slideId, int characterLimit, out string? text, CancellationToken ct = default)
    {
        text = null;
        ct.ThrowIfCancellationRequested();
        int cap = Math.Min(characterLimit, MaximumAuthoredTextboxCharacters);
        if (cap <= 0) return LegacyPptRevisionStatus.LimitReached;
        var ownershipStatus = ReadDirectTextbox(currentUser, document, slideId, out var owner, ct);
        if (ownershipStatus != LegacyPptRevisionStatus.Proven) return ownershipStatus;

        // Obtain the slice only from a new proof over these same immutable-for-the-call bytes;
        // never read a caller-supplied offset, a slide-list outline, or another shape.
        int offset = owner.TextboxRecordOffset + 8;
        int end = owner.TextboxRecordOffset + owner.TextboxRecordLength;
        if (!TryChild(document, offset, end, out var header)) return LegacyPptRevisionStatus.Invalid;
        if (!IsRecord(header, TextHeaderAtom, 0)) return LegacyPptRevisionStatus.Unsupported;
        if (header.BodyLength != 4) return LegacyPptRevisionStatus.Invalid;
        if (U32(document, offset + 8) != OtherText) return LegacyPptRevisionStatus.Unsupported;
        if (header.End == end) return LegacyPptRevisionStatus.Unsupported;
        if (!TryChild(document, header.End, end, out var chars)) return LegacyPptRevisionStatus.Invalid;
        if (!IsRecord(chars, TextCharsAtom, 0) || chars.End != end) return LegacyPptRevisionStatus.Unsupported;
        if (chars.BodyLength == 0) return LegacyPptRevisionStatus.Unsupported;
        if (chars.BodyLength % 2 != 0) return LegacyPptRevisionStatus.Invalid;
        if (chars.BodyLength / 2 > cap) return LegacyPptRevisionStatus.LimitReached;

        ct.ThrowIfCancellationRequested();
        string candidate;
        try { candidate = StrictUtf16Le.GetString(document.Slice(header.End + 8, chars.BodyLength)); }
        catch (DecoderFallbackException) { return LegacyPptRevisionStatus.Invalid; }

        foreach (char character in candidate)
        {
            ct.ThrowIfCancellationRequested();
            // The specification prohibits NUL. The other control encodings and BOM
            // are outside this subset; embedded authored paragraph boundaries and tabs remain exact.
            if (character == '\0') return LegacyPptRevisionStatus.Invalid;
            if (character == '\uFEFF' || (char.IsControl(character) && character is not ('\r' or '\t')))
                return LegacyPptRevisionStatus.Unsupported;
        }

        ct.ThrowIfCancellationRequested();
        text = candidate; // No normalization, trimming, appended line break or partial result.
        return LegacyPptRevisionStatus.Proven;
    }
}
