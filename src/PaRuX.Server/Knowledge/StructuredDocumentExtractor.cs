using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Unicode;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Documents;
using DocumentFormat.OpenXml.Spreadsheet;
using SpreadsheetColumn = DocumentFormat.OpenXml.Spreadsheet.Column;
using DocumentFormat.OpenXml.Wordprocessing;
using ExcelDataReader;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace PaRuX.Server.Knowledge;

/// <summary>How far a file could be read.</summary>
public enum DocumentTier
{
    /// <summary>A structured parser read it (PDF, Office): positions are real page/sheet/slide/heading coordinates.</summary>
    Structured,
    /// <summary>Plain text with a detected encoding.</summary>
    Text,
    /// <summary>Not readable as text (images, video, unknown binaries): only name, type, size and dates are indexed.</summary>
    MetadataOnly,
    /// <summary>A reader exists but failed (corrupt, encrypted, too large): the reason is in <see cref="ExtractedDocument.Note"/>.</summary>
    Failed
}

/// <summary>Where a piece of text came from. Only the fields that apply are set.</summary>
public sealed record DocumentPosition(int? Page = null, string? Sheet = null, string? CellRange = null, int? Slide = null,
    string? Heading = null, long CharOffset = 0)
{
    // Extraction and local storage only: each element is one normalized member name within its own archive,
    // from outer to inner. The filesystem source and rendered citation are separate. Do not infer
    // this identity from Heading; member names can contain literal archive delimiters.
    internal ImmutableArray<string> ArchiveMemberPath { get; init; } = [];

    /// <summary>Human-readable citation such as "p. 4", "Sheet1!A1:F50", "slide 3", "§ Intro > Scope".</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Page.HasValue) parts.Add("p. " + Page.Value);
        if (Sheet != null) parts.Add(CellRange != null ? Sheet + "!" + CellRange : Sheet);
        if (Slide.HasValue) parts.Add("slide " + Slide.Value);
        if (!string.IsNullOrWhiteSpace(Heading)) parts.Add("§ " + Heading);
        return parts.Count == 0 ? "offset " + CharOffset : string.Join(", ", parts);
    }
}

public sealed record DocumentSegment(string Text, DocumentPosition Position);

public sealed record ExtractedDocument(
    string Path, DocumentTier Tier, IReadOnlyList<DocumentSegment> Segments, bool Truncated, string? Note, string? Extractor)
{
    // Internal match between a byte-proved extraction and the index hash; not citation metadata or public output.
    internal string? ProvenSnapshotSha256 { get; init; }

    public string FullText => string.Join("\n", Segments.Select(s => s.Text));
}

/// <summary>Resource limits; all configurable, none silent (a hit limit sets <see cref="ExtractedDocument.Truncated"/>).</summary>
public sealed record ExtractionLimits(
    long MaxCharacters = 20_000_000,
    int MaxSpreadsheetRows = 500_000,
    long MaxStructuredFileBytes = 1024L * 1024 * 1024,
    int SegmentCharacters = 8_000,
    int SpreadsheetRowsPerSegment = 40,
    IOcrEngine? Ocr = null,
    string? OcrLanguage = null,
    int MaxOcrPagesPerPdf = 60)
{
    public static ExtractionLimits Default { get; } = new();
}

public interface IDocumentExtractor
{
    string Name { get; }
    bool CanHandle(string path);
    ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct);
}

/// <summary>
/// Registry of extractors, first match wins. Any file ends in an explicit tier: structured, text (by sniffing, not only by
/// extension), metadata-only (unknown binaries are never interpreted as text) or failed (with a reason that never contains
/// document content). Documents are only read, never modified.
/// </summary>
public static class StructuredDocumentExtractor
{
    private static readonly IDocumentExtractor[] Extractors =
    [
        new PdfExtractor(), new WordExtractor(), new PresentationExtractor(), new OpenXmlSpreadsheetExtractor(),
        new LegacyWorkbookExtractor(),
        // Specific structured formats first, then the generic ones, then sniffed text.
        new DbcExtractor(), new AscTraceExtractor(), new BlfTraceExtractor(), new MsgExtractor(), new LegacyDocExtractor(), new LegacyPptExtractor(), new ArxmlExtractor(), new OdxExtractor(), new CddExtractor(), new A2lExtractor(),
        new ImageOcrExtractor(),
        .. GenericExtractors.All, new UniversalScriptExtractor(), new TextFileExtractor()
    ];

    public static IReadOnlyList<IDocumentExtractor> Registered => Extractors;

    public static ExtractedDocument Extract(string path, ExtractionLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= ExtractionLimits.Default;
        ct.ThrowIfCancellationRequested();
        FileInfo info;
        try { info = new FileInfo(path); if (!info.Exists) return Failed(path, "File not found.", null); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Failed(path, "File is not accessible: " + ex.GetType().Name, null); }

        foreach (IDocumentExtractor extractor in Extractors)
        {
            if (!extractor.CanHandle(path)) continue;
            if (extractor is not TextFileExtractor && info.Length > limits.MaxStructuredFileBytes)
                return Failed(path, "File is larger than the configured limit for structured parsing.", extractor.Name);
            try
            {
                ExtractedDocument result = extractor.Extract(path, limits, ct);
                // A reader that found nothing to read (scanned PDF, binary) still leaves the file findable by name and type.
                if (result.Tier == DocumentTier.MetadataOnly && result.Segments.Count == 0)
                {
                    ExtractedDocument meta = MetadataOnly(path, info);
                    return MacroAugmenter.Augment(path, meta with { Note = result.Note ?? meta.Note, Extractor = result.Extractor, Truncated = result.Truncated }, limits, ct);
                }
                return MacroAugmenter.Augment(path, result, limits, ct);   // an Office file with VBA macros is also a program: index its source
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Only the exception type is kept: a message can quote document content.
                return Failed(path, "Could not be read (" + ex.GetType().Name + "): corrupt, encrypted or unsupported.", extractor.Name);
            }
        }
        return MetadataOnly(path, info);
    }

    internal static ExtractedDocument Failed(string path, string note, string? extractor) =>
        new(path, DocumentTier.Failed, Array.Empty<DocumentSegment>(), false, note, extractor);

    internal static ExtractedDocument MetadataOnly(string path, FileInfo info)
    {
        string text = $"File: {Path.GetFileName(path)}\nType: {Path.GetExtension(path).TrimStart('.').ToLowerInvariant()}\n"
            + $"Size: {info.Length} bytes\nModified: {info.LastWriteTimeUtc:O}";
        return new ExtractedDocument(path, DocumentTier.MetadataOnly,
            new[] { new DocumentSegment(text, new DocumentPosition()) }, false, "Content is not readable as text; indexed by name and metadata only.", null);
    }


