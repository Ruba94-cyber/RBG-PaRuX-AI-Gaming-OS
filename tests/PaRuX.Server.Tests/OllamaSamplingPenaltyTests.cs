using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaSamplingPenaltyTests
{
    [Theory]
    [InlineData(false, -2.0, 2.0)]
    [InlineData(true, 2.0, -2.0)]
    [InlineData(false, -0.75, 0.6)]
    [InlineData(true, 0.0, 0.0)]
    public void Chat_and_generate_forward_each_supported_penalty_without_coercion(bool generate,
        double frequency, double presence)
    {
        string body = Body(JsonSerializer.Serialize(new { frequency_penalty = frequency, presence_penalty = presence }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(frequency, request.RootElement.GetProperty("frequency_penalty").GetDouble());
        Assert.Equal(presence, request.RootElement.GetProperty("presence_penalty").GetDouble());
        Assert.False(request.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("frequency_penalty", "2.001")]
    [InlineData("presence_penalty", "-2.001")]
    [InlineData("frequency_penalty", "\"0.2\"")]
    [InlineData("presence_penalty", "true")]
    [InlineData("presence_penalty", "1e300")]
    [InlineData("frequency_penalty", "1e400")]
    public void Unsupported_penalty_values_fail_before_dispatch(string field, string input)
    {
        string body = Body($$"""{"{{field}}":{{input}}}""", generate: false);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: false));
        Assert.Contains("options." + field, error.Message);
        Assert.Contains("from -2 to 2", error.Message);
    }

    [Fact]
    public void Null_penalties_leave_the_provider_default_unmodified()
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body("""{"frequency_penalty":null,"presence_penalty":null,"temperature":0.2}""", generate: true),
            "local-model", generate: true));
        Assert.False(request.RootElement.TryGetProperty("frequency_penalty", out _));
        Assert.False(request.RootElement.TryGetProperty("presence_penalty", out _));
        Assert.Equal(0.2, request.RootElement.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public void Capability_discovery_exposes_both_options_without_enabling_residency_changes()
    {
        var capability = JsonSerializer.SerializeToElement(OllamaCompatibilityEndpoints.BuildCapabilityContract());
        string?[] options = capability.GetProperty("options").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.Contains("frequency_penalty", options);
        Assert.Contains("presence_penalty", options);
        Assert.DoesNotContain("num_ctx", options);
        Assert.False(capability.GetProperty("chat").GetProperty("keep_alive").GetBoolean());
    }

    private static string Body(string options, bool generate) => generate
        ? $$"""{"prompt":"A greeting","options":{{options}}}"""
        : $$"""{"messages":[{"role":"user","content":"A greeting"}],"options":{{options}}}""";
}
