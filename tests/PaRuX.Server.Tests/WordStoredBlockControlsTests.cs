using System.Text;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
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

    [Fact]
    public async Task Exact_workspace_projection_pin_retires_when_same_source_bytes_rematerialize_passages()
    {
        const string leaf = "article.docx", sourceId = "fixture";
        string source = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "scoped-source")).FullName;
        string original = Write(Paragraph("Article", 0) + Table(
            Row(Cell("ordinarybefore") + Control(Cell("revealedcell")) + Cell("ordinaryafter"))));
        string path = Path.Combine(source, leaf), neighbor = Path.Combine(source, "neighbor.txt");
        File.Move(original, path);
        File.WriteAllText(neighbor, "ordinary neighbor");
        byte[] sourceBytes = File.ReadAllBytes(path);
        string dbPath = Path.Combine(_fixture.FullName, "workspace-pin.db");
        using var index = new KnowledgeIndex(dbPath);
        await index.IndexFolderAsync(sourceId, source);
        var registration = new WorkspacePinRegistration(sourceId, source, DateTime.UnixEpoch.ToString("O", CultureInfo.InvariantCulture));
        IReadOnlyDictionary<string, WorkspacePinRegistration> registered =
            new Dictionary<string, WorkspacePinRegistration> { [sourceId] = registration };
        IndexedFile FileRow() => Assert.Single(index.FindFiles(leaf, [sourceId]));
        PinnedDocumentRef SelectCurrent() => new()
        {
            Name = Assert.Single(index.DescribeWorkspacePinCopies([FileRow()], registered)).ExactPinName!,
            SourceId = sourceId, ExactDisplayName = leaf
        };
        IReadOnlyList<IndexedPassage>? ReadPin(PinnedDocumentRef pin) =>
            index.ReadExactWorkspacePin(registration, pin, out _, out _, out _);
        string Passage(PinnedDocumentRef pin) => Assert.Single(ReadPin(pin)!).Text;
        var file = FileRow();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        db.Open();
        using (var seed = db.CreateCommand())
        {
            seed.CommandText = """
                UPDATE kn_files SET extractor='docx-style-outlines-v5' WHERE id=$id;
                UPDATE kn_chunks SET text='Article' || char(10) || 'ordinarybefore' || char(9) || 'ordinaryafter' WHERE file_id=$id;
                INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                """;
            seed.Parameters.AddWithValue("$id", file.Id);
            seed.ExecuteNonQuery();
        }
        var exact = SelectCurrent();
        Assert.True(WorkspaceIndexedPinIdentity.TryRead(exact.Name, out long key, out _));
        Assert.Equal(file.Id, key);
        Assert.DoesNotContain("revealedcell", Passage(exact));
        using (var reopened = new KnowledgeIndex(dbPath))
            Assert.Single(reopened.ReadExactWorkspacePin(registration, exact, out _, out _, out _)!);

        // Construct the legacy exact pin in its original persisted form.
        string[] oldIdentity = ["parux-workspace-pin-v1", sourceId, source, registration.AddedUtc, path, leaf,
            file.Id.ToString(CultureInfo.InvariantCulture), file.Size.ToString(CultureInfo.InvariantCulture),
            file.Hash.ToLowerInvariant()];
        var legacy = new PinnedDocumentRef
        {
            Name = WorkspaceIndexedPinIdentity.Build(file.Id, Convert.ToHexStringLower(
                SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(oldIdentity)))),
            SourceId = sourceId, ExactDisplayName = leaf
        };
        Assert.DoesNotContain("revealedcell", Passage(legacy));

        // An unrelated source row changes, without replacing our passages.
        File.WriteAllText(neighbor, "ordinary neighbor changed");
        await index.IndexWatchedFolderAsync(sourceId, source);
        Assert.Equal(exact.Name, SelectCurrent().Name);
        Assert.DoesNotContain("revealedcell", Passage(exact));

        Assert.Equal(1, (await index.IndexFolderAsync(sourceId, source)).Indexed);
        var rescanned = FileRow();
        Assert.Equal(file.Id, rescanned.Id);
        Assert.Equal(file.Hash, rescanned.Hash);
        Assert.Equal(sourceBytes, File.ReadAllBytes(path));
        Assert.Null(ReadPin(exact));
        Assert.StartsWith("/@parux-indexed-pin/v2/", exact.Name);
        Assert.Contains("revealedcell", Passage(legacy));
        Assert.Contains(index.ReadPinnedPassages(sourceId, leaf, out _)!, item => item.Text.Contains("revealedcell"));

        var selectedAfterReview = SelectCurrent();
        Assert.NotEqual(exact.Name, selectedAfterReview.Name);
        Assert.Contains("revealedcell", Passage(selectedAfterReview));
        Assert.Equal(0, (await index.IndexFolderAsync(sourceId, source)).Indexed);
        Assert.Equal(selectedAfterReview.Name, SelectCurrent().Name);
        Assert.Contains("revealedcell", Passage(selectedAfterReview));
    }

    [Fact]
    public async Task Recreated_index_with_reused_file_and_passage_ids_cannot_rebind_exact_workspace_pin()
    {
        const string leaf = "ordinary.txt", sourceId = "fixture";
        string source = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "recreated-source")).FullName;
        File.WriteAllText(Path.Combine(source, leaf), "ordinary synthetic text");
        string firstPath = Path.Combine(_fixture.FullName, "first-index.db");
        string secondPath = Path.Combine(_fixture.FullName, "second-index.db");
        using var first = new KnowledgeIndex(firstPath);
        using var second = new KnowledgeIndex(secondPath);
        var registered = new WorkspacePinRegistration(sourceId, source, DateTime.UnixEpoch.ToString("O", CultureInfo.InvariantCulture));
        IReadOnlyDictionary<string, WorkspacePinRegistration> scopes =
            new Dictionary<string, WorkspacePinRegistration> { [sourceId] = registered };
        await first.IndexFolderAsync(sourceId, source);
        await second.IndexFolderAsync(sourceId, source);
        var original = Assert.Single(first.FindFiles(leaf, [sourceId]));
        var recreated = Assert.Single(second.FindFiles(leaf, [sourceId]));
        Assert.Equal(original, recreated);
        static (long, long) EndpointIds(string dbPath, long fileId)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
            db.Open();
            using var read = db.CreateCommand();
            read.CommandText = "SELECT MIN(id),MAX(id) FROM kn_chunks WHERE file_id=$id AND ord>0;";
            read.Parameters.AddWithValue("$id", fileId);
            using var result = read.ExecuteReader();
            Assert.True(result.Read());
            return (result.GetInt64(0), result.GetInt64(1));
        }
        Assert.Equal(EndpointIds(firstPath, original.Id), EndpointIds(secondPath, recreated.Id));
        var picked = Assert.Single(first.DescribeWorkspacePinCopies([original], scopes));
        var pin = new PinnedDocumentRef { Name = picked.ExactPinName!, SourceId = sourceId, ExactDisplayName = leaf };
        Assert.Single(first.ReadExactWorkspacePin(registered, pin, out _, out _, out _)!);
        Assert.Null(second.ReadExactWorkspacePin(registered, pin, out _, out _, out _));
    }

    [Fact]
    public async Task In_place_body_changes_retire_only_the_owned_projection_pin_even_with_same_endpoint_ids()
    {
        const string leaf = "ordinary.txt", neighbor = "neighbor.txt", sourceId = "fixture";
        string source = Directory.CreateDirectory(Path.Combine(_fixture.FullName, "body-source")).FullName;
        File.WriteAllText(Path.Combine(source, leaf), "ordinary synthetic text");
        File.WriteAllText(Path.Combine(source, neighbor), "neighbour synthetic text");
        string path = Path.Combine(_fixture.FullName, "body-index.db");
        using var index = new KnowledgeIndex(path);
        await index.IndexFolderAsync(sourceId, source);
        var registration = new WorkspacePinRegistration(sourceId, source, DateTime.UnixEpoch.ToString("O", CultureInfo.InvariantCulture));
        IReadOnlyDictionary<string, WorkspacePinRegistration> scopes =
            new Dictionary<string, WorkspacePinRegistration> { [sourceId] = registration };
        IndexedFile Find(string name) => Assert.Single(index.FindFiles(name, [sourceId]));
        PinnedDocumentRef Pick(string name) => new()
        {
            Name = Assert.Single(index.DescribeWorkspacePinCopies([Find(name)], scopes)).ExactPinName!,
            SourceId = sourceId, ExactDisplayName = name
        };
        IReadOnlyList<IndexedPassage>? Read(PinnedDocumentRef pin) =>
            index.ReadExactWorkspacePin(registration, pin, out _, out _, out _);
        long wordId = Find(leaf).Id;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        db.Open();
        void Run(string statement)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = statement;
            cmd.Parameters.AddWithValue("$file", wordId);
            cmd.ExecuteNonQuery();
        }
        // Add two disjoint body-labelled passages before selecting the pin, so an
        // in-place change to the middle excerpt preserves both endpoint IDs.
        Run("""
            INSERT INTO kn_chunks(file_id,ord,text,char_offset)
            VALUES($file,2,'synthetic middle',100),($file,3,'synthetic final',200);
            """);
        var pinned = Pick(leaf);
        var other = Pick(neighbor);
        Assert.Equal(3, Read(pinned)!.Count);

        Run("UPDATE kn_chunks SET text='filename-only header changed' WHERE file_id=$file AND ord=0;");
        Run("UPDATE kn_chunks SET embedding=X'00000000', embed_key='different vector provider' WHERE file_id=$file AND ord=2;");
        Run("UPDATE kn_chunks SET heading=heading WHERE file_id=$file AND ord=2;");
        Assert.Equal(pinned.Name, Pick(leaf).Name);

        // Whole publication must still be atomic; another connection's
        // rolled-back edit never changes the committed pin evidence.
        Run("BEGIN; UPDATE kn_chunks SET text='rolled back body' WHERE file_id=$file AND ord=2; ROLLBACK;");
        Assert.Equal(pinned.Name, Pick(leaf).Name);

        Run("UPDATE kn_chunks SET text='changed middle' WHERE file_id=$file AND ord=2;");
        Assert.Null(Read(pinned));
        Assert.Single(Read(other)!);
        var rebuilt = Pick(leaf);
        Assert.Contains(Read(rebuilt)!, p => p.Text == "changed middle");
        Run("UPDATE kn_chunks SET sheet='changed citation' WHERE file_id=$file AND ord=2;");
        Assert.Null(Read(rebuilt));
        Assert.Contains(Read(Pick(leaf))!, p => p.Position.Sheet == "changed citation");
        Assert.Equal(other.Name, Pick(neighbor).Name);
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

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true); }
}
