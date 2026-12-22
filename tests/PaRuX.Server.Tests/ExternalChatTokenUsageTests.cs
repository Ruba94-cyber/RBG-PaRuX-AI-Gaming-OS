using System.Text.Json.Nodes;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExternalChatTokenUsageTests
{
    private static string Report(string detail) =>
        """{"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27,"provider_debug":"unused","prompt_tokens_details":"""
        + detail + "}}";

    [Theory]
    [InlineData("", null)]
    [InlineData(""", "completion_tokens":null,"total_tokens":null""", null)]
    [InlineData(""", "completion_tokens_details":{}, "prompt_tokens_details":{"cached_tokens":0}""", 0)]
    [InlineData(""", "completion_tokens_details":null, "prompt_tokens_details":{"cached_tokens":5}""", 5)]
    [InlineData(""", "prompt_tokens_details":{"cached_tokens":99}""", null)]
    public async Task Isolated_terminal_prompt_reaches_the_actual_reply_reader_without_inventing_output_or_total(string tail, int? cached)
    {
        string data = PromptOnlyReport(tail);
        var report = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadExternalFinalReport(data,
            relayedReasoning: true, relayedOutput: true, promptOnlyModel: "fixture"));
        Assert.Null(report.Completion);
        Assert.Equal(cached, report.CachedPrompt);
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(data, relayedOutput: true)); // strict shared gateway
        string wire = report.ToUsageFrame();
        Assert.DoesNotContain("completion_tokens", wire);
        Assert.DoesNotContain("total_tokens", wire);
        var reader = new ChatReplyStreamReader(new StringReader(wire + "data: [DONE]\n\n"));
        Assert.NotNull(await reader.ReadPayloadAsync(default));
        Assert.Null(reader.CompletedUsage);
        Assert.Null(await reader.ReadPayloadAsync(default));
        Assert.Equal(24, reader.CompletedUsage!.PromptTokens);
        Assert.Equal(cached, reader.CompletedUsage.CachedPromptTokens);
        Assert.Null(reader.CompletedUsage.CompletionTokens);
        Assert.Null(reader.CompletedUsage.TotalTokens);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"accepted_prediction_tokens":null}""", true)]
    [InlineData("""{"accepted_prediction_tokens":0}""", true)]
    [InlineData("""{"accepted_prediction_tokens":3}""", true)]
    [InlineData("""{"accepted_prediction_tokens":4}""", false)]
    [InlineData("""{"accepted_prediction_tokens":-1}""", false)]
    [InlineData("""{"accepted_prediction_tokens":0.5}""", false)]
    [InlineData("""{"accepted_prediction_tokens":"2"}""", false)]
    [InlineData("""{"Accepted_Prediction_Tokens":0}""", false)]
    [InlineData("""{"accepted_prediction_tokens":2,"Accepted_Prediction_Tokens":2}""", false)]
    public void Direct_terminal_accepted_predictions_must_fit_the_authoritative_completion(string details, bool exact)
    {
        string report = PromptOnlyReport(""", "completion_tokens":3, "total_tokens":27, "prompt_tokens_details":{"cached_tokens":2}, "completion_tokens_details":""" + details);
        var usage = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadExternalFinalReport(report,
            relayedReasoning: false, relayedOutput: true, promptOnlyModel: "fixture"));
        Assert.Equal(24, usage.Prompt);
        Assert.Equal(2, usage.CachedPrompt);
        Assert.Equal(exact ? 3 : (int?)null, usage.Completion);
        if (!exact)
        {
            Assert.DoesNotContain("completion_tokens", usage.ToUsageFrame());
            Assert.DoesNotContain("total_tokens", usage.ToUsageFrame());
            Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(report, false, true, "different"));
        }
    }

    [Fact]
    public void Duplicate_accepted_prediction_fields_do_not_certify_an_ambiguous_envelope()
    {
        string report = PromptOnlyReport(""", "completion_tokens":3, "total_tokens":27, "completion_tokens_details":{"accepted_prediction_tokens":1,"accepted_prediction_tokens":2}""");
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(report, false, true, "fixture"));
    }

    [Theory]
    [InlineData(""", "completion_tokens":0""")]
    [InlineData(""", "completion_tokens":-1""")]
    [InlineData(""", "completion_tokens":"2" """)]
    [InlineData(""", "completion_tokens":null, "Completion_Tokens":2""")]
    [InlineData(""", "completion_tokens":null, "completion_tokens":null""")]
    [InlineData(""", "total_tokens":24""")]
    [InlineData(""", "total_tokens":null, "TOTAL_TOKENS":24""")]
    [InlineData(""", "total_tokens":"24" """)]
    [InlineData(""", "completion_tokens":12, "total_tokens":35""")]
    [InlineData(""", "completion_tokens_details":{"reasoning_tokens":1}""")]
    [InlineData(""", "completion_tokens_details":{"audio_tokens":0}""")]
    [InlineData(""", "completion_tokens_details":[]""")]
    [InlineData(""", "Completion_Tokens_Details":null""")]
    public void Contradictory_or_explicitly_unusable_counts_do_not_fall_back_to_prompt_only(string tail)
    {
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(PromptOnlyReport(tail), false, true, "fixture"));
    }

    [Fact]
    public void Partial_terminal_report_needs_the_explicit_current_model_and_a_reply_id()
    {
        string report = PromptOnlyReport(string.Empty);
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(report, false, true, null));
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(report, false, true, "old-model"));
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(
            report.Replace("\"id\":\"turn\",", string.Empty, StringComparison.Ordinal), false, true, "fixture"));
        Assert.Null(ExternalChatTokenUsage.ReadExternalFinalReport(
            report.Replace("\"prompt_tokens\":24", "\"prompt_tokens\":0", StringComparison.Ordinal), false, true, "fixture"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_separate_responses_gateway_still_requires_a_complete_usage_report(bool complete)
    {
        var witness = new ResponsesGatewayUsageWitness();
        foreach (string data in new[]
        {
            """{"id":"turn","model":"fixture","choices":[{"index":0,"delta":{"content":"visible"}}]}""",
            """{"id":"turn","model":"fixture","choices":[{"index":0,"finish_reason":"stop","delta":{}}]}""",
            PromptOnlyReport(complete ? """, "completion_tokens":4,"total_tokens":28""" : string.Empty),
            "[DONE]"
        })
        {
            witness.ObserveLine("data: "+data);
            witness.ObserveLine(string.Empty);
        }
        Assert.Equal(complete, witness.TakeUsage() is not null);
    }

    private static string PromptOnlyReport(string tail) =>
        """{"id":"turn","model":"fixture","choices":[],"usage":{"prompt_tokens":24""" + tail + "}}";

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(24)]
    public void Exact_external_cache_count_survives_the_final_usage_frame(int count)
    {
        var usage = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadFinalReport(
            Report("{\"cached_tokens\":" + count + ",\"provider_debug\":\"do not forward\"}")));
        string wire = usage.ToUsageFrame();
        Assert.DoesNotContain("provider_debug", wire, StringComparison.Ordinal);
        Assert.EndsWith("\n\n", wire, StringComparison.Ordinal);
        var downstream = ChatTokenUsageParser.TryParse(wire[6..]);
        Assert.NotNull(downstream);
        Assert.Equal(24, downstream.PromptTokens);
        Assert.Equal(3, downstream.CompletionTokens);
        Assert.Equal(count, downstream.CachedPromptTokens);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void An_explicit_zero_completion_count_only_attests_an_empty_relay(bool relayedText, bool relayedReasoning)
    {
        const string wire = """{"choices":[],"usage":{"prompt_tokens":8,"completion_tokens":0,"total_tokens":8}}""";
        var exact = ExternalChatTokenUsage.ReadFinalReport(wire, relayedReasoning, relayedOutput: relayedText);
        if (relayedText || relayedReasoning) Assert.Null(exact);
        else Assert.Equal(0, Assert.IsType<ExternalChatTokenUsage>(exact).Completion);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"cached_tokens\":\"7\"}")]
    [InlineData("{\"cached_tokens\":7.5}")]
    [InlineData("{\"cached_tokens\":-1}")]
    [InlineData("{\"cached_tokens\":25}")]
    public void Unusable_cache_detail_never_replaces_independent_exact_counts(string detail)
    {
        var usage = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadFinalReport(Report(detail)));
        string wire = usage.ToUsageFrame();
        Assert.DoesNotContain("prompt_tokens_details", wire, StringComparison.Ordinal);
        var downstream = ChatTokenUsageParser.TryParse(wire[6..]);
        Assert.NotNull(downstream);
        Assert.Equal(24, downstream.PromptTokens);
        Assert.Equal(3, downstream.CompletionTokens);
        Assert.Null(downstream.CachedPromptTokens);
    }

    [Theory]
    [InlineData("""{"reasoning_tokens":2}""", false, false)]
    [InlineData("""{"reasoning_tokens":2}""", true, true)]
    [InlineData("""{"reasoning_tokens":0}""", false, true)]
    [InlineData("""{"reasoning_tokens":null}""", false, true)]
    [InlineData("""{}""", false, true)]
    [InlineData("null", false, true)]
    [InlineData("""{"reasoning_tokens":4}""", true, false)]
    [InlineData("""{"reasoning_tokens":-1}""", true, false)]
    [InlineData("""{"reasoning_tokens":1.5}""", true, false)]
    [InlineData("""{"reasoning_tokens":"1"}""", true, false)]
    [InlineData("""{"reasoning_tokens":1,"reasoning_tokens":2}""", true, false)]
    [InlineData("""{"reasoning_tokens":1,"Reasoning_Tokens":2}""", true, false)]
    [InlineData("""{"Reasoning_Tokens":1}""", true, false)]
    [InlineData("[]", true, false)]
    public void Reported_reasoning_subset_must_be_well_formed_and_relayed_if_positive(
        string details, bool relayedReasoning, bool exact)
    {
        string report = Report("""{"cached_tokens":7}""").Replace(
            "\"prompt_tokens_details\":", "\"completion_tokens_details\":" + details + ",\"prompt_tokens_details\":", StringComparison.Ordinal);

        var usage = ExternalChatTokenUsage.ReadFinalReport(report, relayedReasoning);

        if (!exact) { Assert.Null(usage); return; }
        Assert.NotNull(usage);
        Assert.Equal(24, usage.Prompt);
        Assert.Equal(3, usage.Completion);
        Assert.Equal(7, usage.CachedPrompt);
    }

    [Theory]
    [InlineData(0, true, true, false)]
    [InlineData(0, false, true, true)]
    [InlineData(2, true, true, true)]
    [InlineData(3, true, true, false)]
    [InlineData(3, true, false, true)]
    public void Explicit_reasoning_subset_must_leave_tokens_for_each_relayed_output(
        int reasoningCount, bool relayedReasoning, bool relayedText, bool exact)
    {
        string report = Report("{}").Replace(
            "\"prompt_tokens_details\":",
            "\"completion_tokens_details\":{\"reasoning_tokens\":" + reasoningCount + "},\"prompt_tokens_details\":",
            StringComparison.Ordinal);

        Assert.Equal(exact, ExternalChatTokenUsage.ReadFinalReport(
            report, relayedReasoning, relayedOutput: relayedText) is not null);
    }

    [Theory]
    [InlineData("""{"audio_tokens":0,"rejected_prediction_tokens":null}""", true)]
    [InlineData("""{"audio_tokens":null,"rejected_prediction_tokens":0}""", true)]
    [InlineData("""{"accepted_prediction_tokens":2,"audio_tokens":0,"rejected_prediction_tokens":0}""", true)]
    [InlineData("""{"reasoning_tokens":2,"audio_tokens":0,"rejected_prediction_tokens":0}""", true)]
    [InlineData("""{"audio_tokens":1}""", false)]
    [InlineData("""{"audio_tokens":-1}""", false)]
    [InlineData("""{"audio_tokens":"0"}""", false)]
    [InlineData("""{"audio_tokens":0.5}""", false)]
    [InlineData("""{"Audio_Tokens":0}""", false)]
    [InlineData("""{"audio_tokens":0,"Audio_Tokens":1}""", false)]
    [InlineData("""{"audio_tokens":0,"audio_tokens":1}""", false)]
    [InlineData("""{"rejected_prediction_tokens":2}""", false)]
    [InlineData("""{"rejected_prediction_tokens":false}""", false)]
    [InlineData("""{"rejected_prediction_tokens":-1}""", false)]
    [InlineData("""{"REJECTED_PREDICTION_TOKENS":1}""", false)]
    [InlineData("""{"rejected_prediction_tokens":0,"Rejected_Prediction_Tokens":1}""", false)]
    [InlineData("""{"rejected_prediction_tokens":0,"rejected_prediction_tokens":1}""", false)]
    public void Terminal_details_cannot_certify_unrelayed_audio_or_rejected_prediction_tokens(
        string details, bool exact)
    {
        string report = Report("""{"cached_tokens":7}""").Replace(
            "\"prompt_tokens_details\":", "\"completion_tokens_details\":" + details + ",\"prompt_tokens_details\":", StringComparison.Ordinal);

        var usage = ExternalChatTokenUsage.ReadFinalReport(report, relayedReasoning: true);

        if (!exact) { Assert.Null(usage); return; }
        Assert.NotNull(usage);
        Assert.Equal(24, usage.Prompt);
        Assert.Equal(3, usage.Completion);
        Assert.Equal(7, usage.CachedPrompt);
    }

    [Theory]
    [InlineData("""{"choices":[]}""", true)]
    [InlineData("""{"choices":[],"error":null}""", true)]
    [InlineData("""{"choices":[],"error":{"message":"provider failure"}}""", false)]
    [InlineData("""{"choices":[],"error":false}""", false)]
    [InlineData("""{"choices":[],"error":""}""", false)]
    [InlineData("""{"choices":[],"Error":{"message":"provider failure"}}""", false)]
    [InlineData("""{"choices":[],"error":null,"ERROR":null}""", false)]
    [InlineData("""{"choices":[{"index":0}]}""", false)]
    [InlineData("""{"choices":null}""", false)]
    [InlineData("{}", false)]
    public void A_report_requires_an_empty_success_envelope_to_certify_exact_usage(string envelope, bool exact)
    {
        JsonObject frame = JsonNode.Parse(envelope)!.AsObject();
        frame["usage"] = new JsonObject { ["prompt_tokens"] = 24, ["completion_tokens"] = 3, ["total_tokens"] = 27 };
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(frame, ExternalChatUsageIdentity.IsTerminalUsageFrame(frame));
        Assert.Equal(exact, seen.CanPublish);
        var report = ExternalChatTokenUsage.ReadFinalReport(frame.ToJsonString());
        Assert.Equal(exact, report is not null);
        if (exact)
        {
            Assert.Equal(24, report!.Prompt);
            Assert.Equal(3, report.Completion);
        }
    }

    [Theory]
    [InlineData("""{"error":null}""", true)]
    [InlineData("""{"error":{"message":"provider error"}}""", false)]
    [InlineData("""{"Error":{"message":"provider error"}}""", false)]
    [InlineData("""{"Error":null}""", false)]
    [InlineData("""{"choices":[{"index":0,"delta":{"content":"visible"}}],"ERROR":false}""", false)]
    public void A_clean_later_report_cannot_certify_counts_after_earlier_failure_evidence(string earlier, bool exact)
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse(earlier)!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(Report("""{"cached_tokens":7}"""))!.AsObject(), true);
        Assert.Equal(exact, seen.CanPublish);
    }

    [Fact]
    public void Alternate_casing_cannot_hide_reported_reasoning_detail()
    {
        string report = Report("{}").Replace("\"prompt_tokens_details\":",
            "\"Completion_Tokens_Details\":{\"reasoning_tokens\":1},\"prompt_tokens_details\":", StringComparison.Ordinal);
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(report));
    }

    [Theory]
    [InlineData("\"Usage\":{},", true)]
    [InlineData("\"Choices\":[{\"index\":1}],", true)]
    [InlineData("\"ID\":\"foreign\",", true)]
    [InlineData("\"Model\":\"foreign\",", true)]
    [InlineData("\"Prompt_tokens\":90,", false)]
    [InlineData("\"COMPLETION_TOKENS\":4,", false)]
    [InlineData("\"Total_Tokens\":94,", false)]
    public void Alternate_casing_of_required_evidence_cannot_certify_any_usage(string injected, bool root)
    {
        string report = Report("{\"cached_tokens\":7}");
        int offset = root ? 1 : report.IndexOf("\"prompt_tokens\"", StringComparison.Ordinal);
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(report.Insert(offset, injected)));
    }

    [Theory]
    [InlineData("{\"cached_tokens\":7,\"Cached_Tokens\":9}", "")]
    [InlineData("{\"cached_tokens\":7}", "\"Prompt_Tokens_Details\":{},")]
    public void Ambiguous_optional_cache_keeps_independent_totals(string details, string alias)
    {
        string report = Report(details);
        var counts = Assert.IsType<ExternalChatTokenUsage>(ExternalChatTokenUsage.ReadFinalReport(
            report.Insert(report.IndexOf("\"prompt_tokens_details\"", StringComparison.Ordinal), alias)));
        Assert.Equal(24, counts.Prompt);
        Assert.Equal(3, counts.Completion);
        Assert.Null(counts.CachedPrompt);
    }

    [Theory]
    [InlineData("""{"choices":[{"index":0,"Index":1}]}""")]
    [InlineData("""{"choices":[{"index":0}],"Choices":[{"index":1}]}""")]
    [InlineData("""{"choices":[{"index":0}],"ID":"foreign"}""")]
    [InlineData("""{"choices":[{"index":0}],"Model":"foreign"}""")]
    [InlineData("""{"choices":[{"index":0}],"Usage":{}}""")]
    public void Alternate_evidence_on_an_earlier_frame_blocks_recertification(string ambiguous)
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse(ambiguous)!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(Report("{\"cached_tokens\":7}"))!.AsObject(), true);
        Assert.False(seen.CanPublish);
    }

    [Theory]
    [InlineData("""{"delta":{"content":"visible"}}""", true)]
    [InlineData("""{"delta":{"role":"assistant","content":"visible"}}""", true)]
    [InlineData("""{"delta":{"role":null,"content":"visible"}}""", true)]
    [InlineData("""{"delta":{"role":"tool","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"role":"user","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"role":false,"content":"visible"}}""", false)]
    [InlineData("""{"delta":{"role":"","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"role":"Assistant","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"Role":"tool","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"role":"assistant","Role":"tool","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"reasoning_content":"rendered reason","content":"visible","tool_calls":[],"function_call":null,"refusal":"","audio":null}}""", true)]
    [InlineData("""{"delta":{"content":"","reasoning_content":null,"reasoning":"relayed","thinking":"","refusal":null}}""", true)]
    [InlineData("""{"delta":{"content":null,"reasoning_content":"relayed","reasoning":"","thinking":null}}""", true)]
    [InlineData("""{"delta":{"content":"visible","reasoning_content":"relayed","reasoning":"not relayed"}}""", false)]
    [InlineData("""{"delta":{"reasoning_content":"","reasoning":"masked"}}""", false)]
    [InlineData("""{"delta":{"reasoning_content":"same","reasoning":"same"}}""", false)]
    [InlineData("""{"delta":{"reasoning_content":"relayed","REASONING_CONTENT":"alias"}}""", false)]
    [InlineData("""{"delta":{"content":"visible","Content":"alias"}}""", false)]
    [InlineData("""{"delta":{"content":["not relayed"]}}""", false)]
    [InlineData("""{"delta":{"reasoning_content":{"text":"not relayed"},"reasoning":"relayed"}}""", false)]
    [InlineData("""{"delta":{"reasoning":42}}""", false)]
    [InlineData("""{"delta":{"thinking":"not relayed","content":"visible"}}""", false)]
    [InlineData("""{"delta":{"thinking":{"text":"not relayed"}}}""", false)]
    [InlineData("""{"delta":{"content":"visible","tool_calls":[{"index":0}]}}""", false)]
    [InlineData("""{"delta":{"function_call":{"name":"fixture"}}}""", false)]
    [InlineData("""{"delta":{"content":"visible","refusal":"not relayed"}}""", false)]
    [InlineData("""{"delta":{"audio":{"id":"fixture"}}}""", false)]
    [InlineData("""{"delta":{"content":"visible","tool_calls":{}}}""", false)]
    [InlineData("""{"delta":{"content":"visible","refusal":false}}""", false)]
    [InlineData("""{"delta":{"content":"visible","Tool_Calls":[]}}""", false)]
    [InlineData("""{"delta":{"content":"visible"},"Delta":{}}""", false)]
    [InlineData("""{"finish_reason":"tool_calls"}""", false)]
    [InlineData("""{"finish_reason":"function_call"}""", false)]
    public void Undelivered_choice_output_cannot_certify_visible_chat_usage(string choice, bool allows)
    {
        var identity = new ExternalChatUsageIdentity();
        var dispatch = new ExternalChatSseDispatch();
        Observe("""{"choices":[{"index":0,"delta":{"content":"initial"}}]}""");
        Observe("{\"choices\":[" + choice + "]}");
        if (!choice.Contains("finish_reason", StringComparison.Ordinal))
            Observe("""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""");
        string report = Report("""{"cached_tokens":7}""");
        Observe(report, usageReport: true);
        Assert.Equal(24, ExternalChatTokenUsage.ReadFinalReport(report)?.Prompt);
        Assert.Null(dispatch.AcceptTerminatedLine("data: [DONE]"));
        Assert.Equal("[DONE]", dispatch.AcceptTerminatedLine(string.Empty));
        Assert.Equal(allows, identity.CanPublish);

        void Observe(string body, bool usageReport = false)
        {
            Assert.Null(dispatch.AcceptTerminatedLine("data: " + body));
            string message = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
            identity.Observe(Assert.IsType<JsonObject>(JsonNode.Parse(message)), usageReport);
        }
    }

    [Theory]
    [InlineData("stop", """ "role":"assistant", """, true)]
    [InlineData("length", "", true)]
    [InlineData("content_filter", """ "role":"assistant", """, false)]
    [InlineData("stop", """ "role":"tool", """, false)]
    public async Task Accounting_gate_keeps_the_same_visible_reply_with_or_without_exact_usage(
        string finish, string roleField, bool exact)
    {
        var dispatch = new ExternalChatSseDispatch();
        var identity = new ExternalChatUsageIdentity();
        string delta = """{"choices":[{"index":0,"delta":{""" + roleField
            + """ "content":"Visible answer","reasoning_content":"Visible note"}}]} """;
        string terminal = """{"choices":[{"index":0,"finish_reason":""" +
            System.Text.Json.JsonSerializer.Serialize(finish) + "}]}";
        string report = Report("""{"cached_tokens":7}""");
        foreach (string input in new[] { delta, terminal, report })
        {
            Assert.Null(dispatch.AcceptTerminatedLine("data: " + input));
            string message = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
            var frame = Assert.IsType<JsonObject>(JsonNode.Parse(message));
            identity.Observe(frame, ExternalChatUsageIdentity.IsTerminalUsageFrame(frame));
        }

        // Mirrors the bridge's account-or-omit decision, over an inert in-memory SSE.
        // The source wiring check below confirms that withholding usage does not gate these deltas.
        var usage = ExternalChatTokenUsage.ReadFinalReport(report, relayedReasoning: true);
        Assert.NotNull(usage);
        const string visible = """{"choices":[{"delta":{"content":"Visible answer","reasoning_content":"Visible note"}}]}""";
        using var wire = new StringReader("data: " + visible + "\n\n" +
            (identity.CanPublish ? usage.ToUsageFrame() : string.Empty) + "data: [DONE]\n\n");
        var chat = new ChatReplyStreamReader(wire);
        Assert.Equal(visible, await chat.ReadPayloadAsync(CancellationToken.None));
        while (await chat.ReadPayloadAsync(CancellationToken.None) is not null) { }
        Assert.Equal(exact ? 24 : (int?)null, chat.CompletedUsage?.PromptTokens);
        Assert.Equal(exact ? 3 : (int?)null, chat.CompletedUsage?.CompletionTokens);
        Assert.Equal(exact ? 7 : (int?)null, chat.CompletedUsage?.CachedPromptTokens);
    }

    [Fact]
    public void Duplicated_or_inconsistent_report_cannot_certify_any_usage()
    {
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(Report("{\"cached_tokens\":7,\"cached_tokens\":8}")));
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(Report("{\"cached_tokens\":7}")
            .Replace("\"total_tokens\":27", "\"total_tokens\":28", StringComparison.Ordinal)));
    }

    [Fact]
    public void External_accounting_waits_for_dispatch_and_reads_one_multiline_report()
    {
        var dispatch = new ExternalChatSseDispatch();
        Assert.Null(dispatch.AcceptTerminatedLine("data: {\"choices\":[],"));
        Assert.Null(dispatch.AcceptTerminatedLine(": provider heartbeat"));
        Assert.Null(dispatch.AcceptTerminatedLine(
            "data: \"usage\":{\"prompt_tokens\":24,\"completion_tokens\":3,\"total_tokens\":27}}"));
        Assert.True(dispatch.HasPendingMessage);

        string report = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
        Assert.False(dispatch.HasPendingMessage);
        Assert.Equal(24, ExternalChatTokenUsage.ReadFinalReport(report)?.Prompt);
        Assert.Null(dispatch.AcceptTerminatedLine("data: [DONE]"));
        Assert.True(dispatch.HasPendingMessage);
        Assert.Equal("[DONE]", dispatch.AcceptTerminatedLine(string.Empty));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Custom_event_cannot_supply_standard_usage_or_done_and_clears_on_dispatch(bool namedBeforeData)
    {
        var dispatch = new ExternalChatSseDispatch();
        if (namedBeforeData) Assert.Null(dispatch.AcceptTerminatedLine("event: diagnostic"));
        Assert.Null(dispatch.AcceptTerminatedLine("data: [DONE]"));
        if (!namedBeforeData) Assert.Null(dispatch.AcceptTerminatedLine("event: diagnostic"));
        Assert.False(dispatch.HasPendingMessage);
        Assert.Null(dispatch.AcceptTerminatedLine(string.Empty));

        Assert.Null(dispatch.AcceptTerminatedLine("event: message"));
        Assert.Null(dispatch.AcceptTerminatedLine("data: " + Report("{\"cached_tokens\":7}")));
        string report = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
        Assert.Equal(7, ExternalChatTokenUsage.ReadFinalReport(report)?.CachedPrompt);
    }

    [Fact]
    public void A_dispatched_error_event_is_a_provider_failure_not_a_success_marker()
    {
        var dispatch = new ExternalChatSseDispatch();
        Assert.Null(dispatch.AcceptTerminatedLine("event: error"));
        Assert.Null(dispatch.AcceptTerminatedLine("data: [DONE]"));
        Assert.True(dispatch.HasPendingMessage);
        Assert.Throws<ExternalChatSseErrorEventException>(() => dispatch.AcceptTerminatedLine(string.Empty));
    }

    [Fact]
    public void Multiple_json_values_in_one_event_cannot_certify_any_usage()
    {
        var dispatch = new ExternalChatSseDispatch();
        Assert.Null(dispatch.AcceptTerminatedLine("data: " + Report("{\"cached_tokens\":7}")));
        Assert.Null(dispatch.AcceptTerminatedLine("data: " + Report("{\"cached_tokens\":8}")));
        string eventData = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
        Assert.Null(ExternalChatTokenUsage.ReadFinalReport(eventData));
    }

    [Fact]
    public void External_sse_aggregate_character_and_field_bounds_cannot_be_bypassed_by_continuations()
    {
        var dispatch = new ExternalChatSseDispatch();
        Assert.Null(dispatch.AcceptTerminatedLine("data: " + new string('x', BoundedSseLineReader.MaximumLineCharacters - 1)));
        Assert.Throws<SseLineTooLongException>(() => dispatch.AcceptTerminatedLine("data: y"));
        var many = new ExternalChatSseDispatch();
        for (int i = 0; i < ExternalChatSseDispatch.MaximumDataFields; i++)
            Assert.Null(many.AcceptTerminatedLine("data"));
        Assert.Throws<SseLineTooLongException>(() => many.AcceptTerminatedLine("data"));
    }

    [Theory]
    [InlineData("\"chatcmpl-exact\"", "\"chatcmpl-exact\"", true)]
    [InlineData("\"chatcmpl-exact\"", "\"chatcmpl-another\"", false)]
    [InlineData("\"chatcmpl-exact\"", "\"Chatcmpl-exact\"", false)]
    [InlineData("\"chatcmpl-exact\"", null, false)]
    [InlineData(null, "\"chatcmpl-exact\"", false)]
    [InlineData(null, null, true)]
    [InlineData("17", "17", false)]
    [InlineData("null", "null", false)]
    [InlineData("\"\"", "\"\"", false)]
    [InlineData("\"chatcmpl exact\"", "\"chatcmpl exact\"", false)]
    [InlineData("\"chatcmpl\\uD800\"", "\"chatcmpl\\uD800\"", false)]
    public void External_usage_is_bound_to_the_same_optional_completion_id(
        string? replyId, string? usageId, bool allows)
    {
        var identity = new ExternalChatUsageIdentity();
        var dispatch = new ExternalChatSseDispatch();
        Observe("""{"choices":[{"delta":{"content":"visible"}}]""", replyId, false);
        Observe("""{"choices":[{"finish_reason":"stop"}]""", replyId, false);
        Observe("""{"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27}""", usageId, true);

        // The SSE sentinel is not a JSON frame and does not need a provider ID.
        Assert.Null(dispatch.AcceptTerminatedLine("data: [DONE]"));
        Assert.Equal("[DONE]", dispatch.AcceptTerminatedLine(string.Empty));
        Assert.Equal(allows, identity.CanPublish);

        void Observe(string partialJson, string? id, bool isUsage)
        {
            string complete = partialJson + (id is null ? "" : ",\"id\":" + id) + "}";
            Assert.Null(dispatch.AcceptTerminatedLine("data: " + complete));
            string message = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
            identity.Observe(Assert.IsType<JsonObject>(JsonNode.Parse(message)), isUsage);
            if (isUsage) Assert.Equal(24, ExternalChatTokenUsage.ReadFinalReport(message)?.Prompt);
        }
    }

    [Theory]
    [InlineData("\"vendor/model:version\"", "\"vendor/model:version\"", "\"vendor/model:version\"", true)]
    [InlineData("\"vendor/model\"", null, "\"vendor/model\"", true)]
    [InlineData(null, null, "\"vendor/model\"", true)]
    [InlineData("\"vendor/model\"", "\"other-model\"", "\"vendor/model\"", false)]
    [InlineData("\"vendor/model\"", "\"vendor/model\"", "\"other-model\"", false)]
    [InlineData("\"vendor/model\"", null, "\"Vendor/model\"", false)]
    [InlineData("17", null, "\"vendor/model\"", false)]
    [InlineData(null, "null", "\"vendor/model\"", false)]
    [InlineData(null, null, "\"\"", false)]
    [InlineData("\" bad\"", null, null, false)]
    public void External_usage_rejects_conflicting_provider_model_observations(
        string? progress, string? end, string? terminal, bool allows)
    {
        var identity = new ExternalChatUsageIdentity();
        var dispatch = new ExternalChatSseDispatch();
        Observe("""{"choices":[{"delta":{"content":"visible"}}]""", progress, false);
        Observe("""{"choices":[{"finish_reason":"stop"}]""", end, false);
        Observe("""{"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27}""", terminal, true);
        Assert.Equal(allows, identity.CanPublish);

        void Observe(string body, string? model, bool report)
        {
            string complete = body + (model is null ? "" : ",\"model\":" + model) + "}";
            Assert.Null(dispatch.AcceptTerminatedLine("data: " + complete));
            string message = Assert.IsType<string>(dispatch.AcceptTerminatedLine(string.Empty));
            identity.Observe(Assert.IsType<JsonObject>(JsonNode.Parse(message)), report);
            if (report) Assert.Equal(24, ExternalChatTokenUsage.ReadFinalReport(message)?.Prompt);
        }
    }

    [Theory]
    [InlineData("""{"choices":[{"finish_reason":"stop"}],"id":"chatcmpl-other"}""")]
    [InlineData("""{"choices":[{"finish_reason":"stop"}]}""")]
    public void A_later_conflicting_or_missing_reply_id_invalidates_usage_even_if_report_matches_the_first(string end)
    {
        var identity = new ExternalChatUsageIdentity();
        identity.Observe(JsonNode.Parse("""{"choices":[{"delta":{"content":"visible"}}],"id":"chatcmpl-exact"}""")!.AsObject(), false);
        identity.Observe(JsonNode.Parse(end)!.AsObject(), false);
        identity.Observe(JsonNode.Parse("""{"choices":[],"id":"chatcmpl-exact","usage":{}}""")!.AsObject(), true);
        Assert.False(identity.CanPublish);
    }

    [Theory]
    [InlineData("""{"choices":[{"index":0,"delta":{"content":"visible"}}]}""", true)]
    [InlineData("""{"choices":[{"delta":{"content":"visible"}}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"delta":{"content":"visible"}},{"index":1,"delta":{"content":"other"}}]}""", false)]
    [InlineData("""{"choices":[{"index":1,"delta":{"content":"other"}}]}""", false)]
    [InlineData("""{"choices":[{"index":"0","delta":{"content":"visible"}}]}""", false)]
    [InlineData("""{"choices":[{"index":null,"delta":{"content":"visible"}}]}""", false)]
    [InlineData("""{"choices":[null]}""", false)]
    [InlineData("""{"choices":{}}""", false)]
    [InlineData("""{"choices":[]}""", true)]
    public void Ambiguous_choice_frames_cannot_certify_visible_reply_counts(string frame, bool allowed)
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"delta":{"content":"first"}}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(frame)!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[],"usage":{}}""")!.AsObject(), true);
        Assert.Equal(allowed, seen.CanPublish);
    }

    [Theory]
    [InlineData(""" "text":"separate output" """, false)]
    [InlineData(""" "text":false """, false)]
    [InlineData(""" "text":" " """, false)]
    [InlineData(""" "Text":null """, false)]
    [InlineData(""" "message":{"role":"assistant","content":"not relayed"} """, false)]
    [InlineData(""" "message":{"tool_calls":[]} """, false)]
    [InlineData(""" "message":[] """, false)]
    [InlineData(""" "Message":{} """, false)]
    [InlineData(""" "text":null """, true)]
    [InlineData(""" "text":"" """, true)]
    [InlineData(""" "message":null """, true)]
    [InlineData(""" "message":{} """, true)]
    [InlineData(""" "extension":{"text":"diagnostic metadata"} """, true)]
    public void Alternate_choice_output_can_never_certify_the_relayed_delta_token_count(string field, bool expected)
    {
        var seen = new ExternalChatUsageIdentity();
        string choice = $$"""{"choices":[{"index":0,"delta":{"content":"visible"},{{field}}}]}""";
        seen.Observe(JsonNode.Parse(choice)!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(Report("{}"))!.AsObject(), true);
        Assert.Equal(expected, seen.CanPublish);
    }

    [Theory]
    [InlineData("""{"choices":[{"index":0,"delta":{}}],"usage":{"total_tokens":999}}""", false, false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"stop"}],"usage":{}}""", false, false)]
    [InlineData("""{"usage":{"prompt_tokens":15,"completion_tokens":9,"total_tokens":24}}""", false, false)]
    [InlineData("""{"choices":[{"index":0,"delta":{}}],"usage":false}""", false, false)]
    [InlineData("""{"choices":[{"index":0,"delta":{}}],"usage":null}""", true, false)]
    [InlineData("""{"choices":[]}""", true, true)]
    public void Terminal_accounting_distinguishes_heartbeats_and_choice_frames(
        string intermediate, bool beforeFinish, bool afterReport)
    {
        foreach (bool late in new[] { false, true })
        {
            var identity = new ExternalChatUsageIdentity();
            identity.Observe(JsonNode.Parse("""{"choices":[{"index":0,"delta":{"content":"visible"}}]}""")!.AsObject(), false);
            var report = JsonNode.Parse("""{"choices":[],"usage":{"prompt_tokens":24,"completion_tokens":3,"total_tokens":27}}""")!.AsObject();
            var finish = JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject();
            if (late)
            {
                identity.Observe(finish, false);
                identity.Observe(report, true);
            }
            identity.Observe(JsonNode.Parse(intermediate)!.AsObject(), false);
            if (!late)
            {
                identity.Observe(finish, false);
                identity.Observe(report, true);
            }
            Assert.Equal(late ? afterReport : beforeFinish, identity.CanPublish);
        }
    }

    [Theory]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"stop"}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"length"}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":null}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":" "}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"Finish_Reason":"stop"}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"content_filter"}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"cancelled"}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"error"}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"unknown"}]}""", false)]
    [InlineData("""{"choices":[{"index":0,"finish_reason":"STOP"}]}""", false)]
    public void Usage_requires_an_unambiguous_finish_before_the_report(string finish, bool allows)
    {
        foreach (bool early in new[] { false, true })
        {
            var seen = new ExternalChatUsageIdentity();
            seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"delta":{"content":"visible"}}]}""")!.AsObject(), false);
            var report = JsonNode.Parse(Report("{\"cached_tokens\":7}"))!.AsObject();
            if (early) seen.Observe(report, true);
            seen.Observe(JsonNode.Parse(finish)!.AsObject(), false);
            if (!early) seen.Observe(report, true);
            Assert.Equal(!early && allows, seen.CanPublish);
        }
    }

    [Theory]
    [InlineData("null", true)]
    [InlineData("17", false)]
    [InlineData("{}", false)]
    [InlineData("[]", false)]
    [InlineData("\" \"", false)]
    [InlineData("\"\"", false)]
    public void A_malformed_finish_observation_cannot_be_repaired_by_a_later_valid_finish(string earlier, bool allows)
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":""" + earlier + "}]}")!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(Report("{\"cached_tokens\":7}"))!.AsObject(), true);
        Assert.Equal(allows, seen.CanPublish);
    }

    [Fact]
    public void A_second_choice_after_finish_but_before_usage_also_invalidates_the_stream()
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"index":0,"delta":{"content":"late"}}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse(Report("{\"cached_tokens\":7}"))!.AsObject(), true);
        Assert.False(seen.CanPublish);
    }

    [Theory]
    [InlineData("""{"choices":[],"usage":null}""", false)]
    [InlineData("""{"choices":[{"index":0}],"usage":{}}""", false)]
    [InlineData("""{"choices":[],"usage":{}}""", true)]
    [InlineData("""{"choices":[],"usage":false}""", true)]
    public void Only_an_explicit_report_in_an_empty_choices_envelope_is_counted(string frame, bool report) =>
        Assert.Equal(report, ExternalChatUsageIdentity.IsTerminalUsageFrame(JsonNode.Parse(frame)!.AsObject()));

    [Fact]
    public void A_report_without_a_visible_choice_cannot_certify_counts()
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"choices":[],"usage":{}}""")!.AsObject(), true);
        Assert.False(seen.CanPublish);
    }

    [Theory]
    [InlineData("""{"choices":[]}""", true)]
    [InlineData("""{"choices":[],"id":"reply-a","model":"actual-a"}""", true)]
    [InlineData("""{"model":"actual-a"}""", true)]
    [InlineData("""{"choices":[],"id":"reply-b"}""", false)]
    [InlineData("""{"choices":[],"id":null}""", false)]
    [InlineData("""{"id":"reply-b"}""", false)]
    [InlineData("""{"choices":[],"model":"actual-b"}""", false)]
    [InlineData("""{"model":"Actual-A"}""", false)]
    [InlineData("""{"choices":[],"model":null}""", false)]
    public void Non_choice_frames_do_not_mask_contradictory_stream_identity(string heartbeat, bool exact)
    {
        const string visible = """{"id":"reply-a","model":"actual-a","choices":[{"delta":{"content":"visible"}}]}""";
        const string finish = """{"id":"reply-a","model":"actual-a","choices":[{"finish_reason":"stop"}]}""";
        const string report = """{"id":"reply-a","model":"actual-a","choices":[],"usage":{}}""";
        // An empty envelope may arrive first, between reply and finish, or
        // after usage while transport is still open; contradictions always win.
        foreach (int at in new[] { 0, 1, 3 })
        {
            var identity = new ExternalChatUsageIdentity();
            List<string> frames = [visible, finish, report];
            frames.Insert(at, heartbeat);
            foreach (string data in frames)
            {
                JsonObject frame = JsonNode.Parse(data)!.AsObject();
                identity.Observe(frame, ExternalChatUsageIdentity.IsTerminalUsageFrame(frame));
            }
            Assert.Equal(exact, identity.CanPublish);
        }
    }

    [Fact]
    public void A_heartbeat_completion_id_alone_does_not_bind_an_idless_reply_to_usage()
    {
        var seen = new ExternalChatUsageIdentity();
        seen.Observe(JsonNode.Parse("""{"id":"unbound","choices":[]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[{"finish_reason":"stop"}]}""")!.AsObject(), false);
        seen.Observe(JsonNode.Parse("""{"choices":[],"usage":{}}""")!.AsObject(), true);
        Assert.False(seen.CanPublish);
    }

    [Fact]
    public void External_stream_wires_only_its_validated_final_report_to_the_bridge()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        string provider = File.ReadAllText(Path.Combine(server, "OpenAiCompatibleProviderService.cs"));
        Assert.Contains("dispatch.AcceptTerminatedLine(line)", provider, StringComparison.Ordinal);
        Assert.Contains("bool isUsageReport = ExternalChatUsageIdentity.IsTerminalUsageFrame(chunk);", provider, StringComparison.Ordinal);
        Assert.Contains("streamAccountingConsistent &= !dispatch.HasPendingMessage && usageIdentity.CanPublish", provider, StringComparison.Ordinal);
        Assert.Contains("streamAccountingConsistent &= usageIdentity.CanPublish", provider, StringComparison.Ordinal);
        Assert.Contains("response.StatusCode == HttpStatusCode.OK", provider, StringComparison.Ordinal);
        Assert.Contains("!response.Content.Headers.Contains(\"Content-Range\") ? target.Model : null", provider, StringComparison.Ordinal);
        Assert.Contains("usageSeen ? null : ExternalChatTokenUsage.ReadExternalFinalReport(", provider, StringComparison.Ordinal);
        Assert.Contains("data, relayedReasoning, relayedOutput: relayedContent, promptOnlyModel: promptOnlyModel", provider, StringComparison.Ordinal);
        Assert.Contains("ExternalUsage = streamAccountingConsistent ? usage : null", provider, StringComparison.Ordinal);
        Assert.Contains("string? content = StringOf(delta?[\"content\"]);", provider, StringComparison.Ordinal);
        Assert.Contains("StringOf(delta?[\"reasoning_content\"]) ?? StringOf(delta?[\"reasoning\"])", provider, StringComparison.Ordinal);
        Assert.Contains("relayedContent |= !string.IsNullOrEmpty(content);", provider, StringComparison.Ordinal);
        string bridge = File.ReadAllText(Path.Combine(server, "LocalInferenceChatBridge.cs"));
        Assert.Contains("if (chunk.ExternalUsage is { } usage)", bridge, StringComparison.Ordinal);
        Assert.Contains("await downstream.WriteAsync(usage.ToUsageFrame(), cancellationToken)", bridge, StringComparison.Ordinal);
    }
}
