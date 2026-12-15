using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaExplicitToolResultTests
{
    private const string Calls = """
        {"role":"assistant","tool_calls":[
          {"id":"call-a","function":{"name":"look_up","arguments":{"item":"tea"}}},
          {"id":"call-b","function":{"name":"look_up","arguments":{"item":"coffee"}}}
        ]}
        """;

    private static JsonDocument Translate(string transcript) => JsonDocument.Parse(
        OllamaCompatibilityEndpoints.ToOpenAiRequest("{\"messages\":[" + transcript + "]}", "local-model", generate: false));

    [Fact]
    public void Explicit_ollama_ids_keep_out_of_order_tool_results_bound_to_the_exact_calls()
    {
        using var translated = Translate(Calls + """
            ,{"role":"tool","tool_call_id":"call-b","content":"coffee"}
            ,{"role":"tool","tool_call_id":"call-a","tool_name":"look_up","content":"tea"}
            """);

        var messages = translated.RootElement.GetProperty("messages");
        Assert.Equal("call-b", messages[1].GetProperty("tool_call_id").GetString());
        Assert.Equal("coffee", messages[1].GetProperty("content").GetString());
        Assert.Equal("call-a", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("tea", messages[2].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("call-a", "call-b")]
    [InlineData("call-b", "call-a")]
    public void Legacy_name_results_skip_calls_already_matched_by_id(string explicitId, string legacyId)
    {
        using var translated = Translate(Calls + $$"""
            ,{"role":"tool","tool_call_id":"{{explicitId}}","content":"explicit"}
            ,{"role":"tool","tool_name":"look_up","content":"legacy"}
            """);
        var messages = translated.RootElement.GetProperty("messages");
        Assert.Equal(explicitId, messages[1].GetProperty("tool_call_id").GetString());
        Assert.Equal(legacyId, messages[2].GetProperty("tool_call_id").GetString());
    }

    [Theory]
    [InlineData("""{"role":"tool","tool_call_id":"unknown","tool_name":"look_up","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_call_id":"CALL-A","tool_name":"look_up","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_call_id":"call-a","tool_name":"other","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_call_id":" ","tool_name":"look_up","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_call_id":null,"tool_name":"look_up","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_call_id":123,"tool_name":"look_up","content":"fixture"}""")]
    public void Invalid_id_does_not_fall_back_to_the_name_queue(string result)
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(
            () => Translate(Calls + "," + result));
        Assert.Contains("tool_call_id", error.Message, StringComparison.Ordinal);
        if (result.Contains("\"tool_call_id\":null", StringComparison.Ordinal))
            Assert.Contains("must be a non-empty string", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"role":"tool","tool_call_id":"call-a","content":"fixture"}""")]
    [InlineData("""{"role":"tool","tool_name":"look_up","content":"fixture"}""")]
    public void A_result_cannot_claim_the_same_call_twice(string first)
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Translate(
            Calls + "," + first + """,{"role":"tool","tool_call_id":"call-a","content":"again"}"""));
        Assert.Contains("unused preceding", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_internal_generated_id_is_not_a_client_supplied_identity()
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Translate("""
            {"role":"assistant","tool_calls":[{"function":{"name":"look_up","arguments":{}}}]},
            {"role":"tool","tool_call_id":"call_ollama_1","tool_name":"look_up","content":"fixture"}
            """));
        Assert.Contains("unused preceding", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Legacy_ollama_results_keep_plain_first_in_first_out_order()
    {
        using var translated = Translate(Calls + """
            ,{"role":"tool","tool_name":"look_up","content":"tea"}
            ,{"role":"tool","tool_name":"look_up","content":"coffee"}
            """);
        var messages = translated.RootElement.GetProperty("messages");
        Assert.Equal("call-a", messages[1].GetProperty("tool_call_id").GetString());
        Assert.Equal("call-b", messages[2].GetProperty("tool_call_id").GetString());
    }
}
