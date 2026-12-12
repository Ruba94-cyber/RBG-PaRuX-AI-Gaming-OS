using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads only visible worksheets selected by the bounded workbook package metadata.
/// Formulas (including cached values), styles, and external targets are never used.</summary>
internal static class ArchiveWorkbookTextReader
{
    private const int MaxParts = 1024, MaxSheets = 256, MaxXmlDepth = 128, MaxXmlNodes = 100_000;
    private const int MaxPartXmlBytes = 4 * 1024 * 1024;
    private const int MaxWorksheetColumn = 16_384, MaxWorksheetRow = 1_048_576;
    private const string SheetPrefix = "xl/worksheets/";
    private const string PackageRelations = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string TransitionalRelations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelations = "http://purl.oclc.org/ooxml/officeDocument/relationships";
    private const string Transitional = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Strict = "http://purl.oclc.org/ooxml/spreadsheetml/main";

    /// <returns>False if package enumeration, XML, rows or row text exceeds a configured budget.</returns>
    internal static bool Read(Stream package, ExtractionSink sink, long expandedBytesRemaining)
    {
        sink.Ct.ThrowIfCancellationRequested();
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxParts) return false;

        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (!parts.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Duplicate workbook package part.");
        }
        if (!parts.ContainsKey("[Content_Types].xml") ||
            !parts.TryGetValue("_rels/.rels", out var packageRelations) ||
            !parts.TryGetValue("xl/workbook.xml", out var workbookPart) ||
            !parts.TryGetValue("xl/_rels/workbook.xml.rels", out var workbookRelations))
            throw new InvalidDataException("No canonical workbook parts.");
        var packageXml = ReadXml(packageRelations, sink, ref expandedBytesRemaining);
        var workbookXml = ReadXml(workbookPart, sink, ref expandedBytesRemaining);
        var relationsXml = ReadXml(workbookRelations, sink, ref expandedBytesRemaining);
        if (packageXml == null || workbookXml == null || relationsXml == null) return false;

