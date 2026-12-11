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

    [Theory]
    [InlineData("wan-video-smoke-api.json")]
    [InlineData("wan-video-fast-api.json")]
    [InlineData("ltxv-t2v-api.json")]
    public void The_shipped_continuation_graphs_keep_the_same_bundle_across_variable_clip_inputs(string firstTemplate)
    {
        bool wan = firstTemplate.StartsWith("wan-", StringComparison.Ordinal);
        VideoFamilyContract contract = wan ? VideoFamilyContracts.Wan : VideoFamilyContracts.Ltx;
        JsonObject first = Load(firstTemplate);
        JsonObject next = Load(wan ? firstTemplate : "ltxv-i2v-api.json");
        next["client_id"] = "next-clip";
        Inputs(next, "4")["text"] = "another prompt";
        Inputs(next, "8")[wan ? "seed" : "noise_seed"] = 91;
        Inputs(next, "6")["length"] = 17;
        Inputs(next, "6")["width"] = 640;
        Inputs(next, "10")["fps"] = 24;
        Inputs(next, "11")["filename_prefix"] = "a-following-clip";
        JsonObject graph = next["prompt"]!.AsObject();
        if (!wan) Inputs(next, "14")["image"] = "new-image.png";
        else
        {
            graph["14"] = new JsonObject { ["class_type"] = "LoadImage", ["inputs"] = new JsonObject { ["image"] = "new.png" } };
            Inputs(next, "6")["start_image"] = new JsonArray("14", 0);
        }

        VideoSubmissionModels.Checkpoints captured = Assert.IsType<VideoSubmissionModels.Checkpoints>(
            VideoSubmissionModels.ReadContinuation(first, contract));
        Assert.Equal(64, captured.LoaderBundleSha256!.Length);
        var saved = JsonSerializer.Deserialize<VideoSubmissionModels.Checkpoints>(JsonSerializer.Serialize(captured));
        Assert.Equal(captured, saved);
        VideoSubmissionModels.RequireSameContinuationLoaders(next, contract,
            VideoSubmissionModels.RequireContinuationReceipt(saved, contract));
    }

    [Theory]
    [InlineData("clip")]
    [InlineData("vae")]
    [InlineData("dtype")]
    [InlineData("device")]
    [InlineData("format")]
    [InlineData("codec")]
    [InlineData("clip-link")]
    [InlineData("vae-link")]
    [InlineData("main-link")]
    [InlineData("unknown-loader")]
    [InlineData("unexpected-loader-input")]
    [InlineData("invalid-companion-unicode")]
    public void Same_primary_name_never_authorizes_a_changed_bundle_or_unbound_loader_closure(string change)
    {
        var contract = VideoFamilyContracts.Wan;
        var first = Load("wan-video-smoke-api.json");
        var saved = Assert.IsType<VideoSubmissionModels.Checkpoints>(VideoSubmissionModels.ReadContinuation(first, contract));
        var next = first.DeepClone().AsObject();
        switch (change)
        {
            case "clip": Inputs(next, "2")["clip_name"] = "alternate.safetensors"; break;
            case "vae": Inputs(next, "3")["vae_name"] = "other.safetensors"; break;
            case "dtype": Inputs(next, "1")["weight_dtype"] = "fp8_e4m3fn"; break;
            case "device": Inputs(next, "2")["device"] = "cpu"; break;
            case "format": Inputs(next, "11")["format"] = "webm"; break;
            case "codec": Inputs(next, "11")["codec"] = "vp9"; break;
            case "clip-link": Inputs(next, "4")["clip"] = new JsonArray("1", 1); break;
            case "vae-link": Inputs(next, "9")["vae"] = new JsonArray("1", 2); break;
            case "main-link": Inputs(next, "8")["model"] = new JsonArray("1", 0); break;
            case "unknown-loader": next["prompt"]!["42"] = new JsonObject { ["class_type"] = "LoraLoaderModelOnly" }; break;
            case "unexpected-loader-input": Inputs(next, "1")["option"] = "changed"; break;
            case "invalid-companion-unicode": Inputs(next, "2")["clip_name"] = "bad-\uD800.safetensors"; break;
        }
        // Public attribution still names the actual primary, not its companions.
        Assert.Equal(VideoSubmissionModels.Read(first, contract), VideoSubmissionModels.Read(next, contract));
        Assert.Throws<VideoContinuationLoaderException>(() =>
            VideoSubmissionModels.RequireSameContinuationLoaders(next, contract, saved));
    }

    [Theory]
    [InlineData(true, "exact")]
    [InlineData(false, "exact")]
    [InlineData(true, "previous-frame (1).png")]
    [InlineData(false, "previous-frame (1).png")]
    [InlineData(true, "missing-link")]
    [InlineData(false, "missing-link")]
    [InlineData(true, "wrong-frame")]
    [InlineData(false, "wrong-frame")]
    [InlineData(true, "wrong-port")]
    [InlineData(false, "wrong-port")]
    [InlineData(true, "detached-latent")]
    [InlineData(false, "detached-latent")]
    [InlineData(true, "detached-save")]
    [InlineData(false, "detached-save")]
    [InlineData(true, "nested-name")]
    [InlineData(false, "annotated-name")]
    public void The_final_image_graph_must_consume_the_exact_uploaded_frame(bool wan, string scenario)
    {
        VideoFamilyContract contract = wan ? VideoFamilyContracts.Wan : VideoFamilyContracts.Ltx;
        JsonObject request = Load(wan ? "wan-video-smoke-api.json" : "ltxv-i2v-api.json");
        string file = scenario switch
        {
            "previous-frame (1).png" => scenario,
            "nested-name" => "other/frame.png",
            "annotated-name" => "frame.png [temp]",
            _ => "selected-frame.png"
        };
        string loader = Assert.IsType<string>(contract.ApplyStartImage(request, file));
        VideoNodeInput input = contract.StartImageLatent;
        switch (scenario)
        {
            case "missing-link": Inputs(request, input.Node).Remove(input.Input); break;
            case "wrong-frame": Inputs(request, loader)["image"] = "previous-frame.png"; break;
            case "wrong-port": Inputs(request, input.Node)[input.Input] = new JsonArray(loader, 1); break;
            case "detached-latent": Inputs(request, "8")["latent_image"] = new JsonArray("12", 0); break;
            case "detached-save": Inputs(request, "11")["video"] = new JsonArray("13", 0); break;
        }
        if (scenario is "exact" or "previous-frame (1).png")
            VideoSubmissionModels.RequireStartImage(request, contract, file);
        else
            Assert.Throws<InvalidDataException>(() => VideoSubmissionModels.RequireStartImage(request, contract, file));
    }

    [Fact]
    public void Legacy_names_only_receipts_are_readable_but_cannot_authorize_new_clips()
    {
        const string prior = """{"Primary":"old.safetensors","Secondary":null}""";
        var old = Assert.IsType<VideoSubmissionModels.Checkpoints>(
            JsonSerializer.Deserialize<VideoSubmissionModels.Checkpoints>(prior));
        Assert.Equal("old.safetensors", old.Primary);
        Assert.Null(old.LoaderBundleSha256);
        Assert.Throws<VideoContinuationLoaderException>(() =>
            VideoSubmissionModels.RequireContinuationReceipt(old, VideoFamilyContracts.Wan));
    }

    private static JsonObject Load(string template) => JsonNode.Parse(ConfigAssets.ReadEmbedded(template)!)!.AsObject();
    private static JsonObject Inputs(JsonObject graph, string id) => graph["prompt"]![id]!["inputs"]!.AsObject();
}
