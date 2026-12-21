using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ResponsesUsageEvidenceTests
{
    private const string Exact = """{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":2}}""";
    private const string ExactPlain = """{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,"prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":0}}""";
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
    [InlineData(ExactPlain, true, false)]
    [InlineData(ExactPlain, true, true)]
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

    [Theory]
    [InlineData("multiple-choices")]
    [InlineData("error")]
    [InlineData("root-case-alias")]
    [InlineData("choice-case-alias")]
    [InlineData("role-case-alias")]
    [InlineData("wrong-index")]
    [InlineData("bad-id")]
    [InlineData("bad-model")]
    [InlineData("different-object")]
    [InlineData("filter")]
    [InlineData("reasoning-delta")]
    [InlineData("audio")]
    [InlineData("refusal")]
    [InlineData("audio-subset")]
    [InlineData("rejected-predictions")]
    [InlineData("unrelayed-reasoning-subset")]
    [InlineData("unrelayed-subset-case-alias")]
    [InlineData("legacy-parallel-text")]
    [InlineData("mixed-content")]
    [InlineData("empty-input-with-output")]
    [InlineData("evidence-limit")]
    public void Buffered_reply_keeps_exact_visible_text_but_not_unbound_usage(string scenario)
    {
        var envelope = JsonNode.Parse(CompleteReply)!.AsObject();
        var choices = envelope["choices"]!.AsArray();
        JsonObject choice = choices[0]!.AsObject();
        JsonObject message = choice["message"]!.AsObject();
        envelope["usage"] = JsonNode.Parse(ExactPlain);
        var usage = envelope["usage"]!.AsObject();
        var details = usage["completion_tokens_details"]!.AsObject();
        switch (scenario)
        {
            case "multiple-choices": choices.Add(choice.DeepClone()); break;
            case "error": envelope["error"] = new JsonObject { ["message"] = "fixture error" }; break;
            case "root-case-alias": envelope["Choices"] = new JsonArray(); break;
            case "choice-case-alias": choice["Finish_Reason"] = "length"; break;
            case "role-case-alias": message["Role"] = "tool"; break;
            case "wrong-index": choice["index"] = 1; break;
            case "bad-id": envelope["id"] = ""; break;
            case "bad-model": envelope["model"] = "misreported model"; break;
            case "different-object": envelope["object"] = "text_completion"; break;
            case "filter": choice["finish_reason"] = "content_filter"; break;
            case "reasoning-delta": message["reasoning_content"] = "not emitted"; break;
            case "audio": message["audio"] = new JsonObject { ["data"] = "fixture" }; break;
            case "refusal": message["refusal"] = "a secondary output"; break;
            case "audio-subset": details["audio_tokens"] = 2; break;
            case "rejected-predictions": details["rejected_prediction_tokens"] = 1; break;
            case "unrelayed-reasoning-subset": details["reasoning_tokens"] = 2; break;
            case "unrelayed-subset-case-alias": details["Audio_Tokens"] = 0; break;
            case "legacy-parallel-text": choice["text"] = "secondary output"; break;
            case "mixed-content": message["content"] = JsonNode.Parse("""[{"type":"text","text":"fixture answer"},{"type":"audio","text":"not emitted"}]"""); break;
            case "empty-input-with-output":
                usage["prompt_tokens"] = 0;
                usage["total_tokens"] = 4;
                usage["prompt_tokens_details"]!["cached_tokens"] = 0;
                break;
            case "evidence-limit": envelope["unknown_fixture_extension"] = new string('x', 1024 * 1024); break;
        }
        var result = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest(envelope.ToJsonString());
        Assert.Equal("fixture answer", result["output_text"]!.GetValue<string>());
        Assert.Equal("fixture answer", result["output"]![0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.True(result.ContainsKey("usage"));
        Assert.Null(result["usage"]);
    }

    [Fact]
    public void Buffered_schema_keeps_known_cache_and_positive_input_for_an_empty_answer()
    {
        var empty = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest("""
            {"id":"fixture-turn","object":"chat.completion","model":"fixture-model",
             "choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[]},"finish_reason":"stop"}],
             "usage":{"prompt_tokens":10,"completion_tokens":0,"total_tokens":10,
                "prompt_tokens_details":{"cached_tokens":3}}}
            """);
        Assert.Empty(empty["output"]![0]!["content"]!.AsArray());
        var exact = Assert.IsType<JsonObject>(empty["usage"]);
        Assert.Equal(0, exact["output_tokens"]!.GetValue<int>());
        Assert.Equal(3, exact["input_tokens_details"]!["cached_tokens"]!.GetValue<int>());
        Assert.Equal(0, exact["output_tokens_details"]!["reasoning_tokens"]!.GetValue<int>());
    }

    [Fact]
    public void Buffered_text_parts_are_measured_only_when_exactly_relayed()
    {
        const string body = """
            {"id":"fixture-turn","model":"fixture-model","choices":[{"index":0,"finish_reason":"stop",
                "message":{"role":"assistant","content":["one",{"type":"text","text":"due 🦊"}],
                    "thinking":"","refusal":null,"tool_calls":[]}}],
             "usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,
                "prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":0,"audio_tokens":0}}}
            """;
        var exact = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest(body);
        Assert.Equal("one\ndue 🦊", exact["output_text"]!.GetValue<string>());
        Assert.Equal(14, exact["usage"]!["total_tokens"]!.GetValue<int>());

        Assert.Null(ResponsesBufferedUsageWitness.Read(body, "different text", "stop"));
        var partial = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest(
            body.Replace("\"type\":\"text\"", "\"type\":\"text\",\"content\":\"unsent parallel content\"", StringComparison.Ordinal));
        Assert.Equal("one\ndue 🦊", partial["output_text"]!.GetValue<string>());
        Assert.Null(partial["usage"]);
    }

    [Fact]
    public void Buffered_tool_projection_is_not_rewritten_when_its_aggregate_cannot_be_attributed()
    {
        var result = LocalProtocolCompatibilityEndpoints.TranslateChatAnswerToResponsesForTest("""
            {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[
              {"id":"fixture-call","function":{"name":"lookup_fixture","arguments":"{}"}}]}}],
             "usage":{"prompt_tokens":10,"completion_tokens":4,"total_tokens":14,
                "prompt_tokens_details":{"cached_tokens":0},"completion_tokens_details":{"reasoning_tokens":0}}}
            """);
        Assert.Equal("fixture-call", result["output"]![0]!["call_id"]!.GetValue<string>());
        Assert.Equal("lookup_fixture", result["output"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("{}", result["output"]![0]!["arguments"]!.GetValue<string>());
        Assert.Equal("completed", result["status"]!.GetValue<string>());
        Assert.Null(result["usage"]);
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

    [Fact]
    public void Buffered_responses_endpoint_uses_the_witness_without_changing_other_protocols()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string source = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.Server", "LocalProtocolCompatibilityEndpoints.cs"));
        int responses = source.IndexOf("""app.MapPost("/v1/responses",""", StringComparison.Ordinal);
        int messages = source.IndexOf("""app.MapPost("/v1/messages",""", StringComparison.Ordinal);
        int normalized = source.IndexOf("localApi.CompleteAsync(normalized.ToJsonString(), linked.Token)", responses, StringComparison.Ordinal);
        int witness = source.IndexOf("ExtractBufferedResponsesAnswer(result.Body)", normalized, StringComparison.Ordinal);
        int continuation = source.IndexOf("SaveResponseState(id, requestedModel, stateMessages)", witness, StringComparison.Ordinal);
        Assert.True(responses >= 0 && normalized > responses && witness > normalized && continuation > witness && messages > continuation);
        Assert.Contains("ExtractChatAnswer(result.Body)", source[messages..]);
        Assert.Contains("ResponsesBufferedUsageWitness.Read(body, answer.Text, answer.FinishReason)", source);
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
