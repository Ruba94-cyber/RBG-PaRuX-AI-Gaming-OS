using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaEmptyToolListTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public void No_tools_keeps_a_plain_chat_with_identical_provider_payload(string tools)
    {
        const string plain = """{"messages":[{"role":"user","content":"Send a greeting"}],"options":{"num_predict":32}}""";
        string explicitList = plain.Insert(1, $"\"tools\":{tools},");
        Assert.Equal(OllamaCompatibilityEndpoints.ToOpenAiRequest(plain, "local-model", generate: false),
            OllamaCompatibilityEndpoints.ToOpenAiRequest(explicitList, "local-model", generate: false));
    }

    [Fact]
    public void Nonempty_function_list_remains_a_tool_proposal_request()
    {
        const string body = """{"messages":[{"role":"user","content":"Report weather"}],"tools":[{"type":"function","function":{"name":"forecast","parameters":{"type":"object"}}}]}""";
        using var translated = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate: false));
        var tool = Assert.Single(translated.RootElement.GetProperty("tools").EnumerateArray());
        Assert.Equal("forecast", tool.GetProperty("function").GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(false, "{}", "'tools' must be an array")]
    [InlineData(false, "[null]", "each tool must contain a function object")]
    [InlineData(true, "[]", "request field 'tools'")]
    public void Unsupported_tool_request_is_still_rejected(bool generate, string tools, string reason)
    {
        string body = generate
            ? $$"""{"prompt":"Send a greeting","tools":{{tools}}}"""
            : $$"""{"messages":[{"role":"user","content":"Send a greeting"}],"tools":{{tools}}}""";
        var error = Assert.ThrowsAny<Exception>(() => OllamaCompatibilityEndpoints.ToOpenAiRequest(body, "local-model", generate));
        Assert.Contains(reason, error.Message);
    }
}
