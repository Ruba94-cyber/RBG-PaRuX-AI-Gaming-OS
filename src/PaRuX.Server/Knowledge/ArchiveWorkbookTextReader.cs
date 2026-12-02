using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads conventional worksheet and shared-string parts only. No package relationships,
/// workbook names, formulas (including cached formula values), styles, or external data are used.</summary>
internal static class ArchiveWorkbookTextReader
{
    private const int MaxParts = 1024, MaxSheets = 256, MaxXmlDepth = 128, MaxXmlNodes = 100_000;
    private const int MaxPartXmlBytes = 4 * 1024 * 1024;
    private const string SheetPrefix = "xl/worksheets/sheet";
    private const string Transitional = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Strict = "http://purl.oclc.org/ooxml/spreadsheetml/main";

    /// <returns>False if package enumeration, XML, rows or row text exceeds a configured budget.</returns>
    internal static bool Read(Stream package, ExtractionSink sink, long expandedBytesRemaining)
    {
        sink.Ct.ThrowIfCancellationRequested();
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxParts) return false;

        bool hasPackageTypes = false, hasWorkbook = false;
        ZipArchiveEntry? sharedPart = null;
        var sheets = new SortedDictionary<int, ZipArchiveEntry>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            string name = entry.FullName;
            if (name == "[Content_Types].xml") hasPackageTypes = true;
            if (name == "xl/workbook.xml") hasWorkbook = true;
            if (name == "xl/sharedStrings.xml")
            {
                if (sharedPart != null) throw new InvalidDataException("Duplicate shared-string part.");
                sharedPart = entry;
            }
            if (TrySheetNumber(name, out int number) && !sheets.TryAdd(number, entry))
                throw new InvalidDataException("Duplicate worksheet part.");
        }
        if (!hasPackageTypes || !hasWorkbook) throw new InvalidDataException("No canonical workbook parts.");
        if (sheets.Count == 0) return true;

        bool withinLimits = sheets.Count <= MaxSheets;
        string[] shared = [];
        if (sharedPart != null)
        {
            try
            {
                var xml = ReadXml(sharedPart, sink, ref expandedBytesRemaining);
                if (xml != null)
                {
                    XNamespace ns = NamespaceOf(xml, "sst");
                    shared = xml.Elements(ns + "si").Select(item => ReadRichText(item, ns)).ToArray();
                }
                else withinLimits = false;
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException)
            {
                AppendNote(sink, "Archive workbook shared-string data could not be read.");
            }
        }

        int rowsRemaining = Math.Max(0, sink.Limits.MaxSpreadsheetRows);
        bool unresolvedShared = false;
        foreach (ZipArchiveEntry sheet in sheets.Values.Take(MaxSheets))
        {
            if (sink.Exhausted) break;
            var xml = ReadXml(sheet, sink, ref expandedBytesRemaining);
            if (xml == null) { withinLimits = false; continue; }

            XNamespace ns = NamespaceOf(xml, "worksheet");
            var data = xml.Element(ns + "sheetData") ?? throw new InvalidDataException("No worksheet data.");
            foreach (XElement row in data.Elements(ns + "row"))
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (sink.Exhausted) break;
                if (rowsRemaining == 0) { withinLimits = false; break; }
                rowsRemaining--;
                if (!ReadRow(row, ns, shared, sheet.FullName, sink, ref unresolvedShared)) withinLimits = false;
            }
        }
        if (unresolvedShared) AppendNote(sink, "Archive workbook omitted unresolved shared-string cells.");
        return withinLimits;
    }

    private static XElement? ReadXml(ZipArchiveEntry entry, ExtractionSink sink, ref long remaining)
    {
        long size = entry.Length;
        if (size <= 0) throw new InvalidDataException("Empty workbook part.");
        if (size > Math.Min(remaining, MaxPartXmlBytes)) return null;

        // Count raw XML against the same expanded archive budget as surrounding packages.
        remaining -= size;
        sink.ExpandedBytes += size;
        using var buffer = new MemoryStream((int)size);
        using (var bounded = new BoundedReadStream(entry.Open(), size))
        {
            byte[] chunk = new byte[32 * 1024];
            for (int n; (n = bounded.Read(chunk, 0, chunk.Length)) > 0;)
            {
                sink.Ct.ThrowIfCancellationRequested();
                buffer.Write(chunk, 0, n);
            }
        }
        var settings = XmlExtractor.SecureSettings();
        settings.MaxCharactersInDocument = MaxPartXmlBytes;
        settings.IgnoreWhitespace = false;
        buffer.Position = 0;
        using (XmlReader verifier = XmlReader.Create(buffer, settings))
        {
            int nodes = 0;
            while (verifier.Read())
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (verifier.Depth > MaxXmlDepth || ++nodes > MaxXmlNodes) return null;
            }
        }
        // Materialize only after the byte, node, depth and XML safety checks have passed.
        buffer.Position = 0;
        using XmlReader reader = XmlReader.Create(buffer, settings);
        return (XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root ??
            throw new InvalidDataException("No workbook XML root."));
    }

    private static XNamespace NamespaceOf(XElement root, string localName)
    {
        if (root.Name.LocalName != localName || root.Name.NamespaceName is not (Transitional or Strict))
            throw new InvalidDataException("Unexpected workbook XML root.");
        return root.Name.Namespace;
    }

    private static string ReadRichText(XElement parent, XNamespace ns) =>
        string.Concat(parent.Elements().Select(element =>
            element.Name == ns + "t" ? LeafText(element) :
            element.Name == ns + "r" ? LeafText(element.Element(ns + "t")) : null));

    private static string? LeafText(XElement? element) => element is { HasElements: false } ? element.Value : null;

    private static bool ReadRow(XElement row, XNamespace ns, string[] shared, string sheetPart,
        ExtractionSink sink, ref bool unresolvedShared)
    {
        int maxRowCharacters = Math.Clamp(sink.Limits.SegmentCharacters, 1, 32 * 1024);
        var text = new StringBuilder();
        int expectedRow = 0, lowColumn = int.MaxValue, highColumn = 0;
        string? low = null, high = null;
        bool withinLimit = true;
        foreach (XElement cell in row.Elements(ns + "c"))
        {
            sink.Ct.ThrowIfCancellationRequested();
            string? reference = (string?)cell.Attribute("r");
            if (reference == null || !TryCellReference(reference, out int column, out int rowIndex) ||
                (expectedRow != 0 && rowIndex != expectedRow) || cell.Element(ns + "f") != null)
                continue;

            string? value = LeafText(cell.Element(ns + "v"));
            string? kind = (string?)cell.Attribute("t");
            switch (kind)
            {
                case "s":
                    if (value == null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int i) ||
                        i < 0 || i >= shared.Length)
                    {
                        unresolvedShared = true;
                        continue;
                    }
                    value = shared[i];
                    break;
                case "inlineStr":
                    XElement? inline = cell.Element(ns + "is");
                    value = inline == null ? null : ReadRichText(inline, ns);
                    break;
                case null or "n" or "b" or "d" or "str":
                    break;
                default:
                    continue;
            }
            if (string.IsNullOrWhiteSpace(value)) continue;

            int separator = text.Length == 0 ? 0 : 3;
            int room = maxRowCharacters - text.Length - separator - reference.Length - 1;
            if (room <= 0) { withinLimit = false; break; }
            if (separator > 0) text.Append(" | ");
            text.Append(reference).Append('=').Append(value.AsSpan(0, Math.Min(value.Length, room)));
            expectedRow = rowIndex;
            if (column < lowColumn) { lowColumn = column; low = reference; }
            if (column > highColumn) { highColumn = column; high = reference; }
            if (value.Length > room) { withinLimit = false; break; }
        }
        if (low != null)
            sink.Block(text.ToString(), sheet: sheetPart, cellRange: low == high ? low : low + ":" + high);
        return withinLimit;
    }

    private static bool TrySheetNumber(string name, out int number)
    {
        number = 0;
        if (!name.StartsWith(SheetPrefix, StringComparison.Ordinal) || !name.EndsWith(".xml", StringComparison.Ordinal) ||
            name.Length <= SheetPrefix.Length + 4)
            return false;
        var digits = name.AsSpan(SheetPrefix.Length, name.Length - SheetPrefix.Length - 4);
        if (digits[0] == '0') return false;
        foreach (char digit in digits)
            if (digit is < '0' or > '9') return false;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }

    private static bool TryCellReference(string reference, out int column, out int row)
    {
        column = 0; row = 0;
        if (reference.Length is < 2 or > 10) return false;
        int split = 0;
        while (split < reference.Length && reference[split] is >= 'A' and <= 'Z')
        {
            if (split == 3) return false;
            column = column * 26 + reference[split++] - 'A' + 1;
        }
        if (split == 0 || column > 16_384 || split == reference.Length || reference[split] == '0') return false;
        foreach (char digit in reference.AsSpan(split))
        {
            if (digit is < '0' or > '9') return false;
            row = row * 10 + digit - '0';
        }
        return row is > 0 and <= 1_048_576;
    }

    private static void AppendNote(ExtractionSink sink, string note)
    {
        if (sink.Note?.Contains(note, StringComparison.Ordinal) == true) return;
        sink.Note = sink.Note == null ? note : sink.Note + " " + note;
    }
}
