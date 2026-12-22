using System;
using System.Collections.Generic;

namespace PaRuX.Services
{
    public enum CodeTokenKind { Plain, Keyword, Type, Function, String, Number, Comment, Property, Variable, Meta, Inserted, Deleted }

    public readonly record struct CodeToken(int Start, int Length, CodeTokenKind Kind);

    /// <summary>
    /// Small UI-free syntax highlighter for chat code blocks. It lexes one line at a time and never looks past the
    /// end of a line, so a completed line is final: while a reply streams, only the unterminated last line is lexed
    /// again. Tokens are contiguous and cover the whole source. It is a highlighter, not a parser.
    /// </summary>
    public sealed class CodeHighlighter
    {
        public const int MaxChars = 40_000;
        public const int MaxTokens = 6_000;

        private enum Family { Code, Markup, Diff }

        /// <summary>A string or comment delimiter. Escape equal to the closing quote means "doubled to escape".</summary>
        private sealed record Delim(string Open, string Close, char Escape, bool Multiline, CodeTokenKind Kind = CodeTokenKind.String);

        private sealed class Profile
        {
            public string Name = string.Empty;
            public Family Family = Family.Code;
            public string[] LineComments = Array.Empty<string>();
            public Delim[] Delims = Array.Empty<Delim>();
            public HashSet<string> Keywords = new(StringComparer.Ordinal);
            public HashSet<string> Types = new(StringComparer.Ordinal);
            public bool CharLiterals;
            public bool Preprocessor;
            public bool Dollar;
            public bool Decorators;
            public string IdentifierExtra = string.Empty;
        }

        /// <summary>Lexer state carried from one line to the next.</summary>
        private struct State
        {
            public Delim? Open;
            public bool InTag;
            public int Depth;
        }

        private static readonly Dictionary<string, Profile> Profiles = BuildProfiles();

        private readonly Profile? _profile;
        private readonly List<CodeToken> _tokens = new();
        private string _source = string.Empty;
        private int _committedLength;
        private int _committedTokens;
        private State _committedState;
        private bool _tooLarge;

        public CodeHighlighter(string? language) => _profile = Find(language);

        public static bool Supports(string? language) => Find(language) != null;

        public IReadOnlyList<CodeToken> Tokens => _tokens;

        /// <summary>Characters lexed across all updates (linear-cost accounting for tests).</summary>
        public long TotalCharsLexed { get; private set; }

        /// <summary>
        /// Lexes <paramref name="code"/>. Returns how many leading tokens are unchanged since the previous call, or -1
        /// when the block must be shown as plain text (unknown language or above the size limits).
        /// </summary>
        public int Update(string code)
        {
            code ??= string.Empty;
            if (_profile == null) return -1;

            bool appended = _committedLength <= code.Length
                && string.CompareOrdinal(code, 0, _source, 0, _committedLength) == 0;
            if (!appended)
            {
                _tokens.Clear();
                _committedLength = 0;
                _committedTokens = 0;
                _committedState = default;
                _tooLarge = false;
            }
            _source = code;
            if (_tooLarge || code.Length > MaxChars) return Reject();

            int kept = _committedTokens;
            _tokens.RemoveRange(kept, _tokens.Count - kept);
            State state = _committedState;
            int start = _committedLength;
            while (start < code.Length)
            {
                int newline = code.IndexOf('\n', start);
                int end = newline < 0 ? code.Length : newline + 1;
                LexLine(code, start, end, ref state);
                TotalCharsLexed += end - start;
                if (_tokens.Count > MaxTokens) return Reject();
                if (newline >= 0)
                {
                    _committedLength = end;
                    _committedTokens = _tokens.Count;
                    _committedState = state;
                }
                start = end;
            }
            return kept;
        }

        private int Reject()
        {
            _tooLarge = true;
            _tokens.Clear();
            _committedLength = 0;
            _committedTokens = 0;
            _committedState = default;
            return -1;
        }

        private static Profile? Find(string? language)
        {
            if (string.IsNullOrWhiteSpace(language)) return null;
            string name = language.Trim();
            int cut = name.IndexOfAny(new[] { ' ', '\t', '{', ',' });
            if (cut >= 0) name = name.Substring(0, cut);
            return Profiles.TryGetValue(name.ToLowerInvariant(), out Profile? profile) ? profile : null;
        }

        // ------------------------------------------------------------------ lexing

