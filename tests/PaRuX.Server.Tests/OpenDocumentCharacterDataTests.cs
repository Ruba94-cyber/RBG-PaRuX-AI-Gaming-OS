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

    private ExtractedDocument Extract(string extension, string body)
    {
        string path = Path.Combine(_root, "synthetic" + extension);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var xml = new StreamWriter(zip.CreateEntry("content.xml").Open()))
        {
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

        return new OpenDocumentExtractor().Extract(path, ExtractionLimits.Default, default);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
