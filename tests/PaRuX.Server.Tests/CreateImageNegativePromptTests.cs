using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateImageNegativePromptTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  \t\n ")]
    public void Blank_exclusions_preserve_default_graph_input(string raw)
    {
        Assert.True(MediaNegativePromptInput.TryNormalize(raw, out string? text));
        Assert.Null(text);
        Assert.Equal(new MediaJobRequest().NegativePrompt, new MediaJobRequest { NegativePrompt = text }.NegativePrompt);
    }

    [Fact]
    public void Literal_exclusions_survive_the_exact_media_request_wire_format()
    {
        const string literal = "café, (extra fingers:1.2)\r\n文字 🎨";
        Assert.True(MediaNegativePromptInput.TryNormalize("  " + literal + "\t ", out string? text));
        var request = new MediaJobRequest { Prompt = "A landscape", NegativePrompt = text, Seed = 42 };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        MediaJobRequest wire = JsonSerializer.Deserialize<MediaJobRequest>(JsonSerializer.Serialize(request, options), options)!;
        Assert.Equal(literal, wire.NegativePrompt);
        Assert.Equal("A landscape", wire.Prompt);
        Assert.Equal(42L, wire.Seed);
        Assert.Null(wire.MediaModelId);
    }

    [Fact]
    public void Invalid_or_oversized_exclusions_are_not_truncated_or_replaced()
    {
        Assert.True(MediaNegativePromptInput.TryNormalize(new string('x', 2000), out string? full));
        Assert.Equal(2000, full!.Length);
        foreach (string invalid in new[] { new string(' ', 2001), "x\0y", "\uD800x", "x\uDC00" })
        {
            Assert.False(MediaNegativePromptInput.TryNormalize(invalid, out string? refused));
            Assert.Null(refused);
        }
    }

    [Fact]
    public void Only_the_exact_core_graph_refusal_for_image_exclusions_gets_specific_guidance()
    {
        var request = new MediaJobRequest { NegativePrompt = "blur" };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string rejected = JsonSerializer.Serialize(new { error = MediaNegativePromptInput.UnsupportedGraphMessage }, options);
        var status = JsonSerializer.Deserialize<MediaJobStatus>(rejected, options);
        Assert.True(MediaNegativePromptInput.IsGraphRefusal(request, status?.Error));
        Assert.False(MediaNegativePromptInput.IsGraphRefusal(request, "The selected image workflow cannot be validated."));
        Assert.False(MediaNegativePromptInput.IsGraphRefusal(request, status?.Error + " "));
        Assert.False(MediaNegativePromptInput.IsGraphRefusal(new MediaJobRequest(), status?.Error));
        Assert.False(MediaNegativePromptInput.IsGraphRefusal(new MediaJobRequest { Type = "edit", NegativePrompt = "blur" }, status?.Error));
    }
}