        private int _lineFirstToken;

        private void Emit(int start, int length, CodeTokenKind kind)
        {
            if (length <= 0) return;
            // Merge only within one line, so tokens of completed lines never change.
            if (_tokens.Count > _lineFirstToken)
            {
                CodeToken last = _tokens[_tokens.Count - 1];
                if (last.Kind == kind)
                {
                    _tokens[_tokens.Count - 1] = last with { Length = last.Length + length };
                    return;
                }
            }
            _tokens.Add(new CodeToken(start, length, kind));
        }

        private void LexLine(string s, int start, int end, ref State state)
        {
            _lineFirstToken = _tokens.Count;
            int eol = end;
            while (eol > start && (s[eol - 1] == '\n' || s[eol - 1] == '\r')) eol--;

            switch (_profile!.Family)
            {
                case Family.Diff: LexDiff(s, start, eol); break;
                case Family.Markup: LexMarkup(s, start, eol, ref state); break;
                default: LexCode(s, start, eol, ref state); break;
            }
            Emit(eol, end - eol, state.Open?.Kind ?? CodeTokenKind.Plain);
        }

        private void LexDiff(string s, int start, int eol)
        {
            ReadOnlySpan<char> line = s.AsSpan(start, eol - start);
            CodeTokenKind kind = CodeTokenKind.Plain;
            if (line.StartsWith("+++") || line.StartsWith("---") || line.StartsWith("diff ") || line.StartsWith("index "))
                kind = CodeTokenKind.Comment;
            else if (line.StartsWith("@@")) kind = CodeTokenKind.Meta;
            else if (line.StartsWith("+")) kind = CodeTokenKind.Inserted;
            else if (line.StartsWith("-")) kind = CodeTokenKind.Deleted;
            Emit(start, eol - start, kind);
        }

        private static bool Matches(string s, int i, int eol, string value) =>
            i + value.Length <= eol && string.CompareOrdinal(s, i, value, 0, value.Length) == 0;

        /// <summary>Position just after the closing delimiter on this line, or -1 when it does not close here.</summary>
        private static int FindClose(string s, int i, int eol, Delim delim)
        {
            while (i < eol)
            {
                bool doubled = delim.Close.Length == 1 && delim.Escape == delim.Close[0];
                if (doubled && s[i] == delim.Escape && i + 1 < eol && s[i + 1] == delim.Escape) { i += 2; continue; }
                if (!doubled && delim.Escape != '\0' && s[i] == delim.Escape) { i += 2; continue; }
                if (Matches(s, i, eol, delim.Close)) return i + delim.Close.Length;
                i++;
            }
            return -1;
        }

        /// <summary>Consumes a delimited region starting at <paramref name="from"/>; the body starts at <paramref name="body"/>.</summary>
        private int ReadDelimited(string s, int from, int body, int eol, Delim delim, ref State state, CodeTokenKind? kind = null)
        {
            int close = FindClose(s, body, eol, delim);
            int stop = close < 0 ? eol : close;
            Emit(from, stop - from, kind ?? delim.Kind);
            state.Open = close < 0 && delim.Multiline ? delim : null;
            return stop;
        }

        private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

        private bool IsIdentifierPart(char c) =>
            char.IsLetterOrDigit(c) || c == '_' || _profile!.IdentifierExtra.IndexOf(c) >= 0;

        private static char NextVisible(string s, int i, int eol)
        {
            while (i < eol && (s[i] == ' ' || s[i] == '\t')) i++;
            return i < eol ? s[i] : '\0';
        }

