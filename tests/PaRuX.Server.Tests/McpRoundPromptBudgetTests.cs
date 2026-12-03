using System.Net;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpRoundPromptBudgetTests
{
    private const int Context = 2048;
    private const string Excerpt = "The approved maintenance record describes the ordinary inspection of the enclosure and gasket. ";

    [Theory]
    [InlineData(true, null, false, 1)]
    [InlineData(false, null, true, 2)]
    [InlineData(true, 950, true, 2)]
    [InlineData(false, 1025, false, 1)]
    public async Task Final_MCP_round_honors_exact_or_honestly_refuses_an_over_budget_estimate(
        bool longExcerpt, int? secondExact, bool expectedSuccess, int expectedSends)
    {
        string toolOutput = longExcerpt ? string.Concat(Enumerable.Repeat(Excerpt, 60)) : Excerpt;
        var payload = new JsonObject
        {
            ["model"] = "local-default",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Read the maintenance record." })
        };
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
        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatProxyService.OpenMcpRoundWithinBudgetAsync(new JsonObject(), Context,
                (_, _) => { current = "new-local-runtime"; return Task.FromResult<int?>(250); },
                (_, _) => { sends++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }, default,
                routeStillCurrent: () => string.Equals(selected, current, StringComparison.Ordinal)));
        Assert.Contains("chat runtime changed", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, sends);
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
