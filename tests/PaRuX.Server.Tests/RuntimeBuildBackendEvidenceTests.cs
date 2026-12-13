using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeBuildBackendEvidenceTests
{
    [Theory]
    [InlineData("text-cuda", "text-cuda", true)]
    [InlineData("text-vulkan", "text-vulkan", true)]
    [InlineData("text-vulkan", "text-cuda", false)]
    [InlineData("text-cuda", "text-vulkan", false)]
    [InlineData("text-cuda", "TEXT-CUDA", false)]
    [InlineData("text-cuda", " text-cuda", false)]
    [InlineData("text-vulkan", "", false)]
    [InlineData("text-vulkan", null, false)]
    [InlineData("unknown", "unknown", false)]
    public void Build_comparison_requires_exact_supported_reported_backend(
        string requested, string? observed, bool expected)
    {
        var measurement = new RuntimeBuildPerformanceMeasurement(
            100, 50, 200, 1500, 49, 4000, 60, 100, observed!, "fixture");
        Assert.Equal(expected, RuntimeBuildPromotionEvidence.MatchesRequestedBackend(requested, measurement));
        if (expected)
            RuntimeBuildPromotionEvidence.RequireRequestedBackend(requested, measurement);
        else
            Assert.Throws<InvalidDataException>(() =>
                RuntimeBuildPromotionEvidence.RequireRequestedBackend(requested, measurement));
    }
}
