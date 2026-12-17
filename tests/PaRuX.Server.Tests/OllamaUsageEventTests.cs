using System.Reflection;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaUsageEventTests
{
    private const string Answer = """data: {"choices":[{"delta":{"content":"first"}}]}""";
    private const string More = """data: {"choices":[{"delta":{"content":"second"}}]}""";
    private const string Thinking = """data: {"choices":[{"delta":{"reasoning_content":"hidden"}}]}""";
    private const string Finish = """data: {"choices":[{"finish_reason":"stop"}]}""";
    private const string Usage = """data: {"choices":[],"usage":{"prompt_tokens":9,"completion_tokens":2}}""";

    [Theory]
    [InlineData("prompt_tokens", "\"unknown\"", false)]
    [InlineData("prompt_tokens", "-1", true)]
    [InlineData("completion_tokens", "2147483648", false)]
    [InlineData("completion_tokens", "{}", true)]
    [InlineData("prompt_tokens", "null", true)]
    [InlineData("completion_tokens", "null", false)]
    public async Task Malformed_non_null_direction_cannot_be_recertified_for_this_reply(
        string field, string value, bool malformedFirst)
    {
        string observation = "data: {\"choices\":[],\"usage\":{\"" + field + "\":" + value + "}}";
        string[] reports = malformedFirst ? [observation, Usage] : [Usage, observation];
        var frames = await TranslateAsync(string.Join("\n\n", [Answer, Finish, .. reports, "data: [DONE]", ""]));
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        var terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.Equal(value == "null" || field != "prompt_tokens", terminal.TryGetProperty("prompt_eval_count", out var prompt));
        Assert.Equal(value == "null" || field != "completion_tokens", terminal.TryGetProperty("eval_count", out var completion));
        if (prompt.ValueKind != JsonValueKind.Undefined) Assert.Equal(9, prompt.GetInt32());
        if (completion.ValueKind != JsonValueKind.Undefined) Assert.Equal(2, completion.GetInt32());
    }

    [Theory]
    [InlineData(""" "completion_tokens_details":{"audio_tokens":2} """, false)]
    [InlineData(""" "completion_tokens_details":{"rejected_prediction_tokens":1} """, false)]
    [InlineData(""" "completion_tokens_details":{"audio_tokens":-1} """, false)]
    [InlineData(""" "completion_tokens_details":{"rejected_prediction_tokens":"0"} """, false)]
    [InlineData(""" "Completion_Tokens_Details":{"audio_tokens":0} """, false)]
    [InlineData(""" "completion_tokens_details":{"Audio_Tokens":0} """, false)]
    [InlineData(""" "completion_tokens_details":{"audio_tokens":0,"audio_tokens":0} """, false)]
    [InlineData(""" "completion_tokens_details":null,"completion_tokens_details":null """, false)]
    [InlineData(""" "completion_tokens_details":[] """, false)]
    [InlineData(""" "completion_tokens_details":{"audio_tokens":0,"rejected_prediction_tokens":null} """, true)]
    [InlineData(""" "completion_tokens_details":{"reasoning_tokens":1,"vendor_metric":3} """, true)]
    [InlineData(""" "completion_tokens_details":null """, true)]
    public async Task Unrelayed_or_uncertain_completion_details_cannot_recertify_ollama_eval_count(string details, bool publish)
    {
        // Put the subset before the aggregate in this frame, then deliver
        // a separate clean report for the same reply to test sticky invalidation.
        string observed = "data: {\"choices\":[],\"usage\":{" + details
            + ",\"prompt_tokens\":9,\"completion_tokens\":2,\"total_tokens\":11}}";
        var frames = await TranslateAsync(string.Join("\n\n", [Answer, Finish, observed, Usage, "data: [DONE]", ""]));
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        var terminal = frames[^1];
        Assert.Equal(9, terminal.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(publish, terminal.TryGetProperty("eval_count", out var completion));
        if (publish) Assert.Equal(2, completion.GetInt32());
    }

    [Theory]
    [InlineData("""{"audio_tokens":1}""", false)]
    [InlineData("""{"rejected_prediction_tokens":1}""", false)]
    [InlineData("""{"audio_tokens":0,"rejected_prediction_tokens":0}""", true)]
    [InlineData("""{"other_tokens":7}""", true)]
    public void Buffered_reply_does_not_count_explicit_unrelayed_completion(string details, bool publish)
    {
        string json = """{"choices":[{"index":0,"message":{"content":"visible"}}],"usage":{"prompt_tokens":9,"completion_tokens":2,"total_tokens":11,"completion_tokens_details":"""
            + details + "}}";
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints)
            .GetMethod("FrameFromOpenAi", BindingFlags.Static | BindingFlags.NonPublic)!;
        string result = Assert.IsType<string>(frame.Invoke(null, new object?[]
            { "example-model", "fixture", json, false, false, false, null, null }));
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.Equal("visible", root.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(9, root.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(publish, root.TryGetProperty("eval_count", out var completion));
        if (publish) Assert.Equal(2, completion.GetInt32());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 5)]
    [InlineData(true, 9)]
    public void Buffered_chat_and_generate_expose_the_exact_optional_cache_subset(bool generate, int count)
    {
        string buffer = BufferedCache(""" "prompt_tokens_details":{"cached_tokens":""" + count + "}", generate);
        using var doc = JsonDocument.Parse(buffer);
        Assert.Equal(9, doc.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("eval_count").GetInt32());
        Assert.Equal(count, doc.RootElement.GetProperty("prompt_eval_cached_count").GetInt32());
    }

    [Theory]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":-1} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":10} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":4294967296} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":"2"} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":2.0} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":null} """)]
    [InlineData(""" "prompt_tokens_details":{"other_detail":3} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":2,"cached_tokens":2} """)]
    [InlineData(""" "prompt_tokens_details":{"cached_tokens":2,"Cached_Tokens":2} """)]
    [InlineData(""" "prompt_tokens_details":null,"prompt_tokens_details":{"cached_tokens":2} """)]
    [InlineData(""" "Prompt_Tokens_Details":{"cached_tokens":2} """)]
    [InlineData(""" "prompt_tokens_details":[] """)]
    public void Buffered_invalid_optional_cache_never_erases_independent_exact_totals(string detail)
    {
        using var doc = JsonDocument.Parse(BufferedCache(detail));
        Assert.Equal(9, doc.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("eval_count").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("prompt_eval_cached_count", out _));
    }

    [Fact]
    public void The_projection_itself_rejects_undecodable_cache_metadata_without_losing_totals()
    {
        using var doc = JsonDocument.Parse(BufferedCache(
            """ "prompt_tokens_details":{"cached_tokens":2,"\uD800":1} """, normalizeModel: false));
        Assert.Equal(9, doc.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("eval_count").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("prompt_eval_cached_count", out _));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 5)]
    [InlineData(true, 9)]
    public async Task Stream_chat_and_generate_emit_exact_cache_only_in_the_dispatched_terminal_reply(bool generate, int count)
    {
        var frames = await TranslateAsync(string.Join("\n\n", [Answer, Finish, CacheReport(count), CacheReport(count), "data: [DONE]", ""]),
            generate);
        Assert.True(frames.Length > 1);
        Assert.All(frames[..^1], frame => Assert.False(frame.TryGetProperty("prompt_eval_cached_count", out _)));
        AssertTerminal(frames, haveUsage: true);
        Assert.Equal(count, frames[^1].GetProperty("prompt_eval_cached_count").GetInt32());
    }

    [Theory]
    [InlineData("inconsistent snapshots", true)]
    [InlineData("different id", false)]
    [InlineData("contradictory model", false)]
    [InlineData("split prompt", true)]
    [InlineData("cache alias", true)]
    [InlineData("malformed earlier cache", true)]
    [InlineData("cache before finish", true)]
    [InlineData("no dispatched done", true)]
    public async Task Stream_uncertain_cache_cannot_be_recertified_or_grafted_onto_other_usage(string scenario, bool totals)
    {
        string prefix = Answer + "\n\n" + Finish + "\n\n";
        string suffix = "\n\ndata: [DONE]\n\n";
        string reports = scenario switch
        {
            "inconsistent snapshots" => CacheReport(4) + "\n\n" + CacheReport(5),
            "different id" => CacheReport(4).Insert("data: {".Length, """ "id":"other", """),
            "contradictory model" => CacheReport(4).Insert("data: {".Length, """ "model":"other", """),
            "split prompt" => """data: {"choices":[],"usage":{"prompt_tokens_details":{"cached_tokens":4}}}"""
                + "\n\n" + Usage,
            "cache alias" => """data: {"choices":[],"usage":{"Prompt_Tokens_Details":{"cached_tokens":4}}}"""
                + "\n\n" + CacheReport(4),
            "malformed earlier cache" => """data: {"choices":[],"usage":{"prompt_tokens_details":{"cached_tokens":-1}}}"""
                + "\n\n" + CacheReport(4),
            _ => CacheReport(4)
        };
        if (scenario == "contradictory model")
            prefix = prefix.Insert("data: {".Length, """ "model":"actual", """);
        if (scenario == "cache before finish") { prefix = Answer + "\n\n"; reports += "\n\n" + Finish; }
        if (scenario == "no dispatched done") suffix = "\n\ndata: [DONE]\n";
        var frames = await TranslateAsync(prefix + reports + suffix);
        AssertTerminal(frames, totals);
        Assert.False(frames[^1].TryGetProperty("prompt_eval_cached_count", out _));
    }

    [Theory]
    [InlineData("data: [DONE]\n\n", true)]
    [InlineData("data: [DONE]\n", false)]
    [InlineData("event: accounting\ndata: [DONE]\n\n", false)]
    public async Task Pumped_cache_needs_a_physically_dispatched_native_done_marker(string marker, bool exact)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false);
        using var input = new StringContent(string.Join("\n\n", [Answer, Finish, CacheReport(4), marker]),
            Encoding.UTF8, "text/event-stream");
        MethodInfo pump = typeof(LocalApiServerService).GetMethod("PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await Assert.IsAssignableFrom<Task>(pump.Invoke(null,
            new object[] { input, translator, "example-model", true, CancellationToken.None }));
        await translator.WriteDoneAsync(CancellationToken.None);
        var frames = ReadFrames(output);
        AssertTerminal(frames, haveUsage: true);
        Assert.Equal(exact, frames[^1].TryGetProperty("prompt_eval_cached_count", out var count));
        if (exact) Assert.Equal(4, count.GetInt32());
    }

    private static string BufferedCache(string detail, bool generate = false, bool normalizeModel = true)
    {
        string json = """{"choices":[{"index":0,"message":{"content":"visible"}}],"usage":{"prompt_tokens":9,"completion_tokens":2,"total_tokens":11,"""
            + detail + "}}";
        // Match the buffered proxy's model normalization without any runtime call.
        if (normalizeModel)
        {
            var upstream = Assert.IsType<System.Text.Json.Nodes.JsonObject>(System.Text.Json.Nodes.JsonNode.Parse(json));
            upstream["model"] = "example-model";
            json = upstream.ToJsonString();
        }
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints)
            .GetMethod("FrameFromOpenAi", BindingFlags.Static | BindingFlags.NonPublic)!;
        return Assert.IsType<string>(frame.Invoke(null, new object?[]
            { "example-model", "fixture", json, generate, false, false, null, null }));
    }

    private static string CacheReport(int cached) =>
        """data: {"choices":[],"usage":{"prompt_tokens":9,"completion_tokens":2,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":"""
        + cached + "}}}";

    [Fact]
    public async Task Invalid_prompt_alone_before_more_text_does_not_make_later_completion_stale()
    {
        const string invalid = """data: {"choices":[],"usage":{"prompt_tokens":"unknown"}}""";
        var frames = await TranslateAsync(string.Join("\n\n", new[] { Answer, invalid, More, Finish, Usage, "data: [DONE]", "" }));
        Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        Assert.False(frames[^1].TryGetProperty("prompt_eval_count", out _));
        Assert.Equal(2, frames[^1].GetProperty("eval_count").GetInt32());
    }

    [Fact]
    public async Task Malformed_direction_does_not_hide_contradictory_numeric_observations()
    {
        const string invalid = """data: {"choices":[],"usage":{"prompt_tokens":"unknown"}}""";
        const string disagrees = """data: {"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2}}""";
        var frames = await TranslateAsync(string.Join("\n\n", new[] { Answer, Finish, Usage, invalid, disagrees, "data: [DONE]", "" }));
        AssertTerminal(frames, haveUsage: false);
    }

    [Fact]
    public void Buffered_reply_with_malformed_prompt_keeps_exact_completion_and_text()
    {
        const string json = """{"choices":[{"message":{"content":"visible"}}],"usage":{"prompt_tokens":"unknown","completion_tokens":2}}""";
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints)
            .GetMethod("FrameFromOpenAi", BindingFlags.Static | BindingFlags.NonPublic)!;
        string result = Assert.IsType<string>(frame.Invoke(null, new object?[]
            { "example-model", "fixture", json, false, false, false, null, null }));
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.Equal("visible", root.GetProperty("message").GetProperty("content").GetString());
        Assert.False(root.TryGetProperty("prompt_eval_count", out _));
        Assert.Equal(2, root.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(Usage + "\n")]
    [InlineData(Usage)]
    [InlineData("event: accounting\n" + Usage + "\n\n")]
    [InlineData(Usage + "\nevent: accounting\n\n")]
    [InlineData("data\n" + Usage + "\n\n")]
    [InlineData(Usage + "\ndata: {}\n\n")]
    public async Task Undispatched_or_nonmessage_usage_cannot_certify_a_finished_reply(string tail)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + tail);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Theory]
    [InlineData(More + "\n\n", true)]
    [InlineData(Thinking + "\n\n", false)]
    public async Task Independent_later_output_invalidates_the_previously_dispatched_usage(string later, bool visible)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Usage + "\n\n" + later + Finish + "\n\n" + Usage + "\n\n");
        Assert.Equal(visible ? 3 : 2, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        if (visible) Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Theory]
    [InlineData("")]
    [InlineData("event: accounting\nevent: message\n")]
    [InlineData("event: accounting\nevent\n")]
    [InlineData("event: accounting\nevent:\n")]
    public async Task Normal_usage_and_final_event_type_keep_exact_counts(string eventType)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + eventType + Usage + "\n\n" + ": harmless\n\n");
        AssertTerminal(frames, haveUsage: true);
    }

    [Fact]
    public async Task Usage_in_the_same_dispatched_event_as_content_remains_supported()
    {
        const string sameFrame = """data: {"choices":[{"delta":{"content":"first"}}],"usage":{"prompt_tokens":9,"completion_tokens":2}}""";
        var frames = await TranslateAsync(sameFrame + "\n\n" + Finish + "\n\n" + "data: [DONE]\n\n");
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: true);
    }

    [Theory]
    [InlineData("""data: {"choices":[],"Usage":{"completion_tokens":4}}""")]
    [InlineData("""data: {"choices":[],"usage":{"Prompt_Tokens":8}}""")]
    [InlineData("""data: {"choices":[{"Index":3}]}""")]
    [InlineData("""data: {"choices":[{"index":0,"Index":3}]}""")]
    public async Task Dispatched_accounting_aliases_do_not_certify_an_earlier_or_later_count(string ambiguous)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + Usage + "\n\n"
            + ambiguous + "\n\n" + Usage + "\n\n");
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Theory]
    [InlineData("""data: {"choices":[{"delta":{"content":"second"}}],"usage":{"completion_tokens":2},"usage":{"completion_tokens":9}}""", true)]
    [InlineData("""data: {"choices":[],"usage":{"completion_tokens":2},"usage":{"completion_tokens":2}}""", false)]
    [InlineData("""data: {"choices":[],"usage":null,"usage":{"completion_tokens":2}}""", false)]
    public async Task Exact_duplicate_usage_suppresses_counts_without_erasing_assistant_text(string ambiguous, bool visible)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + ambiguous + "\n\n" + Finish + "\n\n" + Usage + "\n\n");
        Assert.Equal(visible ? 3 : 2, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        if (visible) Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Fact]
    public async Task Duplicate_structural_fields_still_fail_without_forwarding_ambiguous_text()
    {
        const string frame = """data: {"choices":[],"choices":[{"delta":{"content":"ambiguous"}}]}""";
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false);
        await Assert.ThrowsAsync<IOException>(() => translator.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n\n")).AsTask());
        Assert.Empty(ReadFrames(output));
    }

    [Fact]
    public async Task Duplicate_usage_remains_invalid_when_strict_logprobs_are_requested()
    {
        const string frame = """data: {"choices":[],"usage":null,"usage":{"completion_tokens":2}}""";
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false,
            includeThinking: false, includeLogprobs: true, requestedTopLogprobs: null);
        await Assert.ThrowsAsync<IOException>(() => translator.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n\n")).AsTask());
        Assert.Empty(ReadFrames(output));
    }

    [Fact]
    public async Task Final_dispatched_partial_usage_keeps_its_exact_direction_without_inference()
    {
        const string completionOnly = """data: {"choices":[],"usage":{"prompt_tokens":"unknown","completion_tokens":4}}""";
        var frames = await TranslateAsync(Answer + "\n\n" + More + "\n\n" + Finish + "\n\n"
            + completionOnly + "\n\n" + "data: [DONE]\n\n");
        Assert.Equal(3, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        JsonElement terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.False(terminal.TryGetProperty("prompt_eval_count", out _));
        Assert.Equal(4, terminal.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(Usage + "\n", false)]
    [InlineData("event: accounting\n" + Usage + "\n\n", false)]
    [InlineData(Usage + "\n\n", true)]
    public async Task Pumped_natural_eof_cannot_upgrade_unframed_usage(string tail, bool haveUsage)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false);
        using var source = new StringContent(Answer + "\n\n" + Finish + "\n\n" + tail, Encoding.UTF8, "text/event-stream");
        MethodInfo pump = typeof(LocalApiServerService).GetMethod("PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)pump.Invoke(null, new object[] { source, translator, "example-model", true, CancellationToken.None })!;
        await translator.WriteDoneAsync(CancellationToken.None);
        var frames = ReadFrames(output);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage);
    }

    private const string DifferentFinish = """data: {"choices":[{"finish_reason":"length"}]}""";

    [Theory]
    [InlineData(DifferentFinish + "\n")]
    [InlineData("event: unrelated\n" + DifferentFinish + "\n\n")]
    [InlineData(DifferentFinish + "\nevent: unrelated\n\n")]
    [InlineData(DifferentFinish + "\ndata: {}\n\n")]
    public async Task Undispatched_or_nonmessage_finish_cannot_overwrite_the_reported_reason(string tail)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + Usage + "\n\n" + tail);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: true);
    }

    [Fact]
    public async Task Done_only_completion_does_not_inherit_the_reason_from_a_custom_event()
    {
        var frames = await TranslateAsync(Answer + "\n\n" + "event: unrelated\n" + Finish + "\n\n"
            + Usage + "\n\n" + "data: [DONE]\n\n");
        Assert.True(frames[^1].GetProperty("done").GetBoolean());
        Assert.False(frames[^1].TryGetProperty("done_reason", out _));
        Assert.Equal(2, frames[^1].GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(Finish, true)]
    [InlineData(DifferentFinish, false)]
    public async Task Dispatched_finish_evidence_must_agree_without_losing_visible_output_or_counts(string second, bool agree)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + second + "\n\n" + Usage + "\n\n");
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        JsonElement terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal(agree, terminal.TryGetProperty("done_reason", out JsonElement reason));
        if (agree) Assert.Equal("stop", reason.GetString());
        Assert.Equal(9, terminal.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, terminal.GetProperty("eval_count").GetInt32());
    }

    [Fact]
    public async Task Held_finish_event_publishes_no_frame_until_completion_and_retains_its_reason_after_dispatch()
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: true);
        await translator.WriteAsync(Encoding.UTF8.GetBytes(Answer + "\n\n"));
        long afterContent = output.Length;
        await translator.WriteAsync(Encoding.UTF8.GetBytes(Finish + "\r\n"));
        Assert.Equal(afterContent, output.Length);
        await translator.WriteAsync(Encoding.UTF8.GetBytes("\r\n" + Usage + "\r\n\r\n"));
        Assert.Equal(afterContent, output.Length);
        await translator.WriteDoneAsync(CancellationToken.None);

        var frames = ReadFrames(output);
        Assert.Equal(2, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("response").GetString());
        AssertTerminal(frames, haveUsage: true);
    }

    [Theory]
    [InlineData("\"finish_reason\":\"stop\",\"finish_reason\":\"length\"")]
    [InlineData("\"finish_reason\":\"stop\",\"Finish_Reason\":\"length\"")]
    [InlineData("\"Finish_Reason\":\"length\"")]
    [InlineData("\"finish_reason\":\"\\uD800\"")]
    [InlineData("\"finish_reason\":\" stop \"")]
    [InlineData("\"finish_reason\":\"stop\\u0000\"")]
    [InlineData("\"finish_reason\":7")]
    public async Task Invalid_dispatched_reason_is_omitted_without_losing_text_or_exact_usage(string field)
    {
        string frame = "data: {\"choices\":[{\"delta\":{\"content\":\"second\"}," + field + "}]}";
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + frame + "\n\n" + Usage + "\n\n");
        Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        Assert.False(frames[^1].TryGetProperty("done_reason", out _));
        Assert.Equal(9, frames[^1].GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, frames[^1].GetProperty("eval_count").GetInt32());
    }

    [Fact]
    public async Task Exact_custom_finish_from_the_same_event_as_final_output_is_preserved()
    {
        const string frame = """data: {"choices":[{"delta":{"content":"second"},"finish_reason":"provider-limited"}]}""";
        var frames = await TranslateAsync(Answer + "\n\n" + frame + "\n\n" + Usage + "\n\n");
        Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("provider-limited", frames[^1].GetProperty("done_reason").GetString());
        Assert.Equal(2, frames[^1].GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData("""[{"index":0,"delta":{"content":"visible"}}]""", true)]
    [InlineData("""[{"delta":{"content":"visible"}}]""", true)]
    [InlineData("""[{"index":0,"delta":{"content":"visible"}},{"index":1,"delta":{"content":"other"}}]""", false)]
    [InlineData("""[{"index":1,"delta":{"content":"visible"}}]""", false)]
    [InlineData("""[{"index":"0","delta":{"content":"visible"}}]""", false)]
    [InlineData("""[{"index":null,"delta":{"content":"visible"}}]""", false)]
    public async Task Only_one_unambiguous_choice_can_certify_ollama_counts(string choices, bool haveUsage)
    {
        string answer = "data: {\"choices\":" + choices + "}";
        var frames = await TranslateAsync(answer + "\n\n" + Finish + "\n\n" + Usage + "\n\n");
        Assert.Equal("visible", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage);
    }

    [Theory]
    [InlineData("""[{"index":0,"message":{"content":"visible"}}]""", true)]
    [InlineData("""[{"message":{"content":"visible"}}]""", true)]
    [InlineData("""[{"index":0,"message":{"content":"visible"}},{"index":1,"message":{"content":"other"}}]""", false)]
    [InlineData("""[{"index":1,"message":{"content":"visible"}}]""", false)]
    [InlineData("""[{"index":0,"index":0,"message":{"content":"visible"}}]""", false)]
    public void Buffered_reply_preserves_text_but_excludes_aggregate_usage(string choices, bool haveUsage)
    {
        string json = "{\"choices\":" + choices + ",\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}";
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints)
            .GetMethod("FrameFromOpenAi", BindingFlags.Static | BindingFlags.NonPublic)!;
        string result = Assert.IsType<string>(frame.Invoke(null, new object?[]
            { "example-model", "fixture", json, false, false, false, null, null }));
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal("visible", root.GetProperty("message").GetProperty("content").GetString());
        Assert.Equal(haveUsage, root.TryGetProperty("prompt_eval_count", out JsonElement prompt));
        Assert.Equal(haveUsage, root.TryGetProperty("eval_count", out JsonElement completion));
        if (haveUsage)
        {
            Assert.Equal(9, prompt.GetInt32());
            Assert.Equal(2, completion.GetInt32());
        }
    }

    [Theory]
    [InlineData("", "", "", true)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "\"id\":\"reply\",", true)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "\"id\":\"other\",", false)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"other\",", "\"id\":\"reply\",", false)]
    [InlineData("", "", "\"id\":\"reply\",", false)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "", false)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "\"id\":null,", false)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "\"ID\":\"reply\",", false)]
    [InlineData("\"id\":\"reply\",", "\"id\":\"reply\",", "\"id\":\"reply \",", false)]
    public async Task Native_ollama_usage_cannot_be_grafted_onto_another_completion(
        string answerId, string finishId, string usageId, bool haveUsage)
    {
        static string Stamp(string frame, string id) => frame.Insert("data: {".Length, id);
        JsonElement[] frames = await TranslateAsync(Stamp(Answer, answerId) + "\n\n"
            + Stamp(Finish, finishId) + "\n\n" + Stamp(Usage, usageId) + "\n\n");
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage);
    }

    private static async Task<JsonElement[]> TranslateAsync(string input, bool generate = false)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate);
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        // Framing comes from line endings rather than WriteAsync call boundaries.
        for (int start = 0; start < bytes.Length; start += 7)
            await translator.WriteAsync(bytes.AsMemory(start, Math.Min(7, bytes.Length - start)));
        await translator.WriteDoneAsync(CancellationToken.None);
        return ReadFrames(output);
    }

    private static JsonElement[] ReadFrames(MemoryStream output) =>
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => { using var doc = JsonDocument.Parse(line); return doc.RootElement.Clone(); })
            .ToArray();

    private static void AssertTerminal(JsonElement[] frames, bool haveUsage)
    {
        JsonElement terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.Equal(haveUsage, terminal.TryGetProperty("prompt_eval_count", out JsonElement prompt));
        Assert.Equal(haveUsage, terminal.TryGetProperty("eval_count", out JsonElement completion));
        if (haveUsage)
        {
            Assert.Equal(9, prompt.GetInt32());
            Assert.Equal(2, completion.GetInt32());
        }
    }
}