    /// <summary>A first row is a header unless every field is a number (same rule the CSV extractor uses).</summary>
    public static bool IsHeaderRow(IEnumerable<string> fields)
    {
        foreach (string f in fields)
        {
            if (f.Length == 0 || !double.TryParse(f, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) return true;
        }
        return false;
    }

    /// <summary>Renders one sparse row as <c>Header=value | Header=value</c>; empty cells are omitted, unnamed columns fall back to their letter.</summary>
    public static string RenderHeaderedRow(IEnumerable<(int Col, string Value)> cells, IReadOnlyDictionary<int, string> header)
    {
        var parts = new List<string>();
        foreach ((int col, string value) in cells)
        {
            if (value.Length == 0) continue;
            string h = header.TryGetValue(col, out string? name) && name.Length > 0 ? name : ColumnName(Math.Max(1, col));
            parts.Add(h + "=" + value);
        }
        return string.Join(" | ", parts);
    }

    /// <summary>1 -> A, 27 -> AA.</summary>
    public static string ColumnName(int oneBased)
    {
        var sb = new StringBuilder();
        for (int n = oneBased; n > 0; n = (n - 1) / 26) sb.Insert(0, (char)('A' + (n - 1) % 26));
        return sb.ToString();
    }
}

// ------------------------------------------------------------------------------------------------------------------ PDF
internal sealed class PdfExtractor : IDocumentExtractor
{
    public string Name => "pdf";
    public bool CanHandle(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        using PdfDocument document = PdfDocument.Open(path);
        return ReadPages(path, limits, ct, document, maximumPages: null);
    }

    internal ExtractedDocument ReadHeldTextLayer(Stream stream, string path, ExtractionLimits limits,
        int maximumPages, CancellationToken ct, out bool pageLimitReached)
    {
        ct.ThrowIfCancellationRequested();
        Span<byte> header = stackalloc byte[5];
        stream.ReadExactly(header);
        if (!header.SequenceEqual("%PDF-"u8)) throw new InvalidDataException("Not a PDF document.");
        stream.Position = 0;
        using PdfDocument document = PdfDocument.Open(new BorrowedPdfStream(stream, ct));
        pageLimitReached = document.NumberOfPages > maximumPages;
        // No OCR (including no OCR discovery) can be supplied on the held Office path.
        return ReadPages(path, limits with { Ocr = null }, ct, document, maximumPages);
    }

    // PdfPig owns its view, not the connector's file lease. Keep cancellation
    // observable while PdfPig reads or seeks, including before the first page.
    private sealed class BorrowedPdfStream(Stream source, CancellationToken ct) : Stream
    {
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position
        {
            get => source.Position;
            set { ct.ThrowIfCancellationRequested(); source.Position = value; }
        }
        public override int Read(byte[] buffer, int offset, int count)
        { ct.ThrowIfCancellationRequested(); return source.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer)
        { ct.ThrowIfCancellationRequested(); return source.Read(buffer); }
        public override int ReadByte()
        { ct.ThrowIfCancellationRequested(); return source.ReadByte(); }
        public override long Seek(long offset, SeekOrigin origin)
        { ct.ThrowIfCancellationRequested(); return source.Seek(offset, origin); }
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private ExtractedDocument ReadPages(string path, ExtractionLimits limits, CancellationToken ct,
        PdfDocument document, int? maximumPages)
    {
        var segments = new List<DocumentSegment>();
        long total = 0, offset = 0;
        bool truncated = false;
        int emptyPages = 0, pages = 0;
        var emptyPageNumbers = new List<int>();
        bool pageLimitReached = maximumPages is int bound && document.NumberOfPages > bound;
        var willingPages = pageLimitReached
            ? Enumerable.Range(1, maximumPages!.Value).Select(number => document.GetPage(number))
            : document.GetPages();
        foreach (var page in willingPages)
        {
            ct.ThrowIfCancellationRequested();
            pages++;
            string text;
            try { text = ContentOrderTextExtractor.GetText(page); }
            catch (Exception ex) when (maximumPages is null && ex is not OperationCanceledException) { text = page.Text; }
            text = text.Trim();
            if (text.Length == 0) { emptyPages++; emptyPageNumbers.Add(page.Number); continue; }
            if (total + text.Length > limits.MaxCharacters) { text = text[..(int)Math.Max(0, limits.MaxCharacters - total)]; truncated = true; }
            segments.Add(new DocumentSegment(text, new DocumentPosition(Page: page.Number, CharOffset: offset)));
            total += text.Length; offset += text.Length + 1;
            if (truncated) break;
        }
        string? note = emptyPages > 0 && emptyPages == pages
            ? "No text layer (scanned PDF); OCR is not enabled, so only the file name is searchable."
            : emptyPages > 0 ? emptyPages + " of " + pages + " pages have no text layer." : null;
        if (emptyPages > 0 && limits.Ocr is { } ocr)
        {
            OcrAvailability availability = ocr.CheckAvailability();
            if (!availability.Available)
                note = (emptyPages == pages ? "Scanned PDF (no text layer)" : emptyPages + " of " + pages + " pages have no text layer")
                    + "; OCR is unavailable (" + (availability.Reason ?? "unknown reason") + "), so those pages are not searchable.";
            else
            {
                List<int> toRead = emptyPageNumbers.Take(Math.Max(0, limits.MaxOcrPagesPerPdf)).ToList();
                IReadOnlyList<OcrPageResult> recognised = ocr.RecognizePdfPages(path, toRead, limits.OcrLanguage, ct);
                int ok = 0, blank = 0, failedPages = 0;
                foreach (OcrPageResult r in recognised)
                {
                    string t = r.Text.Trim();
                    if (!r.Ok) { failedPages++; continue; }
                    if (t.Length == 0) { blank++; continue; }
                    if (total + t.Length > limits.MaxCharacters) { truncated = true; break; }
                    segments.Add(new DocumentSegment(t, new DocumentPosition(Page: r.Page, Heading: "OCR", CharOffset: offset)));
                    total += t.Length; offset += t.Length + 1; ok++;
                }
                segments.Sort((a, b) => (a.Position.Page ?? 0).CompareTo(b.Position.Page ?? 0));
                int skippedByCap = emptyPageNumbers.Count - toRead.Count;
                note = "OCR read " + ok + " of " + emptyPages + " pages without a text layer"
                    + (blank > 0 ? "; " + blank + " had no recognisable text" : string.Empty)
                    + (failedPages > 0 ? "; " + failedPages + " could not be recognised" : string.Empty)
                    + (skippedByCap > 0 ? "; " + skippedByCap + " were beyond the OCR page limit" : string.Empty) + ".";
                if (ok == 0) note = (emptyPages == pages ? "Scanned PDF: " : string.Empty) + note + " Only the file name is searchable.";
            }
        }
        DocumentTier tier = segments.Count == 0 ? DocumentTier.MetadataOnly : DocumentTier.Structured;
        return new ExtractedDocument(path, tier, segments, truncated || pageLimitReached, note, Name);
    }
}

// ------------------------------------------------------------------------------------------------------------------ Word
internal sealed class WordExtractor : IDocumentExtractor
{
    internal const string PriorName = "docx";
    internal const string RevisionsOnlyName = "docx-current-revisions-v1";
    internal const string DirectRunVisibilityName = "docx-directly-visible-runs-v2";
    internal const string AlternateVisibilityName = "docx-unresolved-alternates-omitted-v3";
    internal const string DirectOutlineName = "docx-outline-levels-v4";
    internal const string BlockControlName = "docx-style-outlines-v5";
    internal const string CurrentName = "docx-stored-table-controls-v6";
    private const int MaximumStylePartBytes = 1024 * 1024;
    private const int MaximumStyleXmlNodes = 32_768;
    private const int MaximumStyleXmlDepth = 64;
    private const int MaximumParagraphStyles = 4096;
    private const int MaximumStyleDepth = 32;
    private const int MaximumControlDepth = 16;

