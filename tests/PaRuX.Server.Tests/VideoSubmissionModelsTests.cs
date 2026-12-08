using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoSubmissionModelsTests
{
    [Fact]
    public void Wan_two_expert_attribution_uses_both_final_loader_values_and_survives_serialization()
    {
        const string template = "wan-video-14b-api.json";
        var contract = VideoFamilyContracts.Wan14B;
        var graph = Load(template);
        const string selectedHighNoise = "reviewed-high-noise.safetensors";
        const string finalLowNoise = "resolved-low-noise.safetensors";
        contract.ApplyCheckpoint(graph, new MediaCheckpointEffective("video", template, selectedHighNoise, true, [], null));
        Inputs(graph, "12")["unet_name"] = finalLowNoise;
        var models = new VideoSubmissionModels();
        models.Observe(graph, contract);
        var actual = Assert.IsType<VideoSubmissionModels.Checkpoints>(models.Confirmed);
        var planned = MediaJobProvenanceFactory.Create("ComfyUI", "runtime", "planned.safetensors", modelSelectionReason: "Initial candidate picked.");
        var provenance = MediaJobProvenanceFactory.WithSubmittedVideoModels(planned, actual.Primary, actual.Secondary);
        var roundTrip = JsonSerializer.Deserialize<MediaJobProvenance>(JsonSerializer.Serialize(MediaJobProvenanceFactory.Sanitize(provenance)))!;

        Assert.True(roundTrip.VideoCheckpointsObserved);
        Assert.Equal(selectedHighNoise, roundTrip.ModelFileName);
        Assert.Equal(finalLowNoise, roundTrip.SecondaryModelFileName);
        Assert.NotEqual(planned.ModelSelectionReason, roundTrip.ModelSelectionReason);
        Assert.Equal("planned.safetensors", planned.ModelFileName);
    }

    [Theory]
    [InlineData("changed.safetensors")]
    [InlineData("ltx-video-2b-v0.9.5.SAFETENSORS")]
    [InlineData("private/path.safetensors")]
    [InlineData(null)]
    public void Mixed_or_unobservable_clips_never_recover_a_single_job_attribution(string? replacement)
    {
        var contract = VideoFamilyContracts.Ltx;
        var text = Load("ltxv-t2v-api.json");
        var continuation = Load("ltxv-i2v-api.json");
        var models = new VideoSubmissionModels();
        models.Observe(text, contract);
        models.Observe(continuation, contract);
        Assert.Equal("ltx-video-2b-v0.9.5.safetensors", models.Confirmed?.Primary);
        Assert.Null(models.Confirmed?.Secondary);

        Inputs(continuation, "1")["ckpt_name"] = replacement;
        models.Observe(continuation, contract);
        models.Observe(text, contract);
        Assert.Null(models.Confirmed);
        var withoutWitness = MediaJobProvenanceFactory.WithSubmittedVideoModels(
            MediaJobProvenanceFactory.Create("ComfyUI", "runtime", "guessed.safetensors"), models.Confirmed?.Primary, models.Confirmed?.Secondary);
        Assert.False(withoutWitness.VideoCheckpointsObserved);
        Assert.Null(withoutWitness.ModelFileName);
        Assert.Null(withoutWitness.SecondaryModelFileName);
        Assert.Null(withoutWitness.ModelSelectionReason);
    }

    [Fact]
    public void A_missing_wrong_or_linked_second_expert_is_never_reported_as_a_complete_pair()
    {
        const string template = "wan-video-14b-api.json";
        var contract = VideoFamilyContracts.Wan14B;
        var graph = Load(template);
        graph["prompt"]!["12"]!["class_type"] = "VAELoader";
        var models = new VideoSubmissionModels();
        models.Observe(graph, contract);
        Assert.Null(models.Confirmed);
        graph["prompt"]!["12"]!["class_type"] = "UNETLoader";
        Inputs(graph, "12")["unet_name"] = new JsonArray("10", 0);
        models.Observe(graph, contract);
        Assert.Null(models.Confirmed);
        models.Observe(Load(template), contract);
        Assert.Null(models.Confirmed);
    }

    [Fact]
    public void A_converted_gguf_primary_is_read_from_the_actual_loader_class()
    {
        var graph = Load("wan-video-fast-api.json");
        graph["prompt"]!["1"]!["class_type"] = "UnetLoaderGGUF";
        Inputs(graph, "1")["unet_name"] = "verified.gguf";
        var models = new VideoSubmissionModels();
        models.Observe(graph, VideoFamilyContracts.Wan);
        Assert.Equal("verified.gguf", models.Confirmed?.Primary);
    }

    private static JsonObject Load(string template) => JsonNode.Parse(ConfigAssets.ReadEmbedded(template)!)!.AsObject();
    private static JsonObject Inputs(JsonObject graph, string id) => graph["prompt"]![id]!["inputs"]!.AsObject();
}
