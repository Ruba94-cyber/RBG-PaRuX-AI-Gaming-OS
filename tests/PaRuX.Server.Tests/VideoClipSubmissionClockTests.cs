using System.Text.Json.Nodes;

using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoClipSubmissionClockTests
{
    [Theory]
    [InlineData("wan2.2-ti2v-5b", "wan-video-smoke-api.json", null)]
    [InlineData("wan2.2-ti2v-5b", "wan-video-fast-api.json", "prior.png")]
    [InlineData("ltx-video", "ltxv-t2v-api.json", null)]
    [InlineData("ltx-video", "ltxv-i2v-api.json", "prior.png")]
    [InlineData("wan2.2-14b", "wan-video-14b-api.json", null)]
    public void The_shipped_final_clip_preserves_the_planned_clock(string family, string template, string? startImage)
    {
        var contract = VideoFamilyContracts.ForFamilyId(family)!;
        var (request, clip) = Configure(contract, template, startImage);
        contract.RequireSubmittedClipClock(request, clip);
    }

    [Theory]
    [InlineData("width")]
    [InlineData("height")]
    [InlineData("length")]
    [InlineData("display-rate")]
    [InlineData("conditioning-rate")]
    [InlineData("missing-rate")]
    [InlineData("quoted-rate")]
    [InlineData("connected-width")]
    [InlineData("wrong-type-height")]
    [InlineData("missing-latent")]
    public void A_mutated_final_graph_cannot_implicitly_change_the_planned_clip(string mutation)
    {
        var contract = VideoFamilyContracts.Ltx;
        var (request, clip) = Configure(contract, "ltxv-i2v-api.json", "selected.png");
        JsonObject graph = request["prompt"]!.AsObject();
        switch (mutation)
        {
            case "width": graph["6"]!["inputs"]!["width"] = clip.Width - 32; break;
            case "height": graph["6"]!["inputs"]!["height"] = clip.Height - 32; break;
            case "length": graph["6"]!["inputs"]!["length"] = clip.FrameCount + 8; break;
            case "display-rate": graph["10"]!["inputs"]!["fps"] = clip.Fps + 1d; break;
            case "conditioning-rate": graph["7"]!["inputs"]!["frame_rate"] = clip.Fps + 0.125d; break;
            case "missing-rate": graph["7"]!["inputs"]!.AsObject().Remove("frame_rate"); break;
            case "quoted-rate": graph["10"]!["inputs"]!["fps"] = "24"; break;
            case "connected-width": graph["6"]!["inputs"]!["width"] = new JsonArray("10", 0); break;
            case "wrong-type-height": graph["6"]!["inputs"]!["height"] = new JsonObject(); break;
            case "missing-latent": graph.Remove("6"); break;
        }
        Assert.Throws<InvalidDataException>(() => contract.RequireSubmittedClipClock(request, clip));
    }

    [Theory]
    [InlineData("swap")]
    [InlineData("repeat-high")]
    [InlineData("unreviewed-low")]
    [InlineData("unreviewed-encoder")]
    [InlineData("other-vae")]
    [InlineData("high-bypassed")]
    [InlineData("low-bypassed")]
    [InlineData("wrong-port")]
    [InlineData("other-loader")]
    [InlineData("new-edge")]
    [InlineData("wrong-split")]
    [InlineData("extra-batch")]
    [InlineData("weight-dtype")]
    [InlineData("different-tuning")]
    public void Two_expert_submission_refuses_unreviewed_roles_and_runtime_shape(string mutation)
    {
        var contract = VideoFamilyContracts.Wan14B;
        var (request, clip) = Configure(contract, "wan-video-14b-api.json", null);
        JsonObject graph = request["prompt"]!.AsObject();
        JsonObject Inputs(string node) => graph[node]!["inputs"]!.AsObject();
        switch (mutation)
        {
            case "swap":
                (string? high, string? low) = ((string?)Inputs("1")["unet_name"], (string?)Inputs("12")["unet_name"]);
                Inputs("1")["unet_name"] = low;
                Inputs("12")["unet_name"] = high;
                break;
            case "repeat-high": Inputs("12")["unet_name"] = Inputs("1")["unet_name"]!.DeepClone(); break;
            case "unreviewed-low": Inputs("12")["unet_name"] = "other_low_noise.safetensors"; break;
            case "unreviewed-encoder": Inputs("2")["clip_name"] = "other_encoder.safetensors"; break;
            case "other-vae": Inputs("3")["vae_name"] = "wan2.2_vae.safetensors"; break;
            case "high-bypassed": Inputs("14")["latent_image"] = new JsonArray("6", 0); break;
            case "low-bypassed": Inputs("9")["samples"] = new JsonArray("8", 0); break;
            case "wrong-port": Inputs("14")["latent_image"] = new JsonArray("8", 1); break;
            case "other-loader": graph["12"]!["class_type"] = "UnetLoaderGGUF"; break;
            case "new-edge": Inputs("8")["cfg"] = new JsonArray("7", 0); Inputs("14")["cfg"] = new JsonArray("7", 0); break;
            case "wrong-split": Inputs("14")["start_at_step"] = clip.Steps / 2 + 1; break;
            case "extra-batch": Inputs("6")["batch_size"] = 2; break;
            case "weight-dtype": Inputs("1")["weight_dtype"] = "fp8_e4m3fn"; break;
            case "different-tuning": Inputs("14")["cfg"] = 4.0; break;
        }
        var error = Assert.Throws<InvalidDataException>(() => contract.RequireSubmittedClipClock(request, clip));
        Assert.Contains("expert roles", error.Message);
        Assert.Contains("No clip was submitted", error.Message);
    }

    [Fact]
    public void Two_expert_submission_keeps_reviewed_roles_with_matching_scalar_tuning()
    {
        var contract = VideoFamilyContracts.Wan14B;
        var (request, clip) = Configure(contract, "wan-video-14b-api.json", null);
        request["prompt"]!["5"]!["inputs"]!["text"] = "updated negative prompt";
        request["prompt"]!["8"]!["inputs"]!["cfg"] = 4.0;
        request["prompt"]!["14"]!["inputs"]!["cfg"] = 4.0;
        contract.RequireSubmittedClipClock(request, clip);
    }

    [Fact]
    public void The_fixed_rate_family_rejects_the_original_requested_rate()
    {
        var contract = VideoFamilyContracts.Wan14B;
        var (request, clip) = Configure(contract, "wan-video-14b-api.json", null);
        request["prompt"]!["10"]!["inputs"]!["fps"] = (double)clip.Fps;
        Assert.Throws<InvalidDataException>(() => contract.RequireSubmittedClipClock(request, clip));
    }

    [Fact]
    public void The_common_live_and_resume_path_checks_the_clock_after_preflight_and_before_post()
    {
        const string relative = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string runner = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int resume = runner.IndexOf("ResumeVideoAfterRestartAsync", StringComparison.Ordinal);
        int common = runner.IndexOf("private async Task<string> RunVideoClipAsync", resume, StringComparison.Ordinal);
        Assert.True(resume >= 0 && common > resume);
        Assert.Contains("await RunVideoClipAsync(", runner[..resume]);
        Assert.Contains("await RunVideoClipAsync(", runner[resume..common]);
        int callback = runner.IndexOf("observeSubmission: request =>", common, StringComparison.Ordinal);
        int guard = runner.IndexOf("contract.RequireSubmittedClipClock(request, clip);", callback, StringComparison.Ordinal);
        int receive = runner.IndexOf("internal async Task<string> SubmitAndWaitAsync", callback, StringComparison.Ordinal);
        Assert.True(callback > common && guard > callback && receive > guard);
        int preflight = runner.IndexOf("await ComfyLivePreflight.EnsureSubmittableAsync", receive, StringComparison.Ordinal);
        int invoke = runner.IndexOf("observeSubmission?.Invoke(request);", preflight, StringComparison.Ordinal);
        int post = runner.IndexOf("Http.PostAsync(new Uri(CurrentComfyUiBaseAddress, \"prompt\")", invoke, StringComparison.Ordinal);
        Assert.True(preflight > receive && invoke > preflight && post > invoke);
    }

    private static (JsonObject, VideoClipSettings) Configure(VideoFamilyContract contract, string template, string? image)
    {
        var request = JsonNode.Parse(ConfigAssets.ReadEmbedded(template)!)!.AsObject();
        var clip = new VideoClipSettings("sample", 123, 640, 352, 17, 20, 24, "fixture", 0, image);
        contract.ApplyClip(request, clip);
        return (request, clip);
    }
}