    public string Name => CurrentName;
    public bool CanHandle(string path) => Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm";

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        var segments = new List<DocumentSegment>();
        var headings = new List<(int Level, string Text)>();
        var buffer = new StringBuilder();
        long offset = 0, sectionStart = 0;
        bool truncated = false;
        using WordprocessingDocument document = WordprocessingDocument.Open(path, false);
        var styles = ReadParagraphStyles(document.MainDocumentPart, ct);

        void Flush()
        {
            if (buffer.Length == 0) return;
            // Each block has exactly one canonical separator. No platform
            // line ending or trailing delimiter can distort citation offsets.
            segments.Add(new DocumentSegment(buffer.ToString(0, buffer.Length - 1),
                new DocumentPosition(Heading: headings.Count == 0 ? null : string.Join(" > ", headings.Select(heading => heading.Text)), CharOffset: sectionStart)));
            buffer.Clear();
        }

        int Remaining() => limits.MaxCharacters <= offset ? 0
            : (int)Math.Min(int.MaxValue, limits.MaxCharacters - offset);

        void Append(string text)
        {
            if (buffer.Length == 0) sectionStart = offset;
            buffer.Append(text).Append('\n');
            offset += (long)text.Length + 1;
            // Prefer a complete paragraph or table row over splitting an
            // authored field at the soft target segment boundary.
            if (buffer.Length >= limits.SegmentCharacters) Flush();
        }

        IEnumerable<OpenXmlElement> blocks = document.MainDocumentPart?.Document?.Body?.ChildElements ?? Enumerable.Empty<OpenXmlElement>();
        foreach (OpenXmlElement block in ReadStoredChildren<SdtBlock, SdtContentBlock, OpenXmlElement>(blocks, 0, ct, static node =>
            node is Paragraph or DocumentFormat.OpenXml.Wordprocessing.Table))
        {
            ct.ThrowIfCancellationRequested();
            if (block is Paragraph paragraph)
            {
                if (!WordCurrentText.TryReadTrimmed(paragraph, Remaining(), ct, out string text))
                {
                    truncated = true;
                    break;
                }
                if (text.Length == 0) continue;
                int level = HeadingLevel(paragraph, styles);
                if (level > 0)
                {
                    Flush();
                    while (headings.Count > 0 && headings[^1].Level >= level) headings.RemoveAt(headings.Count - 1);
                    headings.Add((level, text));
                }
                Append(text);
            }
            else if (block is DocumentFormat.OpenXml.Wordprocessing.Table table)
            {
                foreach (TableRow row in ReadStoredChildren<SdtRow, SdtContentRow, TableRow>(table.ChildElements, 0, ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!TryReadRow(row, Remaining(), ct, out string line))
                    {
                        truncated = true;
                        break;
                    }
                    if (line.Length > 0) Append(line);
                }
                if (truncated) break;
            }
        }
        Flush();
        string? note = truncated ? "Word extraction reached the configured text limit before admitting a complete paragraph or table row." : null;
        return new ExtractedDocument(path, segments.Count == 0 ? DocumentTier.MetadataOnly : DocumentTier.Structured, segments, truncated, note, Name);
    }

    private static IEnumerable<TElement> ReadStoredChildren<TControl, TContent, TElement>(
        IEnumerable<OpenXmlElement> children, int depth, CancellationToken ct, Func<TElement, bool>? admit = null)
        where TControl : OpenXmlElement where TContent : OpenXmlElement where TElement : OpenXmlElement
    {
        foreach (OpenXmlElement child in children)
        {
            ct.ThrowIfCancellationRequested();
            if (child is TElement element && (admit is null || admit(element)))
            {
                yield return element;
                continue;
            }

            // Only a typed saved control at the expected Word level is a wrapper. In particular,
            // metadata, bindings, alternate branches and placeholder text are
            // not document content and do not authorize any additional reads.
            if (child is not TControl control || depth == MaximumControlDepth) continue;
            TContent? stored = null;
            bool ambiguous = false, hasProperties = false, hasEndProperties = false;
            foreach (OpenXmlElement member in control.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                if (member is TContent block && stored is null) stored = block;
                else if (member is SdtProperties properties && !hasProperties)
                {
                    hasProperties = true;
                    // Even malformed/duplicate placeholder flags are not
                    // evidence that stored example text was authored content.
                    if (properties.Elements<ShowingPlaceholder>().Any())
                    {
                        ambiguous = true;
                        break;
                    }
                }
                else if (member is SdtEndCharProperties && !hasEndProperties) hasEndProperties = true;
                else
                {
                    ambiguous = true;
                    break;
                }
            }

            if (!ambiguous && stored is not null)
                foreach (TElement nested in ReadStoredChildren<TControl, TContent, TElement>(
                    stored.ChildElements, depth + 1, ct, admit))
                    yield return nested;
        }
    }

