using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetrievalEvaluationServiceTests
{
    [Fact]
    public void Metrics_compute_recall_mrr_and_ndcg_from_external_ground_truth()
    {
        var service = new RetrievalEvaluationService();
        var cases = new[]
        {
            new RetrievalEvalCase("q1", "query", new Dictionary<string, int> { ["a"] = 3, ["b"] = 1 })
        };

        RetrievalEvalMetrics metrics = service.Evaluate(
            "profile",
            cases,
            (_, _) => new[] { "a", "x", "b" },
            topK: 3);

        Assert.Equal(1, metrics.RecallAtK, 6);
        Assert.Equal(1, metrics.MeanReciprocalRank, 6);
        Assert.True(metrics.NdcgAtK > .9);
    }

    [Fact]
    public void Faster_candidate_is_rejected_when_recall_regresses()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalMetrics baseline = Metrics("base", recall: .98, ndcg: .90, mrr: .92, p95: 20);
        RetrievalEvalMetrics candidate = Metrics("candidate", recall: .95, ndcg: .93, mrr: .94, p95: 5);

        RetrievalPromotionDecision decision = service.Compare(baseline, candidate);

        Assert.False(decision.Promote);
        Assert.Contains("Recall", decision.Reason, StringComparison.OrdinalIgnoreCase);
        // Regression pin: a guardrail rejection previously set ImprovementPercent to
        // double.NegativeInfinity, a sentinel System.Text.Json cannot serialize. Every guardrail
        // rejection (the common case for a candidate that does not clear promotion) then crashed
        // the /api/v1/rag/performance/provider-race/* endpoints with an unhandled 500 - found only
        // by actually running a real provider race against a real corpus, not by this test suite,
        // because nothing here asserted on ImprovementPercent when rejected.
        Assert.Null(decision.ImprovementPercent);
    }

    /// <summary>The exact failure mode this session hit live: a real Qwen3 embedding candidate
    /// evaluated against a real 48-document corpus was correctly rejected on a p95 latency
    /// regression, and the endpoint crashed serializing the result rather than returning the
    /// rejection. Guards against any future field on this DTO reintroducing an
    /// System.Text.Json-incompatible sentinel (infinity/NaN) on a rejection path.</summary>
    [Fact]
    public void A_rejected_decision_serializes_to_json_without_throwing()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalMetrics baseline = Metrics("base", recall: .667, ndcg: .731, mrr: .986, p95: 4.5);
        RetrievalEvalMetrics candidate = Metrics("candidate", recall: .681, ndcg: .742, mrr: .981, p95: 33.4);

        RetrievalPromotionDecision decision = service.Compare(baseline, candidate);

        Assert.False(decision.Promote);
        string json = JsonSerializer.Serialize(decision);
        Assert.Contains("\"improvementPercent\":null", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Quality_gain_can_win_with_equal_latency()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalMetrics baseline = Metrics("base", recall: .90, ndcg: .82, mrr: .80, p95: 20);
        RetrievalEvalMetrics candidate = Metrics("candidate", recall: .96, ndcg: .90, mrr: .88, p95: 20);

        RetrievalPromotionDecision decision = service.Compare(baseline, candidate);

        Assert.True(decision.Promote, decision.Reason);
    }

    [Fact]
    public void Non_comparable_case_counts_fail_closed()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalMetrics baseline = Metrics("base", .9, .9, .9, 10);
        RetrievalEvalMetrics candidate = Metrics("candidate", .95, .95, .95, 5) with { Cases = 9 };

        RetrievalPromotionDecision decision = service.Compare(baseline, candidate);

        Assert.False(decision.Promote);
        Assert.Contains("not comparable", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Null(decision.ImprovementPercent);
    }

    [Fact]
    public void Repeated_documents_use_rank_slots_but_can_only_earn_retrieval_credit_once()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalCase[] cases = [new("query", "workshop map", new Dictionary<string, int> { ["doc"] = 2 })];
        var metrics = service.Evaluate("fixture", cases, (_, _) => ["doc", "doc", "doc"], topK: 3);
        Assert.Equal(1, metrics.RecallAtK, 12);
        Assert.Equal(1, metrics.NdcgAtK, 12);
        Assert.Equal(1, metrics.MeanReciprocalRank, 12);
    }

    [Fact]
    public void Empty_positions_do_not_advance_a_later_result_or_pull_one_past_top_k()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalCase[] cases = [new("query", "workshop map", new Dictionary<string, int> { ["doc"] = 2 })];
        var ranked = service.Evaluate("fixture", cases, (_, _) => [" ", "doc"], topK: 2);
        Assert.Equal(.5, ranked.MeanReciprocalRank, 12);
        Assert.Equal(1 / Math.Log2(3), ranked.NdcgAtK, 12);
        var beyond = service.Evaluate("fixture", cases, (_, _) => [" ", "doc"], topK: 1);
        Assert.Equal(0, beyond.RecallAtK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_buffer_reuse_cannot_replace_a_previous_queries_ranking(bool asyncScoring)
    {
        var service = new RetrievalEvaluationService();
        string[] buffer = new string[1];
        RetrievalEvalCase[] cases =
        [
            new("first", "first query", new Dictionary<string, int> { ["first query"] = 2 }),
            new("last", "last query", new Dictionary<string, int> { ["last query"] = 2 })
        ];

        IReadOnlyList<string> Retrieve(string query)
        {
            buffer[0] = query;
            return buffer;
        }
        var metrics = asyncScoring
            ? await service.EvaluateAsync("fixture", cases, (string query, int _, CancellationToken _) =>
                Task.FromResult(Retrieve(query)), 1, 0, default)
            : service.Evaluate("fixture", cases, (query, _) => Retrieve(query), 1);
        Assert.Equal(1, metrics.RecallAtK, 12);
    }

    [Fact]
    public void Ground_truth_is_ordinal_and_cannot_be_replaced_while_a_race_is_scored()
    {
        var service = new RetrievalEvaluationService();
        var mutable = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["Doc"] = 2, [" "] = 10 };
        RetrievalEvalCase[] cases = [new("query", "workshop map", mutable)];
        var exact = service.Evaluate("fixture", cases, (_, _) =>
        {
            mutable.Remove("Doc");
            mutable["Substitution"] = 2;
            return ["Doc"];
        }, topK: 1);
        Assert.Equal(1, exact.RecallAtK, 12);
        Assert.Equal(1, exact.NdcgAtK, 12);

        var wrongCase = service.Evaluate("fixture", cases, (_, _) => ["substitution"], topK: 1);
        Assert.Equal(0, wrongCase.RecallAtK);
        Assert.Equal(0, wrongCase.NdcgAtK);
    }

    [Fact]
    public void Huge_integer_relevance_grades_still_produce_finite_normalized_serializable_scores()
    {
        var service = new RetrievalEvaluationService();
        RetrievalEvalCase[] cases =
        [
            new("query", "workshop map", new Dictionary<string, int>
                { ["best"] = int.MaxValue, ["next"] = int.MaxValue - 1 })
        ];
        var metrics = service.Evaluate("fixture", cases, (_, _) => ["next", "best"], topK: 2);
        double discount = Math.Log2(3);
        Assert.Equal((.5 + 1 / discount) / (1 + .5 / discount), metrics.NdcgAtK, 12);
        Assert.Equal(1, metrics.RecallAtK, 12);
        Assert.NotEmpty(JsonSerializer.Serialize(metrics));
    }

    [Theory]
    [InlineData("recall")]
    [InlineData("ndcg")]
    [InlineData("mrr")]
    [InlineData("latency")]
    [InlineData("median")]
    [InlineData("memory")]
    public void Invalid_external_measurements_cannot_credit_a_candidate_or_be_a_reference(string field)
    {
        var service = new RetrievalEvaluationService();
        var baseline = Metrics("baseline", .7, .7, .7, 25);
        var valid = Metrics("candidate", .9, .9, .9, 15);
        var invalid = field switch
        {
            "recall" => valid with { RecallAtK = 1.1 },
            "ndcg" => valid with { NdcgAtK = double.NaN },
            "mrr" => valid with { MeanReciprocalRank = double.PositiveInfinity },
            "latency" => valid with { P95LatencyMilliseconds = -1 },
            "median" => valid with { MedianLatencyMilliseconds = 99 },
            _ => valid with { EstimatedResidentBytes = -1 }
        };
        foreach (var decision in new[] { service.Compare(baseline, invalid), service.Compare(invalid, valid) })
        {
            Assert.False(decision.Promote);
            Assert.Null(decision.ImprovementPercent);
            Assert.Contains("invalid", decision.Reason, StringComparison.OrdinalIgnoreCase);
            Assert.NotEmpty(JsonSerializer.Serialize(decision));
        }
        Assert.True(service.Compare(baseline, valid).Promote);
    }

    private static RetrievalEvalMetrics Metrics(
        string id, double recall, double ndcg, double mrr, double p95) =>
        new(
            Cases: 10,
            TopK: 10,
            RecallAtK: recall,
            MeanReciprocalRank: mrr,
            NdcgAtK: ndcg,
            MedianLatencyMilliseconds: p95 * .6,
            P95LatencyMilliseconds: p95,
            EstimatedResidentBytes: 1024,
            ProfileId: id);
}
