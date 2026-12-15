using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ToolModelRouteObservationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tool-route-fixture");
    private static readonly InstalledRuntime Runtime = new("b20000", ComponentOwnership.PARUX_MANAGED);

    [Fact]
    public void Fitting_unambiguous_tool_file_is_pinned_to_this_turn_without_serializing_its_path()
    {
        CandidateEvidenceDto model = Model("original", "tool.gguf", true);
        var reviews = ToolModelRouteObservation.Review([("coding", model), ("reasoning", model)],
            path => path == model.FilePath ? Rate(1) : null);
        var route = ModalityRouter.Resolve(ModalityRoles.ToolUse, Facts(reviews));
        Assert.True(route.Success);
        Assert.Contains("saved synthetic tool-prompt check", route.Explanation);
        Assert.Contains("does not verify the currently loaded bytes", route.Explanation);
        var request = Assert.IsType<RouteRequest>(ToolModelRouteObservation.CreatePin(route.EngineId!, Facts(reviews)));
        Assert.Equal("coding", request.Role);
        Assert.Equal(model.FileName, request.ExactCandidateFileName);
        var copied = ToolModelRouteObservation.CopyTo(request, new RouteRequest());
        Assert.True(ToolModelRouteObservation.MatchesPreloadObservation(copied, "coding", model));
        Assert.False(ToolModelRouteObservation.MatchesPreloadObservation(copied, "reasoning", model));
        Assert.DoesNotContain(model.FilePath, System.Text.Json.JsonSerializer.Serialize(request));

        // The same name and role no longer nominate the measured observation.
        CandidateEvidenceDto replacement = Model("replacement", "tool.gguf", true);
        Assert.False(ToolModelRouteObservation.MatchesPreloadObservation(copied, "coding", replacement));
        File.AppendAllText(model.FilePath, "changed");
        Assert.False(ToolModelRouteObservation.MatchesPreloadObservation(copied, "coding", model));
        Assert.True(ToolModelRouteObservation.MatchesPreloadObservation(new RouteRequest(), "coding", model)); // ordinary legacy force
    }

    [Theory]
    [InlineData("unknown-fit")]
    [InlineData("confirmed-unfit")]
    [InlineData("same-name-distinct-path")]
    [InlineData("missing-saved-check")]
    [InlineData("nonfinite-rate")]
    [InlineData("out-of-range-rate")]
    public void Ambiguity_or_absent_affirmative_evidence_cannot_borrow_a_verified_tool_route(string scenario)
    {
        CandidateEvidenceDto model = Model("original", "tool.gguf",
            scenario == "unknown-fit" ? null : scenario != "confirmed-unfit");
        var other = Model("replacement", "tool.gguf", true);
        var models = new List<(string, CandidateEvidenceDto)> { ("coding", model) };
        if (scenario == "same-name-distinct-path") models.Add(("standard", other));
        var reviews = ToolModelRouteObservation.Review(models, _ => scenario switch
        {
            "nonfinite-rate" => Rate(double.PositiveInfinity),
            "out-of-range-rate" => Rate(1.1),
            "missing-saved-check" => null,
            _ => Rate(1)
        });
        Assert.Empty(reviews);
        var outcome = ModalityRouter.Resolve(ModalityRoles.ToolUse, Facts(reviews));
        Assert.False(outcome.Success);
        Assert.Equal("no_eligible_engine", outcome.RefusalCode);
        Assert.Null(ToolModelRouteObservation.CreatePin(model.FileName, Facts(reviews)));
    }

    [Fact]
    public void A_later_role_cannot_promote_the_original_ineligible_registration()
    {
        CandidateEvidenceDto first = Model("original", "tool.gguf", null);
        CandidateEvidenceDto later = Model("original", "tool.gguf", true);
        int reads = 0;
        var reviews = ToolModelRouteObservation.Review([("standard", first), ("coding", later)], _ =>
        {
            reads++;
            return Rate(1);
        });
        Assert.Empty(reviews);
        Assert.Equal(0, reads);
    }

    [Fact]
    public void The_production_gate_copies_the_private_turn_observation_and_checks_it_before_the_existing_load()
    {
        string backend = ServerSource("ModalityChatBackend.cs");
        Assert.Contains("ToolModelRouteObservation.CreatePin(modelId, facts)", backend);
        Assert.DoesNotContain("_roleByFile", backend);
        Assert.Contains("_profiler.GetModelSummary(path)?.CategoryPassRates", backend);

        string chat = ServerSource("ChatProxyService.cs");
        Assert.Contains("ToolModelRouteObservation.CopyTo(forcedNextChatRoute", chat);
        string router = ServerSource("SmartRouterService.cs");
        int exact = router.IndexOf("else if (exactRegisteredForced)", StringComparison.Ordinal);
        int check = router.IndexOf("MatchesPreloadObservation(request, normalizedTextRole, selectedEvidence)", StringComparison.Ordinal);
        int load = router.IndexOf("await _runtimeManager.EnsureExactCandidateLoadedAsync(", check, StringComparison.Ordinal);
        Assert.True(exact >= 0 && check > exact && load > check);
    }

    private static string ServerSource(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.Server", file));
    }

    private static IReadOnlyDictionary<string, double> Rate(double value) =>
        new Dictionary<string, double> { [CapabilityProbeCategory.ToolCalling] = value };

    private CandidateEvidenceDto Model(string folder, string name, bool? fit)
    {
        string path = Path.Combine(_root.FullName, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return new CandidateEvidenceDto { FilePath = path, FileName = name,
            IsCurrentAssignment = false, HardwareCompatible = fit, SizeBytes = 3 };
    }

    private static ModalityRouteFacts Facts(IReadOnlyList<ToolModelFact> models) =>
        new(false, false, false, false, false, models, Runtime);

    public void Dispose() => _root.Delete(recursive: true);
}
