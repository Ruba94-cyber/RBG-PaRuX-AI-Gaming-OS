using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads drawing text from live, non-hidden slides selected by bounded presentation metadata.
/// Citations name package parts, not presentation order. Unlisted parts are never opened.</summary>
internal static class ArchivePresentationTextReader
{
    private const int MaxParts = 1024;
    private const int MaxSlideParts = 256;
    private const int MaxXmlDepth = 128;
    private const int MaxXmlNodes = 100_000;
    private const int MaxSlideXmlBytes = 4 * 1024 * 1024;
    private const string PackageRelations = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string TransitionalRelations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelations = "http://purl.oclc.org/ooxml/officeDocument/relationships";
    private const string SlidePartPrefix = "ppt/slides/slide";
    private const string TransitionalPresentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string StrictPresentation = "http://purl.oclc.org/ooxml/presentationml/main";
    private const string TransitionalDrawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string StrictDrawing = "http://purl.oclc.org/ooxml/drawingml/main";

    /// <returns>False if package enumeration or slide XML exceeds the allowed budget.</returns>
    internal static bool Read(Stream package, ExtractionSink sink, long expandedBytesRemaining)
    {
        sink.Ct.ThrowIfCancellationRequested();
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxParts) return false;

        var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (!parts.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Duplicate presentation package part.");
        }
        if (!parts.ContainsKey("[Content_Types].xml") ||
            !parts.TryGetValue("_rels/.rels", out var packageRelations) ||
            !parts.TryGetValue("ppt/presentation.xml", out var presentationPart))
            throw new InvalidDataException("No canonical presentation parts.");
        var packageXml = ReadMetadata(packageRelations, sink, ref expandedBytesRemaining);
        var presentationXml = ReadMetadata(presentationPart, sink, ref expandedBytesRemaining);
        if (packageXml == null || presentationXml == null) return false;

        var office = ReadRelationships(packageXml).Values.Where(rel => IsType(rel, "officeDocument")).ToArray();
        if (office.Length != 1 || !IsInternal(office[0]) ||
            (string?)office[0].Attribute("Target") is not ("ppt/presentation.xml" or "/ppt/presentation.xml"))
            throw new InvalidDataException("The package does not select the canonical presentation.");
        if (presentationXml.Name.LocalName != "presentation" ||
            presentationXml.Name.NamespaceName is not (TransitionalPresentation or StrictPresentation))
            throw new InvalidDataException("Not a presentation manifest.");
        XNamespace presentationNs = presentationXml.Name.Namespace;
        var lists = presentationXml.Elements(presentationNs + "sldIdLst").Take(2).ToArray();
        if (lists.Length > 1) throw new InvalidDataException("Ambiguous slide list.");
        var slideIds = lists.FirstOrDefault()?.Elements(presentationNs + "sldId").ToArray() ?? [];
        if (slideIds.Length == 0) return true;
        if (!parts.TryGetValue("ppt/_rels/presentation.xml.rels", out var slideRelations))
            throw new InvalidDataException("No presentation slide relationships.");
        var relationsXml = ReadMetadata(slideRelations, sink, ref expandedBytesRemaining);
        if (relationsXml == null) return false;