        private void LexCode(string s, int start, int eol, ref State state)
        {
            Profile p = _profile!;
            int i = start;
            if (state.Open != null) i = ReadDelimited(s, start, start, eol, state.Open, ref state);
            else if (p.Name == "yaml") i = LexYamlKey(s, start, eol);

            int indentEnd = start;
            while (indentEnd < eol && char.IsWhiteSpace(s[indentEnd])) indentEnd++;

            while (i < eol)
            {
                char c = s[i];

                if (p.Preprocessor && c == '#' && i == indentEnd)
                {
                    Emit(i, eol - i, CodeTokenKind.Meta);
                    return;
                }

                Delim? opened = null;
                foreach (Delim d in p.Delims)
                {
                    if (!Matches(s, i, eol, d.Open)) continue;
                    // In YAML a quote inside a plain scalar (don't) does not start a string.
                    if (p.Name == "yaml" && i > start && " \t[{,:-".IndexOf(s[i - 1]) < 0) continue;
                    opened = d;
                    break;
                }
                if (opened != null)
                {
                    CodeTokenKind? kind = null;
                    if (p.Name == "json" && opened.Kind == CodeTokenKind.String)
                    {
                        int close = FindClose(s, i + 1, eol, opened);
                        if (close >= 0 && NextVisible(s, close, eol) == ':') kind = CodeTokenKind.Property;
                    }
                    i = ReadDelimited(s, i, i + opened.Open.Length, eol, opened, ref state, kind);
                    continue;
                }

                if (IsLineComment(p, s, i, start, eol))
                {
                    Emit(i, eol - i, CodeTokenKind.Comment);
                    return;
                }

                if (p.Name == "bash" && c == '\\')
                {
                    int length = Math.Min(2, eol - i);
                    Emit(i, length, CodeTokenKind.Plain);
                    i += length;
                    continue;
                }

                if (p.CharLiterals && c == '\'')
                {
                    // 'x' or '\n'; anything else (a Rust lifetime, say) stays plain.
                    int close = -1;
                    if (i + 2 < eol && s[i + 1] != '\\' && s[i + 2] == '\'') close = i + 2;
                    else if (i + 3 < eol && s[i + 1] == '\\')
                    {
                        for (int j = i + 3; j < eol && j <= i + 11; j++)
                            if (s[j] == '\'') { close = j; break; }
                    }
                    if (close > 0)
                    {
                        Emit(i, close - i + 1, CodeTokenKind.String);
                        i = close + 1;
                        continue;
                    }
                }

                if (p.Dollar && c == '$' && i + 1 < eol)
                {
                    int j = i + 1;
                    if (s[j] == '{')
                    {
                        while (j < eol && s[j] != '}') j++;
                        if (j < eol) j++;
                    }
                    else if (IsIdentifierStart(s[j]))
                    {
                        while (j < eol && (char.IsLetterOrDigit(s[j]) || s[j] == '_' || (s[j] == ':' && p.Name == "powershell"))) j++;
                    }
                    else if (char.IsDigit(s[j]) || "?@#*$!".IndexOf(s[j]) >= 0) j++;
                    if (j > i + 1)
                    {
                        Emit(i, j - i, CodeTokenKind.Variable);
                        i = j;
                        continue;
                    }
                }

                if (p.Decorators && c == '@' && i + 1 < eol && IsIdentifierStart(s[i + 1]))
                {
                    int j = i + 1;
                    while (j < eol && (IsIdentifierPart(s[j]) || s[j] == '.')) j++;
                    Emit(i, j - i, CodeTokenKind.Meta);
                    i = j;
                    continue;
                }

                if (p.Name == "css")
                {
                    if (c == '{') state.Depth++;
                    else if (c == '}' && state.Depth > 0) state.Depth--;
                    else if ((c == '#' && state.Depth > 0) || (c == '@'))
                    {
                        int j = i + 1;
                        while (j < eol && (char.IsLetterOrDigit(s[j]) || s[j] == '-')) j++;
                        Emit(i, j - i, c == '@' ? CodeTokenKind.Keyword : CodeTokenKind.Number);
                        i = j;
                        continue;
                    }
                }

                if (p.Name == "powershell" && c == '-' && i + 1 < eol && char.IsLetter(s[i + 1])
                    && (i == start || char.IsWhiteSpace(s[i - 1]) || s[i - 1] == '('))
                {
                    int j = i + 1;
                    while (j < eol && char.IsLetter(s[j])) j++;
                    Emit(i, j - i, CodeTokenKind.Keyword);
                    i = j;
                    continue;
                }

                if (char.IsDigit(c) || (c == '.' && i + 1 < eol && char.IsDigit(s[i + 1])))
                {
                    int j = i + 1;
                    while (j < eol && (char.IsLetterOrDigit(s[j]) || s[j] == '_' || s[j] == '.' || s[j] == '%'
                        || ((s[j] == '+' || s[j] == '-') && (s[j - 1] == 'e' || s[j - 1] == 'E') && j + 1 < eol && char.IsDigit(s[j + 1])))) j++;
                    Emit(i, j - i, CodeTokenKind.Number);
                    i = j;
                    continue;
                }

                if (IsIdentifierStart(c))
                {
                    int j = i + 1;
                    while (j < eol && IsIdentifierPart(s[j])) j++;
                    string word = s.Substring(i, j - i);
                    CodeTokenKind kind = CodeTokenKind.Plain;
                    char next = NextVisible(s, j, eol);
                    if (p.Name == "css" && state.Depth > 0 && next == ':') kind = CodeTokenKind.Property;
                    else if (p.Keywords.Contains(word)) kind = CodeTokenKind.Keyword;
                    else if (p.Types.Contains(word)) kind = CodeTokenKind.Type;
                    else if (next == '(' || (p.Name == "powershell" && word.IndexOf('-') > 0)) kind = CodeTokenKind.Function;
                    Emit(i, j - i, kind);
                    i = j;
                    continue;
                }

                Emit(i, 1, CodeTokenKind.Plain);
                i++;
            }
        }

