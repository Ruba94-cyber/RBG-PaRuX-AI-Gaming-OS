using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchStageSizeOverrideTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("parux-stage-size-fixture-");
    private const long Floor = 32;

    [Theory]
    [InlineData(0, 32)]
    [InlineData(31, 32)]
    [InlineData(32, 31)]
    [InlineData(32, -1)]
    public void Force_with_undersized_or_unobserved_exact_file_refuses_without_substitution(long recorded, int live)
    {
        var candidate = Candidate(recorded, live);
        var (gate, selected) = SmartRouterService.ConstrainLocalCapabilityOverride(
            Accepted(ScopedRouteMode.Force), candidate, Floor, new List<string>());

        Assert.NotNull(gate);
        Assert.False(gate.Success);
        Assert.Equal(SmartRouterService.NoCandidateForStageSize, gate.RefusalCode);
        Assert.Null(gate.ChosenModelId);
        Assert.Null(selected);
        Assert.Contains("No other model was substituted", gate.Explanation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(31, 32)]
    [InlineData(32, 31)]
    [InlineData(32, -1)]
    public void Prefer_with_undersized_or_unobserved_exact_file_moves_to_qualified_automatic(long recorded, int live)
    {
        var trace = new List<string>();
        var (gate, selected) = SmartRouterService.ConstrainLocalCapabilityOverride(
            Accepted(ScopedRouteMode.Prefer), Candidate(recorded, live), Floor, trace);

        Assert.Null(gate);
        Assert.Null(selected);
        Assert.Equal("prefer_unavailable:" + SmartRouterService.NoCandidateForStageSize, Assert.Single(trace));
    }

    [Theory]
    [InlineData(ScopedRouteMode.Force)]
    [InlineData(ScopedRouteMode.Prefer)]
    public void Exact_threshold_is_admitted_but_other_identity_is_not(string mode)
    {
        var candidate = Candidate(Floor, (int)Floor);
        var accepted = Accepted(mode);
        var trace = new List<string>();
        var (gate, selected) = SmartRouterService.ConstrainLocalCapabilityOverride(accepted, candidate, Floor, trace);

        Assert.Same(accepted, gate);
        Assert.Same(candidate, selected);
        Assert.Empty(trace);

        var (otherGate, other) = SmartRouterService.ConstrainLocalCapabilityOverride(
            accepted with { ChosenModelId = "DIFFERENT.gguf" }, candidate, Floor, trace);
        Assert.False(otherGate?.Success ?? false);
        Assert.Null(other);
    }

    [Fact]
    public void Successful_preferred_alternate_is_not_hidden_by_shrunk_cached_rank_one_candidate()
    {
        var stale = Candidate(Floor, (int)Floor - 1, "exact.gguf", 90);
        var alternate = Candidate(Floor, (int)Floor, "alternate.gguf", 50);
        CandidateEvidenceDto[] pool = [stale, alternate];

        Assert.Same(stale, CandidatePoolRanker.Rank(
            pool, RouteMode.Auto, "coding", autoProfile: AutoIntelligenceProfile.MaxIntelligence));
        var (gate, selected) = SmartRouterService.ConstrainLocalCapabilityOverride(
            Accepted(ScopedRouteMode.Prefer), stale, Floor, new List<string>());
        Assert.Null(gate);
        Assert.Null(selected);
        var observed = SmartRouterService.FilterObservedAutomaticStageCandidates(pool, Floor, CancellationToken.None);
        Assert.Same(alternate, Assert.Single(observed));
        Assert.Same(alternate, CandidatePoolRanker.Rank(
            observed, RouteMode.Auto, "coding", autoProfile: AutoIntelligenceProfile.MaxIntelligence));
        Assert.Same(pool, SmartRouterService.FilterObservedAutomaticStageCandidates(pool, 0, CancellationToken.None));

        var forced = SmartRouterService.ConstrainLocalCapabilityOverride(
            Accepted(ScopedRouteMode.Force), stale, Floor, new List<string>());
        Assert.NotNull(forced.Gate);
        Assert.False(forced.Gate.Success);
        Assert.Null(forced.Selected);
    }

    [Fact]
    public void Missing_exact_evidence_fails_closed_but_existing_gaming_and_no_floor_behaviour_are_unchanged()
    {
        var trace = new List<string>();
        var allowed = Accepted(ScopedRouteMode.Force);
        var gaming = allowed with { Success = false, RefusalCode = "gaming_hard_off", ChosenModelId = null };
        Assert.Same(gaming, SmartRouterService.ConstrainLocalCapabilityOverride(gaming, null, Floor, trace).Gate);
        Assert.Equal(SmartRouterService.NoCandidateForStageSize,
            SmartRouterService.ConstrainLocalCapabilityOverride(allowed, null, Floor, trace).Gate!.RefusalCode);
        var sizeUnknown = Candidate(recorded: 0, live: -1);
        Assert.Same(allowed, SmartRouterService.ConstrainLocalCapabilityOverride(allowed, sizeUnknown, 0, trace).Gate);
        Assert.Empty(trace);
    }

    [Fact]
    public void Metadata_witness_refuses_missing_relative_and_nonfile_paths_for_positive_floor()
    {
        Assert.True(SmartRouterService.HasObservedStageModelSize(null, 0));
        Assert.False(SmartRouterService.HasObservedStageModelSize(null, Floor));
        Assert.False(SmartRouterService.HasObservedStageModelSize("relative.gguf", Floor));
        Assert.False(SmartRouterService.HasObservedStageModelSize(_data.FullName, Floor));
        Assert.False(SmartRouterService.HasObservedStageModelSize(Path.Combine(_data.FullName, "missing.gguf"), Floor));

        string path = Candidate(Floor, (int)Floor).FilePath;
        Assert.True(SmartRouterService.HasObservedStageModelSize(path, Floor));
        File.Delete(path);
        Assert.False(SmartRouterService.HasObservedStageModelSize(path, Floor));
    }

    [Fact]
    public void Router_checks_scope_before_exact_load_and_stage_checks_after_lease_before_request()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        string routing = File.ReadAllText(Path.Combine(server, "SmartRouterService.cs"));
        int capabilityGuard = routing.IndexOf("(capGate, selectedEvidence) = ConstrainLocalCapabilityOverride", StringComparison.Ordinal);
        int capabilityLoad = routing.IndexOf("EnsureExactCandidateLoadedAsync(normalizedTextRole!, chosenPath, ct)", StringComparison.Ordinal);
        Assert.True(capabilityGuard >= 0 && capabilityLoad > capabilityGuard);
        int observedFilter = routing.IndexOf("candidates = FilterObservedAutomaticStageCandidates", StringComparison.Ordinal);
        int autoRank = routing.IndexOf("CandidateEvidenceDto? selected = CandidatePoolRanker.Rank", observedFilter, StringComparison.Ordinal);
        int automaticGuard = routing.IndexOf("requireQualifiedCandidate && !HasObservedStageModelSize", StringComparison.Ordinal);
        int automaticLoad = routing.IndexOf("EnsureExactCandidateLoadedAsync(normalizedTextRole, selected.FilePath, ct)", StringComparison.Ordinal);
        Assert.True(observedFilter >= 0 && autoRank > observedFilter && automaticGuard > autoRank && automaticLoad > automaticGuard);

        string stage = File.ReadAllText(Path.Combine(server, "Workflow", "GoalResearchLocalStage.cs"));
        int lease = stage.IndexOf("await runtime.AcquireTextInferenceAsync", StringComparison.Ordinal);
        // 341d94a0f: a reviewed resident selection has its own admission; both refuse before the size check.
        int reviewed = stage.IndexOf("!TryAdmitReviewedLocalText(stage, reviewedComic, launch", StringComparison.Ordinal);
        int binding = stage.IndexOf("else if (route is null || !TryAdmit(stage, route, launch, out alias)) return null;", StringComparison.Ordinal);
        Assert.True(reviewed > lease && binding > reviewed);
        int size = stage.IndexOf("if (!SmartRouterService.HasObservedStageModelSize", StringComparison.Ordinal);
        int send = stage.IndexOf("await client.SendAsync", StringComparison.Ordinal);
        Assert.True(lease >= 0 && binding > lease && size > binding && send > size);
    }

    private static CapabilityRouteOutcome Accepted(string mode) =>
        new(true, mode, "exact.gguf", null, Array.Empty<string>(), "Inert selector approved this identity.");

    private CandidateEvidenceDto Candidate(long recorded, int live, string name = "exact.gguf", double? rank = null)
    {
        string file = Path.Combine(_data.FullName, name + ".txt");
        if (live >= 0) File.WriteAllBytes(file, new byte[live]);
        return new CandidateEvidenceDto
        {
            FileName = name, FilePath = file, SizeBytes = recorded, IsCurrentAssignment = false, IntelligenceScore = rank
        };
    }

    public void Dispose() => _data.Delete(recursive: true);
}
