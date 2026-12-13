using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AutoTrivialTurnPolicyTests
{
    private static CandidateEvidenceDto Model(string name, double intelligence, long gb, bool loaded, double? tps = null) => new()
    {
        FilePath = "C:\\m\\" + name, FileName = name, IsCurrentAssignment = false, IsCurrentlyLoaded = loaded,
        IntelligenceScore = intelligence, CapabilityScore = intelligence, SizeBytes = gb * 1_000_000_000L,
        BenchmarkTokensPerSecond = tps, HardwareCompatible = true
    };

    private const string Long = "Analyze the trade-off between a write-ahead log and an LSM tree, reason step by step about the root cause of "
        + "write amplification, compare compaction strategies and prove which one bounds read latency under skewed workloads. "
        + "Be comprehensive and approfondisci every assumption you make about the storage engine.";

    private static string Pick(string prompt, string role, string profile, params CandidateEvidenceDto[] pool)
    {
        IReadOnlyList<CandidateEvidenceDto> narrowed = AutoTrivialTurnPolicy.Narrow(pool, prompt, role, profile);
        return CandidatePoolRanker.Rank(narrowed, RouteMode.Auto, role, prompt, profile)!.FileName;
    }

    // role, prompt, loaded model, expected pick
    public static IEnumerable<object[]> Table()
    {
        yield return new object[] { "standard", "hello", "small", "small" };                 // trivial, small loaded: keep it
        yield return new object[] { "standard", "hello", "big", "big" };                     // trivial, big loaded: no swap
        yield return new object[] { "standard", "hello", "none", "small" };                  // trivial, nothing loaded: fast loader
        yield return new object[] { "standard", "What is the capital of France?", "none", "small" }; // short factual
        yield return new object[] { "standard", "What is the capital of France?", "small", "small" };
        yield return new object[] { "coding", "Implement and debug a thread-safe LRU cache in C# with unit tests", "small", "big" }; // coding raises the bar
        yield return new object[] { "reasoning", Long, "small", "big" };                      // long reasoning
        yield return new object[] { "reasoning", Long, "none", "big" };
    }

    [Theory]
    [MemberData(nameof(Table))]
    public void Balanced_profile_weighs_task_complexity(string role, string prompt, string loaded, string expected)
    {
        CandidateEvidenceDto small = Model("small-4b.gguf", 0.55, 3, loaded == "small", 180);
        CandidateEvidenceDto big = Model("big-30b.gguf", 0.90, 14, loaded == "big", 180);
        Assert.Equal(expected + (expected == "small" ? "-4b.gguf" : "-30b.gguf"), Pick(prompt, role, AutoIntelligenceProfile.Balanced, small, big));
    }

    [Fact]
    public void Trivial_turn_never_picks_an_inadequate_tiny_model_over_a_loaded_capable_one()
    {
        CandidateEvidenceDto tiny = Model("tiny.gguf", 0.10, 1, false);
        CandidateEvidenceDto mid = Model("mid.gguf", 0.60, 5, true);
        CandidateEvidenceDto big = Model("big.gguf", 0.95, 18, false);
        Assert.Equal("mid.gguf", Pick("hi", "standard", AutoIntelligenceProfile.Balanced, tiny, mid, big));
    }

    [Fact]
    public void Trivial_turn_with_nothing_loaded_skips_the_tiny_inadequate_model()
    {
        CandidateEvidenceDto tiny = Model("tiny.gguf", 0.10, 1, false);
        CandidateEvidenceDto mid = Model("mid.gguf", 0.60, 5, false);
        CandidateEvidenceDto big = Model("big.gguf", 0.95, 18, false);
        Assert.Equal("mid.gguf", Pick("hi", "standard", AutoIntelligenceProfile.Balanced, tiny, mid, big));
    }

    [Theory]
    [InlineData(0L, AutoIntelligenceProfile.Balanced)]
    [InlineData(-1L, AutoIntelligenceProfile.Responsive)]
    public void Unobserved_bytes_do_not_release_the_fast_load_cap(long unobserved, string profile)
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.60, 3, false);
        CandidateEvidenceDto large = Model("large.gguf", 0.95, 18, false);
        CandidateEvidenceDto unreadable = Model("unreadable.gguf", 0.85, unobserved, false);

        Assert.Equal("small.gguf", Pick("hello", "standard", profile, small, unreadable, large));
        Assert.Same(small, Assert.Single(AutoTrivialTurnPolicy.Narrow(
            new[] { large, unreadable, small }, "hello", "standard", profile)));
    }

    [Fact]
    public void Size_evidence_does_not_override_an_adequate_model_already_loaded()
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.60, 3, false);
        CandidateEvidenceDto loaded = Model("resident.gguf", 0.80, 0, true);
        Assert.Equal("resident.gguf", Pick("hello", "standard", AutoIntelligenceProfile.Balanced, small, loaded));
    }

    [Theory]
    [InlineData(AutoIntelligenceProfile.Balanced)]
    [InlineData(AutoIntelligenceProfile.Responsive)]
    public void Unknown_fit_does_not_displace_an_observed_fit_on_a_trivial_turn(string profile)
    {
        CandidateEvidenceDto observed = Model("observed.gguf", 0.60, 3, false);
        CandidateEvidenceDto unknown = Model("unknown.gguf", 0.90, 1, false);
        unknown.HardwareCompatible = null;
        Assert.Equal("observed.gguf", Pick("hello", "standard", profile, observed, unknown));
    }

    [Fact]
    public void Unknown_quality_prior_cannot_raise_the_trivial_floor_above_a_fitting_resident()
    {
        CandidateEvidenceDto resident = Model("resident.gguf", 0.25, 2, true);
        CandidateEvidenceDto fitting = Model("fitting.gguf", 0.60, 3, false);
        CandidateEvidenceDto unknown = Model("unknown.gguf", 0.96, 1, false);
        unknown.HardwareCompatible = null;
        Assert.Equal("resident.gguf", Pick("hello", "standard", AutoIntelligenceProfile.Balanced, unknown, fitting, resident));
    }

    [Fact]
    public void Unconfirmed_size_candidates_keep_the_live_loader_path_when_no_fit_is_observed()
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.60, 3, false);
        CandidateEvidenceDto large = Model("large.gguf", 0.90, 14, false);
        small.HardwareCompatible = large.HardwareCompatible = null;
        Assert.Equal("small.gguf", Pick("hello", "standard", AutoIntelligenceProfile.Balanced, large, small));
    }

    [Fact]
    public void A_complex_turn_does_not_lose_unconfirmed_candidates_at_the_trivial_gate()
    {
        CandidateEvidenceDto observed = Model("observed.gguf", 0.60, 3, true);
        CandidateEvidenceDto unknown = Model("unknown.gguf", 0.90, 14, false);
        unknown.HardwareCompatible = null;
        var candidates = new[] { observed, unknown };
        Assert.Same(candidates, AutoTrivialTurnPolicy.Narrow(
            candidates, Long, "reasoning", AutoIntelligenceProfile.Balanced));
    }

    [Fact]
    public void Missing_all_size_evidence_retains_capable_alternatives()
    {
        CandidateEvidenceDto first = Model("first.gguf", 0.80, 0, false);
        CandidateEvidenceDto better = Model("better.gguf", 0.95, -1, false);
        var candidates = new[] { first, better };

        Assert.Equal(candidates, AutoTrivialTurnPolicy.Narrow(
            candidates, "hello", "standard", AutoIntelligenceProfile.Balanced));
        Assert.Equal("better.gguf", Pick("hello", "standard", AutoIntelligenceProfile.Balanced, candidates));
    }

    [Fact]
    public void Max_intelligence_profile_is_never_narrowed()
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.55, 3, true);
        CandidateEvidenceDto big = Model("big.gguf", 0.90, 14, false);
        Assert.Equal(2, AutoTrivialTurnPolicy.Narrow(new[] { small, big }, "hello", "standard", AutoIntelligenceProfile.MaxIntelligence).Count);
        Assert.Equal("big.gguf", Pick("hello", "standard", AutoIntelligenceProfile.MaxIntelligence, small, big));
    }

    [Fact]
    public void Hardware_incompatible_loaded_model_is_not_kept_for_a_trivial_turn()
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.55, 3, false);
        CandidateEvidenceDto big = Model("big.gguf", 0.90, 14, true);
        big.HardwareCompatible = false;
        Assert.Equal("small.gguf", Pick("hello", "standard", AutoIntelligenceProfile.Balanced, small, big));
    }

    [Theory]
    [InlineData("Is this price reasonable?")]
    [InlineData("A good improviser can improve a story.")]
    [InlineData("Use my_debug_result as the title.")]
    [InlineData("The band is called Reasoń.")]
    [InlineData("The brand name is 𐐀debug.")]
    public void Embedded_or_identifier_cues_do_not_swap_out_an_adequate_resident_model(string prompt)
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.55, 3, true);
        CandidateEvidenceDto big = Model("big.gguf", 0.90, 14, false);
        Assert.Equal("small.gguf", Pick(prompt, "standard", AutoIntelligenceProfile.Balanced, small, big));
    }

    [Theory]
    [InlineData("Prove the theorem. Short answer.")]
    [InlineData("Risposta breve: analizza questa storia.")]
    [InlineData("Quick: debug that parser.")]
    [InlineData("Quicksort: compare the approaches.")]
    [InlineData("Ottimizza il percorso.")]
    [InlineData("🙂Compare these approaches.")]
    public void Complex_cues_keep_the_stronger_model_eligible_even_if_output_should_be_brief(string prompt)
    {
        CandidateEvidenceDto small = Model("small.gguf", 0.55, 3, true);
        CandidateEvidenceDto big = Model("big.gguf", 0.90, 14, false);
        Assert.Equal("big.gguf", Pick(prompt, "standard", AutoIntelligenceProfile.Balanced, small, big));
    }

    [Theory]
    [InlineData("The name is Quicksort.")]
    [InlineData("Print the hello_translate_suffix variable.")]
    public void Embedded_simple_cues_do_not_get_the_simple_demand_discount(string prompt)
    {
        Assert.InRange(CandidatePoolRanker.EstimateTaskIntelligenceDemand(prompt, "standard"), 0.32, 0.34);
    }

    [Theory]
    [InlineData("Traduci: buongiorno")]
    [InlineData("Quick answer, please.")]
    public void A_genuine_simple_cue_keeps_the_existing_demand_discount(string prompt)
    {
        Assert.InRange(CandidatePoolRanker.EstimateTaskIntelligenceDemand(prompt, "standard"), 0.22, 0.24);
    }

    [Theory]
    [InlineData("hello", "standard", true)]
    [InlineData("What is the capital of France?", "standard", true)]
    [InlineData("Implement and debug a parser", "coding", false)]
    [InlineData("Prove that sqrt(2) is irrational, step by step", "reasoning", false)]
    [InlineData("```code``` hello", "standard", false)]
    public void IsTrivial_follows_demand_and_shape(string prompt, string role, bool expected) =>
        Assert.Equal(expected, AutoTrivialTurnPolicy.IsTrivial(prompt, role, AutoIntelligenceProfile.Balanced));
}
