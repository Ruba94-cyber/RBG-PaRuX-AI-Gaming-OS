using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>PERF-003b: AUTO escalation to a larger model is bounded by memory, by marginal gain and by host constraints, and is explained.</summary>
public sealed class AutoEscalationPolicyTests
{
    private const string LongPrompt = "Analyze the trade-off between a write-ahead log and an LSM tree, reason step by step about the root cause of "
        + "write amplification, compare compaction strategies and prove which one bounds read latency under skewed workloads. "
        + "Be comprehensive about every assumption you make about the storage engine and the workload it serves in production.";

    private static CandidateEvidenceDto Model(string name, double quality, long gb, bool loaded, double? need = null, double? available = null) => new()
    {
        FilePath = "C:\\m\\" + name, FileName = name, IsCurrentAssignment = false, IsCurrentlyLoaded = loaded,
        IntelligenceScore = quality, CapabilityScore = quality, SizeBytes = gb * 1_000_000_000L,
        HardwareCompatible = true, EstimatedNeededMib = need, AvailableMib = available, BenchmarkTokensPerSecond = 150
    };

    private static (CandidateEvidenceDto Selected, string? Reason) Route(
        string autoProfile, bool constrained, params CandidateEvidenceDto[] pool)
    {
        AutoEscalationPolicy.Outcome outcome = AutoEscalationPolicy.Apply(pool, autoProfile, constrained);
        CandidateEvidenceDto selected = CandidatePoolRanker.Rank(outcome.Pool, RouteMode.Auto, "coding", LongPrompt, autoProfile)!;
        return (selected, outcome.Describe(selected));
    }

