using System.Security.Cryptography;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkbookSheetVisibilityProjectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-workbook-visibility-fixture-").FullName;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Standalone_workbooks_omit_hidden_sheets_rows_and_columns_and_keep_exact_ranges(bool structured, bool macroEnabled)
    {
        string path = Path.Combine(_root, macroEnabled ? "sample.xlsm" : "sample.xlsx");
        WriteWorkbook(path, macroEnabled);
        string text;
        if (structured)
        {
            var result = StructuredDocumentExtractor.Extract(path);
            Assert.Equal(DocumentTier.Structured, result.Tier);
            Assert.Equal(new[] { "Regular!D7:D7", "ExplicitVisible!D7:D7" },
                result.Segments.Select(row => row.Position.Describe()));
            text = result.FullText;
        }
        else
        {
            Assert.True(DocumentTextExtractor.CanExtract(path));
            text = DocumentTextExtractor.Extract(path, default);
        }
        Assert.Contains("publicdelta", text);
        Assert.Contains("explicitvisiblevalue", text);
        Assert.DoesNotContain("hiddenworkbookword", text);
        Assert.DoesNotContain("veryhiddenworkbookword", text);
        Assert.DoesNotContain("hiddenrowword", text);
        Assert.DoesNotContain("hiddencolumnword", text);
        Assert.DoesNotContain("HiddenTab", text);
        Assert.DoesNotContain("VeryHiddenTab", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Structured_cell_text_excludes_phonetic_annotations_but_keeps_rich_text_and_coordinates(bool macroEnabled)
    {
        string path = Path.Combine(_root, macroEnabled ? "phonetic.xlsm" : "phonetic.xlsx");
        using (var document = SpreadsheetDocument.Create(path, macroEnabled
            ? SpreadsheetDocumentType.MacroEnabledWorkbook : SpreadsheetDocumentType.Workbook))
        {
            var workbook = document.AddWorkbookPart();
            var sheet = workbook.AddNewPart<WorksheetPart>();
            workbook.Workbook = new Workbook(new Sheets(
                new Sheet { Name = "Words", SheetId = 1, Id = workbook.GetIdOfPart(sheet) }));
            var shared = workbook.AddNewPart<SharedStringTablePart>();
            shared.SharedStringTable = new SharedStringTable(
                new SharedStringItem(
                    new Run(new Text("Shared") { Space = SpaceProcessingModeValues.Preserve }),
                    new Run(new Text(" rich") { Space = SpaceProcessingModeValues.Preserve }),
                    Phonetic("sharedannotation")),
                new SharedStringItem(new Text("Plain cell"), Phonetic("plainannotation")));
            sheet.Worksheet = new Worksheet(new SheetData(
                new Row(
                    new Cell(new CellValue("0")) { CellReference = "B7", DataType = CellValues.SharedString },
                    new Cell(new InlineString(
                        new Run(new Text("Inline ") { Space = SpaceProcessingModeValues.Preserve }),
                        new Run(new Text("rich")), Phonetic("inlineannotation")))
                        { CellReference = "D7", DataType = CellValues.InlineString },
                    new Cell(new CellValue("1")) { CellReference = "E7", DataType = CellValues.SharedString },
                    new Cell(new InlineString(Phonetic("aloneannotation")))
                        { CellReference = "G7", DataType = CellValues.InlineString })
                    { RowIndex = 7 }));
            workbook.Workbook.Save();
            shared.SharedStringTable.Save();
            sheet.Worksheet.Save();
        }

        var result = StructuredDocumentExtractor.Extract(path);
        Assert.Equal(DocumentTier.Structured, result.Tier);
        Assert.Equal("Words!B7:E7", Assert.Single(result.Segments).Position.Describe());
        Assert.Contains("Shared rich", result.FullText);
        Assert.Contains("Inline rich", result.FullText);
        Assert.Contains("Plain cell", result.FullText);
        Assert.DoesNotContain("annotation", result.FullText, StringComparison.Ordinal);

        // The legacy cell renderer is a different parser. It must not reintroduce annotations.
        Assert.DoesNotContain("annotation", DocumentTextExtractor.Extract(path, default), StringComparison.Ordinal);

        static PhoneticRun Phonetic(string text) =>
            new(new Text(text)) { BaseTextStartIndex = 0, EndingBaseIndex = 1 };
    }

    [Fact]
    public void Structured_workbook_omits_only_the_sheet_with_an_ambiguous_hidden_range()
    {
        string path = Path.Combine(_root, "conflicting-columns.xlsx");
        WriteWorkbook(path);
        using (var edit = SpreadsheetDocument.Open(path, true))
        {
            var workbook = edit.WorkbookPart!;
            var selected = workbook.Workbook!.Descendants<Sheet>().Single(sheet => sheet.Name?.Value == "Regular");
            var sheet = Assert.IsType<WorksheetPart>(workbook.GetPartById(selected.Id!));
            var column = Assert.Single(sheet.Worksheet!.Descendants<Column>());
            column.Min = 8;
            column.Max = 3;
            sheet.Worksheet.Save();
        }

        var result = StructuredDocumentExtractor.Extract(path);
        Assert.DoesNotContain("publicdelta", result.FullText);
        Assert.DoesNotContain("hiddencolumnword", result.FullText);
        Assert.Equal("ExplicitVisible!D7:D7", Assert.Single(result.Segments).Position.Describe());
        Assert.Contains("ambiguous row or column visibility", result.Note);
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("xlsx-visible-sheets-v1")]
    [InlineData("xlsx-anchored-cells-v2")]
    [InlineData("xlsx-visible-cells-v3")]
    [InlineData("xlsx-visible-text-v4")]
    public async Task Structured_workbook_cache_withholds_old_sheet_or_coordinate_projections_until_rescan(string priorExtractor)
    {
        string sourceFolder = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string path = Path.Combine(sourceFolder, "sample.XLSX");
        WriteWorkbook(path);
        using (var edit = SpreadsheetDocument.Open(path, true))
        {
            var workbook = edit.WorkbookPart!;
            workbook.AddNewPart<WorkbookStylesPart>().Stylesheet = new Stylesheet(
                new NumberingFormats(new NumberingFormat { NumberFormatId = 164U, FormatCode = ";;;" }),
                new CellFormats(new CellFormat { NumberFormatId = 0U },
                    new CellFormat { NumberFormatId = 164U, ApplyNumberFormat = true }));
            var sheet = workbook.Workbook!.Descendants<Sheet>().Single(tab => tab.Name?.Value == "Regular");
            var part = Assert.IsType<WorksheetPart>(workbook.GetPartById(sheet.Id!));
            part.Worksheet!.Descendants<Row>().First().PrependChild(
                new Cell(new InlineString(new Text("blankformatonly")))
                    { CellReference = "A7", StyleIndex = 1U, DataType = CellValues.InlineString });
        }

        File.WriteAllText(Path.Combine(sourceFolder, "neighbor.txt"), "unrelated orchardneighbor");
        byte[] source = File.ReadAllBytes(path);
        string dbPath = Path.Combine(_root, "documents.db");
        long oldId;
        using (var seed = new KnowledgeIndex(dbPath))
        {
            await seed.IndexFolderAsync("fixture", sourceFolder);
            oldId = Assert.Single(seed.FindFiles("sample.XLSX", ["fixture"])).Id;
        }
        using var db = Open(dbPath);
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                DROP VIEW kn_searchable_files;
                CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files;
                UPDATE kn_files SET extractor=$extractor WHERE id=$id;
                UPDATE kn_chunks SET text='hiddenworkbookword hiddenrowword hiddencolumnword phantomrubytext blankformatonly publicdelta' WHERE file_id=$id;
                INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                """;
            command.Parameters.AddWithValue("$id", oldId);
            command.Parameters.AddWithValue("$extractor", priorExtractor);
            command.ExecuteNonQuery();
        }

        using var upgraded = new KnowledgeIndex(dbPath);
        Assert.Empty(upgraded.GetPassages(oldId));
        Assert.Empty(upgraded.Search("phantomrubytext", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("hiddenworkbookword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.NotEmpty(upgraded.Search("orchardneighbor", KnowledgeSearchMode.Lexical, sourceIds: ["fixture"]));
        Assert.Equal(oldId, Assert.Single(upgraded.FindFiles("sample.XLSX", ["fixture"])).Id);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                upgraded.IndexFolderAsync("fixture", sourceFolder, ct: cancelled.Token));
        }
        Assert.Equal(priorExtractor, Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", oldId));
        Assert.Contains("hiddenworkbookword", Assert.IsType<string>(Select(db, "SELECT text FROM kn_chunks WHERE file_id=$id;", oldId)));

        using (var constrained = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions
               { Limits = new ExtractionLimits(MaxStructuredFileBytes: 1) }))
        {
            Assert.Equal(1, (await constrained.IndexFolderAsync("fixture", sourceFolder)).Failed);
            Assert.Empty(constrained.GetPassages(oldId));
            Assert.Equal(priorExtractor, Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", oldId));
        }

        Assert.Equal(1, (await upgraded.IndexFolderAsync("fixture", sourceFolder)).Indexed);
        var refreshed = Assert.Single(upgraded.FindFiles("sample.XLSX", ["fixture"]));
        Assert.Equal(path, refreshed.Path);
        Assert.Equal(OpenXmlSpreadsheetExtractor.CurrentName, Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", refreshed.Id));
        Assert.Empty(upgraded.Search("hiddenworkbookword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("hiddenrowword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("hiddencolumnword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("blankformatonly", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Contains(upgraded.GetPassages(refreshed.Id),
            p => p.Position.Describe() == "Regular!D7:D7" && p.Text.Contains("publicdelta", StringComparison.Ordinal));
        Assert.Equal(source, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("xlsx-visible-sheets-v1:", false)]
    [InlineData("", true)]
    [InlineData("xlsx-visible-sheets-v1:", true)]
    public async Task Classic_workbook_cache_excludes_hidden_sheets_rows_and_columns_until_rescan(string priorPrefix, bool macroEnabled)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string folder = Path.Combine(_root, "cache");
        string path = Path.Combine(source, macroEnabled ? "sample.XLSM" : "sample.XLSX");
        string neighbor = Path.Combine(source, "neighbor.txt");
        WriteWorkbook(path, macroEnabled);
        File.WriteAllText(neighbor, "unrelated orchardneighbor");
        byte[] original = File.ReadAllBytes(path);
        string originalHash = Convert.ToHexString(SHA256.HashData(original));
        RagStore NewStore() => new(new EmbeddingService(Path.Combine(_root, "unused-model")), null, folder);
        var seed = NewStore();
        string sourceId = seed.AddSource(source).Id;
        await seed.IndexSourceAsync(sourceId, source, null, default);
        using var db = Open(Path.Combine(folder, "rag.db"));
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                UPDATE rag_documents SET checksum=$hash WHERE file_path=$path;
                UPDATE rag_chunks SET content='hiddenworkbookword hiddenrowword hiddencolumnword publicdelta' WHERE document_id=
                    (SELECT id FROM rag_documents WHERE file_path=$path);
                """;
            command.Parameters.AddWithValue("$hash", priorPrefix + originalHash);
            command.Parameters.AddWithValue("$path", path);
            command.ExecuteNonQuery();
        }

        var upgraded = NewStore();
        Assert.Empty(upgraded.Retrieve("hiddenworkbookword"));
        Assert.DoesNotContain(upgraded.GetEvaluationCorpus().Chunks, chunk => chunk.FilePath == path);
        Assert.DoesNotContain(upgraded.GetEvaluationDocuments(), document => document.FilePath == path);
        Assert.Contains(upgraded.Retrieve("orchardneighbor"), hit => hit.FilePath == neighbor);
        Assert.Equal(priorPrefix + originalHash, Select(db, "SELECT checksum FROM rag_documents WHERE file_path=$id;", path));
        await upgraded.IndexSourceAsync(sourceId, source, null, default);
        Assert.Equal("xlsx-visible-cells-v2:" + originalHash,
            Select(db, "SELECT checksum FROM rag_documents WHERE file_path=$id;", path));
        Assert.Empty(upgraded.Retrieve("hiddenworkbookword"));
        Assert.Empty(upgraded.Retrieve("hiddenrowword"));
        Assert.Empty(upgraded.Retrieve("hiddencolumnword"));
        Assert.Contains(upgraded.Retrieve("publicdelta"), hit => hit.FilePath == path);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Workbook_rescan_guidance_is_source_scoped_and_owner_only()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        WriteWorkbook(Path.Combine(source, "sheet.xlsx"));
        string dbPath = Path.Combine(_root, "documents.db");
        using var index = new KnowledgeIndex(dbPath);
        await index.IndexFolderAsync("fixture", source);
        using var db = Open(dbPath);
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE kn_files SET extractor='xlsx' WHERE source_id='fixture'";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        string? ReadCode(string id, string role)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            context.Items["PaRuXOwner"] = role;
            var result = Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IValueHttpResult>(
                KnowledgeSourceStatusResponse.Create(context, id, index, job: null));
            var json = System.Text.Json.JsonSerializer.SerializeToElement(result.Value,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            if (!json.TryGetProperty("workbookCacheGuidance", out var guidance)) return null;
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.DoesNotContain(_root, json.GetRawText());
            Assert.Single(guidance.EnumerateObject());
            return guidance.GetProperty("code").GetString();
        }

        Assert.Equal("workbook_rescan_required", ReadCode("fixture", "desktop"));
        Assert.Null(ReadCode("fixture", "paired"));
        Assert.Null(ReadCode("other", "desktop"));
        await index.IndexFolderAsync("fixture", source);
        Assert.Null(ReadCode("fixture", "desktop"));
    }

    private static void WriteWorkbook(string path, bool macroEnabled = false)
    {
        using var document = SpreadsheetDocument.Create(path, macroEnabled
            ? SpreadsheetDocumentType.MacroEnabledWorkbook : SpreadsheetDocumentType.Workbook);
        var workbook = document.AddWorkbookPart();
        workbook.Workbook = new Workbook(new Sheets());
        var sheets = workbook.Workbook.GetFirstChild<Sheets>()!;
        uint id = 0;
        Add("HiddenTab", SheetStateValues.Hidden, "hiddenworkbookword");
        Add("Regular", null, "publicdelta");
        Add("VeryHiddenTab", SheetStateValues.VeryHidden, "veryhiddenworkbookword");
        Add("ExplicitVisible", SheetStateValues.Visible, "explicitvisiblevalue");
        workbook.Workbook.Save();

        void Add(string name, SheetStateValues? state, string value)
        {
            var part = workbook.AddNewPart<WorksheetPart>();
            part.Worksheet = new Worksheet(
                new Columns(new Column { Min = 3, Max = 3, Hidden = true, Width = 13 }),
                new SheetData(
                    new Row(Value("C7", "hiddencolumnword"), Value("D7", value)) { RowIndex = 7 },
                    new Row(Value("D8", "hiddenrowword")) { RowIndex = 8, Hidden = true }));
            static Cell Value(string address, string text) => new(new InlineString(new Text(text)))
                { CellReference = address, DataType = CellValues.InlineString };
            part.Worksheet.Save();
            var tab = new Sheet { Name = name, SheetId = ++id, Id = workbook.GetIdOfPart(part) };
            if (state.HasValue) tab.State = state.Value;
            sheets.Append(tab);
        }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Select(SqliteConnection db, string sql, object id)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
