using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace PaRuX.Server.Knowledge;

// ------------------------------------------------------------------------------------------------------------------ Markdown
internal sealed class MarkdownExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".md", ".markdown", ".mdx", ".mkd");

    internal const string PriorName = "markdown";
    internal const string CurrentName = "markdown-setext-v2";
    public override string Name => CurrentName;
    protected override IReadOnlySet<string> Extensions => Exts;
    internal static bool IsPath(string path) => Exts.Contains(Path.GetExtension(path));

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        TextReader? reader = sink.Open(stream);
        if (reader == null) return;
        var lines = new LineReader(reader, sink.Limits.SegmentCharacters);
        var stack = new HeadingStack();
        char fenceChar = '`';
        long fenceLength = 0;
        FragmentedFence? fragmentedFence = null;
        string? setextCandidate = null;
        bool atParagraphStart = true;
        bool opaqueMarkupSeen = false;
        string? pending = lines.ReadLine(out bool starts, out bool ends);

        List<(string Text, bool Starts, bool Ends)>? replay = null;
        int replayIndex = 0;
        if (starts && ends && pending?.Trim() == "---")
        {
            var front = new List<(string Text, bool Starts, bool Ends)>();
            string? line;
            bool closed = false;
            while ((line = lines.ReadLine(out bool frontStarts, out bool frontEnds)) != null)
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (frontStarts && frontEnds && line.Trim() is ("---" or "..."))
                {
                    closed = true;
                    break;
                }
                front.Add((line, frontStarts, frontEnds));
                if (front.Count > 500) break;
            }
            if (closed)
            {
                sink.Section("front matter");
                foreach (var fragment in front)
                    if (!string.IsNullOrWhiteSpace(fragment.Text)) sink.Line(fragment.Text);
                pending = lines.ReadLine(out starts, out ends);
            }
            else
            {
                // A leading horizontal rule is not front matter without a confirmed
                // close. Replay bounded lookahead through the same Markdown parser.
                replay = front;
            }
        }

        string? ReadNext(out bool startsLine, out bool endsLine)
        {
            if (replay is not null && replayIndex < replay.Count)
            {
                var fragment = replay[replayIndex++];
                startsLine = fragment.Starts;
                endsLine = fragment.Ends;
                return fragment.Text;
            }
            return lines.ReadLine(out startsLine, out endsLine);
        }

        for (string? line = pending; line != null && !sink.Exhausted; line = ReadNext(out starts, out ends))
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (setextCandidate is { } candidate)
            {
                setextCandidate = null;
                if (starts && ends && TryReadSetextUnderline(line, out int headingLevel))
                {
                    sink.Section(stack.Push(headingLevel, candidate));
                    sink.Line(candidate);
                    atParagraphStart = true;
                    continue;
                }
                sink.Line(candidate);
                if (sink.Exhausted) break;
            }

            // This lightweight extractor does not identify the end of every
            // CommonMark HTML block (some span blank lines). Once it could
            // have entered one, decline optional Setext evidence rather than
            // guessing its boundary. In-fence examples do not affect this.
            if (fenceLength == 0 && starts && line.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
                opaqueMarkupSeen = true;

            if (!starts || !ends)
            {
                // Recognize an oversized delimiter by streaming its run width and
                // suffix properties. Never concatenate its pieces or adopt a
                // standalone heading/fence from a continuation fragment.
                atParagraphStart = false;
                if (starts)
                {
                    int marker = FenceMarkerStart(line);
                    fragmentedFence = marker < 0 ? null : new FragmentedFence(line[marker]);
                    fragmentedFence?.Observe(line.AsSpan(marker));
                }
                else
                    fragmentedFence?.Observe(line.AsSpan());

                if (fenceLength != 0 || !string.IsNullOrWhiteSpace(line)) sink.Line(line);
                if (ends && fragmentedFence is { } delimiter)
                {
                    if (fenceLength != 0)
                    {
                        if (delimiter.Mark == fenceChar && delimiter.Length >= fenceLength && delimiter.OnlyHorizontalSpace)
                            CloseFence();
                    }
                    else if (delimiter.Length >= 3 && delimiter.ValidInfo)
                    {
                        // Only the width and validity were witnessed; do not
                        // invent a language label from the oversized info text.
                        OpenFence(delimiter.Mark, delimiter.Length, "code");
                    }
                    fragmentedFence = null;
                }
                continue;
            }

            var (mark, length, suffix) = ReadFence(line);
            if (fenceLength != 0)
            {
                sink.Line(line);
                if (mark == fenceChar && length >= fenceLength
                    && suffix.All(c => c is ' ' or '\t'))
                    CloseFence();
                continue;
            }
            if (length >= 3 && (mark != '`' || !suffix.Contains('`')))
            {
                string lang = suffix.Trim();
                int space = lang.IndexOf(' ');
                if (space > 0) lang = lang[..space];
                OpenFence(mark, length, lang.Length > 0 ? "code (" + lang + ")" : "code");
                sink.Line(line);
                continue;
            }
            if (TryReadAtxHeading(line, out int level, out string? title))
            {
                sink.Section(stack.Push(level, title!));
                sink.Line(title!);
                atParagraphStart = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                atParagraphStart = true;
                continue;
            }
            if (atParagraphStart && !opaqueMarkupSeen && IsPlainSetextTitle(line))
            {
                // Buffer one bounded, complete physical line only. A second
                // paragraph line does not become a new heading candidate.
                setextCandidate = line.TrimEnd(' ', '\t');
                atParagraphStart = false;
                continue;
            }
            sink.Line(line);
            atParagraphStart = IsThematicBreak(line);
        }
        if (setextCandidate is { } last && !sink.Exhausted) sink.Line(last);

        void OpenFence(char mark, long length, string label)
        {
            fenceChar = mark;
            fenceLength = length;
            sink.Section(stack.Path == null ? label : stack.Path + " > " + label);
        }

        void CloseFence()
        {
            fenceLength = 0;
            atParagraphStart = true;
            sink.Section(stack.Path);
        }
    }

    private static bool IsPlainSetextTitle(string line)
    {
        if (line.Length is < 1 or > 240 || !char.IsLetter(line[0])) return false;
        // An unindented, letter-led ordinary paragraph is a deliberately
        // narrow subset; no list markers, inline HTML or container syntax.
        foreach (char character in line)
            if (character is '<' or '>' or '\\' || char.IsControl(character) && character != '\t') return false;
        return true;
    }

    private static bool TryReadSetextUnderline(string line, out int level)
    {
        level = 0;
        ReadOnlySpan<char> marker = UnindentedMarker(line);
        if (marker.IsEmpty || marker[0] is not ('=' or '-')) return false;
        char first = marker[0];
        foreach (char character in marker)
            if (character != first) return false;
        level = first == '=' ? 1 : 2;
        return true;
    }

    private static bool IsThematicBreak(string line)
    {
        ReadOnlySpan<char> marker = UnindentedMarker(line);
        if (marker.Length < 3 || marker[0] is not ('-' or '*' or '_')) return false;
        int count = 0;
        foreach (char character in marker)
        {
            if (character == marker[0]) count++;
            else if (character is not (' ' or '\t')) return false;
        }
        return count >= 3;
    }

    private static ReadOnlySpan<char> UnindentedMarker(string line)
    {
        int start = 0;
        while (start < line.Length && start < 4 && line[start] == ' ') start++;
        return start == 4 ? default : line.AsSpan(start).TrimEnd(" \t");
    }

    private static bool TryReadAtxHeading(string line, out int level, out string? title)
    {
        title = null;
        int offset = 0;
        while (offset < line.Length && offset < 4 && line[offset] == ' ') offset++;
        int first = offset;
        while (offset < line.Length && line[offset] == '#') offset++;
        level = offset - first;
        if (first > 3 || level is < 1 or > 6 || offset >= line.Length || line[offset] is not (' ' or '\t'))
            return false;

        ReadOnlySpan<char> content = line.AsSpan(offset).TrimEnd(" \t");
        int close = content.Length;
        while (close > 0 && content[close - 1] == '#') close--;
        // A trailing hash run is a closing delimiter only when separated by horizontal
        // whitespace. Treat C# and Issue #42# as authored text in passage citations.
        if (close < content.Length && close > 0 && content[close - 1] is ' ' or '\t')
            content = content[..close];
        content = content.Trim(" \t");
        if (content.IsEmpty) return false;
        title = content.ToString();
        return true;
    }

    private sealed class FragmentedFence(char mark)
    {
        private bool _readingRun = true;
        internal char Mark => mark;
        internal long Length { get; private set; }
        internal bool OnlyHorizontalSpace { get; private set; } = true;
        internal bool ValidInfo { get; private set; } = true;

        internal void Observe(ReadOnlySpan<char> fragment)
        {
            int after = 0;
            if (_readingRun)
            {
                while (after < fragment.Length && fragment[after] == mark) after++;
                Length += after;
                if (after == fragment.Length) return;
                _readingRun = false;
            }
            foreach (char character in fragment[after..])
            {
                if (character is not (' ' or '\t')) OnlyHorizontalSpace = false;
                if (mark == '`' && character == '`') ValidInfo = false;
            }
        }
    }

    private static int FenceMarkerStart(string line)
    {
        int start = 0;
        while (start < line.Length && start < 4 && line[start] == ' ') start++;
        return start <= 3 && start < line.Length && (line[start] is '`' or '~') ? start : -1;
    }

    private static (char Mark, int Length, string Suffix) ReadFence(string line)
    {
        int start = FenceMarkerStart(line);
        if (start < 0) return ('\0', 0, string.Empty);
        char mark = line[start];
        int end = start + 1;
        while (end < line.Length && line[end] == mark) end++;
        return end - start >= 3 ? (mark, end - start, line[end..]) : ('\0', 0, string.Empty);
    }
}

