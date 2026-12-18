using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OpenDocumentCharacterDataTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("odf-character-data-").FullName;

    [Theory]
    [InlineData(".odt")]
    [InlineData(".ott")]
    public void Literal_character_data_is_visible_text_but_excluded_changes_and_annotations_stay_hidden(string extension)
    {
        var document = Extract(extension, """
            <office:text>
              <text:tracked-changes><text:p><![CDATA[Deleted <content>]]></text:p></text:tracked-changes>
              <text:h text:outline-level="1"><![CDATA[Scope & limits]]></text:h>
              <text:p>Observe <![CDATA[A < B & C]]><office:annotation><text:p><![CDATA[Private annotation]]></text:p></office:annotation> before publishing.</text:p>
            </office:text>
            """);

        Assert.False(document.Truncated);
        var segment = Assert.Single(document.Segments);
        Assert.Equal("§ Scope & limits", segment.Position.Describe());
        Assert.Equal("Scope & limits\nObserve A < B & C before publishing.", segment.Text);
    }

    [Theory]
    [InlineData(".ods")]
    [InlineData(".ots")]
    public void Cell_character_data_preserves_only_visible_source_coordinates(string extension)
    {
        var document = Extract(extension, """
            <office:spreadsheet>
              <table:table table:name="Inventory">
                <table:table-row table:visibility="collapse"><table:table-cell><text:p><![CDATA[Filtered retained cell]]></text:p></table:table-cell></table:table-row>
                <table:table-row><table:table-cell table:number-columns-repeated="2"/>
                  <table:table-cell><text:p><![CDATA[A < B & C]]></text:p></table:table-cell>
                </table:table-row>
              </table:table>
            </office:spreadsheet>
            """);

        Assert.False(document.Truncated);
        var segment = Assert.Single(document.Segments);
        Assert.Equal("Inventory!C2:C2", segment.Position.Describe());
        Assert.Equal("A < B & C", segment.Text);
    }

    [Theory]
    [InlineData(".odp")]
    [InlineData(".otp")]
    public void Slide_character_data_keeps_the_package_ordinal_and_never_adopts_speaker_notes(string extension)
    {
        var document = Extract(extension, """
            <office:presentation>
              <draw:page presentation:visibility="hidden"><text:p><![CDATA[Hidden retained slide]]></text:p></draw:page>
              <draw:page><text:p><![CDATA[A < B & C]]></text:p>
                <presentation:notes><text:p><![CDATA[Private notes]]></text:p></presentation:notes>
              </draw:page>
            </office:presentation>
            """);

        Assert.False(document.Truncated);
        var segment = Assert.Single(document.Segments);
        Assert.Equal("slide 2", segment.Position.Describe());
        Assert.Equal("A < B & C", segment.Text);
    }

    [Theory]
    [InlineData(".odp")]
    [InlineData(".otp")]
    public void Heading_paths_never_inherit_hierarchy_from_a_previous_slide(string extension)
    {
        var document = Extract(extension, """
            <office:presentation>
              <draw:page><text:h text:outline-level="1">Prior title</text:h></draw:page>
              <draw:page presentation:visibility="hidden"><text:h text:outline-level="1">Hidden title</text:h></draw:page>
              <draw:page><text:h text:outline-level="2">Independent title</text:h>
                <text:h text:outline-level="3">Nested detail</text:h>
                <text:p>Visible detail.</text:p>
              </draw:page>
            </office:presentation>
            """);

        Assert.Equal(new[]
        {
            "slide 1, § Prior title",
            "slide 3, § Independent title",
            "slide 3, § Independent title > Nested detail"
        }, document.Segments.Select(segment => segment.Position.Describe()));
        Assert.Contains("Visible detail.", document.FullText);
    }

    [Theory]
    [InlineData(".odt", "content.xml", "content.xml")]
    [InlineData(".ods", "content.xml", "Content.xml")]
    [InlineData(".odp", "CONTENT.XML", "content.xml")]
    public void Ambiguous_root_content_is_rejected_before_publication(string extension, string first, string second)
    {
        string path = SavePackage(extension,
            (first, "<office:text><text:p>First ambiguous body</text:p></office:text>"),
            (second, "<office:text><text:p>Competing ambiguous body</text:p></office:text>"));
        using var member = new ArchiveSourceLifetime(File.OpenRead(path));
        var extractor = new OpenDocumentExtractor();
        var sink = new ExtractionSink(ExtractionLimits.Default, default)
        {
            Prefix = "snapshot.zip!synthetic" + extension,
            ArchiveMemberPath = ["synthetic" + extension]
        };

        Assert.Throws<InvalidDataException>(() => extractor.ReadOwned(member, "synthetic" + extension, sink));
        Assert.Empty(sink.Build("snapshot.zip", extractor.Name).Segments);
        Assert.Throws<InvalidDataException>(() => extractor.Extract(path, ExtractionLimits.Default, default));
    }

    [Fact]
    public void Embedded_content_with_same_leaf_does_not_replace_the_canonical_root()
    {
        string path = SavePackage(".odt",
            ("Object 1/content.xml", "<office:text><text:p>Unrelated embedded body</text:p></office:text>"),
            ("content.xml", "<office:text><text:p>Canonical root body</text:p></office:text>"));

        var document = new OpenDocumentExtractor().Extract(path, ExtractionLimits.Default, default);

        Assert.Equal("Canonical root body", Assert.Single(document.Segments).Text);
        Assert.False(document.Truncated);
    }

    private ExtractedDocument Extract(string extension, string body) =>
        new OpenDocumentExtractor().Extract(SavePackage(extension, ("content.xml", body)), ExtractionLimits.Default, default);

    private string SavePackage(string extension, params (string Name, string Body)[] entries)
    {
        string path = Path.Combine(_root, "synthetic" + extension);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, body) in entries)
        {
            using var xml = new StreamWriter(zip.CreateEntry(name).Open());
            xml.Write($$"""
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                    xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
                    xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0"
                    xmlns:presentation="urn:oasis:names:tc:opendocument:xmlns:presentation:1.0">
                  <office:body>{{body}}</office:body>
                </office:document-content>
                """);
        }

        return path;
    }

    public void Dispose() => Directory.Delete(_root, true);
}
