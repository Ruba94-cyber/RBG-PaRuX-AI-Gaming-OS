using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaGeneratePreloadTests
{
    [Theory]
    [InlineData("""{"model":"local-model"}""")]
    [InlineData("""{"model":"local-model","prompt":"","stream":true}""")]
    [InlineData("""{"model":"local-model","prompt":"","stream":false}""")]
    [InlineData("""{"model":"local-model","prompt":null,"stream":false}""")]
    [InlineData("""{"model":"local-model","prompt":"","system":"fixture","images":[],"stream":false}""")]
    public async Task Local_preload_request_is_refused_before_completion_dispatch(string body)
    {
        var handler = typeof(OllamaCompatibilityEndpoints).GetMethod("AnswerAsync",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        using var services = new ServiceCollection().BuildServiceProvider();
        using var output = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = output;

        // No gateway was supplied: reaching any dispatch would fail the test.
        await (Task)handler.Invoke(null, new object?[] { body, context.Response, null, true, CancellationToken.None,
            OllamaRequestDuration.Start() })!;

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.StartsWith("application/json", context.Response.ContentType);
        using JsonDocument json = JsonDocument.Parse(output.ToArray());
        Assert.Contains("preload", json.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.False(json.RootElement.TryGetProperty("done", out _));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("fixture prompt")]
    public void Nonempty_prompt_is_forwarded_without_trimming(string prompt)
    {
        string body = JsonSerializer.Serialize(new { prompt, system = "fixture system" });
        var translated = JsonNode.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: true))!;

        Assert.Equal("fixture system", translated["messages"]![0]!["content"]!.GetValue<string>());
        Assert.Equal(prompt, translated["messages"]![1]!["content"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"prompt":42}""", "'prompt' must be a string")]
    [InlineData("""{"prompt":"","keep_alive":0}""", "keep_alive")]
    [InlineData("""{"prompt":"","raw":true}""", "raw prompt mode")]
    [InlineData("""{"prompt":"","options":{"top_p":2}}""", "top_p")]
    public void Prior_validation_and_residency_refusals_stay_explicit(string body, string reason)
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(
            () => OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: true));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }
}