// ------------------------------------------------------------------------------------------------------------------ HTML / XHTML
internal sealed class HtmlExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".html", ".htm", ".xhtml", ".xht");
    private static readonly HashSet<string> Raw = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "template", "svg", "math" };
    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "li", "ul", "ol", "tr", "table", "section", "article", "header", "footer", "blockquote", "pre", "dd", "dt",
        "dl", "form", "hr", "tbody", "thead", "tfoot", "figure", "figcaption", "caption", "nav", "aside", "main", "address", "body", "html"
    };
    private static readonly Regex Spaces = new(@"[ \t\r\n\u00a0]+", RegexOptions.Compiled);

    internal const string PriorName = "html";
    internal const string CurrentName = "html-raw-boundary-v2";
    public override string Name => CurrentName;
    protected override IReadOnlySet<string> Extensions => Exts;

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        TextReader? reader = sink.Open(stream);
        if (reader != null) ReadHtml(reader, sink, null);
    }

    /// <summary>Streaming tag stripper: scripts/styles/comments are dropped, headings become the section path, table cells are joined by " | ".</summary>
    internal static void ReadHtml(TextReader r, ExtractionSink sink, string? baseHeading)
    {
        var stack = new HeadingStack();
        var cur = new StringBuilder();
        int headingLevel = 0, counter = 0;
        sink.Section(baseHeading);

        string Join(string path) => baseHeading == null ? path : baseHeading + " > " + path;
        string Clean() => Spaces.Replace(WebUtility.HtmlDecode(cur.ToString()), " ").Trim().TrimEnd('|').TrimEnd();

        void EmitLine()
        {
            string t = Clean();
            cur.Clear();
            if (t.Length > 0) sink.Line(t);
        }

        void EndHeading(int level)
        {
            string t = Clean();
            cur.Clear();
            headingLevel = 0;
            if (t.Length == 0) return;
            sink.Section(Join(stack.Push(level, t)));
            sink.Line(t);
        }

        int c;
        while ((c = r.Read()) >= 0)
        {
            if ((++counter & 0x1FFF) == 0) sink.Ct.ThrowIfCancellationRequested();
            if (sink.Exhausted) return;
            if (c != '<') { cur.Append((char)c); if (cur.Length > sink.Limits.SegmentCharacters && headingLevel == 0) EmitLine(); continue; }

            int next = r.Peek();
            if (next == '!')
            {
                r.Read();
                if (r.Peek() == '-')
                {
                    // comment: skip to "-->"
                    int dashes = 0;
                    while ((c = r.Read()) >= 0)
                    {
                        if (c == '-') dashes++;
                        else if (c == '>' && dashes >= 2) break;
                        else dashes = 0;
                    }
                }
                else while ((c = r.Read()) >= 0 && c != '>') { }
                continue;
            }
            if (next == '?') { while ((c = r.Read()) >= 0 && c != '>') { } continue; }
            if (next < 0 || !(char.IsLetter((char)next) || next == '/')) { cur.Append('<'); continue; }

            var tag = new StringBuilder();
            char quote = '\0';
            while ((c = r.Read()) >= 0)
            {
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c == '"' || c == '\'') quote = (char)c;
                else if (c == '>') break;
                if (tag.Length < 4096) tag.Append((char)c);
            }
            string body = tag.ToString();
            bool closing = body.StartsWith('/');
            int start = closing ? 1 : 0, end = start;
            while (end < body.Length && (char.IsLetterOrDigit(body[end]) || body[end] == ':' || body[end] == '-')) end++;
            string name = body[start..end].ToLowerInvariant();

            if (!closing && Raw.Contains(name) && !body.EndsWith('/'))
            {
                SkipRaw(r, name, sink);
                continue;
            }
            if (name.Length == 2 && name[0] == 'h' && name[1] >= '1' && name[1] <= '6')
            {
                if (closing) { if (headingLevel > 0) EndHeading(headingLevel); }
                else { EmitLine(); headingLevel = name[1] - '0'; }
            }
            else if (name == "title")
            {
                if (closing) { if (headingLevel > 0) EndHeading(headingLevel); }
                else { EmitLine(); headingLevel = 1; }
            }
            else if (closing && (name == "td" || name == "th")) cur.Append(" | ");
            else if (Blocks.Contains(name) && headingLevel == 0) EmitLine();
            else if (name == "br") cur.Append(' ');
        }
        EmitLine();
    }

    private static void SkipRaw(TextReader r, string name, ExtractionSink sink)
    {
        string close = "</" + name;
        int matched = 0, c, counter = 0;
        while ((c = r.Read()) >= 0)
        {
            if ((++counter & 0xFFFF) == 0) sink.Ct.ThrowIfCancellationRequested();
            char ch = char.ToLowerInvariant((char)c);
            if (ch == close[matched]) matched++;
            else matched = ch == close[0] ? 1 : 0;
            if (matched != close.Length) continue;
            // A longer tag name is not an end tag for this ignored element.
            // Leave its next character unread so a later exact end tag can match.
            if (r.Peek() is '>' or '/' or ' ' or '\t' or '\r' or '\n' or '\f')
            {
                while ((c = r.Read()) >= 0 && c != '>')
                    if ((++counter & 0xFFFF) == 0) sink.Ct.ThrowIfCancellationRequested();
                return;
            }
            matched = 0;
        }
    }
}

