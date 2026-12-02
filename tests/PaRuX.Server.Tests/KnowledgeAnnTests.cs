using Microsoft.Data.Sqlite;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeAnnTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-ann-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_root, "knowledge.db");
    private readonly FakeEmbedder _embedder = new();
    private bool _gaming;

    private sealed class FakeEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new("test", "vectors", "1", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => -1f;
        public float[] TryEmbed(string text) => Vector(int.TryParse(text.TrimStart('q'), out int i) ? i : 0);
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) => texts.Select(t => (float[]?)TryEmbed(t)).ToList();
    }

    private static float[] Vector(int i)
    {
        float angle = i / 600f * 2f;
        return new[] { MathF.Cos(angle), MathF.Sin(angle) };
    }

    private static byte[] Blob(float[] v)
    {
        var b = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }

    private KnowledgeIndex Create()
    {
        var index = new KnowledgeIndex(Db, embedder: _embedder);
        index.GamingActive = () => _gaming;
        _ = index.HasFts5; // establish schema and transactional revision triggers
        return index;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    private void Seed(string source, int count, int offset)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var file = c.CreateCommand();
        file.Transaction = tx;
        file.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES($s,$p,$p,1,1,'hash','text','2026-01-01'); SELECT last_insert_rowid();";
        file.Parameters.AddWithValue("$s", source);
        file.Parameters.AddWithValue("$p", source + ".txt");
        long fileId = Convert.ToInt64(file.ExecuteScalar());
        for (int i = 0; i < count; i++)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO kn_chunks(file_id,ord,text,embedding,embed_key) VALUES($f,$o,$t,$v,$k);";
            cmd.Parameters.AddWithValue("$f", fileId);
            cmd.Parameters.AddWithValue("$o", i);
            cmd.Parameters.AddWithValue("$t", source + ":" + i);
            cmd.Parameters.AddWithValue("$v", Blob(Vector(offset + i)));
            cmd.Parameters.AddWithValue("$k", _embedder.Identity.StableKey);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static readonly string[] Queries = { "q40", "q80", "q120", "q160", "q200" };

    // Synthetic timing is injected only into the internal test seam. This is a
    // policy/invalidation test, not evidence that ANN is faster on a real PC.
    private static VectorIndexRaceResult Passing(IVectorSimilarityIndex exact, IVectorSimilarityIndex graph,
        IReadOnlyList<VectorIndexRaceQuery> probes, int k, CancellationToken ct)
    {
        Assert.Equal(exact.Count, graph.Count);
        Assert.True(graph.Count >= 512);
        Assert.All(probes, p => Assert.Equal(2, p.NormalizedVector.Length));
        return new(probes.Count, k, .98, 2, 1, 2, true, "synthetic policy test");
    }

    [Fact]
    public void Approved_graph_is_scoped_and_invalidated_by_committed_external_vector_mutation()
    {
        using var index = Create();
        Seed("allowed", 600, 0);
        Seed("private", 600, 0);
        var allowed = new[] { "allowed" };
        Assert.False(index.AnnStatus(allowed).Active);
        var result = index.CompareAnn(Queries, 10, allowed, default, Passing);
        Assert.True(result.Active);
        Assert.Equal(600, result.Vectors);
        Assert.True(index.AnnStatus(new[] { "allowed", "allowed" }).Active);
        Assert.False(index.AnnStatus(new[] { "private" }).Active);
        Assert.False(index.AnnStatus(null).Active);

        var hits = index.Search("q120", KnowledgeSearchMode.Semantic, 10, allowed);
        Assert.Equal(10, hits.Count);
        Assert.All(hits, h => Assert.StartsWith("allowed:", h.Text));
        Assert.All(index.Search("q120", KnowledgeSearchMode.Semantic, 10, new[] { "private" }),
            h => Assert.StartsWith("private:", h.Text));

        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE kn_chunks SET embedding=NULL WHERE id=(SELECT MIN(id) FROM kn_chunks);";
        cmd.ExecuteNonQuery();
        Assert.False(index.AnnStatus(allowed).Active);
        Assert.Equal(10, index.Search("q120", KnowledgeSearchMode.Semantic, 10, allowed).Count);
    }

    [Fact]
    public void Rolled_back_mutation_does_not_invalidate_committed_revision()
    {
        using var index = Create();
        Seed("a", 600, 0);
        var scope = new[] { "a" };
        Assert.True(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        using (var c = Open())
        using (var tx = c.BeginTransaction())
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM kn_chunks;";
            cmd.ExecuteNonQuery();
            tx.Rollback();
        }
        Assert.True(index.AnnStatus(scope).Active);
    }

    [Fact]
    public void Bad_evidence_small_corpus_and_cancelled_comparison_do_not_promote()
    {
        using var index = Create();
        Seed("small", 20, 0);
        Assert.False(index.CompareAnn(Queries, 10, new[] { "small" }).Active);
        Seed("a", 600, 0);
        var scope = new[] { "a" };
        var rejected = index.CompareAnn(Queries, 10, scope, default,
            (e, g, q, k, ct) => new(q.Count, k, .80, 2, 1, 2, true, "synthetic inadequate recall"));
        Assert.False(rejected.Active);
        Assert.False(index.AnnStatus(scope).Active);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => index.CompareAnn(Queries, 10, scope, cancel.Token));
        Assert.False(index.AnnStatus(scope).Active);
    }

    [Fact]
    public void Model_change_gaming_and_explicit_release_remove_promotion()
    {
        using var index = Create();
        Seed("a", 600, 0);
        var scope = new[] { "a" };
        Assert.True(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        _gaming = true;
        Assert.False(index.AnnStatus(scope).Active);
        Assert.False(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        _gaming = false;
        Assert.True(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        Assert.True(index.ReleaseAnn());
        Assert.False(index.AnnStatus(scope).Active);
        Assert.True(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        _embedder.Identity = _embedder.Identity with { Revision = "2" };
        Assert.False(index.AnnStatus(scope).Active);
        Assert.Empty(index.Search("q120", KnowledgeSearchMode.Semantic, 10, scope));
    }

    [Fact]
    public void Reopened_database_defaults_to_exact_and_duplicate_queries_are_rejected()
    {
        using var index = Create();
        Seed("a", 600, 0);
        var scope = new[] { "a" };
        Assert.True(index.CompareAnn(Queries, 10, scope, default, Passing).Active);
        using var reopened = Create();
        Assert.False(reopened.AnnStatus(scope).Active);
        Assert.Throws<ArgumentException>(() => reopened.CompareAnn(Enumerable.Repeat("same", 5).ToArray(), 10, scope));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
