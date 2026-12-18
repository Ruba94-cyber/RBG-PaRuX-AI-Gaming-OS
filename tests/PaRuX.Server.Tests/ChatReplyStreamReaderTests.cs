using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReplyStreamReaderTests
{
    private const string Usage = """{"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}""";

    [Theory]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("\"12\"")]
    [InlineData("2147483648")]
    public async Task Present_malformed_cache_never_certifies_an_uncached_prompt_total(string cache)
    {
        string frame = "{\"timings\":{\"prompt_n\":10,\"cache_n\":" + cache
            + ",\"predicted_n\":3,\"predicted_per_second\":4.5}}";
        ChatTokenUsage? parsed = ChatTokenUsageParser.TryParse(frame);
        Assert.NotNull(parsed);
        Assert.Null(parsed.PromptTokens);
        Assert.Null(parsed.CachedPromptTokens);
        Assert.Equal(3, parsed.CompletionTokens);
        Assert.Equal(4.5, parsed.CompletionTokensPerSecond);

        const string earlier = """{"timings":{"prompt_n":10,"cache_n":2}}""";
        using var source = new StringReader($"data: {earlier}\n\ndata: {frame}\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        while (await stream.ReadPayloadAsync(CancellationToken.None) is not null) { }
        ChatTokenUsage? usage = stream.CompletedUsage;
        Assert.NotNull(usage);
        Assert.Null(usage.PromptTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData("\"Cache_N\":40")]
    [InlineData("\"cache_n\":2,\"Cache_N\":2")]
    [InlineData("\"\\u0043ache_N\":40")]
    public async Task Timing_cache_alias_does_not_certify_recent_or_earlier_prompt_usage(string cache)
    {
        string frame = """{"timings":{"prompt_n":10,"predicted_n":3,"predicted_per_second":4.5,"""
            + cache + "}}";
        var parsed = Assert.IsType<ChatTokenUsage>(ChatTokenUsageParser.TryParse(frame));
        Assert.Null(parsed.PromptTokens);
        Assert.Null(parsed.CachedPromptTokens);
        Assert.Equal(3, parsed.CompletionTokens);
        Assert.Equal(4.5, parsed.CompletionTokensPerSecond);

        const string canonical = """{"timings":{"prompt_n":10,"cache_n":2}}""";
        foreach (var usage in new[]
        {
            await ReadCompletedTimingsAsync(canonical, frame),
            await ReadCompletedTimingsAsync(frame, canonical)
        })
        {
            Assert.Null(usage.PromptTokens);
            Assert.Null(usage.CachedPromptTokens);
            Assert.Equal(3, usage.CompletionTokens);
            Assert.Equal(4.5, usage.CompletionTokensPerSecond);
        }
    }

    [Theory]
    [InlineData("\"Prompt_Tokens_Details\":{\"cached_tokens\":2}")]
    [InlineData("\"prompt_tokens_details\":{\"Cached_Tokens\":2}")]
    [InlineData("\"prompt_tokens_details\":{\"cached_tokens\":2,\"Cached_Tokens\":2}")]
    [InlineData("\"prompt_tokens_details\":{\"cached_tokens\":2},\"Prompt_Tokens_Details\":{}")]
    public async Task Explicit_cache_alias_keeps_exact_directional_totals_and_speed(string cache)
    {
        string frame = """{"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15,"""
            + cache + """},"timings":{"cache_n":2,"predicted_per_second":4.5}}""";
        var parsed = Assert.IsType<ChatTokenUsage>(ChatTokenUsageParser.TryParse(frame));
        Assert.Equal(15, parsed.TotalTokens);
        Assert.Null(parsed.CachedPromptTokens);
        var usage = await ReadCompletedTimingsAsync(frame);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Malformed_cache_does_not_remove_verified_explicit_totals()
    {
        const string frame = """{"timings":{"prompt_n":10,"cache_n":null,"predicted_per_second":4.5}}""";
        using var source = new StringReader($"data: {Usage}\n\ndata: {frame}\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        while (await stream.ReadPayloadAsync(CancellationToken.None) is not null) { }
        Assert.Equal(15, stream.CompletedUsage?.TotalTokens);
        Assert.Null(stream.CompletedUsage?.CachedPromptTokens);
        Assert.Equal(4.5, stream.CompletedUsage?.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Malformed_cache_retires_an_earlier_timing_total_without_inventing_usage()
    {
        const string earlier = """{"timings":{"prompt_n":10,"cache_n":2}}""";
        const string frame = """{"timings":{"cache_n":null}}""";
        using var source = new StringReader($"data: {earlier}\n\ndata: {frame}\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        while (await stream.ReadPayloadAsync(CancellationToken.None) is not null) { }
        Assert.Null(stream.CompletedUsage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Conflicting_well_formed_timing_caches_never_certify_the_prompt_or_its_subset(bool cacheOnlyTail)
    {
        const string first = """{"timings":{"prompt_n":10,"cache_n":2,"predicted_n":3}}""";
        const string finalSample = """{"timings":{"prompt_n":10,"cache_n":4,"predicted_per_second":4.5}}""";
        const string finalCache = """{"timings":{"cache_n":4,"predicted_per_second":4.5}}""";
        var usage = await ReadCompletedTimingsAsync(first, cacheOnlyTail ? finalCache : finalSample);
        Assert.Null(usage.PromptTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Positive_standalone_cache_cannot_certify_a_separate_prompt_report_without_cache(bool cacheFirst)
    {
        const string prompt = """{"timings":{"prompt_n":10,"predicted_n":3,"predicted_per_second":4.5}}""";
        const string cache = """{"timings":{"cache_n":2}}""";
        var usage = cacheFirst ? await ReadCompletedTimingsAsync(cache, prompt)
            : await ReadCompletedTimingsAsync(prompt, cache);
        Assert.Null(usage.PromptTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Without_a_measured_prompt_a_standalone_cache_is_not_a_confirmed_subset()
    {
        var usage = await ReadCompletedTimingsAsync("""{"timings":{"cache_n":2,"predicted_n":3,"predicted_per_second":4.5}}""");
        Assert.Null(usage.PromptTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Conflicting_standalone_cache_retires_timing_subset_but_keeps_explicit_usage()
    {
        const string first = """{"usage":{"prompt_tokens":12,"completion_tokens":3},"timings":{"cache_n":2}}""";
        const string later = """{"timings":{"cache_n":4,"predicted_per_second":4.5}}""";
        var usage = await ReadCompletedTimingsAsync(first, later);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task An_explicit_prompt_does_not_depend_on_an_unbound_timing_prefix()
    {
        const string timingPrompt = """{"timings":{"prompt_n":10,"predicted_per_second":4.5}}""";
        const string standaloneCache = """{"timings":{"cache_n":2}}""";
        const string explicitUsage = """{"usage":{"prompt_tokens":12,"completion_tokens":3,"prompt_tokens_details":{"cached_tokens":2}}}""";
        var usage = await ReadCompletedTimingsAsync(timingPrompt, standaloneCache, explicitUsage);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Equal(2, usage.CachedPromptTokens);
        Assert.Equal(4.5, usage.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Matching_repeated_cache_on_timing_frames_keeps_the_exact_prompt_and_subset()
    {
        const string first = """{"timings":{"prompt_n":10,"cache_n":2}}""";
        const string tail = """{"timings":{"cache_n":2,"predicted_n":3,"predicted_per_second":4.5}}""";
        var usage = await ReadCompletedTimingsAsync(first, tail);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Equal(2, usage.CachedPromptTokens);
    }

    [Fact]
    public async Task An_explicit_zero_cache_elsewhere_does_not_contradict_an_unqualified_timing_prompt()
    {
        const string prompt = """{"timings":{"prompt_n":10,"predicted_n":3}}""";
        const string cache = """{"timings":{"cache_n":0}}""";
        var usage = await ReadCompletedTimingsAsync(prompt, cache);
        Assert.Equal(13, usage.TotalTokens);
        Assert.Null(usage.CachedPromptTokens);
    }

    [Fact]
    public async Task A_new_route_cannot_inherit_the_previous_timing_prefix_or_ambiguity()
    {
        const string first = """{"timings":{"prompt_n":10,"cache_n":2}}""";
        const string contradictory = """{"timings":{"cache_n":4}}""";
        const string route = """{"parux_event":"engine_fallback"}""";
        const string last = """{"timings":{"prompt_n":10,"predicted_n":3}}""";
        var usage = await ReadCompletedTimingsAsync(first, contradictory, route, last);
        Assert.Equal(13, usage.TotalTokens);
        Assert.Null(usage.CachedPromptTokens);
    }

    [Theory]
    [InlineData(10, 4, 12, null)]
    [InlineData(11, 3, null, 3)]
    [InlineData(11, 4, null, null)]
    [InlineData(10, 3, 12, 3)]
    public async Task Timing_only_counts_require_per_direction_agreement(
        int secondPrompt, int secondCompletion, int? expectedPrompt, int? expectedCompletion)
    {
        const string first = """{"timings":{"prompt_n":10,"cache_n":2,"predicted_n":3}}""";
        string second = $$$"""{"timings":{"prompt_n":{{{secondPrompt}}},"cache_n":2,"predicted_n":{{{secondCompletion}}},"predicted_per_second":4.5}}""";
        const string rateOnly = """{"timings":{"predicted_per_second":5}}""";
        foreach (var usage in new[]
        {
            await ReadCompletedTimingsAsync(first, second, rateOnly),
            await ReadCompletedTimingsAsync(second, first, rateOnly),
            await ReadCompletedTimingsAsync(first, second, first, rateOnly)
        })
        {
            Assert.Equal(expectedPrompt, usage.PromptTokens);
            Assert.Equal(expectedCompletion, usage.CompletionTokens);
            Assert.Equal(expectedPrompt.HasValue ? (int?)2 : null, usage.CachedPromptTokens);
            Assert.Equal(5, usage.CompletionTokensPerSecond);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_usage_or_new_route_is_independent_of_previous_timing_count_conflicts(bool newRoute)
    {
        const string first = """{"timings":{"prompt_n":9,"predicted_n":5}}""";
        const string conflicting = """{"timings":{"prompt_n":10,"predicted_n":4}}""";
        const string route = """{"parux_event":"engine_fallback"}""";
        const string measured = """{"timings":{"prompt_n":10,"cache_n":2,"predicted_n":3}}""";
        var usage = newRoute
            ? await ReadCompletedTimingsAsync(first, conflicting, route, measured)
            : await ReadCompletedTimingsAsync(first, conflicting, Usage);
        Assert.Equal(15, usage.TotalTokens);
    }

    private static async Task<ChatTokenUsage> ReadCompletedTimingsAsync(params string[] payloads)
    {
        const string visibleText = """{"choices":[{"delta":{"content":"Keep the answer."}}]}""";
        using var source = new StringReader(string.Concat(payloads.Concat(new[] { visibleText, "[DONE]" })
            .Select(payload => "data: " + payload + "\n\n")));
        var reader = new ChatReplyStreamReader(source);
        foreach (string payload in payloads.Append(visibleText))
            Assert.Equal(payload, await reader.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await reader.ReadPayloadAsync(CancellationToken.None));
        return Assert.IsType<ChatTokenUsage>(reader.CompletedUsage);
    }

    [Fact]
    public async Task Incremental_usage_is_only_observable_after_framed_done_and_closed_transport()
    {
        using var source = new StringReader("data: " + Usage + "\r\n\r\n: keep alive\r\ndata: [DONE]\r\n\r\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage);
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(15, stream.CompletedUsage?.TotalTokens);
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: [DONE]")]
    public async Task Truncation_does_not_finalize_previously_reported_usage(string final)
    {
        using var source = new StringReader("data: " + Usage + "\n\n" + final);
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        var error = await Assert.ThrowsAsync<ChatReplyStreamException>(() =>
            stream.ReadPayloadAsync(CancellationToken.None).AsTask());

        Assert.Null(stream.CompletedUsage);
        Assert.Equal(ChatReplyStreamFailure.Incomplete, error.Failure);
    }

    [Theory]
    [InlineData("""{"error":{"message":"private provider diagnostic"}}""")]
    [InlineData("""{"\u0065rror":{"message":"private provider diagnostic"}}""")]
    public async Task A_provider_error_cannot_be_mistaken_for_a_successful_reply_even_if_core_appends_done(string errorFrame)
    {
        using var source = new StringReader("data: " + Usage + "\n\ndata: " + errorFrame + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        var error = await Assert.ThrowsAsync<ChatReplyStreamException>(() =>
            stream.ReadPayloadAsync(CancellationToken.None).AsTask());

        Assert.Null(stream.CompletedUsage);
        Assert.Equal(ChatReplyStreamFailure.ProviderError, error.Failure);
        Assert.DoesNotContain("private provider diagnostic", error.Message);
    }

    [Fact]
    public async Task A_payload_that_merely_contains_the_word_error_does_not_abort_the_reply()
    {
        const string content = """{"choices":[{"delta":{"content":"An \"error\" example."}}],"error":null}""";
        using var source = new StringReader("data: " + content + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(content, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage);
    }

    [Theory]
    [InlineData("engine_fallback")]
    [InlineData("cloud_fallback")]
    [InlineData("model_routed")]
    [InlineData("switched_uncensored")]
    public async Task Changed_routes_cannot_borrow_old_counts_or_use_control_metadata(string routeEvent)
    {
        string route = "{\"parux_event\":\"" + routeEvent + "\",\"usage\":{\"prompt_tokens\":999}}";
        const string final = """{"usage":{"completion_tokens":9}}""";
        using var source = new StringReader("data: " + Usage + "\n\ndata: " + route + "\n\ndata: " + final + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(route, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(final, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage?.PromptTokens);
        Assert.Equal(9, stream.CompletedUsage?.CompletionTokens);
    }

    [Fact]
    public async Task Cancellation_while_draining_after_done_does_not_publish_usage()
    {
        using var stop = new CancellationTokenSource();
        using var source = new CancelOnSecondRead("data: " + Usage + "\n\ndata: [DONE]\n\n", stop);
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadPayloadAsync(stop.Token).AsTask());
        Assert.Null(stream.CompletedUsage);
        await Assert.ThrowsAsync<ChatReplyStreamException>(() => stream.ReadPayloadAsync(CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData("""{"usage":{"prompt_tokens":13,"completion_tokens":3,"total_tokens":16}}""")]
    [InlineData("""{"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":16}}""")]
    [InlineData("""{"usage":{"completion_tokens":"3"}}""")]
    [InlineData("""{"usage":false}""")]
    [InlineData("""{"usage":{"prompt_tokens":12},"\u0075sage":{"prompt_tokens":12}}""")]
    [InlineData("""{"Usage":{"prompt_tokens":97}}""")]
    [InlineData("""{"usage":{"prompt_tokens":12},"Usage":{"prompt_tokens":97}}""")]
    [InlineData("""{"usage":{"prompt_tokens":12,"Prompt_Tokens":97}}""")]
    [InlineData("""{"usage":{"Completion_Tokens":97}}""")]
    [InlineData("""{"usage":{"completion_tokens":3,"Total_Tokens":97}}""")]
    public async Task Contradictory_or_malformed_reported_usage_is_not_rehabilitated_by_later_frames(string contradicted)
    {
        const string answer = """{"choices":[{"delta":{"content":"Keep the answer."}}]}""";
        using var source = new StringReader(string.Join("", new[] { Usage, contradicted, answer, Usage, "[DONE]" }
            .Select(payload => "data: " + payload + "\n\n")));
        var reader = new ChatReplyStreamReader(source);
        foreach (string expected in new[] { Usage, contradicted, answer, Usage })
            Assert.Equal(expected, await reader.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await reader.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(reader.CompletedUsage);
    }

    [Theory]
    [InlineData(3, 15)]
    [InlineData(4, null)]
    public async Task Partial_explicit_snapshots_only_form_a_total_when_they_agree(int completion, int? expected)
    {
        const string prompt = """{"usage":{"prompt_tokens":12,"total_tokens":15}}""";
        string rest = FormattableString.Invariant($"{{\"usage\":{{\"completion_tokens\":{completion}}}}}");
        using var source = new StringReader("data: " + prompt + "\n\ndata: " + rest + "\n\ndata: [DONE]\n\n");
        var reader = new ChatReplyStreamReader(source);
        while (await reader.ReadPayloadAsync(CancellationToken.None) != null) { }
        Assert.Equal(expected, reader.CompletedUsage?.TotalTokens);
        if (expected is null) Assert.Null(reader.CompletedUsage);
    }

    [Fact]
    public async Task Timing_fallback_does_not_invent_missing_explicit_counts_or_reuse_its_cache()
    {
        const string estimate = """{"timings":{"prompt_n":20,"cache_n":3,"predicted_n":10,"predicted_per_second":8}}""";
        const string explicitPrompt = """{"\u0075sage":{"prompt_tokens":12}}""";
        using var source = new StringReader("data: " + estimate + "\n\ndata: " + explicitPrompt + "\n\ndata: [DONE]\n\n");
        var reader = new ChatReplyStreamReader(source);
        while (await reader.ReadPayloadAsync(CancellationToken.None) != null) { }
        var actual = Assert.IsType<ChatTokenUsage>(reader.CompletedUsage);
        Assert.Equal(12, actual.PromptTokens);
        Assert.Null(actual.CompletionTokens);
        Assert.Null(actual.CachedPromptTokens);
        Assert.Null(actual.TotalTokens);
        Assert.Equal(8d, actual.CompletionTokensPerSecond);
    }

    [Fact]
    public async Task Conflicting_cached_counts_do_not_replace_consistent_authoritative_totals()
    {
        const string first = """{"usage":{"prompt_tokens":12,"completion_tokens":3},"timings":{"cache_n":3}}""";
        const string second = """{"usage":{"prompt_tokens":12,"completion_tokens":3},"timings":{"cache_n":4}}""";
        using var source = new StringReader("data: " + first + "\n\ndata: " + second + "\n\ndata: [DONE]\n\n");
        var reader = new ChatReplyStreamReader(source);
        while (await reader.ReadPayloadAsync(CancellationToken.None) != null) { }
        var actual = Assert.IsType<ChatTokenUsage>(reader.CompletedUsage);
        Assert.Equal(15, actual.TotalTokens);
        Assert.Null(actual.CachedPromptTokens);
    }

    [Fact]
    public async Task A_new_route_can_publish_its_own_counts_after_old_route_usage_was_contradictory()
    {
        const string malformed = """{"usage":{"completion_tokens":-1}}""";
        const string newRoute = """{"parux_event":"engine_fallback"}""";
        using var source = new StringReader("data: " + malformed + "\n\ndata: " + newRoute + "\n\ndata: " + Usage + "\n\ndata: [DONE]\n\n");
        var reader = new ChatReplyStreamReader(source);
        while (await reader.ReadPayloadAsync(CancellationToken.None) != null) { }
        Assert.Equal(15, reader.CompletedUsage?.TotalTokens);
    }

    private sealed class CancelOnSecondRead(string payload, CancellationTokenSource stop) : TextReader
    {
        private bool _initialRead;
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_initialRead)
            {
                stop.Cancel();
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            _initialRead = true;
            payload.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(payload.Length);
        }
    }
}
