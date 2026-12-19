using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PaRuX.Server.Knowledge;

// ------------------------------------------------------------------------------------------------------------------ e-mail (.eml)
internal sealed class EmailExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".eml");
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly Regex EncodedWord = new(@"=\?([^?\s]+)\?([bBqQ])\?([^?]*)\?=", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    internal const string PriorAttachmentName = "eml-visible-attachments-v2";
    internal const string PriorMultipartBoundaryName = "eml-visible-attachments-v3";
    internal const string PriorBoundaryLineName = "eml-visible-attachments-v4";
    internal const string CurrentName = "eml-visible-attachments-v5";
    public override string Name => CurrentName;
    protected override IReadOnlySet<string> Extensions => Exts;

    private sealed class Parsed
    {
        public List<(string Name, string Value)> Headers = new();
        public List<string> Attachments = new();
        public List<(string Name, byte[] Data)> AttachmentData = new();
    }

    private sealed class BodyParts
    {
        public readonly List<(bool Html, string Text)> Parts = new();
        public int Preference;

        public void Add(bool html, string text, bool authored)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            Parts.Add((html, text));
            if (authored) Preference = Math.Max(Preference, html ? 1 : 2);
        }

        public void Append(BodyParts other)
        {
            Parts.AddRange(other.Parts);
            Preference = Math.Max(Preference, other.Preference);
        }
    }

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        stream.Position = 0;
        int cap = (int)Math.Min(stream.Length, MaxBytes);
        byte[] data = new byte[cap];
        int read = 0, n;
        while (read < cap && (n = stream.Read(data, read, cap - read)) > 0) read += n;
        if (stream.Length > cap) sink.Truncated = true;
        string raw = Encoding.Latin1.GetString(data, 0, read);
        if (!Regex.IsMatch(raw.Length > 4096 ? raw[..4096] : raw, @"^[A-Za-z][A-Za-z0-9-]*:", RegexOptions.None, TimeSpan.FromMilliseconds(200)))
        { sink.Note = "Not an RFC 5322 message."; return; }

        var parsed = new Parsed();
        var messageBody = new BodyParts();
        Parse(raw, 0, parsed, messageBody, sink, true);

        sink.Section("headers");
        foreach (string want in new[] { "From", "To", "Cc", "Subject", "Date" })
            foreach (var h in parsed.Headers.Where(h => h.Name.Equals(want, StringComparison.OrdinalIgnoreCase)))
                sink.Line(want + HeaderGloss(want) + ": " + DecodeWords(h.Value));
        bool plainSection = false;
        foreach (var (html, text) in messageBody.Parts)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (sink.Exhausted) break;
            if (html)
            {
                HtmlExtractor.ReadHtml(new StringReader(text), sink, "body");
                plainSection = false;
            }
            else
            {
                if (!plainSection) sink.Section("body");
                plainSection = true;
                foreach (string line in text.Split('\n'))
                {
                    if (sink.Exhausted) break;
                    if (!string.IsNullOrWhiteSpace(line)) sink.Line(line.TrimEnd('\r'));
                }
            }
        }
        if (parsed.Attachments.Count > 0)
        {
            sink.Section("attachments");
            foreach (string a in parsed.Attachments.Take(500)) sink.Line("Attachment: " + a);
            // The attached documents are read with the same readers as any other file, so a question about their content can be answered.
            int done = 0;
            foreach (var (attName, attData) in parsed.AttachmentData)
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (++done > 40 || sink.Exhausted) break;
                IndexAttachment(attName, attData, sink);
            }
        }
    }

    /// <summary>Italian equivalent of a standard header name, so a question in Italian ("chi e' il mittente") matches an English header.</summary>
    private static string HeaderGloss(string header) => header switch
    {
        "From" => " (mittente)", "To" => " (destinatario)", "Cc" => " (copia conoscenza)", "Subject" => " (oggetto)", "Date" => " (data)", _ => string.Empty
    };

    private const int MaxAttachmentBytes = 25 * 1024 * 1024;

    private static void IndexAttachment(string name, byte[] data, ExtractionSink sink)
    {
        if (data.Length == 0 || data.Length > MaxAttachmentBytes) return;
        string safe = new string(Path.GetFileName(name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        if (safe.Length == 0) return;
        string dir = Path.Combine(CorporateTempFiles.Root, "parux-att-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir, safe);
            File.WriteAllBytes(tmp, data);
            ExtractedDocument inner = StructuredDocumentExtractor.Extract(tmp, sink.Limits, sink.Ct);
            if (inner.Tier is not (DocumentTier.Structured or DocumentTier.Text)) return;
            foreach (DocumentSegment seg in inner.Segments)
            {
                sink.Section("attachment " + safe + (seg.Position.Heading != null ? " > " + seg.Position.Heading : string.Empty));
                foreach (string line in seg.Text.Replace("\r", string.Empty).Split(new[] { (char)10 })) if (line.Trim().Length > 0) sink.Line(line);
            }
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static void Parse(string text, int depth, Parsed result, BodyParts output, ExtractionSink sink, bool top)
    {
        sink.Ct.ThrowIfCancellationRequested();
        int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal), skip = 4;
        int lf = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0 || (lf >= 0 && lf < split)) { split = lf; skip = 2; }
        string headerText = split < 0 ? text : text[..split];
        string body = split < 0 ? "" : text[(split + skip)..];

        var headers = new List<(string, string)>();
        foreach (string l in headerText.Split('\n'))
        {
            string line = l.TrimEnd('\r');
            if (line.Length == 0) continue;
            if ((line[0] == ' ' || line[0] == '\t') && headers.Count > 0) { var last = headers[^1]; headers[^1] = (last.Item1, last.Item2 + " " + line.Trim()); continue; }
            int colon = line.IndexOf(':');
            if (colon > 0) headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        if (top) result.Headers.AddRange(headers);
        else foreach (var h in headers.Where(h => h.Item1.Equals("Subject", StringComparison.OrdinalIgnoreCase) || h.Item1.Equals("From", StringComparison.OrdinalIgnoreCase)))
            output.Add(false, "[" + h.Item1 + ": " + DecodeWords(h.Item2) + "]", authored: false);

        string H(string name) => headers.FirstOrDefault(h => h.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)).Item2 ?? "";
        string ctype = H("Content-Type"), type = ctype.Split(';')[0].Trim().ToLowerInvariant();
        if (type.Length == 0) type = "text/plain";
        string disp = H("Content-Disposition");
        string? filename = Param(disp, "filename") ?? Param(ctype, "name");
        if (filename != null) filename = DecodeWords(filename);

        if (type.StartsWith("multipart/") && Param(ctype, "boundary") is string boundary && depth < 6)
        {
            if (type == "multipart/alternative")
            {
                // Plain and HTML are competing representations only inside
                // this container. Do not let a plain mixed sibling suppress
                // distinct authored HTML elsewhere in the message.
                BodyParts? preferred = null;
                foreach (string part in SplitMultipart(body, boundary, sink.Ct))
                {
                    var candidate = new BodyParts();
                    Parse(part, depth + 1, result, candidate, sink, false);
                    if (preferred is null || candidate.Preference > preferred.Preference)
                        preferred = candidate;
                }
                if (preferred is not null) output.Append(preferred);
            }
            else
            {
                foreach (string part in SplitMultipart(body, boundary, sink.Ct))
                    Parse(part, depth + 1, result, output, sink, false);
            }
            return;
        }
        if (type == "message/rfc822" && depth < 6) { Parse(body, depth + 1, result, output, sink, false); return; }

        bool attachment = filename != null || disp.StartsWith("attachment", StringComparison.OrdinalIgnoreCase);
        byte[] bytes = Decode(body, H("Content-Transfer-Encoding"));
        if (attachment || !(type == "text/plain" || type == "text/html"))
        {
            result.Attachments.Add((filename ?? "(unnamed " + type + ")") + " [" + type + ", " + bytes.Length + " bytes]");
            if (filename != null && bytes.Length > 0 && bytes.Length <= MaxAttachmentBytes && result.AttachmentData.Count < 40) result.AttachmentData.Add((filename, bytes));
            return;
        }
        string decoded = Charset(Param(ctype, "charset")).GetString(bytes);
        output.Add(type == "text/html", decoded, authored: true);
    }

    private static IEnumerable<string> SplitMultipart(string body, string boundary, CancellationToken ct)
    {
        string delimiter = "--" + boundary;
        int partStart = -1;
        int emitted = 0;
        for (int lineStart = 0; lineStart < body.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int lineFeed = body.IndexOf('\n', lineStart);
            int next = lineFeed < 0 ? body.Length : lineFeed + 1;
            var line = body.AsSpan(lineStart, (lineFeed < 0 ? body.Length : lineFeed) - lineStart);
            if (line.EndsWith("\r", StringComparison.Ordinal)) line = line[..^1];
            line = line.TrimEnd(" \t");
            if (line.StartsWith(delimiter, StringComparison.Ordinal))
            {
                var suffix = line[delimiter.Length..];
                bool closing = suffix.SequenceEqual("--");
                if (closing || suffix.IsEmpty)
                {
                    if (partStart >= 0)
                    {
                        int length = lineStart - partStart;
                        if (length > 0 && body[partStart + length - 1] == '\n') length--;
                        if (length > 0 && body[partStart + length - 1] == '\r') length--;
                        yield return body.Substring(partStart, length);
                        if (++emitted >= 2000) yield break;
                    }
                    if (closing) yield break;
                    partStart = next;
                }
            }
            lineStart = next;
        }
        // Keep the readable last part of a truncated message, as before.
        if (partStart >= 0 && partStart < body.Length)
            yield return body[partStart..].TrimEnd('\r');
    }

    private static string? Param(string header, string name)
    {
        Match m = Regex.Match(header, @"(?:^|[;\s])" + name + @"\*?\s*=\s*(?:""(?<v>[^""]*)""|(?<v>[^;\s]+))", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
        return m.Success ? m.Groups["v"].Value : null;
    }

    private static Encoding Charset(string? name)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return name == null ? Encoding.UTF8 : Encoding.GetEncoding(name); } catch (ArgumentException) { return Encoding.UTF8; }
    }

    private static byte[] Decode(string body, string transfer)
    {
        transfer = transfer.Trim().ToLowerInvariant();
        if (transfer == "base64")
        {
            try { return Convert.FromBase64String(Regex.Replace(body, @"\s+", "")); } catch (FormatException) { return Array.Empty<byte>(); }
        }
        if (transfer == "quoted-printable") return QuotedPrintable(body);
        return Encoding.Latin1.GetBytes(body);
    }

    private static byte[] QuotedPrintable(string s)
    {
        var ms = new MemoryStream(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '=' && i + 1 < s.Length && s[i + 1] == '\n') { i++; continue; }
            if (c == '=' && i + 2 < s.Length && s[i + 1] == '\r' && s[i + 2] == '\n') { i += 2; continue; }
            if (c == '=' && i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
            {
                ms.WriteByte(Convert.ToByte(s.Substring(i + 1, 2), 16)); i += 2; continue;
            }
            ms.WriteByte((byte)c);
        }
        return ms.ToArray();
    }

    private static string DecodeWords(string value)
    {
        string collapsed = Regex.Replace(value, @"(\?=)\s+(=\?)", "$1$2", RegexOptions.None, TimeSpan.FromMilliseconds(200));
        return EncodedWord.Replace(collapsed, m =>
        {
            try
            {
                Encoding enc = Charset(m.Groups[1].Value);
                byte[] bytes = char.ToUpperInvariant(m.Groups[2].Value[0]) == 'B'
                    ? Convert.FromBase64String(m.Groups[3].Value)
                    : QuotedPrintable(m.Groups[3].Value.Replace('_', ' '));
                return enc.GetString(bytes);
            }
            catch (FormatException) { return m.Value; }
        });
    }
}

