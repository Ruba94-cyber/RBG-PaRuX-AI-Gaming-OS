using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaToolProposalReplayTests
{
    private const string TwoCalls = """
        [{"id":"call-tea_01","type":"function","function":{"name":"local_lookup","arguments":"{\"item\":\"tea\"}"}},
         {"id":"call-coffee_02","type":"function","function":{"name":"local_lookup","arguments":"{\"item\":\"coffee\"}"}}]
        """;

    private static JsonArray Buffered(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        return OllamaCompatibilityEndpoints.TranslateOpenAiToolCalls(doc.RootElement);
    }

    private static void AssertReplayed(JsonArray proposals)
    {
        Assert.Equal("call-tea_01", proposals[0]!["id"]!.GetValue<string>());
        Assert.Equal("call-coffee_02", proposals[1]!["id"]!.GetValue<string>());

        var transcript = new JsonObject
        {
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "assistant", ["tool_calls"] = proposals },
                new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call-coffee_02", ["content"] = "coffee" },
                new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call-tea_01", ["content"] = "tea" }
            }
        };
        using var request = JsonDocument.Parse(OllamaCompatibilityEndpoints.ToOpenAiRequest(
            transcript.ToJsonString(), "local-model", generate: false));
        var messages = request.RootElement.GetProperty("messages");
        Assert.Equal("call-coffee_02", messages[1].GetProperty("tool_call_id").GetString());
        Assert.Equal("coffee", messages[1].GetProperty("content").GetString());
        Assert.Equal("call-tea_01", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("tea", messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public void Buffered_local_proposals_are_replayable_by_their_explicit_IDs() =>
        AssertReplayed(Buffered(TwoCalls));

    [Fact]
    public void Confirmed_stream_proposals_preserve_the_same_IDs_for_replay()
    {
        var stream = new OllamaStreamToolProposals(new HashSet<string>(StringComparer.Ordinal) { "local_lookup" });
        stream.Observe("""
            {"choices":[{"delta":{"tool_calls":[
              {"index":0,"id":"call-tea_01","function":{"name":"local_","arguments":"{\"item\":"}},
              {"index":1,"id":"call-coffee_02","function":{"name":"local_","arguments":"{\"item\":"}}
            ]}}]}
            """);
        stream.Observe("""
            {"choices":[{"delta":{"tool_calls":[
              {"index":0,"id":null,"function":{"name":"lookup","arguments":"\"tea\"}"}},
              {"index":1,"id":"call-coffee_02","function":{"name":"lookup","arguments":"\"coffee\"}"}}
            ]},"finish_reason":"tool_calls"}]}
            """);
        AssertReplayed(stream.Complete()!);
    }

    [Fact]
    public void A_provider_without_an_ID_does_not_get_a_synthesized_native_identity()
    {
        var proposal = Assert.IsType<JsonObject>(Assert.Single(Buffered("""
            [{"function":{"name":"local_lookup","arguments":"{}"}}]
            """)));
        Assert.False(proposal.ContainsKey("id"));
    }

    [Theory]
    [InlineData("""{"id":"","function":{"name":"local_lookup"}}""")]
    [InlineData("""{"id":null,"function":{"name":"local_lookup"}}""")]
    [InlineData("""{"id":1,"function":{"name":"local_lookup"}}""")]
    [InlineData("""{"id":"private content","function":{"name":"local_lookup"}}""")]
    [InlineData("""{"ID":"other","function":{"name":"local_lookup"}}""")]
    [InlineData("""{"id":"one","id":"other","function":{"name":"local_lookup"}}""")]
    public void Buffered_unusable_ID_is_not_omitted_to_create_a_successful_proposal(string call)
    {
        var error = Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Buffered("[" + call + "]"));
        Assert.DoesNotContain("private content", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Buffered_duplicate_IDs_cannot_name_two_proposals()
    {
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() =>
            Buffered(TwoCalls.Replace("call-coffee_02", "call-tea_01", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("private content")]
    [InlineData("with/slash")]
    public void Incompatible_stream_ID_refuses_before_exposure(string id)
    {
        var stream = new OllamaStreamToolProposals(new HashSet<string>(StringComparer.Ordinal) { "local_lookup" });
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { tool_calls = new [] { new
            {
                index = 0, id, function = new { name = "local_lookup", arguments = "{}" }
            } } }, finish_reason = "tool_calls" } }
        });
        var error = Assert.Throws<IOException>(() => stream.Observe(payload));
        Assert.DoesNotContain(id, error.Message, StringComparison.Ordinal);
    }
}
