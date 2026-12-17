using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ResponsesUsageEvidenceTests
{
    private const string Exact = """{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":2}}""";
    private const string Zero = """{"prompt_tokens":0,"completion_tokens":0,"total_tokens":0}""";
    private const string CompleteReply = """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"fixture answer"}}]}""";

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":13,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":11},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":5}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":[],"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":0,"Cached_Tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"Completion_Tokens":5,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":"4","total_tokens":14,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":2.0}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":-1,"total_tokens":9,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    [InlineData("""{"prompt_tokens":2147483647,"completion_tokens":2147483647,"total_tokens":2147483647,"prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}""")]
    public void Missing_or_inconsistent_receipts_are_unknown_not_zero(string upstream) =>
        Assert.Null(LocalProtocolCompatibilityEndpoints.BuildResponsesUsage(upstream.Length == 0 ? null : JsonNode.Parse(upstream)));

    [Fact]
    public void Complete_positive_and_logically_complete_zero_receipts_remain_numeric()
    {
        var exact = Assert.IsType<JsonObject>(LocalProtocolCompatibilityEndpoints.BuildResponsesUsage(JsonNode.Parse(Exact)));
        Assert.Equal(14, exact["total_tokens"]!.GetValue<int>());
        Assert.Equal(3, exact["input_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(2, exact["output_tokens_details"]!["reasoning_tokens"]!.GetValue<int>());
        var zero = Assert.IsType<JsonObject>(LocalProtocolCompatibilityEndpoints.BuildResponsesUsage(JsonNode.Parse(Zero)));
        Assert.Equal(0, zero["total_tokens"]!.GetValue<int>());
        Assert.Equal(0, zero["input_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(0, zero["output_tokens_details"]!["reasoning_tokens"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(Zero, false, false)]
    [InlineData(Exact, true, false)]
    [InlineData(null, false, true)]
    public async Task Buffered_and_streamed_wire_preserve_text_with_unknown_or_exact_accounting(
        string? upstream, bool measured, bool finishIncomplete)
    {
        var json = JsonNode.Parse(CompleteReply)!.AsObject();
        json["usage"] = upstream is null ? null : JsonNode.Parse(upstream);
        if (finishIncomplete) json["choices"]![0]!["finish_reason"] = "length";
        var buffered = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest(json.ToJsonString());
        var sink = new PassiveSink();
        var encoder = new LocalProtocolCompatibilityEndpoints.ResponsesStreamEncoder(sink, "fixture-response", "fixture-model");
        await encoder.StartAsync();
        await encoder.TextAsync("fixture answer");
        var streamed = await encoder.FinishAsync(upstream is null ? null : JsonNode.Parse(upstream), finishIncomplete ? "length" : "stop");

        foreach (JsonObject body in new[] { buffered, streamed })
        {
            Assert.Equal("fixture answer", body["output_text"]!.GetValue<string>());
            Assert.Equal(finishIncomplete ? "incomplete" : "completed", body["status"]!.GetValue<string>());
            Assert.True(body.ContainsKey("usage"));
            if (measured) Assert.Equal(14, body["usage"]!["total_tokens"]!.GetValue<int>());
            else Assert.Null(body["usage"]);
        }
        var terminal = sink.Events[^1];
        Assert.Equal(finishIncomplete ? "response.incomplete" : "response.completed", terminal.Name);
        Assert.Equal(streamed.ToJsonString(), terminal.Payload["response"]!.ToJsonString());
    }

    [Fact]
    public async Task Confirmed_function_item_with_zero_reported_output_stays_visible_without_usage()
    {
        var buffered = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest("""
            {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[
              {"id":"fixture-call","function":{"name":"fixture","arguments":"{}"}}]}}],
             "usage":{"prompt_tokens":0,"completion_tokens":0,"total_tokens":0}}
            """);
        var sink = new PassiveSink();
        var encoder = new LocalProtocolCompatibilityEndpoints.ResponsesStreamEncoder(sink, "fixture-response", "fixture-model");
        await encoder.StartAsync();
        await encoder.ToolAsync(new("fixture-call", "fixture", "{}"));
        var streamed = await encoder.FinishAsync(JsonNode.Parse(Zero), "tool_calls");
        foreach (var body in new[] { buffered, streamed })
        {
            Assert.Equal("fixture-call", body["output"]![0]!["call_id"]!.GetValue<string>());
            Assert.Null(body["usage"]);
            Assert.Equal("completed", body["status"]!.GetValue<string>());
        }
        Assert.Equal("response.completed", sink.Events[^1].Name);
    }

    private sealed class PassiveSink : LocalProtocolCompatibilityEndpoints.IStreamSink
    {
        internal List<(string Name, JsonObject Payload)> Events { get; } = [];
        public Task EventAsync(string eventName, JsonObject payload)
        {
            Events.Add((eventName, payload));
            return Task.CompletedTask;
        }
    }
}