// ------------------------------------------------------------------------------------------------------------------ OpenDocument
internal sealed class OpenDocumentExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".odt", ".ods", ".odp", ".ott", ".ots", ".otp");
    private const string NsOffice = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private const string NsText = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private const string NsTable = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private const string NsDraw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

    private const string NsPresentation = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

    internal const string PriorName = "odf";
    internal const string CurrentName = "odf-unique-root-content-v2";
    public override string Name => CurrentName;
    protected override IReadOnlySet<string> Extensions => Exts;
    internal static bool IsPath(string path) => Exts.Contains(Path.GetExtension(path));

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        // The root package member is authoritative only when its canonical
        // spelling is unique. ZIP GetEntry would silently pick one duplicate.
        if (zip.Entries.Count > 200_000) throw new InvalidDataException("Too many OpenDocument entries.");
        ZipArchiveEntry? entry = null;
        foreach (ZipArchiveEntry candidate in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (!candidate.FullName.Equals("content.xml", StringComparison.OrdinalIgnoreCase)) continue;
            if (entry is not null || !candidate.FullName.Equals("content.xml", StringComparison.Ordinal))
                throw new InvalidDataException("Ambiguous OpenDocument content.xml.");
            entry = candidate;
        }
        if (entry is null) throw new InvalidDataException("No content.xml.");
        long cap = Math.Clamp(sink.Limits.MaxCharacters * 8, 64L * 1024 * 1024, 1024L * 1024 * 1024);
        using var bounded = new BoundedReadStream(entry.Open(), cap);
        var settings = XmlExtractor.SecureSettings();
        settings.IgnoreWhitespace = false;
        using XmlReader xr = XmlReader.Create(bounded, settings);

        var stack = new HeadingStack();
        var para = new StringBuilder();
        var cell = new StringBuilder();
        var rowCells = new List<string>();
        var sheetBlock = new List<string>();
        string? sheetName = null, storedCell = null;
        int paraDepth = 0, headingLevel = 0, slide = 0, tableDepth = 0, rowNo = 0, blockFirst = 0, blockLast = 0;
        int minCol = int.MaxValue, maxCol = 0, rowMinCol = int.MaxValue, rowMaxCol = 0;
        string extension = Path.GetExtension(fileName);
        bool presentation = extension.Equals(".odp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".otp", StringComparison.OrdinalIgnoreCase);
        int colIndex = 0, firstCellColumn = 0, rowRepeat = 1, rowsSeen = 0;
        int excludedSubtreeDepth = -1;
        bool inCell = false, sheetMode = false, headingOpen = false, storedCellTooLong = false;

        void FlushSheet()
        {
            if (sheetBlock.Count == 0) return;
            sink.Block(string.Join("\n", sheetBlock), sheet: sheetName,
                cellRange: StructuredDocumentExtractor.ColumnName(minCol) + blockFirst + ":" + StructuredDocumentExtractor.ColumnName(maxCol) + blockLast);
            sheetBlock.Clear(); minCol = int.MaxValue; maxCol = 0;
        }

        bool SheetRow()
        {
            if (rowRepeat > int.MaxValue - rowNo) return StopSpreadsheetCoordinates();
            int first = rowNo + 1;
            rowNo += rowRepeat;
            if (rowCells.Count == 0) return true;
            int remaining = Math.Max(0, sink.Limits.MaxSpreadsheetRows - rowsSeen);
            if (remaining == 0) return StopSpreadsheetCoordinates();
            int admitted = Math.Min(remaining, rowRepeat);
            if (sheetBlock.Count == 0) blockFirst = first;
            blockLast = first + (admitted - 1);
            minCol = Math.Min(minCol, rowMinCol);
            maxCol = Math.Max(maxCol, rowMaxCol);
            // Repeated rows carry one stored value run. Do not inflate text or
            // memory with copies; the logical extent belongs in the citation.
            sheetBlock.Add(string.Join("\t", rowCells));
            rowsSeen += admitted;
            if (sheetBlock.Count >= sink.Limits.SpreadsheetRowsPerSegment) FlushSheet();
            return admitted == rowRepeat || StopSpreadsheetCoordinates();
        }

        bool StopSpreadsheetCoordinates()
        {
            sink.Truncated = true;
            FlushSheet();
            return false;
        }

        static bool Repeat(string? raw, out int count)
        {
            if (raw is null) { count = 1; return true; }
            return int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out count) && count > 0;
        }

        void ReadStoredCell()
        {
            storedCellTooLong = false;
            storedCell = null;
            // Do not infer the meaning of an untyped attribute or interpret the formula expression.
            string? type = xr.GetAttribute("value-type", NsOffice);
            string? raw = type switch
            {
                "float" => xr.GetAttribute("value", NsOffice),
                "boolean" => xr.GetAttribute("boolean-value", NsOffice),
                "string" => xr.GetAttribute("string-value", NsOffice),
                _ => null
            };
            if (string.IsNullOrWhiteSpace(raw)) return;
            if (raw.Length > 4096)
            {
                storedCellTooLong = true;
                return;
            }

            string value = raw.Trim();
            storedCell = type switch
            {
                "float" when double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) => value,
                "boolean" when value is "true" or "1" => "true",
                "boolean" when value is "false" or "0" => "false",
                "string" when !value.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029') => value,
                _ => null
            };
            if (storedCell is not null && xr.GetAttribute("formula", NsTable) is not null)
                storedCell += " (stored formula result)";
        }

        void FinishCell()
        {
            inCell = false;
            string value = cell.ToString().Trim();
            if (value.Length == 0 && sheetMode)
            {
                if (storedCellTooLong) sink.Truncated = true;
                value = storedCell ?? string.Empty;
            }
            if (value.Length == 0) return;
            rowCells.Add(value);
            if (sheetMode)
            {
                rowMinCol = Math.Min(rowMinCol, firstCellColumn);
                rowMaxCol = Math.Max(rowMaxCol, colIndex);
            }
        }

        bool inDocumentBody = false;
        while (xr.Read() && !sink.Exhausted)
        {
            sink.Ct.ThrowIfCancellationRequested();
            // The package body is a direct child of office:document-content.
            // Styles and other sibling metadata must not become searchable text or consume slide numbers.
            if (xr.Depth == 1 && xr.NamespaceURI == NsOffice && xr.LocalName == "body")
            {
                if (xr.NodeType == XmlNodeType.Element) inDocumentBody = !xr.IsEmptyElement;
                else if (xr.NodeType == XmlNodeType.EndElement) inDocumentBody = false;
                continue;
            }
            if (!inDocumentBody) continue;
            if (excludedSubtreeDepth >= 0)
            {
                if (xr.NodeType == XmlNodeType.EndElement && xr.Depth == excludedSubtreeDepth)
                    excludedSubtreeDepth = -1;
                continue;
            }
            if (xr.NodeType == XmlNodeType.Element && xr.NamespaceURI == NsOffice
                && xr.LocalName == "annotation")
            {
                // An annotation is not authored body text. Its paragraphs and nested
                // structure must not change the surrounding paragraph or citations.
                if (!xr.IsEmptyElement) excludedSubtreeDepth = xr.Depth;
                continue;
            }
            if (xr.NodeType == XmlNodeType.Element && xr.NamespaceURI == NsText
                && xr.LocalName == "tracked-changes")
            {
                // ODF 1.3 §5.5: the change log can hold deleted paragraphs and headings.
                // Keep body text between change markers, not the revisions stored in this container.
                if (!xr.IsEmptyElement) excludedSubtreeDepth = xr.Depth;
                continue;
            }
            if (presentation && xr.NodeType == XmlNodeType.Element
                && xr.NamespaceURI == NsPresentation && xr.LocalName == "notes")
            {
                // A speaker's notes page is not the visible slide (ODF 1.3, section 16.19).
                if (!xr.IsEmptyElement) excludedSubtreeDepth = xr.Depth;
                continue;
            }
            switch (xr.NodeType)
            {
                case XmlNodeType.Element:
                    string ns = xr.NamespaceURI, ln = xr.LocalName;
                    bool empty = xr.IsEmptyElement;
                    if (ns == NsText)
                    {
                        if (ln == "h") { headingOpen = true; headingLevel = int.TryParse(xr.GetAttribute("outline-level", NsText), out int lv) ? Math.Clamp(lv, 1, 10) : 1; para.Clear(); paraDepth++; }
                        else if (ln == "p") { if (paraDepth == 0) para.Clear(); paraDepth++; }
                        else if (ln == "s") para.Append(' ', int.TryParse(xr.GetAttribute("c", NsText), out int c) ? Math.Clamp(c, 1, 64) : 1);
                        else if (ln == "tab") para.Append('\t');
                        else if (ln == "line-break") para.Append(' ');
                        if ((ln == "h" || ln == "p") && empty) { paraDepth--; headingOpen = false; }
                    }
                    else if (ns == NsTable)
                    {
                        if (ln == "table")
                        {
                            if (sheetMode && tableDepth != 0)
                            { StopSpreadsheetCoordinates(); return; }
                            if (!empty) tableDepth++;
                            if (sheetMode && tableDepth == 1 && !empty)
                            {
                                sheetName = xr.GetAttribute("name", NsTable) ?? "Sheet";
                                rowNo = 0;
                            }
                        }
                        else if (ln == "table-row")
                        {
                            rowCells.Clear(); colIndex = 0; rowMinCol = int.MaxValue; rowMaxCol = 0;
                            if (sheetMode && !Repeat(xr.GetAttribute("number-rows-repeated", NsTable), out rowRepeat))
                            { StopSpreadsheetCoordinates(); return; }
                            if (sheetMode && xr.GetAttribute("visibility", NsTable) is { } visibility
                                && visibility != "visible")
                            {
                                // ODF 1.3 §19.754: collapse/filter rows are not displayed. An
                                // unrecognized declaration cannot supply visible cell text either.
                                // Advance the stored row run without charging the visible row budget.
                                // Never cite a block that bridges an excluded row.
                                FlushSheet();
                                if (!SheetRow()) return;
                                if (!empty) excludedSubtreeDepth = xr.Depth;
                                continue;
                            }
                            if (sheetMode && empty && !SheetRow()) return;
                        }
                        else if (ln == "table-cell" || ln == "covered-table-cell")
                        {
                            inCell = !empty; cell.Clear();
                            if (sheetMode)
                            {
                                if (!Repeat(xr.GetAttribute("number-columns-repeated", NsTable), out int repeat)
                                    || repeat > int.MaxValue - colIndex)
                                { StopSpreadsheetCoordinates(); return; }
                                firstCellColumn = colIndex + 1;
                                colIndex += repeat;
                                storedCell = null;
                                storedCellTooLong = false;
                                if (ln == "covered-table-cell")
                                {
                                    // Merged-cell placeholders still occupy the declared columns,
                                    // but retained text is not a displayed value at those coordinates.
                                    inCell = false;
                                    if (!empty) excludedSubtreeDepth = xr.Depth;
                                    continue;
                                }
                                ReadStoredCell();
                                if (empty) FinishCell();
                            }
                        }
                    }
                    else if (ns == NsDraw && ln == "page")
                    {
                        slide++;
                        if (presentation && xr.GetAttribute("visibility", NsPresentation) is { } visibility
                            && visibility != "visible")
                        {
                            // Hidden or unrecognized visibility cannot supply slide text.
                            // The package ordinal still advances for the next visible citation.
                            if (!empty) excludedSubtreeDepth = xr.Depth;
                            continue;
                        }
                        if (presentation) stack = new HeadingStack();
                        sink.Section(null);
                        sink.Slide = slide;
                    }
                    else if (ln == "spreadsheet" && ns == NsOffice) sheetMode = true;
                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                case XmlNodeType.Whitespace:
                    if (paraDepth > 0) para.Append(xr.Value);
                    break;

                case XmlNodeType.EndElement:
                    if (xr.NamespaceURI == NsText && (xr.LocalName == "h" || xr.LocalName == "p"))
                    {
                        paraDepth = Math.Max(0, paraDepth - 1);
                        if (paraDepth > 0 && !headingOpen) break;
                        string text = Regex.Replace(para.ToString(), @"[  ]{2,}", " ").Trim();
                        para.Clear();
                        bool wasHeading = headingOpen;
                        headingOpen = false;
                        if (text.Length == 0) break;
                        if (inCell) cell.Append(text).Append(' ');
                        else if (wasHeading) { sink.Section(stack.Push(headingLevel, text)); sink.Line(text); }
                        else sink.Line(text);
                    }
                    else if (xr.NamespaceURI == NsTable)
                    {
                        if (xr.LocalName == "table-cell" || xr.LocalName == "covered-table-cell")
                        {
                            FinishCell();
                        }
                        else if (xr.LocalName == "table-row")
                        {
                            if (sheetMode)
                            {
                                if (!SheetRow()) return;
                            }
                            else if (rowCells.Count > 0) sink.Line(string.Join("\t", rowCells));
                        }
                        else if (xr.LocalName == "table") { if (sheetMode) FlushSheet(); tableDepth = Math.Max(0, tableDepth - 1); }
                    }
                    break;
            }
        }
        FlushSheet();
        sink.Slide = null;
    }
}

