using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePerformanceEventFramingTests
{
    private const string Alias = "parux-performance-test";
    private const string Stop = "qwen3-4b-q4km-b10549-stop.sse";
    private const string Length = "qwen3.5-4b-q4km-b10549-length.sse";

    [Theory]
    [InlineData(Stop, 49, "stop")]
    [InlineData(Length, 96, "length")]
    public void Established_captures_support_explicit_message_and_reset(string file, int tokenCount, string reason)
    {
        string captured = Capture(file);
        foreach (string prefix in new[] { "", "event: message\n", "event: ignored\nevent\n",
            "event: ignored\n\n" })
        {
            var result = Parse(prefix + captured);
            Assert.Equal(tokenCount, result.GeneratedTokens);
            Assert.Equal(reason, result.FinishReason);
        }
    }

    [Theory]
    [InlineData("event: accounting\n")]
    [InlineData("event: error\nevent: accounting\n")]
    public void Custom_telemetry_cannot_supply_required_timing(string eventType)
    {
        string captured = Capture(Stop).Replace("data: {\"choices\":[],", eventType + "data: {\"choices\":[],");
        var ex = Assert.Throws<InvalidDataException>(() => Parse(captured));
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(ex));
    }

    [Theory]
    [InlineData("event: health\ndata: [DONE]\n")]
    [InlineData("data: [DONE]\nevent: health\n")]
    [InlineData("data: [DONE]\nevent: health\n\n")]
    public void Custom_end_marker_cannot_certify_completion(string end)
    {
        string captured = Capture(Stop).Replace("data: [DONE]", end.TrimEnd('\n'));
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Theory]
    [InlineData("event: error\ndata: private response\n\n")]
    [InlineData("data: private response\nevent: error\n\n")]
    [InlineData("event: error\ndata\n\n")]
    [InlineData("data: {\"error\":{\"message\":\"private response\"}}\n\n")]
    [InlineData("data: {\"error\":false}\n\n")]
    public void Dispatched_failure_invalidates_otherwise_complete_capture_without_echo(string error)
    {
        string captured = error + Capture(Stop);
        var ex = Assert.Throws<InvalidDataException>(() => Parse(captured));
        Assert.Equal("stream_provider_error", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private response", ex.Message);
    }

    [Fact]
    public void Explicit_failure_after_terminal_usage_is_not_a_completed_sample()
    {
        string captured = Capture(Stop).Replace("data: [DONE]", "data: {\"error\":true}\n\ndata: [DONE]");
        Assert.Equal("stream_provider_error", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Explicit_null_error_and_nonmessage_payload_do_not_discard_real_evidence()
    {
        string captured = "event: health\ndata: not JSON\n\ndata: {\"error\":null}\n\n"
            + Capture(Stop).Replace("data: [DONE]", "event: health\ndata: [DONE]\n\ndata: [DONE]");
        Assert.Equal(49, Parse(captured).GeneratedTokens);
    }

    [Fact]
    public void Physically_unterminated_compatible_marker_is_not_an_end()
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        int elapsed = 0;
        foreach (string line in Capture(Stop).TrimEnd('\r', '\n').Split('\n')[..^1])
            parser.AcceptLine(line.TrimEnd('\r'), ++elapsed);
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => parser.AcceptLine("data: [DONE]", ++elapsed, false))));
    }

    [Theory]
    [InlineData(Stop)]
    [InlineData(Length)]
    public void Terminal_usage_from_a_different_completion_cannot_certify_the_capture(string file)
    {
        string captured = Capture(file);
        int start = captured.LastIndexOf("\"id\":", StringComparison.Ordinal);
        int end = captured.IndexOf(',', start);
        string crossed = captured[..start] + "\"id\":\"private-foreign-completion\"" + captured[end..];
        var ex = Assert.Throws<InvalidDataException>(() => Parse(crossed));
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private-foreign-completion", ex.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("\"\"")]
    [InlineData("\"same with spaces\"")]
    public void A_present_malformed_completion_identity_is_not_an_omission(string value)
    {
        string captured = "data: {\"id\":" + value + "}\n\n" + Capture(Stop);
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Case_alias_cannot_hide_a_contradictory_completion_identity()
    {
        string captured = Capture(Stop).Replace("data: {\"choices\":[],",
            "data: {\"ID\":\"foreign\",\"choices\":[],", StringComparison.Ordinal);
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Legacy_stream_without_any_completion_ids_keeps_existing_evidence()
    {
        string noIdentity = System.Text.RegularExpressions.Regex.Replace(Capture(Stop),
            "\"id\":\"[^\"]+\",", "");
        Assert.Equal(49, Parse(noIdentity).GeneratedTokens);
    }

    [Theory]
    [InlineData("{\"completion_tokens\":1}", "usage_timings_disagree")]
    [InlineData("{\"completion_tokens\":null}", "stream_invalid")]
    [InlineData("{\"completion_tokens\":\"49\"}", "stream_invalid")]
    [InlineData("{\"completion_tokens\":0}", "stream_invalid")]
    [InlineData("false", "stream_invalid")]
    public void Contradictory_or_malformed_inline_usage_does_not_certify_the_capture(
        string usage, string expectedCode)
    {
        string captured = WithFinishUsage(Stop, "stop", usage);
        Assert.Equal(expectedCode, PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"completion_tokens\":49}")]
    [InlineData("{}")]
    public void Coherent_or_omitted_inline_count_keeps_terminal_accounting(string usage)
    {
        Assert.Equal(49, Parse(WithFinishUsage(Stop, "stop", usage)).GeneratedTokens);
    }

    [Theory]
    [InlineData("{\"prompt_tokens\":42}", "usage_timings_disagree")]
    [InlineData("{\"total_tokens\":93}", "usage_timings_disagree")]
    [InlineData("{\"Prompt_Tokens\":42}", "stream_invalid")]
    [InlineData("{\"TOTAL_TOKENS\":93}", "stream_invalid")]
    [InlineData("{\"prompt_tokens\":null}", "stream_invalid")]
    [InlineData("{\"total_tokens\":\"92\"}", "stream_invalid")]
    [InlineData("{\"prompt_tokens\":-1}", "stream_invalid")]
    [InlineData("{\"total_tokens\":0}", "stream_invalid")]
    [InlineData("{\"total_tokens\":2147483648}", "stream_invalid")]
    public void Prompt_and_total_usage_cannot_be_ambiguous_malformed_or_contradictory(
        string usage, string expectedCode)
    {
        Assert.Equal(expectedCode, PerformanceStreamException.CodeOf(Assert.Throws<InvalidDataException>(
            () => Parse(WithFinishUsage(Stop, "stop", usage)))));
    }

    [Theory]
    [InlineData("\"prompt_tokens\":43,\"total_tokens\":93")]
    [InlineData("\"prompt_tokens\":2147483647,\"total_tokens\":2147483647")]
    [InlineData("\"total_tokens\":48")]
    public void Contradictory_terminal_total_cannot_certify_even_without_explicit_completion_count(string fields)
    {
        string captured = Capture(Stop).Replace("\"completion_tokens\":49,\"prompt_tokens\":43,\"total_tokens\":92",
            fields, StringComparison.Ordinal);
        Assert.Equal("usage_timings_disagree", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Whole_prompt_usage_can_exceed_timed_prompt_evaluation_on_a_cached_run()
    {
        string captured = WithFinishUsage(Stop, "stop", "{\"prompt_tokens\":52}")
            .Replace("\"prompt_tokens\":43,\"total_tokens\":92", "\"prompt_tokens\":52,\"total_tokens\":101",
                StringComparison.Ordinal)
            .Replace("\"cached_tokens\":0", "\"cached_tokens\":9", StringComparison.Ordinal)
            .Replace("\"cache_n\":0", "\"cache_n\":9", StringComparison.Ordinal);
        var result = Parse(captured);
        Assert.Equal(43, result.PromptTokens);
        Assert.Equal(52, result.WholePromptTokens);
        Assert.Equal(9, result.CachedPromptTokens);
        Assert.Equal(49, result.GeneratedTokens);
    }

    [Theory]
    [InlineData("cache-source-conflict", "usage_timings_disagree")]
    [InlineData("whole-prompt-underflow", "usage_timings_disagree")]
    [InlineData("combined-cache-overflow", "usage_timings_disagree")]
    [InlineData("combined-cache-overflow-total-only", "usage_timings_disagree")]
    [InlineData("mixed-inline-cache", "usage_timings_disagree")]
    [InlineData("malformed-native-cache", "stream_invalid")]
    [InlineData("malformed-usage-cache", "stream_invalid")]
    [InlineData("malformed-usage-details", "stream_invalid")]
    [InlineData("native-cache-case-alias", "stream_invalid")]
    [InlineData("usage-details-case-alias", "stream_invalid")]
    [InlineData("usage-cache-case-alias", "stream_invalid")]
    public void Contradictory_prompt_and_cache_counters_cannot_qualify_the_sample(string defect, string failure)
    {
        string captured = Capture(Stop);
        captured = defect switch
        {
            "cache-source-conflict" => captured.Replace("\"cache_n\":0", "\"cache_n\":1"),
            "whole-prompt-underflow" => captured.Replace("\"prompt_n\":43", "\"prompt_n\":44"),
            "combined-cache-overflow" => captured.Replace("\"cache_n\":0", "\"cache_n\":1")
                .Replace("\"cached_tokens\":0", "\"cached_tokens\":1"),
            "combined-cache-overflow-total-only" => captured.Replace("\"prompt_tokens\":43,", "")
                .Replace("\"cache_n\":0", "\"cache_n\":1").Replace("\"cached_tokens\":0", "\"cached_tokens\":1"),
            "mixed-inline-cache" => WithFinishUsage(Stop, "stop", "{\"prompt_tokens_details\":{\"cached_tokens\":1}}"),
            "malformed-native-cache" => captured.Replace("\"cache_n\":0", "\"cache_n\":-1"),
            "malformed-usage-cache" => captured.Replace("\"cached_tokens\":0", "\"cached_tokens\":null"),
            "malformed-usage-details" => captured.Replace("{\"cached_tokens\":0}", "false"),
            "native-cache-case-alias" => captured.Replace("\"cache_n\":0", "\"Cache_N\":0"),
            "usage-details-case-alias" => captured.Replace("\"prompt_tokens_details\"", "\"PROMPT_TOKENS_DETAILS\""),
            _ => captured.Replace("\"cached_tokens\":0", "\"Cached_Tokens\":0")
        };
        Assert.Equal(failure, PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_optional_cache_counter_can_be_omitted_without_claiming_zero(bool omitNativeCounter)
    {
        string captured = Capture(Stop)
            .Replace("\"prompt_tokens\":43,\"total_tokens\":92", "\"prompt_tokens\":52,\"total_tokens\":101");
        captured = omitNativeCounter
            ? captured.Replace("\"cache_n\":0,", "").Replace("\"cached_tokens\":0", "\"cached_tokens\":9")
            : captured.Replace(",\"prompt_tokens_details\":{\"cached_tokens\":0}", "")
                .Replace("\"cache_n\":0", "\"cache_n\":9");
        Assert.Equal(43, Parse(captured).PromptTokens);
    }

    [Theory]
    [InlineData("zero", 43, 0)]
    [InlineData("omitted", 43, null)]
    [InlineData("null-details", 43, null)]
    [InlineData("total-only", 43, 0)]
    [InlineData("whole-omitted", null, 0)]
    [InlineData("early-only", null, null)]
    public void Optional_counters_attest_only_explicit_finished_evidence(string scenario, int? whole, int? cache)
    {
        string captured = Capture(Stop);
        const string details = ",\"prompt_tokens_details\":{\"cached_tokens\":0}";
        const string counters = ",\"prompt_tokens\":43,\"total_tokens\":92";
        if (scenario is "omitted" or "null-details" or "early-only")
            captured = captured.Replace("\"cache_n\":0,", "", StringComparison.Ordinal)
                .Replace(details, scenario == "null-details" ? ",\"prompt_tokens_details\":null" : "", StringComparison.Ordinal);
        if (scenario is "whole-omitted" or "early-only")
            captured = captured.Replace(counters, "", StringComparison.Ordinal);
        if (scenario == "total-only")
            captured = captured.Replace(",\"prompt_tokens\":43", "", StringComparison.Ordinal);
        if (scenario == "early-only")
        {
            int end = captured.IndexOf('\n');
            captured = captured.Insert(end - 1,
                ",\"usage\":{\"prompt_tokens\":43,\"total_tokens\":92" + details + "}");
        }
        TextPerformanceCompletion result = Parse(captured);
        Assert.Equal(43, result.PromptTokens);
        Assert.Equal(whole, result.WholePromptTokens);
        Assert.Equal(cache, result.CachedPromptTokens);
    }

    [Fact]
    public void Inline_usage_cannot_replace_the_terminal_count_required_for_length()
    {
        string captured = WithFinishUsage(Length, "length", "{\"completion_tokens\":96}")
            .Replace(",\"usage\":{\"completion_tokens\":96,\"prompt_tokens\":", ",\"usage\":{\"prompt_tokens\":");
        Assert.Equal("length_not_at_bound", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Fact]
    public void Inline_usage_still_has_to_match_timing_when_terminal_count_is_omitted()
    {
        string captured = WithFinishUsage(Stop, "stop", "{\"completion_tokens\":1}")
            .Replace(",\"usage\":{\"completion_tokens\":49,", ",\"usage\":{");
        Assert.Equal("usage_timings_disagree", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(captured))));
    }

    [Theory]
    [InlineData(Stop, false)]
    [InlineData(Stop, true)]
    [InlineData(Length, false)]
    [InlineData(Length, true)]
    public void Mixed_missing_identity_cannot_supply_a_visible_turn_or_terminal_measurement(string file, bool terminal)
    {
        string captured = Capture(file);
        int start = terminal ? captured.LastIndexOf("\"id\":", StringComparison.Ordinal)
            : captured.IndexOf("\"id\":", StringComparison.Ordinal);
        int end = captured.IndexOf(',', start);
        string crossed = captured.Remove(start, end - start + 1);
        Assert.Equal("stream_completion_identity_invalid", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(crossed))));
    }

    [Theory]
    [InlineData(Stop)]
    [InlineData(Length)]
    public void Interim_timings_without_a_finished_snapshot_cannot_certify_completion(string file)
    {
        string captured = Capture(file);
        int start = captured.IndexOf(",\"timings\":", StringComparison.Ordinal);
        int end = captured.IndexOf('\n', start);
        string timings = captured[start..end].TrimEnd('\r')[..^1];
        string missingFinishedTimings = captured.Remove(start, timings.Length);
        int firstEnd = missingFinishedTimings.IndexOf('\n');
        int firstClosingBrace = missingFinishedTimings.LastIndexOf('}', firstEnd);
        string interimOnly = missingFinishedTimings.Insert(firstClosingBrace, timings);

        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(interimOnly))));
        Assert.Equal(Parse(captured).DecodeMilliseconds,
            Parse(captured.Insert(captured.LastIndexOf('}', firstEnd), timings)).DecodeMilliseconds);
    }

    [Theory]
    [InlineData(Stop, "\"finish_reason\":false")]
    [InlineData(Stop, "\"finish_reason\":{\"reason\":\"private\"}")]
    [InlineData(Length, "\"finish_reason\":23")]
    [InlineData(Length, "\"Finish_Reason\":null")]
    [InlineData(Stop, "\"finish_reason\":null,\"FINISH_REASON\":\"stop\"")]
    public void A_later_valid_finish_does_not_certify_an_earlier_malformed_observation(string file, string finish)
    {
        const string original = "\"finish_reason\":null";
        string captured = Capture(file);
        int start = captured.IndexOf(original, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string crossed = captured[..start] + finish + captured[(start + original.Length)..];
        var ex = Assert.Throws<InvalidDataException>(() => Parse(crossed));
        Assert.Equal("finish_reason_invalid", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private", ex.Message);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t\r\n\u00A0")]
    [InlineData("\u200B\u200D\uFEFF")]
    [InlineData("\u0000\u001F\u007F")]
    [InlineData("\uFE0F")]
    [InlineData("\U000E0100")]
    [InlineData("\u034F")]
    [InlineData("\u115F\u1160")]
    [InlineData("\u3164")]
    [InlineData("\uFFA0")]
    [InlineData("\u17B4\u180F\u2065\uFFF0")]
    public void No_visible_answer_cannot_become_a_successful_timed_sample(string invisible)
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        AcceptVisibleFixture(parser, invisible, 5);
        var error = Assert.Throws<InvalidDataException>(() => FinishVisibleFixture(parser));
        Assert.Equal("stream_incomplete", PerformanceStreamException.CodeOf(error));
    }

    [Theory]
    [InlineData("Then visible.")]
    [InlineData(".")]
    [InlineData("🌙")]
    [InlineData("\u00A0\u200D文")]
    [InlineData("e\u034F\u0301")]
    [InlineData("☀\uFE0F")]
    [InlineData("文\U000E0100")]
    public void Leading_formatting_is_not_first_visible_but_the_first_real_text_is(string visible)
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        AcceptVisibleFixture(parser, " \t\n\u00A0\u200D\uFE0F\U000E0100\u034F\u3164", 5);
        AcceptVisibleFixture(parser, visible, 20);
        AcceptVisibleFixture(parser, "Later.", 30);
        TextPerformanceCompletion completion = FinishVisibleFixture(parser);
        Assert.Equal(21, completion.TimeToFirstTokenMilliseconds);
        Assert.Equal(3, completion.GeneratedTokens);
        Assert.Equal("stop", completion.FinishReason);
    }

    [Theory]
    [InlineData(Stop, "\"role\":\"user\"")]
    [InlineData(Stop, "\"role\":\"tool\"")]
    [InlineData(Length, "\"role\":false")]
    [InlineData(Length, "\"role\":\"assistant\",\"Role\":\"tool\"")]
    [InlineData(Stop, "\"tool_calls\":[{\"id\":\"private-fixture\"}]")]
    [InlineData(Stop, "\"function_call\":{\"name\":\"private-fixture\"}")]
    [InlineData(Stop, "\"audio\":{\"data\":\"private-fixture\"}")]
    [InlineData(Stop, "\"refusal\":\"private-fixture\"")]
    [InlineData(Length, "\"TOOL_CALLS\":[]")]
    [InlineData(Length, "\"Content\":\"private-fixture\"")]
    public void Non_assistant_or_mixed_output_does_not_certify_an_otherwise_complete_measurement(
        string file, string unexpected)
    {
        const string firstText = "\"delta\":{\"content\":";
        string captured = Capture(file);
        int start = captured.IndexOf(firstText, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string crossed = captured.Insert(start + "\"delta\":{".Length, unexpected + ",");
        var error = Assert.Throws<InvalidDataException>(() => Parse(crossed));
        Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(error));
        Assert.DoesNotContain("private-fixture", error.Message);
    }

    [Theory]
    [InlineData(Stop, 49)]
    [InlineData(Length, 96)]
    public void Native_reasoning_and_empty_optional_output_fields_leave_text_evidence_unchanged(string file, int tokenCount)
    {
        string captured = Capture(file);
        int start = captured.IndexOf("\"delta\":{\"content\":", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string unchanged = captured.Insert(start + "\"delta\":{".Length,
            "\"role\":null,\"reasoning_content\":\"private fixture\",\"tool_calls\":[],\"audio\":null,\"function_call\":null,\"refusal\":\"\",");
        var result = Parse(unchanged);
        Assert.Equal(tokenCount, result.GeneratedTokens);
        Assert.Equal(Parse(captured).TimeToFirstTokenMilliseconds, result.TimeToFirstTokenMilliseconds);
    }

    [Theory]
    [InlineData("data: {\"choices\":[],", "\"Error\":true,", "stream_invalid")]
    [InlineData("data: {\"choices\":[],", "\"Model\":\"private-foreign\",", "stream_invalid")]
    [InlineData("data: {\"choices\":[],", "\"Choices\":[{}],", "stream_invalid")]
    [InlineData("data: {\"choices\":[],", "\"Usage\":{},", "stream_invalid")]
    [InlineData("data: {\"choices\":[],", "\"Timings\":{},", "stream_invalid")]
    [InlineData("data: {\"choices\":[],", "\"System_Fingerprint\":\"private-foreign\",", "stream_invalid")]
    [InlineData("\"index\":0,", "\"Index\":1,", "stream_invalid")]
    [InlineData("\"index\":0,", "\"Delta\":{},", "stream_invalid")]
    [InlineData("\"usage\":{", "\"Completion_Tokens\":1,", "stream_invalid")]
    [InlineData("\"timings\":{", "\"Prompt_N\":1,", "stream_invalid")]
    [InlineData("\"timings\":{", "\"Prompt_Ms\":1,", "stream_invalid")]
    [InlineData("\"timings\":{", "\"Predicted_N\":1,", "stream_invalid")]
    [InlineData("\"timings\":{", "\"Predicted_Ms\":1,", "stream_invalid")]
    public void Contradictory_case_aliases_never_admit_a_captured_benchmark_sample(string anchor, string injected, string code)
    {
        string captured = Capture(Stop);
        int start = captured.LastIndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string crossed = captured.Insert(start + anchor.Length, injected);

        var error = Assert.Throws<InvalidDataException>(() => Parse(crossed));

        Assert.Equal(code, PerformanceStreamException.CodeOf(error));
        Assert.DoesNotContain("private-foreign", error.Message);
    }

    [Theory]
    [InlineData("\"private-foreign\"", false)]
    [InlineData("\"private value\"", false)]
    [InlineData("19", false)]
    [InlineData("null", true)]
    public void Reported_benchmark_fingerprint_may_be_absent_but_must_not_contradict_this_response(
        string later, bool accepted)
    {
        string captured = Capture(Stop);
        const string prefix = "\"system_fingerprint\":";
        int start = captured.LastIndexOf(prefix, StringComparison.Ordinal) + prefix.Length;
        int end = captured.IndexOf(',', start);
        string changed = captured[..start] + later + captured[end..];

        if (accepted)
            Assert.Equal(49, Parse(changed).GeneratedTokens);
        else
        {
            var error = Assert.Throws<InvalidDataException>(() => Parse(changed));
            Assert.Equal("stream_provider_fingerprint_invalid", PerformanceStreamException.CodeOf(error));
            Assert.DoesNotContain("private", error.Message);
        }
    }

    [Fact]
    public void Older_fingerprintless_benchmark_and_unrelated_extensions_keep_supported_measurements()
    {
        string captured = Capture(Stop);
        string legacy = System.Text.RegularExpressions.Regex.Replace(captured,
            "\"system_fingerprint\":\"[^\"]+\",", "");
        legacy = legacy.Replace("\"timings\":{", "\"timings\":{\"External_Timing_Metadata\":true,", StringComparison.Ordinal);
        Assert.Equal(Parse(captured), Parse(legacy));
    }

    [Theory]
    [InlineData("stable", null)]
    [InlineData("timing", "stream_invalid")]
    [InlineData("fingerprint", "stream_provider_fingerprint_invalid")]
    [InlineData("alias-null-error", "stream_invalid")]
    [InlineData("canonical-error", "stream_provider_error")]
    [InlineData("usage-total", "usage_timings_disagree")]
    [InlineData("cache-count", "usage_timings_disagree")]
    public async Task Benchmark_response_reader_only_yields_coherent_timing_from_the_same_response(
        string change, string? failure)
    {
        string captured = Capture(Stop);
        if (change == "timing")
            captured = captured.Replace("\"predicted_n\":49,", "\"predicted_n\":49,\"Predicted_N\":1,", StringComparison.Ordinal);
        else if (change == "fingerprint")
        {
            const string token = "\"system_fingerprint\":\"";
            int start = captured.LastIndexOf(token, StringComparison.Ordinal) + token.Length;
            int end = captured.IndexOf('"', start);
            captured = captured[..start] + "other-build" + captured[end..];
        }
        if (change == "alias-null-error")
            captured = "data: {\"Error\":null}\n\n" + captured;
        else if (change == "canonical-error")
            captured = "data: {\"error\":{\"message\":\"private fixture\"}}\n\n" + captured;
        else if (change == "usage-total")
            captured = captured.Replace("\"total_tokens\":92", "\"total_tokens\":93", StringComparison.Ordinal);
        if (change == "cache-count")
            captured = captured.Replace("\"cache_n\":0", "\"cache_n\":1", StringComparison.Ordinal);
        using var wire = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(captured), writable: false);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        if (failure is null)
        {
            var result = await LlamaTextQualitySession.ReadPerformanceResponseAsync(wire, Alias, timer, default);
            Assert.Equal(49, result.GeneratedTokens);
            return;
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LlamaTextQualitySession.ReadPerformanceResponseAsync(wire, Alias, timer, default));
        Assert.Equal(failure, PerformanceStreamException.CodeOf(error));
    }

    [Theory]
    [InlineData(Stop)]
    [InlineData(Length)]
    public void Mixed_buffered_or_legacy_output_cannot_certify_a_candidate_speed_sample(string file)
    {
        string captured = Capture(file);
        string reason = file == Stop ? "stop" : "length";
        string finish = "\"finish_reason\":\"" + reason + "\",";
        Assert.Contains(finish, captured);
        foreach (string field in new[]
        {
            """ "message":{"role":"assistant","content":"private fixture"}, """,
            """ "text":"private fixture", """,
            """ "Message":null, """,
            """ "TEXT":{"content":"private fixture"}, """
        })
        {
            string mixed = captured.Replace(finish, finish + field, StringComparison.Ordinal);
            var ex = Assert.Throws<InvalidDataException>(() => Parse(mixed));
            Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(ex));
            Assert.DoesNotContain("private fixture", ex.Message);
        }
    }

    [Fact]
    public async Task Same_completion_choice_after_finish_cannot_hide_a_buffered_reply_before_usage()
    {
        string captured = Capture(Stop);
        using var first = System.Text.Json.JsonDocument.Parse(captured["data: ".Length..captured.IndexOf('\n')]);
        string identity = first.RootElement.GetProperty("id").GetRawText();
        const string terminal = """data: {"choices":[],""";
        Assert.Contains(terminal, captured);
        string extra = "data: {\"id\":" + identity + ","
            + """ "choices":[{"index":0,"message":{"role":"assistant","content":"private fixture"}}]}""" + "\n\n";
        string mixed = captured.Replace(terminal, extra + terminal, StringComparison.Ordinal);

        using var wire = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(mixed), writable: false);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LlamaTextQualitySession.ReadPerformanceResponseAsync(wire, Alias,
                System.Diagnostics.Stopwatch.StartNew(), default));
        Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(ex));
        Assert.DoesNotContain("private fixture", ex.Message);
    }

    [Fact]
    public void An_explicit_non_stream_object_type_cannot_certify_candidate_timing()
    {
        string captured = Capture(Stop);
        const string expected = """ "object":"chat.completion.chunk" """;
        Assert.Contains(expected.Trim(), captured);
        foreach (string alternative in new[]
        {
            """ "object":"chat.completion" """, """ "object":"text_completion" """,
            """ "Object":"chat.completion.chunk" """, """ "object":1 """
        })
        {
            string mixed = captured.Replace(expected.Trim(), alternative.Trim(), StringComparison.Ordinal);
            Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(
                Assert.Throws<InvalidDataException>(() => Parse(mixed))));
        }
    }

    [Fact]
    public void Legacy_absent_type_and_null_alternate_payloads_keep_valid_delta_evidence()
    {
        string captured = Capture(Stop)
            .Replace(",\"object\":\"chat.completion.chunk\"", "", StringComparison.Ordinal)
            .Replace("\"finish_reason\":\"stop\",", "\"finish_reason\":\"stop\",\"message\":null,\"text\":null,",
                StringComparison.Ordinal);
        Assert.Equal(49, Parse(captured).GeneratedTokens);
    }

    private static void AcceptVisibleFixture(CandidatePerformanceStreamParser parser, string text, double elapsed)
    {
        string payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            model = Alias, choices = new[] { new { index = 0, delta = new { content = text } } }
        });
        parser.AcceptLine("data: " + payload, elapsed);
        parser.AcceptLine("", elapsed + 1);
    }

    private static TextPerformanceCompletion FinishVisibleFixture(CandidatePerformanceStreamParser parser)
    {
        parser.AcceptLine("""data: {"choices":[{"index":0,"finish_reason":"stop"}],"timings":{"prompt_n":40,"prompt_ms":9,"predicted_n":3,"predicted_ms":8}}""", 35);
        parser.AcceptLine("", 36);
        parser.AcceptLine("""data: {"choices":[],"usage":{"prompt_tokens":40,"completion_tokens":3,"total_tokens":43}}""", 38);
        parser.AcceptLine("", 39);
        parser.AcceptLine("data: [DONE]", 41);
        parser.AcceptLine("", 42);
        return parser.Complete(50);
    }

    [Theory]
    [InlineData("\"reasoning_tokens\":50", "usage_timings_disagree")]
    [InlineData("\"reasoning_tokens\":49", "usage_timings_disagree")]
    [InlineData("\"audio_tokens\":1", "usage_timings_disagree")]
    [InlineData("\"rejected_prediction_tokens\":1", "usage_timings_disagree")]
    [InlineData("\"Reasoning_Tokens\":null", "stream_invalid")]
    public void Contradictory_completion_subsets_cannot_certify_visible_text(string details, string code)
    {
        string captured = Capture(Stop);
        const string anchor = "\"usage\":{";
        int start = captured.LastIndexOf(anchor, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string crossed = captured.Insert(start + anchor.Length, "\"completion_tokens_details\":{" + details + "},");
        Assert.Equal(code, PerformanceStreamException.CodeOf(Assert.Throws<InvalidDataException>(() => Parse(crossed))));
    }

    [Fact]
    public void Matching_reasoning_counts_and_empty_unrepresented_subsets_preserve_measurement()
    {
        const string details = "{\"reasoning_tokens\":3,\"audio_tokens\":0,\"rejected_prediction_tokens\":null}";
        string captured = WithFinishUsage(Stop, "stop", "{\"completion_tokens_details\":" + details + "}");
        int start = captured.LastIndexOf("\"usage\":{", StringComparison.Ordinal);
        Assert.True(start >= 0);
        captured = captured.Insert(start + "\"usage\":{".Length, "\"completion_tokens_details\":" + details + ",");
        Assert.Equal(49, Parse(captured).GeneratedTokens);
        string changed = captured.Replace(details, "{\"reasoning_tokens\":4}", StringComparison.Ordinal);
        int last = changed.LastIndexOf("{\"reasoning_tokens\":4}", StringComparison.Ordinal);
        changed = changed.Remove(last, "{\"reasoning_tokens\":4}".Length).Insert(last, details);
        Assert.Equal("usage_timings_disagree", PerformanceStreamException.CodeOf(
            Assert.Throws<InvalidDataException>(() => Parse(changed))));
    }

    [Theory]
    [InlineData(Stop, "reasoning_content", "\"private reasoning fixture\"")]
    [InlineData(Length, "reasoning", "\"private reasoning fixture\"")]
    [InlineData(Stop, "thinking", "\" \"")]
    [InlineData(Length, "Reasoning_Content", "\"private reasoning fixture\"")]
    [InlineData(Stop, "reasoning_content", "{}")]
    public async Task Reasoning_after_finish_cannot_qualify_completion_timing(string file, string field, string value)
    {
        string captured = InsertBeforeTerminalUsage(file, "{\"" + field + "\":" + value + "}");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => ReadBoundedCaptureAsync(captured));
        Assert.Equal("content_after_finish", PerformanceStreamException.CodeOf(failure));
        Assert.DoesNotContain("private reasoning fixture", failure.Message);
    }

    [Theory]
    [InlineData(Stop, 49)]
    [InlineData(Length, 96)]
    public async Task Empty_reasoning_placeholders_after_finish_keep_terminal_accounting(string file, int tokenCount)
    {
        string captured = InsertBeforeTerminalUsage(file, """{"reasoning_content":"","reasoning":null,"thinking":""}""");
        Assert.Equal(tokenCount, (await ReadBoundedCaptureAsync(captured)).GeneratedTokens);
    }

    [Theory]
    [InlineData(202, "text/event-stream", null, false)]
    [InlineData(206, "text/event-stream", null, false)]
    [InlineData(200, "text/event-stream", null, true)]
    [InlineData(200, null, null, false)]
    [InlineData(200, "application/json", null, false)]
    [InlineData(200, "text/event-stream", "text/event-stream", false)]
    [InlineData(200, "text/event-stream, application/json", null, false)]
    public async Task Invalid_http_stream_envelopes_cannot_open_an_otherwise_valid_measurement(
        int status, string? contentType, string? duplicate, bool withRange)
    {
        using var content = new ObservedPerformanceContent(Capture(Stop));
        if (contentType is not null) Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", contentType));
        if (duplicate is not null) Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", duplicate));
        if (withRange) Assert.True(content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-15/100"));
        using var response = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = content };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LlamaTextQualitySession.ReadPerformanceHttpResponseAsync(response, Alias,
                System.Diagnostics.Stopwatch.StartNew(), CancellationToken.None));
        Assert.Equal("stream_invalid", PerformanceStreamException.CodeOf(error));
        Assert.Equal(0, content.OpenCount);
    }

    [Theory]
    [InlineData("text/event-stream")]
    [InlineData("Text/Event-Stream; charset=utf-8")]
    public async Task A_declared_whole_stream_still_uses_the_bounded_measurement_parser(string contentType)
    {
        using var content = new ObservedPerformanceContent(Capture(Stop));
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", contentType));
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        var result = await LlamaTextQualitySession.ReadPerformanceHttpResponseAsync(response, Alias,
            System.Diagnostics.Stopwatch.StartNew(), CancellationToken.None);
        Assert.Equal(49, result.GeneratedTokens);
        Assert.Equal(1, content.OpenCount);
    }

    private sealed class ObservedPerformanceContent(string capture) : HttpContent
    {
        public int OpenCount { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            OpenCount++;
            return stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(capture)).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static async Task<TextPerformanceCompletion> ReadBoundedCaptureAsync(string capture)
    {
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(capture));
        return await LlamaTextQualitySession.ReadPerformanceResponseAsync(content, Alias,
            System.Diagnostics.Stopwatch.StartNew(), CancellationToken.None);
    }

    private static string InsertBeforeTerminalUsage(string file, string delta)
    {
        string captured = Capture(file);
        int start = captured.LastIndexOf("data: {\"choices\":[],", StringComparison.Ordinal);
        Assert.True(start >= 0);
        const string idField = "\"id\":";
        int id = captured.IndexOf(idField, start, StringComparison.Ordinal);
        Assert.True(id >= 0);
        int afterId = captured.IndexOf(',', id);
        return captured.Insert(start, "data: {\"choices\":[{\"index\":0,\"delta\":" + delta
            + "}]," + captured[id..afterId] + "}\n\n");
    }

    private static string WithFinishUsage(string file, string finishReason, string usage) =>
        Capture(file).Replace("data: {\"choices\":[{\"finish_reason\":\"" + finishReason + "\"",
            "data: {\"usage\":" + usage + ",\"choices\":[{\"finish_reason\":\"" + finishReason + "\"",
            StringComparison.Ordinal);

    private static string Capture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "performance-stream", file));

    private static TextPerformanceCompletion Parse(string text)
    {
        var parser = new CandidatePerformanceStreamParser(Alias);
        int elapsed = 0;
        foreach (string line in text.Split('\n'))
            parser.AcceptLine(line.TrimEnd('\r'), ++elapsed);
        return parser.Complete(elapsed + 1);
    }
}
