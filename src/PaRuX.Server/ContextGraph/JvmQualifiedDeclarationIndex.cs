using System.Text.RegularExpressions;

namespace PaRuX.Server.ContextGraph;

/// <summary>Conservative source-location proof for one explicitly qualified, direct JVM type.
/// This is not compiler resolution, a nested/member index, or an import edge.</summary>
internal static class JvmQualifiedDeclarationIndex
{
    internal const int Version = 1;
    private const int MaximumLines = 4_096;
    private const int MaximumCharacters = 240_000;
    private const string Identifier = "[A-Za-z_][A-Za-z0-9_]*";
    private const string Package = $"({Identifier}(?:[ \t]*\\.[ \t]*{Identifier})*)";
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex JavaPackage = new($"^[ \t]*package[ \t]+{Package}[ \t]*;[ \t]*(?://.*)?$", Options);
    private static readonly Regex KotlinPackage = new($"^[ \t]*package[ \t]+{Package}[ \t]*;?[ \t]*(?://.*)?$", Options);
    private static readonly Regex PackageLead = new(@"^[ \t]*package(?:[ \t]|$)", Options);
    private static readonly Regex JavaType = new(
        $@"^[ \t]*(?:(?:public|abstract|final|sealed|non-sealed|strictfp)[ \t]+)*(?:class|interface|enum|record|@interface)[ \t]+({Identifier})(?:[ \t<({{: ]|$)", Options);
    private static readonly Regex KotlinType = new(
        $@"^[ \t]*(?:(?:public|private|internal|open|final|abstract|sealed|data|enum|annotation|value|expect|actual|fun)[ \t]+)*(?:class|interface|object)[ \t]+({Identifier})(?:[ \t<({{: ]|$)", Options);

    internal sealed record Declaration(string QualifiedName, string Signature, int PhysicalLine);

    internal static bool SupportsExtension(string extension) => extension is ".java" or ".kt";

    internal static Declaration? TryRead(string path, string extension, string[] lines, CancellationToken ct)
    {
        if (!SupportsExtension(extension) || lines.Length > MaximumLines) return null;
        string stem = Path.GetFileNameWithoutExtension(path);
        if (stem.Length is < 1 or > 128) return null;
        int scanned = 0;
        bool kotlin = extension == ".kt";
        var lexical = new LexicalState(kotlin);
        string? packageName = null;
        Declaration? declaration = null;
        for (int i = 0; i < lines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string line = lines[i];
            if (line.Length > MaximumCharacters - scanned) return null;
            scanned += line.Length;
            // Java Unicode translation takes place even before lexical analysis.
            // Do not guess its result (including escaped comment boundaries).
            if (!kotlin && line.Contains(@"\u", StringComparison.Ordinal)) return null;
            Declaration? candidate = null;
            if (lexical.AtTopLevel)
            {
                if (packageName is null)
                {
                    ReadOnlySpan<char> opening = line.AsSpan().TrimStart();
                    if (!opening.IsEmpty && !opening.StartsWith("//", StringComparison.Ordinal)
                        && !opening.StartsWith("/*", StringComparison.Ordinal))
                    {
                        Match package = (kotlin ? KotlinPackage : JavaPackage).Match(line);
                        if (!package.Success) return null;
                        packageName = package.Groups[1].Value.Replace(" ", "", StringComparison.Ordinal)
                            .Replace("\t", "", StringComparison.Ordinal);
                        if (packageName.Length + stem.Length + 1 > PaRuX.Contracts.SavedRepoSymbolSearchPolicy.MaximumQueryLength) return null;
                    }
                }
                else if (PackageLead.IsMatch(line)) return null;
                else
                {
                    Match type = (kotlin ? KotlinType : JavaType).Match(line);
                    if (type.Success && type.Groups[1].ValueSpan.Equals(stem, StringComparison.Ordinal))
                    {
                        if (declaration is not null) return null;
                        // Bound the displayed source signature just as a regular saved declaration.
                        string signature = line.Trim();
                        if (signature.Length > 240) return null;
                        candidate = new(packageName + "." + stem, signature, i + 1);
                    }
                }
            }

            // Before the package line, the lexer only allows comments, not a trailing code token.
            if (!lexical.Observe(line, packageName is null, ct, out bool topLevelBody)) return null;
            // Kotlin permits a bodyless class. For Java this version only witnesses
            // an explicit body opener on the same line, after any parameter list.
            if (candidate is not null)
            {
                if (!kotlin && !topLevelBody) return null;
                declaration = candidate;
            }
        }

        return lexical.AtTopLevel ? declaration : null;
    }

    private sealed class LexicalState(bool kotlin)
    {
        private int _commentDepth;
        private bool _tripleQuoted;
        private readonly Stack<char> _closing = new();
        internal bool AtTopLevel => _commentDepth == 0 && !_tripleQuoted && _closing.Count == 0;

        internal bool Observe(string line, bool allowOnlyComments, CancellationToken ct, out bool topLevelBody)
        {
            topLevelBody = false;
            for (int i = 0; i < line.Length; i++)
            {
                if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                char current = line[i], next = i + 1 < line.Length ? line[i + 1] : '\0';
                if (_commentDepth > 0)
                {
                    if (current == '*' && next == '/') { _commentDepth--; i++; }
                    else if (kotlin && current == '/' && next == '*') { _commentDepth++; i++; }
                    continue;
                }

                if (_tripleQuoted)
                {
                    if (kotlin && current == '$' && next == '{') return false;
                    if (!kotlin && current == '\\') i++;
                    else if (current == '"' && next == '"' && i + 2 < line.Length && line[i + 2] == '"')
                    { _tripleQuoted = false; i += 2; }
                    continue;
                }

                if (current == '/' && next == '/') return true;
                if (current == '/' && next == '*') { _commentDepth++; i++; continue; }
                if (allowOnlyComments && !char.IsWhiteSpace(current)) return false;
                if (current == '"' && next == '"' && i + 2 < line.Length && line[i + 2] == '"')
                { _tripleQuoted = true; i += 2; continue; }

                if (current is '\'' or '"' || kotlin && current == '`')
                {
                    char quote = current;
                    bool closed = false;
                    for (++i; i < line.Length; i++)
                    {
                        if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                        if (line[i] == quote) { closed = true; break; }
                        if (line[i] == '\\' && quote != '`') i++;
                        else if (kotlin && quote == '"' && line[i] == '$' && i + 1 < line.Length && line[i + 1] == '{')
                            return false;
                    }
                    if (!closed) return false;
                    continue;
                }

                char close = current switch { '(' => ')', '[' => ']', '{' => '}', _ => '\0' };
                if (close != '\0')
                {
                    if (_closing.Count >= 128) return false;
                    topLevelBody |= current == '{' && _closing.Count == 0;
                    _closing.Push(close);
                }
                else if (current is ')' or ']' or '}' && (!_closing.TryPop(out char expected) || current != expected))
                    return false;
            }
            return true;
        }
    }
}
