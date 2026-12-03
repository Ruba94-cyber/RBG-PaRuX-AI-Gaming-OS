using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StructuredSpreadsheetRootTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-xlsx-roots-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Empty_workbook_part_reports_a_typed_data_error_instead_of_dereferencing_missing_xml_root()
    {
        string path = WorkbookPath("incomplete.xlsx");
        using (var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            var book = document.AddWorkbookPart();
            book.FeedData(new MemoryStream());
        }

        Assert.Throws<InvalidDataException>(() =>
            new OpenXmlSpreadsheetExtractor().Extract(path, ExtractionLimits.Default, default));
    }

    [Fact]
    public void Shared_cell_without_its_string_table_is_not_published_as_a_number()
    {
        string path = WorkbookPath("missing-table.xlsx");
        using (var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            AddSheet(document, new Cell
            {
                CellReference = "A1", DataType = CellValues.SharedString, CellValue = new CellValue("0")
            });
        }

        Assert.Throws<InvalidDataException>(() =>
            new OpenXmlSpreadsheetExtractor().Extract(path, ExtractionLimits.Default, default));
    }

    [Fact]
    public void Declared_but_empty_shared_table_part_reports_a_typed_data_error()
    {
        string path = WorkbookPath("incomplete-table.xlsx");
        using (var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            var book = AddSheet(document, new Cell
            {
                CellReference = "A1", DataType = CellValues.SharedString, CellValue = new CellValue("0")
            });
            book.AddNewPart<SharedStringTablePart>().FeedData(new MemoryStream());
        }

        Assert.Throws<InvalidDataException>(() =>
            new OpenXmlSpreadsheetExtractor().Extract(path, ExtractionLimits.Default, default));
    }

    [Fact]
    public void Optional_table_is_not_required_for_literal_cells_and_resolves_valid_shared_cells_when_present()
    {
        string literalPath = WorkbookPath("literal.xlsx");
        using (var document = SpreadsheetDocument.Create(literalPath, SpreadsheetDocumentType.Workbook))
            AddSheet(document, new Cell { CellReference = "A1", DataType = CellValues.Number, CellValue = new CellValue("17") });

        string sharedPath = WorkbookPath("shared.xlsx");
        using (var document = SpreadsheetDocument.Create(sharedPath, SpreadsheetDocumentType.Workbook))
        {
            var book = AddSheet(document, new Cell
            {
                CellReference = "A1", DataType = CellValues.SharedString, CellValue = new CellValue("0")
            });
            var strings = book.AddNewPart<SharedStringTablePart>();
            strings.SharedStringTable = new SharedStringTable(new SharedStringItem(new Text("Reviewed part")));
        }

        var extractor = new OpenXmlSpreadsheetExtractor();
        Assert.Equal("17", Assert.Single(extractor.Extract(literalPath, ExtractionLimits.Default, default).Segments).Text);
        var shared = Assert.Single(extractor.Extract(sharedPath, ExtractionLimits.Default, default).Segments);
        Assert.Equal("columns: Reviewed part", shared.Text);
        Assert.Equal("Parts!A1:A1", shared.Position.Describe());
    }

    private string WorkbookPath(string fileName)
    {
        Directory.CreateDirectory(_root);
        return Path.Combine(_root, fileName);
    }

    private static WorkbookPart AddSheet(SpreadsheetDocument document, Cell cell)
    {
        var book = document.AddWorkbookPart();
        var sheet = book.AddNewPart<WorksheetPart>();
        sheet.Worksheet = new Worksheet(new SheetData(new Row(cell) { RowIndex = 1U }));
        book.Workbook = new Workbook(new Sheets(new Sheet { Name = "Parts", SheetId = 1U, Id = book.GetIdOfPart(sheet) }));
        return book;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
