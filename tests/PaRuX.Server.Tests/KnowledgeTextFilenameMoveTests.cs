using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeTextFilenameMoveTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-txt-rename-");

    [Fact]
    public async Task Verified_txt_rename_rebinds_only_the_synthetic_label_in_each_index()
    {
        string selected = _fixture.CreateSubdirectory("selected").FullName;
        string other = _fixture.CreateSubdirectory("other").FullName;
        string old = Path.Combine(selected, "originmarker.txt"), next = Path.Combine(selected, "replacementmarker.txt");
        const string content = "File: originmarker.txt\nThis user-authored string is bodyanchor evidence.";
        File.WriteAllText(old, content);
        File.WriteAllText(Path.Combine(other, "originmarker.txt"), "Other workspace reference");
        string dbPath = Path.Combine(_fixture.FullName, "knowledge.db");
        using var index = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions { EmbedChunks = false });
        Assert.True(index.HasFts5);
        await index.IndexFolderAsync("separate", other);
        await index.IndexFolderAsync("selected", selected);
        using var db = Open(dbPath);
        var before = Assert.Single(index.FindFiles("originmarker.txt", ["selected"]));
        var body = Assert.Single(index.Search("bodyanchor", KnowledgeSearchMode.Lexical, 10, ["selected"]));
        long headerId = Scalar(db, "SELECT id FROM kn_chunks WHERE file_id=$id AND ord=0;", before.Id);
        File.Move(old, next);
        var progress = await index.IndexFolderAsync("selected", selected);
        Assert.Equal(1, progress.Renamed);
        Assert.Equal(0, progress.Indexed);
        var after = Assert.Single(index.FindFiles("replacementmarker.txt", ["selected"]));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.Hash, after.Hash);
        Assert.Equal(next, after.Path);
        var sameBody = Assert.Single(index.Search("bodyanchor", KnowledgeSearchMode.Lexical, 10, ["selected"]));
        Assert.Equal(body.ChunkId, sameBody.ChunkId);
        Assert.Equal(body.Position, sameBody.Position);
        Assert.Equal(content, sameBody.Text.TrimEnd());
        Assert.Equal(next, sameBody.FilePath);
        Assert.Equal(headerId, Scalar(db, "SELECT id FROM kn_chunks WHERE file_id=$id AND ord=0;", before.Id));
        Assert.Equal("File: replacementmarker.txt", Text(db, "SELECT text FROM kn_chunks WHERE id=$id;", headerId));
        Assert.Equal(0, Hits(db, "kn_fts", "originmarker.txt", headerId));
        Assert.Equal(0, Hits(db, "kn_tri", "iginmar", headerId));
        Assert.Equal(1, Hits(db, "kn_fts", "replacementmarker.txt", headerId));
        Assert.Equal(1, Hits(db, "kn_tri", "lacementmar", headerId));
        Assert.Equal(1, Hits(db, "kn_tri", "iginmar", body.ChunkId));
        var otherFile = Assert.Single(index.FindFiles("originmarker.txt", ["separate"]));
        long otherHeader = Scalar(db, "SELECT id FROM kn_chunks WHERE file_id=$id AND ord=0;", otherFile.Id);
        Assert.Equal(1, Hits(db, "kn_tri", "iginmar", otherHeader));
        Assert.Equal(0, Hits(db, "kn_tri", "lacementmar", otherHeader));
        Integrity(db);
    }

    [Theory]
    [InlineData("forged-body")]
    [InlineData("multiple-labels")]
    [InlineData("wrong-label")]
    public async Task Cannot_rehome_an_ambiguous_or_unattested_synthetic_label(string shape)
    {
        string selected = _fixture.CreateSubdirectory("selected").FullName;
        string old = Path.Combine(selected, "originmarker.txt"), next = Path.Combine(selected, "replacementmarker.txt");
        File.WriteAllText(old, "File: originmarker.txt\nThis line belongs to the user.");
        string dbPath = Path.Combine(_fixture.FullName, "knowledge.db");
        using var index = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions { EmbedChunks = false });
        await index.IndexFolderAsync("selected", selected);
        var before = Assert.Single(index.FindFiles("originmarker.txt", ["selected"]));
        using var db = Open(dbPath);
        switch (shape)
        {
            case "forged-body":
                Exec(db, @"UPDATE kn_chunks SET ord=1 WHERE file_id=$id AND ord=0;
UPDATE kn_chunks SET heading='file name' WHERE file_id=$id AND ord>0;", before.Id);
                break;
            case "multiple-labels":
                Exec(db, "UPDATE kn_chunks SET ord=0 WHERE file_id=$id AND ord>0;", before.Id);
                break;
            case "wrong-label":
                Exec(db, "UPDATE kn_chunks SET text='File: an-unrelated.txt' WHERE file_id=$id AND ord=0;", before.Id);
                break;
        }
        File.Move(old, next);
        var progress = await index.IndexFolderAsync("selected", selected);
        Assert.Equal(0, progress.Renamed);
        Assert.Equal(1, progress.Failed);
        Assert.Equal(old, Assert.Single(index.FindFiles("originmarker.txt", ["selected"])).Path);
        Assert.Empty(index.FindFiles("replacementmarker.txt", ["selected"]));
        Assert.Equal(1, Scalar(db, "SELECT previous_indexed_version FROM kn_files WHERE id=$id;", before.Id));
        Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM kn_chunks WHERE file_id=$id AND text='File: replacementmarker.txt';", before.Id));
    }

    [Fact]
    public async Task Same_length_and_timestamp_after_initial_hash_do_not_adopt_different_bytes()
    {
        string selected = _fixture.CreateSubdirectory("selected").FullName;
        string old = Path.Combine(selected, "originmarker.txt"), next = Path.Combine(selected, "replacementmarker.txt");
        const string first = "Original body anchor on disk";
        const string changed = "Replaced body anchor on disk";
        Assert.Equal(first.Length, changed.Length);
        File.WriteAllText(old, first);
        string dbPath = Path.Combine(_fixture.FullName, "knowledge.db");
        using var index = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions { EmbedChunks = false });
        await index.IndexFolderAsync("selected", selected);
        var row = Assert.Single(index.FindFiles("originmarker.txt", ["selected"]));
        File.Move(old, next);
        var timestamp = File.GetLastWriteTimeUtc(next);
        int rewrites = 0;
        index.InitialHashReadForTests = _ =>
        {
            if (++rewrites != 1) return;
            File.WriteAllText(next, changed);
            File.SetLastWriteTimeUtc(next, timestamp);
        };

        var progress = await index.IndexFolderAsync("selected", selected, control: new IndexControl());

        Assert.Equal(1, rewrites);
        Assert.Equal(0, progress.Renamed);
        Assert.Equal(1, progress.Failed);
        Assert.Equal(changed, File.ReadAllText(next));
        Assert.Equal(old, Assert.Single(index.FindFiles("originmarker.txt", ["selected"])).Path);
        Assert.Empty(index.FindFiles("replacementmarker.txt", ["selected"]));
        using var db = Open(dbPath);
        Assert.Equal(1, Scalar(db, "SELECT previous_indexed_version FROM kn_files WHERE id=$id;", row.Id));
        Integrity(db);
    }

    [Fact]
    public async Task Failure_after_fts_edits_rolls_back_both_indexes_and_file_and_then_retries()
    {
        string selected = _fixture.CreateSubdirectory("selected").FullName;
        string old = Path.Combine(selected, "originmarker.txt"), next = Path.Combine(selected, "replacementmarker.txt");
        File.WriteAllText(old, "Bodyanchor to be retained.");
        string dbPath = Path.Combine(_fixture.FullName, "knowledge.db");
        using var index = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions { EmbedChunks = false });
        await index.IndexFolderAsync("selected", selected);
        var row = Assert.Single(index.FindFiles("originmarker.txt", ["selected"]));
        using var db = Open(dbPath);
        long header = Scalar(db, "SELECT id FROM kn_chunks WHERE file_id=$id AND ord=0;", row.Id);
        Exec(db, "CREATE TRIGGER refusal BEFORE UPDATE OF path ON kn_files BEGIN SELECT RAISE(ABORT,'fixture refusal'); END;");
        File.Move(old, next);
        await Assert.ThrowsAsync<SqliteException>(() => index.IndexFolderAsync("selected", selected));
        Assert.Equal(old, Assert.Single(index.FindFiles("originmarker.txt", ["selected"])).Path);
        Assert.Equal("File: originmarker.txt", Text(db, "SELECT text FROM kn_chunks WHERE id=$id;", header));
        Assert.Equal(1, Hits(db, "kn_fts", "originmarker.txt", header));
        Assert.Equal(1, Hits(db, "kn_tri", "iginmar", header));
        Assert.Equal(0, Hits(db, "kn_fts", "replacementmarker.txt", header));
        Assert.Equal(0, Hits(db, "kn_tri", "lacementmar", header));
        Integrity(db);
        Exec(db, "DROP TRIGGER refusal;");
        Assert.Equal(1, (await index.IndexFolderAsync("selected", selected)).Renamed);
        Assert.Equal(row.Id, Assert.Single(index.FindFiles("replacementmarker.txt", ["selected"])).Id);
        Integrity(db);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
    private static long Hits(SqliteConnection db, string table, string term, long id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {table} MATCH $term AND rowid=$id;";
        cmd.Parameters.AddWithValue("$term", "\"" + term + "\"");
        cmd.Parameters.AddWithValue("$id", id);
        return (long)cmd.ExecuteScalar()!;
    }
    private static long Scalar(SqliteConnection db, string query, long id) => (long)Value(db, query, id);
    private static string Text(SqliteConnection db, string query, long id) => (string)Value(db, query, id);
    private static object Value(SqliteConnection db, string query, long id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar()!;
    }
    private static void Exec(SqliteConnection db, string query, long? id = null)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = query;
        if (id.HasValue) cmd.Parameters.AddWithValue("$id", id.Value);
        cmd.ExecuteNonQuery();
    }
    private static void Integrity(SqliteConnection db) =>
        Exec(db, "INSERT INTO kn_fts(kn_fts,rank) VALUES('integrity-check',1); INSERT INTO kn_tri(kn_tri,rank) VALUES('integrity-check',1);");
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _fixture.Delete(recursive: true);
    }
}
