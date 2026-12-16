using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;
using Stage = PaRuX.Services.GoalResearchSavedCollectionPresenter.DraftStage;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchDraftRoutePresenterTests
{
    private static string Present(string? model, GoalResearchStageRouteView? route, bool fallback = false, bool italian = false) =>
        GoalResearchSavedCollectionPresenter.PresentDraftRoute(Stage.Synthesis, model, route, fallback, italian);

    [Fact]
    public void Exact_local_route_keeps_only_saved_bounded_proof_and_local_fallback()
    {
        var route = new GoalResearchStageRouteView("reasoning", "standard", "text-vulkan",
            "ld1-sha256:" + new string('a', 64), new string('b', 64));
        string result = Present("Local model.gguf", route, fallback: true);
        Assert.Contains("Local model.gguf · reasoning → standard · local runtime Vulkan · Standard fallback", result);
        Assert.Contains("launch ID prefix aaaaaaaaaaaa", result);
        Assert.Contains("model SHA-256 prefix at launch bbbbbbbbbbbb", result);
        Assert.DoesNotContain(new string('a', 13), result);
        Assert.DoesNotContain(new string('b', 13), result);
    }

    [Theory]
    [InlineData("standard", "reasoning", "text-cuda", false)]
    [InlineData("reasoning", "private-unknown-role", "text-cuda", false)]
    [InlineData("reasoning", "reasoning", "private-provider", false)]
    [InlineData("reasoning", "coding", "text-vulkan", true)]
    public void Wrong_stage_or_unrecognized_route_discloses_no_route_values(
        string requested, string resolved, string backend, bool fallback)
    {
        var route = new GoalResearchStageRouteView(requested, resolved, backend,
            "ld1-sha256:" + new string('a', 64), new string('b', 64));
        Assert.Equal("Local.gguf · local routing details not verified", Present("Local.gguf", route, fallback));
    }

    [Fact]
    public void Missing_model_does_not_borrow_the_route()
    {
        Assert.Equal("Saved model not verified.", Present(null,
            new GoalResearchStageRouteView("reasoning", "standard", "text-cuda"), fallback: true));
    }

    [Theory]
    [InlineData("https://private-host/model.gguf")]
    [InlineData("C:\\private\\model.gguf")]
    [InlineData("private/model.gguf")]
    [InlineData("model\u202Espoof")]
    [InlineData("model\u2028spoof.gguf")]
    [InlineData("not-a-local-checkpoint")]
    [InlineData(".gguf")]
    [InlineData("Local.safetensors")]
    public void Unavailable_or_unsafe_model_reveals_no_route_or_model_value(string? model)
    {
        var route = new GoalResearchStageRouteView("reasoning", "standard", "text-cuda");
        Assert.Equal("Saved model not verified.", Present(model, route, fallback: true));
    }

    [Fact]
    public void Malformed_utf16_cannot_display_a_different_model_identity()
    {
        var route = new GoalResearchStageRouteView("reasoning", "standard", "text-cuda");
        Assert.Equal("Saved model not verified.", Present("Local\uD800.gguf", route, fallback: true));
        Assert.Equal("Saved model not verified.", Present("Local\uDC00.gguf", route, fallback: true));
        Assert.Contains("Local🚀.GGUF · reasoning → standard", Present("Local🚀.GGUF", route, fallback: true));
    }

    [Fact]
    public void Legacy_plain_basename_distinguishes_saved_fallback_from_missing_routing()
    {
        Assert.Equal("Local.gguf · ripiego Standard salvato · instradamento locale non verificato",
            Present("Local.gguf", null, fallback: true, italian: true));
    }

    [Fact]
    public void Length_only_evidence_or_digest_without_exact_launch_are_not_echoed()
    {
        string unsafeDigest = new('Z', 64);
        var route = new GoalResearchStageRouteView("reasoning", "reasoning", "text-cuda",
            "ld1-sha256:" + unsafeDigest, new string('b', 64));
        Assert.Equal("Local.gguf · reasoning → reasoning · local runtime CUDA", Present("Local.gguf", route));
        route = route with { LaunchConfigurationFingerprint = "ld1-sha256:" + new string('a', 64),
            VerifiedAtLaunchModelSha256 = unsafeDigest };
        Assert.Equal("Local.gguf · reasoning → reasoning · local runtime CUDA · launch ID prefix aaaaaaaaaaaa",
            Present("Local.gguf", route));
    }

    [Fact]
    public void Full_saved_digest_equality_neither_compares_filenames_nor_requires_equal_launch_configurations()
    {
        var same = Blueprint() with { SynthesisModel = "Different publisher label.gguf" };
        string summary = GoalResearchSavedCollectionPresenter.PresentExtractionAndDraftModelFileRelation(same, italian: false);
        Assert.Contains("matching model-file SHA-256 values at launch", summary);
        Assert.Contains("does not verify runtime use", summary);
        Assert.DoesNotContain(same.SynthesisModel!, summary);
        Assert.DoesNotContain(same.SynthesisRoute!.VerifiedAtLaunchModelSha256!, summary);

        var distinct = Blueprint();
        distinct = distinct with
        {
            SynthesisRoute = distinct.SynthesisRoute! with { VerifiedAtLaunchModelSha256 = new string('b', 63) + "f" }
        };
        Assert.Contains("different model-file SHA-256 values at launch",
            GoalResearchSavedCollectionPresenter.PresentExtractionAndDraftModelFileRelation(distinct, italian: false));
        Assert.Contains("riportano SHA-256 diversi",
            GoalResearchSavedCollectionPresenter.PresentExtractionAndDraftModelFileRelation(distinct, italian: true));
    }

    [Theory]
    [InlineData("missing route")]
    [InlineData("missing digest")]
    [InlineData("malformed digest")]
    [InlineData("missing launch")]
    [InlineData("wrong stage")]
    [InlineData("unknown backend")]
    [InlineData("impossible fallback")]
    [InlineData("unsafe name")]
    [InlineData("missing receipt")]
    [InlineData("unsuccessful")]
    public void Incomplete_or_inconsistent_stage_observations_cannot_certify_a_file_relation(string change)
    {
        var draft = Blueprint();
        var synthesis = draft.SynthesisRoute!;
        var changed = change switch
        {
            "missing route" => draft with { SynthesisRoute = null },
            "missing digest" => draft with { SynthesisRoute = synthesis with { VerifiedAtLaunchModelSha256 = null } },
            "malformed digest" => draft with { SynthesisRoute = synthesis with { VerifiedAtLaunchModelSha256 = new string('B', 64) } },
            "missing launch" => draft with { SynthesisRoute = synthesis with { LaunchConfigurationFingerprint = null } },
            "wrong stage" => draft with { SynthesisRoute = synthesis with { RequestedRole = "standard" } },
            "unknown backend" => draft with { SynthesisRoute = synthesis with { RuntimeBackend = "unknown" } },
            "impossible fallback" => draft with { SynthesisUsedFallback = true },
            "unsafe name" => draft with { ExtractionModel = "fixtures/private/file.gguf" },
            "missing receipt" => draft with { RunId = Guid.Empty },
            _ => draft with { Outcome = "model_unavailable" }
        };
        Assert.Equal("Extraction and draft: recorded model-file identities cannot be compared.",
            GoalResearchSavedCollectionPresenter.PresentExtractionAndDraftModelFileRelation(changed, italian: false));
    }

    private static GoalResearchSavedDraft Blueprint() => new(Guid.NewGuid(), "ready",
        ExtractionModel: "Local.gguf", SynthesisModel: "Local.gguf",
        ExtractionRoute: new GoalResearchStageRouteView("standard", "standard", "text-cuda",
            "ld1-sha256:" + new string('a', 64), new string('b', 64)),
        SynthesisRoute: new GoalResearchStageRouteView("reasoning", "reasoning", "text-vulkan",
            "ld1-sha256:" + new string('c', 64), new string('b', 64)));

    [Fact]
    public void Owner_view_uses_its_three_exact_stage_bindings_without_raw_route_concatenation()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("DraftStage.Extraction,\n                    draft.ExtractionModel, draft.ExtractionRoute", view);
        Assert.Contains("DraftStage.Synthesis,\n                    draft.SynthesisModel, draft.SynthesisRoute", view);
        Assert.Contains("DraftStage.Design,\n                            observed.ModelFile, observed.Route", view);
        Assert.DoesNotContain("private static string FormatDraftRoute", view);
        Assert.Contains("PresentExtractionAndDraftModelFileRelation(draft, italian)", view);
    }
}
