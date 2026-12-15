using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaFormatWireTests
{
    private static string Body(bool generate, string? formatToken)
    {
        string request = generate ? """{"prompt":"fixture prompt"}""" : """{"messages":[{"role":"user","content":"fixture prompt"}]}""";
        return formatToken is null ? request : request[..^1] + ",\"format\":" + formatToken + "}";
    }

    private static JsonNode Translate(bool generate, string? formatToken) => JsonNode.Parse(
        OllamaCompatibilityEndpoints.ToOpenAiRequest(Body(generate, formatToken), "local-model", generate))!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Client_serialized_empty_format_preserves_plain_completion(bool generate)
    {
        JsonNode omitted = Translate(generate, null);
        Assert.True(JsonNode.DeepEquals(omitted, Translate(generate, "null")));
        Assert.True(JsonNode.DeepEquals(omitted, Translate(generate, "\"\"")));
        Assert.Null(omitted["response_format"]);
        Assert.Equal("fixture prompt", omitted["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_format_support_does_not_drop_JSON_modes(bool generate)
    {
        Assert.Equal("json_object", Translate(generate, "\"json\"")["response_format"]!["type"]!.GetValue<string>());
        JsonNode schema = Translate(generate, """
            {"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"],"additionalProperties":false}
            """)["response_format"]!;
        Assert.Equal("json_schema", schema["type"]!.GetValue<string>());
        Assert.Equal("string", schema["json_schema"]!["schema"]!["properties"]!["answer"]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "\" \"")]
    [InlineData(true, "\" \"")]
    [InlineData(false, "\"text\"")]
    [InlineData(true, "\"text\"")]
    [InlineData(false, "false")]
    [InlineData(true, "[]")]
    public void Only_exact_empty_is_equivalent_to_the_unset_format(bool generate, string token)
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Translate(generate, token));
        Assert.Contains("format", error.Message, StringComparison.Ordinal);
    }
}
