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

    [Theory]
    [InlineData(true, "first/model.gguf", true)]
    [InlineData(false, "first/model.gguf", false)]
    [InlineData(true, "other/model.gguf", false)]
    [InlineData(true, null, false)]
    public void Performance_confirms_only_the_successful_exact_ranked_candidate(bool success, string? resolvedPath, bool matches)
    {
        var ranked = new CandidateEvidenceDto
        {
            FileName = "model.gguf", FilePath = "first/model.gguf", IsCurrentAssignment = false,
            BenchmarkTokensPerSecond = 38.5, BenchmarkIsHistorical = true
        };
        var runtime = new RuntimeLoadResult
        {
            Success = success, Role = "standard", Message = "fixture", ModelPath = resolvedPath
        };

        CandidateEvidenceDto? confirmed = SmartRouterService.BindRankedRouteEvidence(runtime, ranked);
        if (matches)
        {
            Assert.Same(ranked, confirmed);
            Assert.Null(SmartRouterService.DescribeUnverifiedPerformanceEvidence(runtime, confirmed));
        }
        else
        {
            Assert.Null(confirmed);
            string reason = Assert.IsType<string>(SmartRouterService.DescribeUnverifiedPerformanceEvidence(runtime, confirmed));
            Assert.Contains(success ? "without matching ranked evidence" : "did not confirm a local model", reason);
            Assert.DoesNotContain("38.5", reason);
        }

        Assert.Null(SmartRouterService.BindRankedRouteEvidence(runtime, null));
    }

    [Theory]
    [InlineData(true, 4096L)]
    [InlineData(true, 0L)]
    [InlineData(false, 4096L)]
    [InlineData(false, 0L)]
    public void Performance_discloses_historical_only_speed_and_missing_observed_footprint(bool historical, long size)
    {
        var ranked = new CandidateEvidenceDto
        {
            FileName = "model.gguf", FilePath = "first/model.gguf", IsCurrentAssignment = false,
            SizeBytes = size, BenchmarkTokensPerSecond = historical ? 38.5 : null, BenchmarkIsHistorical = historical
        };
        string reason = SmartRouterService.DescribePerformanceFallback(ranked);
        Assert.Contains(historical ? "saved historical benchmark" : "no verified current speed", reason);
        Assert.Contains(size > 0 ? "File size is not a speed measurement" : "file has no observed size", reason);
        Assert.DoesNotContain("38.5", reason);
    }

    [Fact]
    public void Actual_performance_receipt_binds_ranked_evidence_before_a_configured_role_lookup()
    {
        string router = ReadRouter(out _);
        int observed = router.IndexOf("BindRankedRouteEvidence(result, fellBack ? fallbackRankedCandidate : selectedEvidence)", StringComparison.Ordinal);
        int lookup = router.IndexOf("if (selectedEvidence == null && result.ModelPath != null)", StringComparison.Ordinal);
        Assert.True(observed >= 0 && lookup > observed);
        Assert.Contains("if (regularPerformance) reportedEvidence = performanceEvidence;", router);
        Assert.Contains("DescribeUnverifiedPerformanceEvidence(result, performanceEvidence)", router);
        Assert.Contains(": DescribePerformanceFallback(selected)", router);
        Assert.Contains("&& !scopedPreferApplied && !recommendedApplied;", router);
    }

    [Fact]
    public void Actual_route_binds_smart_evidence_after_role_fallback_and_keeps_other_modes_unchanged()
    {
        string router = ReadRouter(out DirectoryInfo root);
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
    private static string ReadRouter(out DirectoryInfo repository)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        root ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        Assert.True(File.Exists(Path.Combine(root.FullName, "PaRuX.sln")));
        repository = root;
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "SmartRouterService.cs"));
    }

}
