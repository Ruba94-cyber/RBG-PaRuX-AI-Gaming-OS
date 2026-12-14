using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagEvaluationCorpusSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-rag-corpus-snapshot-");
    private string Database => Path.Combine(_root.FullName, "rag.db");

    [Theory]
    [InlineData("insert")]
    [InlineData("delete")]
    [InlineData("replace-content")]
    public void The_count_prefix_and_content_describe_one_snapshot_even_if_a_second_writer_commits(string change)
    {
        var rag = NewStore();
        SeedDocument("doc", "notes.txt", "enabled", "fixture-sha");
        int originalCount = change == "delete" ? 17 : 16;
        for (int i = 1; i <= originalCount; i++)
            SeedChunk("doc", $"chunk-{i:D2}", i, $"Original passage {i}");

        int callbacks = 0;
        var evidence = rag.GetEvaluationCorpus(16, afterCountForTests: () =>
        {
            callbacks++;
            if (change == "insert") SeedChunk("doc", "chunk-00", 0, "New earlier passage");
            else if (change == "delete") Execute("DELETE FROM rag_chunks WHERE id='chunk-01';");
            else Execute("UPDATE rag_chunks SET content='Replaced passage' WHERE id='chunk-01';");
        });

        Assert.Equal(1, callbacks);
        Assert.Equal(originalCount, evidence.TotalEnabledChunks);
        Assert.Equal(originalCount > 16, evidence.Truncated);
        Assert.Equal(Enumerable.Range(1, 16).Select(i => $"chunk-{i:D2}"), evidence.Chunks.Select(c => c.ChunkId));
        Assert.Equal("Original passage 1", evidence.Chunks[0].Content);

        // A later independent observation can see the write, without rewriting the earlier receipt.
        var newest = rag.GetEvaluationCorpus(16);
        Assert.Equal(change == "insert" ? "chunk-00" : change == "delete" ? "chunk-02" : "chunk-01",
            newest.Chunks[0].ChunkId);
        Assert.Equal(change == "insert", newest.Truncated);
        if (change == "replace-content") Assert.Equal("Replaced passage", newest.Chunks[0].Content);
    }

    [Fact]
    public void Equal_chunk_positions_still_have_a_stable_prefix_and_keep_the_existing_readable_scope()
    {
        var rag = NewStore();
        SeedDocument("z", "z.txt", "enabled", "fixture-sha");
        SeedDocument("a", "a.txt", "enabled", "fixture-sha");
        SeedDocument("b-disabled", "omit.txt", "disabled", "fixture-sha");
        SeedDocument("b-legacy", "stale.pptx", "enabled", new string('A', 64));
        SeedDocument("b-admitted", "current.pptx", "enabled", "pptx-live-slides-v1:" + new string('A', 64));

        SeedChunk("a", "tie-z", 0, "Second lexical ID");
        SeedChunk("a", "tie-a", 0, "First lexical ID");
        SeedChunk("z", "z", 0, "Other document");
        SeedChunk("b-disabled", "disabled", 0, "This source is disabled");
        SeedChunk("b-legacy", "legacy", 0, "This presentation has no current receipt");
        SeedChunk("b-admitted", "admitted", 0, "This presentation has current indexed evidence");

        var evidence = rag.GetEvaluationCorpus(16);
        Assert.Equal(new[] { "tie-a", "tie-z", "admitted", "z" }, evidence.Chunks.Select(c => c.ChunkId));
        Assert.Equal(4, evidence.TotalEnabledChunks);
        Assert.False(evidence.Truncated);
    }

    private RagStore NewStore()
    {
        var rag = new RagStore(new NoInferenceProvider(), null, _root.FullName);
        _ = rag.GetEvaluationCorpus();
        Execute(@"INSERT INTO rag_sources(id,folder_path,added_utc,enabled)
VALUES ('enabled','synthetic-enabled','2020-01-01',1),('disabled','synthetic-disabled','2020-01-01',0);");
        return rag;
    }

    private void SeedDocument(string id, string path, string source, string checksum) =>
        Execute(@"INSERT INTO rag_documents(id,source_id,file_path,checksum,indexed_utc)
VALUES ($id,$source,$path,$checksum,'2020-01-01');", ("$id", id), ("$source", source), ("$path", path), ("$checksum", checksum));

    private void SeedChunk(string doc, string id, int index, string content) =>
        Execute(@"INSERT INTO rag_chunks(id,document_id,chunk_index,content)
VALUES ($id,$doc,$index,$content);", ("$id", id), ("$doc", doc), ("$index", index), ("$content", content));

    private void Execute(string statement, params (string Name, object Value)[] parameters)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Database, Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 2 }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = statement;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private sealed class NoInferenceProvider : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity => new("fixture", "unused", "v1", 2);
        public bool IsAvailable => false;
        public float RelevanceThreshold => 0;
        public float[]? TryEmbed(string text) => throw new InvalidOperationException("No embedding expected.");
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            throw new InvalidOperationException("No embedding expected.");
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Database);
        _root.Delete(recursive: true);
    }
}