    private static bool TryReadRow(TableRow row, int limit, CancellationToken ct, out string text)
    {
        var line = new StringBuilder();
        int separators = 0;
        text = string.Empty;
        foreach (TableCell cell in ReadStoredChildren<SdtCell, SdtContentCell, TableCell>(row.ChildElements, 0, ct))
        {
            ct.ThrowIfCancellationRequested();
            int available = Math.Max(0, limit - line.Length - separators);
            if (!WordCurrentText.TryReadTrimmed(cell, available, ct, out string value)) return false;
            if (value.Length != 0)
            {
                line.Append('\t', separators).Append(value);
                separators = 0;
            }
            // Leading and interior empty cells keep their separators. Trailing
            // empty columns provide no text and must not spend the row budget.
            if (separators < int.MaxValue) separators++;
        }
        text = line.ToString();
        return true;
    }

    private sealed record ParagraphStyleOutline(int? Level, string? Parent);

    private static Dictionary<string, ParagraphStyleOutline?>? ReadParagraphStyles(MainDocumentPart? main, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var result = new Dictionary<string, ParagraphStyleOutline?>(StringComparer.Ordinal);
            if (main?.StyleDefinitionsPart is not { } part) return result;

            // This part is optional. Verify actual decompressed bytes, nodes
            // and nesting before materializing any style XML or using its labels.
            using var stream = part.GetStream(FileMode.Open, FileAccess.Read);
            using var bytes = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = stream.Read(chunk, 0, Math.Min(chunk.Length, MaximumStylePartBytes + 1 - (int)bytes.Length));
                if (read == 0) break;
                if (bytes.Length + read > MaximumStylePartBytes) return null;
                bytes.Write(chunk, 0, read);
            }
            var settings = XmlExtractor.SecureSettings();
            settings.MaxCharactersInDocument = MaximumStylePartBytes;
            bytes.Position = 0;
            using (var verifier = XmlReader.Create(bytes, settings))
            {
                int nodes = 0;
                while (verifier.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (verifier.Depth > MaximumStyleXmlDepth || ++nodes > MaximumStyleXmlNodes) return null;
                }
            }

            bytes.Position = 0;
            using var reader = XmlReader.Create(bytes, settings);
            if (XDocument.Load(reader).Root is not { } root || root.Name.LocalName != "styles"
                || root.Name.NamespaceName is not ("http://schemas.openxmlformats.org/wordprocessingml/2006/main"
                    or "http://purl.oclc.org/ooxml/wordprocessingml/main")) return null;
            XNamespace ns = root.Name.Namespace;
            int count = 0;
            foreach (XElement style in root.Elements(ns + "style"))
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MaximumParagraphStyles) return null;
                if ((string?)style.Attribute(ns + "type") != "paragraph"
                    || (string?)style.Attribute(ns + "styleId") is not { Length: > 0 and <= 256 } id)
                    continue;
                var properties = style.Elements(ns + "pPr").Take(2).ToArray();
                var outlines = properties.SelectMany(item => item.Elements(ns + "outlineLvl")).Take(2).ToArray();
                var parents = style.Elements(ns + "basedOn").Take(2).ToArray();
                string? parent = (string?)parents.FirstOrDefault()?.Attribute(ns + "val");
                int? level = outlines.Length == 1 ? ReadOutlineValue((string?)outlines[0].Attribute(ns + "val")) : null;
                var entry = properties.Length > 1 || outlines.Length > 1 || (outlines.Length == 1 && level is null)
                    || parents.Length > 1 || (parents.Length == 1 && parent is not { Length: > 0 and <= 256 })
                    ? null : new ParagraphStyleOutline(level, parent);
                if (!result.TryAdd(id, entry)) result[id] = null;
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException
            or OpenXmlPackageException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            // The body and direct paragraph outlines are still readable. An
            // unavailable style part cannot prove any convention-based titles.
            return null;
        }
    }

    private static int? ReadOutlineValue(string? outline) =>
        int.TryParse(outline, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int value) && value is >= 0 and <= 9
            ? value : null;

    private static int HeadingLevel(Paragraph paragraph, Dictionary<string, ParagraphStyleOutline?>? styles)
    {
        // Word outline levels are zero-based; 9 explicitly marks body text,
        // overriding any declared or conventional heading style.
        if (paragraph.ParagraphProperties?.OutlineLevel is { } direct
            && ReadOutlineValue(direct.Val?.InnerText) is int directLevel)
            return directLevel == 9 ? 0 : directLevel + 1;

        string? style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (style is not { Length: > 0 and <= 256 }) return 0;
        if (styles is { Count: > 0 } && styles.ContainsKey(style))
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            string? candidate = style;
            while (candidate is not null && styles.TryGetValue(candidate, out var definition))
            {
                if (definition is null || visited.Count == MaximumStyleDepth || !visited.Add(candidate)) return 0;
                if (definition.Level is int inherited) return inherited == 9 ? 0 : inherited + 1;
                candidate = definition.Parent;
            }
        }
        if (styles is null) return 0;
        if (style.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 1;
        if (style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && int.TryParse(style[7..], out int level))
            return Math.Clamp(level, 1, 9);
        return 0;
    }
}

