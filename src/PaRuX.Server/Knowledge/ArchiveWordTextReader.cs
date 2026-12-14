using System.IO.Compression;
using System.Text;
using System.Xml;

namespace PaRuX.Server.Knowledge;

/// <summary>Reads only Word's conventional main text part from a bounded .docx member. No package
/// relationships, alternate chunks, macros, or other embedded parts are ever opened.</summary>
internal static class ArchiveWordTextReader
{
    private const int MaxParts = 1024;
    private const int MaxXmlDepth = 128;
    private const int MaxDocumentXmlBytes = 4 * 1024 * 1024;
    private const string TransitionalWordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string StrictWordNamespace = "http://purl.oclc.org/ooxml/wordprocessingml/main";
    private const string MarkupCompatibilityNamespace = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    private sealed class RunProjection(int depth, int offset)
    {
        internal readonly int Depth = depth, Offset = offset;
        internal int PropertiesDepth = -1;
        internal bool Hidden;
    }

    /// <returns>False if the package part count or XML size/depth exceeds the allowed budget.</returns>
    internal static bool Read(Stream package, ExtractionSink sink, long expandedBytesRemaining)
    {
        sink.Ct.ThrowIfCancellationRequested();
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > MaxParts) return false;
        ZipArchiveEntry? main = null;
        bool hasPackageTypes = false;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (entry.FullName.Equals("[Content_Types].xml", StringComparison.Ordinal)) hasPackageTypes = true;
            if (!entry.FullName.Equals("word/document.xml", StringComparison.Ordinal)) continue;
            if (main != null) throw new InvalidDataException("Duplicate Word document part.");
            main = entry;
        }
        if (!hasPackageTypes || main == null) throw new InvalidDataException("No canonical Word document part.");
        long xmlBytes = main.Length;
        if (xmlBytes <= 0) throw new InvalidDataException("Empty Word document part.");
        if (xmlBytes > Math.Min(expandedBytesRemaining, MaxDocumentXmlBytes)) return false;

        // Charge embedded XML against the same expanded archive budget. Cap reads at
        // the declared size as well, so ZIP metadata cannot understate the actual charge.
        sink.ExpandedBytes += xmlBytes;
        using var source = new BoundedReadStream(main.Open(), xmlBytes);
        var settings = XmlExtractor.SecureSettings();
        settings.IgnoreWhitespace = false;
        settings.MaxCharactersInDocument = MaxDocumentXmlBytes;
        using XmlReader reader = XmlReader.Create(source, settings);
        // Verify the complete bounded main part before publishing any visible text.
        var paragraphs = new List<string>();
        var paragraph = new StringBuilder();
        var runs = new Stack<RunProjection>();
        string? wordNamespace = null;
        int paragraphDepth = -1, textDepth = -1, excludedSubtreeDepth = -1;
        bool inBody = false, foundBody = false, skippedAlternates = false;
        while (reader.Read())
        {
            sink.Ct.ThrowIfCancellationRequested();
            if (reader.Depth > MaxXmlDepth) return false;
            if (excludedSubtreeDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == excludedSubtreeDepth)
                    excludedSubtreeDepth = -1;
                continue;
            }
            if (textDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == textDepth) textDepth = -1;
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                    paragraph.Append(reader.Value);
                else throw new InvalidDataException("Invalid Word text node.");
                continue;
            }
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0)
            {
                if (reader.LocalName != "document" ||
                    reader.NamespaceURI is not (TransitionalWordNamespace or StrictWordNamespace))
                    throw new InvalidDataException("Not a Word document body.");
                wordNamespace = reader.NamespaceURI;
                continue;
            }
            // This bounded reader does not resolve compatibility feature requirements.
            // Neither the preferred nor fallback representation is observed visible text.
            if (inBody && reader.NodeType == XmlNodeType.Element && reader.LocalName == "AlternateContent"
                && reader.NamespaceURI == MarkupCompatibilityNamespace)
            {
                skippedAlternates |= !reader.IsEmptyElement;
                if (!reader.IsEmptyElement) excludedSubtreeDepth = reader.Depth;
                continue;
            }
            if (reader.NamespaceURI != wordNamespace) continue;
            if (reader.LocalName == "body" && reader.Depth == 1)
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (foundBody) throw new InvalidDataException("Duplicate Word document body.");
                    foundBody = true;
                    inBody = !reader.IsEmptyElement;
                }
                else if (reader.NodeType == XmlNodeType.EndElement) inBody = false;
                continue;
            }
            if (!inBody) continue;

            if (reader.NodeType == XmlNodeType.Element)
            {
                // Removed/moved-away content is not part of this body-text projection.
                // Keep parsing the subtree so size, depth and cancellation still apply.
                if (reader.LocalName is "del" or "moveFrom")
                {
                    if (!reader.IsEmptyElement) excludedSubtreeDepth = reader.Depth;
                    continue;
                }
                if (reader.LocalName == "p" && paragraphDepth < 0 && !reader.IsEmptyElement)
                    paragraphDepth = reader.Depth;
                else if (paragraphDepth >= 0)
                {
                    if (reader.LocalName == "r" && !reader.IsEmptyElement)
                        runs.Push(new RunProjection(reader.Depth, paragraph.Length));
                    else if (runs.TryPeek(out var activeRun) && reader.LocalName == "rPr"
                        && reader.Depth == activeRun.Depth + 1 && !reader.IsEmptyElement)
                        activeRun.PropertiesDepth = reader.Depth;
                    else if (runs.TryPeek(out activeRun) && reader.LocalName == "vanish"
                        && activeRun.PropertiesDepth >= 0 && reader.Depth == activeRun.PropertiesDepth + 1)
                        activeRun.Hidden |= reader.GetAttribute("val", wordNamespace)?.Trim() is not ("0" or "false" or "off");
                    else if (reader.LocalName == "t" && !reader.IsEmptyElement) textDepth = reader.Depth;
                    else if (reader.LocalName is "tab" or "ptab") paragraph.Append('\t');
                    // This is a plain-text projection, so normalize the visible
                    // nonbreaking hyphen for ordinary identifier searches.
                    else if (reader.LocalName == "noBreakHyphen") paragraph.Append('-');
                    else if (reader.LocalName is "br" or "cr") paragraph.Append('\n');
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && runs.TryPeek(out var activeRun)
                && reader.Depth == activeRun.PropertiesDepth && reader.LocalName == "rPr")
                activeRun.PropertiesDepth = -1;
            else if (reader.NodeType == XmlNodeType.EndElement && runs.TryPeek(out activeRun)
                && reader.Depth == activeRun.Depth && reader.LocalName == "r")
            {
                runs.Pop();
                // Text remains staged until the full part passes validation; a
                // late declaration can still retire all text from this run.
                if (activeRun.Hidden) paragraph.Length = activeRun.Offset;
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == paragraphDepth && reader.LocalName == "p")
            {
                if (paragraph.Length > 0) paragraphs.Add(paragraph.ToString());
                paragraph.Clear();
                paragraphDepth = -1;
            }
        }
        if (!foundBody) throw new InvalidDataException("No Word document body.");
        if (skippedAlternates) sink.Note ??= "Unresolved Word AlternateContent was omitted.";
        foreach (string text in paragraphs)
        {
            if (sink.Exhausted) break;
            sink.Line(text);
        }
        return true;
    }
}
