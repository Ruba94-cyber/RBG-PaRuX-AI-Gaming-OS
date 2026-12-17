using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;
using Word = DocumentFormat.OpenXml.Wordprocessing;
using Sheets = DocumentFormat.OpenXml.Spreadsheet;

namespace PaRuX.Server.Tests;

public sealed class IndexedDocumentOutlineTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-outline-fixture-");
    private string Database => Path.Combine(_root.FullName, "index.db");

    [Theory]
    [InlineData("/outline", "notes.docx")]
    [InlineData("/indice", "tables.xlsx")]
    public void Actual_openxml_positions_are_listed_without_document_bodies_or_other_sources(string command, string name)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        string path = Path.Combine(_root.FullName, name);
        IReadOnlyList<DocumentSegment> segments;
        if (name.EndsWith(".docx", StringComparison.Ordinal))
        {
            WriteWord(path);
            segments = new WordExtractor().Extract(path, ExtractionLimits.Default, default).Segments;
        }
        else
        {
            WriteWorkbook(path);
            segments = new OpenXmlSpreadsheetExtractor().Extract(path,
                ExtractionLimits.Default with { SpreadsheetRowsPerSegment = 1 }, default).Segments;
        }
        Seed("allowed", name, segments);
        Seed("outside", name, [new("OUTSIDE PRIVATE BODY", new(Heading: "Wrong folder"))]);
        var invocation = Assert.IsType<DocumentSkillInvocation>(DocumentSkills.TryParse(command + " \"" + name + "\""));
        Assert.Equal(DocumentSkillKind.IndexedOutline, invocation.Kind);
        Assert.False(invocation.Explain);
        var plan = DocumentSkills.IndexedOutline(index, ["allowed"], invocation.Arguments);
        Assert.Equal(DocumentChatKind.Deterministic, plan.Kind);
        string first = name.EndsWith("docx", StringComparison.Ordinal) ? "Section: Overview" : "Sheet: Inputs";
        string second = name.EndsWith("docx", StringComparison.Ordinal) ? "Section: Overview \\> Limits" : "Sheet: Results";
        Assert.Contains(first, plan.Text);
        Assert.Contains(second, plan.Text);
        Assert.True(plan.Text.IndexOf(first, StringComparison.Ordinal) < plan.Text.IndexOf(second, StringComparison.Ordinal));
        Assert.Equal(1, plan.Text.Split(first + Environment.NewLine).Length - 1);
        Assert.DoesNotContain("PRIVATE BODY", plan.Text);
        Assert.DoesNotContain("HiddenSheet", plan.Text);
        Assert.DoesNotContain("Wrong folder", plan.Text);
        Assert.DoesNotContain(_root.FullName, plan.Text);
        Assert.Empty(plan.Hits);
        Assert.Empty(plan.Citations);
    }

    [Fact]
    public void Paging_labels_are_bounded_and_a_retained_copy_is_not_presented_as_live()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("allowed", "manual.pdf", Enumerable.Range(1, 41)
            .Select(page => new DocumentSegment("PRIVATE BODY", new(Page: page))).ToArray(), previous: true);
        var plan = DocumentSkills.IndexedOutline(index, ["allowed"], ["manual.pdf"]);
        Assert.Contains("Previous indexed version", plan.Text);
        Assert.Contains("- Page: 40", plan.Text);
        Assert.DoesNotContain("- Page: 41", plan.Text);
        Assert.Contains("Showing the first 40 indexed positions only", plan.Text);
    }

    [Fact]
    public void Outline_titles_are_rendered_as_literal_text_and_archive_locations_are_not_mixed()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("allowed", "marker.docx", [new("PRIVATE BODY", new(Heading: "![image](local-path)\nSecond"))]);
        using (var db = Open())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO kn_chunks(file_id,ord,text,heading,archive_member_path)
                SELECT id,2,'ARCHIVE BODY','Archive member','["clipped.docx"]' FROM kn_files;
                """;
            cmd.ExecuteNonQuery();
        }
        var plan = DocumentSkills.IndexedOutline(index, ["allowed"], ["marker.docx"]);
        Assert.Contains(@"\!\[image\](local-path) Second", plan.Text);
        Assert.DoesNotContain("![image](", plan.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Archive member", plan.Text);
        Assert.DoesNotContain("PRIVATE BODY", plan.Text);
    }

    [Fact]
    public void Outline_refuses_a_replaced_selection_or_ambiguous_names_without_opening_a_file()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        var body = new[] { new DocumentSegment("PRIVATE BODY", new(Slide: 3)) };
        Seed("allowed", "deck.pptx", body);
        var selected = Assert.Single(index.FindFiles("deck.pptx", ["allowed"]));
        using (var db = Open())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE kn_files SET hash='changed' WHERE id=$id;";
            cmd.Parameters.AddWithValue("$id", selected.Id);
            cmd.ExecuteNonQuery();
        }
        Assert.Null(index.ReadIndexedOutline(selected, 40));
        Seed("allowed", "copy/deck.pptx", body, name: "deck.pptx");
        var plan = DocumentSkills.IndexedOutline(index, ["allowed"], ["deck.pptx"]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, plan.Kind);
        Assert.DoesNotContain("Slide: 3", plan.Text);
        Assert.Empty(plan.Citations);
    }

    [Theory]
    [InlineData("résumé.docx")]
    [InlineData("AAAAAAAA")]
    public void Outline_refuses_same_bytes_copies_with_different_projections_and_previous_state(string query)
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("allowed-current", "inside/current/résumé.docx",
            [new("CURRENT PRIVATE BODY", new(Heading: "Current eligible heading"))], name: "résumé.docx");
        Seed("allowed-retained", "inside/retained/RÉSUMÉ.DOCX",
            [new("RETAINED PRIVATE BODY", new(Heading: "Retained eligible heading"))], previous: true, name: "RÉSUMÉ.DOCX");
        Seed("outside", "outside/RÉSUMÉ.docx", [new("OUTSIDE PRIVATE BODY", new(Heading: "Outside heading"))], name: "RÉSUMÉ.docx");

        var many = DocumentSkills.IndexedOutline(index, ["allowed-current", "allowed-retained"], [query]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, many.Kind);
        Assert.Contains("more than one indexed copy", many.Text);
        Assert.DoesNotContain("eligible heading", many.Text);
        Assert.DoesNotContain("outside/", many.Text);
        Assert.DoesNotContain("inside/", many.Text);
        Assert.Empty(many.Citations);

        var current = DocumentSkills.IndexedOutline(index, ["allowed-current"], [query]);
        Assert.Equal(DocumentChatKind.Deterministic, current.Kind);
        Assert.Contains("Section: Current eligible heading", current.Text);
        Assert.DoesNotContain("Previous indexed version", current.Text);
        Assert.DoesNotContain("PRIVATE BODY", current.Text);
        Assert.DoesNotContain("Outside heading", current.Text);

        var retained = DocumentSkills.IndexedOutline(index, ["allowed-retained"], [query]);
        Assert.Contains("Section: Retained eligible heading", retained.Text);
        Assert.Contains("Previous indexed version", retained.Text);
        Assert.Empty(retained.Citations);
        // Revision diff deliberately treats exact same bytes as one revision.
        Assert.Single(index.FindRevisionCandidates("AAAAAAAA", ["allowed-current", "allowed-retained"], 5));
    }

    [Fact]
    public void Outline_prefers_the_exact_unicode_name_in_one_connection_without_weakening_source_scope()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("allowed", "allowed/notes_RÉSUMÉ-archive.docx",
            [new("partial", new(Heading: "Partial heading"))], name: "notes_RÉSUMÉ-archive.docx");
        Seed("allowed", "allowed/RÉSUMÉ.docx", [new("exact", new(Heading: "Exact heading"))], name: "RÉSUMÉ.docx");
        Seed("outside", "other/résumé.docx", [new("unrelated", new(Heading: "Outside heading"))], name: "résumé.docx");

        int opens = 0;
        index.ConfigureConnectionForTests = _ => opens++;
        var one = DocumentSkills.IndexedOutline(index, ["allowed"], ["résumé.docx"]);
        Assert.Equal(1, opens);
        Assert.Equal(DocumentChatKind.Deterministic, one.Kind);
        Assert.Contains("Section: Exact heading", one.Text);
        Assert.DoesNotContain("Partial heading", one.Text);
        Assert.DoesNotContain("Outside heading", one.Text);
        Assert.Equal(DocumentChatKind.NotEnoughInformation,
            DocumentSkills.IndexedOutline(index, [], ["résumé.docx"]).Kind);
        Assert.Equal(1, opens);
    }

    [Fact]
    public void An_exact_withheld_copy_cannot_be_replaced_by_an_eligible_same_name_sibling()
    {
        using var index = new KnowledgeIndex(Database);
        _ = index.HasFts5;
        Seed("allowed", "old/report.docx", [new("old", new(Heading: "Withheld heading"))], name: "report.docx");
        Seed("allowed", "copy/report.docx", [new("other", new(Heading: "Eligible sibling heading"))], name: "report.docx");
        using (var db = Open())
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "UPDATE kn_files SET extractor='archive' WHERE path='old/report.docx';";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var result = DocumentSkills.IndexedOutline(index, ["allowed"], ["report.docx"]);
        Assert.Equal(DocumentChatKind.NotEnoughInformation, result.Kind);
        Assert.Contains("more than one indexed copy", result.Text);
        Assert.DoesNotContain("heading", result.Text);
    }

    private static void WriteWord(string path)
    {
        using var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        static Word.Paragraph Heading(string level, string title) => new(
            new Word.ParagraphProperties(new Word.ParagraphStyleId { Val = level }),
            new Word.Run(new Word.Text(title)));
        main.Document = new Word.Document(new Word.Body(Heading("Heading1", "Overview"),
            new Word.Paragraph(new Word.Run(new Word.Text("PRIVATE BODY"))), Heading("Heading2", "Limits"),
            new Word.Paragraph(new Word.Run(new Word.Text("PRIVATE BODY")))));
        main.Document.Save();
    }

    private static void WriteWorkbook(string path)
    {
        using var document = SpreadsheetDocument.Create(path, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook);
        var workbook = document.AddWorkbookPart();
        var sheets = new Sheets.Sheets();
        workbook.Workbook = new Sheets.Workbook(sheets);
        foreach (var (id, name, hidden) in new (uint, string, bool)[] { (1, "Inputs", false), (2, "HiddenSheet", true), (3, "Results", false) })
        {
            var part = workbook.AddNewPart<WorksheetPart>();
            Sheets.Row Row(uint number) => new(new Sheets.Cell(new Sheets.InlineString(new Sheets.Text("PRIVATE BODY")))
            {
                DataType = Sheets.CellValues.InlineString, CellReference = "A" + number
            }) { RowIndex = number };
            part.Worksheet = new Sheets.Worksheet(new Sheets.SheetData(Row(1), Row(2)));
            part.Worksheet.Save();
            var sheet = new Sheets.Sheet { Name = name, SheetId = id, Id = workbook.GetIdOfPart(part) };
            if (hidden) sheet.State = Sheets.SheetStateValues.Hidden;
            sheets.Append(sheet);
        }
        workbook.Workbook.Save();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private void Seed(string source, string path, IReadOnlyList<DocumentSegment> segments, bool previous = false, string? name = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc,previous_indexed_version)
            VALUES($source,$path,$name,100,$ticks,$hash,'Structured','2020-01-01T00:00:00Z',$previous);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$source", source);
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$name", name ?? path);
        cmd.Parameters.AddWithValue("$ticks", DateTime.UnixEpoch.Ticks);
        cmd.Parameters.AddWithValue("$hash", new string('A', 64));
        cmd.Parameters.AddWithValue("$previous", previous);
        long id = (long)cmd.ExecuteScalar()!;
        for (int i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            using var body = db.CreateCommand();
            body.CommandText = """
                INSERT INTO kn_chunks(file_id,ord,text,heading,page,sheet,slide,cell_range,char_offset)
                VALUES($file,$ord,$text,$heading,$page,$sheet,$slide,$range,$offset);
                """;
            body.Parameters.AddWithValue("$file", id);
            body.Parameters.AddWithValue("$ord", i + 1);
            body.Parameters.AddWithValue("$text", segment.Text);
            body.Parameters.AddWithValue("$heading", (object?)segment.Position.Heading ?? DBNull.Value);
            body.Parameters.AddWithValue("$page", (object?)segment.Position.Page ?? DBNull.Value);
            body.Parameters.AddWithValue("$sheet", (object?)segment.Position.Sheet ?? DBNull.Value);
            body.Parameters.AddWithValue("$slide", (object?)segment.Position.Slide ?? DBNull.Value);
            body.Parameters.AddWithValue("$range", (object?)segment.Position.CellRange ?? DBNull.Value);
            body.Parameters.AddWithValue("$offset", segment.Position.CharOffset);
            body.ExecuteNonQuery();
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