// ------------------------------------------------------------------------------------------------------------------ PowerPoint
internal sealed class PresentationExtractor : IDocumentExtractor
{
    internal const string VisibilityOnlyName = "pptx-visible-slides-v2";
    internal const string LiveSlidesName = "pptx-verified-live-slides-v3";
    internal const string CurrentName = "pptx-owned-slide-and-note-text-v4";
    public string Name => CurrentName;
    public bool CanHandle(string path) => Path.GetExtension(path).ToLowerInvariant() is ".pptx" or ".pptm";

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        var segments = new List<DocumentSegment>();
        long total = 0, offset = 0;
        bool truncated = false, unverifiedDrawing = false;
        using PresentationDocument document = PresentationDocument.Open(path, false);
        IReadOnlyList<SlidePart> live = PresentationSdkText.ResolveLiveSlides(document.PresentationPart, ct);
        for (int position = 0; position < live.Count; position++)
        {
            ct.ThrowIfCancellationRequested();
            SlidePart part = live[position];
            var slide = part.Slide ?? throw new InvalidDataException("The presentation is missing a slide.");
            // Keep the live slide's original ordinal but don't read body or notes from hidden slides.
            if (!PresentationSdkText.IsSlideVisible(slide)) continue;
            var sb = new StringBuilder();
            int remaining = (int)Math.Clamp(limits.MaxCharacters - total, 0, int.MaxValue);
            bool drawingTruncated = false;
            PresentationSdkText.WriteOwnedDrawingText(slide, sb, remaining, ref drawingTruncated, ref unverifiedDrawing, ct);
            if (drawingTruncated) { truncated = true; break; }
            if (part.NotesSlidePart?.NotesSlide is { } notes)
            {
                const string heading = "[Notes]";
                int headingCost = heading.Length + Environment.NewLine.Length;
                var noteText = new StringBuilder();
                bool notesTruncated = false;
                PresentationSdkText.WriteOwnedNotesText(notes, noteText, Math.Max(0, remaining - sb.Length - headingCost),
                    ref notesTruncated, ref unverifiedDrawing, ct);
                if (notesTruncated) { truncated = true; break; }
                if (!string.IsNullOrWhiteSpace(noteText.ToString())) sb.AppendLine(heading).Append(noteText);
            }
            string slideText = sb.ToString().TrimEnd();
            if (slideText.Length == 0) continue;
            if (total + slideText.Length > limits.MaxCharacters) { truncated = true; break; }
            segments.Add(new DocumentSegment(slideText, new DocumentPosition(Slide: position + 1, CharOffset: offset)));
            total += slideText.Length; offset += slideText.Length + 1;
        }
        return new ExtractedDocument(path, segments.Count == 0 ? DocumentTier.MetadataOnly : DocumentTier.Structured,
            segments, truncated, unverifiedDrawing ? "Some slide drawing objects did not have verified text ownership and were skipped." : null, Name);
    }
}

// ------------------------------------------------------------------------------------------------------------------ XLSX (A1 coordinates)
internal sealed class OpenXmlSpreadsheetExtractor : IDocumentExtractor
{
    internal const string PriorName = "xlsx";
    internal const string SheetVisibilityOnlyName = "xlsx-visible-sheets-v1";
    internal const string AnchoredCellsName = "xlsx-anchored-cells-v2";
    internal const string CellVisibilityName = "xlsx-visible-cells-v3";
    internal const string DirectTextVisibilityName = "xlsx-visible-text-v4";
    internal const string CurrentName = "xlsx-visible-text-v5";
    private const int MaxWorksheetColumn = 16_384, MaxWorksheetRow = 1_048_576;
    public string Name => CurrentName;
    public bool CanHandle(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        var segments = new List<DocumentSegment>();
        long total = 0, offset = 0;
        int rowsSeen = 0;
        bool truncated = false, omittedCoordinates = false, omittedVisibility = false, omittedStyle = false;
        using SpreadsheetDocument document = SpreadsheetDocument.Open(path, false);
        WorkbookPart workbook = document.WorkbookPart ?? throw new InvalidDataException("No workbook part.");
        Workbook workbookRoot = workbook.Workbook ?? throw new InvalidDataException("No workbook root.");
        var cellVisibility = ReadDirectCellStyles(workbook.WorkbookStylesPart, ct);
        string[] shared = workbook.SharedStringTablePart is { } sharedPart
            ? (sharedPart.SharedStringTable ?? throw new InvalidDataException("No shared-string table root."))
                .Elements<SharedStringItem>().Select(item => ReadCellString(item, ct)).ToArray()
            : Array.Empty<string>();
        foreach (Sheet sheet in workbookRoot.Sheets?.Elements<Sheet>() ?? Enumerable.Empty<Sheet>())
        {
            ct.ThrowIfCancellationRequested();
            // The saved state is explicit workbook metadata. Skip a non-visible
            // or malformed state before opening the corresponding sheet part.
            if (sheet.State is { } state && state.InnerText != "visible") continue;
            if (workbook.GetPartById(sheet.Id!) is not WorksheetPart part) continue;
            string sheetName = sheet.Name?.Value ?? "Sheet";
            var block = new List<string>();
            int firstSegment = segments.Count, observedRow = 0;
            long sheetStart = total, sheetOffset = offset;
            bool conflictingRows = false, conflictingVisibility = false, sawRows = false;
            bool sawSheetFormat = false, defaultRowHidden = false;
            int[]? hiddenColumns = null;
            int columnDeclarations = 0;
            int firstRow = 0, lastRow = 0, minCol = MaxWorksheetColumn, maxCol = 1;
            Dictionary<int, string>? header = null;
            bool headerChecked = false;

            void Flush()
            {
                if (block.Count == 0) return;
                string text = string.Join("\n", block);
                segments.Add(new DocumentSegment(text, new DocumentPosition(Sheet: sheetName,
                    CellRange: StructuredDocumentExtractor.ColumnName(minCol) + firstRow + ":"
                        + StructuredDocumentExtractor.ColumnName(maxCol) + lastRow, CharOffset: offset)));
                offset += text.Length + 1;
                block.Clear(); minCol = MaxWorksheetColumn; maxCol = 1;
            }

            using OpenXmlReader reader = OpenXmlReader.Create(part);
            while (reader.Read())
            {
                if (!reader.IsStartElement) continue;
                if (reader.ElementType == typeof(SheetFormatProperties) && reader.Depth == 1)
                {
                    ct.ThrowIfCancellationRequested();
                    var format = (SheetFormatProperties)reader.LoadCurrentElement()!;
                    if (sawRows || sawSheetFormat || !TryReadVisibility(format.ZeroHeight, null, false, out defaultRowHidden))
                    {
                        conflictingVisibility = true;
                        break;
                    }
                    sawSheetFormat = true;
                    continue;
                }
                if (reader.ElementType == typeof(SpreadsheetColumn) && reader.Depth == 2)
                {
                    ct.ThrowIfCancellationRequested();
                    var column = (SpreadsheetColumn)reader.LoadCurrentElement()!;
                    if (sawRows || ++columnDeclarations > MaxWorksheetColumn
                        || !TryReadVisibility(column.Hidden, column.Width, false, out bool hidden))
                    {
                        conflictingVisibility = true;
                        break;
                    }
                    if (!hidden) continue;
                    if (!TryColumnIndex(column.Min, out int first) || !TryColumnIndex(column.Max, out int last) || first > last)
                    {
                        conflictingVisibility = true;
                        break;
                    }
                    // Union overlapping hidden intervals without walking each range separately.
                    hiddenColumns ??= new int[MaxWorksheetColumn + 2];
                    hiddenColumns[first]++;
                    hiddenColumns[last + 1]--;
                    continue;
                }
                if (reader.ElementType != typeof(Row)) continue;
                ct.ThrowIfCancellationRequested();
                if (!sawRows && hiddenColumns is not null)
                    for (int column = 1; column <= MaxWorksheetColumn; column++)
                        hiddenColumns[column] += hiddenColumns[column - 1];
                sawRows = true;
                // Budgets belong to the workbook, not a visible-text block or an individual sheet.
                // Include the eventual newline between every pair of emitted rows.
                long remaining = limits.MaxCharacters - total - (total == 0 ? 0 : 1);
                if (rowsSeen >= limits.MaxSpreadsheetRows || remaining <= 0) { truncated = true; break; }
                rowsSeen++;
                var row = (Row)reader.LoadCurrentElement()!;
                var located = LocateCells(row, ct, out int rowNumber, ref omittedCoordinates);
                if (rowNumber > 0)
                {
                    if (rowNumber <= observedRow)
                    {
                        omittedCoordinates = conflictingRows = true;
                        break;
                    }
                    observedRow = rowNumber;
                }
                if (!TryReadVisibility(row.Hidden, row.Height, defaultRowHidden, out bool hiddenRow))
                {
                    omittedVisibility = true;
                    continue;
                }
                if (hiddenRow) continue;
                var cells = new List<(int Col, string Value)>();
                long literalCharacters = 0;
                foreach (var (cell, column, _) in located)
                {
                    ct.ThrowIfCancellationRequested();
                    if (hiddenColumns is not null && hiddenColumns[column] > 0) continue;
                    if (cell.StyleIndex is { } style)
                    {
                        if (cellVisibility is null || !TryStyleIndex(style.InnerText, out int index)
                            || index >= cellVisibility.Length || cellVisibility[index] is null)
                        {
                            omittedStyle = true;
                            continue;
                        }
                        if (cellVisibility[index] == false) continue;
                    }
                    string value = CellText(cell, shared, ct);
                    if (value.Length == 0) continue;
                    literalCharacters += value.Length;
                    if (literalCharacters > remaining) { truncated = true; break; }
                    cells.Add((column, value));
                }
                if (truncated) break;
                if (cells.Count == 0) continue;

                bool headerRow = !headerChecked && StructuredDocumentExtractor.IsHeaderRow(cells.Select(c => c.Value));
                if (!TryRenderRow(cells, header, headerRow, remaining, out string line))
                {
                    // Keep complete earlier rows and their source ranges, rather than publishing
                    // a truncated field under a citation for a row we did not fully read.
                    truncated = true;
                    break;
                }
                if (headerRow)
                {
                    header = new Dictionary<int, string>();
                    foreach (var cell in cells) header[cell.Col] = cell.Value;
                }
                headerChecked = true;
                if (block.Count == 0) firstRow = lastRow = rowNumber;
                firstRow = Math.Min(firstRow, rowNumber);
                lastRow = Math.Max(lastRow, rowNumber);
                minCol = Math.Min(minCol, cells.Min(c => c.Col));
                maxCol = Math.Max(maxCol, cells.Max(c => c.Col));
                block.Add(line);
                total += line.Length + (total == 0 ? 0 : 1);
                if (block.Count >= limits.SpreadsheetRowsPerSegment) Flush();
            }
            if (conflictingRows || conflictingVisibility)
            {
                // A contradictory row or visibility declaration can invalidate
                // text already gathered in this sheet. Never publish that range.
                omittedVisibility |= conflictingVisibility;
                segments.RemoveRange(firstSegment, segments.Count - firstSegment);
                total = sheetStart;
                offset = sheetOffset;
            }
            else Flush();
            if (truncated) break;
        }
        string? note = truncated ? "Workbook extraction reached a configured row or text limit." : null;
        if (omittedCoordinates)
            note = (note is null ? "" : note + " ") + "Workbook omitted ambiguous cell coordinates.";
        if (omittedVisibility)
            note = (note is null ? "" : note + " ") + "Workbook omitted ambiguous row or column visibility.";
        if (omittedStyle)
            note = (note is null ? "" : note + " ") + "Workbook omitted cells with ambiguous direct styles.";
        return new ExtractedDocument(path, segments.Count == 0 ? DocumentTier.MetadataOnly : DocumentTier.Structured,
            segments, truncated, note, Name);
    }