// ------------------------------------------------------------------------------------------------------------------ generic XML
internal sealed class XmlExtractor : StreamExtractor
{
    // Automotive formats (ARXML, ODX, CDD, A2L ...) are deliberately not listed: they have dedicated extractors.
    private static readonly IReadOnlySet<string> Exts = Set(".xml", ".xsd", ".xsl", ".xslt", ".svg", ".rss", ".atom", ".kml", ".gpx",
        ".config", ".resx", ".wsdl", ".plist", ".csproj", ".vbproj", ".fsproj", ".props", ".targets", ".nuspec", ".xaml");

    public override string Name => "xml";
    protected override IReadOnlySet<string> Extensions => Exts;

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        XmlReaderSettings settings = SecureSettings();
        using XmlReader xr = XmlReader.Create(stream, settings);
        var names = new List<string>();
        while (xr.Read() && !sink.Exhausted)
        {
            sink.Ct.ThrowIfCancellationRequested();
            switch (xr.NodeType)
            {
                case XmlNodeType.Element:
                    if (names.Count > xr.Depth) names.RemoveRange(xr.Depth, names.Count - xr.Depth);
                    names.Add(xr.LocalName);
                    if (xr.HasAttributes)
                    {
                        string path = "/" + string.Join("/", names);
                        string heading = Heading(names);
                        int shown = 0;
                        while (xr.MoveToNextAttribute() && shown++ < 32)
                            if (xr.Value.Length > 0 && xr.Prefix != "xmlns" && xr.Name != "xmlns")
                                sink.Leaf(heading, path + "/@" + xr.LocalName, xr.Value);
                        xr.MoveToElement();
                    }
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                    string text = xr.Value.Trim();
                    if (text.Length > 0 && names.Count > 0) sink.Leaf(Heading(names), "/" + string.Join("/", names.Take(Math.Max(1, xr.Depth))), text);
                    break;
            }
        }
    }

    private static string Heading(List<string> names) => string.Join("/", names.Take(3));

    internal static XmlReaderSettings SecureSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
        CloseInput = false
    };
}

