using System.Net;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class McpTurnRouteTests : IDisposable
{
    private readonly DirectoryInfo _profile = Directory.CreateTempSubdirectory("parux-mcp-route-");

    public void Dispose() => _profile.Delete(recursive: true);

    private static readonly McpRouteSnapshot Local = new("admitted-local", false, false);

    [Theory]
    [InlineData("unchanged", 1, 2)]
    [InlineData("before-tool-endpoint", 0, 1)]
    [InlineData("after-tool-external-preference", 1, 1)]
    [InlineData("after-tool-lane", 1, 1)]
    public async Task Admitted_turn_only_invokes_tools_and_dispatches_rounds_on_its_exact_route(
        string change, int expectedToolCalls, int expectedSends)
    {
        McpRouteSnapshot current = Local;
        var provider = new OpenAiCompatibleProviderService(_profile.FullName);
        // Real local owner preference, never a probe or an HTTP client.
        provider.Save(new OpenAiCompatibleProviderRequest
        {
            BaseUrl = "http://127.0.0.1:18120",
            UseForChat = false
        });
        var route = new McpTurnRoute(Local, () => current with { ConfiguredChatSelected = provider.IsActiveForChat() });
        var frames = new List<string>();
        var payload = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Read my maintenance note." }) };
        JsonArray tools = [new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "lookup" } }];
        int counts = 0, sends = 0, calls = 0;
        var loop = new StreamingMcpToolLoop(payload, tools,
            (body, ct) =>
            {
                route.RequireCurrent(ct);
                return ChatProxyService.OpenMcpRoundWithinBudgetAsync(body, 4096,
                    (_, token) =>
                    {
                        route.RequireCurrent(token);
                        Assert.Equal(Local.Endpoint, route.Endpoint);
                        counts++;
                        return Task.FromResult<int?>(200);
                    },
                    (candidate, token) =>
                    {
                        route.RequireCurrent(token);
                        Assert.Equal(Local.Endpoint, route.Endpoint);
                        Assert.False(route.UsesExternalProvider);
                        if (++sends == 2)
                            Assert.Equal("Inspected the gasket.", candidate["messages"]!.AsArray()[^1]!["content"]!.GetValue<string>());
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(sends == 1 ? ToolTurn : AnswerTurn)
                        });
                    }, ct, route.IsCurrent);
            },
            (_, _, ct) => route.InvokeToolAsync(() =>
            {
                calls++;
                if (change == "after-tool-external-preference")
                    provider.Save(new OpenAiCompatibleProviderRequest
                    {
                        BaseUrl = "http://127.0.0.1:18120",
                        UseForChat = true
                    });
                if (change == "after-tool-lane") current = current with { UsesExternalProvider = true };
                return Task.FromResult("Inspected the gasket.");
            }, ct),
            (frame, _) => { frames.Add(frame); return Task.CompletedTask; },
            2, 4, 16_000, route.RequireCurrent);

        using HttpResponseMessage? first = await loop.OpenFirstAsync(default);
        Assert.NotNull(first);
        if (change == "before-tool-endpoint") current = current with { Endpoint = "new-local" };
        Assert.Equal(change == "unchanged", await loop.RunAsync(first, default));
        Assert.Equal(expectedToolCalls, calls);
        Assert.Equal(expectedSends, sends);
        Assert.Equal(expectedSends, counts);
        Assert.Single(frames, frame => frame == "data: [DONE]\n\n");
        Assert.Equal("data: [DONE]\n\n", frames[^1]);
        if (change != "unchanged")
        {
            var failure = Assert.Single(frames, frame =>
                frame.Contains(McpRouteChangedException.ErrorCode, StringComparison.Ordinal));
            Assert.Contains("Retry the request.", failure, StringComparison.Ordinal);
            Assert.DoesNotContain("Inspected the gasket.", failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Witnessed_change_during_tool_result_is_not_cleared_by_restoring_the_route()
    {
        McpRouteSnapshot current = Local;
        var route = new McpTurnRoute(Local, () => current);
        await Assert.ThrowsAsync<McpRouteChangedException>(() => route.InvokeToolAsync(() =>
        {
            current = current with { Endpoint = "different-local" };
            return Task.FromResult("Synthetic tool output");
        }, default));
        current = Local;
        Assert.False(route.IsCurrent());
        Assert.Throws<McpRouteChangedException>(() => route.RequireCurrent(default));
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