    private static bool TryStyleIndex(string? text, out int value) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out value) && value >= 0;

    // Only the directly applied, canonical all-blank format is interpreted.
    // Unknown cell styles do not prove that the stored value is visible.
    private static bool?[]? ReadDirectCellStyles(WorkbookStylesPart? part, CancellationToken ct)
    {
        if (part is null) return null;
        const int maxStyles = 65_536;
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        ct.ThrowIfCancellationRequested();
        try
        {
            using Stream stream = part.GetStream(FileMode.Open, FileAccess.Read);
            using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 4 * 1024 * 1024
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name != ns + "styleSheet") return null;
            var formats = root.Elements(ns + "numFmts").Take(2).ToArray();
            var cells = root.Elements(ns + "cellXfs").Take(2).ToArray();
            if (formats.Length > 1 || cells.Length != 1) return null;
            Dictionary<int, bool?> custom = new();
            int formatCount = 0;
            foreach (var format in formats.FirstOrDefault()?.Elements() ?? Enumerable.Empty<XElement>())
            {
                ct.ThrowIfCancellationRequested();
                if (++formatCount > maxStyles || format.Name != ns + "numFmt"
                    || !TryStyleIndex((string?)format.Attribute("numFmtId"), out int id)
                    || id < 164 || format.Attribute("formatCode") is not { } code) return null;
                if (!custom.TryAdd(id, code.Value == ";;;")) custom[id] = null;
            }

            List<bool?> visible = new();
            foreach (var cell in cells[0].Elements())
            {
                ct.ThrowIfCancellationRequested();
                if (visible.Count >= maxStyles || cell.Name != ns + "xf") return null;
                var apply = (string?)cell.Attribute("applyNumberFormat");
                if (apply is null or "0" or "false")
                {
                    visible.Add(true);
                    continue;
                }
                if (apply is not ("1" or "true")
                    || !TryStyleIndex((string?)cell.Attribute("numFmtId"), out int id))
                    visible.Add(null);
                else if (id < 164) visible.Add(true);
                else visible.Add(custom.TryGetValue(id, out bool? hidden) && hidden is bool known ? !known : null);
            }
            return visible.ToArray();
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static bool TryColumnIndex(UInt32Value? value, out int column) =>
        int.TryParse(value?.InnerText, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out column)
        && column is >= 1 and <= MaxWorksheetColumn;

    private static bool TryReadVisibility(BooleanValue? value, DoubleValue? size, bool defaultHidden, out bool hidden)
    {
        hidden = defaultHidden;
        switch (value?.InnerText?.Trim())
        {
            case null: break;
            case "0": case "false": hidden = false; break;
            case "1": case "true": hidden = true; break;
            default: return false;
        }
        if (size is not null)
        {
            if (!double.TryParse(size.InnerText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double measured)
                || !double.IsFinite(measured) || measured < 0) return false;
            hidden |= measured == 0;
        }
        return true;
    }

    private static bool TryRenderRow(List<(int Col, string Value)> cells, IReadOnlyDictionary<int, string>? header,
        bool headerRow, long remaining, out string line)
    {
        var buffer = new StringBuilder();
        line = string.Empty;
        bool Append(string value)
        {
            if (value.Length > remaining - buffer.Length) return false;
            buffer.Append(value);
            return true;
        }

        if (headerRow && !Append("columns: ")) return false;
        bool first = true;
        foreach ((int column, string value) in cells)
        {
            if (!first && !Append(headerRow || header != null ? " | " : "\t")) return false;
            first = false;
            if (header != null &&
                (!Append(header.TryGetValue(column, out string? name) ? name : StructuredDocumentExtractor.ColumnName(column))
                    || !Append("="))) return false;
            if (!Append(value)) return false;
        }
        line = buffer.ToString();
        return true;
    }

    private static string CellText(Cell cell, string[] shared, CancellationToken ct)
    {
        if (cell.DataType?.Value == CellValues.SharedString)
        {
            string? reference = cell.CellValue?.Text;
            if (string.IsNullOrWhiteSpace(reference)) return string.Empty;
            if (int.TryParse(reference, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int index) && index >= 0 && index < shared.Length)
                return shared[index].Trim();

            // The on-disk number is a string-table index, not the value evidenced by this cell.
            throw new InvalidDataException("The workbook has an unresolved shared-string cell.");
        }
        if (cell.DataType?.Value == CellValues.InlineString) return ReadCellString(cell.InlineString, ct).Trim();
        return cell.CellValue?.Text?.Trim() ?? string.Empty;
    }

    // Phonetic runs are separate annotations, not the cell's displayed string.
    // Keep only immediate text and rich-run text, in order and with saved spacing.
    private static string ReadCellString(OpenXmlElement? element, CancellationToken ct)
    {
        if (element is null) return string.Empty;
        var value = new StringBuilder();
        foreach (OpenXmlElement child in element.ChildElements)
        {
            ct.ThrowIfCancellationRequested();
            if (child is DocumentFormat.OpenXml.Spreadsheet.Text literal)
                value.Append(literal.Text);
            else if (child is DocumentFormat.OpenXml.Spreadsheet.Run run)
                foreach (var text in run.Elements<DocumentFormat.OpenXml.Spreadsheet.Text>())
                {
                    ct.ThrowIfCancellationRequested();
                    value.Append(text.Text);
                }
        }
        return value.ToString();
    }

    private static List<(Cell Cell, int Column, bool Implicit)> LocateCells(Row row, CancellationToken ct, out int rowNumber,
        ref bool omitted)
    {
        rowNumber = 0;
        if (row.RowIndex is { } declared &&
            (!int.TryParse(declared.InnerText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out rowNumber)
             || rowNumber is < 1 or > MaxWorksheetRow))
        {
            omitted = true;
            rowNumber = 0;
            return [];
        }

        bool anchored = row.RowIndex is not null;
        bool implicitAllowed = anchored;
        int cursor = 0;
        var cells = new List<(Cell Cell, int Column, bool Implicit)>();
        HashSet<int>? observed = null, duplicate = null;
        int visited = 0;
        foreach (Cell cell in row.Elements<Cell>())
        {
            ct.ThrowIfCancellationRequested();
            if (++visited > MaxWorksheetColumn)
            {
                omitted = true;
                if (!anchored) rowNumber = 0;
                return [];
            }
            if (cell.CellReference is null)
            {
                if (++cursor > MaxWorksheetColumn) implicitAllowed = false;
                cells.Add((cell, cursor, true));
                continue;
            }
            if (!TryParseCellReference(cell.CellReference.Value ?? "", out int column, out int explicitRow))
            {
                implicitAllowed = false;
                omitted = true;
                continue;
            }
            if (rowNumber == 0) rowNumber = explicitRow;
            if (explicitRow != rowNumber)
            {
                omitted = true;
                if (!anchored)
                {
                    rowNumber = 0;
                    return []; // Conflicting row evidence without an explicit row anchor.
                }
                implicitAllowed = false;
                continue;
            }
            if (column <= cursor)
            {
                implicitAllowed = false;
                // A normal ascending row does not need a second address index.
                if (observed is null)
                {
                    observed = new HashSet<int>();
                    foreach (var earlier in cells)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!earlier.Implicit) observed.Add(earlier.Column);
                    }
                }
            }
            cursor = column;
            if (observed?.Add(column) == false)
            {
                (duplicate ??= new()).Add(column);
                omitted = true;
            }
            cells.Add((cell, column, false));
        }

        if (!implicitAllowed || duplicate is not null)
            omitted |= cells.RemoveAll(cell =>
            {
                ct.ThrowIfCancellationRequested();
                return (cell.Implicit && !implicitAllowed) || duplicate?.Contains(cell.Column) == true;
            }) != 0;
        return cells;
    }

    private static bool TryParseCellReference(string reference, out int column, out int row)
    {
        column = row = 0;
        if (reference.Length is < 2 or > 10) return false;
        int split = 0;
        while (split < reference.Length && reference[split] is >= 'A' and <= 'Z')
        {
            if (split == 3) return false;
            column = column * 26 + reference[split++] - 'A' + 1;
        }
        if (split == 0 || column > MaxWorksheetColumn || split == reference.Length || reference[split] == '0')
            return false;
        foreach (char digit in reference.AsSpan(split))
        {
            if (digit is < '0' or > '9') return false;
            row = row * 10 + digit - '0';
        }
        return row is > 0 and <= MaxWorksheetRow;
    }
}

