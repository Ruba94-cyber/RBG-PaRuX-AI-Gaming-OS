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

    [Fact]
    public void Corpus_receipt_tracks_indexed_text_order_and_coverage_without_binding_local_paths()
    {
        var rag = NewStore();
        SeedDocument("doc", "old-machine/local.txt", "enabled", "fixture-sha");
        for (int i = 1; i <= 17; i++)
            SeedChunk("doc", $"chunk-{i:D2}", i, $"Indexed passage {i} \u00e8\n\t");

        RagEvaluationCorpus full = rag.GetEvaluationCorpus(17);
        string receipt = full.ComputeReceipt();
        Assert.Matches("^rag-corpus-v1:[A-F0-9]{64}$", receipt);
        Assert.Equal(receipt, rag.GetEvaluationCorpus(18).ComputeReceipt());
        Assert.NotEqual(receipt, rag.GetEvaluationCorpus(16).ComputeReceipt());

        Execute("UPDATE rag_documents SET file_path='new-machine/local.txt';");
        Assert.Equal(receipt, rag.GetEvaluationCorpus(17).ComputeReceipt());
        Execute("UPDATE rag_chunks SET chunk_index = 20 WHERE id='chunk-01';");
        Assert.NotEqual(receipt, rag.GetEvaluationCorpus(17).ComputeReceipt());
        Execute("UPDATE rag_chunks SET chunk_index = 1 WHERE id='chunk-01';");
        Assert.Equal(receipt, rag.GetEvaluationCorpus(17).ComputeReceipt());

        Execute("UPDATE rag_chunks SET content=$replacement WHERE id='chunk-01';",
            ("$replacement", "Specific indexed revision"));
        Assert.NotEqual(receipt, rag.GetEvaluationCorpus(17).ComputeReceipt());
        Assert.Equal(receipt, full.ComputeReceipt());
    }

    [Fact]
    public void Cancelled_corpus_snapshot_and_receipt_never_return_a_partial_witness()
    {
        var rag = NewStore();
        SeedDocument("doc", "notes.txt", "enabled", "fixture-sha");
        SeedChunk("doc", "one", 0, "Synthetic entry");
        using var stop = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            rag.GetEvaluationCorpus(afterCountForTests: stop.Cancel, cancellationToken: stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => rag.GetEvaluationCorpus(cancellationToken: stop.Token));

        RagEvaluationCorpus later = rag.GetEvaluationCorpus();
        Assert.Single(later.Chunks);
        Assert.ThrowsAny<OperationCanceledException>(() => later.ComputeReceipt(stop.Token));
        Assert.Matches("^rag-corpus-v1:[A-F0-9]{64}$", later.ComputeReceipt());
    }

    [Fact]
    public void Receipt_frames_each_field_so_the_same_joined_bytes_cannot_mask_different_rows()
    {
        var first = new RagEvaluationCorpus([new("a", "bc", "", "section")], 1, false);
        var second = new RagEvaluationCorpus([new("ca", "b", "", "section")], 1, false);
        Assert.NotEqual(first.ComputeReceipt(), second.ComputeReceipt());
        Assert.NotEqual(first.ComputeReceipt(), (first with { TotalEnabledChunks = 2, Truncated = true }).ComputeReceipt());
    }

    [Theory]
    [InlineData("swap-enabled")]
    [InlineData("content")]
    [InlineData("path")]
    [InlineData("chunk-id")]
    [InlineData("extra-row")]
    [InlineData("disabled-row")]
    public void Full_race_recheck_uses_the_measured_passages_not_just_enabled_or_covered_counts(string change)
    {
        var rag = NewStore();
        SeedDocument("doc1", "same-length-a.txt", "enabled", "fixture-sha");
        SeedDocument("doc2", "same-length-b.txt", "disabled", "fixture-sha");
        SeedChunk("doc1", "a", 0, "Original synthetic passage");
        SeedChunk("doc2", "b", 0, "Another synthetic passage");
        var identity = new RetrievalEmbeddingIdentity("fixture", "candidate", "v1", 2);
        // Existing vectors in both source folders make aggregate live coverage
        // insufficient to tell which folder was actually scored.
        rag.StageProviderEmbeddings(identity, [("a", [1f, 0f]), ("b", [1f, 0f])]);
        var measured = rag.GetEvaluationCorpus(16);
        Assert.True(rag.IsEvaluationCorpusCurrent(measured, default));
        Assert.Equal((1, 1), rag.GetProviderEmbeddingCoverage(identity));

        switch (change)
        {
            case "swap-enabled": Execute("UPDATE rag_sources SET enabled=1-enabled;"); break;
            case "content": Execute("UPDATE rag_chunks SET content='Replaced passage' WHERE id='a';"); break;
            case "path": Execute("UPDATE rag_documents SET file_path='same-length-c.txt' WHERE id='doc1';"); break;
            case "chunk-id":
                Execute("DELETE FROM rag_chunks WHERE id='a';");
                SeedChunk("doc1", "c", 0, "Original synthetic passage");
                rag.StageProviderEmbeddings(identity, [("c", [1f, 0f])]);
                break;
            case "extra-row": SeedChunk("doc1", "later", 1, "Extra enabled passage"); break;
            case "disabled-row": Execute("UPDATE rag_chunks SET content='Unrelated disabled passage' WHERE id='b';"); break;
        }

        bool exact = change == "disabled-row";
        Assert.Equal(exact, rag.IsEvaluationCorpusCurrent(measured, default));
        if (change != "extra-row") Assert.Equal((1, 1), rag.GetProviderEmbeddingCoverage(identity));
        if (change == "extra-row") Assert.Equal((2, 1), rag.GetProviderEmbeddingCoverage(identity));
        Assert.Equal(exact, rag.TryStageEvaluationProviderEmbeddings(identity, [("a", [0f, 1f])], measured, default));
        if (change != "chunk-id")
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Database, Pooling = false }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT embedding FROM rag_chunk_embeddings WHERE chunk_id='a';";
            Assert.Equal(exact ? new[] { 0f, 1f } : new[] { 1f, 0f },
                EmbeddingService.FromBytes(Assert.IsType<byte[]>(query.ExecuteScalar())));
        }
    }

    [Fact]
    public void Truncated_cancelled_or_different_vector_cohorts_cannot_change_existing_vectors()
    {
        var rag = NewStore();
        SeedDocument("doc", "notes.txt", "enabled", "fixture-sha");
        for (int i = 1; i <= 17; i++)
            SeedChunk("doc", $"chunk-{i:D2}", i, $"Synthetic passage {i}");

        var identity = new RetrievalEmbeddingIdentity("fixture", "candidate", "v1", 2);
        var truncated = rag.GetEvaluationCorpus(16);
        Assert.True(truncated.Truncated);
        Assert.False(rag.IsEvaluationCorpusCurrent(truncated, default));
        Assert.False(rag.TryStageEvaluationProviderEmbeddings(identity, truncated.Chunks
            .Select(chunk => (chunk.ChunkId, new[] { 0f, 1f })).ToArray(), truncated, default));
        var all = rag.GetEvaluationCorpus(17);
        Assert.False(rag.TryStageEvaluationProviderEmbeddings(identity, all.Chunks.Reverse()
            .Select(chunk => (chunk.ChunkId, new[] { 0f, 1f })).ToArray(), all, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => rag.IsEvaluationCorpusCurrent(all, cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => rag.TryStageEvaluationProviderEmbeddings(
            identity, all.Chunks.Select(chunk => (chunk.ChunkId, new[] { 0f, 1f })).ToArray(), all, cts.Token));
        Assert.Equal((17, 0), rag.GetProviderEmbeddingCoverage(identity));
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