        var relationships = ReadRelationships(relationsXml);
        XNamespace relationshipNs = presentationNs.NamespaceName == StrictPresentation ? StrictRelations : TransitionalRelations;
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var usedSlideNumbers = new HashSet<uint>();
        var usedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slides = new List<ZipArchiveEntry>();
        foreach (var slide in slideIds)
        {
            sink.Ct.ThrowIfCancellationRequested();
            // The manifest owns two independent identities: the persistent slide
            // ID and the relationship ID. Distinct targets do not resolve a
            // repeated persistent slide ID.
            if (!uint.TryParse((string?)slide.Attribute("id"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out uint slideNumber)
                || slideNumber is < 256 or >= 2147483648u || !usedSlideNumbers.Add(slideNumber))
                throw new InvalidDataException("Missing, invalid or repeated presentation slide ID.");
            string? id = (string?)slide.Attribute(relationshipNs + "id");
            if (string.IsNullOrEmpty(id) || !usedIds.Add(id) || !relationships.TryGetValue(id, out var relationship) ||
                !IsType(relationship, "slide") || !IsInternal(relationship))
                throw new InvalidDataException("Unknown or ambiguous presentation slide relationship.");
            string? target = (string?)relationship.Attribute("Target");
            string? path = target?.StartsWith("slides/", StringComparison.Ordinal) == true ? "ppt/" + target
                : target?.StartsWith("/ppt/slides/", StringComparison.Ordinal) == true ? target[1..] : null;
            if (path == null || !TrySlidePartNumber(path, out _) || !usedParts.Add(path) ||
                !parts.TryGetValue(path, out var entry))
                throw new InvalidDataException("Unsupported or repeated presentation slide target.");
            if (slides.Count < MaxSlideParts) slides.Add(entry);
        }

        bool allWithinLimits = slideIds.Length <= MaxSlideParts;
        foreach (ZipArchiveEntry entry in slides)
        {
            if (sink.Exhausted) break;
            long xmlBytes = entry.Length;
            if (xmlBytes <= 0) throw new InvalidDataException("Empty slide part.");
            if (xmlBytes > Math.Min(expandedBytesRemaining, MaxSlideXmlBytes))
            {
                allWithinLimits = false;
                continue;
            }

            // Charge and cap uncompressed XML, not just the surrounding compressed package.
            expandedBytesRemaining -= xmlBytes;
            sink.ExpandedBytes += xmlBytes;
            using var source = new BoundedReadStream(entry.Open(), xmlBytes);
            var paragraphs = ReadSlide(source, (int)xmlBytes, sink.Ct);
            if (paragraphs == null) { allWithinLimits = false; continue; }
            if (paragraphs.Count == 0) continue;

            sink.Section(entry.FullName);
            foreach (string paragraph in paragraphs)
            {
                if (sink.Exhausted) break;
                sink.Line(paragraph);
            }
        }
        return allWithinLimits;
    }

    private static XElement? ReadMetadata(ZipArchiveEntry entry, ExtractionSink sink, ref long remaining)
    {
        long size = entry.Length;
        if (size <= 0) throw new InvalidDataException("Empty presentation manifest part.");
        if (size > Math.Min(remaining, MaxSlideXmlBytes)) return null;
        remaining -= size;
        sink.ExpandedBytes += size;
        using var bounded = new BoundedReadStream(entry.Open(), size);
        return ReadBoundedXml(bounded, (int)size, sink.Ct);
    }

