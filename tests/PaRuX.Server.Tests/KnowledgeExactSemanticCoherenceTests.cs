using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeExactSemanticCoherenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-semantic-revision-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_root, "knowledge.db");
    private readonly TestEmbedder _embedder = new();

    [Fact]
    public void Committed_reembed_between_ranking_and_hydration_cannot_return_an_old_model_score()
    {
        Action? boundary = null;
        using var index = Create(() => boundary?.Invoke());
        long changed = Seed("changed", [1f, 0f], "fixture source");
        Seed("stable", [.6f, .8f], "fixture source");
        Seed("unrelated", [1f, 0f], "different source");
        RetrievalEmbeddingIdentity nextModel = new("fixture", "next", "1", 2);
        boundary = () =>
        {
            boundary = null;
            SetVectorFromSecondConnection(changed, [1f, 0f], nextModel, commit: true);
        };

        var duringChange = Search(index);
        Assert.Empty(duringChange);
        Assert.Equal("stable", Assert.Single(Search(index)).Text);
        _embedder.Identity = nextModel;
        Assert.Equal("changed", Assert.Single(Search(index)).Text);
    }

    [Fact]
    public void Rolled_back_writer_does_not_discard_a_coherent_ranked_hit()
    {
        Action? boundary = null;
        using var index = Create(() => boundary?.Invoke());
        long stable = Seed("stable", [1f, 0f], "fixture source");
        boundary = () => SetVectorFromSecondConnection(stable, [0f, 1f],
            new RetrievalEmbeddingIdentity("fixture", "other", "1", 2), commit: false);
        Assert.Equal("stable", Assert.Single(Search(index)).Text);
    }

    [Fact]
    public void Provider_switch_before_hydration_omits_previous_provider_candidates()
    {
        Action? boundary = null;
        using var index = Create(() => boundary?.Invoke());
        Seed("old model", [1f, 0f], "fixture source");
        var nextModel = new RetrievalEmbeddingIdentity("fixture", "next", "1", 2);
        Seed("next model", [1f, 0f], "fixture source", nextModel);
        boundary = () =>
        {
            boundary = null;
            _embedder.Identity = nextModel;
        };

        Assert.Empty(Search(index));
        Assert.Equal("next model", Assert.Single(Search(index)).Text);
    }

    [Fact]
    public void Cancellation_after_ranking_does_not_publish_any_result()
    {
        using var stop = new CancellationTokenSource();
        using var index = Create(stop.Cancel);
        Seed("cancelled hit", [1f, 0f], "fixture source");
        Assert.ThrowsAny<OperationCanceledException>(() => Search(index, stop.Token));
    }

    private static IReadOnlyList<KnowledgeHit> Search(KnowledgeIndex index, CancellationToken ct = default) =>
        index.Search("ordinary question", KnowledgeSearchMode.Semantic, 1, ["fixture source"], ct);

    private KnowledgeIndex Create(Action boundary)
    {
        var index = new KnowledgeIndex(Db, embedder: _embedder) { BeforeExactSemanticHydrationForTests = boundary };
        _ = index.HasFts5; // Real WAL schema and transactional revision triggers.
        return index;
    }

    private long Seed(string text, float[] vector, string source, RetrievalEmbeddingIdentity? identity = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES($s,$p,$p,1,1,'fixture','text','2026-01-01');
INSERT INTO kn_chunks(file_id,ord,text,embedding,embed_key) VALUES(last_insert_rowid(),0,$text,$vector,$model);
SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$s", source);
        command.Parameters.AddWithValue("$p", text + ".txt");
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$vector", Blob(vector));
        command.Parameters.AddWithValue("$model", (identity ?? _embedder.Identity).StableKey);
        long id = (long)command.ExecuteScalar()!;
        transaction.Commit();
        return id;
    }

    private void SetVectorFromSecondConnection(long id, float[] vector, RetrievalEmbeddingIdentity identity, bool commit)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE kn_chunks SET embedding=$vector,embed_key=$model WHERE id=$id;";
        command.Parameters.AddWithValue("$vector", Blob(vector));
        command.Parameters.AddWithValue("$model", identity.StableKey);
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
        if (commit) transaction.Commit();
        else transaction.Rollback();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static byte[] Blob(float[] values)
    {
        var bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private sealed class TestEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new("fixture", "initial", "1", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => .5f;
        public float[] TryEmbed(string text) => [1f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            texts.Select(text => (float[]?)TryEmbed(text)).ToList();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
