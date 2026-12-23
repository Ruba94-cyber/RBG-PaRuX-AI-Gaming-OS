using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StructuredPresentationCacheEligibilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-structured-visibility-cache-").FullName;
    private string Database => Path.Combine(_root, "index.db");
    private string Source(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [Theory]
    [InlineData("pptx", true, false)]
    [InlineData("pptx-visible-slides-v2", true, false)]
    [InlineData("pptx-verified-live-slides-v3", true, false)]
    [InlineData("eml", true, false)]
    [InlineData("msg", true, false)]
    [InlineData("archive-visible-shapes-v5", false, true)]
    [InlineData(LegacyPptExtractor.PriorName, true, false)]
    [InlineData(OpenDocumentExtractor.PriorName, true, false)]
    [InlineData(EmailExtractor.PriorAttachmentName, true, false)]
    [InlineData(MsgExtractor.PriorAttachmentName, true, false)]
    [InlineData(ArchiveExtractor.PriorAttachmentName, false, true)]
    [InlineData(ArchiveExtractor.PriorMiniLegacySlidesName, false, true)]
    [InlineData(ArchiveExtractor.PriorRegularLegacySlidesName, false, true)]
    public async Task Upgraded_v5_view_withholds_old_text_and_reports_only_source_scoped_metadata(
        string oldVersion, bool presentation, bool archive)
    {
        string source = Source("prior");
        string neighbor = Source("neighbor");
        File.WriteAllText(Path.Combine(source, "fixture.txt"), "orcharddraft was cached");
        File.WriteAllText(Path.Combine(neighbor, "ordinary.txt"), "survivorword remains searchable");
        long id;
        using (var initial = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await initial.IndexFolderAsync("prior", source)).Indexed);
            Assert.Equal(1, (await initial.IndexFolderAsync("neighbor", neighbor)).Indexed);
            id = Assert.Single(initial.FindFiles("fixture.txt", ["prior"])).Id;
        }

        using (var db = OpenDatabase())
        {
            using var cmd = db.CreateCommand();
            // Recreate the old shared view: v1–v4 hidden, v5 and all standalone formats still exposed.
            cmd.CommandText = """
                DROP VIEW kn_searchable_files;
                CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files WHERE extractor IS NULL OR extractor NOT IN
                    ('archive','archive-visible-workbook-v2','archive-typed-members-v3','archive-visible-presentation-v4');
                UPDATE kn_files SET extractor=$old WHERE id=$id;
                UPDATE kn_files SET extractor=NULL WHERE source_id='neighbor';
                """;
            cmd.Parameters.AddWithValue("$old", oldVersion);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        using var reopened = new KnowledgeIndex(Database);
        Assert.Equal(presentation, reopened.HasWithheldPresentationRows("prior"));
        Assert.Equal(archive, reopened.HasWithheldArchiveRows("prior"));
        Assert.False(reopened.HasWithheldPresentationRows("neighbor"));
        Assert.False(reopened.HasWithheldArchiveRows("neighbor"));
        Assert.Empty(reopened.GetPassages(id));
        Assert.Empty(reopened.Search("orcharddraft", KnowledgeSearchMode.Lexical));
        Assert.Empty(reopened.Search("orcharddraft", KnowledgeSearchMode.Exact));
        Assert.Empty(reopened.ScanChunks(["prior"], 20));
        Assert.Equal(id, Assert.Single(reopened.FindFiles("fixture.txt", ["prior"])).Id);
        Assert.False(reopened.HasAnyIndexedChunks(["prior"]));
        Assert.Contains(reopened.Search("survivorword", KnowledgeSearchMode.Lexical), h => h.FileName == "ordinary.txt");
        Assert.Equal(oldVersion, ReadExtractor(id));
        Assert.True(RawContains(id, "orcharddraft"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eml_rescan_preserves_old_marker_on_failure_then_reextracts_identical_bytes(bool moved)
    {
        string source = Source("mail");
        string before = Path.Combine(source, "before.eml");
        File.WriteAllText(before, "From: learner@example.invalid\r\nSubject: Ordinary note\r\n\r\nVisible orchardbody today.");
        byte[] original = File.ReadAllBytes(before);
        long id;
        using (var initial = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await initial.IndexFolderAsync("mail", source)).Indexed);
            id = Assert.Single(initial.FindFiles("before.eml", ["mail"])).Id;
        }
        SetExtractor(id, "eml");
        string current = moved ? Path.Combine(source, "after.eml") : before;
        if (moved) File.Move(before, current);

        using (var constrained = new KnowledgeIndex(Database, new KnowledgeIndexOptions
               { Limits = new ExtractionLimits(MaxStructuredFileBytes: 1) }))
        {
            Assert.Equal(1, (await constrained.IndexFolderAsync("mail", source)).Failed);
            Assert.True(constrained.HasWithheldPresentationRows("mail"));
            Assert.Equal("eml", ReadExtractor(id));
            Assert.True(RawContains(id, "orchardbody"));
            Assert.Empty(constrained.GetPassages(id));
        }

        using var retry = new KnowledgeIndex(Database);
        var refreshed = await retry.IndexFolderAsync("mail", source);
        Assert.Equal(1, refreshed.Indexed);
        Assert.Equal(0, refreshed.Renamed);
        Assert.False(retry.HasWithheldPresentationRows("mail"));
        Assert.Equal(EmailExtractor.CurrentName, ReadExtractor(Assert.Single(retry.FindFiles(Path.GetFileName(current), ["mail"])).Id));
        Assert.Contains(retry.Search("orchardbody", KnowledgeSearchMode.Lexical), h => h.FilePath == current);
        Assert.Equal(1, (await retry.IndexFolderAsync("mail", source)).Unchanged);
        Assert.Equal(original, File.ReadAllBytes(current));
    }

    [Fact]
    public async Task Standalone_odf_hides_unattested_cache_until_a_successful_ordinary_rescan()
    {
        string source = Source("odf");
        string path = Path.Combine(source, "lesson.odt");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open()))
            writer.Write("""
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                  xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0">
                  <office:body><office:text><text:p>Verified orchardlesson.</text:p></office:text></office:body>
                </office:document-content>
                """);
        byte[] valid = File.ReadAllBytes(path);
        long id;
        using (var initial = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await initial.IndexFolderAsync("odf", source)).Indexed);
            id = Assert.Single(initial.FindFiles("lesson.odt", ["odf"])).Id;
        }
        SetExtractor(id, OpenDocumentExtractor.PriorName);

        using var reopened = new KnowledgeIndex(Database);
        Assert.True(reopened.HasWithheldPresentationRows("odf"));
        Assert.False(reopened.HasWithheldArchiveRows("odf"));
        Assert.Empty(reopened.GetPassages(id));
        Assert.True(RawContains(id, "orchardlesson"));

        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open()))
            writer.Write("<ignored />");
        byte[] ambiguous = File.ReadAllBytes(path);
        Assert.Equal(1, (await reopened.IndexFolderAsync("odf", source)).Failed);
        Assert.Equal(ambiguous, File.ReadAllBytes(path));
        Assert.Equal(OpenDocumentExtractor.PriorName, ReadExtractor(id));
        Assert.True(reopened.HasWithheldPresentationRows("odf"));
        Assert.Empty(reopened.Search("orchardlesson", KnowledgeSearchMode.Lexical));
        Assert.True(RawContains(id, "orchardlesson"));

        File.WriteAllBytes(path, valid);
        Assert.Equal(1, (await reopened.IndexFolderAsync("odf", source)).Indexed);
        // A full re-extraction stores a new row (ids are never reused), so look the file up again.
        Assert.Equal(OpenDocumentExtractor.CurrentName,
            ReadExtractor(Assert.Single(reopened.FindFiles("lesson.odt", ["odf"])).Id));
        Assert.False(reopened.HasWithheldPresentationRows("odf"));
        Assert.Contains(reopened.Search("orchardlesson", KnowledgeSearchMode.Lexical), hit => hit.FilePath == path);
        Assert.Equal(1, (await reopened.IndexFolderAsync("odf", source)).Unchanged);
        Assert.Equal(valid, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Archive_v5_cache_is_refreshed_to_current_even_for_identical_zip_bytes()
    {
        string source = Source("archives");
        string zipPath = Path.Combine(source, "lesson.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("note.txt").Open()))
            writer.Write("Orchardlesson archive contents.");
        byte[] bytes = File.ReadAllBytes(zipPath);

        long id;
        using (var initial = new KnowledgeIndex(Database))
        {
            Assert.Equal(1, (await initial.IndexFolderAsync("archives", source)).Indexed);
            id = Assert.Single(initial.FindFiles("lesson.zip", ["archives"])).Id;
        }
        SetExtractor(id, "archive-visible-shapes-v5");
        using var reopened = new KnowledgeIndex(Database);
        Assert.True(reopened.HasWithheldArchiveRows("archives"));
        Assert.Empty(reopened.Search("orchardlesson", KnowledgeSearchMode.Lexical));
        Assert.Equal(1, (await reopened.IndexFolderAsync("archives", source)).Indexed);
        Assert.False(reopened.HasWithheldArchiveRows("archives"));
        Assert.Equal(ArchiveExtractor.CurrentName, ReadExtractor(Assert.Single(reopened.FindFiles("lesson.zip", ["archives"])).Id));
        Assert.Contains(reopened.Search("orchardlesson", KnowledgeSearchMode.Lexical), h => h.FilePath == zipPath);
        Assert.Equal(bytes, File.ReadAllBytes(zipPath));
    }

    private SqliteConnection OpenDatabase()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private void SetExtractor(long id, string extractor)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE kn_files SET extractor=$extractor WHERE id=$id";
        cmd.Parameters.AddWithValue("$extractor", extractor);
        cmd.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }

    private string? ReadExtractor(long id)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT extractor FROM kn_files WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    private bool RawContains(long id, string term)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM kn_chunks WHERE file_id=$id AND instr(text,$term)>0 LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$term", term);
        return cmd.ExecuteScalar() is long;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
