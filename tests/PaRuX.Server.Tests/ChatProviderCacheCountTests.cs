using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatProviderCacheCountTests
{
    private const string Exact = """{"usage":{"prompt_tokens":12,"completion_tokens":3,"prompt_tokens_details":{"cached_tokens":4}}}""";

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(12)]
    public void Count_requires_a_matching_same_frame_input_and_preserves_explicit_zero(int expected)
    {
        string payload = Exact.Replace("cached_tokens\":4", "cached_tokens\":" + expected, StringComparison.Ordinal);
        var usage = Assert.IsType<ChatTokenUsage>(ChatTokenUsageParser.TryParse(payload));
        Assert.Equal(expected, usage.CachedPromptTokens);
        Assert.Equal(15, usage.TotalTokens);
    }

    [Theory]
    [InlineData("""{"cached_tokens":-1}""")]
    [InlineData("""{"cached_tokens":2147483648}""")]
    [InlineData("""{"cached_tokens":13}""")]
    [InlineData("""{"cached_tokens":1.0}""")]
    [InlineData("""{"cached_tokens":"4"}""")]
    [InlineData("""{"cached_tokens":null}""")]
    [InlineData("""{"cached_tokens":4,"cached_tokens":4}""")]
    [InlineData("""{"cached_tokens":4,"\u0063ached_tokens":4}""")]
    [InlineData("""[]""")]
    public void Bad_nested_detail_cannot_suppress_independent_totals_or_rates(string detail)
    {
        string payload = "{\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"prompt_tokens_details\":" + detail
            + "},\"timings\":{\"cache_n\":4,\"predicted_per_second\":8}}";
        var usage = Assert.IsType<ChatTokenUsage>(ChatTokenUsageParser.TryParse(payload));
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Equal(8d, usage.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData("""{"cached_tokens":4},"prompt_tokens_details":{"cached_tokens":4}""", """{"predicted_per_second":8}""")]
    [InlineData("""{"cached_tokens":4}""", """{"cache_n":5,"predicted_per_second":8}""")]
    [InlineData("""{"cached_tokens":4}""", """{"cache_n":4,"cache_n":4,"predicted_per_second":8}""")]
    public void Ambiguous_details_or_competing_timings_do_not_certify_the_cache(string detail, string timings)
    {
        string payload = "{\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"prompt_tokens_details\":" + detail
            + "},\"timings\":" + timings + "}";
        var usage = Assert.IsType<ChatTokenUsage>(ChatTokenUsageParser.TryParse(payload));
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Equal(8d, usage.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData("""{"usage":{"prompt_tokens":12,"completion_tokens":3}}""")]
    [InlineData("""{"usage":{"completion_tokens":3,"prompt_tokens_details":{"cached_tokens":4}},"timings":{"prompt_n":8,"cache_n":4}}""")]
    public async Task Missing_cache_evidence_cannot_borrow_a_timing_count_or_an_older_prompt(string payload)
    {
        ChatTokenUsage usage = await CompletedAsync(payload);
        Assert.Null(usage.CachedPromptTokens);
        Assert.Equal(3, usage.CompletionTokens);
    }

    [Fact]
    public async Task A_reported_input_from_an_older_frame_cannot_certify_unbound_cache()
    {
        ChatTokenUsage usage = await CompletedAsync("""{"usage":{"prompt_tokens":12,"completion_tokens":3}}""",
            """{"usage":{"prompt_tokens_details":{"cached_tokens":4}}}""");
        Assert.Equal(15, usage.TotalTokens);
        Assert.Null(usage.CachedPromptTokens);
    }

    [Fact]
    public async Task A_bound_explicit_count_survives_matching_timings_and_the_completed_stream()
    {
        ChatTokenUsage usage = await CompletedAsync("""{"timings":{"cache_n":4,"predicted_per_second":8}}""", Exact);
        Assert.Equal(4, usage.CachedPromptTokens);
        Assert.Equal(15, usage.TotalTokens);
        Assert.Equal(8d, usage.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData("""{"timings":{"cache_n":5,"predicted_per_second":8}}""")]
    [InlineData("""{"usage":{"prompt_tokens":12,"prompt_tokens_details":{"cached_tokens":5}},"timings":{"predicted_per_second":8}}""")]
    [InlineData("""{"usage":{"prompt_tokens_details":{"cached_tokens":4}},"timings":{"predicted_per_second":8}}""")]
    public async Task Cross_frame_conflict_withholds_only_cache_regardless_of_order(string other)
    {
        foreach (ChatTokenUsage usage in new[] { await CompletedAsync(other, Exact), await CompletedAsync(Exact, other) })
        {
            Assert.Null(usage.CachedPromptTokens);
            Assert.Equal(15, usage.TotalTokens);
            Assert.Equal(8d, usage.CompletionTokensPerSecond);
        }
    }

    [Fact]
    public async Task Old_route_cache_conflict_does_not_follow_the_replacement_model()
    {
        ChatTokenUsage usage = await CompletedAsync(
            """{"usage":{"prompt_tokens":12,"prompt_tokens_details":{"cached_tokens":13}}}""",
            """{"parux_event":"cloud_fallback"}""", Exact);
        Assert.Equal(4, usage.CachedPromptTokens);
        Assert.Equal(15, usage.TotalTokens);
    }

    private static async Task<ChatTokenUsage> CompletedAsync(params string[] payloads)
    {
        using var source = new StringReader(string.Concat(payloads.Select(p => "data: " + p + "\n\n")) + "data: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        foreach (string payload in payloads)
        {
            Assert.Equal(payload, await stream.ReadPayloadAsync(CancellationToken.None));
            Assert.Null(stream.CompletedUsage);
        }
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        return Assert.IsType<ChatTokenUsage>(stream.CompletedUsage);
    }
}
