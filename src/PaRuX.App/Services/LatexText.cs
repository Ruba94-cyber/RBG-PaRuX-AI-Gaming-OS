using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PaRuX.Services
{
    /// <summary>Finds LaTeX spans in one line of chat text without mistaking prices or shell variables for math.</summary>
    public static class MathSpan
    {
        public const int MaxLength = 4_000;

        /// <summary>
        /// True when a math span (<c>$..$</c>, <c>$$..$$</c>, <c>\(..\)</c>, <c>\[..\]</c>) starts at
        /// <paramref name="index"/>; <paramref name="end"/> is the position after it.
        /// </summary>
        public static bool TryRead(string text, int index, out int end, out string latex)
        {
            end = index;
            latex = string.Empty;
            if (index < 0 || index + 1 >= text.Length) return false;
            if (index > 0 && text[index - 1] == '\\') return false;

            char c = text[index];
            char next = text[index + 1];
            if (c == '\\')
            {
                if (next != '(' && next != '[') return false;
                if (!Delimited(text, index, 2, next == '(' ? "\\)" : "\\]", out end, out latex)) return false;
                if (!IsCitation(latex)) return true;
                end = index;
                latex = string.Empty;
                return false;
            }
            if (c != '$') return false;
            if (index > 0 && text[index - 1] == '$') return false;
            if (next == '$') return Delimited(text, index, 2, "$$", out end, out latex);

            // Single dollar (pandoc rules, tightened): no space just inside, not glued to a word outside.
            if (char.IsWhiteSpace(next)) return false;
            if (index > 0 && char.IsLetterOrDigit(text[index - 1])) return false;
            int limit = Math.Min(text.Length, index + MaxLength);
            for (int i = index + 1; i < limit; i++)
            {
                char x = text[i];
                if (x == '\\') { i++; continue; }
                if (x == '`' || x == '\n') return false;
                if (x != '$') continue;
                // The first unescaped dollar either closes the span or there is no span at all.
                if (char.IsWhiteSpace(text[i - 1])) return false;
                if (i + 1 < text.Length && (char.IsLetterOrDigit(text[i + 1]) || text[i + 1] == '$')) return false;
                latex = text.Substring(index + 1, i - index - 1);
                end = i + 1;
                return true;
            }
            return false;
        }

        /// <summary>Escaped brackets around only numbers ("[1]", "[2, 4-6]") are a citation or plain text, not math.</summary>
        public static bool IsCitation(string body) =>
            body.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || c is ',' or '-' or '\u2013');

        private static bool Delimited(string text, int index, int open, string close, out int end, out string latex)
        {
            end = index;
            latex = string.Empty;
            int from = index + open;
            int count = Math.Min(text.Length - from, MaxLength);
            int found = count > 0 ? text.IndexOf(close, from, count, StringComparison.Ordinal) : -1;
            if (found <= from) return false;
            string body = text.Substring(from, found - from);
            if (body.Trim().Length == 0 || body.Contains('`')) return false;
            latex = body;
            end = found + close.Length;
            return true;
        }
    }

    /// <summary>
    /// Converts the common subset of LaTeX math to readable Unicode text. Anything it does not understand makes the
    /// whole conversion fail, so the caller shows the original source instead of a wrong formula.
    /// </summary>
    public static class LatexText
    {
        /// <summary>
        /// <paramref name="display"/> allows matrices, cases and aligned rows to span several lines (for a monospace
        /// font); otherwise the result is a single line.
        /// </summary>
        public static bool TryConvert(string latex, bool display, out string text)
        {
            text = string.Empty;
            if (string.IsNullOrWhiteSpace(latex) || latex.Length > MathSpan.MaxLength) return false;
            try
            {
                var parser = new Parser(latex, display);
                string line = parser.Sequence(tight: false, depth: 0).Trim();
                if (!parser.AtEnd) return false;
                text = parser.Compose(line);
                return text.Length > 0;
            }
            catch (Unsupported)
            {
                return false;
            }
        }

        private sealed class Unsupported : Exception { }

        private static Dictionary<string, string> Table(string pairs)
        {
            string[] parts = pairs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i + 1 < parts.Length; i += 2) map[parts[i]] = parts[i + 1];
            return map;
        }

        private static readonly Dictionary<string, string> Symbols = Table(
            "alpha α beta β gamma γ delta δ epsilon ϵ varepsilon ε zeta ζ eta η theta θ vartheta ϑ iota ι kappa κ lambda λ mu μ nu ν xi ξ " +
            "pi π varpi ϖ rho ρ varrho ϱ sigma σ varsigma ς tau τ upsilon υ phi ϕ varphi φ chi χ psi ψ omega ω " +
            "Gamma Γ Delta Δ Theta Θ Lambda Λ Xi Ξ Pi Π Sigma Σ Upsilon Υ Phi Φ Psi Ψ Omega Ω " +
            "infty ∞ partial ∂ nabla ∇ forall ∀ exists ∃ emptyset ∅ varnothing ∅ ell ℓ hbar ℏ Re ℜ Im ℑ aleph ℵ angle ∠ " +
            "neg ¬ lnot ¬ prime ′ circ ∘ degree ° dots … ldots … cdots ⋯ vdots ⋮ ddots ⋱ top ⊤ bot ⊥ triangle △ " +
            "langle ⟨ rangle ⟩ lfloor ⌊ rfloor ⌋ lceil ⌈ rceil ⌉ lbrace { rbrace } vert | mid | Vert ‖ backslash \\");

        /// <summary>Binary operators and relations: spaced like TeX does, except inside sub/superscripts.</summary>
        private static readonly Dictionary<string, string> Operators = Table(
            "pm ± mp ∓ times × div ÷ cdot · ast ∗ star ⋆ bullet • oplus ⊕ otimes ⊗ cup ∪ cap ∩ setminus ∖ wedge ∧ land ∧ vee ∨ lor ∨ " +
            "le ≤ leq ≤ ge ≥ geq ≥ ne ≠ neq ≠ approx ≈ equiv ≡ sim ∼ simeq ≃ cong ≅ propto ∝ ll ≪ gg ≫ " +
            "in ∈ notin ∉ ni ∋ subset ⊂ subseteq ⊆ supset ⊃ supseteq ⊇ perp ⊥ parallel ∥ " +
            "to → rightarrow → leftarrow ← gets ← leftrightarrow ↔ Rightarrow ⇒ Leftarrow ⇐ Leftrightarrow ⇔ implies ⟹ iff ⟺ mapsto ↦ " +
            "longrightarrow ⟶ uparrow ↑ downarrow ↓");

        private static readonly Dictionary<string, string> BigOperators = Table(
            "sum ∑ prod ∏ coprod ∐ int ∫ iint ∬ iiint ∭ oint ∮ bigcup ⋃ bigcap ⋂");

        private static readonly HashSet<string> Functions = new(
            ("sin cos tan cot sec csc arcsin arccos arctan sinh cosh tanh log ln lg exp lim limsup liminf max min sup inf " +
             "det dim ker gcd deg arg Pr").Split(' '), StringComparer.Ordinal);

        private static readonly Dictionary<string, string> Accents = Table(
            "hat \u0302 widehat \u0302 bar \u0304 overline \u0305 vec \u20D7 dot \u0307 ddot \u0308 tilde \u0303 widetilde \u0303");

        private static readonly Dictionary<char, char> Superscripts = Zip(
            "0123456789+−=()abcdefghijklmnoprstuvwxyzT′", "⁰¹²³⁴⁵⁶⁷⁸⁹⁺⁻⁼⁽⁾ᵃᵇᶜᵈᵉᶠᵍʰⁱʲᵏˡᵐⁿᵒᵖʳˢᵗᵘᵛʷˣʸᶻᵀ′");

        private static readonly Dictionary<char, char> Subscripts = Zip(
            "0123456789+−=()aehijklmnoprstuvx", "₀₁₂₃₄₅₆₇₈₉₊₋₌₍₎ₐₑₕᵢⱼₖₗₘₙₒₚᵣₛₜᵤᵥₓ");

        private static Dictionary<char, char> Zip(string from, string to)
        {
            var map = new Dictionary<char, char>();
            for (int i = 0; i < from.Length; i++) map[from[i]] = to[i];
            return map;
        }

        private sealed record Box(string Left, string Middle, string Right, List<List<string>> Rows, string Gap);

        private sealed class Parser
        {
            private const int MaxDepth = 24;
            private const char BoxMark = '\u0001';

            private readonly string _s;
            private readonly bool _display;
            private readonly List<Box> _boxes = new();
            private int _i;

            public Parser(string source, bool display)
            {
                _s = source;
                _display = display;
                if (source.IndexOf(BoxMark) >= 0) throw new Unsupported();
            }

            public bool AtEnd => _i >= _s.Length;

            /// <summary>Parses until the end, a closing brace, a cell separator, a row separator or \end.</summary>
            public string Sequence(bool tight, int depth)
            {
                if (depth > MaxDepth) throw new Unsupported();
                var output = new StringBuilder();
                int fraction = -1;          // start of the last a/b, parenthesised if something is glued after it
                bool spaceBeforeNext = false;

                void Append(string piece, bool isFraction = false)
                {
                    if (piece.Length == 0) return;
                    if (fraction >= 0)
                    {
                        if (" )]},.;".IndexOf(piece[0]) < 0)
                        {
                            output.Insert(fraction, '(');
                            output.Append(')');
                        }
                        fraction = -1;
                    }
                    if (spaceBeforeNext && output.Length > 0 && output[^1] != ' ' && " ([)]},".IndexOf(piece[0]) < 0)
                        output.Append(' ');
                    spaceBeforeNext = false;
                    if (isFraction)
                    {
                        if (output.Length > 0 && " ([{".IndexOf(output[^1]) < 0) piece = "(" + piece + ")";
                        else fraction = output.Length;
                    }
                    output.Append(piece);
                }

                void Operator(string symbol)
                {
                    spaceBeforeNext = false;
                    fraction = -1;
                    int last = output.Length - 1;
                    while (last >= 0 && output[last] == ' ') last--;
                    bool unary = last < 0 || "([{,=<>+−±×·≤≥≠≈→".IndexOf(output[last]) >= 0;
                    if (tight || (unary && (symbol == "+" || symbol == "−" || symbol == "±" || symbol == "∓")))
                    {
                        output.Append(symbol);
                        return;
                    }
                    if (output.Length > 0 && output[^1] != ' ') output.Append(' ');
                    output.Append(symbol).Append(' ');
                }

                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == '}' || c == '&') break;
                    if (c == '\\' && (Peek("\\\\") || PeekCommand("end"))) break;
                    if (char.IsWhiteSpace(c)) { _i++; continue; }

                    string atom;
                    bool isFraction = false;
                    bool spaceAfter = false;

                    if (c == '\\')
                    {
                        _i++;
                        string name = CommandName();
                        if (Operators.TryGetValue(name, out string? op))
                        {
                            string scripted = op + Scripts(depth);
                            Operator(scripted);
                            continue;
                        }
                        atom = Command(name, tight, depth, out isFraction, out spaceAfter);
                    }
                    else if (c == '{') atom = Group(tight, depth);
                    else if (c == '^' || c == '_' || c == '\'') atom = string.Empty;
                    else if (c == '=' || c == '<' || c == '>' || c == '+' || c == '-')
                    {
                        _i++;
                        Operator(c == '-' ? "−" : c.ToString());
                        continue;
                    }
                    else if (c == ',' || c == ';')
                    {
                        _i++;
                        Append(c.ToString());
                        spaceBeforeNext = !tight;
                        if (spaceBeforeNext && _i < _s.Length) { output.Append(' '); spaceBeforeNext = false; }
                        continue;
                    }
                    else if (c == '~') { _i++; Append(" "); continue; }
                    else if (c == '#' || c == '%' || c == '$' || char.IsControl(c)) throw new Unsupported();
                    else
                    {
                        int length = char.IsHighSurrogate(c) && _i + 1 < _s.Length ? 2 : 1;
                        atom = _s.Substring(_i, length);
                        _i += length;
                    }

                    string scripts = Scripts(depth);
                    if (scripts.Length > 0 && isFraction)
                    {
                        atom = "(" + atom + ")";
                        isFraction = false;
                    }
                    Append(atom + scripts, isFraction);
                    if (spaceAfter) spaceBeforeNext = true;
                }
                return output.ToString().TrimEnd();
            }

            private bool Peek(string value) =>
                _i + value.Length <= _s.Length && string.CompareOrdinal(_s, _i, value, 0, value.Length) == 0;

            private bool PeekCommand(string name)
            {
                int after = _i + 1 + name.Length;
                return Peek("\\" + name) && (after >= _s.Length || !char.IsAsciiLetter(_s[after]));
            }

            private string CommandName()
            {
                if (_i >= _s.Length) throw new Unsupported();
                int start = _i;
                while (_i < _s.Length && char.IsAsciiLetter(_s[_i])) _i++;
                if (_i == start) _i++;
                return _s.Substring(start, _i - start);
            }

            private void SkipSpace()
            {
                while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
            }

            private string Group(bool tight, int depth)
            {
                _i++; // {
                string inner = Sequence(tight, depth + 1);
                if (_i >= _s.Length || _s[_i] != '}') throw new Unsupported();
                _i++;
                return inner;
            }

            /// <summary>One argument: a braced group, a command, or a single character.</summary>
            private string Argument(bool tight, int depth)
            {
                if (depth > MaxDepth) throw new Unsupported();
                SkipSpace();
                if (_i >= _s.Length) throw new Unsupported();
                char c = _s[_i];
                if (c == '{') return Group(tight, depth).Trim();
                if (c == '\\')
                {
                    _i++;
                    string name = CommandName();
                    if (Operators.TryGetValue(name, out string? op)) return op;
                    return Command(name, tight, depth + 1, out _, out _);
                }
                if (c == '}' || c == '&' || c == '^' || c == '_') throw new Unsupported();
                _i++;
                return c == '-' ? "−" : c.ToString();
            }

            private string Scripts(int depth)
            {
                string sub = string.Empty, sup = string.Empty, primes = string.Empty;
                while (true)
                {
                    int mark = _i;
                    SkipSpace();
                    if (_i < _s.Length && _s[_i] == '\'') { _i++; primes += "′"; continue; }
                    if (_i < _s.Length && _s[_i] == '_' && sub.Length == 0) { _i++; sub = Argument(tight: true, depth + 1); continue; }
                    if (_i < _s.Length && _s[_i] == '^' && sup.Length == 0) { _i++; sup = Argument(tight: true, depth + 1); continue; }
                    if (_i < _s.Length && (_s[_i] == '_' || _s[_i] == '^')) throw new Unsupported();
                    _i = mark;
                    break;
                }
                var result = new StringBuilder(primes);
                if (sub.Length > 0) result.Append(Script(sub, Subscripts, '_'));
                if (sup == "∘") result.Append('°');
                else if (sup == "′") result.Append('′');
                else if (sup.Length > 0) result.Append(Script(sup, Superscripts, '^'));
                return result.ToString();
            }

            private static string Script(string value, Dictionary<char, char> map, char marker)
            {
                if (value.All(map.ContainsKey)) return new string(value.Select(ch => map[ch]).ToArray());
                return new StringInfo(value).LengthInTextElements == 1 ? marker + value : marker + "(" + value + ")";
            }

            /// <summary>Parenthesises anything that would be ambiguous as an operand of / or √.</summary>
            private static string Operand(string value)
            {
                if (value.Length == 0) throw new Unsupported();
                bool atomic = new StringInfo(value).LengthInTextElements == 1
                    || value.All(char.IsDigit)
                    || value.Skip(1).All(ch => Superscripts.ContainsValue(ch) || Subscripts.ContainsValue(ch));
                return atomic ? value : "(" + value + ")";
            }

            private string Command(string name, bool tight, int depth, out bool isFraction, out bool spaceAfter)
            {
                isFraction = false;
                spaceAfter = false;
                if (depth > MaxDepth) throw new Unsupported();

                if (Symbols.TryGetValue(name, out string? symbol)) return symbol;
                if (BigOperators.TryGetValue(name, out string? big)) { spaceAfter = !tight; return big; }
                if (Functions.Contains(name)) { spaceAfter = !tight; return name; }
                if (Accents.TryGetValue(name, out string? accent))
                {
                    string value = Argument(tight, depth + 1);
                    if (new StringInfo(value).LengthInTextElements != 1) throw new Unsupported();
                    return value + accent;
                }

                switch (name)
                {
                    case "frac":
                    case "dfrac":
                    case "tfrac":
                    {
                        string top = Argument(tight, depth + 1);
                        string bottom = Argument(tight, depth + 1);
                        isFraction = true;
                        return Operand(top) + "/" + Operand(bottom);
                    }
                    case "binom":
                    {
                        string n = Argument(tight, depth + 1);
                        string k = Argument(tight, depth + 1);
                        return "C(" + n + ", " + k + ")";
                    }
                    case "sqrt":
                    {
                        SkipSpace();
                        string degree = string.Empty;
                        if (_i < _s.Length && _s[_i] == '[')
                        {
                            int close = _s.IndexOf(']', _i + 1);
                            if (close < 0) throw new Unsupported();
                            degree = _s.Substring(_i + 1, close - _i - 1).Trim();
                            _i = close + 1;
                        }
                        string radicand = Operand(Argument(tight, depth + 1));
                        if (degree.Length == 0 || degree == "2") return "√" + radicand;
                        if (degree == "3") return "∛" + radicand;
                        if (degree == "4") return "∜" + radicand;
                        if (!degree.All(Superscripts.ContainsKey)) throw new Unsupported();
                        return Script(degree, Superscripts, '^') + "√" + radicand;
                    }
                    case "text":
                    case "textrm":
                    case "textit":
                    case "textbf":
                    case "mbox":
                        return RawText();
                    case "mathrm":
                    case "mathbf":
                    case "mathit":
                    case "mathsf":
                    case "mathtt":
                    case "mathcal":
                    case "boldsymbol":
                        return Argument(tight, depth + 1);
                    case "operatorname":
                        spaceAfter = !tight;
                        return RawText();
                    case "mathbb":
                        return Argument(tight, depth + 1) switch
                        {
                            "R" => "ℝ", "N" => "ℕ", "Z" => "ℤ", "Q" => "ℚ", "C" => "ℂ", "P" => "ℙ", "H" => "ℍ",
                            "E" => "𝔼", "F" => "𝔽",
                            _ => throw new Unsupported()
                        };
                    case "left":
                    case "right":
                    case "big":
                    case "Big":
                    case "bigg":
                    case "Bigg":
                    case "bigl":
                    case "bigr":
                    case "Bigl":
                    case "Bigr":
                        // The delimiter itself is parsed next; only the invisible "." needs consuming.
                        SkipSpace();
                        if (_i < _s.Length && _s[_i] == '.') _i++;
                        return string.Empty;
                    case "limits":
                    case "nolimits":
                    case "displaystyle":
                    case "textstyle":
                    case "!":
                        return string.Empty;
                    case ",":
                    case ":":
                    case ";":
                    case " ":
                        return " ";
                    case "quad": return "  ";
                    case "qquad": return "    ";
                    case "{":
                    case "}":
                    case "%":
                    case "$":
                    case "_":
                    case "&":
                    case "#":
                        return name;
                    case "|": return "‖";
                    case "bmod":
                    case "mod":
                        spaceAfter = true;
                        return " mod";
                    case "begin":
                        return Environment(tight, depth + 1);
                    default:
                        throw new Unsupported();
                }
            }

            private string RawText()
            {
                SkipSpace();
                if (_i >= _s.Length || _s[_i] != '{') throw new Unsupported();
                int close = _s.IndexOf('}', _i + 1);
                if (close < 0) throw new Unsupported();
                string value = _s.Substring(_i + 1, close - _i - 1);
                if (value.IndexOfAny(new[] { '\\', '{', '$' }) >= 0) throw new Unsupported();
                _i = close + 1;
                return value;
            }

            private string Environment(bool tight, int depth)
            {
                string name = RawText();
                (string left, string middle, string right, string gap) = name switch
                {
                    "matrix" => ("", "", "", "  "),
                    "pmatrix" => ("⎛⎜⎝", "", "⎞⎟⎠", "  "),
                    "bmatrix" => ("⎡⎢⎣", "", "⎤⎥⎦", "  "),
                    "Bmatrix" => ("⎧⎪⎩", "⎨", "⎫⎪⎭", "  "),
                    "vmatrix" => ("│││", "", "│││", "  "),
                    "Vmatrix" => ("‖‖‖", "", "‖‖‖", "  "),
                    "cases" => ("⎧⎪⎩", "⎨", "", "  "),
                    "aligned" or "align" or "align*" or "split" or "gathered" or "equation" or "equation*" => ("", "", "", ""),
                    _ => throw new Unsupported()
                };
                bool aligned = gap.Length == 0;

                var rows = new List<List<string>> { new() };
                while (true)
                {
                    string cell = Sequence(tight, depth + 1).Trim();
                    if (cell.IndexOf(BoxMark) >= 0) throw new Unsupported();   // no nested multi-line blocks
                    rows[^1].Add(cell);
                    if (_i >= _s.Length) throw new Unsupported();
                    if (_s[_i] == '&') { _i++; continue; }
                    if (Peek("\\\\")) { _i += 2; rows.Add(new List<string>()); continue; }
                    if (PeekCommand("end"))
                    {
                        _i += 4;
                        if (RawText() != name) throw new Unsupported();
                        break;
                    }
                    throw new Unsupported();
                }
                if (rows.Count > 1 && rows[^1].All(cell => cell.Length == 0)) rows.RemoveAt(rows.Count - 1);
                if (rows.Count > 40 || rows.Any(r => r.Count > 20)) throw new Unsupported();

                // In aligned rows "&" only marks the alignment point: join the halves with the operator spaced.
                if (aligned)
                    rows = rows.Select(r => new List<string> { JoinAligned(r) }).ToList();

                if (_display && !tight)
                {
                    _boxes.Add(new Box(left, middle, right, rows, gap));
                    return BoxMark.ToString() + (char)(0xE000 + _boxes.Count - 1);
                }

                string body = string.Join("; ", rows.Select(r => string.Join(", ", r)));
                return name switch
                {
                    "pmatrix" => "(" + body + ")",
                    "bmatrix" or "matrix" => "[" + body + "]",
                    "Bmatrix" or "cases" => "{" + body + "}",
                    "vmatrix" => "|" + body + "|",
                    "Vmatrix" => "‖" + body + "‖",
                    _ => body
                };
            }

            private static string JoinAligned(List<string> cells)
            {
                var joined = new StringBuilder();
                foreach (string cell in cells)
                {
                    if (cell.Length == 0) continue;
                    if (joined.Length > 0) joined.Append(' ');
                    joined.Append(cell);
                }
                return joined.ToString();
            }

            private static int Width(string value) => new StringInfo(value).LengthInTextElements;

            /// <summary>Lays the multi-line blocks out beside the surrounding text, which sits on the middle line.</summary>
            public string Compose(string line)
            {
                if (_boxes.Count == 0) return line;
                var parts = new List<(List<string>? Block, string Text)>();
                int start = 0;
                for (int i = 0; i < line.Length; i++)
                {
                    if (line[i] != BoxMark) continue;
                    if (i > start) parts.Add((null, line.Substring(start, i - start)));
                    parts.Add((Render(_boxes[line[i + 1] - 0xE000]), string.Empty));
                    i++;
                    start = i + 1;
                }
                if (start < line.Length) parts.Add((null, line.Substring(start)));

                int height = parts.Max(p => p.Block?.Count ?? 1);
                var rows = new StringBuilder[height];
                for (int r = 0; r < height; r++) rows[r] = new StringBuilder();
                foreach ((List<string>? block, string value) in parts)
                {
                    int width = block != null ? block.Max(Width) : Width(value);
                    int top = (height - (block?.Count ?? 1)) / 2;
                    for (int r = 0; r < height; r++)
                    {
                        string piece = r >= top && r < top + (block?.Count ?? 1) ? block?[r - top] ?? value : string.Empty;
                        rows[r].Append(piece).Append(' ', width - Width(piece));
                    }
                }
                return string.Join("\n", rows.Select(r => r.ToString().TrimEnd()));
            }

            private static List<string> Render(Box box)
            {
                int columns = box.Rows.Max(r => r.Count);
                var widths = new int[columns];
                foreach (List<string> row in box.Rows)
                    for (int c = 0; c < row.Count; c++) widths[c] = Math.Max(widths[c], Width(row[c]));

                var lines = new List<string>();
                for (int r = 0; r < box.Rows.Count; r++)
                {
                    var text = new StringBuilder();
                    for (int c = 0; c < columns; c++)
                    {
                        string cell = c < box.Rows[r].Count ? box.Rows[r][c] : string.Empty;
                        if (c > 0) text.Append(box.Gap);
                        text.Append(cell).Append(' ', widths[c] - Width(cell));
                    }
                    // Bracket pieces are stored as top, extension, bottom.
                    int piece = r == 0 ? 0 : r == box.Rows.Count - 1 ? 2 : 1;
                    bool middle = box.Middle.Length > 0 && box.Rows.Count > 2 && r == box.Rows.Count / 2;
                    string left = box.Left.Length == 0 ? string.Empty
                        : box.Rows.Count == 1 ? Single(box.Left, "([{│‖") : middle ? box.Middle : box.Left[piece].ToString();
                    string right = box.Right.Length == 0 ? string.Empty
                        : box.Rows.Count == 1 ? Single(box.Right, ")]}│‖") : box.Right[piece].ToString();
                    lines.Add(left + text + right);
                }
                return lines;
            }

            private static string Single(string pieces, string flat) => pieces[0] switch
            {
                '⎛' or '⎞' => flat[0].ToString(),
                '⎡' or '⎤' => flat[1].ToString(),
                '⎧' or '⎫' => flat[2].ToString(),
                '│' => flat[3].ToString(),
                _ => flat[4].ToString()
            };
        }
    }
}
