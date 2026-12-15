using PaRuX.Intelligence;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatTokenUsageTests
{
    // Shapes taken from llama-server's OpenAI-compatible stream (final timings chunk and the include_usage frame).
    private const string TimingsFrame =
        "{\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"model\":\"m\","
        + "\"timings\":{\"cache_n\":40,\"prompt_n\":10,\"prompt_ms\":50.5,\"prompt_per_second\":198.0,\"predicted_n\":25,\"predicted_ms\":600.0,\"predicted_per_second\":41.6}}";
    private const string UsageFrame =
        "{\"choices\":[],\"model\":\"m\",\"usage\":{\"prompt_tokens\":50,\"completion_tokens\":25,\"total_tokens\":75}}";

    [Fact]
    public void Usage_frame_gives_the_servers_own_counts()
    {
        ChatTokenUsage? u = ChatTokenUsageParser.TryParse(UsageFrame);
        Assert.NotNull(u);
        Assert.Equal(50, u!.PromptTokens);
        Assert.Equal(25, u.CompletionTokens);
        Assert.Equal(75, u.TotalTokens);
        Assert.Null(u.CompletionTokensPerSecond);
    }

    [Theory]
    [InlineData("""{"usage":{"prompt_tokens":40,"prompt_tokens":50,"completion_tokens":25}}""")]
    [InlineData("""{"usage":{"prompt_tokens":40},"usage":{"prompt_tokens":50}}""")]
    [InlineData("""{"usage":{"prompt_tokens":50,"completion_tokens":25,"total_tokens":74}}""")]
    [InlineData("""{"usage":{"prompt_tokens":50,"total_tokens":49}}""")]
    [InlineData("""{"usage":{"completion_tokens":25,"total_tokens":"25"}}""")]
    [InlineData("""{"usage":{"prompt_tokens":50,"completion_tokens":-1},"timings":{"predicted_n":25}}""")]
    [InlineData("""{"timings":{"prompt_n":10,"cache_n":20,"cache_n":40,"predicted_n":25}}""")]
    [InlineData("""{"usage":{"prompt_tokens":50,"completion_tokens":25,"\uD800":1}}""")]
    [InlineData("""{"usage":{"prompt_tokens":50,"\u0070rompt_tokens":51}}""")]
    public void Ambiguous_or_inconsistent_provider_frames_are_not_displayed(string frame) =>
        Assert.Null(ChatTokenUsageParser.TryParse(frame));

    [Fact]
    public void A_reported_total_does_not_invent_a_missing_count()
    {
        ChatTokenUsage? usage = ChatTokenUsageParser.TryParse(
            """{"usage":{"completion_tokens":25,"total_tokens":75}}""");
        Assert.NotNull(usage);
        Assert.Equal(25, usage!.CompletionTokens);
        Assert.Null(usage.PromptTokens);
        Assert.Null(usage.TotalTokens);
    }

    [Fact]
    public void A_null_usage_placeholder_can_accompany_a_valid_managed_timing_record()
    {
        ChatTokenUsage? usage = ChatTokenUsageParser.TryParse(
            """{"usage":null,"timings":{"prompt_n":10,"cache_n":40,"predicted_n":25}}""");
        Assert.NotNull(usage);
        Assert.Equal(50, usage!.PromptTokens);
        Assert.Equal(25, usage.CompletionTokens);
    }

    [Fact]
    public void Timings_frame_counts_the_cached_prefix_in_the_prompt_and_reports_speed()
    {
        ChatTokenUsage? u = ChatTokenUsageParser.TryParse(TimingsFrame);
        Assert.NotNull(u);
        Assert.Equal(50, u!.PromptTokens); // 10 evaluated + 40 from the prompt cache
        Assert.Equal(40, u.CachedPromptTokens);
        Assert.Equal(25, u.CompletionTokens);
        Assert.Equal(41.6, u.CompletionTokensPerSecond);
    }

    [Fact]
    public void Prefill_rate_only_remains_measured_while_all_token_counts_remain_unknown()
    {
        var parsed = ChatTokenUsageParser.TryParse("""{"timings":{"prompt_per_second":31.5}}""");
        Assert.NotNull(parsed);
        Assert.Equal(31.5, parsed.PromptTokensPerSecond);
        Assert.Null(parsed.PromptTokens);
        Assert.Null(parsed.CompletionTokens);
        Assert.Null(parsed.TotalTokens);
        Assert.Null(parsed.CompletionTokensPerSecond);
        Assert.Equal("31.5 prompt tok/s", ChatTokenUsageFormatter.FormatLine(parsed, italian: false));
        Assert.Equal("31.5 tok/s sul prompt", ChatTokenUsageFormatter.FormatLine(parsed, italian: true));

        var summary = ChatTokenUsageFormatter.Summarize(new[] { parsed });
        Assert.Equal(1, summary.RepliesWithUsage);
        Assert.Equal(0, summary.RepliesWithPromptCount);
        Assert.Equal(0, summary.RepliesWithCompletionCount);
        string report = ChatTokenUsageFormatter.BuildReport(summary, parsed, italian: false);
        Assert.Contains("input token counts not reported", report);
        Assert.Contains("output token counts not reported", report);
    }

    [Fact]
    public void Provider_counts_cannot_overflow_into_negative_totals()
    {
        var usage = new ChatTokenUsage { PromptTokens = int.MaxValue, CompletionTokens = 1 };
        Assert.Null(usage.TotalTokens);
        var parsed = ChatTokenUsageParser.TryParse(
            "{\"timings\":{\"prompt_n\":2147483647,\"cache_n\":1,\"predicted_n\":2}}");
        Assert.NotNull(parsed);
        Assert.Null(parsed!.PromptTokens);
        Assert.Equal(2, parsed.CompletionTokens);
    }

    [Fact]
    public void Merging_the_two_final_frames_keeps_server_counts_and_speed()
    {
        ChatTokenUsage merged = ChatTokenUsageParser.Merge(ChatTokenUsageParser.TryParse(TimingsFrame), ChatTokenUsageParser.TryParse(UsageFrame)!);
        Assert.Equal(50, merged.PromptTokens);
        Assert.Equal(25, merged.CompletionTokens);
        Assert.Equal(41.6, merged.CompletionTokensPerSecond);
        Assert.Equal(40, merged.CachedPromptTokens);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json \"usage\"")]
    [InlineData("{\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}")]
    [InlineData("{\"usage\":{\"prompt_tokens\":-1,\"completion_tokens\":\"x\"}}")]
    [InlineData("{\"timings\":{\"predicted_per_second\":0}}")]
    [InlineData("{\"timings\":{\"prompt_per_second\":0}}")]
    [InlineData("[1,2]")]
    public void Frames_without_real_numbers_yield_nothing_never_a_guess(string? data) =>
        Assert.Null(ChatTokenUsageParser.TryParse(data));

    [Fact]
    public void Line_says_in_out_speed_and_cache_in_both_languages_and_is_null_without_data()
    {
        var usage = new ChatTokenUsage { PromptTokens = 1234, CompletionTokens = 56, CompletionTokensPerSecond = 41.64, CachedPromptTokens = 1000 };
        Assert.Equal("1,234 in · 56 out · 41.6 tok/s · 1,000 cached", ChatTokenUsageFormatter.FormatLine(usage, false));
        Assert.Equal("1,234 in ingresso · 56 in uscita · 41.6 tok/s · 1,000 dalla cache", ChatTokenUsageFormatter.FormatLine(usage, true));
        Assert.Null(ChatTokenUsageFormatter.FormatLine(null, false));
        Assert.Null(ChatTokenUsageFormatter.FormatLine(new ChatTokenUsage(), true));
    }

    [Fact]
    public void Report_totals_only_replies_with_data_and_admits_the_rest()
    {
        var replies = new ChatTokenUsage?[]
        {
            new() { PromptTokens = 100, CompletionTokens = 20 }, null, new() { PromptTokens = 300, CompletionTokens = 80 }
        };
        ChatUsageSummary summary = ChatTokenUsageFormatter.Summarize(replies);
        Assert.Equal(3, summary.Replies);
        Assert.Equal(2, summary.RepliesWithUsage);
        Assert.Equal(400, summary.PromptTokens);
        Assert.Equal(100, summary.CompletionTokens);

        string en = ChatTokenUsageFormatter.BuildReport(summary, replies[2], false);
        Assert.Contains("400 tokens in", en, StringComparison.Ordinal);
        Assert.Contains("1 without server data", en, StringComparison.Ordinal);
        Assert.Contains("not estimated", en, StringComparison.Ordinal);
        string it = ChatTokenUsageFormatter.BuildReport(summary, replies[2], true);
        Assert.Contains("senza dati dal server", it, StringComparison.Ordinal);
    }

    [Fact]
    public void Partial_usage_reports_missing_counts_and_coverage_separately()
    {
        var replies = new ChatTokenUsage?[]
        {
            new() { CompletionTokens = 12 },
            new() { CompletionTokensPerSecond = 22.0 }
        };
        ChatUsageSummary summary = ChatTokenUsageFormatter.Summarize(replies);
        Assert.Equal(0, summary.RepliesWithPromptCount);
        Assert.Equal(1, summary.RepliesWithCompletionCount);
        string en = ChatTokenUsageFormatter.BuildReport(summary, replies[1], false);
        Assert.Contains("input token counts not reported", en);
        Assert.Contains("12 out (1/2 replies)", en);
        Assert.DoesNotContain("0 tokens in", en);
        string it = ChatTokenUsageFormatter.BuildReport(summary, replies[1], true);
        Assert.Contains("token in ingresso non riportati", it);
        Assert.Contains("12 in uscita (1/2 risposte)", it);
    }

    [Fact]
    public void Report_with_no_server_data_says_so_instead_of_inventing_zeros()
    {
        ChatUsageSummary none = ChatTokenUsageFormatter.Summarize(new ChatTokenUsage?[] { null, null });
        string text = ChatTokenUsageFormatter.BuildReport(none, null, false);
        Assert.StartsWith("Last completed reply: no data reported by the server\n", text, StringComparison.Ordinal);
        Assert.Contains("No token usage yet", text, StringComparison.Ordinal);
        Assert.DoesNotContain("0 tokens", text, StringComparison.Ordinal);
    }
    [Fact]
    public void Latest_completed_reply_without_usage_does_not_borrow_earlier_counts()
    {
        var conversation = new Conversation
        {
            Messages =
            [
                new ChatMessage { Role = "assistant", Usage = new() { PromptTokens = 100, CompletionTokens = 20 } },
                new ChatMessage { Role = "assistant", Content = "Provider did not report usage" }
            ]
        };

        string english = ChatUsageReportPresenter.Build(conversation, italian: false);
        Assert.StartsWith("Last completed reply: no data reported by the server\n", english, StringComparison.Ordinal);
        Assert.Contains("100 tokens in (1/2 replies), 20 out (1/2 replies)", english, StringComparison.Ordinal);
        Assert.StartsWith("Ultima risposta completata: nessun dato riportato dal server\n",
            ChatUsageReportPresenter.Build(conversation, italian: true), StringComparison.Ordinal);
    }

    [Fact]
    public void Timing_only_latest_completed_reply_reports_its_speed_but_not_earlier_counts()
    {
        var conversation = new Conversation
        {
            Messages =
            [
                new ChatMessage { Role = "assistant", Usage = new() { PromptTokens = 14, CompletionTokens = 8 } },
                new ChatMessage { Role = "assistant", Usage = new() { CompletionTokensPerSecond = 21.5 } }
            ]
        };

        Assert.StartsWith("Last completed reply: token counts not reported · 21.5 tok/s\n",
            ChatUsageReportPresenter.Build(conversation, italian: false), StringComparison.Ordinal);
        Assert.StartsWith("Ultima risposta completata: conteggi dei token non riportati · 21.5 tok/s\n",
            ChatUsageReportPresenter.Build(conversation, italian: true), StringComparison.Ordinal);
    }

    [Fact]
    public void Latest_completed_reply_and_historical_coverage_exclude_the_same_unfinished_and_nonassistant_messages()
    {
        var conversation = new Conversation
        {
            Messages =
            [
                new ChatMessage { Role = "assistant", Usage = new() { PromptTokens = 4, CompletionTokens = 0 } },
                new ChatMessage { Role = "assistant", IsStreaming = true, Usage = new() { PromptTokens = 99 } },
                new ChatMessage { Role = "assistant", IsError = true, Usage = new() { PromptTokens = 99 } },
                new ChatMessage { Role = "assistant", TextInterruption = "cancelled", Usage = new() { PromptTokens = 99 } },
                new ChatMessage { Role = "user", CharacterReferenceAction = "story-start", Usage = new() { PromptTokens = 99 } },
                new ChatMessage { Role = "system", Usage = new() { PromptTokens = 99 } }
            ]
        };

        string english = ChatUsageReportPresenter.Build(conversation, italian: false);
        Assert.StartsWith("Last completed reply: 4 in · 0 out\n", english, StringComparison.Ordinal);
        Assert.Contains("This chat: 4 tokens in, 0 out, over 1 replies with data", english, StringComparison.Ordinal);
        Assert.DoesNotContain("99", english, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_conversation_distinguishes_no_completed_reply_from_unreported_usage()
    {
        Assert.Equal("No completed replies in this chat.", ChatUsageReportPresenter.Build(null, italian: false));
        Assert.Equal("Nessuna risposta completata in questa chat.",
            ChatUsageReportPresenter.Build(new Conversation(), italian: true));
    }

    [Fact]
    public void Local_storyboard_notices_do_not_replace_latest_reply_or_reduce_coverage()
    {
        var chat = new Conversation
        {
            Messages =
            [
                new ChatMessage { Role = "assistant", Usage = new() { PromptTokens = 38, CompletionTokens = 9 } },
                new ChatMessage
                {
                    Role = "assistant", CharacterReferenceAction = "story-summary", Content = "Saved storyboard progress."
                }
            ]
        };
        string english = ChatUsageReportPresenter.Build(chat, italian: false);
        Assert.StartsWith("Last completed reply: 38 in · 9 out\n", english, StringComparison.Ordinal);
        Assert.Contains("over 1 replies with data", english, StringComparison.Ordinal);
        Assert.StartsWith("Ultima risposta completata: 38 in ingresso · 9 in uscita\n",
            ChatUsageReportPresenter.Build(chat, italian: true), StringComparison.Ordinal);
    }

    [Fact]
    public void Storyboard_only_chat_has_no_completed_provider_reply()
    {
        var chat = new Conversation
        {
            Messages = [new ChatMessage { Role = "assistant", CharacterReferenceAction = "story-summary" }]
        };
        Assert.Equal("No completed replies in this chat.", ChatUsageReportPresenter.Build(chat, italian: false));
    }

    [Fact]
    public void Present_token_evidence_on_a_marked_row_and_unmarked_legacy_replies_remain_visible()
    {
        var chat = new Conversation
        {
            Messages =
            [
                new ChatMessage
                {
                    Role = "assistant", CharacterReferenceAction = "story-summary",
                    Usage = new() { PromptTokens = 14, CompletionTokens = 6 }
                },
                new ChatMessage { Role = "assistant", Content = "Unmarked legacy text." }
            ]
        };
        string report = ChatUsageReportPresenter.Build(chat, italian: false);
        Assert.StartsWith("Last completed reply: no data reported by the server\n", report, StringComparison.Ordinal);
        Assert.Contains("14 tokens in (1/2 replies), 6 out (1/2 replies)", report, StringComparison.Ordinal);
    }

}

/// <summary>Pins the real wiring (server asks for usage, client parses and stores it, /usage is local, indicator is Advanced-only).</summary>
public sealed class ChatTokenUsageSourceContractTests
{
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void Server_requests_the_usage_frame_only_from_the_managed_local_runtime()
    {
        string source = Read("src", "PaRuX.Server", "ChatProxyService.cs").Replace("\r\n", "\n");
        int open = source.IndexOf("private async Task<HttpResponseMessage> OpenUpstreamAsync(", StringComparison.Ordinal);
        Assert.True(open > 0);
        int send = source.IndexOf("HttpResponseMessage upstream = await Http.SendAsync", open, StringComparison.Ordinal);
        Assert.True(send > open);
        string requestPreparation = source[open..send];
        // Follow the actual request path: a pinned MCP route is authoritative,
        // and an ordinary unpinned request still checks the local runtime.
        Assert.Contains("if (!(mcpRoute?.UsesExternalProvider ?? _runtime.UsesExternalProvider))\n            streamPayload[\"stream_options\"] = new JsonObject { [\"include_usage\"] = true };",
            requestPreparation, StringComparison.Ordinal);
        Assert.Contains("mcpRoute?.RequireCurrent(cancellationToken);", requestPreparation, StringComparison.Ordinal);
    }

    [Fact]
    public void Tool_enabled_stream_also_requests_the_usage_frame_from_the_managed_local_runtime()
    {
        string source = Read("src", "PaRuX.Server", "ChatProxyService.cs").Replace("\r\n", "\n");
        int prepare = source.IndexOf("private async Task<JsonObject> PrepareMcpProviderPayloadAsync", StringComparison.Ordinal);
        int loop = source.IndexOf("private async Task<StreamingMcpToolLoop> CreateMcpToolLoopAsync", StringComparison.Ordinal);
        int create = source.IndexOf("return new StreamingMcpToolLoop(", loop, StringComparison.Ordinal);
        Assert.True(prepare > 0 && loop > prepare && create > loop);
        string sharedPreparation = source[prepare..loop];
        Assert.Contains("if (!route.UsesExternalProvider)\n            payload[\"stream_options\"] = new JsonObject { [\"include_usage\"] = true };", sharedPreparation, StringComparison.Ordinal);
        Assert.Contains("route.RequireCurrent(ct);", sharedPreparation, StringComparison.Ordinal);
        string head = source.Substring(loop, create - loop);
        Assert.Contains("JsonObject payload = await PrepareMcpProviderPayloadAsync(request, route, cancellationToken)", head, StringComparison.Ordinal);
        Assert.Contains("return new StreamingMcpToolLoop(\n            payload,", source[create..], StringComparison.Ordinal);
    }

    [Fact]
    public void Client_parses_usage_session_stores_it_and_slash_usage_never_reaches_the_model()
    {
        string client = Read("src", "PaRuX.App", "Services", "ChatClient.cs");
        Assert.Contains("new PaRuX.Intelligence.ChatReplyStreamReader(reader)", client, StringComparison.Ordinal);
        Assert.Contains("replyStream.CompletedUsage", client, StringComparison.Ordinal);
        string session = Read("src", "PaRuX.App", "Services", "ChatSession.cs");
        Assert.Contains("reply.Usage = usage", session, StringComparison.Ordinal);
        Assert.Contains("!reply.IsError && reply.TextInterruption == null", session, StringComparison.Ordinal);
        string chat = Read("src", "PaRuX.App", "Views", "ChatView.xaml.cs");
        int usageCommand = chat.IndexOf("\"/usage\"", StringComparison.Ordinal);
        int send = chat.IndexOf("ChatSession.Current.SendAsync(", usageCommand, StringComparison.Ordinal);
        Assert.True(usageCommand > 0 && send > usageCommand);
        Assert.Contains("_ = ShowUsageReportAsync();\n                return;", chat.Replace("\r\n", "\n"), StringComparison.Ordinal);
        // Normal mode shows no per-reply line; Advanced does.
        Assert.Contains("_isSimpleMode ? null", chat, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        return root!.FullName;
    }
}
