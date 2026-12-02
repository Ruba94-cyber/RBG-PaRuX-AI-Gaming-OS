using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads drawing text from conventional slides in a bounded .pptx member. Citations name
/// package parts, not presentation order; relationships and non-slide parts are never opened.</summary>
internal static class ArchivePresentationTextReader
{
    private const int MaxParts = 1024;
    private const int MaxSlideParts = 256;
    private const int MaxXmlDepth = 128;
    private const int MaxSlideXmlBytes = 4 * 1024 * 1024;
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

        var slides = new SortedDictionary<int, ZipArchiveEntry>();
        bool hasPackageTypes = false, hasPresentation = false;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            string name = entry.FullName;
            if (name == "[Content_Types].xml") hasPackageTypes = true;
            if (name == "ppt/presentation.xml") hasPresentation = true;
            if (!TrySlidePartNumber(name, out int number)) continue;
            if (!slides.TryAdd(number, entry)) throw new InvalidDataException("Duplicate slide part.");
        }
        if (!hasPackageTypes || !hasPresentation) throw new InvalidDataException("No canonical presentation parts.");
        if (slides.Count == 0) return true;

        bool allWithinLimits = slides.Count <= MaxSlideParts;
        foreach (ZipArchiveEntry entry in slides.Values.Take(MaxSlideParts))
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

            sink.Section(entry.FullName);
            foreach (string paragraph in paragraphs)
            {
                if (sink.Exhausted) break;
                sink.Line(paragraph);
            }
        }
        return allWithinLimits;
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
