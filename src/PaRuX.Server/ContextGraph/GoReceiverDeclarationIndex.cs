using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>Bounded syntax-only exact Go receiver method and named type member locations, not type resolution.</summary>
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
        var members = new List<(string Name, string Signature, int LineNumber)>();
        var memberCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int groupedTypesAt = -1;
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
            bool statementStart = i == 0 || tokens[i - 1].Text == ";"
                || (tokens[i - 1].Line < current.Line && EndsStatement(tokens[i - 1]));
            int typeOwner = -1;
            if (brackets.Count == 0 && statementStart && current.Text == "type" && i + 1 < tokens.Count)
            {
                if (tokens[i + 1].Text == "(") groupedTypesAt = i + 1;
                else typeOwner = i + 1;
            }
            else if (brackets.Count == 1 && groupedTypesAt >= 0 && i > groupedTypesAt
                     && (statementStart || i == groupedTypesAt + 1))
                typeOwner = i;
            if (typeOwner >= 0)
                foreach (var item in NamedTypeMembers(tokens, typeOwner, ct))
                {
                    memberCounts[item.Name] = memberCounts.GetValueOrDefault(item.Name) + 1;
                    members.Add(item);
                }

            switch (current.Text)
            {
                case "(" or "[" or "{":
                    brackets.Push(current.Text);
                    break;
                case ")" or "]" or "}":
                    string expected = current.Text == ")" ? "(" : current.Text == "]" ? "[" : "{";
                    if (!brackets.TryPop(out string? open) || open != expected) return [];
                    if (brackets.Count == 0) groupedTypesAt = -1;
                    break;
            }
        }
        if (brackets.Count != 0) return [];
        return rows.Where(row => counts[row.Name] == 1)
            .Concat(members.Where(row => memberCounts[row.Name] == 1 && !counts.ContainsKey(row.Name)))
            .ToList();
    }

    private static bool EndsStatement(Token token) => token.Text is ")" or "]" or "}" or "<literal>"
        || (token.Identifier && !Keywords.Contains(token.Text))
        || (token.Text.Length == 1 && char.IsAsciiDigit(token.Text[0]));

    // Read only direct members. Embedded interfaces, constraint
    // unions, nested signature members and aliases do not own these locations.
    private static IEnumerable<(string Name, string Signature, int LineNumber)> NamedTypeMembers(
        List<Token> tokens, int i, CancellationToken ct)
    {
        Token owner = tokens[i++];
        if (!owner.Identifier || owner.Text == "_" || Keywords.Contains(owner.Text)) yield break;
        if (i < tokens.Count && tokens[i].Text == "[" && tokens[i].Line == owner.Line)
        {
            int depth = 0;
            do
            {
                ct.ThrowIfCancellationRequested();
                if (tokens[i].Text == "[") depth++;
                else if (tokens[i].Text == "]") depth--;
                i++;
            } while (depth > 0 && i < tokens.Count);
        }
        if (i + 1 >= tokens.Count || tokens[i].Text is not ("interface" or "struct") || tokens[i + 1].Text != "{"
            || tokens[i - 1].Line != tokens[i].Line)
            yield break;

        bool isInterface = tokens[i].Text == "interface";
        int first = i + 2;
        int nesting = 0;
        for (i = first; i < tokens.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Token member = tokens[i];
            if (nesting == 0)
            {
                if (member.Text == "}") yield break;
                bool memberStart = i == first || tokens[i - 1].Text == ";"
                    || (tokens[i - 1].Line < member.Line && EndsStatement(tokens[i - 1]));
                if (memberStart && IsMemberName(member))
                {
                    if (isInterface && i + 1 < tokens.Count && tokens[i + 1].Text == "(" && tokens[i + 1].Line == member.Line)
                    {
                        string name = owner.Text + "." + member.Text;
                        if (name.Length <= 240 && SavedRepoSymbolSearchPolicy.IsSafeName(name))
                            yield return (name, "interface method " + name, member.Line);
                    }
                    else if (!isInterface)
                    {
                        foreach (Token field in NamedStructFields(tokens, i, ct))
                        {
                            string name = owner.Text + "." + field.Text;
                            if (name.Length <= 240 && SavedRepoSymbolSearchPolicy.IsSafeName(name))
                                yield return (name, "struct field " + name, field.Line);
                        }
                    }
                }
            }
            if (member.Text is "(" or "[" or "{") nesting++;
            else if (member.Text is ")" or "]" or "}") nesting--;
        }
    }

    private static bool IsMemberName(Token token) =>
        token.Identifier && token.Text != "_" && !Keywords.Contains(token.Text);

    private static IEnumerable<Token> NamedStructFields(List<Token> tokens, int i, CancellationToken ct)
    {
        var names = new List<Token> { tokens[i++] };
        while (i + 1 < tokens.Count && tokens[i].Text == "," && tokens[i].Line == names[^1].Line)
        {
            ct.ThrowIfCancellationRequested();
            Token following = tokens[++i];
            if (!IsMemberName(following) && following.Text != "_") yield break;
            names.Add(following);
            i++;
        }

        // A second identifier or unambiguous type prefix proves this is a named
        // field, not an embedding like Package.Type, *Type or Type[T]. Leave
        // bracket-prefixed and channel-receive types unprojected here.
        if (i >= tokens.Count || tokens[i].Line != names[^1].Line) yield break;
        string type = tokens[i].Text;
        if (!IsMemberName(tokens[i]) && type is not ("*" or "func" or "struct" or "interface" or "map" or "chan"))
            yield break;
        foreach (Token field in names.Where(IsMemberName))
            yield return field;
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
