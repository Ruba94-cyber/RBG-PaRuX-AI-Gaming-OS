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
    private const int MaxMetadataNodes = 100_000;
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
        var usedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slides = new List<ZipArchiveEntry>();
        foreach (var slide in slideIds)
        {
            sink.Ct.ThrowIfCancellationRequested();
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
            var paragraphs = ReadSlide(source, sink.Ct);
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
        settings.MaxCharactersInDocument = MaxSlideXmlBytes;
        buffer.Position = 0;
        using (XmlReader verifier = XmlReader.Create(buffer, settings))
        {
            int nodes = 0;
            while (verifier.Read())
            {
                sink.Ct.ThrowIfCancellationRequested();
                if (verifier.Depth > MaxXmlDepth || ++nodes > MaxMetadataNodes) return null;
            }
        }
        buffer.Position = 0;
        using XmlReader reader = XmlReader.Create(buffer, settings);
        return XDocument.Load(reader).Root ?? throw new InvalidDataException("No presentation metadata root.");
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

    // Only publish text after the complete, bounded slide XML has been validated.
    private static List<string>? ReadSlide(Stream source, CancellationToken ct)
    {
        var settings = XmlExtractor.SecureSettings();
        settings.IgnoreWhitespace = false;
        settings.MaxCharactersInDocument = MaxSlideXmlBytes;
        using XmlReader reader = XmlReader.Create(source, settings);
        var paragraphs = new List<string>();
        var paragraph = new StringBuilder();
        string? presentationNamespace = null, drawingNamespace = null;
        int paragraphDepth = -1, textDepth = -1;
        bool inCommonSlide = false, foundCommonSlide = false;
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.Depth > MaxXmlDepth) return null;
            if (textDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == textDepth) textDepth = -1;
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                    paragraph.Append(reader.Value);
                else throw new InvalidDataException("Invalid slide text node.");
                continue;
            }
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
            {
                if (reader.LocalName != "sld" || reader.NamespaceURI is not (TransitionalPresentation or StrictPresentation))
                    throw new InvalidDataException("Not a presentation slide.");
                // Default is visible. Unknown lexical values fail closed without publishing text.
                if (reader.GetAttribute("show")?.Trim() is not (null or "1" or "true")) return [];
                presentationNamespace = reader.NamespaceURI;
                drawingNamespace = presentationNamespace == StrictPresentation ? StrictDrawing : TransitionalDrawing;
                continue;
            }
            if (reader.Depth == 1 && reader.NamespaceURI == presentationNamespace && reader.LocalName == "cSld")
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (foundCommonSlide) throw new InvalidDataException("Duplicate common slide data.");
                    foundCommonSlide = true;
                    inCommonSlide = !reader.IsEmptyElement;
                }
                else if (reader.NodeType == XmlNodeType.EndElement) inCommonSlide = false;
                continue;
            }
            if (!inCommonSlide || reader.NamespaceURI != drawingNamespace) continue;

            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "p" && paragraphDepth < 0 && !reader.IsEmptyElement)
                    paragraphDepth = reader.Depth;
                else if (paragraphDepth >= 0)
                {
                    if (reader.LocalName == "t" && !reader.IsEmptyElement) textDepth = reader.Depth;
                    else if (reader.LocalName == "br") paragraph.Append('\n');
                    else if (reader.LocalName == "tab") paragraph.Append('\t');
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == paragraphDepth && reader.LocalName == "p")
            {
                if (paragraph.Length > 0) paragraphs.Add(paragraph.ToString());
                paragraph.Clear();
                paragraphDepth = -1;
            }
        }
        if (!foundCommonSlide) throw new InvalidDataException("No common slide data.");
        return paragraphs;
    }
}
