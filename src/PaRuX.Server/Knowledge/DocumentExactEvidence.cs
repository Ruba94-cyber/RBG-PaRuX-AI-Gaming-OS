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
            bool leftBoundary = index == 0 || !IsExactIdentifierChar(text[index - 1]);
            bool rightBoundary = end == text.Length || !IsExactIdentifierChar(text[end])
                || (text[end] == '.' && (end + 1 == text.Length || !IsExactIdentifierChar(text[end + 1])));
            if (leftBoundary && rightBoundary) return index;
            index++;
        }
        return -1;
    }

    private static bool IsExactIdentifierChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.';

    internal static bool IsPassage(KnowledgeHit hit)
    {
        if (!hit.Text.StartsWith("File: ", StringComparison.OrdinalIgnoreCase))
            return true;
        // Both the synthetic searchable file-name chunk and the extractor's
        // metadata-only fallback can contain a seemingly important identifier
        // in a filename. Neither proves the meaning/value of that identifier.
        return !string.Equals(hit.Position.Heading, "file name", StringComparison.OrdinalIgnoreCase)
            && !(hit.Text.Contains("\nType: ", StringComparison.OrdinalIgnoreCase)
                && hit.Text.Contains("\nSize: ", StringComparison.OrdinalIgnoreCase));
    }
}