    [Fact]
    public void A_target_that_needs_more_than_the_available_memory_is_never_chosen_and_the_skip_is_explained()
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.55, 3, loaded: true, need: 4_000, available: 16_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_500, available: 16_000);

        (CandidateEvidenceDto selected, string? reason) = Route(AutoIntelligenceProfile.Balanced, false, small, big);

        Assert.Equal("small-4b.gguf", selected.FileName);
        Assert.Contains("Skipped coder-30b.gguf", reason);
        Assert.Contains("15500", reason);
    }

    [Fact]
    public void A_target_that_fits_and_clearly_outperforms_the_loaded_model_is_still_chosen_and_the_escalation_is_explained()
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.55, 3, loaded: true, need: 4_000, available: 24_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_000, available: 24_000);

        (CandidateEvidenceDto selected, string? reason) = Route(AutoIntelligenceProfile.Balanced, false, small, big);

        Assert.Equal("coder-30b.gguf", selected.FileName);
        Assert.Contains("Escalated from small-4b.gguf to coder-30b.gguf", reason);
        Assert.Contains("+64%", reason);
        Assert.Contains("15000 MiB of 24000 MiB", reason);
    }

    [Fact]
    public void A_marginal_gain_keeps_the_loaded_model()
    {
        CandidateEvidenceDto loaded = Model("mid-14b.gguf", 0.86, 8, loaded: true, need: 9_000, available: 24_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_000, available: 24_000);

        (CandidateEvidenceDto selected, string? reason) = Route(AutoIntelligenceProfile.Balanced, false, loaded, big);

        Assert.Equal("mid-14b.gguf", selected.FileName);
        Assert.Contains("Skipped coder-30b.gguf", reason);
        Assert.Contains("mid-14b.gguf", reason);
        Assert.Contains("marginal", reason);
    }

    [Theory]
    [InlineData(AutoIntelligenceProfile.Balanced, 6L)]
    [InlineData(AutoIntelligenceProfile.Responsive, 8L)]
    [InlineData(AutoIntelligenceProfile.Balanced, 20L)]
    public void Mixed_cohorts_cannot_lend_their_best_capability_to_a_marginal_larger_swap(
        string profile, long distinctTargetGb)
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.85, 8, loaded: true);
        CandidateEvidenceDto marginal = Model("marginal.gguf", 0.90, 14, loaded: false, need: 11_000, available: 24_000);
        CandidateEvidenceDto stronger = Model("stronger.gguf", 0.98, distinctTargetGb, loaded: false, need: 12_000, available: 24_000);
        marginal.BenchmarkTokensPerSecond = 100;
        loaded.BenchmarkTokensPerSecond = 30;
        stronger.BenchmarkTokensPerSecond = 10;

        AutoEscalationPolicy.Outcome outcome = AutoEscalationPolicy.Apply([loaded, marginal, stronger], profile, false);

        Assert.Equal(new[] { loaded, stronger }, outcome.Pool);
        Assert.Same(loaded, CandidatePoolRanker.Rank(outcome.Pool, RouteMode.Auto, "standard", "Draft an answer.", profile));
        Assert.Contains("Skipped marginal.gguf", outcome.Describe(loaded));
        Assert.DoesNotContain("Skipped stronger.gguf", outcome.Describe(loaded));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Missing_or_invalid_target_quality_cannot_be_described_as_marginal(double? exactQuality)
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.85, 8, loaded: true);
        CandidateEvidenceDto target = Model("unknown-quality.gguf", 0.90, 14, loaded: false, need: 11_000, available: 24_000);
        target.IntelligenceScore = exactQuality;
        target.CapabilityScore = null;

        var outcome = AutoEscalationPolicy.Apply([loaded, target], AutoIntelligenceProfile.Balanced, false);

        Assert.Same(loaded, Assert.Single(outcome.Pool));
        string notes = Assert.Single(outcome.Notes);
        Assert.Contains("cannot be established", notes);
        Assert.DoesNotContain("marginal", notes);
    }

    [Theory]
    [InlineData(AutoIntelligenceProfile.MaxIntelligence)]
    [InlineData(AutoIntelligenceProfile.Custom)]
    public void Profiles_that_pay_for_quality_do_not_apply_the_marginal_rule(string profile)
    {
        CandidateEvidenceDto loaded = Model("mid-14b.gguf", 0.86, 8, loaded: true, need: 9_000, available: 24_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_000, available: 24_000);

        AutoEscalationPolicy.Outcome outcome = AutoEscalationPolicy.Apply([loaded, big], profile, false);

        // The policy leaves the choice to the ranker and the profile's own weights; it narrows nothing.
        Assert.Equal(2, outcome.Pool.Count);
        Assert.Empty(outcome.Notes);
    }

    [Fact]
    public void Memory_limits_apply_even_to_a_quality_profile()
    {
        CandidateEvidenceDto loaded = Model("small-4b.gguf", 0.55, 3, loaded: true, need: 4_000, available: 16_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_900, available: 16_000);

        (CandidateEvidenceDto selected, _) = Route(AutoIntelligenceProfile.MaxIntelligence, false, loaded, big);

        Assert.Equal("small-4b.gguf", selected.FileName);
    }

    [Fact]
    public void Corporate_or_cpu_only_hosts_never_escalate()
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.55, 3, loaded: true, need: 4_000, available: 64_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_000, available: 64_000);

        (CandidateEvidenceDto selected, string? reason) = Route(AutoIntelligenceProfile.MaxIntelligence, constrained: true, small, big);

        Assert.Equal("small-4b.gguf", selected.FileName);
        Assert.Contains("Corporate or CPU-only", reason);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void A_constrained_resident_cannot_be_replaced_by_a_model_with_unobserved_size(long unknownSize)
    {
        CandidateEvidenceDto loaded = Model("small-4b.gguf", 0.55, 3, loaded: true);
        CandidateEvidenceDto challenger = Model("unreadable.gguf", 0.98, unknownSize, loaded: false);

        var route = Route(AutoIntelligenceProfile.MaxIntelligence, constrained: true, loaded, challenger);

        Assert.Same(loaded, route.Selected);
        Assert.Contains("without confirmed non-larger file sizes", route.Reason);
    }

    [Fact]
    public void A_constrained_resident_with_unobserved_size_cannot_prove_an_unobserved_replacement_safe()
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.55, 0, loaded: true);
        CandidateEvidenceDto challenger = Model("unreadable.gguf", 0.98, 0, loaded: false);

        Assert.Same(loaded, Route(AutoIntelligenceProfile.MaxIntelligence, true, loaded, challenger).Selected);
    }

    [Fact]
    public void A_constrained_resident_can_still_be_replaced_by_a_known_smaller_model()
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.55, 4, loaded: true);
        CandidateEvidenceDto smaller = Model("smaller.gguf", 0.98, 3, loaded: false);
        CandidateEvidenceDto unreadable = Model("unreadable.gguf", 0.99, 0, loaded: false);

        Assert.Same(smaller, Route(AutoIntelligenceProfile.MaxIntelligence, true, loaded, unreadable, smaller).Selected);
    }

    [Fact]
    public void A_cold_start_with_nothing_loaded_is_not_an_escalation_and_the_pool_is_untouched()
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.55, 3, loaded: false, need: 4_000, available: 16_000);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_500, available: 16_000);

        AutoEscalationPolicy.Outcome outcome = AutoEscalationPolicy.Apply([small, big], AutoIntelligenceProfile.Balanced, false);

        Assert.Equal(2, outcome.Pool.Count);
        Assert.Null(outcome.Describe(big));
    }

    [Fact]
    public void An_unmeasured_loaded_model_is_never_called_marginal()
    {
        CandidateEvidenceDto loaded = Model("unknown.gguf", 0, 3, loaded: true, need: 4_000, available: 24_000);
        loaded.IntelligenceScore = null; loaded.CapabilityScore = null;
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false, need: 15_000, available: 24_000);

        (CandidateEvidenceDto selected, string? reason) = Route(AutoIntelligenceProfile.Balanced, false, loaded, big);

        Assert.Equal("coder-30b.gguf", selected.FileName);
        Assert.Contains("unmeasured", reason);
    }

    [Fact]
    public void An_unknown_memory_estimate_does_not_block_a_target_the_ranker_already_accepted()
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.40, 3, loaded: true);
        CandidateEvidenceDto big = Model("coder-30b.gguf", 0.90, 14, loaded: false);

        (CandidateEvidenceDto selected, _) = Route(AutoIntelligenceProfile.Balanced, false, small, big);

        Assert.Equal("coder-30b.gguf", selected.FileName);
    }

    [Theory]
    [InlineData(0L, 3L)]
    [InlineData(14L, 0L)]
    [InlineData(-1L, 3L)]
    public void A_gpu_resident_is_not_replaced_when_model_file_sizes_cannot_be_compared(long candidateGb, long residentGb)
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.40, residentGb, loaded: true);
        CandidateEvidenceDto big = Model("challenger.gguf", 0.99, candidateGb, loaded: false, need: 6_000, available: 24_000);

        var route = Route(AutoIntelligenceProfile.MaxIntelligence, false, loaded, big);

        Assert.Same(loaded, route.Selected);
        Assert.Contains("cannot compare unobserved model file sizes", route.Reason);
    }

    [Theory]
    [InlineData(null, 24_000d)]
    [InlineData(6_000d, null)]
    [InlineData(6_000d, double.PositiveInfinity)]
    [InlineData(double.NaN, 24_000d)]
    [InlineData(-1d, 24_000d)]
    [InlineData(0d, 24_000d)]
    public void A_larger_replacement_cannot_use_partial_or_invalid_memory_figures(double? need, double? available)
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.40, 3, loaded: true);
        CandidateEvidenceDto big = Model("challenger.gguf", 0.99, 14, loaded: false, need: need, available: available);

        var route = Route(AutoIntelligenceProfile.MaxIntelligence, false, loaded, big);

        Assert.Same(loaded, route.Selected);
        Assert.Contains("memory fit is unconfirmed or invalid", route.Reason);
    }

    [Fact]
    public void A_larger_replacement_without_live_fit_does_not_displace_a_gpu_resident()
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.40, 3, loaded: true);
        CandidateEvidenceDto big = Model("challenger.gguf", 0.99, 14, loaded: false);
        big.HardwareCompatible = null;

        var route = Route(AutoIntelligenceProfile.MaxIntelligence, false, loaded, big);

        Assert.Same(loaded, route.Selected);
        Assert.Contains("memory fit is unconfirmed or invalid", route.Reason);
    }

    [Fact]
    public void Known_smaller_replacements_keep_the_existing_rank_on_a_gpu_host()
    {
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.40, 14, loaded: true);
        CandidateEvidenceDto smaller = Model("smaller.gguf", 0.99, 8, loaded: false);

        Assert.Same(smaller, Route(AutoIntelligenceProfile.MaxIntelligence, false, loaded, smaller).Selected);
    }

    [Theory]
    [InlineData(RouteMode.Auto, true)]
    [InlineData(RouteMode.Manual, false)]
    [InlineData(RouteMode.Quality, false)]
    [InlineData(RouteMode.Performance, false)]
    [InlineData(RouteMode.LowVram, false)]
    [InlineData(RouteMode.Smart, false)]
    [InlineData(null, false)]
    public void Only_auto_is_bounded_so_an_explicit_user_choice_is_never_overridden(string? mode, bool applies)
    {
        Assert.Equal(applies, AutoEscalationPolicy.AppliesTo(mode));
    }
}
