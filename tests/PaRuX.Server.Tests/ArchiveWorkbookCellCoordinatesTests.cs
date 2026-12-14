using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Server.Knowledge;
using Xunit;
using SheetXml = DocumentFormat.OpenXml.Spreadsheet;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkbookCellCoordinatesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-archive-workbook-coordinate-").FullName;

    [Fact]
    public void Ordered_cells_without_explicit_addresses_keep_exact_visible_sheet_and_nested_archive_citations()
    {
        var populated = Row(7,
            Inline(null, "Seed catalog"),
            new SheetXml.Cell(new SheetXml.CellFormula("1+1"), new SheetXml.CellValue("Unindexed cached value"))
                { DataType = SheetXml.CellValues.String },
            new SheetXml.Cell(),
            Inline(null, "After the empty position"),
            Inline("F7", "Explicit sparse label"),
            Inline(null, "Following label"));
        byte[] book = Workbook((SheetXml.SheetStateValues.Hidden, new[] { Row(1, Inline(null, "Hidden shelf")) }),
            (SheetXml.SheetStateValues.Visible, new[] { populated }));
        byte[] inner = Zip(("documents/shelf.xlsx", book));
        string path = Path.Combine(_root, "library.zip");
        File.WriteAllBytes(path, Zip(("nested.zip", inner)));

        var document = StructuredDocumentExtractor.Extract(path);
        var segment = Assert.Single(document.Segments, x => x.Position.CellRange is not null);
        Assert.Equal("A7=Seed catalog | D7=After the empty position | F7=Explicit sparse label | G7=Following label",
            segment.Text);
        Assert.Equal("xl/worksheets/sheet2.xml", segment.Position.Sheet);
        Assert.Equal("A7:G7", segment.Position.CellRange);
        Assert.Equal(new[] { "nested.zip", "documents/shelf.xlsx" }, segment.Position.ArchiveMemberPath.ToArray());
        Assert.DoesNotContain("Hidden shelf", document.FullText, StringComparison.Ordinal);
        Assert.DoesNotContain("Unindexed cached value", document.FullText, StringComparison.Ordinal);
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Fact]
    public void Direct_and_archived_workbook_readers_only_index_visible_sheets()
    {
        byte[] book = Workbook(
            (SheetXml.SheetStateValues.Visible, [Row(1, Inline("A1", "Visible pencil fixture"))]),
            (SheetXml.SheetStateValues.Hidden, [Row(1, Inline("A1", "Hidden ruler fixture"))]),
            (SheetXml.SheetStateValues.VeryHidden, [Row(1, Inline("A1", "Very hidden eraser fixture"))]));

        string direct = Path.Combine(_root, "stationery.xlsx");
        File.WriteAllBytes(direct, book);
        string structured = StructuredDocumentExtractor.Extract(direct).FullText;
        string classic = PaRuX.Server.DocumentTextExtractor.Extract(direct, default);
        foreach (string text in new[] { structured, classic })
        {
            Assert.Contains("Visible pencil fixture", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Hidden ruler fixture", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Very hidden eraser fixture", text, StringComparison.Ordinal);
        }

        string archivePath = Path.Combine(_root, "stationery.zip");
        File.WriteAllBytes(archivePath, Zip(("documents/stationery.xlsx", book)));
        string archived = StructuredDocumentExtractor.Extract(archivePath).FullText;
        Assert.Contains("Visible pencil fixture", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("Hidden ruler fixture", archived, StringComparison.Ordinal);
        Assert.DoesNotContain("Very hidden eraser fixture", archived, StringComparison.Ordinal);
    }

    [Fact]
    public void Standalone_sparse_rows_keep_literal_coordinates_and_omit_unanchored_cells()
    {
        byte[] book = Workbook((SheetXml.SheetStateValues.Visible,
        [
            Row(7, Inline("A7", "11"), new SheetXml.Cell(), Inline(null, "33"),
                Inline("F7", "66"), Inline(null, "77")),
            Row(9, new SheetXml.Cell()),
            new SheetXml.Row(Inline(null, "unanchored prefix"), Inline("B12", "122"), Inline("C12", "123"))
        ]));

        var document = ReadStandalone(book);
        Assert.Equal(new[] { "A7:G7", "B12:C12" }, document.Segments.Select(segment => segment.Position.CellRange));
        Assert.Equal("11\t33\t66\t77\n122\t123", document.FullText);
        Assert.Contains("omitted ambiguous cell coordinates", document.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Standalone_duplicate_blank_conflicting_and_invalid_references_do_not_claim_a_cell()
    {
        var duplicateBlank = new SheetXml.Cell { CellReference = "B7" };
        byte[] book = Workbook((SheetXml.SheetStateValues.Visible,
        [
            Row(7, Inline("A8", "wrong row"), Inline("B7", "duplicate text"), duplicateBlank,
                Inline(null, "unsafe inferred text"), Inline("C7", "91"), Inline("XFE7", "outside grid")),
            new SheetXml.Row(Inline("A12", "inconsistent first row"), Inline("B11", "inconsistent second row"))
        ]));

        var document = ReadStandalone(book);
        Assert.Equal("C7:C7", Assert.Single(document.Segments).Position.CellRange);
        Assert.Equal("91", document.FullText);
        Assert.Contains("omitted ambiguous cell coordinates", document.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Standalone_backtracking_rows_retire_only_that_worksheet_and_its_earlier_citations()
    {
        byte[] book = Workbook(
            (SheetXml.SheetStateValues.Visible, [Row(3, Inline("C3", "already flushed value")),
                Row(4, Inline("D4", "second value")), Row(3, Inline("C3", "contradiction"))]),
            (SheetXml.SheetStateValues.Visible, [Row(5, Inline("F5", "independent value"))]));

        var document = ReadStandalone(book);
        var segment = Assert.Single(document.Segments);
        Assert.Equal("Fixture 2!F5:F5", segment.Position.Describe());
        Assert.Equal(0, segment.Position.CharOffset);
        Assert.Contains("independent value", segment.Text);
        Assert.DoesNotContain("already flushed value", document.FullText);
        Assert.Contains("omitted ambiguous cell coordinates", document.Note, StringComparison.Ordinal);
    }

    private ExtractedDocument ReadStandalone(byte[] book)
    {
        string path = Path.Combine(_root, "coordinates.xlsx");
        File.WriteAllBytes(path, book);
        return StructuredDocumentExtractor.Extract(path,
            new ExtractionLimits(SpreadsheetRowsPerSegment: 1));
    }

    [Fact]
    public void Conflicting_or_unanchored_coordinates_never_create_a_guessed_citation()
    {
        byte[] book = Workbook((SheetXml.SheetStateValues.Visible,
        [
            Row(7, Inline(null, "Uncertain prefix"), Inline("A8", "Contradictory row"), Inline("C7", "Stable explicit cell")),
            new SheetXml.Row(Inline(null, "Unanchored literal"), Inline("B12", "An explicit coordinate"))
        ]));
        var document = ReadBook(book);
        Assert.Equal(new[] { "C7", "B12" }, document.Segments.Select(item => item.Position.CellRange));
        Assert.Equal("C7=Stable explicit cell\nB12=An explicit coordinate", document.FullText);
        Assert.Contains("omitted ambiguous cell coordinates", document.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Implicit_column_boundary_and_row_budget_keep_only_valid_prefix_coordinates()
    {
        byte[] book = Workbook(
            (SheetXml.SheetStateValues.Visible,
            [
                Row(9, Inline("XFC9", "Near the end"), Inline(null, "Last column")),
                Row(10, Inline("XFD10", "Last explicit item"), Inline(null, "Outside the grid"))
            ]));
        var first = ReadBook(book, new ExtractionLimits(MaxSpreadsheetRows: 1));
        Assert.True(first.Truncated);
        Assert.Equal("XFC9=Near the end | XFD9=Last column", first.FullText);
        Assert.Equal("XFC9:XFD9", Assert.Single(first.Segments).Position.CellRange);

        var all = ReadBook(book);
        Assert.Equal(new[] { "XFC9:XFD9", "XFD10" }, all.Segments.Select(item => item.Position.CellRange));
        Assert.DoesNotContain("Outside the grid", all.FullText, StringComparison.Ordinal);
    }

    [Fact]
    public void Inferred_cell_values_share_existing_row_character_cap()
    {
        byte[] book = Workbook(
            (SheetXml.SheetStateValues.Visible, [Row(12, Inline(null, new string('a', 80)), Inline(null, "Not reached"))]));
        var document = ReadBook(book, new ExtractionLimits(SegmentCharacters: 20));
        Assert.True(document.Truncated);
        var segment = Assert.Single(document.Segments);
        Assert.Equal("A12=" + new string('a', 16), segment.Text);
        Assert.Equal("A12", segment.Position.CellRange);
    }

    private static ExtractedDocument ReadBook(byte[] data, ExtractionLimits? limits = null)
    {
        using var input = new MemoryStream(data, writable: false);
        var sink = new ExtractionSink(limits ?? ExtractionLimits.Default, default);
        sink.Truncated |= !ArchiveWorkbookTextReader.Read(input, sink, expandedBytesRemaining: 8L * 1024 * 1024);
        return sink.Build("fixture.xlsx", "archive-workbook-coordinate-fixture");
    }

    private static SheetXml.Cell Inline(string? address, string value)
    {
        var cell = new SheetXml.Cell(new SheetXml.InlineString(new SheetXml.Text(value)))
            { DataType = SheetXml.CellValues.InlineString };
        if (address is not null) cell.CellReference = address;
        return cell;
    }

    private static SheetXml.Row Row(uint index, params SheetXml.Cell[] cells) =>
        new SheetXml.Row(cells) { RowIndex = index };

    private static byte[] Workbook(params (SheetXml.SheetStateValues State, SheetXml.Row[] Rows)[] scenarios)
    {
        using var buffer = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(buffer, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var book = document.AddWorkbookPart();
            var sheets = new SheetXml.Sheets();
            uint id = 0;
            foreach (var (state, rows) in scenarios)
            {
                var xml = book.AddNewPart<WorksheetPart>();
                xml.Worksheet = new SheetXml.Worksheet(new SheetXml.SheetData(rows));
                sheets.AppendChild(new SheetXml.Sheet { Id = book.GetIdOfPart(xml), SheetId = ++id, Name = "Fixture " + id, State = state });
            }
            book.Workbook = new SheetXml.Workbook(sheets);
        }
        return buffer.ToArray();
    }

    private static byte[] Zip(params (string Name, byte[] Payload)[] files)
    {
        using var buffer = new MemoryStream();
        using (var package = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, payload) in files)
            {
                using var stream = package.CreateEntry(name).Open();
                stream.Write(payload);
            }
        return buffer.ToArray();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