// ------------------------------------------------------------------------------------------------------------------ XLS / XLSB
internal sealed class LegacyWorkbookExtractor : IDocumentExtractor
{
    public string Name => "xls";
    public bool CanHandle(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xls" or ".xlsb";

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var segments = new List<DocumentSegment>();
        long total = 0, offset = 0;
        bool truncated = false;
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using IExcelDataReader reader = ExcelReaderFactory.CreateReader(stream);
        do
        {
            string sheetName = reader.Name;
            var block = new List<string>();
            int row = 0, firstRow = 0, maxCol = 1, rows = 0;
            Dictionary<int, string>? header = null;
            bool headerChecked = false;
            void Flush()
            {
                if (block.Count == 0) return;
                string text = string.Join("\n", block);
                segments.Add(new DocumentSegment(text, new DocumentPosition(Sheet: sheetName,
                    CellRange: "A" + firstRow + ":" + StructuredDocumentExtractor.ColumnName(maxCol) + row, CharOffset: offset)));
                total += text.Length; offset += text.Length + 1;
                block.Clear(); maxCol = 1;
            }
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                row++;
                if (rows >= limits.MaxSpreadsheetRows || total >= limits.MaxCharacters) { truncated = true; break; }
                var values = new List<string>();
                int lastFilled = 0;
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    string v = reader.GetValue(i)?.ToString()?.Trim() ?? string.Empty;
                    values.Add(v);
                    if (v.Length > 0) lastFilled = i + 1;
                }
                if (lastFilled == 0) continue;
                if (block.Count == 0) firstRow = row;
                rows++;
                maxCol = Math.Max(maxCol, lastFilled);
                var cells = new List<(int Col, string Value)>();
                for (int i = 0; i < lastFilled; i++) if (values[i].Length > 0) cells.Add((i + 1, values[i]));
                if (!headerChecked)
                {
                    headerChecked = true;
                    if (StructuredDocumentExtractor.IsHeaderRow(cells.Select(c => c.Value)))
                    {
                        header = cells.ToDictionary(c => c.Col, c => c.Value);
                        block.Add("columns: " + string.Join(" | ", cells.Select(c => c.Value)));
                        if (block.Count >= limits.SpreadsheetRowsPerSegment) Flush();
                        continue;
                    }
                }
                block.Add(header == null ? string.Join("\t", values.Take(lastFilled)) : StructuredDocumentExtractor.RenderHeaderedRow(cells, header));
                if (block.Count >= limits.SpreadsheetRowsPerSegment) Flush();
            }
            Flush();
            if (truncated) break;
        } while (reader.NextResult());
        return new ExtractedDocument(path, segments.Count == 0 ? DocumentTier.MetadataOnly : DocumentTier.Structured, segments, truncated, null, Name);
    }
}

