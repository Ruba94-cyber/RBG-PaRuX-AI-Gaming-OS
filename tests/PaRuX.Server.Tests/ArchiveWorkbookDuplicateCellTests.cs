using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkbookDuplicateCellTests
{
    private const string SheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Package = "http://schemas.openxmlformats.org/package/2006/relationships";

    [Theory]
    [InlineData("<c r='A7' t='inlineStr'><is><t>Competing value</t></is></c>")]
    [InlineData("<c r='A7'><f>1+2</f><v>3</v></c>")]
    [InlineData("<c r='A7'/>")]
    public void No_text_is_cited_for_an_address_claimed_by_multiple_cells(string duplicate)
    {
        var document = Read("<row r='7'>" + Cell("A7", "Conflicting first")
            + Cell("B7", "Unambiguous note") + duplicate + Cell("D7", "Unambiguous conclusion") + "</row>");
        var segment = Assert.Single(document.Segments);
        Assert.Equal("B7=Unambiguous note | D7=Unambiguous conclusion", segment.Text);
        Assert.Equal("B7:D7", segment.Position.CellRange);
        Assert.Equal("xl/worksheets/sheet.xml", segment.Position.Sheet);
        Assert.Contains("omitted ambiguous cell coordinates", document.Note);
        Assert.False(document.Truncated);
    }

    [Fact]
    public void Duplicate_ownership_invalidates_implicit_positions_but_leaves_unique_explicit_cells()
    {
        var document = Read("<row r='7'>" + Cell("A7", "First") + "<c t='inlineStr'><is><t>Unclear</t></is></c>"
            + Cell("A7", "Duplicate") + Cell("C7", "Stable") + "</row>");
        Assert.Equal("C7=Stable", document.FullText);
        Assert.Equal("C7", Assert.Single(document.Segments).Position.CellRange);
    }

    [Fact]
    public void Same_column_is_not_a_duplicate_across_different_proven_rows()
    {
        var document = Read("<row r='7'>" + Cell("A7", "First") + "</row><row r='8'>" + Cell("A8", "Second") + "</row>");
        Assert.Equal(new[] { "A7", "A8" }, document.Segments.Select(segment => segment.Position.CellRange));
        Assert.Null(document.Note);
    }

    private static string Cell(string address, string value) =>
        $"<c r='{address}' t='inlineStr'><is><t>{value}</t></is></c>";

    private static ExtractedDocument Read(string rows)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("[Content_Types].xml", "<Types/>");
            Add("_rels/.rels",
                $"<Relationships xmlns='{Package}'><Relationship Id='r0' Type='{Rel}/officeDocument' Target='xl/workbook.xml'/></Relationships>");
            Add("xl/workbook.xml",
                $"<workbook xmlns='{SheetNs}' xmlns:r='{Rel}'><sheets><sheet name='Example' sheetId='1' r:id='r1'/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels",
                $"<Relationships xmlns='{Package}'><Relationship Id='r1' Type='{Rel}/worksheet' Target='worksheets/sheet.xml'/></Relationships>");
            Add("xl/worksheets/sheet.xml", $"<worksheet xmlns='{SheetNs}'><sheetData>{rows}</sheetData></worksheet>");
            void Add(string name, string xml)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(Encoding.UTF8.GetBytes(xml));
            }
        }
        buffer.Position = 0;
        var sink = new ExtractionSink(ExtractionLimits.Default, default);
        sink.Truncated |= !ArchiveWorkbookTextReader.Read(buffer, sink, 8L * 1024 * 1024);
        return sink.Build("fixture.xlsx", "archive-workbook-duplicate-cell-fixture");
    }
}
