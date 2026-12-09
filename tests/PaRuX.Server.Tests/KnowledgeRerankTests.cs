using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Cross-encoder rerank inside KnowledgeIndex.Search, with a fake provider (no model, no network). Synthetic folders only.</summary>
public sealed class KnowledgeRerankTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lks-rr-" + Guid.NewGuid().ToString("N"));
    private readonly string _docs;
    private readonly FakeReranker _reranker = new();
    private readonly KnowledgeIndex _index;

    public KnowledgeRerankTests()
    {
        _docs = Path.Combine(_root, "docs");
        Directory.CreateDirectory(_docs);
        _index = new KnowledgeIndex(Path.Combine(_root, "knowledge.db"), null, null, _reranker);
    }

    public void Dispose() { _index.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(_root, true); } catch { } }

    private sealed class FakeReranker : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity { get; } = new("test", "fake", "1", "none");
        private bool _available = true;
        public int ProbeReads { get; private set; }
        public bool IsAvailable
        {
            get { ProbeReads++; return _available; }
            set => _available = value;
        }
        public bool Throw { get; set; }
        public int Calls { get; private set; }

        /// <summary>The fake model finds the chunk that mentions "golden" the most relevant, whatever the lexical rank.</summary>
        public Func<string, float> Score { get; set; } = d => d.Contains("golden", StringComparison.OrdinalIgnoreCase) ? 10f : 0f;

        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("boom");
            return documents.Select(d => (float?)Score(d)).ToList();
        }
    }

    private async Task Seed()
    {
        // Lexically strong distractors; the right chunk mentions the query words only once.
        for (int i = 1; i <= 5; i++)
            File.WriteAllText(Path.Combine(_docs, "d" + i + ".txt"), string.Concat(Enumerable.Repeat("calibration procedure calibration procedure ", 6)) + " filler" + i);
        File.WriteAllText(Path.Combine(_docs, "right.txt"), "The golden calibration procedure is described here with many other unrelated words about gaskets and valves.");
        await _index.IndexFolderAsync("s1", _docs, null, null, default);
    }

    [Fact]
    public async Task Reranker_changes_the_fused_order_and_lifts_the_relevant_chunk()
    {
        await Seed();
        _reranker.IsAvailable = false;
        var baseline = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4);
        _reranker.IsAvailable = true;
        var reranked = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4);

        Assert.NotEqual("right.txt", baseline[0].FileName);
        Assert.Equal("right.txt", reranked[0].FileName);
        Assert.Equal(4, reranked.Count);
        Assert.Equal(1, _reranker.Calls);
    }

    [Fact]
    public async Task Auto_mode_without_an_embedder_also_reranks()
    {
        await Seed();
        var reranked = _index.Search("calibration procedure", KnowledgeSearchMode.Auto, 3);
        Assert.Equal("right.txt", reranked[0].FileName);
    }

    [Fact]
    public async Task Explicit_keyword_search_neither_probes_nor_invokes_the_installed_reranker()
    {
        await Seed();
        const string query = "calibration procedure";
        var lexical = _index.Search(query, KnowledgeSearchMode.Lexical, 4);
        var keyword = _index.Search(query, KnowledgeSearchMode.Keyword, 4);
        Assert.Equal(lexical, keyword);
        Assert.NotEmpty(keyword);
        Assert.Equal(0, _reranker.ProbeReads);
        Assert.Equal(0, _reranker.Calls);

        // The same installed provider is still available when the caller chooses Auto.
        Assert.Equal("right.txt", _index.Search(query, KnowledgeSearchMode.Auto, 4)[0].FileName);
        Assert.Equal(1, _reranker.Calls);
    }

    [Fact]
    public async Task Explicit_keyword_retains_exact_identifier_lookup_without_a_model()
    {
        await Seed();
        File.WriteAllText(Path.Combine(_docs, "code.txt"), "Part ZX-7731 needs a torque of 85 Nm.");
        await _index.IndexFolderAsync("s1", _docs, null, null, default);
        var result = _index.Search("ZX-7731 calibration procedure", KnowledgeSearchMode.Keyword, 4);
        Assert.Equal("code.txt", result[0].FileName);
        Assert.Equal("exact", result[0].Match);
        Assert.Equal(0, _reranker.ProbeReads);
        Assert.Equal(0, _reranker.Calls);
    }

    [Fact]
    public async Task Throwing_provider_falls_back_to_the_fused_order()
    {
        await Seed();
        _reranker.IsAvailable = false;
        var baseline = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList();
        _reranker.IsAvailable = true;
        _reranker.Throw = true;

        var hits = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4);

        Assert.True(_reranker.Calls > 0);
        Assert.Equal(baseline, hits.Select(h => h.ChunkId).ToList());
    }

    [Fact]
    public void Caller_cancelled_before_search_does_not_initialize_the_index_or_score()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4, null, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.False(File.Exists(Path.Combine(_root, "knowledge.db")));
        Assert.Equal(0, _reranker.Calls);
    }

    [Fact]
    public async Task Caller_cancelled_while_reranking_does_not_return_stale_hits()
    {
        await Seed();
        using var cts = new CancellationTokenSource();
        _reranker.Score = _ => { cts.Cancel(); return 10f; };

        var error = Assert.Throws<OperationCanceledException>(() =>
            _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4, null, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(1, _reranker.Calls);
    }

    [Fact]
    public async Task Provider_cancellation_does_not_cancel_the_caller_and_falls_back()
    {
        await Seed();
        _reranker.IsAvailable = false;
        var baseline = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList();
        _reranker.IsAvailable = true;
        _reranker.Score = _ => throw new OperationCanceledException("Provider stopped independently.");

        Assert.Equal(baseline, _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList());
        Assert.Equal(1, _reranker.Calls);
    }

    [Fact]
    public async Task Gaming_marker_falls_back_without_scoring()
    {
        await Seed();
        _reranker.IsAvailable = false;
        var baseline = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList();
        _reranker.IsAvailable = true;

        _index.GamingActive = () => true;
        var gaming = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4);
        Assert.Equal(baseline, gaming.Select(h => h.ChunkId).ToList());
        Assert.Equal(0, _reranker.Calls);
    }

    [Fact]
    public async Task Gaming_activated_during_rerank_does_not_publish_reranked_hits()
    {
        await Seed();
        _reranker.IsAvailable = false;
        var baseline = _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList();
        _reranker.IsAvailable = true;
        bool gaming = false;
        _index.GamingActive = () => gaming;
        _reranker.Score = _ => { gaming = true; return 10f; };

        Assert.Equal(baseline, _index.Search("calibration procedure", KnowledgeSearchMode.Hybrid, 4).Select(h => h.ChunkId).ToList());
        Assert.Equal(1, _reranker.Calls);
    }

    [Fact]
    public async Task Exact_identifier_hit_stays_first_even_when_the_reranker_prefers_a_distractor()
    {
        await Seed();
        File.WriteAllText(Path.Combine(_docs, "code.txt"), "Part ZX-7731 needs a torque of 85 Nm.");
        await _index.IndexFolderAsync("s1", _docs, null, null, default);

        foreach (KnowledgeSearchMode mode in new[] { KnowledgeSearchMode.Auto, KnowledgeSearchMode.Hybrid })
        {
            var hits = _index.Search("ZX-7731 calibration procedure", mode, 4);
            Assert.Equal("code.txt", hits[0].FileName);
        }
    }

    [Fact]
    public void Candidate_count_is_max_k_times_four_or_24_capped_at_48()
    {
        Assert.Equal(24, KnowledgeIndex.RerankCandidateCount(3));
        Assert.Equal(40, KnowledgeIndex.RerankCandidateCount(10));
        Assert.Equal(48, KnowledgeIndex.RerankCandidateCount(40));
    }
}