// ------------------------------------------------------------------------------------------------------------------ Text (sniffed)
internal sealed class TextFileExtractor : IDocumentExtractor
{
    public string Name => "text";

    // Known binary containers that must never be read as text even if a sniff of the first bytes happens to look printable.
    private static readonly HashSet<string> NeverText = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".bin", ".iso", ".img", ".zip", ".7z", ".rar", ".gz", ".tar", ".png", ".jpg", ".jpeg", ".gif",
        ".bmp", ".ico", ".webp", ".mp3", ".mp4", ".mkv", ".avi", ".wav", ".flac", ".ogg", ".pdf", ".doc", ".ppt", ".db", ".sqlite",
        ".gguf", ".safetensors", ".onnx", ".pt", ".pth", ".ckpt", ".mf4", ".mdf", ".blf", ".pst", ".ost"
    };

    public bool CanHandle(string path) => !NeverText.Contains(Path.GetExtension(path));

    public ExtractedDocument Extract(string path, ExtractionLimits limits, CancellationToken ct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] sample = new byte[(int)Math.Min(65536, stream.Length)];
        int read = stream.Read(sample, 0, sample.Length);
        Encoding? encoding = Detect(sample.AsSpan(0, read), stream.Length > read, out int bomLength);
        if (encoding == null) return new ExtractedDocument(path, DocumentTier.MetadataOnly, Array.Empty<DocumentSegment>(), false, null, Name);
        if (read == 0) return new ExtractedDocument(path, DocumentTier.Text, Array.Empty<DocumentSegment>(), false, "Empty file.", Name);

        stream.Position = bomLength;
        using var reader = new StreamReader(stream, encoding, false, 64 * 1024);
        var segments = new List<DocumentSegment>();
        char[] buffer = new char[limits.SegmentCharacters];
        long total = 0;
        bool truncated = false;
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (total + n > limits.MaxCharacters) { n = (int)Math.Max(0, limits.MaxCharacters - total); truncated = true; }
            if (n > 0) segments.Add(new DocumentSegment(new string(buffer, 0, n), new DocumentPosition(CharOffset: total)));
            total += n;
            if (truncated) break;
        }
        string? note = encoding.CodePage == 1252 ? "Decoded as Windows-1252 (not valid UTF-8)." : null;
        return new ExtractedDocument(path, DocumentTier.Text, segments, truncated, note, Name);
    }

    /// <summary>BOM first, then strict UTF-8, then Windows-1252 if the sample looks like text; null = binary.</summary>
    internal static Encoding? Detect(ReadOnlySpan<byte> sample, bool sampleIsPartial, out int bomLength)
    {
        bomLength = 0;
        if (sample.Length >= 3 && sample[0] == 0xEF && sample[1] == 0xBB && sample[2] == 0xBF) { bomLength = 3; return new UTF8Encoding(false); }
        if (sample.Length >= 4 && sample[0] == 0xFF && sample[1] == 0xFE && sample[2] == 0 && sample[3] == 0) { bomLength = 4; return Encoding.UTF32; }
        if (sample.Length >= 2 && sample[0] == 0xFF && sample[1] == 0xFE) { bomLength = 2; return Encoding.Unicode; }
        if (sample.Length >= 2 && sample[0] == 0xFE && sample[1] == 0xFF) { bomLength = 2; return Encoding.BigEndianUnicode; }
        int control = 0;
        foreach (byte b in sample)
        {
            if (b == 0) return null;
            if (b < 9 || (b > 13 && b < 32)) control++;
        }
        if (sample.Length > 0 && control * 100 / sample.Length > 2) return null;
        if (Utf8.IsValid(sample)) return new UTF8Encoding(false);

        // A sample may end in an incomplete scalar, but every preceding byte
        // still needs validation. Dropping a fixed suffix can split a complete
        // scalar and mistakenly reclassify the whole document as Windows-1252.
        if (sampleIsPartial)
        {
            for (int tailLength = 1; tailLength <= Math.Min(3, sample.Length); tailLength++)
            {
                int tail = sample.Length - tailLength;
                if (Rune.DecodeFromUtf8(sample[tail..], out _, out _) == OperationStatus.NeedMoreData
                    && Utf8.IsValid(sample[..tail]))
                    return new UTF8Encoding(false);
            }
        }
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }
}
