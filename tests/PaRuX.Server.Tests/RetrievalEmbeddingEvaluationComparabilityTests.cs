using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalEmbeddingEvaluationComparabilityTests
{
    private static readonly RetrievalEmbeddingIdentity Identity =
        new("fixture", "fixture", "v1", 2);
    private static readonly RagEvaluationCorpus Corpus = new(
        Enumerable.Range(1, 17)
            .Select(i => new RagEvaluationChunk($"chunk-{i}", $"doc-{i}", $"source-{i}.txt", $"content-{i}"))
            .ToArray(), 17, false);
    private static readonly IReadOnlyList<RetrievalEvalCase> Cases = Enumerable.Range(1, 8)
        .Select(i => new RetrievalEvalCase($"case-{i}", $"query-{i}",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["doc-1"] = 1 }))
        .ToArray();

    [Fact]
    public async Task Baseline_with_one_missing_chunk_cannot_score_a_different_corpus()
    {
        int calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Evaluate(true, (texts, _) =>
        {
            calls++;
            return Answer(texts.Select(text => text == "content-17" ? null : Unit()));
        }));
        Assert.Contains("every chunk", error.Message);
        Assert.Equal(1, calls); // Labeled query inference not needed for a broken baseline.
    }

    [Fact]
    public async Task Partial_candidate_metrics_are_informative_but_cannot_admit_promotion()
    {
        var metrics = await Evaluate(false,
            (texts, _) => Answer(texts.Select(text => text == "content-17" ? null : Unit())));
        Assert.Equal(8, metrics.Metrics.Cases);
        Assert.Equal(16, metrics.Vectors.Count);
        var decision = RetrievalEmbeddingProviderEvalOrchestrator.EnforcePreStageReadiness(
            new(true, 5, "fixture win"), Corpus, metrics.Vectors.Count);
        Assert.False(decision.Promote);
        Assert.Contains("16/17", decision.Reason);
    }

    [Theory]
    [InlineData(true, "missing")]
    [InlineData(true, "nonfinite")]
    [InlineData(false, "too-many")]
    [InlineData(false, "wrong-shape")]
    [InlineData(false, "zero")]
    public async Task Last_labeled_query_must_be_observed_and_cannot_be_scored_as_a_miss(bool baseline, string invalid)
    {
        int queries = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Evaluate(baseline, (texts, _) =>
        {
            if (texts.Count != 1 || ++queries != Cases.Count) return Answer(texts.Select(_ => Unit()));
            return Answer(invalid switch
            {
                "missing" => [null],
                "nonfinite" => [new[] { float.NaN, 1f }],
                "too-many" => [Unit(), Unit()],
                "wrong-shape" => [new[] { 1f }],
                _ => [new[] { 0f, 0f }]
            });
        }));
        Assert.Contains("valid vector for a labeled query", error.Message);
        Assert.DoesNotContain("query-8", error.Message);
        Assert.Equal(8, queries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Valid_full_cohort_still_scores_every_case(bool baseline)
    {
        var result = await Evaluate(baseline, (texts, _) => Answer(texts.Select(_ => Unit())));
        Assert.Equal(17, result.Vectors.Count);
        Assert.Equal(8, result.Metrics.Cases);
        Assert.Equal(1d, result.Metrics.RecallAtK);
    }

    [Fact]
    public async Task Cancellation_before_an_invalid_late_query_result_is_still_cancellation()
    {
        using var lifetime = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Evaluate(true, (texts, _) =>
        {
            if (texts.Count != 1 || texts[0] != "query-8") return Answer(texts.Select(_ => Unit()));
            lifetime.Cancel();
            return Answer([null]);
        }, lifetime.Token));
    }

    private static Task<RetrievalEmbeddingProviderEvalOrchestrator.ProviderEvaluation> Evaluate(bool baseline,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<float[]?>>> embed,
        CancellationToken ct = default) =>
        RetrievalEmbeddingProviderEvalOrchestrator.EvaluateProviderAsync(Identity.StableKey, Identity,
            embed, Corpus, Cases, topK: 1, estimatedResidentBytes: 0, requireCompleteCorpus: baseline, ct);

    private static Task<IReadOnlyList<float[]?>> Answer(IEnumerable<float[]?> vectors) =>
        Task.FromResult<IReadOnlyList<float[]?>>(vectors.ToArray());

    private static float[] Unit() => [1f, 0f];
}
