using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SmartRouterEvidenceProjectionTests
{
    [Theory]
    [InlineData(true, "first/model.gguf", "first/model.gguf", true)]
    [InlineData(false, "first/model.gguf", "first/model.gguf", false)]
    [InlineData(true, "first/model.gguf", "other/model.gguf", false)]
    [InlineData(true, "first/model.gguf", null, false)]
    [InlineData(true, "first/model.gguf", "", false)]
    [InlineData(true, " ", " ", false)]
    public void Smart_candidate_evidence_is_only_for_the_successful_returned_model(
        bool success, string proposedPath, string? resolvedPath, bool matches)
    {
        var proposed = new CandidateEvidenceDto
        {
            FileName = "model.gguf", FilePath = proposedPath, IsCurrentAssignment = false,
            IntelligenceScore = 0.6, IntelligenceEvidence = "scale-prior-unmeasured",
            BenchmarkTokensPerSecond = 38.5, BenchmarkIsHistorical = true
        };
        var result = new RuntimeLoadResult
        {
            Success = success, Role = "standard", Message = "fixture", ModelPath = resolvedPath
        };
        var match = SmartRouterService.BindSmartRouteEvidence(result, proposed);
        if (matches)
        {
            Assert.Same(proposed, match);
            Assert.Null(SmartRouterService.DescribeUnverifiedSmartEvidence(result, match));
        }
        else
        {
            Assert.Null(match);
            Assert.Equal(success
                ? "The runtime reported success, but no ranked candidate evidence matched this operation."
                : "SMART did not confirm a local model for this operation.",
                SmartRouterService.DescribeUnverifiedSmartEvidence(result, match));
        }
    }

    [Fact]
    public void Smart_success_without_ranking_does_not_invent_candidate_evidence()
    {
        var result = new RuntimeLoadResult
        {
            Success = true, Role = "standard", Message = "fixture", ModelPath = "configured.gguf"
        };
        Assert.Null(SmartRouterService.BindSmartRouteEvidence(result, null));
    }

    [Fact]
    public void Actual_route_binds_smart_evidence_after_role_fallback_and_keeps_other_modes_unchanged()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string router = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "SmartRouterService.cs"));
        Assert.Contains("evidence => selectedEvidence = fallbackRankedCandidate = evidence", router);
        Assert.Contains("BindSmartRouteEvidence(result, fellBack ? fallbackRankedCandidate : selectedEvidence)", router);
        Assert.Contains("mode == RouteMode.Smart ? smartEvidence : selectedEvidence", router);
        Assert.Contains("SelectedIntelligenceScore = reportedEvidence?.IntelligenceScore", router);
        Assert.Contains("SelectedBenchmarkTokensPerSecond = reportedEvidence?.BenchmarkTokensPerSecond", router);
        Assert.Contains("SelectedBenchmarkIsHistorical = reportedEvidence?.BenchmarkIsHistorical == true", router);
        Assert.Contains("DescribeUnverifiedSmartEvidence(result, smartEvidence)", router);
        string panel = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelRoutingPanel.cs"));
        Assert.Contains("T(\" · capability ranking score \", \" · punteggio di idoneità \")", panel);
    }
}
