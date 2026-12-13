using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SmartRouterResidentCandidateTests
{
    [Theory]
    [InlineData(true, false, true)]   // resident model that the budget estimate now rejects stays usable
    [InlineData(true, null, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)] // a candidate that is not loaded keeps the estimate
    [InlineData(false, true, true)]
    public void A_resident_candidate_is_compatible_and_any_other_keeps_its_estimate(
        bool isCurrentlyLoaded, bool? estimated, bool? expected)
    {
        Assert.Equal(expected, SmartRouterService.ResolveCandidateCompatibility(isCurrentlyLoaded, estimated));
    }

    [Fact]
    public void Routing_does_not_enumerate_legacy_benchmarks_but_explicit_inspection_can()
    {
        Assert.Null(SmartRouterService.ReadHistoricalBenchmarksForInspection(false,
            () => throw new System.InvalidOperationException("The legacy store was read during routing.")));
        var measured = new PaRuX.Contracts.ModelBenchmarkSummary
        {
            ModelPath = "candidate.gguf", AverageTokensPerSecond = 37.5,
            Backend = "fixture-runtime", HardwareKey = "fixture-device", MeasuredGeneratedTokens = 128, MeasuredRepetitions = 3,
            LastMeasuredUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var history = SmartRouterService.ReadHistoricalBenchmarksForInspection(true, () => new[]
        {
            measured,
            new PaRuX.Contracts.ModelBenchmarkSummary { ModelPath = "path-only.gguf", AverageTokensPerSecond = 90 },
            new PaRuX.Contracts.ModelBenchmarkSummary { ModelPath = "duplicate.gguf", AverageTokensPerSecond = 38,
                Backend = measured.Backend, HardwareKey = measured.HardwareKey, MeasuredGeneratedTokens = 128, MeasuredRepetitions = 3,
                LastMeasuredUtc = measured.LastMeasuredUtc },
            new PaRuX.Contracts.ModelBenchmarkSummary { ModelPath = "DUPLICATE.GGUF" },
            new PaRuX.Contracts.ModelBenchmarkSummary { ModelPath = "invalid.gguf", AverageTokensPerSecond = double.NaN,
                LastMeasuredUtc = measured.LastMeasuredUtc }
        })!;
        Assert.Single(history);
        Assert.Same(measured, history["candidate.gguf"]);
    }

    [Fact]
    public void An_unknown_estimate_for_a_non_resident_candidate_stays_unknown()
    {
        Assert.Null(SmartRouterService.ResolveCandidateCompatibility(false, null));
    }
}
