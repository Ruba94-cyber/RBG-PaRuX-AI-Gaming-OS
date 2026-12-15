using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaShowDetailsTests
{
    [Theory]
    [InlineData("candidate.gguf", false, "gguf")]
    [InlineData("candidate.GGUF", false, "gguf")]
    [InlineData("candidate.safetensors", false, "")]
    [InlineData("candidate.gguf.disabled", false, "")]
    [InlineData(null, false, "")]
    [InlineData(null, true, "onnx")]
    public void Show_reports_only_the_configured_container_with_no_model_or_path_details(
        string? configuredPath, bool embedding, string expectedFormat)
    {
        var details = OllamaShowDetails.ForConfiguredRoute(configuredPath, embedding);
        JsonElement json = JsonSerializer.SerializeToElement(details);
        Assert.Equal("parux", json.GetProperty("family").GetString());
        Assert.Equal(expectedFormat, json.GetProperty("format").GetString());
        Assert.Equal(string.Empty, json.GetProperty("parameter_size").GetString());
        Assert.Equal(3, json.EnumerateObject().Count());
    }

    [Theory]
    [InlineData("candidate.GGUF", "gguf")]
    [InlineData("candidate.gguf.disabled", null)]
    [InlineData(null, null)]
    public void Tags_reports_only_a_known_configured_container_without_exposing_a_filename(
        string? configuredPath, string? expectedFormat)
    {
        var entry = new LocalApiServerService.LocalApiModel(
            "parux-fixture", "model", 0, "parux", configuredPath) { ModelPath = configuredPath };
        JsonElement row = JsonSerializer.SerializeToElement(
            OllamaCompatibilityEndpoints.BuildTags([entry])).GetProperty("models")[0];

        Assert.Equal("parux-fixture", row.GetProperty("model").GetString());
        var details = row.GetProperty("details");
        Assert.Equal(expectedFormat, details.TryGetProperty("format", out var format) ? format.GetString() : null);
        Assert.Equal(new[] { "name", "model", "details" }, row.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain("candidate", row.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }
}
