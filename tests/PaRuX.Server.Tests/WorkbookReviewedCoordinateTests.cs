using System;
using System.IO;
using System.Linq;
using System.Threading;
using DocumentFormat.OpenXml.Packaging;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;
using X = DocumentFormat.OpenXml.Spreadsheet;

namespace PaRuX.Server.Tests;

public sealed class WorkbookReviewedCoordinateTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "parux-reviewed-coordinates-" + Guid.NewGuid().ToString("N"));
    private readonly WorkbookEditProposalService _proposals;
    private readonly string _source;

    public WorkbookReviewedCoordinateTests()
    {
        Directory.CreateDirectory(_folder);
        var documents = new DocumentWriteService(Path.Combine(_folder, "state"));
        documents.SetOutputFolder(_folder);
        _source = documents.WriteWorkbook("source.xlsx", new WorkbookContent
        {
            Sheets = { Sheet("Sales", "A1", "Blue lantern"), Sheet("Spaced", "A1", "Brass lantern") }
        }).Path;
        _proposals = new WorkbookEditProposalService(documents);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Literal_sheet_alias_cannot_silently_edit_a_sibling_or_create_a_new_sheet(bool siblingExists)
    {
        Modify((part, _) =>
        {
            var sheets = part.Workbook!.Sheets!.Elements<X.Sheet>().ToArray();
            if (!siblingExists) sheets[0].Name = "Other";
            sheets[1].Name = " Sales ";
        });
        AssertRefused(" Sales ", "A1", "would change");
    }

    [Theory]
    [InlineData("duplicate address", "occurs more than once")]
    [InlineData("duplicate row", "row is ambiguous")]
    [InlineData("wrong row", "not in its declared worksheet row")]
    [InlineData("implicit target row", "row is ambiguous")]
    [InlineData("unaddressed cell in target row", "unaddressed cell")]
    [InlineData("malformed same address", "not in its declared worksheet row")]
    public void Ambiguous_target_cannot_produce_a_review(string defect, string detail)
    {
        Modify((_, data) =>
        {
            X.Row row = data.Elements<X.Row>().Single();
            X.Cell cell = row.Elements<X.Cell>().Single();
            switch (defect)
            {
                case "duplicate address": row.Append(Literal("a1", "second lantern")); break;
                case "duplicate row": data.Append(new X.Row(Literal("B1", "second lantern")) { RowIndex = 1U }); break;
                case "wrong row": row.RowIndex = 2U; break;
                case "implicit target row": row.RowIndex = null; break;
                case "unaddressed cell in target row": cell.CellReference = null; break;
                case "malformed same address": cell.CellReference = "$A$1"; break;
            }
        });
        AssertRefused("Sales", "A1", detail);
    }

    [Fact]
    public void Worksheet_cannot_be_edited_through_one_name_when_another_name_shares_the_same_part()
    {
        Modify((part, _) =>
        {
            var sheets = part.Workbook!.Sheets!.Elements<X.Sheet>().ToArray();
            sheets[1].Id = sheets[0].Id!.Value;
        });
        AssertRefused("Sales", "A1", "shared by more than one sheet name");
    }

    [Theory]
    [InlineData("A1", "Blue lantern")]
    [InlineData("B1", "(empty)")]
    [InlineData("B2", "(empty)")]
    public void Reviewed_exact_targets_update_or_insert_without_affecting_sibling_sheets_or_unrelated_rows(string target, string before)
    {
        // Only a competing target coordinate makes the reviewed edit ambiguous.
        // Old unrelated rows are preserved, not repaired or mistaken for the edit.
        Modify((_, data) =>
        {
            data.Append(new X.Row(Literal("B9", "North")) { RowIndex = 9U });
            data.Append(new X.Row(Literal("C9", "South")) { RowIndex = 9U });
        });
        byte[] sourceBytes = File.ReadAllBytes(_source);
        var proposal = _proposals.Propose("chat", "source.xlsx", "copy.xlsx",
            new WorkbookContent { Sheets = { Sheet("sales", target, "White lantern") } }, CancellationToken.None);
        var preview = Assert.Single(proposal.Cells);
        Assert.Equal(target, preview.Cell);
        Assert.Contains(before, preview.Before);
        Assert.Contains("White lantern", preview.After);
        Assert.False(File.Exists(Path.Combine(_folder, "copy.xlsx")));
        var saved = _proposals.Save("chat", proposal.Id);

        using var workbook = SpreadsheetDocument.Open(saved.Path, false);
        var part = workbook.WorkbookPart!;
        Assert.Equal("White lantern", DirectCell(part, "Sales", target).InlineString!.InnerText);
        Assert.Equal("Brass lantern", DirectCell(part, "Spaced", "A1").InlineString!.InnerText);
        Assert.Equal("North", DirectCell(part, "Sales", "B9").InlineString!.InnerText);
        Assert.Equal("South", DirectCell(part, "Sales", "C9").InlineString!.InnerText);
        if (target != "A1") Assert.Equal("Blue lantern", DirectCell(part, "Sales", "A1").InlineString!.InnerText);
        Assert.Equal(sourceBytes, File.ReadAllBytes(_source));
    }

    private void AssertRefused(string sheet, string cell, string error)
    {
        byte[] before = File.ReadAllBytes(_source);
        var refused = Assert.Throws<InvalidDataException>(() => _proposals.Propose("chat", "source.xlsx", "copy.xlsx",
            new WorkbookContent { Sheets = { Sheet(sheet, cell, "White lantern") } }, CancellationToken.None));
        Assert.Contains(error, refused.Message);
        Assert.Empty(_proposals.List("chat"));
        Assert.False(File.Exists(Path.Combine(_folder, "copy.xlsx")));
        Assert.Equal(before, File.ReadAllBytes(_source));
    }

    private void Modify(Action<WorkbookPart, X.SheetData> edit)
    {
        using var workbook = SpreadsheetDocument.Open(_source, true);
        var part = workbook.WorkbookPart!;
        var sheetData = Worksheet(part, "Sales").GetFirstChild<X.SheetData>()!;
        edit(part, sheetData);
    }

    private static X.Worksheet Worksheet(WorkbookPart part, string name)
    {
        var sheet = part.Workbook!.Sheets!.Elements<X.Sheet>().Single(item => item.Name?.Value == name);
        return ((WorksheetPart)part.GetPartById(sheet.Id!.Value!)).Worksheet!;
    }

    private static X.Cell DirectCell(WorkbookPart part, string sheet, string reference) =>
        Worksheet(part, sheet).GetFirstChild<X.SheetData>()!.Elements<X.Row>()
            .SelectMany(row => row.Elements<X.Cell>()).Single(cell => cell.CellReference?.Value == reference);

    private static X.Cell Literal(string reference, string value) =>
        new(new X.InlineString(new X.Text(value))) { CellReference = reference, DataType = X.CellValues.InlineString };

    private static WorkbookSheet Sheet(string name, string reference, string value) =>
        new() { Name = name, StructuredCells = { new WorkbookCell { Reference = reference, Value = value, DataType = "string" } } };

    public void Dispose() => Directory.Delete(_folder, true);
}
