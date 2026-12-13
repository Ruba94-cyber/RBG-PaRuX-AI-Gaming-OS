using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CsvCitationFidelityTests
{
    [Theory]
    [InlineData("data.csv", ',')]
    [InlineData("data.tsv", '\t')]
    public void Blank_records_preserve_logical_row_coordinates(string name, char d)
    {
        var doc = Read(name, $"name{d}note\r\n\r\nAda{d}\"one\r\ntwo\"\r\n \r\nBea{d}three\r\n{d}\r\n",
            new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
        Assert.Equal(new[] { "rows 1-1", "rows 3-3", "rows 5-5" },
            doc.Segments.Select(segment => segment.Position.CellRange));
        Assert.Equal(name + "!rows 3-3", doc.Segments[1].Position.Describe());
        Assert.Contains("note=one\r\ntwo", doc.Segments[1].Text);
        Assert.Contains("name=Bea", doc.Segments[2].Text);
    }

    [Fact]
    public void Trailing_empty_records_do_not_extend_the_citation()
    {
        var doc = Read("data.csv", "name,note\nAda,one\n,\n,\n");
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("rows 1-2", segment.Position.CellRange);
    }

    [Fact]
    public void Empty_rows_count_towards_the_spreadsheet_row_limit()
    {
        var doc = Read("data.csv", "name,note\n\nAda,one\n", new ExtractionLimits(MaxSpreadsheetRows: 2));
        Assert.True(doc.Truncated);
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("rows 1-1", segment.Position.CellRange);
        Assert.DoesNotContain("Ada", segment.Text);
    }

    [Fact]
    public void Wholly_blank_records_before_a_header_are_not_projected_as_columns()
    {
        var doc = Read("data.tsv", "\r\n\t \r\nname\tnote\r\nAda\tone\r\n");
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("rows 3-4", segment.Position.CellRange);
        Assert.Contains("columns: name | note", segment.Text);
        Assert.Contains("name=Ada; note=one", segment.Text);
    }

    [Fact]
    public void Numeric_first_record_still_uses_spreadsheet_column_labels()
    {
        var doc = Read("data.csv", "1,2\n3,4\n");
        var segment = Assert.Single(doc.Segments);
        Assert.Equal("rows 1-2", segment.Position.CellRange);
        Assert.Equal("A=1; B=2\nA=3; B=4", segment.Text);
    }

    private static ExtractedDocument Read(string name, string content, ExtractionLimits? limits = null)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        var sink = new ExtractionSink(limits ?? new ExtractionLimits(), CancellationToken.None);
        var extractor = new CsvExtractor();
        extractor.Read(stream, name, sink);
        return sink.Build(name, extractor.Name);
    }
}
