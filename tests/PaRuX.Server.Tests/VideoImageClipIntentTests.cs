using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoImageClipIntentTests
{
    [Theory]
    [InlineData("ltx-video", "ltxv-i2v-api.json", 0)]
    [InlineData("ltx-video", "ltxv-i2v-api.json", 1)]
    [InlineData("wan2.2-ti2v-5b", "wan-video-fast-api.json", 0)]
    [InlineData("wan2.2-ti2v-5b", "wan-video-smoke-api.json", 1)]
    public void Supported_graphs_keep_exact_start_or_continuation_intent(string family, string template, int index)
    {
        var (contract, graph, clip) = Fixture(family, template, index);
        contract.RequireSubmittedClipClock(graph, clip);
        VideoSubmissionModels.RequireStartImage(graph, contract, clip.StartImageName!);
        Require(contract, graph, clip);
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("seed")]
    [InlineData("steps")]
    [InlineData("batch")]
    [InlineData("clip-prefix")]
    [InlineData("audio")]
    [InlineData("noise-off")]
    [InlineData("strength-zero")]
    [InlineData("strength-over")]
    [InlineData("strength-edge")]
    public void A_correct_start_image_edge_is_not_enough_to_authorize_changed_Ltx_clip_settings(string mutation)
    {
        var (contract, graph, clip) = Fixture("ltx-video", "ltxv-i2v-api.json", 0);
        JsonObject Input(string id) => graph["prompt"]![id]!["inputs"]!.AsObject();
        switch (mutation)
        {
            case "prompt": Input("4")["text"] = "Stale motion"; break;
            case "seed": Input("8")["noise_seed"] = clip.Seed + 1; break;
            case "steps": Input("12")["steps"] = clip.Steps + 1; break;
            case "batch": Input("6")["batch_size"] = 2; break;
            case "clip-prefix": Input("11")["filename_prefix"] = "LocalAI_videos/another_job_clip_1"; break;
            case "audio": Input("10")["audio"] = new JsonArray("15", 0); break;
            case "noise-off": Input("8")["add_noise"] = false; break;
            case "strength-zero": Input("6")["strength"] = 0d; break;
            case "strength-over": Input("6")["strength"] = 1.01d; break;
            case "strength-edge": Input("6")["strength"] = new JsonArray("12", 0); break;
        }
        contract.RequireSubmittedClipClock(graph, clip);
        VideoSubmissionModels.RequireStartImage(graph, contract, clip.StartImageName!);
        Assert.Throws<InvalidDataException>(() => Require(contract, graph, clip));
    }

    [Theory]
    [InlineData("seed")]
    [InlineData("batch")]
    [InlineData("denoise-zero")]
    [InlineData("prefix")]
    [InlineData("audio")]
    public void A_Wan_continuation_cannot_change_sampling_or_publish_a_different_clip(string mutation)
    {
        var (contract, graph, clip) = Fixture("wan2.2-ti2v-5b", "wan-video-fast-api.json", 1);
        JsonObject Input(string id) => graph["prompt"]![id]!["inputs"]!.AsObject();
        switch (mutation)
        {
            case "seed": Input("8")["seed"] = clip.Seed + 1; break;
            case "batch": Input("6")["batch_size"] = 4; break;
            case "denoise-zero": Input("8")["denoise"] = 0d; break;
            case "prefix": Input("11")["filename_prefix"] = "LocalAI_videos/PaRuX_fixture_clip_1"; break;
            case "audio": Input("10")["audio"] = null; break;
        }
        contract.RequireSubmittedClipClock(graph, clip);
        VideoSubmissionModels.RequireStartImage(graph, contract, clip.StartImageName!);
        Assert.Throws<InvalidDataException>(() => Require(contract, graph, clip));
    }

    [Theory]
    [InlineData("ltx-video", "ltxv-i2v-api.json", 0)]
    [InlineData("wan2.2-ti2v-5b", "wan-video-fast-api.json", 1)]
    public void Exact_motion_edges_do_not_authorize_an_ineffective_or_unreviewable_prompt_guidance(
        string family, string template, int index)
    {
        var (contract, graph, clip) = Fixture(family, template, index);
        var sampler = graph["prompt"]!["8"]!["inputs"]!.AsObject();
        foreach (var invalid in new JsonNode?[] { null, JsonValue.Create(0), JsonValue.Create(-0.25),
            JsonValue.Create(100.01), JsonValue.Create("3"), new JsonArray("12", 0) })
        {
            sampler["cfg"] = invalid;
            contract.RequireSubmittedClipClock(graph, clip);
            VideoSubmissionModels.RequireStartImage(graph, contract, clip.StartImageName!);
            var failure = Assert.Throws<InvalidDataException>(() => Require(contract, graph, clip));
            Assert.Contains("prompt guidance", failure.Message);
        }
        sampler.Remove("cfg");
        Assert.Throws<InvalidDataException>(() => Require(contract, graph, clip));
        foreach (double valid in new[] { 0.5, 1, 3.25, 100 })
        {
            sampler["cfg"] = valid;
            Require(contract, graph, clip);
        }
        sampler["cfg"] = JsonNode.Parse("1e400");
        Assert.Throws<InvalidDataException>(() => Require(contract, graph, clip));
    }

    [Fact]
    public void Shared_fresh_and_recovered_clip_route_checks_the_final_graph_before_queuing()
    {
        const string path = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, path));
        int method = source.IndexOf("private async Task<string> RunVideoClipAsync", StringComparison.Ordinal);
        int clock = source.IndexOf("contract.RequireSubmittedClipClock(request, clip);", method, StringComparison.Ordinal);
        int image = source.IndexOf("VideoSubmissionModels.RequireStartImage(request, contract, expectedName);", clock, StringComparison.Ordinal);
        int intent = source.IndexOf("contract.RequireSubmittedImageClipIntent(request, clip);", image, StringComparison.Ordinal);
        int accepted = source.IndexOf("observeSubmission?.Invoke(request);", image, StringComparison.Ordinal);
        Assert.True(method >= 0 && clock > method && image > clock && intent > image && accepted > intent);
        Assert.DoesNotContain("RunVideoWithCheckpointAsync", source[clock..accepted]);
    }

    private static (VideoFamilyContract Contract, JsonObject Graph, VideoClipSettings Clip) Fixture(
        string family, string template, int index)
    {
        var contract = VideoFamilyContracts.ForFamilyId(family)!;
        var graph = JsonNode.Parse(ConfigAssets.ReadEmbedded(template)!)!.AsObject();
        var clip = new VideoClipSettings("The camera follows the reference.", 42, 640, 352, 17, 12, 24,
            "fixture", index, index == 0 ? "reference.png" : "prior-clip-frame.png");
        contract.ApplyClip(graph, clip);
        return (contract, graph, clip);
    }

    private static void Require(VideoFamilyContract contract, JsonObject graph, VideoClipSettings clip)
    {
        // Reflection also lets the exact pre-change fixture prove the gate is missing.
        var gate = typeof(VideoFamilyContract).GetMethod("RequireSubmittedImageClipIntent",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(gate);
        try { gate.Invoke(contract, [graph, clip]); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException failure) { throw failure; }
    }
}
