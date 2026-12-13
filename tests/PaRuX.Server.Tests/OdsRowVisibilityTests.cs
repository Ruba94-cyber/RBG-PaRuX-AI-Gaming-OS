using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OdsRowVisibilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ods-row-visibility-").FullName;

    [Theory]
    [InlineData(".ods", "collapse")]
    [InlineData(".ots", "filter")]
    [InlineData(".ods", "unknown")]
    [InlineData(".ods", "")]
    [InlineData(".ods", "Visible")]
    public void Excluded_repeated_rows_do_not_supply_text_or_widen_visible_citations(string extension, string visibility)
    {
        var doc = Extract(extension, $$"""
            <table:table table:name="Inventory">
              <table:table-row table:visibility="visible">
                <table:table-cell table:number-columns-repeated="2"/>
                <table:table-cell><text:p>Visible stock</text:p></table:table-cell>
              </table:table-row>
              <table:table-row table:visibility="{{visibility}}" table:number-rows-repeated="1000">
                <table:table-cell office:value-type="float" office:value="812604" table:formula="of:=SUM([.A1:.A2])"/>
                <table:table-cell><text:h>Retained row label</text:h></table:table-cell>
              </table:table-row>
              <table:table-row>
                <table:table-cell/>
                <table:table-cell><text:p>Visible reorder point</text:p></table:table-cell>
              </table:table-row>
            </table:table>
            <table:table table:name="Second">
              <table:table-row><table:table-cell><text:p>Visible independent sheet</text:p></table:table-cell></table:table-row>
            </table:table>
            """, new ExtractionLimits(MaxSpreadsheetRows: 3));

        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "Inventory!C1:C1", "Inventory!B1002:B1002", "Second!A1:A1" },
            doc.Segments.Select(segment => segment.Position.Describe()));
        Assert.Equal(new[] { "Visible stock", "Visible reorder point", "Visible independent sheet" }, doc.Segments.Select(segment => segment.Text));
        Assert.DoesNotContain("812604", doc.FullText);
        Assert.DoesNotContain("Retained row label", doc.FullText);
    }

    [Fact]
    public void Empty_excluded_row_splits_blocks_even_without_its_own_content()
    {
        var doc = Extract(".ods", """
            <table:table table:name="Stock">
              <table:table-row><table:table-cell><text:p>First visible row</text:p></table:table-cell></table:table-row>
              <table:table-row table:visibility="filter"/>
              <table:table-row><table:table-cell><text:p>Second visible row</text:p></table:table-cell></table:table-row>
            </table:table>
            """);

        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "Stock!A1:A1", "Stock!A3:A3" }, doc.Segments.Select(segment => segment.Position.Describe()));
    }

    [Fact]
    public void Hidden_row_contents_cannot_mutate_sheet_coordinates_or_consume_visible_rows()
    {
        var doc = Extract(".ods", """
            <table:table table:name="First">
              <table:table-row table:visibility="collapse" table:number-rows-repeated="3">
                <table:table-cell table:number-columns-repeated="invalid">
                  <office:annotation><text:p>Do not index annotation</text:p></office:annotation>
                  <table:table table:name="Nested"><table:table-row><table:table-cell><text:p>Do not index nested cell</text:p></table:table-cell></table:table-row></table:table>
                </table:table-cell>
              </table:table-row>
              <table:table-row><table:table-cell><text:p>Recovered visible row</text:p></table:table-cell></table:table-row>
            </table:table>
            <table:table table:name="Second">
              <table:table-row><table:table-cell><text:p>Visible other sheet</text:p></table:table-cell></table:table-row>
            </table:table>
            """, new ExtractionLimits(MaxSpreadsheetRows: 2));

        Assert.False(doc.Truncated);
        Assert.Equal(new[] { "First!A4:A4", "Second!A1:A1" }, doc.Segments.Select(segment => segment.Position.Describe()));
        Assert.Equal(new[] { "Recovered visible row", "Visible other sheet" }, doc.Segments.Select(segment => segment.Text));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("2147483647")]
    public void Unrepresentable_hidden_repeat_keeps_the_exact_known_prefix(string repeat)
    {
        var doc = Extract(".ods", $$"""
            <table:table table:name="Stock">
              <table:table-row><table:table-cell><text:p>Known row</text:p></table:table-cell></table:table-row>
              <table:table-row table:visibility="collapse" table:number-rows-repeated="{{repeat}}">
                <table:table-cell><text:p>Retained data</text:p></table:table-cell>
              </table:table-row>
              <table:table-row><table:table-cell><text:p>Unknown coordinates</text:p></table:table-cell></table:table-row>
            </table:table>
            """);

        Assert.True(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Stock!A1:A1", segment.Position.Describe());
        Assert.Equal("Known row", segment.Text);
    }

    [Fact]
    public void Largest_representable_hidden_run_resets_at_the_next_sheet_without_spending_row_budget()
    {
        var doc = Extract(".ods", """
            <table:table table:name="Previous">
              <table:table-row table:visibility="collapse" table:number-rows-repeated="2147483647">
                <table:table-cell><text:p>Hidden stored label</text:p></table:table-cell>
              </table:table-row>
            </table:table>
            <table:table table:name="Next">
              <table:table-row><table:table-cell><text:p>Visible reset</text:p></table:table-cell></table:table-row>
            </table:table>
            """, new ExtractionLimits(MaxSpreadsheetRows: 1));

        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Next!A1:A1", segment.Position.Describe());
        Assert.Equal("Visible reset", segment.Text);
    }

    [Fact]
    public void Ordinary_visible_rows_ignore_foreign_visibility_metadata()
    {
        var doc = Extract(".ods", """
            <table:table table:name="Stock" xmlns:custom="urn:example">
              <table:table-row table:visibility="visible"><table:table-cell><text:p>Explicit visible</text:p></table:table-cell></table:table-row>
              <table:table-row custom:visibility="collapse" table:number-rows-repeated="2">
                <table:table-cell><text:p>Default visible</text:p></table:table-cell>
              </table:table-row>
            </table:table>
            """);

        Assert.False(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("Stock!A1:A3", segment.Position.Describe());
        Assert.Equal("Explicit visible\nDefault visible", segment.Text);
    }

    [Fact]
    public void All_explicitly_hidden_rows_yield_no_searchable_content()
    {
        var doc = Extract(".ods", """
            <table:table table:name="Stock">
              <table:table-row table:visibility="filter"><table:table-cell><text:p>Retained label</text:p></table:table-cell></table:table-row>
            </table:table>
            """);
        Assert.Empty(doc.Segments);
        Assert.False(doc.Truncated);
    }

    [Fact]
    public void Archive_member_keeps_its_virtual_source_and_exact_visible_ranges()
    {
        const string prefix = "snapshot.zip!book.ods";
        string path = SaveWorkbook(".ods", """
            <table:table table:name="Inventory">
              <table:table-row><table:table-cell><text:p>Visible top</text:p></table:table-cell></table:table-row>
              <table:table-row table:visibility="collapse"><table:table-cell><text:p>Hidden middle</text:p></table:table-cell></table:table-row>
              <table:table-row><table:table-cell><text:p>Visible bottom</text:p></table:table-cell></table:table-row>
            </table:table>
            """);
        // Outer ArchiveExtractor passes this exact member stream and path state to the generic ODF reader.
        var sink = new ExtractionSink(ExtractionLimits.Default, default)
        {
            Prefix = prefix,
            ArchiveMemberPath = ["book.ods"]
        };
        var reader = new OpenDocumentExtractor();
        using var member = new ArchiveSourceLifetime(File.OpenRead(path));
        reader.ReadOwned(member, "book.ods", sink);
        var doc = sink.Build("snapshot.zip", reader.Name);

        Assert.Equal(new[] { "Inventory!A1:A1, § " + prefix, "Inventory!A3:A3, § " + prefix },
            doc.Segments.Select(segment => segment.Position.Describe()));
        Assert.All(doc.Segments, segment => Assert.Equal("book.ods", Assert.Single(segment.Position.ArchiveMemberPath)));
        Assert.Equal(new[] { "Visible top", "Visible bottom" }, doc.Segments.Select(segment => segment.Text));
    }

    private ExtractedDocument Extract(string extension, string sheets, ExtractionLimits? limits = null)
    {
        string path = SaveWorkbook(extension, sheets);
        var reader = new OpenDocumentExtractor();
        Assert.True(reader.CanHandle(path));
        return reader.Extract(path, limits ?? new ExtractionLimits(), default);
    }

    private string SaveWorkbook(string extension, string sheets)
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + extension);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var text = new StreamWriter(zip.CreateEntry("content.xml").Open()))
        {
            text.Write($$"""
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                    xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0">
                  <office:body><office:spreadsheet>{{sheets}}</office:spreadsheet></office:body>
                </office:document-content>
                """);
        }
        return path;
    }

    public void Dispose() => Directory.Delete(_root, true);
}