        var office = ReadRelationships(packageXml).Values.Where(rel => IsType(rel, "officeDocument")).ToArray();
        if (office.Length != 1 || !IsInternal(office[0]) ||
            (string?)office[0].Attribute("Target") is not ("xl/workbook.xml" or "/xl/workbook.xml"))
            throw new InvalidDataException("The package does not select the canonical workbook.");
        var relationships = ReadRelationships(relationsXml);
        XNamespace bookNs = NamespaceOf(workbookXml, "workbook");
        var sheetCollections = workbookXml.Elements(bookNs + "sheets").Take(2).ToArray();
        if (sheetCollections.Length != 1) throw new InvalidDataException("Missing or duplicate workbook sheets.");
        var sheetsNode = sheetCollections[0];
        var sheets = new List<ZipArchiveEntry>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var usedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool withinLimits = true;
        foreach (var sheet in sheetsNode.Elements(bookNs + "sheet"))
        {
            sink.Ct.ThrowIfCancellationRequested();
            string? id = (string?)sheet.Attribute((XNamespace)TransitionalRelations + "id") ??
                         (string?)sheet.Attribute((XNamespace)StrictRelations + "id");
            if (id == null || !usedIds.Add(id) || !relationships.TryGetValue(id, out var relationship))
                throw new InvalidDataException("Unknown or repeated workbook sheet relationship.");
            if (!IsType(relationship, "worksheet")) continue; // Chartsheets and similar parts are not cloned into RAG.
            string? path = LocalWorkbookTarget(relationship);
            if (path == null || !IsWorksheetPart(path) || !usedParts.Add(path) ||
                !parts.TryGetValue(path, out var entry))
                throw new InvalidDataException("Unsupported or repeated workbook worksheet target.");
            if ((string?)sheet.Attribute("state") is not (null or "visible")) continue;
            if (sheets.Count == MaxSheets) { withinLimits = false; continue; }
            sheets.Add(entry);
        }
        if (sheets.Count == 0) return withinLimits;
        ZipArchiveEntry? sharedPart = null;
        var sharedRelations = relationships.Values.Where(rel => IsType(rel, "sharedStrings")).ToArray();
        if (sharedRelations.Length == 1 && LocalWorkbookTarget(sharedRelations[0]) == "xl/sharedStrings.xml")
            parts.TryGetValue("xl/sharedStrings.xml", out sharedPart);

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
        foreach (ZipArchiveEntry sheet in sheets)
        {
            if (sink.Exhausted) break;
            var xml = ReadXml(sheet, sink, ref expandedBytesRemaining);
            if (xml == null) { withinLimits = false; continue; }

            XNamespace ns = NamespaceOf(xml, "worksheet");
            var data = xml.Element(ns + "sheetData") ?? throw new InvalidDataException("No worksheet data.");
            if (!TryReadHiddenColumns(xml, ns, sink.Ct, out var hiddenColumns))
            {
                AppendNote(sink, "Archive workbook omitted a worksheet with ambiguous column visibility.");
                continue;
            }
            foreach (XElement row in data.Elements(ns + "row"))
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (sink.Exhausted) break;
                if (rowsRemaining == 0) { withinLimits = false; break; }
                rowsRemaining--;
                if (((string?)row.Attribute("hidden"))?.Trim() is not (null or "0" or "false")) continue;
                if (!ReadRow(row, ns, shared, sheet.FullName, hiddenColumns, sink, ref unresolvedShared))
                    withinLimits = false;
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

    private static bool TryReadHiddenColumns(XElement worksheet, XNamespace ns, CancellationToken ct,
        out int[]? hidden)
    {
        hidden = null;
        foreach (XElement column in worksheet.Elements(ns + "cols").Elements(ns + "col"))
        {
            ct.ThrowIfCancellationRequested();
            string? visibility = ((string?)column.Attribute("hidden"))?.Trim();
            if (visibility is null or "0" or "false") continue;
            if (visibility is not ("1" or "true") ||
                !int.TryParse((string?)column.Attribute("min"), NumberStyles.None, CultureInfo.InvariantCulture, out int first) ||
                !int.TryParse((string?)column.Attribute("max"), NumberStyles.None, CultureInfo.InvariantCulture, out int last) ||
                first < 1 || first > last || last > MaxWorksheetColumn)
                return false;

            // Union overlapping hidden ranges without walking each range separately.
            hidden ??= new int[MaxWorksheetColumn + 2];
            hidden[first]++;
            hidden[last + 1]--;
        }
        if (hidden != null)
            for (int i = 1; i <= MaxWorksheetColumn; i++) hidden[i] += hidden[i - 1];
        return true;
    }

    private static bool ReadRow(XElement row, XNamespace ns, string[] shared, string sheetPart,
        int[]? hiddenColumns, ExtractionSink sink, ref bool unresolvedShared)
    {
        int maxRowCharacters = Math.Clamp(sink.Limits.SegmentCharacters, 1, 32 * 1024);
        var text = new StringBuilder();
        string? declaredIndex = (string?)row.Attribute("r");
        int declaredRow = 0;
        if (declaredIndex != null &&
            (!int.TryParse(declaredIndex, NumberStyles.None, CultureInfo.InvariantCulture, out declaredRow) ||
             declaredRow is < 1 or > MaxWorksheetRow))
        {
            AppendNote(sink, "Archive workbook omitted ambiguous cell coordinates.");
            return true;
        }

        var cells = row.Elements(ns + "c");
        // SpreadsheetML allows the cell's r attribute to be omitted. Adopt
        // its sequential column only when this row is explicitly anchored
        // and the entire row's explicit references agree with that layout.
        bool hasImplicit = cells.Any(cell => cell.Attribute("r") == null);
        bool resolveImplicit = hasImplicit && declaredRow > 0 && CanResolveImplicitColumns(cells, declaredRow, sink.Ct);
        if (hasImplicit && !resolveImplicit)
            AppendNote(sink, "Archive workbook omitted ambiguous cell coordinates.");

        // Observe coordinates before filtering values. An empty or formula
        // cell can still contradict the same address, so neither occurrence
        // may give indexed text an apparently exact citation.
        var seen = new HashSet<(int Row, int Column)>();
        HashSet<(int Row, int Column)>? duplicates = null;
        foreach (XElement cell in cells)
        {
            sink.Ct.ThrowIfCancellationRequested();
            string? reference = (string?)cell.Attribute("r");
            if (reference is not null && TryCellReference(reference, out int column, out int rowIndex)
                && (declaredRow == 0 || declaredRow == rowIndex) && !seen.Add((rowIndex, column)))
                (duplicates ??= new()).Add((rowIndex, column));
        }
        if (duplicates is not null)
            AppendNote(sink, "Archive workbook omitted ambiguous cell coordinates.");

        int expectedRow = declaredRow, currentColumn = 0, lowColumn = int.MaxValue, highColumn = 0;
        string? low = null, high = null;
        bool withinLimit = true;
        foreach (XElement cell in cells)
        {
            sink.Ct.ThrowIfCancellationRequested();
            string? reference = (string?)cell.Attribute("r");
            int column, rowIndex;
            if (reference is null)
            {
                if (!resolveImplicit) continue;
                column = currentColumn + 1;
                rowIndex = declaredRow;
                reference = FormatCellReference(column, rowIndex);
            }
            else if (!TryCellReference(reference, out column, out rowIndex) ||
                     (expectedRow != 0 && rowIndex != expectedRow)) continue;

            // Empty, unresolved, and formula-only cells still occupy their
            // positions; formulas and their cached values remain excluded.
            currentColumn = column;
            if (duplicates?.Contains((rowIndex, column)) == true ||
                (hiddenColumns is not null && hiddenColumns[column] != 0) || cell.Element(ns + "f") != null)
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

    private static bool CanResolveImplicitColumns(IEnumerable<XElement> cells, int row, CancellationToken ct)
    {
        int previous = 0;
        foreach (XElement cell in cells)
        {
            ct.ThrowIfCancellationRequested();
            string? reference = (string?)cell.Attribute("r");
            if (reference == null)
            {
                if (++previous > MaxWorksheetColumn) return false;
            }
            else
            {
                if (!TryCellReference(reference, out int column, out int referenceRow) ||
                    referenceRow != row || column <= previous) return false;
                previous = column;
            }
        }
        return true;
    }

    private static string FormatCellReference(int column, int row)
    {
        Span<char> letters = stackalloc char[3];
        int start = letters.Length;
        while (column > 0)
        {
            column--;
            letters[--start] = (char)('A' + column % 26);
            column /= 26;
        }
        return string.Concat(letters[start..], row.ToString(CultureInfo.InvariantCulture).AsSpan());
    }

    private static Dictionary<string, XElement> ReadRelationships(XElement root)
    {
        XNamespace ns = PackageRelations;
        if (root.Name != ns + "Relationships") throw new InvalidDataException("Invalid workbook relationship metadata.");
        var relationships = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var relationship in root.Elements(ns + "Relationship"))
        {
            string? id = (string?)relationship.Attribute("Id");
            if (id is not { Length: > 0 and <= 256 } || !relationships.TryAdd(id, relationship))
                throw new InvalidDataException("Invalid or duplicate workbook relationship ID.");
        }
        return relationships;
    }

    private static bool IsType(XElement relationship, string name) =>
        (string?)relationship.Attribute("Type") is string type &&
        (type == TransitionalRelations + "/" + name || type == StrictRelations + "/" + name);

    private static bool IsInternal(XElement relationship) =>
        (string?)relationship.Attribute("TargetMode") is null or "Internal";

    private static string? LocalWorkbookTarget(XElement relationship)
    {
        if (!IsInternal(relationship) || (string?)relationship.Attribute("Target") is not { Length: > 0 and <= 256 } target)
            return null;
        return target.StartsWith('/') ? target[1..] : "xl/" + target;
    }

    private static bool IsWorksheetPart(string path)
    {
        if (!path.StartsWith(SheetPrefix, StringComparison.Ordinal) || !path.EndsWith(".xml", StringComparison.Ordinal))
            return false;
        var name = path.AsSpan(SheetPrefix.Length, path.Length - SheetPrefix.Length - 4);
        if (name.Length == 0) return false;
        foreach (char ch in name)
            if (ch is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')) return false;
        return true;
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
        if (split == 0 || column > MaxWorksheetColumn || split == reference.Length || reference[split] == '0') return false;
        foreach (char digit in reference.AsSpan(split))
        {
            if (digit is < '0' or > '9') return false;
            row = row * 10 + digit - '0';
        }
        return row is > 0 and <= MaxWorksheetRow;
    }

    private static void AppendNote(ExtractionSink sink, string note)
    {
        if (sink.Note?.Contains(note, StringComparison.Ordinal) == true) return;
        sink.Note = sink.Note == null ? note : sink.Note + " " + note;
    }
}
