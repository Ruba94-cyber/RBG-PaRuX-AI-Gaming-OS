using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchivedPresentationCacheMigrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-archive-visibility-").FullName;
    private string Database => Path.Combine(_root, "index.db");
    private static readonly string[] Scope = ["folder"];

    [Theory]
    [InlineData("archive")]
    [InlineData("archive-visible-workbook-v2")]
    [InlineData("archive-typed-members-v3")]
    [InlineData("archive-visible-presentation-v4")]
    public async Task Upgraded_view_retains_old_data_but_withholds_it_until_a_successful_rescan(string oldExtractor)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string archive = Path.Combine(source, "lessons.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("note.txt").Open()))
            writer.Write("orchardlesson submitted notes");
        byte[] original = File.ReadAllBytes(archive);
        long originalTick = File.GetLastWriteTimeUtc(archive).Ticks;
        File.WriteAllText(Path.Combine(source, "ordinary.txt"), "ordinaryneighbor document text");

        long id;
        using (var first = new KnowledgeIndex(Database))
        {
            Assert.Equal(2, (await first.IndexFolderAsync("folder", source)).Indexed);
            id = Assert.Single(first.FindFiles("lessons.zip", Scope)).Id;
        }
        using (var db = OpenDatabase())
        {
            // Recreate the view from before archive visibility gating or from the slide-only version.
            using var cmd = db.CreateCommand();
            const string firstView = "CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files WHERE extractor IS NOT 'archive';";
            const string slideView = "CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files " +
                "WHERE extractor IS NULL OR extractor NOT IN ('archive', 'archive-visible-workbook-v2', 'archive-typed-members-v3');";
            cmd.CommandText = "DROP VIEW kn_searchable_files; " +
                (oldExtractor == ArchiveExtractor.VisibleSlidesName ? slideView : firstView) +
                " UPDATE kn_files SET extractor=$old WHERE id=$id; UPDATE kn_files SET extractor=NULL WHERE name='ordinary.txt';";
            cmd.Parameters.AddWithValue("$old", oldExtractor);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        long rawRevision;
        var constrained = new KnowledgeIndexOptions { Limits = new ExtractionLimits(MaxStructuredFileBytes: 1) };
        using (var index = new KnowledgeIndex(Database, constrained))
        {
            AssertWithheld(index, id);
            rawRevision = ReadRevision();
            Assert.Equal(oldExtractor, ReadExtractor(id));
            Assert.True(ContainsRawArchiveText(id));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => index.IndexFolderAsync("folder", source, ct: cancelled.Token));
            AssertWithheld(index, id);

            var failed = await index.IndexFolderAsync("folder", source);
            Assert.Equal(1, failed.Failed);
            Assert.Contains(index.Problems("folder"), p => p.RelativePath == "lessons.zip" && p.Kind == "failed");
            Assert.Equal(oldExtractor, ReadExtractor(id));
            Assert.True(ContainsRawArchiveText(id));
            AssertWithheld(index, id);
        }

        using var reopened = new KnowledgeIndex(Database);
        AssertWithheld(reopened, id);
        Assert.Equal(rawRevision, ReadRevision()); // An already current view is not replaced on each initialization.
        var refreshed = await reopened.IndexFolderAsync("folder", source);
        Assert.Equal(1, refreshed.Indexed);
        Assert.Equal(1, refreshed.Unchanged);
        var refreshedFile = Assert.Single(reopened.FindFiles("lessons.zip", Scope));
        Assert.Equal(ArchiveExtractor.CurrentName, ReadExtractor(refreshedFile.Id));
        Assert.Equal(new[] { "note.txt" }, Assert.Single(reopened.GetPassages(refreshedFile.Id), passage => passage.Text.Contains("orchardlesson", StringComparison.Ordinal)).Position.ArchiveMemberPath);
        Assert.Contains(reopened.Search("orchardlesson", KnowledgeSearchMode.Lexical), hit => hit.FilePath == archive);
        Assert.Equal(2, (await reopened.IndexFolderAsync("folder", source)).Unchanged);
        Assert.Equal(original, File.ReadAllBytes(archive));
        Assert.Equal(originalTick, File.GetLastWriteTimeUtc(archive).Ticks);
    }

    private static void AssertWithheld(KnowledgeIndex index, long id)
    {
        Assert.Empty(index.GetPassages(id));
        Assert.DoesNotContain(index.ScanChunks(Scope, 20), hit => hit.FileName == "lessons.zip");
        Assert.Empty(index.Search("orchardlesson", KnowledgeSearchMode.Exact));
        Assert.Empty(index.Search("orchardlesson", KnowledgeSearchMode.Lexical));
        Assert.Contains(index.Search("ordinaryneighbor", KnowledgeSearchMode.Lexical), hit => hit.FileName == "ordinary.txt");
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private string? ReadExtractor(long id)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT extractor FROM kn_files WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    private bool ContainsRawArchiveText(long id)
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM kn_chunks WHERE file_id=$id AND text LIKE '%orchardlesson%' LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is long;
    }

    private long ReadRevision()
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT revision FROM kn_vector_revision WHERE id=1;";
        return (long)cmd.ExecuteScalar()!;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
