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
}
