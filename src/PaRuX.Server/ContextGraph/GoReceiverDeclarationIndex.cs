using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>Bounded syntax-only exact Go receiver method locations, not type resolution.</summary>
internal static class GoReceiverDeclarationIndex
{
    private const int MaxCharacters = 256 * 1024;
    private const int MaxTokens = 24 * 1024;
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "break", "default", "func", "interface", "select", "case", "defer", "go", "map", "struct", "chan",
        "else", "goto", "package", "switch", "const", "fallthrough", "if", "range", "type", "continue",
        "for", "import", "return", "var"
    };
    private sealed record Token(string Text, int Line, bool Identifier);

    internal static IReadOnlyList<(string Name, string Signature, int LineNumber)> Read(string[] lines, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long characters = lines.Length;
        foreach (string line in lines)
        {
            ct.ThrowIfCancellationRequested();
            characters += line.Length;
            if (characters > MaxCharacters) return [];
        }
        var tokens = Lex(string.Join('\n', lines), ct);
        if (tokens == null) return [];

        var rows = new List<(string Name, string Signature, int LineNumber)>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var brackets = new Stack<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Token current = tokens[i];
            if (brackets.Count == 0 && current.Text == "func"
                && (i == 0 || tokens[i - 1].Line < current.Line || tokens[i - 1].Text == ";")
                && ReceiverMethod(tokens, i + 1) is { } method)
            {
                counts[method.Name] = counts.GetValueOrDefault(method.Name) + 1;
                rows.Add(method);
            }
            switch (current.Text)
            {
                case "(" or "[" or "{":
                    brackets.Push(current.Text);
                    break;
                case ")" or "]" or "}":
                    string expected = current.Text == ")" ? "(" : current.Text == "]" ? "[" : "{";
                    if (!brackets.TryPop(out string? open) || open != expected) return [];
                    break;
            }
        }
        if (brackets.Count != 0) return [];
        return rows.Where(row => counts[row.Name] == 1).ToList();
    }

    private static (string Name, string Signature, int LineNumber)? ReceiverMethod(List<Token> tokens, int i)
    {
        bool At(string text) => i < tokens.Count && tokens[i].Text == text;
        bool Take(string text) { if (!At(text)) return false; i++; return true; }
        string? ReadName()
        {
            if (i >= tokens.Count || !tokens[i].Identifier || Keywords.Contains(tokens[i].Text)) return null;
            return tokens[i++].Text;
        }
        if (!Take("(")) return null;
        bool pointer = Take("*");
        string? owner = ReadName();
        if (owner == null) return null;
        if (!pointer && !At(")") && !At(",") && !At("["))
        {
            Take("*");
            owner = ReadName(); // Optional receiver binding before its stated type.
            if (owner == null) return null;
        }
        if (Take("["))
        {
            if (ReadName() == null) return null;
            while (Take(",") && !At("]"))
                if (ReadName() == null) return null;
            if (!Take("]")) return null;
        }
        Take(","); // Multiline receiver trailing comma.
        if (!Take(")") || i >= tokens.Count) return null;
        int line = tokens[i].Line;
        if (tokens[i - 1].Line != line) return null; // A newline would insert a Go semicolon.
        string? method = ReadName();
        if (method == null || !At("(") || tokens[i].Line != line || owner == "_" || method == "_") return null;
        string qualified = owner + "." + method;
        return qualified.Length <= 240 && SavedRepoSymbolSearchPolicy.IsSafeName(qualified)
            ? (qualified, "receiver method " + qualified, line) : null;
    }

    private static List<Token>? Lex(string source, CancellationToken ct)
    {
        var tokens = new List<Token>();
        int line = 1;
        for (int i = 0; i < source.Length;)
        {
            ct.ThrowIfCancellationRequested();
            char ch = source[i++];
            if (ch == '\n') { line++; continue; }
            if (char.IsWhiteSpace(ch)) continue;
            if (ch == '/' && i < source.Length && source[i] == '/')
            {
                while (i < source.Length && source[i] != '\n')
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    i++;
                }
                continue;
            }
            if (ch == '/' && i < source.Length && source[i] == '*')
            {
                i++;
                bool closed = false;
                while (i < source.Length)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    char c = source[i++];
                    if (c == '\n') line++;
                    if (c != '*' || i >= source.Length || source[i] != '/') continue;
                    i++;
                    closed = true;
                    break;
                }
                if (!closed) return null;
                continue;
            }
            if (tokens.Count == MaxTokens) return null;
            if (ch is '"' or '\'' or '`')
            {
                int startLine = line;
                bool closed = false;
                while (i < source.Length)
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    char c = source[i++];
                    if (c == ch) { closed = true; break; }
                    if (c == '\n') { if (ch != '`') return null; line++; }
                    if (c == '\\' && ch != '`')
                    {
                        if (i >= source.Length || source[i] == '\n') return null;
                        i++;
                    }
                }
                if (!closed) return null;
                tokens.Add(new("<literal>", startLine, false));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                int start = i - 1;
                while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    i++;
                }
                tokens.Add(new(source[start..i], line, true));
                continue;
            }
            tokens.Add(new(ch.ToString(), line, false));
        }
        return tokens;
    }
}
