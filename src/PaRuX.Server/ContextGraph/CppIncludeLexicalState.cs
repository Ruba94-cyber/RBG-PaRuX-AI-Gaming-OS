namespace PaRuX.Server.ContextGraph;

/// <summary>Admits a physical include line only at a C/C++ directive boundary.
/// This does not evaluate conditional compilation, macros or include paths.</summary>
internal sealed class CppIncludeLexicalState
{
    private bool _blockComment, _lineComment, _continued, _escaped;
    private char _quote, _splitMarker;
    private string? _rawEnd;

    internal bool Observe(string line, CancellationToken ct) => Observe(line, ct, out _);

    internal bool Observe(string line, CancellationToken ct, out bool startsInCode)
    {
        // Some C/C++ toolchains accept horizontal blanks between a physical
        // backslash and newline. Treat this as a conservative continuation;
        // only consume the suffix on a splice, never normalize ordinary text.
        int end = line.Length;
        while (end > 0 && line[end - 1] is ' ' or '\t') end--;
        bool spliced = end > 0 && line[end - 1] == '\\';
        startsInCode = !_continued && !_blockComment && !_lineComment
            && _quote == '\0' && _rawEnd is null;
        bool canReadDirective = startsInCode && !spliced;
        _continued = spliced;
        ReadOnlySpan<char> text = spliced ? line.AsSpan(0, end - 1) : line.AsSpan();

        if (_lineComment)
        {
            _lineComment = spliced;
            return false;
        }
        if (text.Length == 0 && spliced) return false; // No new input after a split marker.

        int start = 0;
        if (text.Length > 0)
        {
            if (_splitMarker == '/' && text[0] == '/') { _lineComment = spliced; _splitMarker = '\0'; return false; }
            if (_splitMarker == '/' && text[0] == '*') { _blockComment = true; start = 1; }
            else if (_splitMarker == '*' && text[0] == '/') { _blockComment = false; start = 1; }
            else if (_splitMarker == 'R' && TryOpenRaw(text, 0, out int opening, out string rawEnd))
            { _rawEnd = rawEnd; start = opening + 1; }
        }
        _splitMarker = '\0';

        for (int i = start; i < text.Length; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            char ch = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (_rawEnd is { } closing)
            {
                int offset = text[i..].IndexOf(closing.AsSpan(), StringComparison.Ordinal);
                if (offset < 0) break;
                i += offset + closing.Length - 1;
                _rawEnd = null;
            }
            else if (_blockComment)
            {
                if (ch == '*' && next == '/') { _blockComment = false; i++; }
                else if (ch == '*' && next == '\0' && spliced) _splitMarker = '*';
            }
            else if (_quote != '\0')
            {
                if (_escaped) _escaped = false;
                else if (ch == '\\') _escaped = true;
                else if (ch == _quote) _quote = '\0';
            }
            else if (ch == '/' && next == '/') { _lineComment = spliced; break; }
            else if (ch == '/' && next == '*') { _blockComment = true; i++; }
            else if (ch == 'R' && TryOpenRaw(text, i + 1, out int opening, out string rawEnd))
            { _rawEnd = rawEnd; i = opening; }
            else if (ch is '/' or 'R' && next == '\0' && spliced) _splitMarker = ch;
            else if (ch == '"' || (ch == '\'' && !IsDigitSeparator(text, i))) _quote = ch;
        }

        // Ordinary literal continuations require a physical line splice; a
        // malformed unspliced line must not mask otherwise independent input.
        if (!spliced) { _quote = '\0'; _escaped = false; }
        return canReadDirective;
    }

    private static bool TryOpenRaw(ReadOnlySpan<char> text, int quote, out int opening, out string closing)
    {
        opening = -1;
        closing = string.Empty;
        if (quote >= text.Length || text[quote] != '"') return false;
        for (int i = quote + 1; i < text.Length && i - quote <= 17; i++)
        {
            char ch = text[i];
            if (ch == '(')
            {
                opening = i;
                closing = ")" + text[(quote + 1)..i].ToString() + "\"";
                return true;
            }
            if (ch is <= ' ' or > '~' or ')' or '\\') break;
        }
        return false;
    }

    private static bool IsDigitSeparator(ReadOnlySpan<char> text, int apostrophe)
    {
        if (apostrophe == 0 || apostrophe + 1 >= text.Length
            || !char.IsAsciiLetterOrDigit(text[apostrophe + 1])) return false;
        int start = apostrophe;
        while (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
        return start < apostrophe && char.IsAsciiDigit(text[start]);
    }
}
