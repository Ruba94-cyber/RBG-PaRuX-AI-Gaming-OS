using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateUtilityComparisonEvaluatorTests
{
    [Theory]
    [InlineData("quality", "challenger")]
    [InlineData("quality", "incumbent")]
    [InlineData("quality", "both")]
    [InlineData("performance", "challenger")]
    [InlineData("performance", "incumbent")]
    [InlineData("performance", "both")]
    public void Incomplete_evidence_identifies_only_the_affected_comparison_side(string stage, string affected)
    {
        CandidateUtilityComparisonSubject Missing(CandidateUtilityComparisonSubject item) => stage == "quality"
            ? item with { Quality = item.Quality with { AttemptCount = 1, MeetsMinimumRunCount = false } }
            : item with { PerformanceAccountingComplete = false };
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 100);
        CandidateUtilityComparisonSubject incumbent = Subject(Identity("reference"), 10000, 100);
        if (affected is "challenger" or "both") candidate = Missing(candidate);
        if (affected is "incumbent" or "both") incumbent = Missing(incumbent);
        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, incumbent);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Null(result.DecodeSpeed);
        Assert.Equal(stage == "quality" ? "quality_insufficient_runs" : "performance_evidence_incomplete_or_incomparable",
            result.ReasonCode);
        Assert.Equal(new CandidateComparisonEvidenceRecovery(affected,
            stage == "quality" ? "fresh_quality_runs" : "completed_performance"), result.EvidenceRecovery);
    }

    [Theory]
    [InlineData("challenger", "accounting")]
    [InlineData("incumbent", "accounting")]
    [InlineData("challenger", "environment")]
    [InlineData("incumbent", "environment")]
    public void Missing_runs_do_not_mask_the_other_sides_quality_refusal(string insufficient, string refusal)
    {
        var challenger = Subject(Identity("candidate"), 10000, 100);
        var incumbent = Subject(Identity("reference"), 10000, 100);
        CandidateUtilityComparisonSubject Missing(CandidateUtilityComparisonSubject item) =>
            item with { Quality = item.Quality with { AttemptCount = 1, MeetsMinimumRunCount = false } };
        CandidateUtilityComparisonSubject HardFailure(CandidateUtilityComparisonSubject item) => refusal == "accounting"
            ? item with { Quality = item.Quality with { AccountingComplete = false } }
            : item with { Quality = item.Quality with { Environment = null } };
        bool challengerInsufficient = insufficient == "challenger";
        var result = CandidateUtilityComparisonEvaluator.Compare(Policy(),
            challengerInsufficient ? Missing(challenger) : HardFailure(challenger),
            challengerInsufficient ? HardFailure(incumbent) : Missing(incumbent));

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal(refusal == "accounting" ? "quality_accounting_incomplete" : "quality_environment_mismatch",
            result.ReasonCode);
        Assert.Null(result.EvidenceRecovery);
        Assert.Null(result.DecodeSpeed);
    }

    [Theory]
    [InlineData(80, 128, 1, 20, true)]
    [InlineData(80, 128, 20, 20, true)]
    [InlineData(64, 128, 20, 20, false)]
    [InlineData(63, 128, 20, 20, false)]
    [InlineData(0, 128, 0, 128, false)]
    [InlineData(1, 128, 0, 128, true)]
    [InlineData(80, -1, 1, 20, false)]
    [InlineData(80, 128, -1, 20, false)]
    [InlineData(2_000_000_000, int.MaxValue, 2_000_000_000, 1_000_000_000, true)]
    public void Missing_whole_prompt_still_reveals_disjoint_reuse_ranges(
        int knownReuse, int whole, int unknownReuse, int unknownTimed, bool differs)
    {
        var known = new CandidatePerformanceEvidence
        {
            Samples = [new()
            {
                CachedPromptTokens = knownReuse,
                WholePromptTokens = whole < 0 ? null : whole,
                PromptTokens = 1
            }]
        };
        var unknown = new CandidatePerformanceEvidence
        {
            Samples = [new()
            {
                CachedPromptTokens = unknownReuse < 0 ? null : unknownReuse,
                PromptTokens = unknownTimed
            }]
        };
        Assert.Equal(differs, CandidateUtilityComparisonEvaluator.CacheConditionsDiffer(known, unknown));
        Assert.Equal(differs, CandidateUtilityComparisonEvaluator.CacheConditionsDiffer(unknown, known));
    }

    [Theory]
    [InlineData(0, 5, false, false, 0, 0)]
    [InlineData(5, 0, false, false, 0, 0)]
    [InlineData(5, 5, true, false, 0, 0)] // Same total reused tokens, but in different repetitions.
    [InlineData(0, 0, false, true, 0, 0)]
    [InlineData(5, 5, false, true, 0, 0)]
    [InlineData(5, null, false, false, 0, 0)]
    [InlineData(null, 5, false, false, 0, 0)]
    [InlineData(0, null, false, false, 0, 0)]
    [InlineData(null, null, false, false, 0, 0)]
    [InlineData(48, 32, false, false, 128, 128)]
    [InlineData(32, 48, false, false, 128, 128)]
    [InlineData(48, 32, false, false, 128, 256)]
    [InlineData(32, 32, false, false, 128, 256)]
    [InlineData(32, 64, false, true, 128, 256)] // Equal observed reuse shares, different tokenizers.
    [InlineData(32, 64, false, false, 128, -1)] // Whole count absent: no exact fraction.
    [InlineData(0, 32, false, false, -1, -1)] // Known zero vs positive still needs no denominator.
    public void Persisted_cache_receipts_refuse_known_different_reuse_conditions_in_a_matched_repetition(
        int? challengerReuse, int? referenceReuse, bool differentRepetition, bool comparable,
        int challengerWhole, int referenceWhole)
    {
        CandidateUtilityComparisonSubject challenger = Subject(Identity("candidate"), 10000, 300);
        CandidateUtilityComparisonSubject incumbent = Subject(Identity("reference"), 10000, 500);
        Ttft(challenger.Performance!, 50);
        Ttft(incumbent.Performance!, 100);
        Decode(challenger.Performance!, 30);
        Decode(incumbent.Performance!, 60);
        static void SetCache(CandidatePerformanceSample sample, int? cached, int whole = 0)
        {
            sample.CachedPromptTokens = cached;
            sample.WholePromptTokens = whole > 0 ? whole
                : whole < 0 || cached is null ? null : sample.PromptTokens + cached.Value;
        }

        int incumbentIndex = differentRepetition ? 2 : 1;
        SetCache(challenger.Performance!.Samples[1], challengerReuse, challengerWhole);
        SetCache(incumbent.Performance!.Samples[incumbentIndex], referenceReuse, referenceWhole);
        if (differentRepetition)
        {
            SetCache(challenger.Performance.Samples[2], 0);
            SetCache(incumbent.Performance.Samples[1], 0);
        }

        string folder = Directory.CreateTempSubdirectory("parux-cache-parity-").FullName;
        try
        {
            var store = new CandidateEvidenceStore(folder);
            store.AddPerformance(challenger.Performance);
            store.AddPerformance(incumbent.Performance);
            CandidateEvidenceLedger ledger = store.Load();
            challenger = challenger with { Performance = ledger.Performance.Single(row => row.Identity.CandidateKey == challenger.Identity.CandidateKey) };
            incumbent = incumbent with { Performance = ledger.Performance.Single(row => row.Identity.CandidateKey == incumbent.Identity.CandidateKey) };
            Assert.Equal(challengerReuse, challenger.Performance!.Samples[1].CachedPromptTokens);
            Assert.Equal(referenceReuse, incumbent.Performance!.Samples[incumbentIndex].CachedPromptTokens);
            if (challengerWhole != 0)
                Assert.Equal(challengerWhole < 0 ? (int?)null : challengerWhole, challenger.Performance.Samples[1].WholePromptTokens);
            if (referenceWhole != 0)
                Assert.Equal(referenceWhole < 0 ? (int?)null : referenceWhole, incumbent.Performance.Samples[incumbentIndex].WholePromptTokens);
            var observed = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
            string reason = comparable ? "candidate_meets_reference_margin"
                : challengerReuse is null || referenceReuse is null || (challengerWhole < 0 || referenceWhole < 0)
                    && challengerReuse > 0 && referenceReuse > 0
                    ? "performance_cache_conditions_unverified" : "performance_cache_conditions_differ";
            foreach (DateTimeOffset? observation in new DateTimeOffset?[] { observed, null })
            {
                CandidateUtilityComparisonResult comparison = CandidateUtilityComparisonEvaluator.Compare(
                    Policy(), challenger, incumbent, observation);
                Assert.Equal(comparable ? CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
                    : CandidateUtilityComparisonDisposition.NoWinner, comparison.Disposition);
                Assert.Equal(reason,
                    comparison.ReasonCode);
                Assert.Equal(comparable && observation.HasValue, comparison.DecodeSpeed is not null);
                Assert.Null(comparison.EvidenceRecovery);
                if (!comparable)
                {
                    var shortlist = CandidateMeasuredShortlistResult.RefuseWithoutDecode(comparison, challenger.Identity.CandidateKey);
                    Assert.Equal(reason, shortlist.ReasonCode);
                    Assert.Empty(shortlist.Items);
                    Assert.Null(shortlist.ReviewCandidateKey);
                }
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void BothCompletionAndTtftMarginsMustPass()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 427.5);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Completion(candidate.Performance!, 427.5);
        Completion(reference.Performance!, 450);
        Ttft(candidate.Performance!, 90);
        Ttft(reference.Performance!, 100);
        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);

        Assert.Equal("candidate_meets_reference_margin", result.ReasonCode);
        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
    }

    [Theory]
    [InlineData(427.5, true)]
    [InlineData(427.51, false)]
    public void CompletionLatencyUsesAnExactLowerIsBetterBoundary(double candidateMilliseconds, bool expectedWinner)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, candidateMilliseconds);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Completion(candidate.Performance!, candidateMilliseconds);
        Completion(reference.Performance!, 450);
        Ttft(candidate.Performance!, 90);
        Ttft(reference.Performance!, 100);
        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);

        Assert.Equal(expectedWinner ? "candidate_meets_reference_margin" : "candidate_does_not_meet_reference_margin",
            result.ReasonCode);
        Assert.Equal(expectedWinner, result.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin);
    }

    [Theory]
    [InlineData(90, true)]
    [InlineData(95.01, false)]
    public void TtftLatencyUsesAnExactLowerIsBetterBoundary(double candidateTtft, bool expectedWinner)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 427.5);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Completion(candidate.Performance!, 427.5); Completion(reference.Performance!, 450);
        Ttft(candidate.Performance!, candidateTtft); Ttft(reference.Performance!, 100);
        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);
        Assert.Equal(expectedWinner, result.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin);
    }

    [Theory]
    [InlineData(true, 91.2, true)]
    [InlineData(true, 91.20001, false)]
    [InlineData(false, 91.2, true)]
    [InlineData(false, 91.20001, false)]
    public void UnevenRepetitionsCompareTotalsWithoutRoundingAnExactMargin(
        bool completionMargin, double lastChallengerSample, bool expectedWinner)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 200);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 300);
        CandidatePerformanceEvidence challenger = candidate.Performance!;
        CandidatePerformanceEvidence incumbent = reference.Performance!;
        Ttft(challenger, completionMargin ? 10 : 80);
        Ttft(incumbent, completionMargin ? 20 : 100);

        double[] challengerSamples = [44.65, 24.7, lastChallengerSample];
        double[] incumbentSamples = [47, 26, 96];
        for (int i = 0; i < challengerSamples.Length; i++)
        {
            if (completionMargin)
            {
                challenger.Samples[i].CompletionMilliseconds = challengerSamples[i];
                incumbent.Samples[i].CompletionMilliseconds = incumbentSamples[i];
            }
            else
            {
                challenger.Samples[i].TimeToFirstTokenMilliseconds = challengerSamples[i];
                incumbent.Samples[i].TimeToFirstTokenMilliseconds = incumbentSamples[i];
            }
        }
        foreach (CandidatePerformanceEvidence evidence in new[] { challenger, incumbent })
        {
            if (completionMargin)
                evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId)
                    .Value = evidence.Samples.Average(sample => sample.CompletionMilliseconds);
            else
                evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId)
                    .Value = evidence.Samples.Average(sample => sample.TimeToFirstTokenMilliseconds);
        }

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);
        Assert.Equal(expectedWinner ? "candidate_meets_reference_margin" : "candidate_does_not_meet_reference_margin",
            result.ReasonCode);
    }

    [Fact]
    public void ExactFirstTokenMarginRejectsAnOverageHiddenByFloatingPointAveraging()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 200);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 300);
        CandidatePerformanceEvidence challenger = candidate.Performance!;
        CandidatePerformanceEvidence incumbent = reference.Performance!;
        double[] challengerTtft = [Math.BitIncrement(24.7), 25.65, 28.5];
        double[] incumbentTtft = [26, 27, 30];
        for (int i = 0; i < challengerTtft.Length; i++)
        {
            challenger.Samples[i].TimeToFirstTokenMilliseconds = challengerTtft[i];
            incumbent.Samples[i].TimeToFirstTokenMilliseconds = incumbentTtft[i];
        }
        foreach (CandidatePerformanceEvidence evidence in new[] { challenger, incumbent })
            evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId)
                .Value = evidence.Samples.Average(sample => sample.TimeToFirstTokenMilliseconds);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);
        Assert.Equal("candidate_does_not_meet_reference_margin", result.ReasonCode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Tiny_repetitions_still_count_at_an_exact_policy_margin(bool completion, bool actuallyMeets)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 950);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 1000);

        foreach (var (subject, major, minor) in new[]
        {
            (candidate, 950d, actuallyMeets ? 1e-27 : 2e-27),
            (reference, 1000d, 2e-27),
        })
        {
            CandidatePerformanceEvidence evidence = subject.Performance!;
            for (int i = 0; i < evidence.Samples.Count; i++)
            {
                double sample = i == 0 ? major : minor;
                if (completion)
                {
                    evidence.Samples[i].CompletionMilliseconds = sample;
                    evidence.Samples[i].TimeToFirstTokenMilliseconds = minor / (subject == candidate ? 10 : 2);
                }
                else evidence.Samples[i].TimeToFirstTokenMilliseconds = sample;
            }
            evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId)
                .Value = evidence.Samples.Average(sample => sample.TimeToFirstTokenMilliseconds);
            evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId)
                .Value = evidence.Samples.Average(sample => sample.CompletionMilliseconds);
        }

        Assert.Equal(actuallyMeets ? "candidate_meets_reference_margin" : "candidate_does_not_meet_reference_margin",
            CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference).ReasonCode);
    }

    [Fact]
    public void EqualMetricsBelowExactDecimalRangeCannotProduceAFalseMarginWin()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 1e-30);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 1e-30);
        Ttft(candidate.Performance!, 1e-30);
        Ttft(reference.Performance!, 1e-30);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("performance_metric_invalid_or_out_of_range", result.ReasonCode);
    }

    [Theory]
    [InlineData("quality-accounting", "quality_accounting_incomplete")]
    [InlineData("quality-scope", "quality_policy_scope_mismatch")]
    [InlineData("performance-accounting", "performance_evidence_incomplete_or_incomparable")]
    [InlineData("same-model", "candidate_and_reference_are_not_distinct")]
    public void UnknownIncompleteOrAliasedEvidenceProducesNoWinner(string defect, string reason)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 100);
        CandidateUtilityComparisonSubject referenceCandidate = Subject(Identity("reference"), 10000, 100);
        CandidateUtilityPolicyDefinition policy = Policy();
        switch (defect)
        {
            case "quality-accounting":
                candidate = candidate with { Quality = candidate.Quality with { AccountingComplete = false } };
                break;
            case "quality-scope":
                candidate = candidate with { Quality = candidate.Quality with
                    { QualityPassRateFloorBasisPoints = 9000 } };
                break;
            case "performance-accounting":
                referenceCandidate = referenceCandidate with { PerformanceAccountingComplete = false };
                break;
            case "same-model":
                referenceCandidate = Subject(candidate.Identity, 10000, 100);
                break;
        }

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            policy, candidate, referenceCandidate);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal(reason, result.ReasonCode);
    }

    [Fact]
    public void MissingOrUnsupportedPolicyCannotProduceWinner()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 100);
        CandidateUtilityComparisonSubject referenceCandidate = Subject(Identity("reference"), 10000, 100);

        CandidateUtilityComparisonResult missing = CandidateUtilityComparisonEvaluator.Compare(null,
            candidate, referenceCandidate);
        CandidateUtilityPolicyDefinition unsupported = Policy();
        unsupported.QualityEvidenceProfileSha256 = new string('0', 64);
        CandidateUtilityComparisonResult mismatched = CandidateUtilityComparisonEvaluator.Compare(unsupported,
            candidate, referenceCandidate);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, missing.Disposition);
        Assert.Equal("policy_not_configured", missing.ReasonCode);
        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, mismatched.Disposition);
        Assert.Equal("unsupported_evidence_scope", mismatched.ReasonCode);
    }

    [Fact]
    public void WrongPerformanceWorkloadCannotJoinAChatSmokeComparison()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 105);
        CandidateUtilityComparisonSubject referenceCandidate = Subject(Identity("reference"), 10000, 100);
        candidate.Performance!.WorkloadId = "parux.other.workload";

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, referenceCandidate);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("performance_evidence_incomplete_or_incomparable", result.ReasonCode);
    }

    [Theory]
    [InlineData(true, 300)]
    [InlineData(false, 300)]
    [InlineData(true, 450)]
    [InlineData(false, 450)]
    public void LengthCappedSamplesOnEitherSideAreCensoredAndCannotWin(bool candidateCapped, int candidateCompletion)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, candidateCompletion);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Completion(candidate.Performance!, candidateCompletion); Completion(reference.Performance!, 450);
        Ttft(candidate.Performance!, 50); Ttft(reference.Performance!, 100);
        CandidatePerformanceEvidence capped = (candidateCapped ? candidate : reference).Performance!;
        capped.Samples[1].FinishReason = "length";
        capped.Samples[1].GeneratedTokens = CandidateTextPerformanceWorkload.MaxTokens;
        capped.TokenCount = capped.Samples.Sum(s => (long)s.GeneratedTokens);
        capped.Metrics.Single(m => m.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
            1000d * capped.TokenCount / capped.Samples.Sum(s => s.DecodeMilliseconds);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference, DateTimeOffset.UtcNow);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("completion_latency_censored", result.ReasonCode);
        Assert.Null(result.DecodeSpeed);
        var shortlist = CandidateMeasuredShortlistResult.RefuseWithoutDecode(result, candidate.Identity.CandidateKey);
        Assert.Equal("completion_latency_censored", shortlist.ReasonCode);
        Assert.Empty(shortlist.Items);
    }

    [Fact]
    public void FasterCandidateThatClearsTheFloorButIsLessReliableThanTheIncumbentCannotWin()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 9500, 200);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Ttft(candidate.Performance!, 40);
        Ttft(reference.Performance!, 100);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("candidate_quality_below_incumbent", result.ReasonCode);
    }

    [Theory]
    [InlineData(2, 4, "HigherCandidateMeasuredThroughput")]
    [InlineData(4, 2, "HigherReferenceMeasuredThroughput")]
    [InlineData(2, 2, "EqualMeasuredThroughput")]
    public void DecodeOrderNeverOverridesAnUnmetUtilityMargin(double candidateDecode, double referenceDecode,
        string expectedOrder)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 450);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Decode(candidate.Performance!, candidateDecode);
        Decode(reference.Performance!, referenceDecode);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference, DateTimeOffset.UtcNow);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Equal("candidate_does_not_meet_reference_margin", result.ReasonCode);
        Assert.Equal(expectedOrder, Assert.IsType<CandidateDecodeSpeedComparison>(result.DecodeSpeed).Order);
    }

    [Theory]
    [InlineData(427.5, 95, null)]
    [InlineData(427.5, 95.01, "first_token")]
    [InlineData(427.51, 95, "completion")]
    [InlineData(427.51, 95.01, "both")]
    public void CompleteVerifiedPairExplainsExactlyWhichLatencyMarginFailed(double completion, double ttft,
        string? expected)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, completion);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Completion(candidate.Performance!, completion);
        Completion(reference.Performance!, 450);
        Ttft(candidate.Performance!, ttft);
        Ttft(reference.Performance!, 100);
        Decode(candidate.Performance!, 2);
        Decode(reference.Performance!, 4);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference, now);
        var speed = Assert.IsType<CandidateDecodeSpeedComparison>(result.DecodeSpeed);
        Assert.Equal("HigherCandidateMeasuredThroughput", speed.Order);
        Assert.Equal(expected, speed.UnmetLatencyMargin);
        Assert.Equal(expected is null ? CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
            : CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Null(CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference).DecodeSpeed);
    }

    [Theory]
    [InlineData("quality")]
    [InlineData("hardware")]
    [InlineData("runtime")]
    [InlineData("workload")]
    [InlineData("future")]
    public void DecodeOrderIsUnavailableWithoutComparableEvidence(string defect)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"),
            defect == "quality" ? 9500 : 10000, 450);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Decode(candidate.Performance!, 2);
        Decode(reference.Performance!, 4);
        var now = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        if (defect == "hardware") candidate.Performance!.Environment!.HardwareFingerprint = "gpu-2";
        if (defect == "runtime") candidate.Performance!.Environment!.RuntimeFingerprint = "text-vulkan:runtime-v1";
        if (defect == "workload") candidate.Performance!.WorkloadId = "parux.other.workload";
        if (defect == "future") candidate.Performance!.RecordedUtc = now.AddSeconds(1).UtcDateTime;

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference, now);

        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, result.Disposition);
        Assert.Null(result.DecodeSpeed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_future_measurement_cannot_claim_a_latency_win_at_an_explicit_observation(bool challengerFuture)
    {
        var candidate = Subject(Identity("candidate"), 10000, 300);
        var reference = Subject(Identity("reference"), 10000, 450);
        Decode(candidate.Performance!, 2);
        Decode(reference.Performance!, 4);
        Ttft(candidate.Performance!, 50);
        Ttft(reference.Performance!, 100);
        var now = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.FromHours(1));
        var affected = challengerFuture ? candidate.Performance! : reference.Performance!;
        affected.RecordedUtc = now.AddTicks(1).UtcDateTime;

        var refusal = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference, now);
        Assert.Equal(CandidateUtilityComparisonDisposition.NoWinner, refusal.Disposition);
        Assert.Equal("measurement_time_inconsistent", refusal.ReasonCode);
        Assert.Null(refusal.DecodeSpeed);

        affected.RecordedUtc = now.UtcDateTime;
        var exact = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference, now);
        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, exact.Disposition);
        Assert.NotNull(exact.DecodeSpeed);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Tolerated_stored_latency_drift_cannot_move_a_policy_boundary(bool completion, bool actuallyMeetsMargin)
    {
        const double drift = 0.00000001;
        double completionMs = 427.5 + (completion && !actuallyMeetsMargin ? drift : 0);
        double ttftMs = 95 + (!completion && !actuallyMeetsMargin ? drift : 0);
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, completionMs);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Ttft(candidate.Performance!, ttftMs);
        Ttft(reference.Performance!, 100);

        CandidateMeasuredMetric stored = candidate.Performance!.Metrics.Single(metric =>
            metric.Name == (completion ? CandidatePerformanceMetric.CompletionMillisecondsId
                : CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId));
        stored.Value = (completion ? 427.5 : 95) + (actuallyMeetsMargin ? drift : 0);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(Policy(), candidate, reference);
        Assert.Equal(actuallyMeetsMargin ? "candidate_meets_reference_margin" : "candidate_does_not_meet_reference_margin",
            result.ReasonCode);
    }

    [Fact]
    public void Tolerated_stored_throughput_drift_cannot_break_an_exact_tie()
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 450);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Decode(candidate.Performance!, 2);
        Decode(reference.Performance!, 2);
        CandidateMeasuredMetric stored = candidate.Performance!.Metrics.Single(metric =>
            metric.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId);
        stored.Value *= 1 + 1e-10;

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference, DateTimeOffset.UtcNow);
        CandidateDecodeSpeedComparison speed = Assert.IsType<CandidateDecodeSpeedComparison>(result.DecodeSpeed);
        Assert.Equal("EqualMeasuredThroughput", speed.Order);
        Assert.Equal(speed.ReferenceTokensPerSecond, speed.CandidateTokensPerSecond);
    }

    [Theory]
    [InlineData(0.1, "EqualMeasuredThroughput")]
    [InlineData(0.100001, "HigherCandidateMeasuredThroughput")]
    [InlineData(0.099999, "HigherReferenceMeasuredThroughput")]
    public void Repetition_order_cannot_create_a_false_measured_leader(double lastReferenceMs, string expected)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 450);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Timings(candidate.Performance!, [0.1, 0.2, 0.3]);
        Timings(reference.Performance!, [0.3, 0.2, lastReferenceMs]);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference, DateTimeOffset.UtcNow);
        CandidateDecodeSpeedComparison speed = Assert.IsType<CandidateDecodeSpeedComparison>(result.DecodeSpeed);
        Assert.Equal(expected, speed.Order);
        if (expected == "EqualMeasuredThroughput")
            Assert.Equal(speed.ReferenceTokensPerSecond, speed.CandidateTokensPerSecond);
    }

    [Theory]
    [InlineData(100, 1e-30)]
    [InlineData(1e12, 1e-20)]
    public void Unrepresentable_decode_totals_omit_only_the_advisory_rate(double large, double small)
    {
        CandidateUtilityComparisonSubject candidate = Subject(Identity("candidate"), 10000, 400);
        CandidateUtilityComparisonSubject reference = Subject(Identity("reference"), 10000, 450);
        Ttft(candidate.Performance!, 90);
        Ttft(reference.Performance!, 100);
        Timings(candidate.Performance!, [large, small, 200]);
        Decode(reference.Performance!, 100);

        CandidateUtilityComparisonResult result = CandidateUtilityComparisonEvaluator.Compare(
            Policy(), candidate, reference, DateTimeOffset.UtcNow);
        Assert.Equal(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, result.Disposition);
        Assert.Null(result.DecodeSpeed);
        var shortlist = CandidateMeasuredShortlistResult.RefuseWithoutDecode(result, candidate.Identity.CandidateKey);
        Assert.Equal("NoWinner", shortlist.Disposition);
        Assert.Equal("shortlist_decode_measurement_unavailable", shortlist.ReasonCode);
        Assert.Empty(shortlist.Items);
        Assert.Null(shortlist.ReviewCandidateKey);
    }

    [Theory]
    [InlineData("completion_latency_censored", null, null)]
    [InlineData("candidate_does_not_meet_reference_margin", null, null)]
    [InlineData("performance_evidence_incomplete_or_incomparable", "incumbent", null)]
    [InlineData("performance_evidence_incomplete_or_incomparable", "challenger", "reviewed")]
    public void Shortlist_keeps_an_existing_refusal_and_exact_recovery_side(string reason, string? side, string? key)
    {
        var comparison = new CandidateUtilityComparisonResult(CandidateUtilityComparisonDisposition.NoWinner, reason)
        {
            EvidenceRecovery = side is null ? null : new(side, "completed_performance")
        };
        var result = CandidateMeasuredShortlistResult.RefuseWithoutDecode(comparison, "reviewed");
        Assert.Equal("NoWinner", result.Disposition);
        Assert.Equal(reason, result.ReasonCode);
        Assert.Equal(side, result.EvidenceRecovery?.Side);
        Assert.Equal(key, result.EvidenceRecoveryChallengerKey);
        Assert.Empty(result.Items);
    }

    private static void Timings(CandidatePerformanceEvidence evidence, double[] milliseconds)
    {
        Decode(evidence, 1);
        for (int i = 0; i < milliseconds.Length; i++)
            evidence.Samples[i].DecodeMilliseconds = milliseconds[i];
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
            1000d * evidence.TokenCount / evidence.Samples.Sum(sample => sample.DecodeMilliseconds);
    }

    private static void Decode(CandidatePerformanceEvidence evidence, double milliseconds)
    {
        foreach (CandidatePerformanceSample sample in evidence.Samples) sample.DecodeMilliseconds = milliseconds;
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId).Value =
            1000d * evidence.TokenCount / evidence.Samples.Sum(sample => sample.DecodeMilliseconds);
        evidence.RecordedUtc = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
    }

    private static CandidateUtilityComparisonSubject Subject(CandidateEvidenceIdentity identity,
        int reliabilityBasisPoints, double completion)
    {
        CandidateQualityReliabilityCohort quality = new(
            CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
            AttemptCount: 100,
            SuccessfulRunCount: reliabilityBasisPoints * 100 / 10000,
            ReliabilityBasisPoints: reliabilityBasisPoints,
            AccountingComplete: true,
            MeetsMinimumRunCount: true,
            Identity: identity,
            Environment: CandidateEvidenceServiceTests.Environment(),
            QualityPassRateFloorBasisPoints: 9500);
        CandidatePerformanceEvidence performance = CandidateEvidenceServiceTests.Performance(identity);
        Completion(performance, completion);
        return new(identity, quality, performance, PerformanceAccountingComplete: true);
    }

    private static CandidatePerformanceEvidence Completion(CandidatePerformanceEvidence evidence, double value)
    {
        foreach (CandidatePerformanceSample sample in evidence.Samples)
            sample.CompletionMilliseconds = value;
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.CompletionMillisecondsId)
            .Value = evidence.Samples.Average(sample => sample.CompletionMilliseconds);
        return evidence;
    }

    private static CandidatePerformanceEvidence Ttft(CandidatePerformanceEvidence evidence, double value)
    {
        foreach (CandidatePerformanceSample sample in evidence.Samples) sample.TimeToFirstTokenMilliseconds = value;
        evidence.Metrics.Single(metric => metric.Name == CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId)
            .Value = value;
        return evidence;
    }

    private static CandidateUtilityPolicyDefinition Policy() => new()
    {
        PolicyId = "parux.utility.chat-smoke.fast.test",
        Capability = CandidateEvaluationScope.ChatInstructionFollowingCapability,
        QualitySuiteId = CandidateTextQualitySuite.Id,
        QualitySuiteVersion = CandidateTextQualitySuite.Version,
        QualityEvidenceProfileId = CandidateTextQualitySuite.ProfileId,
        QualityEvidenceProfileVersion = CandidateTextQualitySuite.ProfileVersion,
        QualityEvidenceProfileSha256 = CandidateTextQualitySuite.ProfileSha256,
        PerformanceWorkloadId = CandidateTextPerformanceWorkload.Id,
        PerformanceWorkloadVersion = CandidateTextPerformanceWorkload.Version,
        HardwareFingerprint = "gpu-1",
        RuntimeFingerprint = "text-cuda:runtime-v1",
        BinaryFingerprint = "binary-sha",
        ConfigurationFingerprint = CandidateEvidenceServiceTests.ActualLaunchConfiguration,
        MinimumQualityPassRateBasisPoints = 9500,
        MinimumQualityReliabilityBasisPoints = 9500,
        QualityReliabilityEstimatorId = CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
        MinimumQualityRunCount = 3,
        PerformanceMetricId = CandidatePerformanceMetric.CompletionMillisecondsId,
        PerformanceMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
        HigherPerformanceMetricIsBetter = false,
        MinimumUtilityMarginBasisPoints = null,
        MinimumCompletionLatencyMarginBasisPoints = 500,
        TimeToFirstTokenMetricId = CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId,
        TimeToFirstTokenMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
        MinimumTimeToFirstTokenMarginBasisPoints = 500
    };

    private static CandidateEvidenceIdentity Identity(string name)
    {
        const string revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string repoId = "org/" + name;
        string repoFilePath = "weights/" + name + ".gguf";
        string managedFileName = name + ".gguf";
        return new CandidateEvidenceIdentity
        {
            Provider = ModelDiscoveryIdentity.Provider,
            CandidateKey = ModelDiscoveryIdentity.Key(repoId, revision, repoFilePath),
            RepoId = repoId,
            Revision = revision,
            RepoFilePath = repoFilePath,
            PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repoId, revision, repoFilePath),
            ManagedFileName = managedFileName,
            SizeBytes = 1024,
            LocalSha256 = name == "candidate" ? new string('b', 64) : new string('c', 64)
        };
    }
}
