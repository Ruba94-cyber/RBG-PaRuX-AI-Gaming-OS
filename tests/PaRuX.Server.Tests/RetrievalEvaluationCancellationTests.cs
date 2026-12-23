using System.Collections;
using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalEvaluationCancellationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-retrieval-stop-");
    private static readonly RetrievalEmbeddingIdentity Embedding = new("fixture", "embedding", "v1", 2);
    private static readonly RetrievalRerankerIdentity Reranker = new("fixture", "reranker", "v1");
    private static readonly RetrievalEvalMetrics Baseline = new(8, 3, .50, .50, .50, 2, 4, 20, "baseline");
    private static readonly RetrievalEvalMetrics Winner = new(8, 3, .80, .80, .80, 2, 4, 20, "candidate");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ignored_cancellation_during_the_final_case_cannot_publish_metrics(bool caseAware)
    {
        using var cts = new CancellationTokenSource();
        var enteredFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        RetrievalEvalCase[] cases = [new("early", "first question", new Dictionary<string, int> { ["early"] = 1 }),
            new("last", "final question", new Dictionary<string, int> { ["last"] = 1 })];
        var evaluator = new RetrievalEvaluationService();
        int calls = 0;
        Task<IReadOnlyList<string>> Retrieve(CancellationToken received)
        {
            Assert.Equal(cts.Token, received);
            if (++calls == 1) return Task.FromResult<IReadOnlyList<string>>(["early"]);
            enteredFinal.SetResult();
            // The final synthetic provider deliberately does not observe cancellation.
            return releaseFinal.Task;
        }
        var pending = caseAware ? evaluator.EvaluateAsync("fixture", cases,
            (RetrievalEvalCase _, int _, CancellationToken token) => Retrieve(token), 3, 0, cts.Token)
            : evaluator.EvaluateAsync("fixture", cases,
                (string _, int _, CancellationToken token) => Retrieve(token), 3, 0, cts.Token);
        await enteredFinal.Task;
        cts.Cancel();
        releaseFinal.SetResult(["last"]);
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cts.Token, cancelled.CancellationToken);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_cancelled_local_publication_preserves_the_existing_selection_bytes(bool embedding)
    {
        string path = Path.Combine(_root.FullName, "promotion.json");
        var store = new RetrievalProviderPromotionStore(path);
        Publish(store, embedding, "original.gguf", default);
        byte[] before = File.ReadAllBytes(path);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            Publish(store, embedding, "replacement.gguf", cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
        Assert.Equal(before, File.ReadAllBytes(path));
        var selected = store.Get();
        Assert.Equal("original.gguf", (embedding ? selected.Embedding : selected.Reranker)?.FileName);
        Assert.Single(_root.EnumerateFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancelling_while_staging_rolls_back_only_the_uncommitted_provider_rows(bool afterLastWrite)
    {
        var rag = new RagStore(new NoInferenceProvider(), null, _root.FullName);
        _ = rag.GetProviderEmbeddingCoverage(Embedding);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(_root.FullName, "rag.db"), Pooling = false }.ToString());
        db.Open();
        using (var seed = db.CreateCommand())
        {
            seed.CommandText = @"INSERT INTO rag_chunks(id,document_id,chunk_index,content)
VALUES ('one','fixture',0,'First synthetic chunk'),('two','fixture',1,'Second synthetic chunk');";
            seed.ExecuteNonQuery();
        }
        rag.StageProviderEmbeddings(Embedding, [("one", [1f, 0f])]);

        using var cts = new CancellationTokenSource();
        var pending = new CancelDuringEnumeration(cts, afterLastWrite);
        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            rag.StageProviderEmbeddings(Embedding, pending, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);

        using var read = db.CreateCommand();
        read.CommandText = "SELECT chunk_id,embedding FROM rag_chunk_embeddings ORDER BY chunk_id;";
        using var reader = read.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("one", reader.GetString(0));
        Assert.Equal(new[] { 1f, 0f }, EmbeddingService.FromBytes((byte[])reader.GetValue(1)));
        Assert.False(reader.Read());
    }

    private static void Publish(RetrievalProviderPromotionStore store, bool embedding, string file, CancellationToken token)
    {
        if (embedding)
            store.PromoteEmbedding(Embedding, "fixture/synthetic", file, new string('a', 64), Baseline, Winner,
                cancellationToken: token);
        else
            store.PromoteReranker(Reranker, "fixture/synthetic", file, new string('a', 64), Baseline, Winner,
                cancellationToken: token);
    }

    private sealed class CancelDuringEnumeration(CancellationTokenSource cts, bool afterLastWrite)
        : IReadOnlyList<(string ChunkId, float[] Vector)>
    {
        public int Count => 2;
        public (string ChunkId, float[] Vector) this[int index] => index switch
        {
            0 => ("one", [0f, 1f]),
            1 => ("two", [0f, 1f]),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<(string ChunkId, float[] Vector)> GetEnumerator()
        {
            yield return this[0];
            if (!afterLastWrite) cts.Cancel();
            yield return this[1];
            if (afterLastWrite) cts.Cancel();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NoInferenceProvider : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity => Embedding;
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0;
        public float[]? TryEmbed(string text) => throw new InvalidOperationException("No inference expected.");
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            throw new InvalidOperationException("No inference expected.");
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
