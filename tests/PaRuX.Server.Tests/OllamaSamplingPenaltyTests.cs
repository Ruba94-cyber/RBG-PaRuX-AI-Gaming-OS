using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaSamplingPenaltyTests
{
    [Theory]
    [InlineData(false, 0.125)]
    [InlineData(true, 0.875)]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.0)]
    public void Typical_p_preserves_an_explicit_probability_without_changing_other_samplers(bool generate, double typical)
    {
        string body = Body(JsonSerializer.Serialize(new { typical_p = typical, top_p = 0.75, min_p = 0.125 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(typical, request.RootElement.GetProperty("typical_p").GetDouble());
        Assert.Equal(0.75, request.RootElement.GetProperty("top_p").GetDouble());
        Assert.Equal(0.125, request.RootElement.GetProperty("min_p").GetDouble());
        Assert.False(request.RootElement.TryGetProperty("samplers", out _));
    }

    [Theory]
    [InlineData("""{"typical_p":0}""")]
    [InlineData("""{"typical_p":1e-100}""")]
    [InlineData("""{"typical_p":-0.01}""")]
    [InlineData("""{"typical_p":1.01}""")]
    [InlineData("""{"typical_p":1e400}""")]
    [InlineData("""{"typical_p":"0.5"}""")]
    [InlineData("""{"typical_p":false}""")]
    [InlineData("""{"Typical_p":0.5}""")]
    [InlineData("""{"typical_p":0.5,"typical_p":0.75}""")]
    public void Unsupported_typical_p_is_not_translated(string options)
    {
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(Body(options, false), "local-model", false));
        Assert.Contains("typical_p", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"typical_p":null}""")]
    [InlineData("{}")]
    public void An_unspecified_typical_p_does_not_override_provider_default(string options)
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body(options, true), "local-model", true));
        Assert.False(request.RootElement.TryGetProperty("typical_p", out _));
    }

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
        Assert.Contains("top_k", options);
        Assert.Contains("min_p", options);
        Assert.Contains("typical_p", options);
        Assert.Contains("repeat_penalty", options);
        Assert.Contains("repeat_last_n", options);
        Assert.DoesNotContain("num_ctx", options);
        Assert.False(capability.GetProperty("chat").GetProperty("keep_alive").GetBoolean());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 64)]
    [InlineData(false, 131072)]
    [InlineData(true, null)]
    public void Repeat_window_is_exact_and_independent_of_other_penalties(bool generate, int? window)
    {
        string body = Body(JsonSerializer.Serialize(new { repeat_last_n = window, repeat_penalty = 1.15,
            frequency_penalty = 0.25 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(window.HasValue, request.RootElement.TryGetProperty("repeat_last_n", out var returned));
        if (window.HasValue) Assert.Equal(window.Value, returned.GetInt32());
        Assert.Equal(1.15, request.RootElement.GetProperty("repeat_penalty").GetDouble());
        Assert.Equal(0.25, request.RootElement.GetProperty("frequency_penalty").GetDouble());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-2")]
    [InlineData("131073")]
    [InlineData("2147483648")]
    [InlineData("1.5")]
    [InlineData("\"64\"")]
    [InlineData("true")]
    public void Unsupported_repeat_windows_do_not_translate(string window)
    {
        var error = Assert.ThrowsAny<Exception>(() => OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body($$"""{"repeat_last_n":{{window}}}""", generate: false), "local-model", generate: false));
        Assert.Contains("options.repeat_last_n must be an integer from 0 to 131072", error.Message);
    }

    [Theory]
    [InlineData(false, -1, false)]
    [InlineData(true, -1, true)]
    [InlineData(false, 0, true)]
    [InlineData(true, 42, false)]
    [InlineData(false, int.MaxValue, false)]
    public void Native_seed_preserves_random_sentinel_and_deterministic_integers(bool generate, int seed, bool stream)
    {
        string body = Body(JsonSerializer.Serialize(new { seed, num_predict = 12 }), generate);
        body = body.Insert(1, stream ? "\"stream\":true," : "\"stream\":false,");
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(seed, request.RootElement.GetProperty("seed").GetInt32());
        Assert.Equal(12, request.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.False(request.RootElement.GetProperty("stream").GetBoolean()); // Dispatch sets streaming separately.
    }

    [Theory]
    [InlineData("-2")]
    [InlineData("2147483648")]
    [InlineData("-1.25")]
    [InlineData("\"-1\"")]
    [InlineData("true")]
    public void Invalid_native_seed_is_rejected_without_coercion(string seed)
    {
        string body = Body($$"""{"seed":{{seed}}}""", generate: false);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: false));
        Assert.Contains("options.seed", error.Message);
    }

    [Fact]
    public void Null_native_seed_does_not_override_provider_default()
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body("""{"seed":null}""", generate: true), "local-model", generate: true));
        Assert.False(request.RootElement.TryGetProperty("seed", out _));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 40)]
    [InlineData(true, 17)]
    [InlineData(false, int.MaxValue)]
    public void Native_top_k_is_forwarded_to_the_managed_sampler_without_coercion(bool generate, int topK)
    {
        string body = Body(JsonSerializer.Serialize(new { top_k = topK, top_p = 0.8 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(topK, request.RootElement.GetProperty("top_k").GetInt32());
        Assert.Equal(0.8, request.RootElement.GetProperty("top_p").GetDouble());
    }

    [Theory]
    [InlineData(false, "-1")]
    [InlineData(true, "2147483648")]
    [InlineData(false, "1.5")]
    [InlineData(true, "\"40\"")]
    [InlineData(false, "true")]
    [InlineData(true, "[]")]
    public void Invalid_native_top_k_is_refused_before_dispatch(bool generate, string topK)
    {
        string body = Body($$"""{"top_k":{{topK}}}""", generate);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Contains("options.top_k must be a non-negative integer", error.Message);
    }

    [Theory]
    [InlineData(false, "{}")]
    [InlineData(true, """{"top_k":null}""")]
    public void Missing_or_null_top_k_keeps_managed_provider_default(bool generate, string options)
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body(options, generate), "local-model", generate));
        Assert.False(request.RootElement.TryGetProperty("top_k", out _));
    }

    [Theory]
    [InlineData(false, 0.0)]
    [InlineData(true, 0.0)]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.0)]
    [InlineData(false, 0.57)]
    [InlineData(true, 0.25)]
    public void Native_top_p_preserves_inclusive_probability_bounds_and_fractional_values(bool generate, double topP)
    {
        string body = Body(JsonSerializer.Serialize(new { top_p = topP, temperature = 0.3 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(topP, request.RootElement.GetProperty("top_p").GetDouble());
        Assert.Equal(0.3, request.RootElement.GetProperty("temperature").GetDouble());
    }

    [Theory]
    [InlineData(false, "-0.001")]
    [InlineData(true, "-0.001")]
    [InlineData(false, "1.001")]
    [InlineData(true, "1.001")]
    [InlineData(false, "1e300")]
    [InlineData(true, "1e400")]
    [InlineData(false, "\"0.4\"")]
    [InlineData(true, "true")]
    [InlineData(false, "[]")]
    [InlineData(true, "{}")]
    public void Invalid_native_top_p_is_refused_without_coercion(bool generate, string topP)
    {
        string body = Body($$"""{"top_p":{{topP}}}""", generate);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal("options.top_p must be a finite number from 0 to 1", error.Message);
    }

    [Theory]
    [InlineData(false, "{}")]
    [InlineData(true, "{}")]
    [InlineData(false, """{"top_p":null}""")]
    [InlineData(true, """{"top_p":null}""")]
    public void Missing_or_null_top_p_keeps_managed_provider_default(bool generate, string options)
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body(options, generate), "local-model", generate));
        Assert.False(request.RootElement.TryGetProperty("top_p", out _));
    }

    [Theory]
    [InlineData(false, 0.0)]
    [InlineData(true, 0.0)]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.0)]
    [InlineData(false, 0.15)]
    [InlineData(true, 0.85)]
    public void Native_min_p_preserves_explicit_values_without_replacing_top_p(bool generate, double minP)
    {
        string body = Body(JsonSerializer.Serialize(new { min_p = minP, top_p = 0.6 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(minP, request.RootElement.GetProperty("min_p").GetDouble());
        Assert.Equal(0.6, request.RootElement.GetProperty("top_p").GetDouble());
    }

    [Theory]
    [InlineData(false, "-0.01")]
    [InlineData(true, "-0.01")]
    [InlineData(false, "1.01")]
    [InlineData(true, "1.01")]
    [InlineData(false, "1e300")]
    [InlineData(true, "1e400")]
    [InlineData(false, "\"0.4\"")]
    [InlineData(true, "false")]
    [InlineData(false, "[]")]
    [InlineData(true, "{}")]
    public void Invalid_native_min_p_is_refused_without_coercion(bool generate, string minP)
    {
        string body = Body($$"""{"min_p":{{minP}}}""", generate);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal("options.min_p must be a finite number from 0 to 1", error.Message);
    }

    [Theory]
    [InlineData(false, "{}")]
    [InlineData(true, "{}")]
    [InlineData(false, """{"min_p":null}""")]
    [InlineData(true, """{"min_p":null}""")]
    public void Missing_or_null_min_p_keeps_managed_provider_default(bool generate, string options)
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body(options, generate), "local-model", generate));
        Assert.False(request.RootElement.TryGetProperty("min_p", out _));
    }

    [Theory]
    [InlineData(false, 0.01)]
    [InlineData(true, 100.0)]
    [InlineData(true, 1.0)]
    [InlineData(false, 1.15)]
    [InlineData(false, 0.9)]
    public void Native_repetition_penalty_preserves_the_explicit_factor_and_other_penalties(bool generate, double factor)
    {
        string body = Body(JsonSerializer.Serialize(new { repeat_penalty = factor, frequency_penalty = 0.6 }), generate);
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal(factor, request.RootElement.GetProperty("repeat_penalty").GetDouble());
        Assert.Equal(0.6, request.RootElement.GetProperty("frequency_penalty").GetDouble());
        Assert.False(request.RootElement.TryGetProperty("repeat_last_n", out _));
    }

    [Theory]
    [InlineData(false, "0")]
    [InlineData(true, "-1")]
    [InlineData(false, "0.001")]
    [InlineData(true, "101")]
    [InlineData(false, "1e400")]
    [InlineData(true, "\"1.1\"")]
    [InlineData(false, "false")]
    [InlineData(true, "[]")]
    public void Native_repetition_penalty_rejects_non_numeric_or_unbounded_factors(bool generate, string factor)
    {
        string body = Body($$"""{"repeat_penalty":{{factor}}}""", generate);
        var error = Assert.ThrowsAny<Exception>(() =>
            OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Equal("options.repeat_penalty must be a finite number from 0.01 to 100", error.Message);
    }

    [Theory]
    [InlineData(false, "{}")]
    [InlineData(true, """{"repeat_penalty":null}""")]
    public void Missing_or_null_repetition_penalty_keeps_the_managed_sampler_default(bool generate, string options)
    {
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            Body(options, generate), "local-model", generate));
        Assert.False(request.RootElement.TryGetProperty("repeat_penalty", out _));
    }

    private static string Body(string options, bool generate) => generate
        ? $$"""{"prompt":"A greeting","options":{{options}}}"""
        : $$"""{"messages":[{"role":"user","content":"A greeting"}],"options":{{options}}}""";
}