// ------------------------------------------------------------------------------------------------------------------ RTF
internal sealed class RtfExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".rtf");
    private static readonly HashSet<string> SkipDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "themedata", "colorschememapping", "datastore", "latentstyles",
        "listtable", "listoverridetable", "rsidtbl", "generator", "header", "footer", "fldinst", "xmlnstbl", "mmath", "blipuid"
    };

    internal const string PriorName = "rtf";
    internal const string CurrentName = "rtf-unicode-fallback-v2";
    public override string Name => CurrentName;
    protected override IReadOnlySet<string> Extensions => Exts;

    public override void Read(Stream stream, string fileName, ExtractionSink sink) =>
        ReadProjection(stream, sink, completeFrame: false);

    internal static void ReadHeldConnector(Stream stream, ExtractionSink sink) =>
        ReadProjection(stream, sink, completeFrame: true);

    private static void ReadProjection(Stream stream, ExtractionSink sink, bool completeFrame)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding ansi = Encoding.GetEncoding(1252);
        stream.Position = 0;
        var head = new byte[5];
        if (stream.Read(head, 0, 5) < 5 || Encoding.ASCII.GetString(head) != "{\\rtf") { sink.Note = "Not an RTF document."; return; }
        if (completeFrame)
        {
            int version = stream.ReadByte();
            if (version is < '0' or > '9') throw new InvalidDataException("Invalid RTF version.");
        }
        stream.Position = 0;
        using var reader = new StreamReader(stream, ansi, false, 64 * 1024, leaveOpen: true);

        var cur = new StringBuilder();
        var groups = new Stack<(bool Skipping, int UnicodeFallbackCount)>();
        bool skipping = false, first = false, rootClosed = false;
        int skipChars = 0, uc = 1, c, counter = 0;

        void Emit()
        {
            string t = cur.ToString().Trim();
            cur.Clear();
            if (t.Length > 0) sink.Line(t);
        }

        while ((c = reader.Read()) >= 0 && !sink.Exhausted)
        {
            if ((++counter & 0x1FFF) == 0) sink.Ct.ThrowIfCancellationRequested();
            if (completeFrame && rootClosed)
            {
                if (c is not (' ' or '\t' or '\r' or '\n'))
                    throw new InvalidDataException("Unexpected content after the RTF document.");
                continue;
            }

            switch (c)
            {
                // RTF Unicode fallback never crosses a real group delimiter.
                case '{':
                    groups.Push((skipping, uc));
                    skipChars = 0;
                    first = true;
                    continue;
                case '}':
                    if (groups.TryPop(out var parent))
                    {
                        (skipping, uc) = parent;
                        if (groups.Count == 0) rootClosed = true;
                    }
                    skipChars = 0;
                    first = false;
                    continue;
                case '\r': case '\n': continue;
                case '\\': break;
                default:
                    first = false;
                    if (skipChars > 0) { skipChars--; continue; }
                    if (!skipping) cur.Append((char)c);
                    continue;
            }

            int n = reader.Read();
            if (n < 0) break;
            if (!char.IsAsciiLetter((char)n))
            {
                // A hex escape or a control symbol occupies one fallback
                // position, including escaped braces (not structural groups).
                int hex = -1;
                if (n == '\'')
                {
                    int h1 = reader.Read(), h2 = reader.Read();
                    if (h1 < 0 || h2 < 0 || !char.IsAsciiHexDigit((char)h1) || !char.IsAsciiHexDigit((char)h2))
                        throw new InvalidDataException("Invalid RTF hexadecimal escape.");
                    hex = Convert.ToInt32(new string([(char)h1, (char)h2]), 16);
                }
                if (skipChars > 0)
                {
                    skipChars--;
                    first = false;
                    continue;
                }
                switch ((char)n)
                {
                    case '*': if (first) skipping = true; break;
                    case '\'': if (!skipping) cur.Append(ansi.GetString([(byte)hex])); break;
                    case '\\': case '{': case '}': if (!skipping) cur.Append((char)n); break;
                    case '~': if (!skipping) cur.Append(' '); break;
                    case '_': if (!skipping) cur.Append('-'); break;
                }
                first = false;
                continue;
            }

            var word = new StringBuilder().Append((char)n);
            while (reader.Peek() >= 0 && char.IsAsciiLetter((char)reader.Peek()))
            {
                if (word.Length >= 32) throw new InvalidDataException("RTF control word is too long.");
                word.Append((char)reader.Read());
            }
            var number = new StringBuilder();
            if (reader.Peek() == '-') number.Append((char)reader.Read());
            while (reader.Peek() >= 0 && char.IsAsciiDigit((char)reader.Peek()))
            {
                if (number.Length >= 11) throw new InvalidDataException("RTF control parameter is too long.");
                number.Append((char)reader.Read());
            }
            if (reader.Peek() == ' ') reader.Read();
            string w = word.ToString();
            bool hasParam = int.TryParse(number.ToString(), System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out int param);

            // The control plus its byte payload is one fallback token. Windows-1252 is
            // single-byte, so this deliberately ignores even brace/backslash bytes.
            if (w == "bin")
            {
                if (!hasParam || param < 0 || param > stream.Length)
                    throw new InvalidDataException("Invalid RTF binary length.");
                for (int i = 0; i < param; i++)
                {
                    if ((i & 0x1FFF) == 0) sink.Ct.ThrowIfCancellationRequested();
                    if (reader.Read() < 0) throw new InvalidDataException("Incomplete RTF binary payload.");
                }
            }

            if (skipChars > 0)
            {
                skipChars--;
                first = false;
                continue;
            }

            if (first && SkipDestinations.Contains(w)) skipping = true;
            first = false;
            if (skipping) continue;
            switch (w)
            {
                case "par": case "line": case "sect": case "page": case "row": Emit(); break;
                case "tab": case "cell": cur.Append('\t'); break;
                case "emdash": cur.Append('\u2014'); break;
                case "endash": cur.Append('\u2013'); break;
                case "bullet": cur.Append('\u2022'); break;
                case "lquote": cur.Append('\u2018'); break;
                case "rquote": cur.Append('\u2019'); break;
                case "ldblquote": cur.Append('\u201C'); break;
                case "rdblquote": cur.Append('\u201D'); break;
                case "uc":
                    if (!hasParam || param < 0 || param > short.MaxValue)
                        throw new InvalidDataException("Invalid RTF Unicode fallback count.");
                    uc = param;
                    break;
                case "u":
                    if (!hasParam || param < short.MinValue || param > short.MaxValue)
                        throw new InvalidDataException("Invalid RTF Unicode code unit.");
                    cur.Append(unchecked((char)(short)param));
                    skipChars = uc;
                    break;
            }
        }
        if (completeFrame && !rootClosed && !sink.Exhausted)
            throw new InvalidDataException("Incomplete RTF document.");
        Emit();
    }
}

