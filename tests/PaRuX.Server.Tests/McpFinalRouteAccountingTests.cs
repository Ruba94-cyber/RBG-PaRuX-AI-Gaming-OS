using System.Net;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpFinalRouteAccountingTests
{
    private const string Text = """{"id":"fixture-turn","choices":[{"index":0,"delta":{"content":"old partial answer"}}]}""";
    private const string Finish = """{"id":"fixture-turn","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""";
    private const string Usage = """{"id":"fixture-turn","choices":[],"usage":{"prompt_tokens":8,"completion_tokens":3,"total_tokens":11,"prompt_tokens_details":{"cached_tokens":2}}}""";
    private const string Rates = """{"id":"fixture-turn","choices":[],"timings":{"prompt_per_second":12}}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_accounting_requires_the_original_admitted_route_until_publication(bool replaceLaunch)
    {
        var original = new ExpectedPeerIdentity(44, 1_000, "fixture-runtime");
        var admitted = new McpRouteSnapshot("fixture-loopback", false, false, original);
        McpRouteSnapshot current = admitted;
        var route = new McpTurnRoute(admitted, () => current);
        var frames = new List<string>();
        var loop = new StreamingMcpToolLoop(new JsonObject(), new JsonArray(),
            (_, _) => throw new InvalidOperationException("No provider dispatch."),
            (_, _, _) => throw new InvalidOperationException("No tool invocation."),
            (frame, _) =>
            {
                frames.Add(frame);
                if (replaceLaunch && frame.Contains("old partial answer", StringComparison.Ordinal))
                    current = current with { RecordedManagedLaunch = original with { StartTimeUtcTicks = 2_000 } };
                return Task.CompletedTask;
            }, 1, 1, 1024, route.RequireCurrent);
        using var first = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {Text}\n\ndata: {Finish}\n\ndata: {Usage}\n\ndata: {Rates}\n\ndata: [DONE]\n\n")
        };

        bool success = await loop.RunAsync(first, default);
        Assert.Contains(frames, frame => frame.Contains("old partial answer", StringComparison.Ordinal));
        Assert.Single(frames, frame => frame == "data: [DONE]\n\n");
        Assert.Equal("data: [DONE]\n\n", frames[^1]);

        var json = frames.Where(frame => frame.StartsWith("data: {", StringComparison.Ordinal))
            .Select(frame => JsonNode.Parse(frame[6..])!).ToArray();
        if (replaceLaunch)
        {
            Assert.DoesNotContain(json, frame => frame["usage"] is not null || frame["timings"] is not null);
            Assert.False(success);
            var terminal = Assert.Single(json, frame => frame["error"] is not null);
            Assert.Equal(McpRouteChangedException.ErrorCode, terminal["error"]!["code"]!.GetValue<string>());
            AssertSafeFinalRefusal(terminal);
        }
        else
        {
            Assert.True(success);
            Assert.DoesNotContain(json, frame => frame["error"] is not null);
            var report = Assert.Single(json, frame => frame["usage"] is not null);
            Assert.Equal(11, report["usage"]!["total_tokens"]!.GetValue<int>());
            Assert.Equal(2, report["timings"]!["cache_n"]!.GetValue<int>());
            Assert.Equal(12, report["timings"]!["prompt_per_second"]!.GetValue<double>());
        }
    }

    [Fact]
    public async Task Late_refusal_does_not_retry_or_downplay_an_already_executed_tool_round()
    {
        const string toolCall = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"fixture-call","function":{"name":"local_fixture","arguments":"{}"}}]}}]}""";
        const string toolFinish = """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""";
        var admitted = new McpRouteSnapshot("fixture-loopback", false, false,
            new ExpectedPeerIdentity(44, 1_000, "fixture-runtime"));
        McpRouteSnapshot current = admitted;
        var route = new McpTurnRoute(admitted, () => current);
        var frames = new List<string>();
        int sends = 0, calls = 0;
        var loop = new StreamingMcpToolLoop(new JsonObject { ["messages"] = new JsonArray() },
            JsonNode.Parse("""[{"type":"function","function":{"name":"local_fixture"}}]""")!.AsArray(),
            (_, _) =>
            {
                sends++;
                return Task.FromResult(Reply(Text, Finish, Usage, Rates));
            },
            (name, _, _) =>
            {
                Assert.Equal("local_fixture", name);
                calls++;
                return Task.FromResult("Fixture tool result");
            },
            (frame, _) =>
            {
                frames.Add(frame);
                if (frame.Contains("old partial answer", StringComparison.Ordinal))
                    current = admitted with { Endpoint = "fixture-replacement" };
                return Task.CompletedTask;
            }, 1, 1, 1024, route.RequireCurrent);
        using var first = Reply(toolCall, toolFinish);

        bool success = await loop.RunAsync(first, default);

        Assert.Equal(1, calls);
        Assert.Equal(1, sends);
        Assert.False(success);
        Assert.Single(frames, frame => frame == "data: [DONE]\n\n");
        var terminal = Assert.Single(frames, frame => frame.Contains(McpRouteChangedException.ErrorCode, StringComparison.Ordinal));
        AssertSafeFinalRefusal(JsonNode.Parse(terminal[6..])!);
    }

    private static HttpResponseMessage Reply(params string[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Concat(events.Select(frame => $"data: {frame}\n\n")) + "data: [DONE]\n\n")
    };

    private static void AssertSafeFinalRefusal(JsonNode terminal)
    {
        string message = terminal["error"]!["message"]!.GetValue<string>();
        Assert.Contains("while finalizing", message, StringComparison.Ordinal);
        Assert.Contains("any tool activity before deciding whether to retry", message, StringComparison.Ordinal);
        Assert.DoesNotContain("before the MCP prompt could be sent", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Retry the request.", message, StringComparison.Ordinal);
    }

}
