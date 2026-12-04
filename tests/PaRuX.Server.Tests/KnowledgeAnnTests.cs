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
        public bool IsAvailable { get; set; } = true;
        public float RelevanceThreshold => -1f;
        public Action? OnEmbed { get; set; }
        public float[] TryEmbed(string text)
        {
            OnEmbed?.Invoke();
            return Vector(int.TryParse(text.TrimStart('q'), out int i) ? i : 0);
        }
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

    private KnowledgeIndex Create(KnowledgeIndexOptions? options = null)
    {
        var index = new KnowledgeIndex(Db, options: options, embedder: _embedder);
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

    private void Seed(string source, int count, int offset, string? fileName = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var file = c.CreateCommand();
        file.Transaction = tx;
        file.CommandText = @"INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
VALUES($s,$p,$p,1,1,'hash','text','2026-01-01'); SELECT last_insert_rowid();";
        file.Parameters.AddWithValue("$s", source);
        file.Parameters.AddWithValue("$p", fileName ?? source + ".txt");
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

    [Theory]
    [InlineData("gaming")]
    [InlineData("unavailable")]
    [InlineData("empty-scope")]
    public void Refused_comparison_does_not_initialize_a_cold_database(string refusal)
    {
        _gaming = refusal == "gaming";
        _embedder.IsAvailable = refusal != "unavailable";
        _embedder.OnEmbed = () => throw new InvalidOperationException("An ineligible comparison must not embed anything.");
        using var index = new KnowledgeIndex(Db, embedder: _embedder);
        index.GamingActive = () => _gaming;

        Assert.False(File.Exists(Db));
        KnowledgeAnnStatus status = index.CompareAnn(Queries, 10, refusal == "empty-scope" ? [] : ["allowed"]);
        Assert.False(status.Active);
        Assert.Equal("Gaming active, no embedder, or empty source scope.", status.Reason);
        Assert.False(File.Exists(Db));

        _gaming = false;
        _embedder.IsAvailable = true;
        status = index.CompareAnn(Queries, 10, ["allowed"]);
        Assert.False(status.Active);
        Assert.Equal("Corpus too small for ANN promotion.", status.Reason);
        Assert.True(File.Exists(Db));
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM kn_vector_revision;";
        Assert.Equal(1L, command.ExecuteScalar());
    }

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

    private static KnowledgeIndexOptions PartitionBudget() => new()
    {
        // Force the real comparison onto partitions, not injected promotion timings.
        Plan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with
        {
            ManagedMemoryBudgetBytes = 512L * 1024
        }
    };

    [Fact]
    public void Under_a_small_budget_real_partitions_match_exact_scoped_scores()
    {
        using var index = Create(PartitionBudget());
        Seed("allowed", 2050, 0);
        Seed("other", 1050, 0);
        var scope = new[] { "allowed" };

        KnowledgeAnnStatus measured = index.CompareAnn(Queries, 10, scope);
        Assert.Equal("partitioned-exact", measured.Strategy);
        Assert.Equal(2050, measured.Vectors);
        Assert.Equal(3, measured.Partitions);
        Assert.Equal(1.0, measured.RecallAtK);
        Assert.NotNull(measured.Speedup); // Real wall time exists, but speed is not a regression assertion.
        var hits = index.Search("q120", KnowledgeSearchMode.Semantic, 10, scope);
        Assert.Equal(10, hits.Count);
        Assert.All(hits, h => Assert.StartsWith("allowed:", h.Text));
    }

    [Fact]
    public void Small_corpus_over_graph_budget_keeps_exact_search_if_it_cannot_compare_partitions()
    {
        using var index = Create(PartitionBudget());
        Seed("allowed", 100, 0);
        var scope = new[] { "allowed" };

        KnowledgeAnnStatus measured = index.CompareAnn(Queries, 10, scope);
        Assert.False(measured.Active);
        Assert.Equal(100, measured.Vectors);
        Assert.Null(measured.RecallAtK);
        Assert.Contains("Not enough partitions", measured.Reason);
        Assert.Equal(10, index.Search("q120", KnowledgeSearchMode.Semantic, 10, scope).Count);
    }

    [Fact]
    public void Committed_revision_during_partition_comparison_refuses_publication_and_retry_compares_current_scope()
    {
        using var index = Create(PartitionBudget());
        Seed("allowed", 2050, 0);
        string[] scope = ["allowed"];

        int writes = 0;
        _embedder.OnEmbed = () =>
        {
            _embedder.OnEmbed = null;
            // Partition metadata has been built and the vector reader is closed before the first
            // probe is embedded. Commit on a separate connection at that exact lifecycle boundary.
            Seed("allowed", 1, 2600, "increment.txt");
            writes++;
        };

        var stale = index.CompareAnn(Queries, 10, scope);
        Assert.Equal(1, writes);
        Assert.False(stale.Active);
        Assert.Equal(2050, stale.Vectors);
        Assert.Null(stale.RecallAtK);
        Assert.Contains("Corpus changed during comparison", stale.Reason, StringComparison.Ordinal);
        Assert.False(index.AnnStatus(scope).Active);
        // The circular fixture can have near-identical scores. Assert current membership,
        // not an arbitrary top-one tie winner across different SIMD implementations.
        var latest = index.Search("q2600", KnowledgeSearchMode.Semantic, 10, scope);
        Assert.Equal(10, latest.Count);
        Assert.Contains(latest, hit => hit.FileName == "increment.txt");

        var fresh = index.CompareAnn(Queries, 10, scope);
        Assert.Equal("partitioned-exact", fresh.Strategy);
        Assert.Equal(2051, fresh.Vectors);
        Assert.Equal(3, fresh.Partitions);
        Assert.Equal(1.0, fresh.RecallAtK); // No assertion that this machine crosses the speed gate.
    }

    [Fact]
    public void Insufficient_graph_metadata_budget_refuses_comparison_but_keeps_scoped_exact_results()
    {
        using var index = Create(new KnowledgeIndexOptions
        {
            Plan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with
            {
                ManagedMemoryBudgetBytes = 8L * 4095
            }
        });
        Seed("allowed", 512, 0);
        Seed("unrelated", 16, 120);
        string[] scope = ["allowed"];

        var result = index.CompareAnn(Queries, 10, scope, default,
            (_, _, _, _, _) => throw new InvalidOperationException("Comparison cannot run below the metadata budget."));
        Assert.False(result.Active);
        Assert.Equal(0, result.Vectors);
        Assert.Contains("Insufficient configured memory budget", result.Reason, StringComparison.Ordinal);
        Assert.False(index.AnnStatus(scope).Active);
        Assert.Equal("allowed:120", Assert.Single(
            index.Search("q120", KnowledgeSearchMode.Semantic, 1, scope)).Text);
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
    public void Committed_source_move_drops_the_scoped_graph_on_search_and_does_not_leak_rows()
    {
        using var index = Create();
        Seed("old", 512, 0);
        var oldScope = new[] { "old" };
        var newScope = new[] { "new" };
        Assert.True(index.CompareAnn(Queries, 5, oldScope, default, Passing).Active);

        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE kn_files SET source_id=$target WHERE source_id=$original;";
            cmd.Parameters.AddWithValue("$target", "new");
            cmd.Parameters.AddWithValue("$original", "old");
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        // Search is the first observer of the committed change, not AnnStatus.
        Assert.Empty(index.Search("q120", KnowledgeSearchMode.Semantic, 5, oldScope));
        KnowledgeAnnStatus status = index.AnnStatus(oldScope);
        Assert.False(status.Active);
        Assert.Contains("Corpus", status.Reason, StringComparison.Ordinal);
        var visible = index.Search("q120", KnowledgeSearchMode.Semantic, 5, newScope);
        Assert.Equal(5, visible.Count);
        Assert.Equal("old:120", visible[0].Text); // Same fixture contents, new source ownership.
        Assert.All(visible, hit => Assert.Equal("old.txt", hit.FileName));
    }

    [Fact]
    public void Committed_membership_change_after_graph_hydration_falls_back_to_current_scoped_hits()
    {
        Action? mutateAfterHydration = null;
        int graphHydrations = 0, exactHydrations = 0;
        using var index = new KnowledgeIndex(Db, embedder: _embedder)
        {
            AfterGraphSemanticHydrationForTests = () =>
            {
                graphHydrations++;
                mutateAfterHydration?.Invoke();
            },
            BeforeExactSemanticHydrationForTests = () => exactHydrations++
        };
        _ = index.HasFts5; // establish the actual schema, revision triggers and WAL
        string[] allowed = ["allowed"];
        Seed("allowed", 256, 0, "move.txt");
        Seed("allowed", 256, 256, "remove.txt");
        Seed("allowed", 10, 530, "retained.txt");
        Seed("unrelated", 10, 251, "unrelated.txt");

        // Synthetic calibration verdict only; graph construction, query, hydration and SQL writes are real.
        Assert.True(index.CompareAnn(Queries, 7, allowed, default, Passing).Active);
        IReadOnlyList<KnowledgeHit> Search() => index.Search("q255", KnowledgeSearchMode.Semantic, 7, allowed);
        var stable = Search();
        Assert.Equal(7, stable.Count);
        Assert.Contains(stable, hit => hit.FileName == "move.txt");
        Assert.Contains(stable, hit => hit.FileName == "remove.txt");
        Assert.Equal(1, graphHydrations);
        Assert.Equal(0, exactHydrations);

        bool committed = false;
        mutateAfterHydration = () =>
        {
            mutateAfterHydration = null;
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE kn_files SET source_id='moved' WHERE path='move.txt';";
            Assert.Equal(1, command.ExecuteNonQuery());
            command.CommandText = "DELETE FROM kn_files WHERE path='remove.txt';";
            Assert.Equal(1, command.ExecuteNonQuery());
            transaction.Commit();
            committed = true;
        };

        var refreshed = Search();
        Assert.True(committed);
        Assert.Equal(2, graphHydrations); // The stale graph was hydrated inside this request.
        Assert.Equal(1, exactHydrations); // The returned result came from a new authoritative exact read.
        Assert.Equal(7, refreshed.Count);
        Assert.All(refreshed, hit => Assert.Equal("retained.txt", hit.FileName));
        Assert.False(index.AnnStatus(allowed).Active);
        Assert.Equal(Search().Select(hit => (hit.ChunkId, hit.Score)), refreshed.Select(hit => (hit.ChunkId, hit.Score)));
        var moved = index.Search("q255", KnowledgeSearchMode.Semantic, 7, ["moved"]);
        Assert.Equal(7, moved.Count);
        Assert.All(moved, hit => Assert.Equal("move.txt", hit.FileName));
    }

    [Fact]
    public void Committed_increment_during_graph_comparison_refuses_stale_publication()
    {
        using var index = Create();
        Seed("allowed", 512, 0);
        var scope = new[] { "allowed" };
        bool compared = false;
        KnowledgeAnnStatus result = index.CompareAnn(Queries, 5, scope, default,
            (exact, graph, probes, k, token) =>
            {
                compared = true;
                Seed("allowed", 1, 512, fileName: "increment.txt");
                return Passing(exact, graph, probes, k, token);
            });

        Assert.True(compared);
        Assert.False(result.Active);
        Assert.Equal(512, result.Vectors); // The measured snapshot did not include the committed increment.
        Assert.Contains("Corpus changed during comparison", result.Reason, StringComparison.Ordinal);
        Assert.False(index.AnnStatus(scope).Active);
        var latest = Assert.Single(index.Search("q512", KnowledgeSearchMode.Semantic, 1, scope));
        Assert.Equal("increment.txt", latest.FileName);
    }

    [Fact]
    public void Increment_across_exact_graph_cap_falls_back_to_current_exact_results()
    {
        using var index = Create(new KnowledgeIndexOptions
        {
            // Two float components in exact+ANN plus per-node overhead, for exactly 512 graph rows.
            Plan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with
            {
                ManagedMemoryBudgetBytes = 8L * 512 * (4096 + 8 * 2)
            }
        });
        Seed("allowed", 512, 0);
        var scope = new[] { "allowed" };
        var atCap = index.CompareAnn(Queries, 5, scope, default, Passing);
        Assert.True(atCap.Active);
        Assert.Equal("hnsw", atCap.Strategy);
        Assert.Equal(512, atCap.Vectors);

        Seed("allowed", 1, 512, fileName: "increment.txt");
        var beyondCap = index.CompareAnn(Queries, 5, scope, default,
            (_, _, _, _, _) => throw new InvalidOperationException("Graph comparison must not run above its cap."));
        Assert.False(beyondCap.Active);
        Assert.Equal(513, beyondCap.Vectors);
        Assert.Contains("Not enough partitions", beyondCap.Reason, StringComparison.Ordinal);
        Assert.False(index.AnnStatus(scope).Active);
        Assert.Equal("increment.txt", Assert.Single(index.Search("q512", KnowledgeSearchMode.Semantic, 1, scope)).FileName);
    }

    [Fact]
    public void An_uncalibrated_k_or_empty_scope_uses_exact_results_without_replacing_the_approved_graph()
    {
        using var index = Create();
        Seed("allowed", 512, 0);
        var scope = new[] { "allowed" };
        var exact = index.Search("q120", KnowledgeSearchMode.Semantic, 7, scope)
            .Select(hit => (hit.ChunkId, hit.Score)).ToArray();
        Assert.Equal(7, exact.Length);

        Assert.True(index.CompareAnn(Queries, 5, scope, default, Passing).Active);
        Assert.Empty(index.Search("q120", KnowledgeSearchMode.Semantic, 5, Array.Empty<string>()));
        Assert.Equal(exact, index.Search("q120", KnowledgeSearchMode.Semantic, 7, scope)
            .Select(hit => (hit.ChunkId, hit.Score)).ToArray());
        Assert.True(index.AnnStatus(scope).Active);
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
    public void Pre_cancelled_comparison_does_not_create_a_knowledge_database()
    {
        using var index = new KnowledgeIndex(Db, embedder: _embedder) { GamingActive = () => false };
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.False(File.Exists(Db));

        Assert.ThrowsAny<OperationCanceledException>(() => index.CompareAnn(Queries, 10, null, stop.Token));

        Assert.False(File.Exists(Db));
    }

    [Fact]
    public void Pre_cancelled_comparison_cannot_evict_a_current_calibration()
    {
        using var index = Create();
        Seed("a", 600, 0);
        var scope = new[] { "a" };
        var previous = index.CompareAnn(Queries, 10, scope, default, Passing);
        Assert.True(previous.Active);
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => index.CompareAnn(Queries, 10, scope, stop.Token));

        Assert.Equal(previous, index.AnnStatus(scope));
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

    [Fact]
    public void Partition_bounds_enclose_simd_scores_for_high_dimensional_vectors()
    {
        const int dims = 2048;
        var random = new Random(73);
        float[] Make()
        {
            var v = Enumerable.Range(0, dims).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
            double norm = KnowledgeVectorPartitions.Norm(v);
            for (int i = 0; i < v.Length; i++) v[i] = (float)(v[i] / norm);
            return v;
        }
        var partitions = new KnowledgeVectorPartitions(dims, 1024 * 1024, 16);
        var vectors = Enumerable.Range(0, 64).Select(_ => Make()).ToArray();
        for (int i = 0; i < vectors.Length; i++) Assert.True(partitions.Add(i + 1, vectors[i]));
        partitions.Seal();
        Assert.Equal(4, partitions.Ranges.Count);
        foreach (float[] query in Enumerable.Range(0, 10).Select(_ => Make()))
        foreach (var range in partitions.Ranges)
        {
            double upper = KnowledgeVectorPartitions.UpperBound(range, query, KnowledgeVectorPartitions.Norm(query));
            for (long id = range.First; id <= range.Last; id++)
            {
                var vector = vectors[(int)id - 1];
                var acc = System.Numerics.Vector<float>.Zero;
                int width = System.Numerics.Vector<float>.Count;
                for (int i = 0; i < dims; i += width)
                    acc += new System.Numerics.Vector<float>(query, i) * new System.Numerics.Vector<float>(vector, i);
                double score = System.Numerics.Vector.Dot(acc, System.Numerics.Vector<float>.One);
                Assert.True(score <= upper);
            }
        }
    }

    [Fact]
    public void Partition_builder_rejects_bad_vectors_and_enforces_metadata_budget()
    {
        var partitions = new KnowledgeVectorPartitions(2, 536, 2);
        Assert.True(partitions.Add(1, new[] { 1f, 0f }));
        Assert.False(partitions.Add(1, new[] { 1f, 0f }));
        Assert.False(partitions.Add(2, new[] { float.NaN, 0f }));
        Assert.False(partitions.Add(2, new[] { 5f, 0f }));
        Assert.True(partitions.Add(2, new[] { 0f, 1f }));
        Assert.False(partitions.Add(3, new[] { 1f, 0f }));
        partitions.Seal();
        Assert.Single(partitions.Ranges);
        Assert.Null(partitions.Rank(new[] { float.PositiveInfinity, 0f }));
        Assert.Null(partitions.Rank(new[] { 1f }));
    }

    [Fact]
    [Trait("Category", "Scale")]
    public void Partition_search_matches_full_scan_over_more_than_100000_scoped_vectors()
    {
        using var index = Create();
        Seed("allowed", 102400, 0);
        Seed("private", 600, 0);
        using var c = Open();
        var partitions = new KnowledgeVectorPartitions(2, 1024 * 1024);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = @"SELECT k.id,k.embedding FROM kn_chunks k
JOIN kn_files f ON f.id=k.file_id WHERE f.source_id='allowed' ORDER BY k.id;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var vector = new float[2];
                Buffer.BlockCopy((byte[])reader.GetValue(1), 0, vector, 0, 8);
                Assert.True(partitions.Add(reader.GetInt64(0), vector));
            }
        }
        partitions.Seal();
        Assert.Equal(102400, partitions.Count);
        Assert.Equal(100, partitions.Ranges.Count);
        var scope = new[] { "allowed" };
        foreach (string question in Queries)
        foreach (int k in new[] { 1, 10, 48 })
        {
            float[] query = _embedder.TryEmbed(question);
            var expected = index.VectorScores(c, query, k, scope, _embedder.Identity.StableKey, -1, default);
            var actual = index.VectorScores(c, query, k, scope, _embedder.Identity.StableKey, -1, default, partitions);
            Assert.Equal(expected.ToArray(), actual.ToArray());
            Assert.All(actual, hit => Assert.InRange(hit.Id, 1L, 102400L));
        }
    }

    [Fact]
    public void Equal_score_candidates_keep_same_order_and_thresholds_as_full_scan()
    {
        using var index = Create();
        Seed("a", 16, 0);
        using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "UPDATE kn_chunks SET embedding=$v;";
            cmd.Parameters.AddWithValue("$v", Blob(new[] { 1f, 0f }));
            cmd.ExecuteNonQuery();
        }
        var partitions = new KnowledgeVectorPartitions(2, 4096, 4);
        for (int i = 1; i <= 16; i++) Assert.True(partitions.Add(i, new[] { 1f, 0f }));
        partitions.Seal();
        float[] query = { 1f, 0f };
        var scope = new[] { "a" };
        var result = index.VectorScores(c, query, 3, scope, _embedder.Identity.StableKey, 1, default, partitions);
        Assert.Equal(new long[] { 1, 2, 3 }, result.Select(x => x.Id).ToArray());
        Assert.Empty(index.VectorScores(c, query, 3, scope, _embedder.Identity.StableKey, 1.1f, default, partitions));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
