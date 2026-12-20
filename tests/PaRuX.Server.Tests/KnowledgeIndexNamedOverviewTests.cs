using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;
using SheetXml = DocumentFormat.OpenXml.Spreadsheet;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeIndexNamedOverviewTests : IDisposable
{
    private const string Selected = "owner's selected folder";
    private const string Other = "another folder";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "overview-fixture-" + Guid.NewGuid().ToString("N"));

    private string Database => Path.Combine(_root, "knowledge.db");

    [Fact]
    public async Task Quoted_filename_in_an_ordinary_question_does_not_hide_the_matching_passage()
    {
        using var index = NewIndex();
        WriteText(Selected, "manual.txt", "Calibration instructions: adjust the reference dial.");
        await index.IndexFolderAsync(Selected, Source(Selected));

        const string question = """What are the calibration instructions in "manual.txt"?""";
        var body = Assert.Single(index.Search(question, KnowledgeSearchMode.Auto, topK: 1, sourceIds: [Selected]));
        Assert.Contains("adjust the reference dial", body.Text);
        Assert.Empty(KnowledgeIndex.ExactTerms(question));
        Assert.Equal(new[] { "manual.txt" }, KnowledgeIndex.ExactTerms(""" "manual.txt" """));
        Assert.Equal(new[] { "reference dial" },
            KnowledgeIndex.ExactTerms("""Where do I find "reference dial" in "manual.txt"?"""));
        Assert.Equal(new[] { "completed in sample.txt" },
            KnowledgeIndex.ExactTerms("""Where do I find "completed in sample.txt" in "manual.txt"?"""));
    }

    [Fact]
    public async Task Named_overview_requires_the_exact_admitted_file_version_and_source()
    {
        using var index = NewIndex(chunkChars: 64, overlap: 16);
        string body = string.Concat(Enumerable.Range(0, 30).Select(i => $"section {i:00}; "));
        string path = WriteText(Selected, "manual.txt", body);
        WriteText(Other, "manual.txt", "a different file with the same basename");
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, Source(Selected))).Indexed);
        Assert.Equal(1, (await index.IndexFolderAsync(Other, Source(Other))).Indexed);

        var selected = index.ScanChunks([Selected], 30);
        Assert.True(selected.Count > 1);
        KnowledgeHit admitted = Admit(index, "manual.txt");
        KnowledgeHit other = Admit(index, "manual.txt", Other);
        Assert.Null(index.ReadNamedFileOverview(selected[^1], [Selected]));
        var exact = Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(admitted, [Selected]));

        Assert.Equal(path, exact.FilePath);
        Assert.Equal("manual.txt", exact.FileName);
        Assert.Equal(body, exact.Text);
        Assert.Equal(selected[0].ChunkId, exact.ChunkId);
        Assert.Equal(selected[0].Position, exact.Position);
        Assert.Equal("overview", exact.Match);
        Assert.Equal(exact, index.ReadNamedFileOverview(admitted, null));
        Assert.Null(index.ReadNamedFileOverview(admitted, []));
        Assert.Null(index.ReadNamedFileOverview(admitted, [Other]));

        foreach (var receipt in new[]
        {
            admitted with { IndexedFileId = 0 },
            admitted with { IndexedFileHash = null },
            admitted with { IndexedFileId = other.IndexedFileId },
            admitted with { IndexedFileHash = other.IndexedFileHash },
            admitted with { FilePath = other.FilePath },
            admitted with { FileName = "another.txt" },
            admitted with { IsPreviousIndexedVersion = true },
            admitted with { Position = admitted.Position with { ArchiveMemberPath = ["member.txt"] } },
            admitted with { FilePath = Path.ChangeExtension(admitted.FilePath, ".zip") }
        })
            Assert.Null(index.ReadNamedFileOverview(receipt, [Selected]));
    }

    [Fact]
    public async Task Rename_reuses_passages_but_old_receipts_do_not_read_the_renamed_or_replaced_file()
    {
        using var index = NewIndex();
        string folder = Source(Selected);
        string original = WriteText(Selected, "before.txt", "The first synthetic overview.");
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Indexed);
        KnowledgeHit before = Admit(index, "synthetic");

        string moved = Path.Combine(folder, "after.txt");
        File.Move(original, moved);
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Renamed);
        KnowledgeHit renamed = Admit(index, "synthetic");
        Assert.Equal(before.IndexedFileId, renamed.IndexedFileId);
        Assert.Equal(before.ChunkId, renamed.ChunkId);
        Assert.Equal(before.IndexedFileHash, renamed.IndexedFileHash);
        Assert.Null(index.ReadNamedFileOverview(before, [Selected]));
        Assert.Equal("after.txt", Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(renamed, [Selected])).FileName);

        File.WriteAllText(moved, "Different verified replacement body, no old text.");
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Indexed);
        KnowledgeHit replaced = Admit(index, "replacement");
        Assert.Null(index.ReadNamedFileOverview(renamed, [Selected]));
        Assert.Equal("Different verified replacement body, no old text.",
            Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(replaced, [Selected])).Text);
    }

    [Fact]
    public async Task Retained_word_receipt_must_be_reacquired_and_is_labelled_previous_until_repair()
    {
        using var index = NewIndex();
        string folder = Source(Selected);
        string path = Path.Combine(folder, "word.docx");
        WriteWord(path, "Earlier verified text.");
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Indexed);
        KnowledgeHit before = Admit(index, "Earlier");
        byte[] beforeBytes = File.ReadAllBytes(path);
        DateTime beforeTime = File.GetLastWriteTimeUtc(path);

        File.WriteAllText(path, "Invalid replacement; not a Word package.");
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Failed);
        Assert.Null(index.ReadNamedFileOverview(before, [Selected]));
        KnowledgeHit previous = Admit(index, "Earlier");
        Assert.True(previous.IsPreviousIndexedVersion);
        Assert.Equal(before.IndexedFileHash, previous.IndexedFileHash);
        var retained = Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(previous, [Selected]));
        Assert.True(retained.IsPreviousIndexedVersion);
        Assert.Equal("Earlier verified text.", retained.Text);

        File.WriteAllBytes(path, beforeBytes);
        File.SetLastWriteTimeUtc(path, beforeTime);
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Unchanged);
        Assert.Null(index.ReadNamedFileOverview(previous, [Selected]));
        Assert.Equal("Earlier verified text.", Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(before, [Selected])).Text);
    }

    [Fact]
    public async Task Workbook_overview_keeps_the_first_sheet_and_exact_cell_coordinates()
    {
        using var index = NewIndex();
        string folder = Source(Selected);
        string path = Path.Combine(folder, "workbook.xlsx");
        using (var document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            WorkbookPart workbook = document.AddWorkbookPart();
            var sheets = new SheetXml.Sheets();
            workbook.Workbook = new SheetXml.Workbook(sheets);
            AddSheet("Summary", "overviewvalue", 1);
            AddSheet("Details", "laterworksheet", 2);

            void AddSheet(string name, string text, uint id)
            {
                var cell = new SheetXml.Cell(new SheetXml.InlineString(new SheetXml.Text(text)))
                    { CellReference = "C3", DataType = SheetXml.CellValues.InlineString };
                WorksheetPart data = workbook.AddNewPart<WorksheetPart>();
                data.Worksheet = new SheetXml.Worksheet(new SheetXml.SheetData(new SheetXml.Row(cell) { RowIndex = 3 }));
                sheets.Append(new SheetXml.Sheet { Id = workbook.GetIdOfPart(data), SheetId = id, Name = name });
            }
        }
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Indexed);
        var overview = Assert.IsType<KnowledgeHit>(
            index.ReadNamedFileOverview(Admit(index, "laterworksheet"), [Selected]));
        Assert.Contains("overviewvalue", overview.Text);
        Assert.DoesNotContain("laterworksheet", overview.Text);
        Assert.Equal("workbook.xlsx, Summary!C3:C3", overview.Citation);
    }

    [Fact]
    public async Task Presentation_overview_is_bound_to_the_first_live_slide_not_the_matched_later_slide()
    {
        using var index = NewIndex();
        string folder = Source(Selected);
        ClassicPptxLiveSlideTests.WriteDeck(Path.Combine(folder, "agenda.pptx"));
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, folder)).Indexed);
        KnowledgeHit later = Admit(index, "gardenmeeting");
        Assert.Equal(3, later.Position.Slide);

        var overview = Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(later, [Selected]));

        Assert.Equal("agenda.pptx, slide 1", overview.Citation);
        Assert.Contains("communitycalendar public schedule", overview.Text);
        Assert.DoesNotContain("gardenmeeting", overview.Text);
        Assert.DoesNotContain("privateagenda", overview.Text);
    }

    [Theory]
    [InlineData(1498, true)]
    [InlineData(1499, false)]
    public async Task Character_cap_never_publishes_half_of_a_surrogate_pair(int prefixLength, bool includesEmoji)
    {
        using var index = NewIndex(chunkChars: 2_000);
        string prefix = new('a', prefixLength);
        WriteText(Selected, "unicode.txt", prefix + "\U0001F642" + new string('b', 60));
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, Source(Selected))).Indexed);
        KnowledgeHit admitted = Admit(index, "unicode.txt");
        var overview = Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(admitted, [Selected]));
        Assert.Equal(prefix + (includesEmoji ? "\U0001F642" : ""), overview.Text);
    }

    [Fact]
    public async Task Chunk_cap_and_ordinal_zero_both_stay_out_of_named_overview_text()
    {
        const int chars = 20, overlap = 12;
        using var index = NewIndex(chunkChars: chars, overlap: overlap);
        string body = string.Concat(Enumerable.Range(0, 90).Select(i => $"part{i:00}; "));
        WriteText(Selected, "bounded.txt", body);
        WriteText(Selected, "empty.txt", "");
        Assert.Equal(2, (await index.IndexFolderAsync(Selected, Source(Selected))).Indexed);

        var chunks = index.ScanChunks([Selected], 100);
        Assert.True(chunks.Count > 32);
        var overview = Assert.IsType<KnowledgeHit>(index.ReadNamedFileOverview(Admit(index, "bounded.txt"), [Selected]));
        Assert.Equal(body[..(31 * (chars - overlap) + chars)], overview.Text);

        // A genuine filename hit is not itself a passage, even though its receipt is valid.
        KnowledgeHit metadata = Admit(index, "empty.txt");
        Assert.Null(index.ReadNamedFileOverview(metadata, [Selected]));
    }

    [Theory]
    [InlineData("gap in ordinal", false)]
    [InlineData("archive chunk", true)]
    [InlineData("negative origin", false)]
    [InlineData("another page", true)]
    [InlineData("regressed offset", true)]
    [InlineData("missing span", true)]
    public async Task Persisted_rows_cannot_mix_unbound_passages(string condition, bool expectValidPrefix)
    {
        using var index = NewIndex(chunkChars: 32, overlap: 8);
        WriteText(Selected, "legacy.txt", new string('x', 64));
        Assert.Equal(1, (await index.IndexFolderAsync(Selected, Source(Selected))).Indexed);
        var chunks = index.ScanChunks([Selected], 10);
        Assert.True(chunks.Count > 1);
        KnowledgeHit admitted = Admit(index, "legacy.txt");
        // Modify only this test database after acquiring a real receipt. SQL cannot
        // repair a missing ordinal or invent continuity among inconsistent legacy rows.
        string update = condition switch
        {
            "gap in ordinal" => "ord=99 WHERE ord=2",
            "archive chunk" => """archive_member_path='["member.txt"]' WHERE ord=2""",
            "negative origin" => "char_offset=-1 WHERE ord=1",
            "another page" => "page=2 WHERE ord=2",
            "regressed offset" => "char_offset=CASE ord WHEN 1 THEN 20 ELSE 5 END WHERE ord IN (1,2)",
            "missing span" => "char_offset=200 WHERE ord=2",
            _ => throw new ArgumentOutOfRangeException(nameof(condition))
        };
        using (var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString()))
        {
            sqlite.Open();
            using var write = sqlite.CreateCommand();
            write.CommandText = "UPDATE kn_chunks SET " + update + " AND file_id=$file;";
            write.Parameters.AddWithValue("$file", admitted.IndexedFileId);
            Assert.InRange(write.ExecuteNonQuery(), 1, 2);
        }

        KnowledgeHit? overview = index.ReadNamedFileOverview(admitted, [Selected]);
        if (expectValidPrefix) Assert.Equal(chunks[0].Text, Assert.IsType<KnowledgeHit>(overview).Text);
        else Assert.Null(overview);
    }

    private static KnowledgeHit Admit(KnowledgeIndex index, string term, string source = Selected) =>
        Assert.Single(index.Search(term, KnowledgeSearchMode.Exact, sourceIds: [source]));

    private KnowledgeIndex NewIndex(int chunkChars = 900, int overlap = 0)
    {
        Directory.CreateDirectory(_root);
        return new KnowledgeIndex(Database, new KnowledgeIndexOptions { ChunkChars = chunkChars, ChunkOverlap = overlap, EmbedChunks = false, ProtectedFolders = [] });
    }

    private string Source(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private string WriteText(string source, string name, string body)
    {
        string path = Path.Combine(Source(source), name);
        File.WriteAllText(path, body);
        return path;
    }

    private static void WriteWord(string path, string body)
    {
        using var word = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        word.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text(body)))));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
