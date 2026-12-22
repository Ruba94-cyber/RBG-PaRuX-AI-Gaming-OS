using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpDedicatedUsageFreshnessTests
{
    private const string First = """{"choices":[{"delta":{"content":"first"}}]}""";
    private const string More = """{"choices":[{"delta":{"content":"second"}}]}""";
    private const string Reasoning = """{"choices":[{"delta":{"reasoning_content":"reasoning"}}]}""";
    private const string Stop = """{"choices":[{"delta":{},"finish_reason":"stop"}]}""";
    private const string Usage = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11}}""";
    private const string Rates = """{"choices":[],"timings":{"predicted_per_second":12.5}}""";

    private const string EarlyMixed = """{"choices":[{"delta":{"content":"first"}}],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}}""";

    [Theory]
    [InlineData("both-null", true)]
    [InlineData("completion-null", true)]
    [InlineData("total-null", true)]
    [InlineData("extension-details", false)]
    [InlineData("null-prompt", false)]
    [InlineData("zero-prompt", false)]
    [InlineData("oversized-prompt", false)]
    [InlineData("negative-prompt", false)]
    [InlineData("output-present", false)]
    [InlineData("aggregate-present", false)]
    [InlineData("malformed-aggregate", false)]
    [InlineData("duplicate-prompt", false)]
    [InlineData("alias-output", false)]
    [InlineData("absent-choices", false)]
    [InlineData("missing-model", false)]
    [InlineData("different-id", false)]
    [InlineData("different-model", false)]
    [InlineData("previous-full", false)]
    [InlineData("trailing-full", false)]
    [InlineData("trailing-repeat", false)]
    [InlineData("trailing-content", false)]
    [InlineData("before-finish", false)]
    [InlineData("noncanonical-event", false)]
    [InlineData("missing-done", false)]
    public async Task Isolated_terminal_nullable_usage_proves_only_positive_same_turn_input(string scenario, bool exact)
    {
        JsonObject Bound(string json)
        {
            var frame = JsonNode.Parse(json)!.AsObject();
            frame["id"] = "completion-local";
            frame["model"] = "local/fixture-canonical";
            return frame;
        }

        var first = Bound(First);
        var stop = Bound(Stop);
        var terminal = Bound("""{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":null,"total_tokens":null}}""");
        JsonObject counters = terminal["usage"]!.AsObject();
        switch (scenario)
        {
            case "completion-null": counters.Remove("total_tokens"); break;
            case "total-null": counters.Remove("completion_tokens"); break;
            case "extension-details": counters["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = 4 }; break;
            case "null-prompt": counters["prompt_tokens"] = null; break;
            case "zero-prompt": counters["prompt_tokens"] = 0; break;
            case "oversized-prompt": counters["prompt_tokens"] = 2147483648L; break;
            case "negative-prompt": counters["prompt_tokens"] = -1; break;
            case "output-present": counters["completion_tokens"] = 3; break;
            case "aggregate-present": counters["total_tokens"] = 12; break;
            case "malformed-aggregate": counters["total_tokens"] = "12"; break;
            case "alias-output": counters["Completion_Tokens"] = null; break;
            case "absent-choices": terminal.Remove("choices"); break;
            case "missing-model": terminal.Remove("model"); break;
            case "different-id": terminal["id"] = "other-completion"; break;
            case "different-model": terminal["model"] = "local/replacement"; break;
        }

        // Known timing/estimated cache counters must never fill this new
        // provider prompt-only result. Keep the fixture entirely in memory.
        if (exact)
            terminal["timings"] = new JsonObject { ["predicted_n"] = 4, ["cache_n"] = 3, ["prompt_per_second"] = 4.5 };
        string usageText = terminal.ToJsonString();
        if (scenario == "duplicate-prompt")
            usageText = usageText.Replace("\"prompt_tokens\":12", "\"prompt_tokens\":12,\"prompt_tokens\":13", StringComparison.Ordinal);

        string firstText = first.ToJsonString(), stopText = stop.ToJsonString();
        string full = Bound(Usage).ToJsonString();
        string wire = scenario switch
        {
            "previous-full" => Sse(firstText, stopText, full, usageText),
            "trailing-full" => Sse(firstText, stopText, usageText, full),
            "trailing-repeat" => Sse(firstText, stopText, usageText, usageText),
            "trailing-content" => Sse(firstText, stopText, usageText, Bound(More).ToJsonString()),
            "before-finish" => Sse(firstText, usageText, stopText),
            "noncanonical-event" => $"data: {firstText}\n\ndata: {stopText}\n\nevent: diagnostic\ndata: {usageText}\n\ndata: [DONE]\n\n",
            "missing-done" => $"data: {firstText}\n\ndata: {stopText}\n\ndata: {usageText}\n\n",
            _ => Sse(firstText, stopText, usageText)
        };
        var result = await RunAsync([wire]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Empty(result.Calls);
        if (!exact)
        {
            Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
            return;
        }

        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        var emitted = report["usage"]!.AsObject();
        Assert.Equal("prompt_tokens", Assert.Single(emitted).Key);
        Assert.Equal(12, emitted["prompt_tokens"]!.GetValue<int>());
        Assert.Null(report["timings"]);
    }

    [Theory]
    [InlineData("""[{"role":"user","content":"Inspect this synthetic text."}]""", true, false)]
    [InlineData("""[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,fixture"}},{"type":"text","text":"Inspect this synthetic text."}]}]""", true, false)]
    [InlineData("""[{"role":"user","content":"Inspect this synthetic text."}]""", true, true)]
    [InlineData("""[{"role":"user","content":"   "}]""", false, false)]
    [InlineData("""[{"role":"user","content":[{"type":"image_url","image_url":{"url":"data:image/png;base64,fixture"}}]}]""", false, false)]
    [InlineData("""[{"role":"assistant","content":"An earlier assistant message."}]""", false, false)]
    [InlineData("""[{"role":"user","content":"older user"},{"role":"user","content":""}]""", false, false)]
    [InlineData("""[{"role":"user","Content":"aliased user"}]""", false, false)]
    public async Task A_bound_dispatched_user_message_cannot_report_zero_input(
        string sentMessages, bool hasProvenText, bool timingOnly)
    {
        const string native = """{"choices":[],"usage":{"prompt_tokens":0,"completion_tokens":3,"total_tokens":3,"prompt_tokens_details":{"cached_tokens":0}}}""";
        const string timing = """{"choices":[],"timings":{"prompt_n":0,"cache_n":0,"predicted_n":3}}""";
        var result = await RunAsync([Sse(First, Stop, timingOnly ? timing : native, Rates)], wireMessages: [sentMessages]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(3, summary["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(hasProvenText ? null : (int?)0, summary["usage"]!["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(hasProvenText ? null : (int?)3, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(hasProvenText ? null : (int?)0, summary["timings"]!["cache_n"]?.GetValue<int>());
        Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_untrustworthy_prompt_only_withdraws_aggregate_input_and_cache(bool exactSecondDispatch)
    {
        const string tool = """{"choices":[{"delta":{"tool_calls":[{"id":"call_fixture","index":0,"function":{"name":"local_fixture","arguments":"{}"}}]}}]}""";
        const string finish = """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""";
        const string complete = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":4,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":2}}}""";
        const string zero = """{"choices":[],"usage":{"prompt_tokens":0,"completion_tokens":3,"total_tokens":3,"prompt_tokens_details":{"cached_tokens":0}}}""";
        const string user = """[{"role":"user","content":"Read the synthetic fixture."}]""";
        const string toolOnly = """[{"role":"tool","content":"Only the tool result was sent."}]""";
        var result = await RunAsync([Sse(tool, finish, complete), Sse(First, Stop, zero)], allowFixtureTool: true,
            wireMessages: [user, exactSecondDispatch ? user : toolOnly]);
        Assert.Equal(("local_fixture", "{}"), Assert.Single(result.Calls));
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(7, summary["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(exactSecondDispatch ? null : (int?)8, summary["usage"]!["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(exactSecondDispatch ? null : (int?)15, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(exactSecondDispatch ? null : (int?)2, summary["timings"]?["cache_n"]?.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"messages":[{"role":"user","content":"x"}]}""", true)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"text","text":"x"}]}]}""", true)]
    [InlineData("""{"messages":[{"role":"user","content":"	 " }]}""", false)]
    [InlineData("""{"messages":[{"Role":"user","content":"x"}]}""", false)]
    [InlineData("""{"Messages":[{"role":"user","content":"x"}]}""", false)]
    [InlineData("""{"messages":[{"role":"user","content":"x","Content":"y"}]}""", false)]
    [InlineData("""{"messages":[{"role":"user","content":"x","content":"y"}]}""", false)]
    [InlineData("""{"messages":[{"role":"user","content":[{"Type":"text","text":"x"}]}]}""", false)]
    [InlineData("""{"messages":[{"role":"user","content":[{"type":"image_url","text":"not a text part"}]}]}""", false)]
    public void Only_canonical_nonblank_user_text_counts_as_wire_evidence(string wireJson, bool observed)
    {
        Assert.Equal(observed, StreamingMcpToolLoop.ObservesSentUserText(wireJson));
        Assert.False(StreamingMcpToolLoop.ObservesSentUserText(wireJson + new string(' ', 256 * 1024)));
    }

    [Theory]
    [InlineData(First, "content", "first")]
    [InlineData(Reasoning, "reasoning_content", "reasoning")]
    [InlineData("""{"choices":[{"delta":{"role":"assistant","content":"","reasoning_content":"","tool_calls":[]}}]}""", null, null)]
    public async Task Zero_is_exact_only_for_a_round_with_no_generated_output(string delta, string? field, string? observed)
    {
        const string zero = """{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":0,"total_tokens":12,"prompt_tokens_details":{"cached_tokens":2}}}""";
        var result = await RunAsync([Sse(delta, Stop, zero, Rates)]);
        if (field is not null) Assert.Contains(result.Frames, frame => DeltaField(frame, field) == observed);
        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(12, report["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(field is null ? 0 : (int?)null, report["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(field is null ? 12 : (int?)null, report["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(2, report["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(12.5, report["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData("""{"audio_tokens":2}""", true, false)]
    [InlineData("""{"rejected_prediction_tokens":2}""", false, false)]
    [InlineData("""{"audio_tokens":"2"}""", false, false)]
    [InlineData("""{"rejected_prediction_tokens":-1}""", true, false)]
    [InlineData("""{"Audio_Tokens":0}""", true, false)]
    [InlineData("""{"Rejected_Prediction_Tokens":0}""", false, false)]
    [InlineData("""{"audio_tokens":0,"rejected_prediction_tokens":null}""", true, true)]
    [InlineData("""{"rejected_prediction_tokens":0,"audio_tokens":null}""", false, true)]
    [InlineData("{}", true, true)]
    public async Task The_selected_phase_cannot_certify_output_that_this_bridge_did_not_relay(
        string subsets, bool dedicated, bool exact)
    {
        JsonObject reported = JsonNode.Parse(dedicated ? Usage : Stop)!.AsObject();
        reported["usage"] = JsonNode.Parse(
            """{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}""");
        reported["usage"]!["completion_tokens_details"] = JsonNode.Parse(subsets);
        var result = await RunAsync([dedicated ? Sse(First, Stop, reported.ToJsonString(), Rates)
            : Sse(First, reported.ToJsonString(), Rates)]);
        Assert.Empty(result.Calls);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(exact ? 3 : (int?)null, summary["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(exact ? 11 : (int?)null, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(2, summary["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
    }

    [Fact]
    public async Task A_zero_native_tool_round_does_not_make_later_completion_totals_exact()
    {
        const string tool = """{"choices":[{"delta":{"tool_calls":[{"id":"call_zero","index":0,"function":{"name":"local_fixture","arguments":"{}"}}]}}]}""";
        const string finish = """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""";
        const string zero = """{"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":0,"total_tokens":12}}""";
        var result = await RunAsync([Sse(tool, finish, zero), Sse(First, Stop, Usage)], allowFixtureTool: true);
        Assert.Equal(("local_fixture", "{}"), Assert.Single(result.Calls));
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(20, report["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Null(report["usage"]!["completion_tokens"]);
        Assert.Null(report["usage"]!["total_tokens"]);
    }

    [Fact]
    public async Task A_zero_timing_counter_does_not_supersede_observed_output()
    {
        const string zero = """{"choices":[],"timings":{"prompt_n":10,"cache_n":2,"predicted_n":0,"predicted_per_second":12.5}}""";
        var result = await RunAsync([Sse(First, Stop, zero)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(12, report["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Null(report["usage"]!["completion_tokens"]);
        Assert.Null(report["usage"]!["total_tokens"]);
        Assert.Equal(2, report["timings"]!["cache_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(More, "content", "second")]
    [InlineData(Reasoning, "reasoning_content", "reasoning")]
    public async Task Later_output_retires_mixed_completion_without_recounting_or_dropping_prompt_and_rates(
        string later, string field, string visible)
    {
        const string timings = """{"choices":[],"timings":{"prompt_n":6,"cache_n":2,"predicted_n":3,"predicted_per_second":12.5}}""";
        const string roleOnly = """{"choices":[{"delta":{"role":"assistant"}}],"usage":{"completion_tokens":3}}""";
        var result = await RunAsync([Sse(EarlyMixed, later, roleOnly, Stop, timings)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Contains(result.Frames, frame => DeltaField(frame, field) == visible);
        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, report["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Null(report["usage"]!["completion_tokens"]);
        Assert.Null(report["usage"]!["total_tokens"]);
        Assert.Equal(2, report["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(12.5, report["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_final_mixed_or_dedicated_report_can_replace_retired_completion(bool dedicated)
    {
        const string finalMixed = """{"choices":[{"delta":{"content":"second"},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13,"prompt_tokens_details":{"cached_tokens":2}}}""";
        const string finalDedicated = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":5,"total_tokens":13,"prompt_tokens_details":{"cached_tokens":2}}}""";
        var result = await RunAsync([dedicated ? Sse(EarlyMixed, More, Stop, finalDedicated)
            : Sse(EarlyMixed, finalMixed)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "second");
        var report = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, report["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(5, report["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(13, report["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Empty(result.Calls);
    }

    [Fact]
    public async Task A_later_tool_fragment_does_not_make_an_early_mixed_report_the_completion_count()
    {
        const string incompleteToolFrame = """{"choices":[{"delta":{"tool_calls":[{"id":"call_fixture","index":0,"function":{"name":"local_fixture","arguments":"{}"}}]}}]}""";
        // Exercise the real parser with tools explicitly disabled, not the execution loop.
        var loop = new StreamingMcpToolLoop(new JsonObject(), new JsonArray(),
            (_, _) => throw new InvalidOperationException("No provider request."),
            (_, _, _) => throw new InvalidOperationException("No tool dispatch."),
            (_, _) => Task.CompletedTask, 1, 1, 1024);
        using var providerReply = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Sse(EarlyMixed, incompleteToolFrame, Stop), Encoding.UTF8, "text/event-stream")
        };
        var parse = typeof(StreamingMcpToolLoop).GetMethod("StreamTurnAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(parse.Invoke(loop, [providerReply, false, CancellationToken.None]));
        await task;
        var turn = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var counts = Assert.IsType<PaRuX.Intelligence.ChatTokenUsage>(turn.GetType().GetMethod("GetUsage")!.Invoke(turn, null));
        Assert.Equal(8, counts.PromptTokens);
        Assert.Null(counts.CompletionTokens);
    }

    [Theory]
    [InlineData(More, "content", "second")]
    [InlineData(Reasoning, "reasoning_content", "reasoning")]
    public async Task More_text_after_dedicated_usage_withholds_counts_without_dropping_output_or_rates(
        string later, string field, string value)
    {
        const string mixed = """{"choices":[{"delta":{"content":"first"}}],"usage":{"prompt_tokens":8,"completion_tokens":3}}""";
        const string timings = """{"choices":[],"timings":{"prompt_n":7,"cache_n":1,"predicted_n":3,"predicted_per_second":12.5}}""";
        var result = await RunAsync([Sse(mixed, Usage, later, Stop, timings)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Contains(result.Frames, frame => DeltaField(frame, field) == value);
        Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(12.5, Assert.Single(result.Frames, frame => frame["timings"] is not null)
            ["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"prompt_tokens_details\":{}}", false)]
    [InlineData("null", true)]
    public async Task Explicit_empty_terminal_usage_does_not_inherit_older_counts_or_cache(string terminal, bool compatible)
    {
        const string mixed = """{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":8,"completion_tokens":3}}""";
        const string timings = """{"choices":[],"timings":{"prompt_n":7,"cache_n":1,"predicted_n":3,"predicted_per_second":12.5}}""";
        var result = await RunAsync([Sse(First, mixed, "{\"choices\":[],\"usage\":" + terminal + "}", timings)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        JsonNode frame = Assert.Single(result.Frames, item => item["timings"] is not null);
        Assert.Equal(12.5, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Equal(compatible ? 11 : (int?)null, frame["usage"]?["total_tokens"]?.GetValue<int>());
        Assert.Equal(compatible ? 1 : (int?)null, frame["timings"]!["cache_n"]?.GetValue<int>());
        Assert.Empty(result.Calls);
    }

    [Fact]
    public async Task Final_dedicated_usage_survives_finish_and_empty_delta_metadata()
    {
        const string metadata = """{"choices":[{"delta":{"role":"assistant","content":"","reasoning_content":"","tool_calls":[]}}]}""";
        var result = await RunAsync([Sse(First, More, Usage, metadata, Stop, Rates)]);
        var counts = Assert.Single(result.Frames, frame => frame["usage"] is not null)["usage"]!;
        Assert.Equal(8, counts["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, counts["completion_tokens"]!.GetValue<int>());
        Assert.Equal(11, counts["total_tokens"]!.GetValue<int>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Only_a_dedicated_tail_after_the_new_finish_can_replace_stale_usage(bool newFinish, bool partial)
    {
        const string refreshed = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":7,"total_tokens":15,"prompt_tokens_details":{"cached_tokens":1}}}""";
        const string refreshedPartial = """{"choices":[],"usage":{"completion_tokens":7}}""";
        const string timings = """{"choices":[],"timings":{"prompt_n":3,"cache_n":5,"predicted_n":3,"predicted_per_second":12.5}}""";
        string[] data = newFinish
            ? [First, Stop, Usage, More, Stop, partial ? refreshedPartial : refreshed, timings]
            : [First, Stop, Usage, More, Usage, timings];
        var result = await RunAsync([Sse(data)]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "second");
        if (!newFinish)
        {
            Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
            return;
        }
        var measured = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        var counts = measured["usage"]!;
        Assert.Equal(7, counts["completion_tokens"]!.GetValue<int>());
        Assert.Equal(12.5, measured["timings"]!["predicted_per_second"]!.GetValue<double>());
        if (partial)
        {
            Assert.Null(counts["prompt_tokens"]);
            Assert.Null(counts["total_tokens"]);
            Assert.Null(measured["timings"]!["cache_n"]);
        }
        else
        {
            Assert.Equal(8, counts["prompt_tokens"]!.GetValue<int>());
            Assert.Equal(15, counts["total_tokens"]!.GetValue<int>());
            Assert.Equal(1, measured["timings"]!["cache_n"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Split_tool_arguments_invalidate_only_a_preceding_report_not_tool_execution(bool usageLast)
    {
        const string toolStart = """{"choices":[{"delta":{"tool_calls":[{"id":"call_1","index":0,"function":{"name":"local_fixture","arguments":"{"}}]}}]}""";
        const string toolEnd = """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"}}]}}]}""";
        const string toolFinish = """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""";
        string toolRound = usageLast ? Sse(toolStart, toolEnd, toolFinish, Usage)
            : Sse(toolStart, Usage, toolEnd, toolFinish);
        var result = await RunAsync([toolRound, Sse(First, Stop, Usage)], allowFixtureTool: true);
        Assert.Equal(("local_fixture", "{}"), Assert.Single(result.Calls));
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        if (usageLast)
        {
            var counts = Assert.Single(result.Frames, frame => frame["usage"] is not null)["usage"]!;
            Assert.Equal(16, counts["prompt_tokens"]!.GetValue<int>());
            Assert.Equal(6, counts["completion_tokens"]!.GetValue<int>());
            Assert.Equal(22, counts["total_tokens"]!.GetValue<int>());
        }
        else Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task A_dispatched_standard_usage_event_accepts_physical_line_endings(string newline)
    {
        string wire = string.Join(newline, new[]
        {
            "data: " + First, "", "data: " + Stop, "", "event: message", "data: " + Usage, "",
            "data: [DONE]", "", ""
        });
        var result = await RunAsync([wire]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Equal(11, Assert.Single(result.Frames, frame => frame["usage"] is not null)
            ["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData("custom-before")]
    [InlineData("custom-after")]
    [InlineData("multiple-data")]
    [InlineData("no-final-newline")]
    [InlineData("no-blank-event-boundary")]
    [InlineData("done-before-blank")]
    public async Task Undispatched_or_ambiguous_events_cannot_certify_usage_but_keep_visible_text(string scenario)
    {
        string usageLine = "data: " + Usage;
        string tail = scenario switch
        {
            "custom-before" => "event: diagnostic\n" + usageLine + "\n\n" + "data: [DONE]\n\n",
            "custom-after" => usageLine + "\nevent: diagnostic\n\n" + "data: [DONE]\n\n",
            "multiple-data" => usageLine + "\n" + usageLine + "\n\n" + "data: [DONE]\n\n",
            "no-final-newline" => usageLine,
            "no-blank-event-boundary" => usageLine + "\n",
            "done-before-blank" => usageLine + "\ndata: [DONE]\n\n",
            _ => throw new InvalidOperationException("unknown synthetic event case")
        };
        var result = await RunAsync(["data: " + First + "\n\ndata: " + Stop + "\n\n" + tail]);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
        Assert.Empty(result.Calls);
    }

    [Fact]
    public async Task The_legacy_done_line_does_not_wait_for_a_held_tail_to_check_prior_dispatched_usage()
    {
        string wire = "data: " + First + "\n\ndata: " + Stop + "\n\ndata: " + Usage + "\n\ndata: [DONE]\n";
        var result = await RunAsync([wire], rejectTailRead: true);
        Assert.Equal(11, Assert.Single(result.Frames, frame => frame["usage"] is not null)
            ["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData("""{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"Completion_Tokens":9,"total_tokens":11}}""", false)]
    [InlineData("""{"choices":[],"timings":{"prompt_n":8,"Prompt_N":9,"predicted_n":3}}""", false)]
    [InlineData("""{"choices":[{"delta":{"content":"","Content":"unrendered"}}]}""", false)]
    [InlineData("""{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"vendor_Completion_Tokens":9,"total_tokens":11}}""", true)]
    public async Task Nested_accounting_aliases_cannot_certify_a_later_dispatched_usage_report(string frame, bool exact)
    {
        var result = await RunAsync([Sse(First, frame, Stop, Usage)]);
        Assert.Contains(result.Frames, node => DeltaField(node, "content") == "first");
        Assert.Empty(result.Calls);
        if (exact)
            Assert.Equal(11, Assert.Single(result.Frames, node => node["usage"] is not null)
                ["usage"]!["total_tokens"]!.GetValue<int>());
        else
            Assert.DoesNotContain(result.Frames, node => node["usage"] is not null || node["timings"] is not null);
    }

    [Theory]
    [InlineData("""{"prompt_tokens_details":{"cached_tokens":2},"Prompt_Tokens_Details":{"cached_tokens":6}}""", null)]
    [InlineData("""{"Prompt_Tokens_Details":{"cached_tokens":6}}""", null)]
    [InlineData("""{"prompt_tokens_details":{"cached_tokens":2,"Cached_Tokens":6}}""", null)]
    [InlineData("""{"prompt_tokens_details":{"Cached_Tokens":6}}""", null)]
    [InlineData("""{"prompt_tokens_details":{"cached_tokens":2,"vendor_Cached_Tokens":6}}""", 2)]
    public async Task Ambiguous_cache_details_do_not_certify_cached_tokens_or_erase_independent_counts(
        string extraUsage, int? expectedCache)
    {
        JsonObject report = JsonNode.Parse(Usage)!.AsObject();
        var usage = (JsonObject)report["usage"]!;
        foreach (var member in JsonNode.Parse(extraUsage)!.AsObject())
            usage[member.Key] = member.Value?.DeepClone();
        const string timings = """{"choices":[],"timings":{"prompt_n":6,"cache_n":2,"predicted_n":3,"predicted_per_second":12.5}}""";
        var result = await RunAsync([Sse(First, Stop, timings, report.ToJsonString())]);
        Assert.Contains(result.Frames, node => DeltaField(node, "content") == "first");
        Assert.Empty(result.Calls);
        var summary = Assert.Single(result.Frames, node => node["usage"] is not null);
        Assert.Equal(8, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, summary["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(11, summary["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Equal(expectedCache, summary["timings"]!["cache_n"]?.GetValue<int>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Canonical_cache_counts_include_known_zero(int expected)
    {
        JsonObject report = JsonNode.Parse(Usage)!.AsObject();
        report["usage"]!["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = expected };
        var result = await RunAsync([Sse(First, Stop, report.ToJsonString())]);
        var summary = Assert.Single(result.Frames, node => node["usage"] is not null);
        Assert.Equal(11, summary["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(expected, summary["timings"]!["cache_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("matched-id", true)]
    [InlineData("legacy-no-ids", true)]
    [InlineData("mixed-use", true)]
    [InlineData("different-id", false)]
    [InlineData("reply-id-only", false)]
    [InlineData("usage-id-only", false)]
    [InlineData("different-choice-id", false)]
    [InlineData("wrong-index", false)]
    [InlineData("wrong-index-type", false)]
    [InlineData("multi-choice", false)]
    [InlineData("bad-id", false)]
    [InlineData("invalid-choices", false)]
    public async Task Exact_usage_requires_one_matching_visible_choice_and_completion_identity(string scenario, bool hasUsage)
    {
        JsonObject first = JsonNode.Parse(First)!.AsObject();
        JsonObject stop = JsonNode.Parse(Stop)!.AsObject();
        JsonObject metrics = JsonNode.Parse(Usage)!.AsObject();
        metrics["timings"] = new JsonObject { ["predicted_per_second"] = 12.5 };
        if (scenario != "legacy-no-ids")
        {
            first["id"] = "completion-local";
            stop["id"] = "completion-local";
            metrics["id"] = "completion-local";
        }
        switch (scenario)
        {
            case "mixed-use":
                stop["usage"] = metrics["usage"]!.DeepClone();
                stop["timings"] = metrics["timings"]!.DeepClone();
                break;
            case "different-id": metrics["id"] = "other-completion"; break;
            case "reply-id-only": metrics.Remove("id"); break;
            case "usage-id-only": first.Remove("id"); stop.Remove("id"); break;
            case "different-choice-id": stop["id"] = "other-completion"; break;
            case "wrong-index": first["choices"]![0]!["index"] = 1; break;
            case "wrong-index-type": first["choices"]![0]!["index"] = "0"; break;
            case "multi-choice":
                first["choices"]!.AsArray().Add(new JsonObject { ["index"] = 1, ["delta"] = new JsonObject() });
                break;
            case "bad-id": metrics["id"] = "completion local"; break;
            case "invalid-choices": metrics["choices"] = null; break;
        }
        string wire = scenario == "mixed-use" ? Sse(first.ToJsonString(), stop.ToJsonString())
            : Sse(first.ToJsonString(), stop.ToJsonString(), metrics.ToJsonString());
        var result = await RunAsync([wire]);

        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Empty(result.Calls);
        if (hasUsage)
        {
            JsonNode summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
            Assert.Equal(11, summary["usage"]!["total_tokens"]!.GetValue<int>());
            Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
        }
        else
        {
            Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null);
            Assert.DoesNotContain(result.Frames, frame => frame["timings"] is not null);
        }
    }

    [Theory]
    [InlineData("matching-observed-model", true)]
    [InlineData("all-omitted", true)]
    [InlineData("model-only-on-reply", true)]
    [InlineData("model-only-on-usage", true)]
    [InlineData("model-only-heartbeat-is-not-evidence", true)]
    [InlineData("early-choice-model-changes", false)]
    [InlineData("finish-model-changes", false)]
    [InlineData("usage-model-changes", false)]
    [InlineData("usage-model-case-changes", false)]
    [InlineData("mixed-finish-model-changes", false)]
    [InlineData("timing-model-changes", false)]
    [InlineData("model-null", false)]
    [InlineData("model-numeric", false)]
    [InlineData("model-empty", false)]
    [InlineData("model-space", false)]
    [InlineData("model-control", false)]
    [InlineData("model-overlength", false)]
    [InlineData("case-alias-model-member", false)]
    [InlineData("ambiguous-model-members", false)]
    public async Task Exact_prompt_and_cache_usage_stays_bound_to_the_observed_model(string scenario, bool hasUsage)
    {
        const string model = "local/fixture-canonical:v2";
        const string completionId = "completion-local";
        JsonObject first = JsonNode.Parse(First)!.AsObject();
        JsonObject more = JsonNode.Parse(More)!.AsObject();
        JsonObject stop = JsonNode.Parse(Stop)!.AsObject();
        JsonObject metrics = JsonNode.Parse(Usage)!.AsObject();
        foreach (JsonObject frame in new[] { first, more, stop, metrics })
        {
            frame["model"] = model;
            frame["id"] = completionId;
        }
        metrics["usage"]!["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = 2 };
        metrics["timings"] = new JsonObject { ["predicted_per_second"] = 12.5 };
        var frames = new List<JsonObject> { first, more, stop, metrics };
        switch (scenario)
        {
            case "all-omitted":
                foreach (JsonObject frame in frames) frame.Remove("model");
                break;
            case "model-only-on-reply": more.Remove("model"); stop.Remove("model"); metrics.Remove("model"); break;
            case "model-only-on-usage": first.Remove("model"); more.Remove("model"); stop.Remove("model"); break;
            case "model-only-heartbeat-is-not-evidence":
                frames.Insert(1, new JsonObject { ["choices"] = new JsonArray(), ["model"] = "heartbeat-only" });
                break;
            case "early-choice-model-changes": more["model"] = "other/model"; break;
            case "finish-model-changes": stop["model"] = "other/model"; break;
            case "usage-model-changes": metrics["model"] = "other/model"; break;
            case "usage-model-case-changes": metrics["model"] = model.ToUpperInvariant(); break;
            case "mixed-finish-model-changes":
                stop["model"] = "other/model";
                stop["usage"] = metrics["usage"]!.DeepClone();
                stop["timings"] = metrics["timings"]!.DeepClone();
                frames.RemoveAt(3);
                break;
            case "timing-model-changes":
                metrics.Remove("usage");
                metrics["model"] = "other/model";
                metrics["timings"]!["prompt_n"] = 6;
                metrics["timings"]!["cache_n"] = 2;
                metrics["timings"]!["predicted_n"] = 3;
                break;
            case "model-null": metrics["model"] = null; break;
            case "model-numeric": metrics["model"] = 47; break;
            case "model-empty": metrics["model"] = ""; break;
            case "model-space": metrics["model"] = "fixture model"; break;
            case "model-control": metrics["model"] = "fixture\u0000model"; break;
            case "model-overlength": metrics["model"] = new string('a', 257); break;
            case "case-alias-model-member": metrics.Remove("model"); metrics["Model"] = model; break;
            case "ambiguous-model-members": metrics["Model"] = model; break;
        }

        var result = await RunAsync([Sse(frames.Select(frame => frame.ToJsonString()).ToArray())],
            requestedModel: "friendly-requested-alias");
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "second");
        Assert.Contains(result.Frames, frame => frame["choices"] is JsonArray { Count: 1 } choices
            && choices[0]?["finish_reason"]?.GetValue<string>() == "stop");
        Assert.Empty(result.Calls);
        if (!hasUsage)
        {
            Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null || frame["timings"] is not null);
            return;
        }
        JsonNode summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, summary["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(11, summary["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(2, summary["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("round-1", "round-2", "canonical:v2", "canonical:v2", true)]
    [InlineData("round-1", "round-1", "canonical:v2", "canonical:v2", false)]
    [InlineData("round-1", "round-2", "canonical:v2", "other:v2", false)]
    [InlineData("round-1", "round-2", "canonical:v2", "Canonical:v2", false)]
    [InlineData("round-1", null, "canonical:v2", null, true)]
    [InlineData(null, null, null, null, true)]
    [InlineData(null, null, "canonical:v2", "other:v2", false)]
    [InlineData("round-1", "round-1", null, null, false)]
    public async Task Tool_turn_does_not_double_count_replayed_completion_or_mix_reported_models(
        string? firstId, string? secondId, string? firstModel, string? secondModel, bool shouldReport)
    {
        const string tool = """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_fixture","index":0,"function":{"name":"local_fixture","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""";
        const string counts = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}}""";
        static string Bind(string frame, string? id, string? model)
        {
            JsonObject obj = JsonNode.Parse(frame)!.AsObject();
            if (id is not null) obj["id"] = id;
            if (model is not null) obj["model"] = model;
            return obj.ToJsonString();
        }

        string beforeTool = Sse(Bind(tool, firstId, firstModel), Bind(counts, firstId, firstModel));
        string afterTool = Sse(Bind(First, secondId, secondModel), Bind(Stop, secondId, secondModel),
            Bind(counts, secondId, secondModel));
        var result = await RunAsync([beforeTool, afterTool], allowFixtureTool: true, requestedModel: "friendly-requested-alias");

        Assert.Single(result.Calls);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        if (!shouldReport)
        {
            Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null || frame["timings"] is not null);
            return;
        }

        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(16, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(6, summary["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(22, summary["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(4, summary["timings"]!["cache_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("original", "canonical:v2")]
    [InlineData("different", "canonical:v3")]
    public async Task Missing_middle_round_identity_does_not_clear_the_aggregate_fence(
        string finalId, string finalModel)
    {
        static string Bind(string frame, string id, string model)
        {
            JsonObject obj = JsonNode.Parse(frame)!.AsObject();
            obj["id"] = id;
            obj["model"] = model;
            return obj.ToJsonString();
        }

        const string firstCall = """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_first","index":0,"function":{"name":"local_fixture","arguments":"{\"page\":1}"}}]},"finish_reason":"tool_calls"}]}""";
        const string secondCall = """{"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_second","index":0,"function":{"name":"local_fixture","arguments":"{\"page\":2}"}}]},"finish_reason":"tool_calls"}]}""";
        var result = await RunAsync(
        [
            Sse(Bind(firstCall, "original", "canonical:v2"), Bind(Usage, "original", "canonical:v2")),
            Sse(secondCall, Usage),
            Sse(Bind(First, finalId, finalModel), Bind(Stop, finalId, finalModel), Bind(Usage, finalId, finalModel))
        ], allowFixtureTool: true);
        Assert.Equal(2, result.Calls.Count);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null || frame["timings"] is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Metrics_without_generated_or_finished_choice_evidence_do_not_certify_an_answer(bool roleOnly)
    {
        const string metadata = """{"choices":[{"index":0,"delta":{"role":"assistant"}}]}""";
        var result = await RunAsync([roleOnly ? Sse(metadata, Usage, Rates) : Sse(Usage, Rates)]);
        Assert.DoesNotContain(result.Frames, frame => frame["usage"] is not null || frame["timings"] is not null);
        Assert.Empty(result.Calls);
    }

    [Theory]
    [InlineData("function_call", "{\"name\":\"opaque\"}", true)]
    [InlineData("audio", "{\"data\":\"opaque\"}", true)]
    [InlineData("refusal", "\"opaque\"", true)]
    [InlineData("reasoning", "\"opaque\"", true)]
    [InlineData("thinking", "\"opaque\"", true)]
    [InlineData("Audio", "null", true)]
    [InlineData("refusal", "{}", true)]
    [InlineData("function_call", "null", false)]
    [InlineData("audio", "null", false)]
    [InlineData("refusal", "\"\"", false)]
    [InlineData("reasoning", "\"\"", false)]
    [InlineData("thinking", "null", false)]
    [InlineData("vendor_other", "{\"metadata\":1}", false)]
    public async Task Known_opaque_output_withholds_only_completion_and_combined_counts(
        string field, string json, bool withheld)
    {
        const string model = "local/fixture-canonical";
        string Bound(string payload)
        {
            var frame = JsonNode.Parse(payload)!.AsObject();
            frame["id"] = "completion-one";
            frame["model"] = model;
            return frame.ToJsonString();
        }

        var first = JsonNode.Parse(First)!.AsObject();
        first["choices"]![0]!["delta"]![field] = JsonNode.Parse(json);
        const string counters = """
            {"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,
             "prompt_tokens_details":{"cached_tokens":2}},"timings":{"predicted_per_second":12.5}}
            """;
        var result = await RunAsync([Sse(Bound(first.ToJsonString()), Bound(Stop), Bound(counters), Bound(counters))]);
        JsonNode visible = Assert.Single(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.True(visible["choices"]![0]!["delta"]!.AsObject().ContainsKey(field));
        Assert.Empty(result.Calls);
        JsonNode summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)3, summary["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)11, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(2, summary["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(12.5, summary["timings"]!["predicted_per_second"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("function_call", true)]
    [InlineData("content_filter", true)]
    [InlineData("stop", false)]
    [InlineData("length", false)]
    public async Task Terminal_accounting_reports_only_represented_output(string reason, bool withheld)
    {
        const string prefix = """
            {"id":"round-one","model":"fixture","choices":[{"index":0,"delta":{"content":"first"}}]}
            """;
        const string usage = """
            {"id":"round-one","model":"fixture","choices":[],"usage":{"prompt_tokens":8,
             "completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}}
            """;
        var finish = new JsonObject
        {
            ["id"] = "round-one",
            ["model"] = "fixture",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = reason
            })
        };
        var result = await RunAsync([Sse(prefix, finish.ToJsonString(), JsonNode.Parse(usage)!.ToJsonString())]);
        Assert.Empty(result.Calls);
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        Assert.Contains(result.Frames, frame => frame["choices"] is JsonArray { Count: > 0 } choices
            && choices[0]?["finish_reason"]?.GetValue<string>() == reason);
        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(8, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)3, summary["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)11, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(2, summary["timings"]!["cache_n"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("none", false)]
    [InlineData("first-after-early-usage", true)]
    [InlineData("last-with-fresh-usage", true)]
    [InlineData("last-filtered-with-fresh-usage", true)]
    public async Task Exact_multi_round_report_keeps_modern_tool_behavior_and_only_sums_represented_output(string stage, bool withheld)
    {
        static string Bind(string frame, string id)
        {
            JsonObject obj = JsonNode.Parse(frame)!.AsObject();
            obj["id"] = id;
            obj["model"] = "local/canonical-fixture";
            return obj.ToJsonString();
        }

        const string call = """
            {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_one","index":0,
             "function":{"name":"local_fixture","arguments":"{\"page\":1}"}}]},"finish_reason":"tool_calls"}]}
            """;
        const string opaque = """{"choices":[{"index":0,"delta":{"refusal":"not shaped into assistant text"}}]}""";
        const string terminal = """
            {"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,
             "prompt_tokens_details":{"cached_tokens":2}}}
            """;
        string first = Bind(call, "round-one"), firstUsage = Bind(terminal, "round-one");
        string answer = Bind(First, "round-two"), stop = Bind(Stop, "round-two"), lastUsage = Bind(terminal, "round-two");
        string firstWire = stage == "first-after-early-usage"
            ? Sse(Bind(First, "round-one"), firstUsage, Bind(opaque, "round-one"), first, firstUsage)
            : Sse(first, firstUsage);
        string lastWire = stage switch
        {
            "last-with-fresh-usage" => Sse(answer, Bind(opaque, "round-two"), stop, lastUsage),
            "last-filtered-with-fresh-usage" => Sse(answer,
                Bind(Stop.Replace("stop", "content_filter", StringComparison.Ordinal), "round-two"), lastUsage),
            _ => Sse(answer, stop, lastUsage)
        };

        var result = await RunAsync([firstWire, lastWire], allowFixtureTool: true);
        Assert.Equal(("local_fixture", "{\"page\":1}"), Assert.Single(result.Calls));
        Assert.Contains(result.Frames, frame => DeltaField(frame, "content") == "first");
        var summary = Assert.Single(result.Frames, frame => frame["usage"] is not null);
        Assert.Equal(16, summary["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)6, summary["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(withheld ? null : (int?)22, summary["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(4, summary["timings"]!["cache_n"]!.GetValue<int>());
    }

    private sealed class RejectTailStream(byte[] prefix) : MemoryStream(prefix, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => Position < Length
            ? base.Read(buffer, offset, count) : throw new InvalidOperationException("terminal line was already sent");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken)
                : throw new InvalidOperationException("terminal line was already sent");
    }

    private static string Sse(params string[] data) =>
        string.Concat(data.Select(json => "data: " + json + "\n\n")) + "data: [DONE]\n\n";

    private static string? DeltaField(JsonNode frame, string name) =>
        frame["choices"] is JsonArray { Count: > 0 } choices ? choices[0]?["delta"]?[name]?.GetValue<string>() : null;

    private static async Task<(JsonNode[] Frames, List<(string, string)> Calls)> RunAsync(
        string[] turns, bool allowFixtureTool = false, bool rejectTailRead = false, string? requestedModel = null,
        string[]? wireMessages = null)
    {
        var output = new List<string>();
        var calls = new List<(string, string)>();
        int round = 0;
        var request = new JsonObject { ["messages"] = new JsonArray() };
        if (requestedModel is not null) request["model"] = requestedModel;
        var loop = new StreamingMcpToolLoop(request,
            new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "local_fixture" } }),
            (payload, _) =>
            {
                if (requestedModel is not null) Assert.Equal(requestedModel, payload["model"]?.GetValue<string>());
                int current = round++;
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = rejectTailRead ? new StreamContent(new RejectTailStream(Encoding.UTF8.GetBytes(turns[current])))
                        : new StringContent(turns[current], Encoding.UTF8, "text/event-stream")
                };
                if (wireMessages is not null)
                {
                    var sent = (JsonObject)payload.DeepClone();
                    sent["messages"] = JsonNode.Parse(wireMessages[current]);
                    StreamingMcpToolLoop.BindSentUserText(response, StreamingMcpToolLoop.ObservesSentUserText(sent.ToJsonString()));
                }
                return Task.FromResult(response);
            },
            (name, arguments, _) =>
            {
                Assert.True(allowFixtureTool);
                Assert.Equal("local_fixture", name);
                calls.Add((name, arguments));
                return Task.FromResult("inert fixture");
            },
            (frame, _) => { output.Add(frame); return Task.CompletedTask; },
            maxCallsPerRound: 1, maxCallsPerTurn: 2, maxToolResultCharactersPerTurn: 1024);
        var first = Assert.IsType<HttpResponseMessage>(await loop.OpenFirstAsync(CancellationToken.None));
        Assert.True(await loop.RunAsync(first, CancellationToken.None));
        Assert.Equal(turns.Length, round);
        Assert.Single(output, frame => frame == "data: [DONE]\n\n");
        return (output.Select(frame => frame.Trim())
            .Where(frame => frame.StartsWith("data: {", StringComparison.Ordinal))
            .Select(frame => JsonNode.Parse(frame[6..])!).ToArray(), calls);
    }
}
