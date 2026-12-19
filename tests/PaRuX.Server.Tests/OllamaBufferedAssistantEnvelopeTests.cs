using System.Reflection;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaBufferedAssistantEnvelopeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_refusal_and_null_audio_preserve_a_real_reply(bool generate)
    {
        using var wire = JsonDocument.Parse(Render(
            """{"choices":[{"message":{"content":"reply","refusal":"","audio":null}}]}""", generate));
        Assert.True(wire.RootElement.GetProperty("done").GetBoolean());
    }

    [Theory]
    [InlineData(false, """ "text":"private alternate output" """)]
    [InlineData(true, """ "text":"private alternate output" """)]
    [InlineData(false, """ "delta":{"content":"private alternate output"} """)]
    [InlineData(true, """ "delta":{"content":"private alternate output"} """)]
    [InlineData(false, """ "text":42 """)]
    [InlineData(true, """ "delta":[] """)]
    [InlineData(false, """ "Text":null """)]
    [InlineData(true, """ "delta":null,"Delta":null """)]
    [InlineData(true, """ "delta":null,"delta":null """)]
    public void Buffered_reply_does_not_drop_an_alternate_choice_channel(bool generate, string field)
    {
        string body = "{\"choices\":[{\"message\":{\"content\":\"partial\"}," + field + "}]}";
        var wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.DoesNotContain("private alternate output", error.Message);
    }

    [Theory]
    [InlineData(false, """ "text":null,"delta":null """)]
    [InlineData(true, """ "text":"","delta":null """)]
    public void Empty_choice_placeholders_do_not_hide_the_buffered_answer(bool generate, string field)
    {
        string body = "{\"choices\":[{\"message\":{\"content\":\"answer\"}," + field + "}]}";
        using JsonDocument wire = JsonDocument.Parse(Render(body, generate));
        Assert.True(wire.RootElement.GetProperty("done").GetBoolean());
        var reply = generate ? wire.RootElement.GetProperty("response") : wire.RootElement.GetProperty("message").GetProperty("content");
        Assert.Equal("answer", reply.GetString());
    }

    private static readonly MethodInfo Frame = typeof(OllamaCompatibilityEndpoints)
        .GetMethod("FrameFromOpenAi", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Theory]
    [InlineData(false, """ "refusal":"provider-only explanation" """)]
    [InlineData(true, """ "refusal":false """)]
    [InlineData(false, """ "audio":{"transcript":"provider-only transcript"} """)]
    [InlineData(true, """ "audio":{"data":"AA=="} """)]
    [InlineData(false, """ "Refusal":null """)]
    public void Separate_unrepresentable_assistant_output_cannot_look_done(bool generate, string field)
    {
        string body = "{\"choices\":[{\"message\":{\"content\":\"partial\"," + field + "}}],"
            + "\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":4,\"total_tokens\":9}}";
        var wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.DoesNotContain("provider-only", error.Message);
    }

    [Theory]
    [InlineData(false, """{"Error":{"message":"private backend detail"},"choices":[{"message":{"content":"unverified"}}]}""")]
    [InlineData(true, """{"error":null,"ERROR":true,"choices":[{"message":{"content":"unverified"}}]}""")]
    [InlineData(false, """{"choices":[{"message":{"content":"unverified"}}],"Choices":[]}""")]
    [InlineData(true, """{"\u0043hoices":[],"choices":[{"message":{"content":"unverified"}}]}""")]
    public void The_buffered_reply_cannot_ignore_an_alias_for_a_protocol_envelope_field(bool generate, string body)
    {
        TargetInvocationException wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.Equal("local model returned an ambiguous OpenAI response field", error.Message);
    }

    [Theory]
    [InlineData(false, """{"choices":[{"message":{"Role":"tool","content":"private fixture text"}}]}""")]
    [InlineData(true, """{"choices":[{"message":{"\u0052ole":"user","content":"private fixture text"}}]}""")]
    [InlineData(false, """{"choices":[{"message":{"role":"assistant","ROLE":"system","content":"private fixture text"}}]}""")]
    [InlineData(true, """{"choices":[{"message":{"content":"private fixture text","Content":null}}]}""")]
    [InlineData(false, """{"choices":[{"message":{"content":"private fixture text"},"Message":{"role":"tool"}}]}""")]
    [InlineData(true, """{"choices":[{"Message":{"content":"private fixture text"}}]}""")]
    public void Buffered_reply_never_relabels_an_ambiguous_assistant_envelope(bool generate, string body)
    {
        var wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.Equal("local model returned an ambiguous OpenAI response field", error.Message);
        Assert.DoesNotContain("private fixture text", error.Message);
    }

    [Theory]
    [InlineData("""{"error":{"message":"private backend detail"},"choices":[{"message":{"content":"stale"}}]}""", false)]
    [InlineData("""{"error":false,"choices":[{"message":{"content":"stale"}}]}""", true)]
    [InlineData("""{"error":null,"error":null,"choices":[{"message":{"content":"stale"}}]}""", false)]
    [InlineData("""{"choices":[{"finish_reason":"stop"}],"usage":{"completion_tokens":2}}""", true)]
    [InlineData("""{"choices":[{"message":null}]}""", false)]
    [InlineData("""{"choices":[{"message":"not an assistant object"}]}""", false)]
    [InlineData("""{"choices":[{"message":{"role":"tool","content":"not assistant"}}]}""", false)]
    [InlineData("""{"choices":[{"message":{"role":null,"content":"not assistant"}}]}""", true)]
    [InlineData("""{"choices":[{"message":{"content":42}}]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":[{"type":"text","text":"not a string"}]}}]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":"\uD800"}}]}""", false)]
    [InlineData("""{"choices":[{"message":{"content":null}}]}""", false)]
    [InlineData("""{"choices":[{"message":{"reasoning":"not requested"}}]}""", false)]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","message":{"content":""}}]}""", true)]
    [InlineData("""{"choices":[{"finish_reason":"tool_calls","message":{"content":"","tool_calls":[{"function":{"name":"hint","arguments":"{}"}}]}}]}""", true)]
    [InlineData("""{"choices":[{"message":{"content":"text","tool_calls":{}}}]}""", true)]
    public void Malformed_or_incompatible_reply_is_an_error_not_an_ollama_success(string body, bool generate)
    {
        TargetInvocationException wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.DoesNotContain("private backend detail", error.Message);
    }

    [Theory]
    [InlineData(false, "error")]
    [InlineData(true, "failed")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "canceled")]
    [InlineData(false, "unsupported")]
    [InlineData(true, "content_filter")]
    public void Explicit_provider_failure_reason_does_not_certify_buffered_text(bool generate, string reason)
    {
        string body = $$"""{"choices":[{"message":{"content":"temporary provider text"},"finish_reason":"{{reason}}"}]}""";
        TargetInvocationException wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.Equal("local model did not complete the buffered response", error.Message);
    }

    [Theory]
    [InlineData(false, "\"finish_reason\":false")]
    [InlineData(true, "\"finish_reason\":{}")]
    [InlineData(false, "\"finish_reason\":42")]
    [InlineData(true, "\"finish_reason\":[\"stop\"]")]
    [InlineData(false, "\"Finish_Reason\":\"content_filter\"")]
    [InlineData(true, "\"finish_reason\":\"stop\",\"Finish_Reason\":\"error\"")]
    [InlineData(false, "\"finish_reason\":null,\"finish_reason\":\"stop\"")]
    [InlineData(true, "\"finish_reason\":\"\"")]
    [InlineData(false, "\"finish_reason\":\" stop\"")]
    [InlineData(true, "\"finish_reason\":\"stop\\u0000\"")]
    [InlineData(false, "\"finish_reason\":\"\\uD800\"")]
    public void Malformed_terminal_field_never_turns_buffered_text_into_done(bool generate, string terminal)
    {
        string body = "{\"choices\":[{\"message\":{\"content\":\"partial private output\"}," + terminal + "}],\"usage\":{\"completion_tokens\":9}}";
        TargetInvocationException wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.Contains("local model returned", error.Message);
        Assert.DoesNotContain("partial private output", error.Message);
    }

    [Theory]
    [InlineData(false, "null", null)]
    [InlineData(true, "null", null)]
    [InlineData(false, "\"stop\"", "stop")]
    [InlineData(true, "\"length\"", "length")]
    [InlineData(false, "\"vendor_limit\"", "vendor_limit")]
    public void Compatible_terminal_evidence_keeps_visible_output_and_real_usage(bool generate, string terminal, string? doneReason)
    {
        string body = "{\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"answer\"},\"finish_reason\":"
            + terminal + "}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4,\"total_tokens\":16}}";
        using JsonDocument document = JsonDocument.Parse(Render(body, generate));
        JsonElement result = document.RootElement;
        Assert.True(result.GetProperty("done").GetBoolean());
        Assert.Equal("answer", (generate ? result.GetProperty("response") : result.GetProperty("message").GetProperty("content")).GetString());
        Assert.Equal(12, result.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(4, result.GetProperty("eval_count").GetInt32());
        Assert.Equal(doneReason, result.TryGetProperty("done_reason", out JsonElement actual) ? actual.GetString() : null);
    }

    [Theory]
    [InlineData(false, """{"choices":[{"message":{"content":"answer"}}]}""", "answer")]
    [InlineData(false, """{"error":null,"choices":[{"message":{"role":"assistant","content":""},"finish_reason":"stop"}]}""", "")]
    [InlineData(true, """{"choices":[{"message":{"role":"assistant","content":"answer"},"finish_reason":"length"}]}""", "answer")]
    [InlineData(true, """{"choices":[{"message":{"content":"","tool_calls":null}}]}""", "")]
    [InlineData(false, """{"choices":[{"message":{"content":"","tool_calls":[]}}]}""", "")]
    public void Explicit_text_including_empty_string_keeps_native_shape(bool generate, string body, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(Render(body, generate));
        JsonElement result = document.RootElement;
        Assert.True(result.GetProperty("done").GetBoolean());
        Assert.Equal(expected, (generate ? result.GetProperty("response")
            : result.GetProperty("message").GetProperty("content")).GetString());
    }

    [Theory]
    [InlineData(false, """{"choices":[{"message":{"role":"assistant","content":"partial","function_call":{"name":"synthetic","arguments":"{}"}},"finish_reason":"stop"}]}""")]
    [InlineData(true, """{"choices":[{"message":{"content":"partial","function_call":{"name":"synthetic","arguments":"{}"}}}]}""")]
    [InlineData(false, """{"choices":[{"message":{"content":""},"finish_reason":"function_call"}]}""")]
    [InlineData(true, """{"choices":[{"message":{"content":""},"finish_reason":"function_call"}]}""")]
    [InlineData(false, """{"choices":[{"message":{"content":"partial","Function_Call":{"name":"synthetic"}}}]}""")]
    [InlineData(true, """{"choices":[{"message":{"content":"partial","Tool_Calls":[{"function":{"name":"synthetic","arguments":"{}"}}]}}]}""")]
    public void Native_buffered_completion_does_not_drop_an_unrepresentable_call_and_report_success(bool generate, string body)
    {
        TargetInvocationException wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.DoesNotContain("synthetic", error.Message);
        Assert.DoesNotContain("partial", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_null_legacy_field_does_not_hide_a_valid_buffered_text_reply(bool generate)
    {
        using JsonDocument payload = JsonDocument.Parse(Render(
            """{"choices":[{"message":{"content":"answer","function_call":null},"finish_reason":"stop"}],"usage":{"completion_tokens":4}}""",
            generate));
        var root = payload.RootElement;
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal(4, root.GetProperty("eval_count").GetInt32());
        Assert.Equal("answer", (generate ? root.GetProperty("response")
            : root.GetProperty("message").GetProperty("content")).GetString());
    }

    [Fact]
    public void Supported_tool_only_and_explicit_thinking_only_messages_keep_exact_native_fields()
    {
        using JsonDocument tool = JsonDocument.Parse(Render("""
            {"choices":[{"finish_reason":"tool_calls","message":{"content":null,"tool_calls":[{"function":{"name":"hint","arguments":"{}"}}]}}]}
            """, generate: false, offeredTools: new HashSet<string>(StringComparer.Ordinal) { "hint" }));
        Assert.Equal("hint", tool.RootElement.GetProperty("message").GetProperty("tool_calls")[0]
            .GetProperty("function").GetProperty("name").GetString());
        using JsonDocument thinking = JsonDocument.Parse(Render("""
            {"choices":[{"finish_reason":"length","message":{"content":null,"reasoning_content":"considering"}}]}
            """, generate: true, includeThinking: true));
        Assert.Equal("", thinking.RootElement.GetProperty("response").GetString());
        Assert.Equal("considering", thinking.RootElement.GetProperty("thinking").GetString());
        Assert.Equal("length", thinking.RootElement.GetProperty("done_reason").GetString());
    }

    [Theory]
    [InlineData(""" "reasoning_content":"private trace","reasoning":"different trace" """)]
    [InlineData(""" "reasoning_content":"private trace","thinking":{"content":"different trace"} """)]
    [InlineData(""" "reasoning_content":"private trace","Thinking":"different trace" """)]
    [InlineData(""" "reasoning_content":"private trace","thinking":"same","thinking":"same" """)]
    public void Requested_buffered_thinking_cannot_hide_ambiguous_provider_output(string fields)
    {
        string body = "{\"choices\":[{\"message\":{\"content\":\"answer\"," + fields + "}}]}";
        foreach (bool generate in new[] { false, true })
        {
            var wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate, includeThinking: true));
            var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
            Assert.DoesNotContain("private trace", error.Message);
            Assert.DoesNotContain("different trace", error.Message);
            using JsonDocument payload = JsonDocument.Parse(Render(body, generate, includeThinking: false));
            var message = generate ? payload.RootElement : payload.RootElement.GetProperty("message");
            Assert.Equal("answer", message.GetProperty(generate ? "response" : "content").GetString());
            Assert.False(message.TryGetProperty("thinking", out _));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Equal_buffered_thinking_aliases_remain_compatible(bool generate)
    {
        const string body = """
            {"choices":[{"message":{"content":"answer","reasoning_content":"trace","reasoning":null,"thinking":"trace"}}]}
            """;
        using JsonDocument payload = JsonDocument.Parse(Render(body, generate, includeThinking: true));
        var message = generate ? payload.RootElement : payload.RootElement.GetProperty("message");
        Assert.Equal("trace", message.GetProperty("thinking").GetString());
    }

    [Theory]
    [InlineData("""{"function":{"name":"hint"}}""")]
    [InlineData("""{"function":{"name":"hint","Arguments":"{\"fixture\":true}"}}""")]
    [InlineData("""{"function":{"name":"hint","arguments":"{}","Arguments":null}}""")]
    [InlineData("""{"Type":"not-a-function","function":{"name":"hint","arguments":"{}"}}""")]
    [InlineData("""{"function":{"name":"hint","Name":"different","arguments":"{}"}}""")]
    [InlineData("""{"function":{"name":"hint","arguments":"{}"},"Function":null}""")]
    public void Buffered_tool_proposals_cannot_default_or_discard_ambiguous_provider_fields(string call)
    {
        string body = "{\"choices\":[{\"finish_reason\":\"tool_calls\",\"message\":{\"content\":null,\"tool_calls\":[" + call + "]}}]}";
        var wrapped = Assert.Throws<TargetInvocationException>(() =>
            Render(body, generate: false, offeredTools: new HashSet<string>(StringComparer.Ordinal) { "hint" }));
        Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hint")]
    [InlineData("different")]
    public void Buffered_tool_batch_requires_every_exact_offered_name(string? offered)
    {
        const string body = """
            {"choices":[{"finish_reason":"tool_calls","message":{"content":"private fixture text","tool_calls":[
                {"function":{"name":"hint","arguments":"{}"}},
                {"function":{"name":"Hint","arguments":"{}"}}
            ]}}]}
            """;
        IReadOnlySet<string>? names = offered is null ? null : new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(offered)) ((HashSet<string>)names!).Add(offered);
        var wrapped = Assert.Throws<TargetInvocationException>(() => Render(body, generate: false, offeredTools: names));
        var error = Assert.IsType<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(wrapped.InnerException);
        Assert.Contains("offered", error.Message);
        Assert.DoesNotContain("private fixture text", error.Message);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":"answer"}}],"usage":{"completion_tokens":2,"Completion_Tokens":4}}""", null)]
    [InlineData("""{"choices":[{"message":{"content":"answer"}}],"usage":{"completion_tokens":2,"TOTAL_TOKENS":1}}""", null)]
    [InlineData("""{"choices":[{"message":{"content":"answer"}}],"usage":{"completion_tokens":2},"Usage":{"completion_tokens":4}}""", null)]
    [InlineData("""{"choices":[{"Index":3,"message":{"content":"answer"}}],"usage":{"completion_tokens":2}}""", null)]
    [InlineData("""{"choices":[{"index":0,"message":{"content":"answer"}}],"usage":{"completion_tokens":2,"metadata":{}}}""", 2)]
    public void Buffered_counts_do_not_ignore_ambiguous_protocol_aliases(string body, int? count)
    {
        using JsonDocument document = JsonDocument.Parse(Render(body, generate: false));
        JsonElement row = document.RootElement;
        Assert.Equal("answer", row.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(count, row.TryGetProperty("eval_count", out JsonElement actual) ? actual.GetInt32() : null);
    }

    private static string Render(string body, bool generate, bool includeThinking = false, IReadOnlySet<string>? offeredTools = null) =>
        (string)Frame.Invoke(null, new object?[] { "local-model", "test-clock", body, generate, includeThinking, false, null, offeredTools })!;
}
