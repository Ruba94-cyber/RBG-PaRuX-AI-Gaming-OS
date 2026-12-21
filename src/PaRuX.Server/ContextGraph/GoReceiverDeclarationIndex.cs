using PaRuX.Contracts;

namespace PaRuX.Server.ContextGraph;

/// <summary>Bounded syntax-only exact Go declaration locations, not type resolution.</summary>
internal static class GoReceiverDeclarationIndex
{
    internal const string GroupedTypeSignature = "grouped type ";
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
        var groupedTypeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var groupedTypes = new List<(string Name, string Signature, int LineNumber)>();
        int groupedConstantsAt = -1;
        int groupedVariablesAt = -1;
        bool haveExplicitConstant = false;
        var variables = new List<(string Name, string Signature, int LineNumber)>();
        var variableCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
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
            if (brackets.Count == 0 && statementStart && current.Text == "func"
                && GenericFunction(tokens, i + 1, ct) is { } generic)
            {
                counts[generic.Name] = counts.GetValueOrDefault(generic.Name) + 1;
                rows.Add(generic);
            }

            if (brackets.Count == 0 && statementStart && current.Text == "const" && i + 1 < tokens.Count)
            {
                if (tokens[i + 1].Text == "(")
                {
                    groupedConstantsAt = i + 1;
                    haveExplicitConstant = false;
                }
                else
                {
                    foreach (Token constant in ReadConstantSpec(tokens, i + 1, ct, false, out _))
                        AddConstant(constant);
                }
            }
            else if (brackets.Count == 1 && groupedConstantsAt >= 0 && i > groupedConstantsAt
                && (statementStart || i == groupedConstantsAt + 1))
            {
                var constants = ReadConstantSpec(tokens, i, ct, haveExplicitConstant, out bool explicitValue);
                if (explicitValue) haveExplicitConstant = true;
                foreach (Token constant in constants) AddConstant(constant);
            }

            if (brackets.Count == 0 && statementStart && current.Text == "var" && i + 1 < tokens.Count)
            {
                if (tokens[i + 1].Text == "(") groupedVariablesAt = i + 1;
                else AddVariables(ReadVariableSpec(tokens, i + 1, ct, grouped: false));
            }
            else if (brackets.Count == 1 && groupedVariablesAt >= 0 && i > groupedVariablesAt
                && (statementStart || i == groupedVariablesAt + 1))
            {
                AddVariables(ReadVariableSpec(tokens, i, ct, grouped: true));
            }

            int typeOwner = -1;
            bool groupedOwner = false;
            if (brackets.Count == 0 && statementStart && current.Text == "type" && i + 1 < tokens.Count)
            {
                if (tokens[i + 1].Text == "(") groupedTypesAt = i + 1;
                else typeOwner = i + 1;
            }
            else if (brackets.Count == 1 && groupedTypesAt >= 0 && i > groupedTypesAt
                     && (statementStart || i == groupedTypesAt + 1))
            {
                typeOwner = i;
                groupedOwner = true;
            }
            if (typeOwner >= 0)
            {
                Token owner = tokens[typeOwner];
                if (IsMemberName(owner))
                {
                    // A standalone spelling or a second visible owner with the
                    // same name makes the new grouped location ambiguous.
                    groupedTypeCounts[owner.Text] = groupedTypeCounts.GetValueOrDefault(owner.Text) + 1;
                    if (groupedOwner && owner.Text.Length <= 240 && SavedRepoSymbolSearchPolicy.IsSafeName(owner.Text)
                        && HasCompleteGroupedType(tokens, typeOwner, ct))
                        groupedTypes.Add((owner.Text, GroupedTypeSignature + owner.Text, owner.Line));
                }
                foreach (var item in NamedTypeMembers(tokens, typeOwner, ct))
                {
                    memberCounts[item.Name] = memberCounts.GetValueOrDefault(item.Name) + 1;
                    members.Add(item);
                }
            }

