using System.Buffers;
using System.Globalization;
using System.Text;

namespace PaRuX.Server.Knowledge;

internal static class DocumentExactEvidence
{
    internal static bool ContainsWholeTerm(string text, string term) =>
        FindWholeTerm(text, term, 0, text.Length) >= 0;

    internal static int FindWholeTerm(string text, string term, int start, int endExclusive)
    {
        if (string.IsNullOrEmpty(term)) return -1;
        int index = start;
        while (index <= endExclusive - term.Length
            && (index = text.IndexOf(term, index, endExclusive - index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = index + term.Length;
            // Do not mistake clipping an identifier prefix/suffix for a source boundary.
            bool leftBoundary = index == 0 || !IsIdentifierBefore(text, index);
            bool rightBoundary = end == text.Length || !IsIdentifierAt(text, end)
                || (text[end] == '.' && (end + 1 == text.Length || !IsIdentifierAt(text, end + 1)));
            if (leftBoundary && rightBoundary) return index;
            index++;
        }
        return -1;
    }

    private static bool IsIdentifierBefore(string text, int boundary) =>
        Rune.DecodeLastFromUtf16(text.AsSpan(0, boundary), out Rune rune, out _) != OperationStatus.Done
        || IsIdentifierRune(rune);

    private static bool IsIdentifierAt(string text, int boundary) =>
        Rune.DecodeFromUtf16(text.AsSpan(boundary), out Rune rune, out _) != OperationStatus.Done
        || IsIdentifierRune(rune);

    // An undecodable neighbor cannot prove a separator. Unicode letters,
    // decimal digits, marks and join controls may extend an identifier
    // without looking like a separate visible character in the excerpt.
    private static bool IsIdentifierRune(Rune rune) => Rune.IsLetterOrDigit(rune)
        || (rune.Value is '.' or '-' or 0x2010 or 0x2011 or 0xFF0D or 0x200C or 0x200D)
        || (Rune.GetUnicodeCategory(rune) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);

    internal static bool IsPassage(KnowledgeHit hit)
    {
        // In the actual index, ordinal zero is the synthetic filename row.
        // A body row from a text-bearing extractor is not metadata merely
        // because the source uses the literal File/Type/Size labels.
        if (hit.IndexedChunkOrdinal == 0) return false;
        if (hit.IndexedChunkOrdinal > 0 && hit.IndexedDocumentTier is
            (nameof(DocumentTier.Text) or nameof(DocumentTier.Structured))) return true;

        // Metadata-only extraction, legacy tier labels and manually supplied
        // hits have no positive text provenance. Preserve the conservative
        // shape check without discarding unrelated positioned metadata.
        if (!hit.Text.StartsWith("File: ", StringComparison.OrdinalIgnoreCase)) return true;
        return !string.Equals(hit.Position.Heading, "file name", StringComparison.OrdinalIgnoreCase)
            && !(hit.Text.Contains("\nType: ", StringComparison.OrdinalIgnoreCase)
                && hit.Text.Contains("\nSize: ", StringComparison.OrdinalIgnoreCase));
    }
}