    private static XElement? ReadBoundedXml(Stream source, int bytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream(bytes);
        byte[] chunk = new byte[32 * 1024];
        for (int n; (n = source.Read(chunk, 0, chunk.Length)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            buffer.Write(chunk, 0, n);
        }
        var settings = XmlExtractor.SecureSettings();
        settings.IgnoreWhitespace = false;
        settings.MaxCharactersInDocument = MaxSlideXmlBytes;
        buffer.Position = 0;
        using (XmlReader verifier = XmlReader.Create(buffer, settings))
        {
            int nodes = 0;
            while (verifier.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (verifier.Depth > MaxXmlDepth || ++nodes > MaxXmlNodes) return null;
            }
        }
        buffer.Position = 0;
        using XmlReader reader = XmlReader.Create(buffer, settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root
            ?? throw new InvalidDataException("No presentation XML root.");
    }

    private static Dictionary<string, XElement> ReadRelationships(XElement root)
    {
        XNamespace ns = PackageRelations;
        if (root.Name != ns + "Relationships") throw new InvalidDataException("Not package relationships.");
        var links = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var relationship in root.Elements(ns + "Relationship"))
        {
            string? id = (string?)relationship.Attribute("Id");
            if (string.IsNullOrEmpty(id) || !links.TryAdd(id, relationship))
                throw new InvalidDataException("Missing or repeated presentation relationship ID.");
        }
        return links;
    }

    private static bool IsInternal(XElement rel) => (string?)rel.Attribute("TargetMode") is null or "Internal";

    private static bool IsType(XElement rel, string local)
    {
        string? type = (string?)rel.Attribute("Type");
        return type == TransitionalRelations + "/" + local || type == StrictRelations + "/" + local;
    }

    private static bool TrySlidePartNumber(string name, out int number)
    {
        number = 0;
        if (!name.StartsWith(SlidePartPrefix, StringComparison.Ordinal) ||
            !name.EndsWith(".xml", StringComparison.Ordinal) ||
            name.Length <= SlidePartPrefix.Length + 4)
            return false;
        var suffix = name.AsSpan(SlidePartPrefix.Length, name.Length - SlidePartPrefix.Length - 4);
        if (suffix[0] == '0') return false;
        foreach (char c in suffix)
            if (c is < '0' or > '9') return false;
        return int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }

    // Structural evidence only: do not walk unknown owners, alternate choices, extensions,
    // inherited templates or relationships for text. Direct supported shape bodies are allowed.
    private static List<string>? ReadSlide(Stream source, int bytes, CancellationToken ct)
    {
        XElement? slide = ReadBoundedXml(source, bytes, ct);
        if (slide == null) return null;
        XNamespace p = slide.Name.Namespace;
        if (slide.Name.LocalName != "sld" || p.NamespaceName is not (TransitionalPresentation or StrictPresentation))
            throw new InvalidDataException("Not a presentation slide.");
        if (((string?)slide.Attribute("show"))?.Trim() is not (null or "1" or "true")) return [];
        XNamespace a = p.NamespaceName == StrictPresentation ? StrictDrawing : TransitionalDrawing;
        XElement common = OnlyChild(slide, p + "cSld") ?? throw new InvalidDataException("Missing or repeated common slide data.");
        XElement? tree = OnlyChild(common, p + "spTree");
        var paragraphs = new List<string>();
        if (tree != null) ReadGroup(tree, p, a, paragraphs, ct);
        return paragraphs;
    }

    private static XElement? OnlyChild(XElement parent, XName name)
    {
        var named = parent.Elements(name).Take(2).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    private static bool IsVisible(XElement owner, XName properties, XNamespace p)
    {
        XElement? nonvisual = OnlyChild(owner, properties);
        XElement? descriptor = nonvisual == null ? null : OnlyChild(nonvisual, p + "cNvPr");
        return descriptor != null && (((string?)descriptor.Attribute("hidden"))?.Trim() is null or "0" or "false");
    }

    private static void ReadGroup(XElement group, XNamespace p, XNamespace a, List<string> text, CancellationToken ct)
    {
        if (!IsVisible(group, p + "nvGrpSpPr", p)) return;
        foreach (var owner in group.Elements())
        {
            ct.ThrowIfCancellationRequested();
            if (owner.Name == p + "grpSp")
                ReadGroup(owner, p, a, text, ct);
            else if (owner.Name == p + "sp" && IsVisible(owner, p + "nvSpPr", p))
                ReadBody(OnlyChild(owner, p + "txBody"), a, text, ct);
            else if (owner.Name == p + "graphicFrame" && IsVisible(owner, p + "nvGraphicFramePr", p))
                ReadInlineTable(owner, a, text, ct);
        }
    }

    private static void ReadInlineTable(XElement frame, XNamespace a, List<string> text, CancellationToken ct)
    {
        XElement? graphic = OnlyChild(frame, a + "graphic");
        XElement? data = graphic == null ? null : OnlyChild(graphic, a + "graphicData");
        if (data == null || (string?)data.Attribute("uri") is not
            ("http://schemas.openxmlformats.org/drawingml/2006/table" or "http://purl.oclc.org/ooxml/drawingml/table"))
            return;
        XElement? table = OnlyChild(data, a + "tbl");
        if (table == null) return;
        foreach (var row in table.Elements(a + "tr"))
        foreach (var cell in row.Elements(a + "tc"))
        {
            ct.ThrowIfCancellationRequested();
            // The text of a covered grid position has no independently rendered cell owner.
            if (((string?)cell.Attribute("hMerge"))?.Trim() is not (null or "0" or "false") ||
                ((string?)cell.Attribute("vMerge"))?.Trim() is not (null or "0" or "false"))
                continue;
            ReadBody(OnlyChild(cell, a + "txBody"), a, text, ct);
        }
    }

    private static void ReadBody(XElement? body, XNamespace a, List<string> text, CancellationToken ct)
    {
        if (body == null) return;
        foreach (var paragraph in body.Elements(a + "p"))
        {
            ct.ThrowIfCancellationRequested();
            var value = new StringBuilder();
            foreach (var item in paragraph.Elements())
            {
                if (item.Name == a + "br") value.Append('\n');
                else if (item.Name == a + "tab") value.Append('\t');
                else if (item.Name == a + "r" || item.Name == a + "fld")
                {
                    XElement? leaf = OnlyChild(item, a + "t");
                    if (leaf == null) continue;
                    if (leaf.HasElements) throw new InvalidDataException("Invalid slide text node.");
                    value.Append(leaf.Value);
                }
            }
            if (value.Length > 0) text.Add(value.ToString());
        }
    }
}