            switch (current.Text)
            {
                case "(" or "[" or "{":
                    brackets.Push(current.Text);
                    break;
                case ")" or "]" or "}":
                    string expected = current.Text == ")" ? "(" : current.Text == "]" ? "[" : "{";
                    if (!brackets.TryPop(out string? open) || open != expected) return [];
                    if (brackets.Count == 0)
                    {
                        groupedTypesAt = -1;
                        groupedConstantsAt = -1;
                    groupedVariablesAt = -1;
                    }
                    break;
            }
        }
        if (brackets.Count != 0) return [];
        return rows.Where(row => counts[row.Name] == 1)
            .Concat(members.Where(row => memberCounts[row.Name] == 1 && !counts.ContainsKey(row.Name)))
            .Concat(variables.Where(row => variableCounts[row.Name] == 1))
            .Concat(groupedTypes.Where(row => groupedTypeCounts[row.Name] == 1 && !counts.ContainsKey(row.Name)))
            .ToList();

        void AddVariables(IReadOnlyList<Token> names)
        {
            foreach (Token variable in names)
            {
                string name = "var " + variable.Text;
                if (name.Length > 240 || !SavedRepoSymbolSearchPolicy.IsSafeName(name)) continue;
                variableCounts[name] = variableCounts.GetValueOrDefault(name) + 1;
                variables.Add((name, name, variable.Line));
            }
        }

        void AddConstant(Token constant)
        {
            string name = "const " + constant.Text;
            if (name.Length > 240 || !SavedRepoSymbolSearchPolicy.IsSafeName(name)) return;
            memberCounts[name] = memberCounts.GetValueOrDefault(name) + 1;
            members.Add((name, name, constant.Line));
        }
    }

    // Recognize only the names at the beginning of a direct const spec. The
    // initializer is never evaluated, and implicit specs require a preceding
    // explicit value in this same group.
    private static IReadOnlyList<Token> ReadConstantSpec(List<Token> tokens, int i, CancellationToken ct,
        bool haveExplicitConstant, out bool explicitValue)
    {
        explicitValue = false;
        var names = ReadSpecNames(tokens, ref i, ct);
        if (names is null || i >= tokens.Count) return [];
        int line = names[^1].Line;
        if (tokens[i].Line > line || tokens[i].Text is ";" or ")")
            return haveExplicitConstant ? names.Where(IsMemberName).ToArray() : [];

        // An optional same-line scalar type may be a qualified name.
        if (IsMemberName(tokens[i]))
        {
            i++;
            if (i < tokens.Count && tokens[i].Text == ".")
            {
                if (i + 1 >= tokens.Count || tokens[i].Line != line || tokens[i + 1].Line != line
                    || !IsMemberName(tokens[i + 1])) return [];
                i += 2;
            }
        }
        if (i + 1 >= tokens.Count || tokens[i].Line != line || tokens[i].Text != "=") return [];
        Token value = tokens[i + 1];
        if (!IsMemberName(value) && !IsDecimalToken(value) && value.Text is not ("<literal>" or "(" or "+" or "-" or "!" or "^"))
            return [];
        explicitValue = true;
        return names.Where(IsMemberName).ToArray();
    }

    private static List<Token>? ReadSpecNames(List<Token> tokens, ref int i, CancellationToken ct)
    {
        Token first = tokens[i++];
        if (!IsMemberName(first) && first.Text != "_") return null;
        var names = new List<Token> { first };
        while (i + 1 < tokens.Count && tokens[i].Text == "," && tokens[i].Line == names[^1].Line)
        {
            ct.ThrowIfCancellationRequested();
            if (names.Count >= 32) return null;
            Token next = tokens[++i];
            if (!IsMemberName(next) && next.Text != "_") return null;
            names.Add(next);
            i++;
        }
        return names;
    }

    // Only project direct declarations with a recognized initializer prefix or
    // a bounded written type (including named, array, map and channel forms). No package,
    // type or initializer is evaluated and a bare name is never a variable spec.
    private static IReadOnlyList<Token> ReadVariableSpec(List<Token> tokens, int i, CancellationToken ct, bool grouped)
    {
        var names = ReadSpecNames(tokens, ref i, ct);
        if (names is null || i >= tokens.Count || tokens[i].Line != names[^1].Line) return [];
        int line = tokens[i].Line;
        if (tokens[i].Text != "=")
        {
            if (!ReadWrittenVariableType(tokens, line, ref i, ct)) return [];
            if (i == tokens.Count || tokens[i].Line > line || tokens[i].Text == ";" ||
                (grouped && tokens[i].Text == ")"))
                return names.Where(IsMemberName).ToArray();
        }

        if (i + 1 >= tokens.Count || tokens[i].Line != line || tokens[i].Text != "=") return [];
        Token value = tokens[++i];
        bool startsExpression = IsMemberName(value) || IsDecimalToken(value) ||
            value.Text is "<literal>" or "(" or "+" or "-" or "!" or "^" or "*" or "&" or "<-" or "[" ||
            IsStorageElementStart(tokens, i);
        if (!startsExpression || (i + 1 < tokens.Count && tokens[i + 1].Text == "=")) return [];
        return names.Where(IsMemberName).ToArray();
    }

    // Bounded written type grammar for direct variable specs. Keep compound
    // prefixes tied to one physical line and never evaluate array expressions.
    private static bool ReadWrittenVariableType(List<Token> tokens, int line, ref int i, CancellationToken ct, int depth = 0)
    {
        if (depth >= 16 || i >= tokens.Count || tokens[i].Line != line) return false;
        ct.ThrowIfCancellationRequested();
        Token token = tokens[i++];
        if (token.Text == "*")
            return ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1);
        if (token.Text == "(")
        {
            return ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1)
                && TakeWrittenTypeToken(tokens, line, ref i, ")");
        }
        if (token.Text is "<-" or "chan")
        {
            if (token.Text == "<-")
            {
                if (!TakeWrittenTypeToken(tokens, line, ref i, "chan")) return false;
            }
            else TakeWrittenTypeToken(tokens, line, ref i, "<-");
            return ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1);
        }
        if (token.Text == "map")
        {
            return TakeWrittenTypeToken(tokens, line, ref i, "[")
                && ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1)
                && TakeWrittenTypeToken(tokens, line, ref i, "]")
                && ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1);
        }
        if (token.Text == "[")
        {
            if (!TakeWrittenTypeToken(tokens, line, ref i, "]"))
            {
                if (!ReadArrayLengthOperand(tokens, line, ref i)) return false;
                int terms = 1;
                while (i < tokens.Count && tokens[i].Line == line
                    && tokens[i].Text is "+" or "-" or "*" or "/" or "%")
                {
                    if (++terms > 16) return false;
                    i++;
                    if (!ReadArrayLengthOperand(tokens, line, ref i)) return false;
                }
                if (!TakeWrittenTypeToken(tokens, line, ref i, "]")) return false;
            }
            return ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1);
        }
        if (!IsMemberName(token)) return false;
        if (TakeWrittenTypeToken(tokens, line, ref i, "."))
        {
            if (i >= tokens.Count || tokens[i].Line != line || !IsMemberName(tokens[i])) return false;
            i++;
        }
        // A named type may carry type arguments. This projects the variable
        // name only; it neither resolves the type nor validates constraints.
        if (TakeWrittenTypeToken(tokens, line, ref i, "["))
        {
            for (int arguments = 1; ; arguments++)
            {
                if (arguments > 16 || !ReadWrittenVariableType(tokens, line, ref i, ct, depth + 1))
                    return false;
                if (TakeWrittenTypeToken(tokens, line, ref i, "]")) break;
                if (!TakeWrittenTypeToken(tokens, line, ref i, ",")) return false;
                if (TakeWrittenTypeToken(tokens, line, ref i, "]")) break;
            }
        }
        return true;
    }

    private static bool TakeWrittenTypeToken(List<Token> tokens, int line, ref int i, string text)
    {
        if (i >= tokens.Count || tokens[i].Line != line || tokens[i].Text != text) return false;
        i++;
        return true;
    }

    private static bool EndsStatement(Token token) => token.Text is ")" or "]" or "}" or "<literal>"
        || (token.Identifier && !Keywords.Contains(token.Text))
        || IsDecimalToken(token);

    private static bool IsDecimalToken(Token token) => token.Text.Length != 0
        && token.Text.AsSpan().IndexOfAnyExcept("0123456789") < 0;

    // A group owner is a top-level Go TypeSpec, not a field, an embedded
    // declaration or a type resolved by Go. Accept only complete lexical shapes.
    private static bool HasCompleteGroupedType(List<Token> tokens, int owner, CancellationToken ct)
    {
        int line = tokens[owner].Line;
        int next = owner + 1;
        if (next >= tokens.Count || tokens[next].Line != line) return false;

        // A bracket prefix may instead be a written fixed/slice type.
        // Consume a parameter clause only when its explicit names and shared
        // supported constraint are present and the clause closes on this line.
        if (tokens[next].Text == "[")
        {
            int afterParameters = next + 1;
            if (afterParameters < tokens.Count && ReadSpecNames(tokens, ref afterParameters, ct) is not null
                && ReadWrittenVariableType(tokens, line, ref afterParameters, ct)
                && TakeWrittenTypeToken(tokens, line, ref afterParameters, "]"))
            {
                next = afterParameters;
            }
        }

        TakeWrittenTypeToken(tokens, line, ref next, "=");
        if (next >= tokens.Count || tokens[next].Line != line) return false;
        int endLine = line;
        if (tokens[next].Text is "struct" or "interface")
        {
            next++;
            if (!TakeWrittenTypeToken(tokens, line, ref next, "{")) return false;
            int start = next;
            int depth = 1;
            while (next < tokens.Count && depth > 0)
            {
                ct.ThrowIfCancellationRequested();
                if (next - start >= 8 * 1024) return false;
                Token current = tokens[next++];
                if (current.Text == "{") depth++;
                else if (current.Text == "}") depth--;
                endLine = current.Line;
            }
            if (depth != 0) return false;
        }
        else if (!ReadWrittenVariableType(tokens, line, ref next, ct)) return false;

        // Require a semicolon, the actual type-group close, or a physical
        // statement boundary. A valid-looking prefix with trailing syntax is
        // not an exact saved declaration.
        return next < tokens.Count && (tokens[next].Text is ";" or ")" || tokens[next].Line > endLine);
    }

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

        // A second identifier or unambiguous type prefix proves this is a
        // named field, not an embedding like Package.Type, *Type or Type[T].
        if (i >= tokens.Count || tokens[i].Line != names[^1].Line) yield break;
        string type = tokens[i].Text;
        if (type is "[" or "<-")
        {
            if (!HasStorageTypeSuffix(tokens, i, ct)) yield break;
        }
        else if (!IsMemberName(tokens[i]) && type is not ("*" or "func" or "struct" or "interface" or "map" or "chan"))
            yield break;
        foreach (Token field in names.Where(IsMemberName))
            yield return field;
    }

    // A bracket after a single name can be an embedded generic type or the
    // start of a named field's type. Admit only a bounded slice/array prefix
    // followed by an actual type on the same physical line as the closing ']'.
    // Symbolic lengths are syntax evidence only; no constant is evaluated.
    private static bool HasStorageTypeSuffix(List<Token> tokens, int i, CancellationToken ct)
    {
        for (int prefixes = 0; i < tokens.Count && prefixes < 16; prefixes++)
        {
            ct.ThrowIfCancellationRequested();
            Token open = tokens[i++];
            if (open.Text == "[")
            {
                if (i >= tokens.Count) return false;
                int lengthLine = tokens[i].Line;
                if (tokens[i].Text != "]")
                {
                    if (!ReadArrayLengthOperand(tokens, lengthLine, ref i)) return false;
                    int terms = 1;
                    while (i < tokens.Count && tokens[i].Line == lengthLine
                        && tokens[i].Text is "+" or "-" or "*" or "/" or "%")
                    {
                        ct.ThrowIfCancellationRequested();
                        if (++terms > 16) return false;
                        i++;
                        if (!ReadArrayLengthOperand(tokens, lengthLine, ref i)) return false;
                    }
                }
                if (i + 1 >= tokens.Count || tokens[i].Text != "]" || tokens[i].Line != lengthLine
                    || tokens[i].Line != tokens[i + 1].Line)
                    return false;
            }
            else if (open.Text == "<-")
            {
                if (i + 1 >= tokens.Count || tokens[i].Text != "chan" || open.Line != tokens[i].Line
                    || tokens[i].Line != tokens[i + 1].Line) return false;
            }
            else return false;

            Token element = tokens[++i];
            if (element.Text is "[" or "<-") continue;
            if (element.Text == "*")
                return i + 1 < tokens.Count && element.Line == tokens[i + 1].Line
                    && IsStorageElementStart(tokens, i + 1);
            return IsStorageElementStart(tokens, i);
        }
        return false;
    }

    // Conservative arithmetic over decimal and qualified-name operands. This recognizes
    // declaration layout only: it neither resolves names nor evaluates the expression.
    private static bool ReadArrayLengthOperand(List<Token> tokens, int line, ref int i)
    {
        if (i >= tokens.Count || tokens[i].Line != line) return false;
        Token operand = tokens[i++];
        if (IsDecimalToken(operand)) return true;
        if (!IsMemberName(operand)) return false;
        if (i >= tokens.Count || tokens[i].Text != ".") return true;
        if (i + 1 >= tokens.Count || tokens[i].Line != line || tokens[i + 1].Line != line
            || !IsMemberName(tokens[i + 1])) return false;
        i += 2;
        return true;
    }

    private static bool IsStorageElementStart(List<Token> tokens, int i)
    {
        Token type = tokens[i];
        int next = i + 1;
        if (IsMemberName(type))
            return next == tokens.Count || tokens[next].Text != "."
                || (type.Line == tokens[next].Line && next + 1 < tokens.Count && IsMemberName(tokens[next + 1]));
        if (next >= tokens.Count || type.Line != tokens[next].Line) return false;
        return type.Text switch
        {
            "func" => tokens[next].Text == "(",
            "struct" or "interface" => tokens[next].Text == "{",
            "map" => tokens[next].Text == "[",
            "chan" => IsMemberName(tokens[next]) || tokens[next].Text is "*" or "[" or "<-",
            _ => false
        };
    }

    // The fallback line matcher covers ordinary functions but cannot
    // distinguish a generic parameter clause from text or nested syntax.
    private static (string Name, string Signature, int LineNumber)? GenericFunction(
        List<Token> tokens, int i, CancellationToken ct)
    {
        if (i + 3 >= tokens.Count || !IsMemberName(tokens[i]) || tokens[i + 1].Text != "["
            || tokens[i].Line != tokens[i + 1].Line) return null;
        Token name = tokens[i];
        i += 2;
        if (ReadSpecNames(tokens, ref i, ct) is null || i >= tokens.Count) return null;
        if (!IsMemberName(tokens[i]) && tokens[i].Text is not ("interface" or "~" or "[" or "*" or "("))
            return null;

        int depth = 1;
        for (; i < tokens.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (tokens[i].Text == "[") depth++;
            else if (tokens[i].Text == "]" && --depth == 0)
            {
                if (i + 1 >= tokens.Count || tokens[i + 1].Text != "(" || tokens[i + 1].Line != tokens[i].Line)
                    return null;
                return name.Text.Length <= 240 && SavedRepoSymbolSearchPolicy.IsSafeName(name.Text)
                    ? (name.Text, "generic function " + name.Text, name.Line) : null;
            }
        }
        return null;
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
            if (char.IsAsciiDigit(ch))
            {
                int start = i - 1;
                while (i < source.Length && char.IsAsciiDigit(source[i]))
                {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    i++;
                }
                tokens.Add(new(source[start..i], line, false));
                continue;
            }
            if (ch == '=' && i < source.Length && source[i] == '=')
            {
                i++;
                tokens.Add(new("==", line, false));
                continue;
            }
            if (ch == '<' && i < source.Length && source[i] == '-')
            {
                i++;
                tokens.Add(new("<-", line, false));
                continue;
            }
            tokens.Add(new(ch.ToString(), line, false));
        }
        return tokens;
    }
}