// ------------------------------------------------------------------------------------------------------------------ EPUB
internal sealed class EpubExtractor : StreamExtractor
{
    private static readonly IReadOnlySet<string> Exts = Set(".epub");
    private static readonly XNamespace ContainerNamespace = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace PackageNamespace = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace DublinCoreNamespace = "http://purl.org/dc/elements/1.1/";
    private const int MaxChapters = 5000;
    private const int MaxFallbackHops = 32;

    private sealed record ManifestItem(string Href, string? MediaType, string? Fallback)
    {
        public bool IsDeclaredHtml =>
            string.Equals(MediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(MediaType, "text/html", StringComparison.OrdinalIgnoreCase);
    }

    public override string Name => "epub";
    protected override IReadOnlySet<string> Extensions => Exts;

    public override void Read(Stream stream, string fileName, ExtractionSink sink)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 200_000) throw new InvalidDataException("Too many entries.");
        var byName = new Dictionary<string, ZipArchiveEntry?>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            // The archive lookup accepts case-insensitive matches for compatibility.
            // Neither exact duplicates nor case-equivalent names are authoritative.
            if (!byName.TryAdd(entry.FullName, entry)) byName[entry.FullName] = null;
        }

        XDocument container = LoadXml(byName, "META-INF/container.xml") ?? throw new InvalidDataException("No container.xml.");
        XElement containerRoot = RequiredRoot(container, ContainerNamespace, "container");
        XElement rootfiles = RequiredChild(containerRoot, "rootfiles");
        string opfPath = rootfiles.Elements(containerRoot.Name.Namespace + "rootfile").FirstOrDefault()?.Attribute("full-path")?.Value
            ?? throw new InvalidDataException("No rootfile.");
        XDocument opf = LoadXml(byName, opfPath) ?? throw new InvalidDataException("No package document.");
        XElement package = RequiredRoot(opf, PackageNamespace, "package");
        XElement manifestElement = RequiredChild(package, "manifest");
        XElement spine = RequiredChild(package, "spine");
        XNamespace ns = package.Name.Namespace;
        string opfDir = opfPath.Contains('/') ? opfPath[..opfPath.LastIndexOf('/')] : "";

        // Local-name lookalikes outside these exact containers are not part of
        // the publication's reading order or bibliographic metadata.
        var metadata = package.Elements(ns + "metadata").Take(2).ToArray();
        var manifest = manifestElement.Elements(ns + "item")
            .Where(item => item.Attribute("id") != null)
            .GroupBy(item => item.Attribute("id")!.Value, StringComparer.Ordinal)
            .Where(group => group.Count() == 1 && group.First().Attribute("href") != null)
            .ToDictionary(group => group.Key, group =>
            {
                XElement item = group.Single();
                return new ManifestItem(item.Attribute("href")!.Value, item.Attribute("media-type")?.Value,
                    item.Attribute("fallback")?.Value);
            }, StringComparer.Ordinal);
        string? outer = sink.Prefix;
        long perEntryCap = Math.Clamp(sink.Limits.MaxCharacters * 8, 4L * 1024 * 1024, 256L * 1024 * 1024);
        try
        {
            if (metadata.Length == 1)
            {
                sink.Section("metadata");
                foreach (XElement field in metadata[0].Elements().Where(field =>
                    (field.Name.Namespace == DublinCoreNamespace
                        || (ns == XNamespace.None && field.Name.Namespace == XNamespace.None))
                    && field.Name.LocalName is ("title" or "creator" or "language")).Take(10))
                {
                    if (field.Value.Trim() is { Length: > 0 } value) sink.Line(field.Name.LocalName + ": " + value);
                }
            }

            int chapter = 0;
            foreach (XElement itemref in spine.Elements(ns + "itemref"))
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (sink.Exhausted) break;
                if (chapter >= MaxChapters) { sink.Truncated = true; break; }
                chapter++; // Retain the physical spine slot even when its link is skipped.
                string? id = itemref.Attribute("idref")?.Value;
                if (id == null || !manifest.TryGetValue(id, out var item)) continue;
                // EPUB 3.3 §3.5.1: only an unsupported format uses its declared fallback.
                // Keep the original spine slot, not the alternative's position in the manifest.
                bool usingFallback = item.MediaType is not null && !item.IsDeclaredHtml;
                if (usingFallback)
                {
                    if (ResolveHtmlFallback(manifest, item, sink.Ct) is not { } alternative) continue;
                    item = alternative;
                }
                string rel = Uri.UnescapeDataString(item.Href.Split('#')[0]).Replace('\\', '/');
                if (usingFallback && (rel.Length == 0 || rel.StartsWith('/'))) continue;
                string? path = ArchiveExtractor.Normalize(opfDir.Length > 0 ? opfDir + "/" + rel : rel);
                if (path == null || !byName.TryGetValue(path, out ZipArchiveEntry? entry) || entry is null) continue;
                sink.Prefix = (outer == null ? "" : outer + " > ") + "Chapter " + chapter;
                using var bounded = new BoundedReadStream(entry.Open(), perEntryCap);
                using var reader = new StreamReader(bounded, Encoding.UTF8, true, 64 * 1024);
                HtmlExtractor.ReadHtml(reader, sink, null);
            }
        }
        finally
        {
            sink.Prefix = outer;
            sink.Section(null);
        }
    }

    private static ManifestItem? ResolveHtmlFallback(Dictionary<string, ManifestItem> manifest,
        ManifestItem item, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int hop = 0; hop < MaxFallbackHops; hop++)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Fallback is not { Length: > 0 } id || !seen.Add(id)
                || !manifest.TryGetValue(id, out ManifestItem? alternate)) return null;
            if (alternate.IsDeclaredHtml) return alternate;
            item = alternate;
        }
        return null;
    }

    private static XElement RequiredRoot(XDocument document, XNamespace expectedNamespace, string localName)
    {
        XElement? root = document.Root;
        // Older local EPUB projections also accepted namespace-free package wrappers.
        if (root is null || (root.Name != expectedNamespace + localName && root.Name != XNamespace.None + localName))
            throw new InvalidDataException("Unexpected EPUB XML root.");
        return root;
    }

    private static XElement RequiredChild(XElement parent, string localName)
    {
        XElement[] matches = parent.Elements(parent.Name.Namespace + localName).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException("Missing or ambiguous EPUB package section.");
    }

    private static XDocument? LoadXml(Dictionary<string, ZipArchiveEntry?> byName, string path)
    {
        if (!byName.TryGetValue(path, out ZipArchiveEntry? e) || e is null) return null;
        using var bounded = new BoundedReadStream(e.Open(), 8 * 1024 * 1024);
        using XmlReader xr = XmlReader.Create(bounded, XmlExtractor.SecureSettings());
        return XDocument.Load(xr);
    }
}
