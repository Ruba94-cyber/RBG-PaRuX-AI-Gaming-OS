using DocumentFormat.OpenXml.Packaging;
using PaRuX.Contracts;
using PaRuX.Server.DesktopIntegration;
using Xunit;
using X = DocumentFormat.OpenXml.Spreadsheet;

namespace PaRuX.Server.Tests;

public sealed class WorkbookEditProposalWorkflowTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("parux-workbook-workflow-").FullName;
    private readonly DocumentWriteService _documents;
    private readonly WorkbookEditProposalService _proposals;
    private string SourcePath => Path.Combine(_folder, "source.xlsx");
    private string OutputPath => Path.Combine(_folder, "result.xlsx");

    public WorkbookEditProposalWorkflowTests()
    {
        _documents = new DocumentWriteService(Path.Combine(_folder, "settings"));
        _documents.SetOutputFolder(_folder);
        _documents.WriteWorkbook("source.xlsx", Patch(Cell("A1", "existing label"), Cell("A2", "ordinary value")));
        _proposals = new WorkbookEditProposalService(_documents);
    }

    [Fact]
    public void Cancelled_preview_does_not_publish_or_reserve_its_conversation()
    {
        byte[] original = File.ReadAllBytes(SourcePath);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            _proposals.Propose("owner", "source.xlsx", "result.xlsx", Patch(Cell("A1", "new")), cancellation.Token));
        Assert.Empty(_proposals.List("owner"));
        Assert.False(File.Exists(OutputPath));
        Assert.Equal(original, File.ReadAllBytes(SourcePath));

        var retry = Propose("owner");
        Assert.Equal(retry.Id, Assert.Single(_proposals.List("owner")).Id);
    }

    [Fact]
    public void Changed_output_folder_refuses_save_and_old_review_remains_discardable()
    {
        byte[] original = File.ReadAllBytes(SourcePath);
        var preview = Propose("owner");
        string next = Directory.CreateDirectory(Path.Combine(_folder, "new-output")).FullName;
        File.WriteAllText(Path.Combine(next, "unrelated.txt"), "untouched");
        _documents.SetOutputFolder(next);

        var exception = Assert.Throws<InvalidOperationException>(() => _proposals.Save("owner", preview.Id));
        Assert.Equal("Output folder changed; propose again.", exception.Message);
        Assert.False(File.Exists(OutputPath));
        Assert.False(File.Exists(Path.Combine(next, "result.xlsx")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(next, "unrelated.txt")));
        Assert.Equal(original, File.ReadAllBytes(SourcePath));
        Assert.Equal(preview.Id, Assert.Single(_proposals.List("owner")).Id);
        Assert.True(_proposals.Delete("owner", preview.Id));
    }

    [Fact]
    public void Pending_limit_counts_hidden_reviews_without_mixing_two_callers_or_their_turns()
    {
        var first = Propose("first", "pending-one");
        var second = Propose("second", "pending-two");
        var ready = Propose("third");
        Propose("fourth", "pending-four");
        Assert.Empty(_proposals.List("first"));
        Assert.Empty(_proposals.List("second"));
        Assert.False(_proposals.Delete("first", first.Id)); // Even the owning caller cannot consume an unfinished turn.

        var full = Assert.Throws<InvalidOperationException>(() => Propose("fifth"));
        Assert.Equal("Too many pending workbook proposals.", full.Message);
        _proposals.CompleteTurn("pending-one", false);
        _proposals.CompleteTurn("pending-two", true);

        Assert.Empty(_proposals.List("first"));
        Assert.Throws<KeyNotFoundException>(() => _proposals.Save("first", second.Id));
        Assert.False(_proposals.Delete("third", second.Id));
        Assert.Equal(ready.Id, Assert.Single(_proposals.List("third")).Id);
        Assert.Equal(second.Id, Assert.Single(_proposals.List("second")).Id);
        Assert.False(File.Exists(OutputPath));
        Assert.Equal(Propose("fifth").Id, Assert.Single(_proposals.List("fifth")).Id);
    }

    [Fact]
    public void Review_resolves_an_existing_shared_string_and_an_empty_cell_in_the_same_sheet()
    {
        using (var doc = SpreadsheetDocument.Open(SourcePath, true))
        {
            var part = doc.WorkbookPart!;
            var table = part.AddNewPart<SharedStringTablePart>();
            table.SharedStringTable = new X.SharedStringTable(new X.SharedStringItem(new X.Text("shared label")));
            var first = part.WorksheetParts.Single().Worksheet!.Descendants<X.Cell>()
                .Single(cell => cell.CellReference?.Value == "A1");
            first.InlineString = null;
            first.CellValue = new X.CellValue("0");
            first.DataType = X.CellValues.SharedString;
        }
        byte[] original = File.ReadAllBytes(SourcePath);

        var preview = _proposals.Propose("owner", "source.xlsx", "result.xlsx",
            Patch(Cell("A1", "updated label"), Cell("B2", "new text")), CancellationToken.None);
        Assert.Equal(2, preview.Cells.Count);
        Assert.Equal("A1", preview.Cells[0].Cell);
        Assert.EndsWith(": shared label", preview.Cells[0].Before, StringComparison.Ordinal);
        Assert.EndsWith(": updated label", preview.Cells[0].After, StringComparison.Ordinal);
        Assert.Equal("B2", preview.Cells[1].Cell);
        Assert.Equal("(empty)", preview.Cells[1].Before);
        Assert.EndsWith(": new text", preview.Cells[1].After, StringComparison.Ordinal);
        Assert.False(File.Exists(OutputPath));

        var result = _proposals.Save("owner", preview.Id);
        Assert.Equal(OutputPath, result.Path);
        Assert.Equal(original, File.ReadAllBytes(SourcePath));
        using var saved = SpreadsheetDocument.Open(result.Path, false);
        Assert.Contains(saved.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<X.Cell>(),
            cell => cell.CellReference?.Value == "B2" && cell.InnerText == "new text");
    }

    [Theory]
    [InlineData("no sheets", "Only explicit cell edits")]
    [InlineData("empty edit", "Only explicit cell edits")]
    [InlineData("row instead", "Only explicit cell edits")]
    [InlineData("wrong type", "Invalid, duplicated")]
    [InlineData("missing value", "Invalid, duplicated")]
    [InlineData("long value", "Invalid, duplicated")]
    [InlineData("mistyped cell", "Invalid, duplicated")]
    [InlineData("missing sheet", "Every edited sheet must already exist.")]
    public void Ordinary_invalid_user_fields_do_not_create_a_review_or_change_source(string reason, string message)
    {
        byte[] original = File.ReadAllBytes(SourcePath);
        var patch = Patch(Cell("A1", "new"));
        var sheet = patch.Sheets[0];
        var cell = sheet.StructuredCells[0];
        switch (reason)
        {
            case "no sheets": patch.Sheets.Clear(); break;
            case "empty edit": sheet.StructuredCells.Clear(); break;
            case "row instead": sheet.Rows.Add(new WorkbookRow { Cells = { "new" } }); break;
            case "wrong type": cell.DataType = "currency"; break;
            case "missing value": cell.Value = null; break;
            case "long value": cell.Value = new string('a', 4097); break;
            case "mistyped cell": cell.Reference = "A0"; break;
            case "missing sheet": sheet.Name = "Renamed"; break;
        }

        var failure = Assert.Throws<InvalidDataException>(() =>
            _proposals.Propose("owner", "source.xlsx", "result.xlsx", patch, CancellationToken.None));
        Assert.StartsWith(message, failure.Message, StringComparison.Ordinal);
        Assert.Empty(_proposals.List("owner"));
        Assert.False(File.Exists(OutputPath));
        Assert.Equal(original, File.ReadAllBytes(SourcePath));
    }

    private WorkbookEditProposal Propose(string owner, string? turn = null) =>
        _proposals.Propose(owner, "source.xlsx", "result.xlsx", Patch(Cell("A1", "new")), CancellationToken.None, turn);

    private static WorkbookCell Cell(string reference, string value) =>
        new() { Reference = reference, Value = value, DataType = "string" };

    private static WorkbookContent Patch(params WorkbookCell[] cells) =>
        new() { Sheets = { new WorkbookSheet { Name = "Sheet1", StructuredCells = cells.ToList() } } };

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