// ------------------------------------------------------------------------------------------------------------------ LaTeX
internal sealed class LatexExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".tex", ".latex");
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);
    private static readonly Regex Sectioning = new(@"\\(?<k>part|chapter|section|subsection|subsubsection|paragraph|subparagraph)\*?(?:\[[^\]]*\])?\{(?<t>[^}]*)\}", RegexOptions.Compiled, Timeout);
    private static readonly Regex Comment = new(@"(?<!\\)%.*$", RegexOptions.Compiled, Timeout);
    private static readonly Regex Preamble = new(@"^\s*\\(usepackage|documentclass|newcommand|renewcommand|def|setlength|input|include|bibliographystyle|geometry|pagestyle)\b", RegexOptions.Compiled, Timeout);
    private static readonly Regex Drop = new(@"\\(?:begin|end)\{[^}]*\}|\\(?:cite|ref|label|eqref|pageref)\*?(?:\[[^\]]*\])*\{[^}]*\}", RegexOptions.Compiled, Timeout);
    private static readonly Regex Commands = new(@"\\[a-zA-Z]+\*?(?:\[[^\]]*\])*", RegexOptions.Compiled, Timeout);

    public override string Name => "latex";
    protected override IReadOnlySet<string> Extensions => Exts;

    private static int Level(string kind) => kind switch
    {
        "part" => 1, "chapter" => 2, "section" => 3, "subsection" => 4, "subsubsection" => 5, "paragraph" => 6, _ => 7
    };

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        TextReader? reader = sink.Open(stream);
        if (reader == null) return;
        var lines = new LineReader(reader, sink.Limits.SegmentCharacters);
        var stack = new HeadingStack();
        for (string? raw = lines.ReadLine(); raw != null && !sink.Exhausted; raw = lines.ReadLine())
        {
            string line = Comment.Replace(raw, "");
            if (line.Trim().Length == 0 || Preamble.IsMatch(line)) continue;
            Match m = Sectioning.Match(line);
            if (m.Success)
            {
                string title = Commands.Replace(m.Groups["t"].Value, "").Trim();
                if (title.Length > 0)
                {
                    sink.Section(stack.Push(Level(m.Groups["k"].Value), title));
                    sink.Line(title);
                    line = line.Remove(m.Index, m.Length);
                }
            }
            string text = Commands.Replace(Drop.Replace(line, ""), "").Replace("{", "").Replace("}", "").Trim();
            if (text.Length > 0) sink.Line(text);
        }
    }
}
