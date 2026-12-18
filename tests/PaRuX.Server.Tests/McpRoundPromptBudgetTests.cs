using System.Net;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpRoundPromptBudgetTests
{
    private const int Context = 2048;
    private const string Excerpt = "The approved maintenance record describes the ordinary inspection of the enclosure and gasket. ";

    [Theory]
    [InlineData(true, null, false, 1, null)]
    [InlineData(false, null, true, 2, null)]
    [InlineData(true, 950, true, 2, null)]
    [InlineData(false, 1025, false, 1, null)]
    [InlineData(false, 512, true, 2, 1536)]
    [InlineData(false, 513, false, 1, 1536)]
    public async Task Final_MCP_round_honors_exact_or_honestly_refuses_an_over_budget_estimate(
        bool longExcerpt, int? secondExact, bool expectedSuccess, int expectedSends, int? outputCap)
    {
        string toolOutput = longExcerpt ? string.Concat(Enumerable.Repeat(Excerpt, 60)) : Excerpt;
        var payload = new JsonObject
        {
            ["model"] = "local-default",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Read the maintenance record." })
        };
        ChatSamplingOptions.Apply(payload, new ChatCompletionRequest { MaxTokens = 256, MaxCompletionTokens = outputCap });
        JsonArray tools = [new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "lookup" } }];
        var frames = new List<string>();
        int sends = 0, counted = 0, calls = 0;
        var loop = new StreamingMcpToolLoop(payload, tools,
            (body, ct) => ChatProxyService.OpenMcpRoundWithinBudgetAsync(body, Context,
                (candidate, _) =>
                {
                    ++counted;
                    if (counted == 1) return Task.FromResult<int?>(250);
                    var messages = candidate["messages"]!.AsArray();
                    Assert.Equal("tool", messages[^1]!["role"]!.GetValue<string>());
                    Assert.Equal(toolOutput, messages[^1]!["content"]!.GetValue<string>());
                    Assert.Equal(longExcerpt, ChatPromptBudget.EstimateMcpRoundTokens(candidate) > 1024);
                    return Task.FromResult(secondExact);
                },
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(++sends == 1 ? ToolTurn : AnswerTurn)
                }), ct),
            (name, _, _) =>
            {
                Assert.Equal("lookup", name);
                calls++;
                return Task.FromResult(toolOutput);
            },
            (frame, _) => { frames.Add(frame); return Task.CompletedTask; },
            maxCallsPerRound: 2, maxCallsPerTurn: 4, maxToolResultCharactersPerTurn: 16_000);

        HttpResponseMessage? first = await loop.OpenFirstAsync(default);
        Assert.NotNull(first);
        Assert.Equal(expectedSuccess, await loop.RunAsync(first, default));
        Assert.Equal(1, calls);
        Assert.Equal(2, counted);
        Assert.Equal(expectedSends, sends);
        Assert.Equal("data: [DONE]\n\n", frames[^1]);
        Assert.Single(frames, frame => frame == "data: [DONE]\n\n");
        var errors = frames.Where(frame => frame.StartsWith("data: {", StringComparison.Ordinal))
            .Select(frame => JsonNode.Parse(frame[6..])?["error"])
            .Where(error => error is not null).ToArray();
        if (expectedSuccess)
        {
            Assert.Empty(errors);
            Assert.Contains(frames, frame => frame.Contains("Inspection completed.", StringComparison.Ordinal));
        }
        else
        {
            var error = Assert.Single(errors)!;
            Assert.Equal(PromptExceedsContextException.ErrorCode, error["code"]!.GetValue<string>());
            Assert.Equal(!secondExact.HasValue,
                error["message"]!.GetValue<string>().Contains("not exact", StringComparison.Ordinal));
            Assert.DoesNotContain(frames, frame => frame.Contains("Inspection completed.", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Unknown_context_does_not_invoke_the_count_and_cancellation_after_count_never_dispatches()
    {
        int sends = 0;
        using HttpResponseMessage admitted = await ChatProxyService.OpenMcpRoundWithinBudgetAsync(new JsonObject(), 0,
            (_, _) => throw new InvalidOperationException("Unknown window cannot be measured for admission."),
            (_, _) => { sends++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default);
        Assert.Equal(1, sends);

        using var caller = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatProxyService.OpenMcpRoundWithinBudgetAsync(new JsonObject(), Context,
                (_, _) => { caller.Cancel(); return Task.FromResult<int?>(250); },
                (_, _) => { sends++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, caller.Token));
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task Endpoint_change_during_count_refuses_instead_of_dispatching_to_either_route()
    {
        const string selected = "original-local-runtime";
        string current = selected;
        int sends = 0;
        McpRouteChangedException refusal = await Assert.ThrowsAsync<McpRouteChangedException>(() =>
            ChatProxyService.OpenMcpRoundWithinBudgetAsync(new JsonObject(), Context,
                (_, _) => { current = "new-local-runtime"; return Task.FromResult<int?>(250); },
                (_, _) => { sends++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default,
                routeStillCurrent: () => string.Equals(selected, current, StringComparison.Ordinal)));
        Assert.Contains("chat runtime changed", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, sends);
    }

    [Theory]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(int.MaxValue)]
    public async Task Impossible_reply_reserve_refuses_before_counting_or_sending(int requested)
    {
        var payload = new JsonObject();
        ChatSamplingOptions.Apply(payload, new ChatCompletionRequest { MaxTokens = 64, MaxCompletionTokens = requested });
        int counted = 0, sent = 0;
        var refusal = await Assert.ThrowsAsync<PromptExceedsContextException>(() =>
            ChatProxyService.OpenMcpRoundWithinBudgetAsync(payload, Context,
                (_, _) => { counted++; return Task.FromResult<int?>(1); },
                (_, _) => { sent++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default));

        Assert.Contains("reply reserve leaves no room for input", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, counted);
        Assert.Equal(0, sent);
        Assert.Equal(requested, payload["max_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task Unverified_count_reserves_the_normalized_alias_and_keeps_the_estimate_label()
    {
        var payload = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new string('q', 2200) })
        };
        int measuredByEstimate = ChatPromptBudget.EstimateMcpRoundTokens(payload);
        Assert.True(measuredByEstimate + ChatPromptBudget.UnverifiedSafetyMarginTokens(1024) <= 1024);
        Assert.True(measuredByEstimate + ChatPromptBudget.UnverifiedSafetyMarginTokens(512) > 512);
        int sent = 0;
        Task<HttpResponseMessage> Open() => ChatProxyService.OpenMcpRoundWithinBudgetAsync(payload, Context,
            (_, _) => Task.FromResult<int?>(null),
            (_, _) => { sent++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default);

        ChatSamplingOptions.Apply(payload, new ChatCompletionRequest { MaxTokens = 256, MaxCompletionTokens = 1536 });
        var refusal = await Assert.ThrowsAsync<PromptExceedsContextException>(Open);
        Assert.Contains("not exact", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, sent);

        ChatSamplingOptions.Apply(payload, new ChatCompletionRequest { MaxTokens = 1536, MaxCompletionTokens = 256 });
        using HttpResponseMessage admitted = await Open();
        Assert.Equal(1, sent);
        Assert.Equal(256, payload["max_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task Unverified_mcp_round_prices_tool_wrappers_before_dispatch()
    {
        var tools = new JsonArray();
        for (int i = 0; i < 6; i++)
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "status_" + i,
                    ["parameters"] = new JsonObject { ["type"] = "object" }
                }
            });
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new string('q', 1500) }),
            ["tools"] = tools
        };
        int compact = LocalProtocolCompatibilityEndpoints.EstimateInputTokens(body);
        int maximum = compact + Math.Max(64, compact / 8) + 10;
        Assert.True(compact + ChatPromptBudget.UnverifiedSafetyMarginTokens(maximum) <= maximum);

        int sent = 0;
        Task<HttpResponseMessage> Open(int? exact) => ChatProxyService.OpenMcpRoundWithinBudgetAsync(
            body, 1024 + maximum,
            (_, _) => Task.FromResult(exact),
            (_, _) => { sent++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default);

        var refusal = await Assert.ThrowsAsync<PromptExceedsContextException>(() => Open(null));
        Assert.Contains("is not exact", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, sent);

        using HttpResponseMessage admitted = await Open(maximum);
        Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
        Assert.Equal(1, sent);

        body.Remove("tools");
        using HttpResponseMessage toolFree = await Open(null);
        Assert.Equal(HttpStatusCode.OK, toolFree.StatusCode);
        Assert.Equal(2, sent);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("\"1536\"")]
    [InlineData("1536.5")]
    public async Task Nonpositive_or_noninteger_body_caps_do_not_change_the_existing_fallback(string literal)
    {
        var payload = new JsonObject { ["max_tokens"] = JsonNode.Parse(literal) };
        using var response = await ChatProxyService.OpenMcpRoundWithinBudgetAsync(payload, Context,
            (_, _) => Task.FromResult<int?>(1024),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)), default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private const string ToolTurn =
        "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"lookup\",\"arguments\":\"{}\"}}]}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
        + "data: [DONE]\n\n";
    private const string AnswerTurn =
        "data: {\"choices\":[{\"delta\":{\"content\":\"Inspection completed.\"}}]}\n\n"
        + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";
}
