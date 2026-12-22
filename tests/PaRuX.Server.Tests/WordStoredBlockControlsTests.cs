using System.Text;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WordStoredBlockControlsTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-word-controls-");
    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public void Stored_blocks_keep_physical_order_heading_offsets_and_complete_table_rows()
    {
        string path = Write(
            Paragraph("First", 0) +
            Control(Paragraph("Nested", 2) + Paragraph("One")
                + Control("<w:tbl><w:tr><w:tc>" + Paragraph("Two") + "</w:tc><w:tc>" + Paragraph("Three")
                    + "</w:tc></w:tr></w:tbl>", "<w:alias w:val='unindexed alias'/>"))
            + Paragraph("Four") + Paragraph("Final", 0));

        var result = Extract(path);
        Assert.Equal("First\nNested\nOne\nTwo\tThree\nFour\nFinal", result.FullText);
        Assert.Equal(new[] { "First", "First > Nested", "Final" }, result.Segments.Select(segment => segment.Position.Heading));
        Assert.Equal(new long[] { 0, 6, 32 }, result.Segments.Select(segment => segment.Position.CharOffset));
        Assert.False(result.Truncated);
    }

    [Fact]
    public void Placeholder_duplicate_and_unknown_wrappers_are_omitted_and_saved_bound_text_is_read_without_resolving_it()
    {
        string path = Write(
            Paragraph("Start") +
            Control(Paragraph("template example"), "<w:showingPlcHdr/>") +
            "<w:sdt><w:sdtContent>" + Paragraph("ambiguous first") + "</w:sdtContent><w:sdtContent>"
                + Paragraph("ambiguous second") + "</w:sdtContent></w:sdt>" +
            "<w:sdt><w:sdtPr/><w:sdtPr/><w:sdtContent>" + Paragraph("ambiguous metadata") + "</w:sdtContent></w:sdt>" +
            "<w:sdt><w:customXml><w:sdtContent>" + Paragraph("unknown nested") + "</w:sdtContent></w:customXml></w:sdt>" +
            Control("<w:p><w:r><w:t>Stored </w:t></w:r><w:r><w:rPr><w:vanish/></w:rPr><w:t>hidden </w:t></w:r>"
                + "<w:del w:id='2'><w:r><w:delText>deleted </w:delText></w:r></w:del>"
                + "<w:r><w:t>review</w:t></w:r></w:p>",
                "<w:dataBinding w:xpath='/not-indexed' w:storeItemID='{C559F8BB-B90F-4FAF-ABA7-F078C8B558AB}'/>")
            + Paragraph("End"));
        Assert.Equal("Start\nStored review\nEnd", Extract(path).FullText);
    }

    [Fact]
    public void Block_depth_and_text_budget_do_not_hide_following_siblings_or_admit_partial_blocks()
    {
        string deepest = Paragraph("too deep");
        for (int i = 0; i < 17; i++) deepest = Control(deepest);
        string path = Write(deepest + Control(Paragraph("visible")) + Paragraph("not within budget"));
        Assert.Equal("visible\nnot within budget", Extract(path).FullText);
        var capped = Extract(path, new ExtractionLimits(MaxCharacters: 10));
        Assert.Equal("visible", capped.FullText);
        Assert.True(capped.Truncated);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => new WordExtractor().Extract(path, ExtractionLimits.Default, cancel.Token));
    }

    [Fact]
    public void Standalone_document_without_controls_keeps_exact_projection_and_tag()
    {
        var result = Extract(Write(Paragraph("Heading", 0) + Paragraph("Body")));
        Assert.Equal(WordExtractor.CurrentName, result.Extractor);
        var only = Assert.Single(result.Segments);
        Assert.Equal("Heading", only.Position.Heading);
        Assert.Equal("Heading\nBody", only.Text);
        Assert.Equal(0, only.Position.CharOffset);
    }

    [Fact]
    public void Stored_rows_and_cells_keep_physical_order_without_importing_suppressed_controls()
    {
        string path = Write(Paragraph("Heading", 0) + Table(
            Row(Cell("Before") + Control(Control(Cell("controlledcell"), "<w:dataBinding w:xpath='/notfollowed'/>"))
                + Control(Cell("placeholdercell"), "<w:showingPlcHdr/>") + Cell("After"))
            + Control(Control(Row(Cell("controlledrow") + Control(Cell("controlledend")))))
            + Control(Row(Cell("placeholderrow")), "<w:showingPlcHdr/>")
            + "<w:sdt><w:sdtContent>" + Row(Cell("duplicatefirst")) + "</w:sdtContent><w:sdtContent>"
                + Row(Cell("duplicatesecond")) + "</w:sdtContent></w:sdt>"
            + Row(Cell("ordinaryneighbor"))
            + Row("<w:sdt><w:sdtPr/><w:sdtPr/><w:sdtContent>" + Cell("duplicatemetadata") + "</w:sdtContent></w:sdt>"
                + "<w:del w:id='2'>" + Control(Cell("deletedcell")) + "</w:del>" + Cell("visiblelast")))
            + Paragraph("Next", 0));
        var extracted = Extract(path);
        string first = "Heading\nBefore\tcontrolledcell\tAfter\ncontrolledrow\tcontrolledend\nordinaryneighbor\nvisiblelast";
        Assert.Equal(first + "\nNext", extracted.FullText);
        Assert.Equal(new long[] { 0, first.Length + 1 }, extracted.Segments.Select(segment => segment.Position.CharOffset));
        Assert.False(extracted.Truncated);
    }

    [Fact]
    public void Rows_at_overdepth_are_skipped_while_budget_never_admits_a_partial_controlled_row()
    {
        string concealed = Row(Cell("deepcontent"));
        for (int i = 0; i < 17; i++) concealed = Control(concealed);
        string path = Write(Table(concealed + Row(Cell("first")) + Control(Row(Cell("longsecond") + Cell("tail")))));
        Assert.Equal("first\nlongsecond\ttail", Extract(path).FullText);
        var capped = Extract(path, new ExtractionLimits(MaxCharacters: 11));
        Assert.Equal("first", capped.FullText);
        Assert.True(capped.Truncated);
    }

    [Fact]
    public async Task Word_table_control_additive_refresh_requires_a_successful_explicit_same_byte_source_rescan()
    {
        string source = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "source")).FullName;
        string original = Write(Paragraph("Article", 0) + Table(
            Row(Cell("ordinarybefore") + Control(Cell("revealedcell")) + Cell("ordinaryafter"))
            + Control(Row(Cell("revealedrow") + Cell("lineend")))
            + Control(Row(Cell("suppressedrow")), "<w:showingPlcHdr/>")));
        string path = Path.Combine(source, "article.docx");
        File.Move(original, path);
        File.WriteAllText(Path.Combine(source, "neighbor.txt"), "ordinaryneighbor");
        byte[] exactBytes = File.ReadAllBytes(path);
        string dbPath = Path.Combine(_fixture.FullName, "index.db");
        using var index = new KnowledgeIndex(dbPath);
        await index.IndexFolderAsync("fixture", source);
        long wordId = Assert.Single(index.FindFiles("article.docx", ["fixture"])).Id;
        long neighborId = Assert.Single(index.FindFiles("neighbor.txt", ["fixture"])).Id;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        db.Open();
        using (var seed = db.CreateCommand())
        {
            // The identical source previously produced these safe but incomplete
            // v5 rows. Keep original IDs/hash/path and the FTS trigger maintenance.
            seed.CommandText = """
                UPDATE kn_files SET extractor='docx-style-outlines-v5' WHERE id=$id;
                UPDATE kn_chunks SET text='Article' || char(10) || 'ordinarybefore' || char(9) || 'ordinaryafter' WHERE file_id=$id;
                INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                """;
            seed.Parameters.AddWithValue("$id", wordId);
            seed.ExecuteNonQuery();
        }
        IReadOnlyList<KnowledgeHit> Search(string word) =>
            index.Search(word, KnowledgeSearchMode.Exact, sourceIds: ["fixture"]);
        void AssertOld()
        {
            Assert.NotEmpty(Search("ordinaryafter"));
            Assert.Empty(Search("revealedcell"));
            Assert.Empty(Search("revealedrow"));
        }
        AssertOld();
        Assert.Equal(0, (await index.IndexWatchedFolderAsync("fixture", source)).Indexed);
        AssertOld();
        using (var canceled = new CancellationTokenSource())
        {
            bool tried = false;
            index.InitialHashReadForTests = _ => { tried = true; canceled.Cancel(); };
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    index.IndexFolderAsync("fixture", source, control: new IndexControl(), ct: canceled.Token));
                Assert.True(tried);
            }
            finally { index.InitialHashReadForTests = null; }
        }
        AssertOld();
        using (var constrained = new KnowledgeIndex(dbPath,
            new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxCharacters: 5) }))
            Assert.Equal(1, (await constrained.IndexFolderAsync("fixture", source)).Failed);
        AssertOld();

        // Change only innocuous ZIP header metadata after the reader captured
        // the original small file in one chunk. Preserve path, length and stamp.
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        bool changed = false;
        index.InitialHashReadForTests = _ =>
        {
            if (changed) return;
            Assert.True(exactBytes.Length < 64 * 1024);
            using (var writer = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                writer.Position = 10; // Local ZIP header DOS timestamp; not the Word payload.
                writer.WriteByte((byte)(exactBytes[10] ^ 1));
            }
            File.SetLastWriteTimeUtc(path, stamp);
            changed = true;
        };
        try
        {
            Assert.Equal(1, (await index.IndexFolderAsync("fixture", source, control: new IndexControl())).Failed);
            Assert.True(changed);
            AssertOld();
        }
        finally
        {
            index.InitialHashReadForTests = null;
            File.WriteAllBytes(path, exactBytes);
            File.SetLastWriteTimeUtc(path, stamp);
        }

        var rescanned = await index.IndexFolderAsync("fixture", source);
        Assert.Equal(1, rescanned.Indexed);
        Assert.Equal(1, rescanned.Unchanged);
        Assert.Equal(wordId, Assert.Single(index.FindFiles("article.docx", ["fixture"])).Id);
        Assert.Equal(neighborId, Assert.Single(index.FindFiles("neighbor.txt", ["fixture"])).Id);
        var article = Assert.Single(Search("revealedcell"));
        Assert.Equal("Article", article.Position.Heading);
        Assert.Contains("ordinarybefore\trevealedcell\tordinaryafter", article.Text);
        Assert.Contains("revealedrow\tlineend", Assert.Single(Search("revealedrow")).Text);
        Assert.Empty(Search("suppressedrow"));
        Assert.Equal(exactBytes, File.ReadAllBytes(path));
        Assert.Equal(0, (await index.IndexFolderAsync("fixture", source)).Indexed);
    }

    private static string Table(string content) => "<w:tbl>" + content + "</w:tbl>";
    private static string Row(string content) => "<w:tr>" + content + "</w:tr>";
    private static string Cell(string text) => "<w:tc>" + Paragraph(text) + "</w:tc>";

    private static ExtractedDocument Extract(string path, ExtractionLimits? limits = null) =>
        new WordExtractor().Extract(path, limits ?? ExtractionLimits.Default, default);

    private string Write(string body)
    {
        string path = Path.Combine(_fixture.FullName, Guid.NewGuid().ToString("N") + ".docx");
        using var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var part = doc.AddMainDocumentPart();
        using var xml = new MemoryStream(Encoding.UTF8.GetBytes($"<w:document xmlns:w='{WordNamespace}'><w:body>{body}</w:body></w:document>"));
        part.FeedData(xml);
        return path;
    }

    private static string Control(string body, string properties = "") =>
        "<w:sdt><w:sdtPr>" + properties + "</w:sdtPr><w:sdtContent>" + body + "</w:sdtContent></w:sdt>";

    private static string Paragraph(string text, int outline = -1) =>
        "<w:p>" + (outline < 0 ? "" : $"<w:pPr><w:outlineLvl w:val='{outline}'/></w:pPr>")
        + "<w:r><w:t>" + text + "</w:t></w:r></w:p>";

    public void Dispose() => _fixture.Delete(recursive: true);
}