        private static bool IsLineComment(Profile p, string s, int i, int start, int eol)
        {
            foreach (string marker in p.LineComments)
            {
                if (!Matches(s, i, eol, marker)) continue;
                // ${#x}, a#b and URL fragments are not comments in shell or YAML.
                if ((p.Name == "bash" || p.Name == "yaml") && i > start && !char.IsWhiteSpace(s[i - 1]) && s[i - 1] != ';') continue;
                return true;
            }
            return false;
        }

        private int LexYamlKey(string s, int start, int eol)
        {
            int i = start;
            while (i < eol && (s[i] == ' ' || s[i] == '-')) i++;
            int j = i;
            while (j < eol && (char.IsLetterOrDigit(s[j]) || s[j] == '_' || s[j] == '-' || s[j] == '.' || s[j] == '/')) j++;
            if (j == i || j >= eol || s[j] != ':' || (j + 1 < eol && !char.IsWhiteSpace(s[j + 1]))) return start;
            Emit(start, i - start, CodeTokenKind.Plain);
            Emit(i, j - i, CodeTokenKind.Property);
            return j;
        }

        private static readonly Delim MarkupComment = new("<!--", "-->", '\0', true, CodeTokenKind.Comment);
        private static readonly Delim MarkupDouble = new("\"", "\"", '\0', true);
        private static readonly Delim MarkupSingle = new("'", "'", '\0', true);

        private void LexMarkup(string s, int start, int eol, ref State state)
        {
            int i = start;
            if (state.Open != null) i = ReadDelimited(s, start, start, eol, state.Open, ref state);

            while (i < eol)
            {
                char c = s[i];
                if (!state.InTag)
                {
                    if (Matches(s, i, eol, MarkupComment.Open))
                    {
                        i = ReadDelimited(s, i, i + 4, eol, MarkupComment, ref state);
                    }
                    else if (c == '<' && i + 1 < eol && (char.IsLetter(s[i + 1]) || s[i + 1] == '/' || s[i + 1] == '!' || s[i + 1] == '?'))
                    {
                        int j = i + 2;
                        if (char.IsLetter(s[i + 1])) j = i + 1;
                        Emit(i, j - i, CodeTokenKind.Plain);
                        int k = j;
                        while (k < eol && (char.IsLetterOrDigit(s[k]) || s[k] == '-' || s[k] == ':' || s[k] == '.' || s[k] == '_')) k++;
                        Emit(j, k - j, CodeTokenKind.Keyword);
                        state.InTag = true;
                        i = k;
                    }
                    else
                    {
                        int j = s.IndexOf('<', i + 1, eol - i - 1);
                        if (j < 0) j = eol;
                        Emit(i, j - i, CodeTokenKind.Plain);
                        i = j;
                    }
                }
                else if (c == '"' || c == '\'')
                {
                    i = ReadDelimited(s, i, i + 1, eol, c == '"' ? MarkupDouble : MarkupSingle, ref state);
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    int j = i + 1;
                    while (j < eol && (char.IsLetterOrDigit(s[j]) || s[j] == '-' || s[j] == ':' || s[j] == '.' || s[j] == '_')) j++;
                    Emit(i, j - i, CodeTokenKind.Property);
                    i = j;
                }
                else
                {
                    if (c == '>') state.InTag = false;
                    Emit(i, 1, CodeTokenKind.Plain);
                    i++;
                }
            }
        }

        // ------------------------------------------------------------------ languages

