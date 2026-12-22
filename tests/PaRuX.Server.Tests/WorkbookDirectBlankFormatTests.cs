using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkbookDirectBlankFormatTests
{
    [Theory]
    [InlineData(";;;","true",false,false)]
    [InlineData(";;;","1",true,false)]
    [InlineData(";;;","false",false,true)]
    [InlineData("0.00","true",false,true)]
    [InlineData("\";;;\"","true",false,true)]
    public void Structured_workbook_only_omits_the_direct_canonical_blank_format(
        string formatCode, string apply, bool macroEnabled, bool retained)
    {
        WithWorkbook(formatCode, apply, macroEnabled, false, path =>
        {
            var result = Extract(path);
            Assert.Equal(retained, result.FullText.Contains("sentinelcell", StringComparison.Ordinal));
            Assert.Contains("ordinaryneighbor", result.FullText);
            Assert.Equal(retained ? "Saved!A7:D7" : "Saved!D7:D7",
                Assert.Single(result.Segments).Position.Describe());
        });
    }

    [Fact]
    public void Conflicting_custom_id_is_not_confirmed_visible()
    {
        WithWorkbook(";;;", "true", false, true, path =>
        {
            var result = Extract(path);
            Assert.DoesNotContain("sentinelcell", result.FullText);
            Assert.Contains("ordinaryneighbor", result.FullText);
            Assert.Contains("ambiguous direct styles", result.Note);
            Assert.Equal("Saved!D7:D7", Assert.Single(result.Segments).Position.Describe());
        });
    }

    private static ExtractedDocument Extract(string path) =>
        new OpenXmlSpreadsheetExtractor().Extract(path, new ExtractionLimits(), default);

    private static void WithWorkbook(string code, string apply, bool macroEnabled, bool duplicate, Action<string> check)
    {
        var root = Directory.CreateTempSubdirectory("parux-blank-style-").FullName;
        try
        {
            string path = Path.Combine(root, macroEnabled ? "fixture.xlsm" : "fixture.xlsx");
            using (var doc = SpreadsheetDocument.Create(path, macroEnabled
                ? SpreadsheetDocumentType.MacroEnabledWorkbook : SpreadsheetDocumentType.Workbook))
            {
                var workbook = doc.AddWorkbookPart();
                var sheet = workbook.AddNewPart<WorksheetPart>();
                var styles = workbook.AddNewPart<WorkbookStylesPart>();
                var declared = new NumberingFormats(new NumberingFormat { NumberFormatId = 164U, FormatCode = code });
                if (duplicate) declared.Append(new NumberingFormat { NumberFormatId = 164U, FormatCode = "0.00" });
                styles.Stylesheet = new Stylesheet(declared, new CellFormats(
                    new CellFormat { NumberFormatId = 0U },
                    new CellFormat
                    {
                        NumberFormatId = 164U,
                        ApplyNumberFormat = new BooleanValue { InnerText = apply }
                    }));
                workbook.Workbook = new Workbook(new Sheets(new Sheet
                    { Id = workbook.GetIdOfPart(sheet), SheetId = 1U, Name = "Saved" }));
                sheet.Worksheet = new Worksheet(new SheetData(new Row(
                    TextCell("A7", "sentinelcell", 1U), TextCell("D7", "ordinaryneighbor", null))
                    { RowIndex = 7U }));
            }
            check(path);
        }
        finally { Directory.Delete(root, true); }
    }

    private static Cell TextCell(string coordinate, string value, uint? style) =>
        new(new InlineString(new Text(value)))
        {
            CellReference = coordinate,
            DataType = CellValues.InlineString,
            StyleIndex = style is uint index ? index : null
        };
}
