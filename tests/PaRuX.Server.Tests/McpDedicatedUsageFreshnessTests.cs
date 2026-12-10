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

    private static string Sse(params string[] data) =>
        string.Concat(data.Select(json => "data: " + json + "\n\n")) + "data: [DONE]\n\n";

    private static string? DeltaField(JsonNode frame, string name) =>
        frame["choices"] is JsonArray { Count: > 0 } choices ? choices[0]?["delta"]?[name]?.GetValue<string>() : null;

    private static async Task<(JsonNode[] Frames, List<(string, string)> Calls)> RunAsync(string[] turns, bool allowFixtureTool = false)
    {
        var output = new List<string>();
        var calls = new List<(string, string)>();
        int round = 0;
        var loop = new StreamingMcpToolLoop(new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "local_fixture" } }),
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(turns[round++], Encoding.UTF8, "text/event-stream")
            }),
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
