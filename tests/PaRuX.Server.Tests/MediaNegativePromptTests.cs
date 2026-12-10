using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaNegativePromptTests
{
    private static JsonObject Load(string template) =>
        JsonNode.Parse(ConfigAssets.ReadEmbedded(template)
            ?? throw new InvalidDataException("Missing embedded image template"))!.AsObject();

    [Theory]
    [InlineData("sdxl-checkpoint-api.json", "5", "text")]
    [InlineData("chroma-api.json", "5", "text")]
    [InlineData("qwen-image-api.json", "5", "text")]
    [InlineData("qwen-image-2.1-api.json", "4", "negative_prompt")]
    public void Supported_graph_appends_exclusions_without_changing_positive_prompt_or_sampler(
        string template, string node, string field)
    {
        JsonObject request = Load(template);
        JsonNode prompt = request["prompt"]!;
        JsonNode sampler = MediaImageGraph.FindSamplerInputs(prompt.AsObject())!.DeepClone();
        string positiveField = node == "4" ? "prompt" : "text";
        string positive = prompt["4"]!["inputs"]![positiveField]!.GetValue<string>();
        string old = prompt[node]!["inputs"]![field]!.GetValue<string>();
        MediaNegativePrompt.Apply(request, "  blurred background  ");
        Assert.Equal(string.IsNullOrWhiteSpace(old) ? "blurred background" : old.TrimEnd() + ", blurred background",
            prompt[node]!["inputs"]![field]!.GetValue<string>());
        Assert.Equal(positive, prompt["4"]!["inputs"]![positiveField]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(sampler, MediaImageGraph.FindSamplerInputs(prompt.AsObject())));
    }

    [Theory]
    [InlineData("z-image-smoke-api.json")]
    [InlineData("flux1-schnell-api.json")]
    [InlineData("flux1-api.json")]
    public void Distilled_cfg_one_models_refuse_nonempty_negative_prompt_but_blank_is_noop(string template)
    {
        JsonObject request = Load(template);
        JsonNode original = request.DeepClone();
        MediaNegativePrompt.Apply(request, "  ");
        Assert.True(JsonNode.DeepEquals(original, request));
        InvalidDataException refusal = Assert.Throws<InvalidDataException>(() => MediaNegativePrompt.Apply(request, "blur"));
        Assert.True(MediaNegativePromptInput.IsGraphRefusal(new MediaJobRequest { NegativePrompt = "blur" }, refusal.Message));
        Assert.True(JsonNode.DeepEquals(original, request));
    }

    [Fact]
    public void Sampler_override_to_cfg_one_is_refused_even_on_a_supported_family()
    {
        var request = Load("sdxl-checkpoint-api.json");
        MediaImageGraph.ApplySampling(request, new MediaSamplingHint(4, 1.0, null, null));
        Assert.Throws<InvalidDataException>(() => MediaNegativePrompt.Apply(request, "blur"));
    }

    [Fact]
    public void Shared_positive_conditioning_is_never_overwritten()
    {
        var request = Load("sdxl-checkpoint-api.json");
        var sampler = MediaImageGraph.FindSamplerInputs(request["prompt"]!.AsObject())!;
        sampler["negative"] = sampler["positive"]!.DeepClone();
        var original = request.DeepClone();
        Assert.Throws<InvalidDataException>(() => MediaNegativePrompt.Apply(request, "blur"));
        Assert.True(JsonNode.DeepEquals(original, request));
    }

    [Theory]
    [InlineData("video")]
    [InlineData("edit")]
    [InlineData("img2img")]
    [InlineData("inpaint")]
    [InlineData("upscale")]
    [InlineData("custom")]
    [InlineData("imported")]
    public void Explicit_negative_text_on_unsupported_job_types_is_refused(string type)
    {
        Assert.Throws<InvalidDataException>(() =>
            MediaNegativePrompt.ValidateRequest(new MediaJobRequest { NegativePrompt = "blur" }, type));
        MediaNegativePrompt.ValidateRequest(new MediaJobRequest(), type);
    }

    [Fact]
    public void Text_limits_apply_to_whitespace_and_control_characters()
    {
        Assert.Null(MediaNegativePrompt.Normalize(null));
        Assert.Null(MediaNegativePrompt.Normalize(" \t "));
        Assert.Equal("blur", MediaNegativePrompt.Normalize(" blur "));
        Assert.Equal(2000, MediaNegativePrompt.Normalize(new string('x', 2000))!.Length);
        Assert.Throws<InvalidDataException>(() => MediaNegativePrompt.Normalize(new string(' ', 2001)));
        Assert.Throws<InvalidDataException>(() => MediaNegativePrompt.Normalize("bad\0text"));
    }
}
