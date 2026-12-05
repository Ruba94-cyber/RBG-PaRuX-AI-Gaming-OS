using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AgentStepRouteRequestTests
{
    [Fact]
    public void Same_worker_class_supplies_different_intelligence_demand_for_different_jobs()
    {
        var simple = AgentStepRouteRequest.Create("documentation", "Short answer: summarize these notes.");
        var complex = AgentStepRouteRequest.Create("documentation",
            "Analyze the architecture, compare the trade-offs and provide comprehensive reasoning.");
        Assert.Equal(simple.TaskType, complex.TaskType);
        double quick = CandidatePoolRanker.EstimateTaskIntelligenceDemand(simple.PromptText, "standard");
        double deep = CandidatePoolRanker.EstimateTaskIntelligenceDemand(complex.PromptText, "standard");
        Assert.True(deep > quick);
        Assert.Equal(RouteMode.Auto, simple.Mode);
        Assert.Null(complex.Role);
    }

    [Fact]
    public void Real_ranker_can_choose_a_fast_or_stronger_model_within_the_same_worker_class()
    {
        var fast = new CandidateEvidenceDto
        {
            FileName = "fast.fixture", FilePath = "fast.fixture", IsCurrentAssignment = false,
            HardwareCompatible = true, IntelligenceScore = 77, BenchmarkTokensPerSecond = 100
        };
        var strong = new CandidateEvidenceDto
        {
            FileName = "strong.fixture", FilePath = "strong.fixture", IsCurrentAssignment = false,
            HardwareCompatible = true, IntelligenceScore = 100, BenchmarkTokensPerSecond = 10
        };
        CandidateEvidenceDto[] available = [fast, strong];
        var tuning = new AutoRoutingTuningDto();
        var quick = AgentStepRouteRequest.Create("documentation", "Short answer: summarize these notes.");
        var complex = AgentStepRouteRequest.Create("documentation",
            "Analyze the architecture, compare the trade-offs and provide comprehensive reasoning.");
        Assert.Equal(fast, CandidatePoolRanker.RankByAuto(available, "standard", quick.PromptText, "balanced", tuning));
        Assert.Equal(strong, CandidatePoolRanker.RankByAuto(available, "standard", complex.PromptText, "balanced", tuning));
    }

    [Fact]
    public void Text_generation_terms_do_not_override_the_admitted_role_or_force_a_model()
    {
        var request = AgentStepRouteRequest.Create("research", "Compare recent news about how to generate an image.");
        Assert.Equal("research", request.TaskType);
        Assert.Null(request.Role);
        Assert.Null(request.ExactCandidateFileName);
        Assert.Null(request.ExactManagedModelFileName);
        Assert.Null(request.PreferredCandidateKey);
        Assert.Null(request.ScopedCandidateKey);
    }

    [Fact]
    public void Long_goals_keep_only_a_bounded_prefix_and_never_split_a_unicode_pair()
    {
        string prefix = new('a', AgentStepRouteRequest.MaximumGoalSignalCharacters - 1);
        var request = AgentStepRouteRequest.Create("planner", prefix + "🧪 tail");
        Assert.Equal(prefix, request.PromptText);
    }

    [Fact]
    public void An_empty_goal_keeps_the_legacy_role_only_signal()
    {
        var request = AgentStepRouteRequest.Create("review", "   ");
        Assert.Equal("review", request.TaskType);
        Assert.Null(request.PromptText);
    }
}
