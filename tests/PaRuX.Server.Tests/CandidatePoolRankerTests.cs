using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePoolRankerTests
{
    private static CandidateEvidenceDto Candidate(
        string fileName,
        double? benchmark = null,
        double? capability = null,
        double? intelligence = null,
        double? parameterBillions = null,
        long sizeBytes = 1_000_000_000,
        bool? hardwareCompatible = true,
        bool isCurrentlyLoaded = false,
        bool isCurrentAssignment = false) => new()
    {
        FilePath = "/models/" + fileName,
        FileName = fileName,
        IsCurrentAssignment = isCurrentAssignment,
        IsCurrentlyLoaded = isCurrentlyLoaded,
        BenchmarkTokensPerSecond = benchmark,
        CapabilityScore = capability,
        IntelligenceScore = intelligence ?? capability,
        ParameterBillions = parameterBillions,
        IntelligenceEvidence = capability.HasValue ? "measured-capability" : intelligence.HasValue ? "scale-prior-unmeasured" : "unmeasured",
        SizeBytes = sizeBytes,
        HardwareCompatible = hardwareCompatible
    };

    [Theory]
    [InlineData("Explain step\nby  step.", "Explain step by step.")]
    [InlineData("Rispondi passo\tpasso.", "Rispondi passo passo.")]
    [InlineData("Explain the root\u00a0cause.", "Explain the root cause.")]
    [InlineData("Dammi una risposta\r\nbreve.", "Dammi una risposta breve.")]
    public void Natural_whitespace_keeps_the_same_task_demand_as_single_spaces(string wrapped, string plain)
    {
        Assert.Equal(CandidatePoolRanker.EstimateTaskIntelligenceDemand(plain),
            CandidatePoolRanker.EstimateTaskIntelligenceDemand(wrapped));
    }

    [Theory]
    [InlineData("upstep\nby step", "step by step")]
    [InlineData("step\nby steps", "step by step")]
    [InlineData("root-cause", "root cause")]
    [InlineData("root\ncauseless", "root cause")]
    public void Phrase_matching_does_not_cross_word_or_punctuation_boundaries(string text, string signal) =>
        Assert.False(CandidatePoolRanker.ContainsTaskSignal(text, signal));

    [Fact]
    public void Wrapped_reasoning_cue_keeps_the_same_quality_floor_as_the_inline_request()
    {
        var fast = Candidate("fast.gguf", benchmark: 100, intelligence: 0.764);
        var stronger = Candidate("strong.gguf", benchmark: 10, intelligence: 1.0);
        CandidateEvidenceDto[] pool = [fast, stronger];

        Assert.Same(fast, CandidatePoolRanker.Rank(pool, RouteMode.Auto, "standard", "Explain the solution."));
        Assert.Same(stronger, CandidatePoolRanker.Rank(pool, RouteMode.Auto, "standard", "Explain the solution step by step."));
        Assert.Same(stronger, CandidatePoolRanker.Rank(pool, RouteMode.Auto, "standard", "Explain the solution step\nby step."));
    }

    [Fact]
    public void Smart_coding_uses_the_largest_bounded_scale_declaration_as_an_unmeasured_prior()
    {
        const string aliased = "model-4B-27B-Q4.gguf";
        const string other = "model-14B-Q4.gguf";
        var aliasedEstimate = ModelIntelligenceEstimator.EstimateFrom(aliased, null);
        var otherEstimate = ModelIntelligenceEstimator.EstimateFrom(other, null);
        var aliasedCandidate = Candidate(aliased, intelligence: aliasedEstimate.Score);
        var otherCandidate = Candidate(other, intelligence: otherEstimate.Score);

        Assert.Equal("scale-prior-unmeasured", aliasedEstimate.Evidence);
        Assert.Same(aliasedCandidate, CandidatePoolRanker.Rank(
            new[] { otherCandidate, aliasedCandidate }, RouteMode.Smart, "coding"));
    }

    [Fact]
    public void Rank_returns_null_for_an_empty_pool()
    {
        Assert.Null(CandidatePoolRanker.Rank(new List<CandidateEvidenceDto>(), RouteMode.Quality));
    }

    [Fact]
    public void Rank_returns_the_only_candidate_regardless_of_mode()
    {
        CandidateEvidenceDto only = Candidate("solo.gguf");
        foreach (string mode in RouteMode.All)
            Assert.Same(only, CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { only }, mode));
    }

    [Fact]
    public void Quality_mode_prefers_the_higher_capability_score()
    {
        CandidateEvidenceDto weak = Candidate("weak.gguf", capability: 0.4, benchmark: 200);
        CandidateEvidenceDto strong = Candidate("strong.gguf", capability: 0.9, benchmark: 50);

        Assert.Equal(strong, CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { weak, strong }, RouteMode.Quality));
    }

    [Fact]
    public void Quality_mode_uses_scale_prior_when_models_are_unprofiled_so_fast_4b_does_not_automatically_beat_27b()
    {
        CandidateEvidenceDto fourB = Candidate("model-4B.gguf", benchmark: 150, intelligence: 0.38, parameterBillions: 4);
        CandidateEvidenceDto twentySevenB = Candidate("model-27B.gguf", benchmark: 35, intelligence: 0.78, parameterBillions: 27);

        Assert.Equal(twentySevenB,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { fourB, twentySevenB }, RouteMode.Quality));
    }

    [Fact]
    public void Performance_mode_prefers_higher_measured_throughput()
    {
        CandidateEvidenceDto slow = Candidate("slow.gguf", benchmark: 12, capability: 0.9);
        CandidateEvidenceDto fast = Candidate("fast.gguf", benchmark: 180, capability: 0.5);

        Assert.Equal(fast, CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { slow, fast }, RouteMode.Performance));
    }

    [Fact]
    public void Performance_without_current_speed_prefers_observed_footprint_within_confirmed_fit()
    {
        var large = Candidate("large.gguf", benchmark: 900, intelligence: 1.0,
            sizeBytes: 9_000_000_000, isCurrentlyLoaded: true, isCurrentAssignment: true);
        large.BenchmarkIsHistorical = true;
        var small = Candidate("small.gguf", intelligence: 0.4, sizeBytes: 3_000_000_000);
        var unreadable = Candidate("unreadable.gguf", intelligence: 0.95, sizeBytes: 0);
        var unknownFit = Candidate("unknown-fit.gguf", benchmark: 150, intelligence: 0.9,
            sizeBytes: 1_000_000_000, hardwareCompatible: null);

        Assert.Same(small, CandidatePoolRanker.Rank(new[] { large, unknownFit, unreadable, small }, RouteMode.Performance));
    }

    [Fact]
    public void Performance_keeps_measured_speed_authoritative_over_observed_size()
    {
        var measured = Candidate("large-measured.gguf", benchmark: 30, sizeBytes: 8_000_000_000);
        var small = Candidate("small.gguf", benchmark: double.NaN, intelligence: 0.99, sizeBytes: 1_000_000_000);

        Assert.Same(measured, CandidatePoolRanker.Rank(new[] { small, measured }, RouteMode.Performance));
    }

    [Fact]
    public void Performance_without_any_observed_footprint_keeps_the_existing_capability_tie_break()
    {
        var weak = Candidate("weak.gguf", intelligence: 0.3, sizeBytes: 0);
        var strong = Candidate("strong.gguf", intelligence: 0.9, sizeBytes: -1);

        Assert.Same(strong, CandidatePoolRanker.Rank(new[] { weak, strong }, RouteMode.Performance));
    }

    [Fact]
    public void Historical_path_averages_and_invalid_values_do_not_win_performance_routing()
    {
        CandidateEvidenceDto historical = Candidate("old.gguf", benchmark: 900, intelligence: 0.99);
        historical.BenchmarkIsHistorical = true;
        CandidateEvidenceDto invalid = Candidate("invalid.gguf", benchmark: double.PositiveInfinity, intelligence: 1.0);
        CandidateEvidenceDto verified = Candidate("verified.gguf", benchmark: 40, intelligence: 0.25);

        Assert.Null(CandidatePoolRanker.RoutingSpeed(historical));
        Assert.Null(CandidatePoolRanker.RoutingSpeed(invalid));
        Assert.Same(verified, CandidatePoolRanker.Rank(new[] { historical, invalid, verified }, RouteMode.Performance));
    }

    [Theory]
    [InlineData(RouteMode.Auto)]
    [InlineData(RouteMode.Smart)]
    [InlineData(RouteMode.Quality)]
    public void Historical_speed_does_not_change_ranking_or_ties(string mode)
    {
        CandidateEvidenceDto historical = Candidate("z-legacy.gguf", benchmark: 500, intelligence: 0.8);
        historical.BenchmarkIsHistorical = true;
        CandidateEvidenceDto sameQuality = Candidate("a-current.gguf", intelligence: 0.8);
        Assert.Same(sameQuality, CandidatePoolRanker.Rank(new[] { historical, sameQuality }, mode));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Performance_uses_throughput_only_inside_a_confirmed_fit_cohort_when_available(bool fittedHasSpeed)
    {
        CandidateEvidenceDto fastUnknown = Candidate("unknown-fast.gguf", benchmark: 400,
            intelligence: 0.99, hardwareCompatible: null);
        CandidateEvidenceDto confirmed = Candidate("confirmed.gguf", benchmark: fittedHasSpeed ? 30 : null,
            intelligence: 0.6, hardwareCompatible: true);
        CandidateEvidenceDto otherConfirmed = Candidate("other-confirmed.gguf",
            benchmark: fittedHasSpeed ? 20 : null, intelligence: 0.5, hardwareCompatible: true);

        Assert.Same(confirmed,
            CandidatePoolRanker.Rank(new[] { fastUnknown, otherConfirmed, confirmed }, RouteMode.Performance));
    }

    [Fact]
    public void Performance_keeps_speed_order_for_an_entirely_unknown_cohort_pending_live_fit()
    {
        CandidateEvidenceDto slow = Candidate("slow.gguf", benchmark: 12, hardwareCompatible: null);
        CandidateEvidenceDto fast = Candidate("fast.gguf", benchmark: 30, hardwareCompatible: null);
        CandidateEvidenceDto refused = Candidate("refused.gguf", benchmark: 120, hardwareCompatible: false);
        Assert.Same(fast, CandidatePoolRanker.Rank(new[] { slow, refused, fast }, RouteMode.Performance));
    }

    [Fact]
    public void Performance_mode_never_picks_a_confirmed_incompatible_candidate_over_a_compatible_one()
    {
        CandidateEvidenceDto fastButIncompatible = Candidate("fast-incompatible.gguf", benchmark: 500, hardwareCompatible: false);
        CandidateEvidenceDto slowerButCompatible = Candidate("slower-compatible.gguf", benchmark: 40, hardwareCompatible: true);

        Assert.Equal(slowerButCompatible,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { fastButIncompatible, slowerButCompatible }, RouteMode.Performance));
    }

    [Theory]
    [InlineData(RouteMode.Auto)]
    [InlineData(RouteMode.Smart)]
    [InlineData(RouteMode.Quality)]
    [InlineData(RouteMode.Performance)]
    [InlineData(RouteMode.LowVram)]
    public void Every_ranked_mode_refuses_incompatible_entries_before_singleton_or_scoring(string mode)
    {
        CandidateEvidenceDto incompatible = Candidate("too-big.gguf", benchmark: 1200, intelligence: 1.0,
            sizeBytes: 100, hardwareCompatible: false);
        CandidateEvidenceDto unmeasured = Candidate("measure-at-load.gguf", benchmark: 12, intelligence: 0.1,
            sizeBytes: 500, hardwareCompatible: null);
        CandidateEvidenceDto confirmed = Candidate("confirmed.gguf", benchmark: 24, intelligence: 0.2,
            sizeBytes: 1000, hardwareCompatible: true);

        Assert.Null(CandidatePoolRanker.Rank(new[] { incompatible }, mode));
        Assert.Same(unmeasured, CandidatePoolRanker.Rank(new[] { incompatible, unmeasured }, mode));
        Assert.Same(confirmed, CandidatePoolRanker.Rank(new[] { incompatible, confirmed }, mode));
    }

    [Fact]
    public void Forwarding_a_fit_pool_preserves_unknown_and_positive_evidence_in_original_order()
    {
        CandidateEvidenceDto refused = Candidate("refused.gguf", hardwareCompatible: false);
        CandidateEvidenceDto unknown = Candidate("unknown.gguf", hardwareCompatible: null);
        CandidateEvidenceDto known = Candidate("known.gguf", hardwareCompatible: true);
        CandidateEvidenceDto[] unchanged = { unknown, known };
        Assert.Same(unchanged, CandidatePoolRanker.ExcludeIncompatible(unchanged));
        Assert.Equal(unchanged, CandidatePoolRanker.ExcludeIncompatible(new[] { unknown, refused, known }));
    }

    [Theory]
    [InlineData(RouteMode.Auto)]
    [InlineData(RouteMode.Smart)]
    public void Weighted_routing_gives_confirmed_fit_credit_over_a_slightly_faster_unobserved_fit(string mode)
    {
        CandidateEvidenceDto unknown = Candidate("a-unobserved.gguf", benchmark: 101, intelligence: 0.8, hardwareCompatible: null);
        CandidateEvidenceDto confirmed = Candidate("z-confirmed.gguf", benchmark: 100, intelligence: 0.8);

        Assert.Same(confirmed, CandidatePoolRanker.Rank(new[] { unknown, confirmed }, mode));
    }

    [Theory]
    [InlineData(RouteMode.Auto)]
    [InlineData(RouteMode.Smart)]
    public void A_clearly_better_unknown_fit_can_still_reach_the_live_loader_gate(string mode)
    {
        CandidateEvidenceDto unknown = Candidate("a-unobserved.gguf", benchmark: 100, intelligence: 0.99, hardwareCompatible: null);
        CandidateEvidenceDto confirmed = Candidate("z-confirmed.gguf", benchmark: 10, intelligence: 0.8);

        Assert.Same(unknown, CandidatePoolRanker.Rank(new[] { confirmed, unknown }, mode));
    }

    [Fact]
    public void Custom_auto_can_explicitly_put_zero_weight_on_confirmed_fit()
    {
        CandidateEvidenceDto unknown = Candidate("a-unobserved.gguf", benchmark: 101, intelligence: 0.8, hardwareCompatible: null);
        CandidateEvidenceDto confirmed = Candidate("z-confirmed.gguf", benchmark: 100, intelligence: 0.8);

        Assert.Same(unknown, CandidatePoolRanker.Rank(new[] { unknown, confirmed }, RouteMode.Auto,
            autoProfile: AutoIntelligenceProfile.Custom, autoTuning: new() { CompatibilityWeight = 0 }));
    }

    [Fact]
    public void LowVram_mode_picks_the_smallest_compatible_candidate_and_excludes_incompatible_ones_outright()
    {
        CandidateEvidenceDto tinyButIncompatible = Candidate("tiny-incompatible.gguf", sizeBytes: 1_000, hardwareCompatible: false);
        CandidateEvidenceDto smallCompatible = Candidate("small-compatible.gguf", sizeBytes: 2_000_000_000, hardwareCompatible: true);
        CandidateEvidenceDto largeCompatible = Candidate("large-compatible.gguf", sizeBytes: 20_000_000_000, hardwareCompatible: true);

        CandidateEvidenceDto? winner = CandidatePoolRanker.Rank(
            new List<CandidateEvidenceDto> { tinyButIncompatible, smallCompatible, largeCompatible }, RouteMode.LowVram);

        Assert.Equal(smallCompatible, winner);
    }

    [Theory]
    [InlineData(0L, true)]
    [InlineData(0L, null)]
    [InlineData(-1L, true)]
    public void LowVram_never_treats_unobserved_size_as_smaller_than_a_real_file(long missingBytes, bool? realFit)
    {
        var unknown = Candidate("missing-size.gguf", sizeBytes: missingBytes, intelligence: 0.99);
        var real = Candidate("real-size.gguf", sizeBytes: 1200, intelligence: 0.40, hardwareCompatible: realFit);
        Assert.Same(real, CandidatePoolRanker.Rank(new[] { unknown, real }, RouteMode.LowVram));
    }

    [Fact]
    public void LowVram_keeps_existing_quality_tie_break_when_no_sizes_were_observed()
    {
        var invalid = Candidate("negative-size.gguf", sizeBytes: -1, intelligence: 0.20);
        var confirmed = Candidate("confirmed.gguf", sizeBytes: 0, intelligence: 0.80);
        var largerUnknown = Candidate("loader-check.gguf", sizeBytes: 2000, intelligence: 0.99, hardwareCompatible: false);
        Assert.Same(confirmed,
            CandidatePoolRanker.Rank(new[] { invalid, confirmed, largerUnknown }, RouteMode.LowVram));
    }

    [Fact]
    public void LowVram_mode_falls_back_to_smallest_overall_when_nothing_is_confirmed_compatible()
    {
        CandidateEvidenceDto unknownSmall = Candidate("unknown-small.gguf", sizeBytes: 1_000_000, hardwareCompatible: null);
        CandidateEvidenceDto unknownLarge = Candidate("unknown-large.gguf", sizeBytes: 5_000_000_000, hardwareCompatible: null);

        Assert.Equal(unknownSmall, CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { unknownLarge, unknownSmall }, RouteMode.LowVram));
    }

    [Fact]
    public void Smart_coding_mode_prefers_materially_stronger_model_even_when_small_model_is_four_times_faster()
    {
        CandidateEvidenceDto smallFast = Candidate("4b.gguf", benchmark: 120, intelligence: 0.48, parameterBillions: 4);
        CandidateEvidenceDto largeStrong = Candidate("27b.gguf", benchmark: 30, intelligence: 0.93, parameterBillions: 27);

        Assert.Equal(largeStrong,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { smallFast, largeStrong }, RouteMode.Smart, "coding"));
    }

    [Fact]
    public void Smart_fast_role_prefers_responsiveness_when_that_is_the_roles_contract()
    {
        CandidateEvidenceDto smallFast = Candidate("4b.gguf", benchmark: 120, intelligence: 0.48, parameterBillions: 4);
        CandidateEvidenceDto largeStrong = Candidate("27b.gguf", benchmark: 30, intelligence: 0.93, parameterBillions: 27);

        Assert.Equal(smallFast,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { smallFast, largeStrong }, RouteMode.Smart, "fast"));
    }

    [Fact]
    public void Smart_mode_prefers_the_already_loaded_candidate_on_a_near_tie_to_avoid_an_unnecessary_swap()
    {
        CandidateEvidenceDto loaded = Candidate("loaded.gguf", benchmark: 100, intelligence: 0.70, isCurrentlyLoaded: true);
        CandidateEvidenceDto slightlyBetterButUnloaded = Candidate("unloaded.gguf", benchmark: 102, intelligence: 0.71, isCurrentlyLoaded: false);

        Assert.Equal(loaded,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { loaded, slightlyBetterButUnloaded }, RouteMode.Smart, "standard"));
    }

    [Fact]
    public void Smart_mode_still_picks_a_clearly_better_unloaded_candidate_despite_the_loaded_bonus()
    {
        CandidateEvidenceDto loadedButWeak = Candidate("loaded-weak.gguf", benchmark: 10, intelligence: 0.1, isCurrentlyLoaded: true);
        CandidateEvidenceDto muchBetterUnloaded = Candidate("much-better.gguf", benchmark: 200, intelligence: 0.95, isCurrentlyLoaded: false);

        Assert.Equal(muchBetterUnloaded,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { loadedButWeak, muchBetterUnloaded }, RouteMode.Smart, "standard"));
    }

    [Fact]
    public void Auto_balanced_complex_coding_prefers_27b_even_when_4b_is_four_times_faster()
    {
        CandidateEvidenceDto fourB = Candidate("4b.gguf", benchmark: 120, intelligence: 0.48, parameterBillions: 4);
        CandidateEvidenceDto twentySevenB = Candidate("27b.gguf", benchmark: 30, intelligence: 0.93, parameterBillions: 27);

        CandidateEvidenceDto? winner = CandidatePoolRanker.Rank(
            new List<CandidateEvidenceDto> { fourB, twentySevenB }, RouteMode.Auto, "coding",
            "Implement and debug this architecture step by step, analyze race conditions and prove the fix.",
            AutoIntelligenceProfile.Balanced);

        Assert.Equal(twentySevenB, winner);
    }

    [Fact]
    public void Auto_responsive_can_prefer_fast_4b_for_a_simple_short_turn()
    {
        CandidateEvidenceDto fourB = Candidate("4b.gguf", benchmark: 120, intelligence: 0.70, parameterBillions: 4);
        CandidateEvidenceDto twentySevenB = Candidate("27b.gguf", benchmark: 30, intelligence: 0.93, parameterBillions: 27);

        CandidateEvidenceDto? winner = CandidatePoolRanker.Rank(
            new List<CandidateEvidenceDto> { fourB, twentySevenB }, RouteMode.Auto, "standard",
            "Traduci: buongiorno", AutoIntelligenceProfile.Responsive);

        Assert.Equal(fourB, winner);
    }

    [Fact]
    public void Auto_max_intelligence_keeps_only_near_best_capability_candidates()
    {
        CandidateEvidenceDto fourB = Candidate("4b.gguf", benchmark: 300, intelligence: 0.70, parameterBillions: 4);
        CandidateEvidenceDto twentySevenB = Candidate("27b.gguf", benchmark: 20, intelligence: 0.93, parameterBillions: 27);

        Assert.Equal(twentySevenB,
            CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { fourB, twentySevenB }, RouteMode.Auto,
                "standard", "Ciao", AutoIntelligenceProfile.MaxIntelligence));
    }

    [Fact]
    public void Auto_task_intelligence_estimator_rates_complex_reasoning_above_simple_translation()
    {
        double simple = CandidatePoolRanker.EstimateTaskIntelligenceDemand("Traduci: buongiorno", "standard");
        double complex = CandidatePoolRanker.EstimateTaskIntelligenceDemand(
            "Analizza in profondità questa architettura, confronta i trade-off e dimostra passo passo la causa radice.",
            "reasoning");

        Assert.True(complex > simple);
        Assert.True(complex >= 0.8);
    }

    [Theory]
    [InlineData(RouteMode.Auto, double.PositiveInfinity)]
    [InlineData(RouteMode.Auto, double.NegativeInfinity)]
    [InlineData(RouteMode.Auto, double.NaN)]
    [InlineData(RouteMode.Smart, double.PositiveInfinity)]
    [InlineData(RouteMode.Smart, double.NegativeInfinity)]
    [InlineData(RouteMode.Smart, double.NaN)]
    public void Malformed_intelligence_cannot_poison_quality_normalization_or_hide_valid_capability(
        string mode, double invalid)
    {
        var malformed = Candidate("a-unusable.gguf", intelligence: invalid, capability: 0.1);
        var fallback = Candidate("z-strong.gguf", intelligence: invalid, capability: 0.9);
        var middle = Candidate("b-middle.gguf", intelligence: 0.65);
        Assert.Same(fallback, CandidatePoolRanker.Rank(new[] { malformed, middle, fallback }, mode,
            "reasoning", "Explain the architecture."));
    }

    [Theory]
    [InlineData(RouteMode.Auto)]
    [InlineData(RouteMode.Smart)]
    public void Nonfinite_capability_without_intelligence_does_not_displace_valid_evidence(string mode)
    {
        var malformed = Candidate("a-invalid.gguf", capability: double.PositiveInfinity);
        var valid = Candidate("z-valid.gguf", intelligence: 0.8);
        Assert.Same(valid, CandidatePoolRanker.Rank(new[] { malformed, valid }, mode, "reasoning"));
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.NaN)]
    [InlineData(-1)]
    public void Quality_does_not_rank_invalid_intelligence_as_observed(double invalid)
    {
        var malformed = Candidate("a-unusable.gguf", intelligence: invalid, capability: 0.1);
        var valid = Candidate("z-valid.gguf", capability: 0.8);
        var unknown = Candidate("a-unknown.gguf", intelligence: null);
        Assert.Same(valid, CandidatePoolRanker.Rank([malformed, valid, unknown], RouteMode.Quality));
        Assert.Same(unknown, CandidatePoolRanker.Rank(
            [Candidate("z-invalid.gguf", intelligence: invalid), unknown], RouteMode.Quality));
    }

    [Fact]
    public void Quality_ignores_nonfinite_capability_as_a_tiebreaker()
    {
        var malformed = Candidate("a-invalid.gguf", intelligence: 0.8, capability: double.PositiveInfinity);
        var valid = Candidate("z-valid.gguf", intelligence: 0.8, capability: 0.6);
        Assert.Same(valid, CandidatePoolRanker.Rank([malformed, valid], RouteMode.Quality));
    }

    [Fact]
    public void Ranking_is_deterministic_across_repeated_calls_with_identical_evidence()
    {
        var candidates = new List<CandidateEvidenceDto>
        {
            Candidate("a.gguf", benchmark: 50, intelligence: 0.5),
            Candidate("b.gguf", benchmark: 50, intelligence: 0.5),
            Candidate("c.gguf", benchmark: 50, intelligence: 0.5)
        };

        CandidateEvidenceDto? first = CandidatePoolRanker.Rank(candidates, RouteMode.Smart, "standard");
        CandidateEvidenceDto? second = CandidatePoolRanker.Rank(candidates, RouteMode.Smart, "standard");
        Assert.Equal(first, second);
        Assert.Equal("a.gguf", first!.FileName);
    }

    [Fact]
    public void An_unrecognized_mode_falls_back_to_the_current_assignment_rather_than_an_arbitrary_pick()
    {
        CandidateEvidenceDto current = Candidate("current.gguf", isCurrentAssignment: true);
        CandidateEvidenceDto other = Candidate("other.gguf", benchmark: 999);

        Assert.Equal(current, CandidatePoolRanker.Rank(new List<CandidateEvidenceDto> { other, current }, "unknown_mode"));
    }
}