        private static HashSet<string> Words(string words, bool ignoreCase = false) =>
            new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static Dictionary<string, Profile> BuildProfiles()
        {
            var map = new Dictionary<string, Profile>(StringComparer.Ordinal);
            void Add(Profile profile, params string[] aliases)
            {
                foreach (string alias in aliases) map[alias] = profile;
            }

            var dq = new Delim("\"", "\"", '\\', false);
            var sq = new Delim("'", "'", '\\', false);
            var block = new Delim("/*", "*/", '\0', true, CodeTokenKind.Comment);
            var triple = new Delim("\"\"\"", "\"\"\"", '\0', true);
            string[] slashes = { "//" };

            Add(new Profile
            {
                Name = "csharp", LineComments = slashes, CharLiterals = true, Preprocessor = true,
                Delims = new[] { block, triple, new Delim("$@\"", "\"", '"', true), new Delim("@$\"", "\"", '"', true), new Delim("@\"", "\"", '"', true), dq },
                Keywords = Words("abstract as async await base break case catch checked class const continue default delegate do else enum event explicit extern false finally fixed for foreach get goto if implicit in init interface internal is lock nameof namespace new null operator out override params partial private protected public readonly record ref required return sealed set sizeof stackalloc static struct switch this throw true try typeof unchecked unsafe using var virtual volatile when where while with yield"),
                Types = Words("bool byte char decimal double dynamic float int long nint nuint object sbyte short string uint ulong ushort void Task List Dictionary")
            }, "csharp", "cs", "c#");

            Add(new Profile
            {
                Name = "java", LineComments = slashes, CharLiterals = true, Decorators = true,
                Delims = new[] { block, triple, dq },
                Keywords = Words("abstract assert break case catch class const continue default do else enum extends false final finally for goto if implements import instanceof interface native new null package permits private protected public record return sealed static strictfp super switch synchronized this throw throws transient true try var volatile while yield"),
                Types = Words("boolean byte char double float int long short void String Integer Object List Map")
            }, "java");

            Add(new Profile
            {
                Name = "c", LineComments = slashes, CharLiterals = true, Preprocessor = true,
                Delims = new[] { block, dq },
                Keywords = Words("alignas alignof auto break case catch class concept const consteval constexpr continue co_await co_return co_yield decltype default delete do else enum explicit export extern false final for friend goto if inline mutable namespace new noexcept nullptr NULL operator override private protected public register requires return sizeof static static_cast dynamic_cast reinterpret_cast struct switch template this throw true try typedef typeid typename union using virtual volatile while"),
                Types = Words("bool char char8_t char16_t char32_t double float int long short signed unsigned void wchar_t size_t int8_t int16_t int32_t int64_t uint8_t uint16_t uint32_t uint64_t string vector")
            }, "c", "cpp", "c++", "cc", "cxx", "h", "hpp");

            Add(new Profile
            {
                Name = "js", LineComments = slashes,
                Delims = new[] { block, new Delim("`", "`", '\\', true), dq, sq },
                Keywords = Words("abstract any as async await break case catch class const continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface keyof let namespace new null of private protected public readonly return satisfies set static super switch this throw true try type typeof undefined var void while with yield"),
                Types = Words("boolean number string bigint symbol object never unknown Array Promise Map Set Date Error")
            }, "javascript", "js", "jsx", "mjs", "cjs", "node", "typescript", "ts", "tsx");

            Add(new Profile
            {
                Name = "go", LineComments = slashes, CharLiterals = true,
                Delims = new[] { block, new Delim("`", "`", '\0', true), dq },
                Keywords = Words("break case chan const continue default defer else fallthrough false for func go goto if import interface iota map nil package range return select struct switch true type var"),
                Types = Words("any bool byte complex64 complex128 error float32 float64 int int8 int16 int32 int64 rune string uint uint8 uint16 uint32 uint64 uintptr")
            }, "go", "golang");

            Add(new Profile
            {
                Name = "rust", LineComments = slashes, CharLiterals = true,
                Delims = new[] { block, new Delim("\"", "\"", '\\', true) },
                Keywords = Words("as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait true type unsafe use where while"),
                Types = Words("bool char f32 f64 i8 i16 i32 i64 i128 isize str u8 u16 u32 u64 u128 usize String Vec Option Result Box")
            }, "rust", "rs");

            Add(new Profile
            {
                Name = "python", LineComments = new[] { "#" }, Decorators = true,
                Delims = new[] { triple, new Delim("'''", "'''", '\0', true), dq, sq },
                Keywords = Words("and as assert async await break case class continue def del elif else except False finally for from global if import in is lambda match None nonlocal not or pass raise return True try while with yield"),
                Types = Words("bool bytes dict float int list object set str tuple self cls")
            }, "python", "py", "python3");

            Add(new Profile
            {
                Name = "json", LineComments = slashes, Delims = new[] { block, dq },
                Keywords = Words("true false null")
            }, "json", "jsonc", "json5");

            Add(new Profile
            {
                Name = "css", Delims = new[] { block, dq, sq }, IdentifierExtra = "-",
                Keywords = Words("important inherit initial unset none auto")
            }, "css", "scss", "less");

            Add(new Profile
            {
                Name = "sql", LineComments = new[] { "--" },
                Delims = new[] { block, new Delim("'", "'", '\'', true), new Delim("\"", "\"", '"', false) },
                Keywords = Words("add all alter and any as asc begin between by case check column commit constraint create cross database default delete desc distinct drop else end exists foreign from full group having in index inner insert into is join key left like limit not null offset on or order outer primary references returning right rollback select set table then top transaction trigger union unique update values view when where with", ignoreCase: true),
                Types = Words("bigint binary bit blob boolean char date datetime decimal double float int integer numeric nvarchar real serial smallint text time timestamp uuid varchar", ignoreCase: true)
            }, "sql", "mysql", "postgresql", "postgres", "sqlite", "tsql");

            Add(new Profile
            {
                Name = "bash", LineComments = new[] { "#" }, Dollar = true, IdentifierExtra = "-",
                Delims = new[] { new Delim("\"", "\"", '\\', true), new Delim("'", "'", '\0', true) },
                Keywords = Words("case do done elif else esac export fi for function if in local readonly return select source then unset until while")
            }, "bash", "sh", "shell", "zsh");

            Add(new Profile
            {
                Name = "powershell", LineComments = new[] { "#" }, Dollar = true, IdentifierExtra = "-",
                Delims = new[]
                {
                    new Delim("<#", "#>", '\0', true, CodeTokenKind.Comment),
                    new Delim("@\"", "\"@", '\0', true), new Delim("@'", "'@", '\0', true),
                    new Delim("\"", "\"", '`', true), new Delim("'", "'", '\'', true)
                },
                Keywords = Words("begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in param process return switch throw trap try until using while", ignoreCase: true)
            }, "powershell", "ps1", "pwsh", "ps");

            Add(new Profile
            {
                Name = "yaml", LineComments = new[] { "#" },
                Delims = new[] { dq, new Delim("'", "'", '\'', false) },
                Keywords = Words("true false null yes no on off", ignoreCase: true)
            }, "yaml", "yml");

            Add(new Profile { Name = "markup", Family = Family.Markup }, "html", "htm", "xml", "xaml", "svg", "xhtml", "csproj");
            Add(new Profile { Name = "diff", Family = Family.Diff }, "diff", "patch");
            return map;
        }
    }

