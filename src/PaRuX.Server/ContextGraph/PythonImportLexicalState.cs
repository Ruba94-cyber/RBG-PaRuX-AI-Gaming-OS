namespace PaRuX.Server.ContextGraph;

/// <summary>
/// Masks physical lines that begin in a Python string before bounded
/// relative-import or fallback declaration recognition. This is not a parser
/// or an execution path. Incomplete or excessively nested strings cannot
/// establish new records.
/// </summary>
internal sealed class PythonImportLexicalState
{
    private const int MaximumFrames = 32;
    private readonly Stack<Frame> _frames = new();
    private bool _uncertain;

    private sealed class Frame(char quote, bool triple, bool interpolated)
    {
        internal readonly char Quote = quote;
        internal readonly bool Triple = triple;
        internal readonly bool Interpolated = interpolated;
        internal int Braces = 1;
    }

    internal bool StartsInCode => !_uncertain && _frames.Count == 0;

    internal int Observe(ReadOnlySpan<char> line, CancellationToken ct, bool countCodeParentheses = false)
    {
        if (_uncertain) return 0;
        int codeParentheses = 0;
        bool continuation = false;
        int nextCancellationCheck = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (i >= nextCancellationCheck)
            {
                ct.ThrowIfCancellationRequested();
                nextCancellationCheck = i + 1024;
            }

            char ch = line[i];
            char next = i + 1 < line.Length ? line[i + 1] : '\0';
            Frame? top = _frames.Count == 0 ? null : _frames.Peek();
            if (top is { Quote: not '\0' })
            {
                if (ch == '\\')
                {
                    // A slash protects a following quote even in a raw string.
                    // For an f/template literal, it does not protect braces.
                    if (top.Interpolated && next is '{' or '}') continue;
                    continuation = i + 1 == line.Length;
                    i++;
                }
                else if (ch == top.Quote && (!top.Triple || HasTriple(line, i, ch)))
                {
                    _frames.Pop();
                    if (top.Triple) i += 2;
                }
                else if (top.Interpolated && ch is '{' or '}')
                {
                    if (next == ch) i++;
                    else if (ch == '{' && !TryPush(new Frame('\0', false, false))) return 0;
                    else if (ch == '}') { _uncertain = true; return 0; }
                }
                continue;
            }

            if (ch == '#') break;
            if (ch is '\'' or '"')
            {
                bool triple = HasTriple(line, i, ch);
                if (!TryPush(new Frame(ch, triple, HasInterpolationPrefix(line, i)))) return 0;
                if (triple) i += 2;
            }
            else if (top is not null)
            {
                // A quote inside a format expression belongs to that expression,
                // never to its surrounding literal. Malformed braces stay scoped.
                if (ch == '{') top.Braces++;
                else if (ch == '}' && --top.Braces == 0) _frames.Pop();
            }
            else if (countCodeParentheses)
            {
                if (ch == '(') codeParentheses++;
                else if (ch == ')') codeParentheses--;
            }
        }
        if (_frames.Count > 0 && _frames.Peek() is { Quote: not '\0', Triple: false } && !continuation)
            _uncertain = true;
        return _uncertain ? 0 : codeParentheses;
    }

    private bool TryPush(Frame frame)
    {
        if (_frames.Count >= MaximumFrames) { _uncertain = true; return false; }
        _frames.Push(frame);
        return true;
    }

    private static bool HasTriple(ReadOnlySpan<char> line, int i, char quote) =>
        i + 2 < line.Length && line[i + 1] == quote && line[i + 2] == quote;

    private static bool HasInterpolationPrefix(ReadOnlySpan<char> line, int quote)
    {
        if (quote == 0) return false;
        char last = char.ToLowerInvariant(line[quote - 1]);
        char prior = quote >= 2 ? char.ToLowerInvariant(line[quote - 2]) : '\0';
        bool pair = last is 'f' or 't' && prior == 'r' || last == 'r' && prior is 'f' or 't';
        if (!pair && last is not ('f' or 't')) return false;
        int start = quote - (pair ? 2 : 1);
        return start == 0 || (line[start - 1] != '_' && !char.IsLetterOrDigit(line[start - 1]));
    }
}
