using System.IO.Compression;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchivePresentationIdentityTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("255")]
    [InlineData("2147483648")]
    [InlineData("not-an-id")]
    [InlineData("256")]
    [InlineData("000256")]
    [InlineData(" +256 ")]
    public void Ambiguous_or_invalid_persistent_id_is_rejected_before_any_slide_is_read(string? secondId)
    {
        using var zip = Package(secondId, strict: false);
        var sink = new Knowledge.ExtractionSink(Knowledge.ExtractionLimits.Default, default);
        Assert.Throws<InvalidDataException>(() => Knowledge.ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        Assert.Empty(sink.Build("fixture.pptx", "archive").Segments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Distinct_canonical_illustration_parts_still_project_in_manifest_order(bool strict)
    {
        using var zip = Package("2147483647", strict);
        var sink = new Knowledge.ExtractionSink(Knowledge.ExtractionLimits.Default, default);
        Assert.True(Knowledge.ArchivePresentationTextReader.Read(zip, sink, 1_000_000));
        Assert.Collection(sink.Build("fixture.pptx", "archive").Segments,
            slide => { Assert.Equal("First slide", slide.Text); Assert.Equal("ppt/slides/slide2.xml", slide.Position.Heading); },
            slide => { Assert.Equal("Second slide", slide.Text); Assert.Equal("ppt/slides/slide1.xml", slide.Position.Heading); });
    }

    private static MemoryStream Package(string? secondId, bool strict)
    {
        const string pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
        string office = strict ? "http://purl.oclc.org/ooxml/officeDocument/relationships"
            : "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        string xml = strict ? "http://purl.oclc.org/ooxml" : "http://schemas.openxmlformats.org";
        string nsSuffix = strict ? "/main" : "/2006/main";
        string p = xml + "/presentationml" + nsSuffix, a = xml + "/drawingml" + nsSuffix;
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            string Slide(string content) => $"<p:sld xmlns:p='{p}' xmlns:a='{a}'><p:cSld><p:spTree>"
                + "<p:nvGrpSpPr><p:cNvPr/></p:nvGrpSpPr><p:sp><p:nvSpPr><p:cNvPr/></p:nvSpPr>"
                + $"<p:txBody><a:p><a:r><a:t>{content}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>";
            Write("[Content_Types].xml", "<Types/>");
            Write("_rels/.rels", $"<Relationships xmlns='{pkg}'><Relationship Id='root' Type='{office}/officeDocument' Target='ppt/presentation.xml'/></Relationships>");
            string idAttribute = secondId is null ? "" : $" id='{secondId}'";
            Write("ppt/presentation.xml", $"<p:presentation xmlns:p='{p}' xmlns:r='{office}'><p:sldIdLst>"
                + $"<p:sldId id='256' r:id='one'/><p:sldId{idAttribute} r:id='two'/></p:sldIdLst></p:presentation>");
            Write("ppt/_rels/presentation.xml.rels", $"<Relationships xmlns='{pkg}'>"
                + $"<Relationship Id='one' Type='{office}/slide' Target='slides/slide2.xml'/>"
                + $"<Relationship Id='two' Type='{office}/slide' Target='slides/slide1.xml'/></Relationships>");
            Write("ppt/slides/slide1.xml", Slide("Second slide"));
            Write("ppt/slides/slide2.xml", Slide("First slide"));
        }
        stream.Position = 0;
        return stream;
    }
}