    /// <summary>Token colours (0xRRGGBB) for the light and dark code surfaces. High contrast uses the system text colour.</summary>
    public static class CodePalette
    {
        public static int? Rgb(CodeTokenKind kind, bool dark) => kind switch
        {
            CodeTokenKind.Keyword => dark ? 0x7CB7FF : 0x0033B3,
            CodeTokenKind.Type => dark ? 0x5FD0C4 : 0x00596F,
            CodeTokenKind.Function => dark ? 0xE6D27A : 0x6F4E00,
            CodeTokenKind.String => dark ? 0xE9A178 : 0x8A3B12,
            CodeTokenKind.Number => dark ? 0xC9A0FF : 0x6D2C91,
            CodeTokenKind.Comment => dark ? 0x8FB57A : 0x46622F,
            CodeTokenKind.Property => dark ? 0xF2A7CF : 0x7A1F5C,
            CodeTokenKind.Variable => dark ? 0x9CDCFE : 0x005080,
            CodeTokenKind.Meta => dark ? 0xB7C0C9 : 0x495967,
            CodeTokenKind.Inserted => dark ? 0x7FD68A : 0x12622B,
            CodeTokenKind.Deleted => dark ? 0xFF9A8F : 0xA1261B,
            _ => null
        };
    }
}
