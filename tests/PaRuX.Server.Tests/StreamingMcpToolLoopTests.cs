using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using PaRuX.Server;
using Microsoft.Extensions.Logging;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The default chat path advertises MCP tools, which used to force the whole tool loop to run
/// non-streaming and deliver the answer as one chunk. These tests drive the streaming loop against
/// a real loopback HTTP server that emits SSE deltas with delays, like llama-server does.
/// </summary>
public sealed class StreamingMcpToolLoopTests : IAsyncLifetime
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private sealed record Step(int DelayMs, string Line);

    private WebApplication _app = null!;
    private string _endpoint = string.Empty;
    private readonly List<JsonObject> _requests = new();
    private readonly List<Func<Step[]>> _turns = new();
    private readonly List<long> _upstreamFinishedAt = new();
    private TaskCompletionSource _upstreamAborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<HttpContext, Task>? _turnOverride;

    public async Task InitializeAsync()
    {
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; }
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:" + port);
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            JsonObject body = (JsonObject)JsonNode.Parse(await reader.ReadToEndAsync())!;
            int turn;
            lock (_requests) { _requests.Add(body); turn = _requests.Count - 1; }
            ctx.Response.ContentType = "text/event-stream";
            ctx.RequestAborted.Register(() => _upstreamAborted.TrySetResult());
            if (_turnOverride != null) { await _turnOverride(ctx); return; }
            foreach (Step step in _turns[turn]())
            {
                if (step.DelayMs > 0) await Task.Delay(step.DelayMs, ctx.RequestAborted);
                await ctx.Response.WriteAsync(step.Line + "\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            lock (_upstreamFinishedAt) _upstreamFinishedAt.Add(Stopwatch.GetTimestamp());
        });
        await _app.StartAsync();
        _endpoint = "http://127.0.0.1:" + port;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private static string Delta(string content) =>
        "data: " + new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = content } }) }.ToJsonString();

    private static string Reasoning(string text) =>
        "data: " + new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["reasoning_content"] = text } }) }.ToJsonString();

    private static string Finish(string reason, bool includeUsage = true)
    {
        var frame = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject(), ["finish_reason"] = reason })
        };
        if (includeUsage) frame["usage"] = new JsonObject { ["completion_tokens"] = 7 };
        return "data: " + frame.ToJsonString();
    }

    private static string ToolDelta(int index, string? id, string? name, string? args)
    {
        var fn = new JsonObject();
        if (name != null) fn["name"] = name;
        if (args != null) fn["arguments"] = args;
        var call = new JsonObject { ["index"] = index, ["function"] = fn };
        if (id != null) { call["id"] = id; call["type"] = "function"; }
        return "data: " + new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["tool_calls"] = new JsonArray(call) } })
        }.ToJsonString();
    }

    private sealed record Frame(string Text, long At);

    private sealed class Harness
    {
        public List<Frame> Frames { get; } = new();
        public List<(string Name, string Args)> ToolInvocations { get; } = new();
        public StreamingMcpToolLoop Loop = null!;
    }

    private Harness NewHarness(
        Func<string, string, Task<string>>? tool = null, int maxPerRound = 4, int maxPerTurn = 8,
        StreamingMcpToolLoop.OpenRound? open = null)
    {
        var h = new Harness();
        var payload = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }) };
        h.Loop = new StreamingMcpToolLoop(
            payload,
            new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "lookup" } }),
            open: open ?? ((body, ct) =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _endpoint + "/v1/chat/completions")
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
                };
                return Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }),
            invokeTool: async (name, args, ct) =>
            {
                lock (h.ToolInvocations) h.ToolInvocations.Add((name, args));
                return tool != null ? await tool(name, args) : "result-for-" + name;
            },
            writeFrame: (frame, ct) =>
            {
                lock (h.Frames) h.Frames.Add(new Frame(frame, Stopwatch.GetTimestamp()));
                return Task.CompletedTask;
            },
            maxPerRound, maxPerTurn, 16_000);
        return h;
    }

    private static async Task RunAsync(Harness h, CancellationToken ct = default)
    {
        HttpResponseMessage? first = await h.Loop.OpenFirstAsync(ct);
        Assert.NotNull(first);
        await h.Loop.RunAsync(first!, ct);
    }

    private static IEnumerable<JsonNode> Payloads(Harness h) => h.Frames
        .Select(f => f.Text.Trim())
        .Where(t => t.StartsWith("data: {", StringComparison.Ordinal))
        .Select(t => JsonNode.Parse(t[6..])!);

    private static string Text(Harness h) => string.Concat(Payloads(h)
        .Select(p => p["choices"] is JsonArray { Count: > 0 } choices
            ? choices[0]?["delta"]?["content"]?.GetValue<string>() : null));

    [Fact]
    public async Task First_chunk_reaches_the_client_before_the_upstream_finishes()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Hel")), new Step(400, Delta("lo ")), new Step(400, Delta("world")),
            new Step(0, Finish("stop")), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        Frame firstContent = h.Frames.First(f => f.Text.Contains("Hel"));
        long upstreamDone = _upstreamFinishedAt.Single();
        double leadMs = Stopwatch.GetElapsedTime(firstContent.At, upstreamDone).TotalMilliseconds;
        Assert.True(leadMs > 500, $"First delta must precede the end of the upstream turn by the stream duration; lead was {leadMs:F0} ms.");
        Assert.Equal("Hello world", Text(h));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
        Assert.Single(h.Frames, f => f.Text.Contains("[DONE]"));
        Assert.Empty(h.ToolInvocations);
    }

    [Fact]
    public async Task Reasoning_usage_and_finish_reason_are_forwarded_when_there_are_no_tool_calls()
    {
        _turns.Add(() => new[] { new Step(0, Reasoning("thinking")), new Step(0, Delta("ok")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Contains(h.Frames, f => f.Text.Contains("\"reasoning_content\":\"thinking\""));
        Assert.Contains(h.Frames, f => f.Text.Contains("\"finish_reason\":\"stop\""));
        JsonNode usage = Assert.Single(Payloads(h).Where(p => p["usage"] != null));
        Assert.Equal(7, usage["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Contains("completion_tokens", h.Frames[^2].Text);
    }

    private static string Usage(int? prompt, int? completion)
    {
        var usage = new JsonObject();
        if (prompt is int p) usage["prompt_tokens"] = p;
        if (completion is int c) usage["completion_tokens"] = c;
        return "data: " + new JsonObject { ["choices"] = new JsonArray(), ["usage"] = usage }.ToJsonString();
    }

    private static string Timings(int prompt, int cached, int completion) =>
        "data: " + new JsonObject
        {
            ["choices"] = new JsonArray(),
            ["timings"] = new JsonObject { ["prompt_n"] = prompt, ["cache_n"] = cached,
                ["predicted_n"] = completion, ["predicted_per_second"] = 20.0 }
        }.ToJsonString();

    [Fact]
    public async Task Tool_reply_reports_cumulative_provider_usage_once_not_per_round()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, Usage(100, 8)),
            new Step(0, Timings(50, 40, 6)), // later timings disagree; explicit usage wins
            new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Timings(70, 50, 11)), new Step(0, Usage(120, 12)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode final = Assert.Single(Payloads(h).Where(p => p["usage"] != null));
        Assert.Equal(220, final["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(20, final["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(240, final["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(90, final["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Null(final["timings"]!["predicted_per_second"]);
        Assert.Single(Payloads(h).Where(p => p["timings"] != null));
        Assert.Contains("total_tokens", h.Frames[^2].Text);
        Assert.Equal("Result.", Text(h));
    }

    [Theory]
    [InlineData("{\"prompt_tokens\":8,\"completion_tokens\":3,\"total_tokens\":12}")]
    [InlineData("{\"prompt_tokens\":9}")]
    [InlineData("{\"completion_tokens\":-1}")]
    [InlineData("{\"prompt_tokens\":8,\"prompt_tokens\":8}")]
    public async Task Conflicting_explicit_usage_is_not_replaced_by_timing_counts(string secondUsage)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(8, 3)),
            new Step(0, "data: {\"choices\":[],\"usage\":" + secondUsage + "}"),
            new Step(0, Timings(5, 3, 3)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Equal("Result.", Text(h));
        Assert.DoesNotContain(Payloads(h), p => p["usage"] is not null);
        var frame = Assert.Single(Payloads(h), p => p["timings"] is not null);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Null(frame["timings"]!["cache_n"]);
        Assert.Empty(h.ToolInvocations);
    }

    [Fact]
    public async Task Coherent_repeated_and_complementary_reports_are_counted_once()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"total_tokens\":11}}"),
            new Step(0, Usage(8, null)), new Step(0, Usage(null, 3)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        var frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(8, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(11, frame["usage"]!["total_tokens"]!.GetValue<int>());
    }

    [Fact]
    public async Task Declared_total_does_not_derive_or_borrow_a_missing_count()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"total_tokens\":11}}"),
            new Step(0, Timings(5, 3, 4)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        var frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(8, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Null(frame["usage"]!["completion_tokens"]);
        Assert.Null(frame["usage"]!["total_tokens"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Partial_Mcp_usage_without_total_does_not_borrow_timing_counts(bool promptOnly)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(promptOnly ? 8 : null, promptOnly ? null : 3)),
            new Step(0, Timings(5, 3, 4)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        var frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(promptOnly ? 8 : (int?)null, frame["usage"]!["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(promptOnly ? (int?)null : 3, frame["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Null(frame["usage"]!["total_tokens"]);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Equal("Result.", Text(h));
    }

    [Fact]
    public async Task Contradictory_Mcp_round_cache_timings_do_not_replace_an_earlier_count()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, Usage(100, 8)),
            new Step(0, Timings(50, 40, 6)), new Step(0, Timings(60, 30, 6)),
            new Step(0, Timings(60, 30, 6)), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(120, 12)), new Step(0, Timings(70, 50, 11)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        var frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(220, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(20, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(240, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Null(frame["timings"]);
        Assert.Single(h.ToolInvocations);
        Assert.Equal("Result.", Text(h));
    }

    [Fact]
    public async Task Missing_round_count_is_not_reported_as_a_complete_total()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(120, 12)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        JsonNode final = Assert.Single(Payloads(h).Where(p => p["usage"] != null));
        Assert.Null(final["usage"]!["prompt_tokens"]);
        Assert.Null(final["usage"]!["total_tokens"]);
        Assert.Equal(19, final["usage"]!["completion_tokens"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(int.MaxValue, 0, true)]
    [InlineData(int.MaxValue, 1, false)]
    [InlineData(int.MaxValue - 10, 0, true)]
    public async Task Cumulative_usage_does_not_wrap_or_hide_independent_counts(
        int firstPrompt, int secondPrompt, bool promptFits)
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "observed", "lookup", "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, Usage(firstPrompt, 8)),
            new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(secondPrompt, 12)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        JsonNode usage = frame["usage"]!;
        Assert.Equal(promptFits ? firstPrompt + secondPrompt : (int?)null,
            usage["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(20, usage["completion_tokens"]!.GetValue<int>());
        Assert.Null(usage["total_tokens"]);
        Assert.Null(frame["timings"]);
        Assert.Single(h.ToolInvocations);
        Assert.Equal("Result.", Text(h));
        Assert.Single(h.Frames, f => f.Text.Trim() == "data: [DONE]");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task Explicit_cache_bound_to_same_frame_prompt_uses_existing_cache_field(int cached)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, UsageWithCache(10, cached)),
            new Step(0, "data: {\"choices\":[],\"timings\":{\"predicted_per_second\":20}}"),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(10, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(cached, frame["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData("""{"prompt_tokens_details":{"cached_tokens":4}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":-1}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":null}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":1.5}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":"4"}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":15}}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":[]}""", 4)]
    [InlineData("""{"prompt_tokens":10,"prompt_tokens_details":{"cached_tokens":4}}""", 3)]
    public async Task Unbound_malformed_or_conflicting_explicit_cache_does_not_replace_valid_metrics(
        string extraUsage, int timingCache)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(10, 3)),
            new Step(0, "data: {\"choices\":[],\"usage\":" + extraUsage + "}"),
            new Step(0, Timings(10 - timingCache, timingCache, 3)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(13, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Null(frame["timings"]!["cache_n"]);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData(null, false, 0, 0)]
    [InlineData(null, false, 4, 4)]
    [InlineData(null, false, 11, null)]
    [InlineData(4, false, 4, 4)]
    [InlineData(4, false, 3, null)]
    [InlineData(4, true, 3, null)]
    public async Task Standalone_timing_cache_contributes_or_conflicts_without_other_timing_fields(
        int? firstCache, bool firstIsTiming, int standaloneCache, int? expected)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, firstCache is int count && !firstIsTiming ? UsageWithCache(10, count) : Usage(10, 3)),
            new Step(0, firstCache is int measured && firstIsTiming ? Timings(10 - measured, measured, 3)
                : "data: {\"choices\":[],\"timings\":{\"predicted_per_second\":20}}"),
            new Step(0, "data: {\"choices\":[],\"timings\":{\"cache_n\":" + standaloneCache + "}}"),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(13, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(expected, frame["timings"]!["cache_n"]?.GetValue<int>());
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public async Task Malformed_timing_cache_does_not_fall_back_to_explicit_cache(string timingCache)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, UsageWithCache(10, 4)),
            new Step(0, "data: {\"choices\":[],\"timings\":{\"cache_n\":" + timingCache
                + ",\"predicted_per_second\":20}}"),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(13, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Null(frame["timings"]!["cache_n"]);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData(4, false, 5)]
    [InlineData(0, false, 1)]
    [InlineData(null, false, null)]
    [InlineData(15, false, null)]
    [InlineData(15, true, null)]
    public async Task Cumulative_cache_requires_exact_evidence_bounded_to_each_round(
        int? firstCache, bool firstIsTiming, int? expected)
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{}")), new Step(0, Finish("tool_calls")),
            new Step(0, firstCache is int count && !firstIsTiming ? UsageWithCache(10, count) : Usage(10, 3)),
            new Step(0, firstIsTiming && firstCache is int measured ? Timings(0, measured, 3) : Usage(10, 3)),
            new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, UsageWithCache(100, 1)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(110, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(6, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(116, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Equal(expected, frame["timings"]?["cache_n"]?.GetValue<int>());
        Assert.Null(frame["timings"]?["predicted_per_second"]);
        Assert.Single(h.ToolInvocations); // In-memory fake, not a real tool.
    }

    [Theory]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":2}}""", true, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":0}}""", true, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":null}}""", true, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":4}}""", false, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":-1}}""", false, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":"2"}}""", false, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"Reasoning_Tokens":2}}""", false, null)]
    [InlineData("""{"completion_tokens":3,"Completion_Tokens_Details":{"reasoning_tokens":2}}""", false, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":[]}""", false, null)]
    [InlineData("""{"completion_tokens_details":{"reasoning_tokens":2}}""", false, null)]
    [InlineData("""{"completion_tokens_details":{"reasoning_tokens":0}}""", true, null)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":2}}""", true, 2)]
    [InlineData("""{"completion_tokens":3,"completion_tokens_details":{"reasoning_tokens":2}}""", false, 1)]
    public async Task Mcp_output_total_requires_coherent_provider_reasoning_in_each_round(
        string earlyUsage, bool completeOutput, int? laterReasoning)
    {
        string laterUsage = UsageWithCache(10, 4);
        if (laterReasoning is int count)
        {
            JsonNode later = JsonNode.Parse(laterUsage[6..])!;
            later["usage"]!["completion_tokens_details"] = new JsonObject { ["reasoning_tokens"] = count };
            laterUsage = "data: " + later.ToJsonString();
        }
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "observed", "lookup", "{}")),
            new Step(0, Finish("tool_calls")),
            new Step(0, "data: {\"choices\":[],\"usage\":" + earlyUsage + "}"),
            new Step(0, laterUsage), // A later total cannot bind an earlier positive subset.
            new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, UsageWithCache(100, 1)), new Step(0, "data: [DONE]")
        });
        int nextRound = 0;
        Harness h = NewHarness(open: (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(string.Concat(_turns[nextRound++]().Select(step => step.Line + "\n\n")))
        }));
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(110, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(completeOutput ? 6 : (int?)null, frame["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Equal(completeOutput ? 116 : (int?)null, frame["usage"]!["total_tokens"]?.GetValue<int>());
        Assert.Equal(5, frame["timings"]!["cache_n"]!.GetValue<int>());
        Assert.Equal(2, nextRound);
        Assert.Single(h.ToolInvocations); // In-memory fake, not a real tool.
        Assert.Equal("Result.", Text(h));
    }

    private static string UsageWithCache(int prompt, int cached) =>
        "data: " + new JsonObject
        {
            ["choices"] = new JsonArray(),
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = prompt, ["completion_tokens"] = 3,
                ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = cached }
            }
        }.ToJsonString();

    [Theory]
    [InlineData(6, 4, 3, 10, 3, 4)]
    [InlineData(7, 4, 3, null, 3, null)]
    [InlineData(6, 4, 5, 10, null, 4)]
    [InlineData(7, 4, 5, null, null, null)]
    [InlineData(7, 3, 3, null, 3, null)] // Same total, conflicting cache decomposition.
    public async Task Timing_only_repetitions_preserve_only_exact_directions(
        int secondFresh, int secondCache, int secondCompletion, int? prompt, int? completion, int? cache)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop", includeUsage: false)),
            new Step(0, Timings(6, 4, 3)), new Step(0, Timings(secondFresh, secondCache, secondCompletion)),
            new Step(0, Timings(secondFresh, secondCache, secondCompletion)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["timings"] is not null);
        Assert.Equal(prompt, frame["usage"]?["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(completion, frame["usage"]?["completion_tokens"]?.GetValue<int>());
        Assert.Equal(prompt + completion, frame["usage"]?["total_tokens"]?.GetValue<int>());
        Assert.Equal(cache, frame["timings"]!["cache_n"]?.GetValue<int>());
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData("""{"cache_n":-1}""", null, 3, null)]
    [InlineData("""{"cache_n":"4"}""", null, 3, null)]
    [InlineData("""{"cache_n":0}""", 6, 3, 0)]
    [InlineData("""{"cache_n":4}""", null, 3, null)]
    [InlineData("""{"prompt_n":2147483647,"cache_n":1}""", null, 3, null)]
    [InlineData("""{"prompt_n":-1}""", null, 3, null)]
    [InlineData("""{"predicted_n":-1}""", 6, null, null)]
    public async Task Invalid_or_unbound_timing_count_does_not_replace_other_exact_evidence(
        string secondTimings, int? prompt, int? completion, int? cache)
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop", includeUsage: false)),
            new Step(0, """data: {"choices":[],"timings":{"prompt_n":6,"predicted_n":3,"predicted_per_second":20}}"""),
            new Step(0, "data: {\"choices\":[],\"timings\":" + secondTimings + "}"),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["timings"] is not null);
        Assert.Equal(prompt, frame["usage"]?["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(completion, frame["usage"]?["completion_tokens"]?.GetValue<int>());
        Assert.Equal(cache, frame["timings"]!["cache_n"]?.GetValue<int>());
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Fact]
    public async Task Uncertified_timing_counts_do_not_invalidate_exact_explicit_directions()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, UsageWithCache(10, 4)), new Step(0, Timings(6, 4, 3)),
            new Step(0, Timings(12, 3, 8)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(10, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(13, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Null(frame["timings"]!["cache_n"]);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
    }

    [Theory]
    [InlineData(7, 3, null, 6)]
    [InlineData(6, 4, 20, null)]
    public async Task One_uncertified_timing_direction_is_not_summed_across_tool_rounds(
        int firstFresh, int firstCompletion, int? prompt, int? completion)
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{}")), new Step(0, Finish("tool_calls", includeUsage: false)),
            new Step(0, Timings(6, 4, 3)), new Step(0, Timings(firstFresh, 4, firstCompletion)),
            new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop", includeUsage: false)),
            new Step(0, Timings(6, 4, 3)), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(prompt, frame["usage"]!["prompt_tokens"]?.GetValue<int>());
        Assert.Equal(completion, frame["usage"]!["completion_tokens"]?.GetValue<int>());
        Assert.Null(frame["usage"]!["total_tokens"]);
        Assert.Equal(prompt is not null ? 8 : (int?)null, frame["timings"]?["cache_n"]?.GetValue<int>());
        Assert.Single(h.ToolInvocations);
    }

    [Fact]
    public async Task Cached_count_larger_than_explicit_prompt_is_not_shown_as_cache_usage()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Result.")), new Step(0, Finish("stop")),
            new Step(0, Usage(10, 3)), new Step(0, Timings(0, 15, 5)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);

        JsonNode frame = Assert.Single(Payloads(h), p => p["usage"] is not null);
        Assert.Equal(10, frame["usage"]!["prompt_tokens"]!.GetValue<int>());
        Assert.Equal(3, frame["usage"]!["completion_tokens"]!.GetValue<int>());
        Assert.Equal(13, frame["usage"]!["total_tokens"]!.GetValue<int>());
        Assert.Null(frame["timings"]!["cache_n"]);
        Assert.Equal(20.0, frame["timings"]!["predicted_per_second"]!.GetValue<double>());
        Assert.Empty(h.ToolInvocations);
        Assert.Equal("Result.", Text(h));
        Assert.Single(h.Frames, f => f.Text.Trim() == "data: [DONE]");
    }

    [Fact]
    public async Task One_tool_round_streams_both_turns_and_feeds_the_result_back()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("Checking. ")),
            new Step(50, ToolDelta(0, "call_a", "lookup", "{\"q\":")),
            new Step(50, ToolDelta(0, null, null, "\"x\"}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("It is ")), new Step(100, Delta("42.")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Equal(("lookup", "{\"q\":\"x\"}"), Assert.Single(h.ToolInvocations));
        Assert.Equal("Checking. It is 42.", Text(h));
        Assert.DoesNotContain(h.Frames, f => f.Text.Contains("tool_calls\":[{\"index"));
        Assert.Single(h.Frames, f => f.Text.Contains("\"finish_reason\""));   // only the final turn's
        Assert.Contains(h.Frames, f => f.Text.Contains("\"finish_reason\":\"stop\""));
        Assert.Single(h.Frames, f => f.Text.Contains("[DONE]"));

        JsonArray secondMessages = _requests[1]["messages"]!.AsArray();
        JsonObject assistant = secondMessages[1]!.AsObject();
        Assert.Equal("assistant", assistant["role"]!.GetValue<string>());
        Assert.Equal("call_a", assistant["tool_calls"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("{\"q\":\"x\"}", assistant["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>());
        JsonObject toolMessage = secondMessages[2]!.AsObject();
        Assert.Equal("tool", toolMessage["role"]!.GetValue<string>());
        Assert.Equal("call_a", toolMessage["tool_call_id"]!.GetValue<string>());
        Assert.Equal("result-for-lookup", toolMessage["content"]!.GetValue<string>());
        Assert.True(_requests[1]["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Two_tool_rounds_with_parallel_calls_execute_in_order_and_stream_the_final_answer()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "c0", "lookup", "{}")), new Step(0, ToolDelta(1, "c1", "lookup", "{\"n\":1}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, ToolDelta(0, "c2", "lookup", "{\"n\":2}")), new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]") });
        _turns.Add(() => new[] { new Step(0, Delta("done")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Equal(3, h.ToolInvocations.Count);
        Assert.Equal(3, _requests.Count);
        Assert.Equal("done", Text(h));
        JsonArray last = _requests[2]["messages"]!.AsArray();
        Assert.Equal(new[] { "user", "assistant", "tool", "tool", "assistant", "tool" },
            last.Select(m => m!["role"]!.GetValue<string>()).ToArray());
        Assert.Equal("c0", last[2]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("c1", last[3]!["tool_call_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Calls_over_the_round_allowance_are_reported_skipped_not_executed()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "a", "lookup", "{\"n\":0}")), new Step(0, ToolDelta(1, "b", "lookup", "{\"n\":1}")),
            new Step(0, ToolDelta(2, "c", "lookup", "{\"n\":2}")), new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("ok")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness(maxPerRound: 2);
        await RunAsync(h);

        Assert.Equal(2, h.ToolInvocations.Count);
        JsonArray messages = _requests[1]["messages"]!.AsArray();
        Assert.Equal("c", messages[4]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("skipped", messages[4]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Tool_rounds_are_bounded_and_the_last_turn_runs_without_tools()
    {
        for (int i = 0; i < StreamingMcpToolLoop.MaxToolRounds; i++)
        {
            int n = i;
            _turns.Add(() => new[] { new Step(0, ToolDelta(0, "id" + n, "lookup", "{\"n\":" + n + "}")), new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]") });
        }
        _turns.Add(() => new[] { new Step(0, Delta("final")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness(maxPerRound: 4, maxPerTurn: 99);
        await RunAsync(h);

        Assert.Equal(StreamingMcpToolLoop.MaxToolRounds + 1, _requests.Count);
        Assert.NotNull(_requests[StreamingMcpToolLoop.MaxToolRounds - 1]["tools"]);
        Assert.Null(_requests[^1]["tools"]);
        Assert.Equal("final", Text(h));
    }

    [Fact]
    public async Task Cancelling_mid_stream_stops_the_upstream_request_and_skips_tool_execution()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Delta("a")), new Step(0, ToolDelta(0, "x", "lookup", "{}")),
            new Step(5000, Delta("never")), new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        using var cts = new CancellationTokenSource();
        Harness h = NewHarness();
        Task run = RunAsync(h, cts.Token);
        while (!h.Frames.Any(f => f.Text.Contains("\"a\""))) await Task.Delay(10);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await _upstreamAborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(h.ToolInvocations);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task Cancelling_during_tool_execution_does_not_start_another_upstream_turn()
    {
        _turns.Add(() => new[] { new Step(0, ToolDelta(0, "x", "lookup", "{}")), new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]") });
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        Harness h = NewHarness(tool: async (_, _) => { started.SetResult(); await Task.Delay(Timeout.Infinite, cts.Token); return ""; });
        Task run = RunAsync(h, cts.Token);
        await started.Task;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task Connection_dropped_mid_stream_surfaces_a_terminal_error_event()
    {
        _turnOverride = async ctx =>
        {
            await ctx.Response.WriteAsync(Delta("par") + "\n\n");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(100);
            ctx.Abort();
        };
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Equal("par", Text(h));
        Assert.Contains(h.Frames, f => f.Text.Contains("\"error\"") && f.Text.Contains("provider_error"));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Stream_that_ends_without_a_finish_marker_is_an_error_not_a_silent_success()
    {
        _turns.Add(() => new[] { new Step(0, Delta("half")) });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Contains(h.Frames, f => f.Text.Contains("closed the stream before the answer was complete"));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Provider_error_event_is_forwarded_and_terminates_the_stream()
    {
        _turns.Add(() => new[] { new Step(0, Delta("x")), new Step(0, "data: {\"error\":{\"message\":\"boom\"}}"), new Step(0, Delta("after")) });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Contains(h.Frames, f => f.Text.Contains("boom"));
        Assert.DoesNotContain(h.Frames, f => f.Text.Contains("after"));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Provider_rejection_on_a_later_turn_is_a_terminal_error_event_with_the_status()
    {
        int call = 0;
        _turnOverride = async ctx =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                await ctx.Response.WriteAsync(ToolDelta(0, "x", "lookup", "{}") + "\n\n" + Finish("tool_calls") + "\n\ndata: [DONE]\n\n");
                return;
            }
            ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsync("slot exploded");
        };
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Contains(h.Frames, f => f.Text.Contains("HTTP 500") && f.Text.Contains("slot exploded"));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Rejected_first_turn_returns_null_so_the_caller_can_fall_back()
    {
        _turnOverride = ctx => { ctx.Response.StatusCode = 400; return Task.CompletedTask; };
        Harness h = NewHarness();
        Assert.Null(await h.Loop.OpenFirstAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_and_invalid_tool_calls_are_never_executed_and_receive_precise_feedback()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "not-offered", "delete_everything", "{}")),
            new Step(0, ToolDelta(1, "broken", "lookup", "{\"query\":")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("I need to retry.")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Empty(h.ToolInvocations);
        JsonArray messages = _requests[1]["messages"]!.AsArray();
        Assert.Equal("not-offered", messages[2]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("broken", messages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("NOT executed", messages[2]!["content"]!.GetValue<string>());
        Assert.Contains("NOT executed", messages[3]!["content"]!.GetValue<string>());
        Assert.Equal("{}", messages[1]!["tool_calls"]![1]!["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("I need to retry.", Text(h));
    }

    [Fact]
    public async Task Mixed_valid_and_invalid_calls_keep_original_ids_and_reply_order()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "bad-first", "lookup", "{\"q\":")),
            new Step(0, ToolDelta(1, "good-second", "lookup", "{\"q\":2}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("Done.")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });

        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Equal(("lookup", "{\"q\":2}"), Assert.Single(h.ToolInvocations));
        JsonArray messages = _requests[1]["messages"]!.AsArray();
        Assert.Equal("bad-first", messages[2]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("NOT executed", messages[2]!["content"]!.GetValue<string>());
        Assert.Equal("good-second", messages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("result-for-lookup", messages[3]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task Oversized_streamed_tool_arguments_are_rejected_before_invocation()
    {
        string oversized = JsonSerializer.Serialize(new { payload = new string('a', McpToolCallAdmission.MaxArgumentsCharacters) });
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "oversized", "lookup", oversized)),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("Size rejected.")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        string response = _requests[1]["messages"]![2]!["content"]!.GetValue<string>();
        Assert.Contains("NOT executed", response);
        Assert.Contains("64 KiB", response);
        Assert.Equal("Size rejected.", Text(h));
    }

    [Fact]
    public async Task Tool_name_streamed_without_bound_causes_failure_before_tool_execution()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "tool-id", new string('a', 129), "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Single(_requests);
        Assert.Contains(h.Frames, f => f.Text.Contains("oversized tool name"));
    }

    [Fact]
    public async Task Oversized_sse_line_never_reaches_the_tool_executor()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "tool-id", "lookup",
                JsonSerializer.Serialize(new { payload = new string('a', 530_000) }))),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Single(_requests);
        Assert.Contains(h.Frames, f => f.Text.Contains("oversized SSE"));
    }

    [Fact]
    public async Task Excessive_tool_call_count_emits_terminal_error_without_invoking_any_tool()
    {
        _turns.Add(() => Enumerable.Range(0, 65)
            .Select(i => new Step(0, ToolDelta(i, "call-" + i, "lookup", "{}")))
            .Concat(new[] { new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]") }).ToArray());
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Contains(h.Frames, f => f.Text.Contains("too many tool calls"));
        Assert.Single(_requests);
    }

    [Fact]
    public async Task Bare_done_after_pending_tool_call_does_not_execute_incomplete_turn()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "incomplete", "lookup", "{}")),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Single(_requests);
        Assert.Contains(h.Frames, f => f.Text.Contains("without a tool_calls finish marker"));
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("length")]
    public async Task Wrong_finish_reason_does_not_execute_pending_tools(string reason)
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "uncommitted", "lookup", "{}")),
            new Step(0, Finish(reason)),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Single(_requests);
        Assert.Contains(h.Frames, f => f.Text.Contains("without a tool_calls finish marker"));
    }

    [Fact]
    public async Task Tool_call_finish_without_any_call_is_not_a_silent_success()
    {
        _turns.Add(() => new[]
        {
            new Step(0, Finish("tool_calls")),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Contains(h.Frames, f => f.Text.Contains("declared tool_calls but sent no tool calls"));
    }

    [Fact]
    public async Task Invalid_negative_tool_call_index_is_refused_before_execution()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(-1, "negative-index", "lookup", "{}")),
            new Step(0, Finish("tool_calls")),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Empty(h.ToolInvocations);
        Assert.Contains(h.Frames, f => f.Text.Contains("without a valid index"));
    }

    [Fact]
    public async Task Streaming_lines_with_CrLf_Cr_and_Lf_remain_compatible()
    {
        _turnOverride = async ctx =>
        {
            string wire = Delta("CRLF") + "\r\n\r\n" +
                Delta("+LF") + "\n\n" +
                Finish("stop") + "\r\r" +
                "data: [DONE]\r\n\r\n";
            await ctx.Response.WriteAsync(wire);
        };
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Equal("CRLF+LF", Text(h));
        Assert.Empty(h.ToolInvocations);
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Large_valid_streaming_line_spanning_multiple_read_buffers_is_preserved()
    {
        string content = new string('L', 20_000);
        _turns.Add(() => new[]
        {
            new Step(0, Delta(content)),
            new Step(0, Finish("stop")),
            new Step(0, "data: [DONE]")
        });
        Harness h = NewHarness();
        await RunAsync(h);
        Assert.Equal(content, Text(h));
        Assert.Empty(h.ToolInvocations);
        Assert.Equal("data: [DONE]\n\n", h.Frames[^1].Text);
    }

    [Fact]
    public async Task Fenced_json_is_normalized_and_repeated_tool_ids_are_made_unique()
    {
        _turns.Add(() => new[]
        {
            new Step(0, ToolDelta(0, "same-id", "lookup", "```json\n{\"q\":1,}\n```")),
            new Step(0, ToolDelta(1, "same-id", "lookup", "{}")),
            new Step(0, Finish("tool_calls")), new Step(0, "data: [DONE]")
        });
        _turns.Add(() => new[] { new Step(0, Delta("OK")), new Step(0, Finish("stop")), new Step(0, "data: [DONE]") });
        Harness h = NewHarness();
        await RunAsync(h);

        Assert.Equal(2, h.ToolInvocations.Count);
        Assert.Equal("{\"q\":1}", h.ToolInvocations[0].Args);
        JsonArray messages = _requests[1]["messages"]!.AsArray();
        string id1 = messages[2]!["tool_call_id"]!.GetValue<string>();
        string id2 = messages[3]!["tool_call_id"]!.GetValue<string>();
        Assert.Equal("same-id", id1);
        Assert.NotEqual(id1, id2);
        Assert.Equal(id2, messages[1]!["tool_calls"]![1]!["id"]!.GetValue<string>());
        Assert.Equal("OK", Text(h));
    }
}

/// <summary>Ordinary SSE compatibility fixtures using one injected stream and no server or tool calls.</summary>
public sealed class StreamingMcpToolLoopTests_OrdinaryEvents
{
    [Theory]
    [InlineData("p>Local formatting notes.</p>")]
    [InlineData(null)]
    public async Task A_literal_prefix_is_released_on_disambiguation_or_successful_stop_tail(string? continuation)
    {
        var output = new List<string>();
        var steps = new List<ReadStep> { new(Delta("<")) };
        if (continuation != null)
        {
            // StreamReader asks for this chunk only after processing the previous SSE lines.
            steps.Add(new ReadStep(Delta(continuation), () => Assert.Empty(TextDeltas(output))));
        }
        steps.Add(new ReadStep(FinishAndDone(), () =>
        {
            // If the ordinary continuation disambiguated the prefix, text must already
            // be visible before the provider even supplies its successful terminal frame.
            if (continuation == null) Assert.Empty(TextDeltas(output));
            else Assert.Equal(new[] { "<", continuation }, TextDeltas(output));
        }));

        await RunOneRoundAsync(steps, output);

        Assert.Equal(continuation == null ? new[] { "<" } : new[] { "<", continuation }, TextDeltas(output));
        Assert.Single(Payloads(output), p => p["choices"] is JsonArray { Count: > 0 } choices
            && choices[0]?["finish_reason"]?.GetValue<string>() == "stop");
        Assert.Equal("data: [DONE]\n\n", output[^1]);
        Assert.Single(output, frame => frame.Trim() == "data: [DONE]");
    }

    [Fact]
    public async Task Single_round_provider_rate_without_token_counts_is_reported_without_inventing_usage()
    {
        var output = new List<string>();
        string rateOnly = Event(new JsonObject
        {
            ["choices"] = new JsonArray(),
            ["timings"] = new JsonObject { ["prompt_per_second"] = 31.5 }
        });

        await RunOneRoundAsync([new(Delta("Local formatting notes.")), new(rateOnly), new(FinishAndDone())], output);

        Assert.Equal(new[] { "Local formatting notes." }, TextDeltas(output));
        JsonNode timingFrame = Assert.Single(Payloads(output), p => p["timings"] != null);
        Assert.Equal(31.5, timingFrame["timings"]!["prompt_per_second"]!.GetValue<double>());
        Assert.Single(timingFrame["timings"]!.AsObject());
        Assert.All(Payloads(output), p => Assert.Null(p["usage"]));
        Assert.Equal("data: [DONE]\n\n", output[^1]);
        Assert.Single(output, frame => frame.Trim() == "data: [DONE]");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"heartbeat\"")]
    [InlineData("{\"usage\":{\"prompt_tokens\":1},\"usage\":{\"prompt_tokens\":2}}")]
    public async Task Uncertifiable_Mcp_data_preserves_text_and_rates_but_omits_counts(string malformed)
    {
        var output = new List<string>();
        string metrics = Event(new JsonObject
        {
            ["choices"] = new JsonArray(),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 8, ["completion_tokens"] = 3 },
            ["timings"] = new JsonObject { ["prompt_n"] = 5, ["cache_n"] = 3, ["prompt_per_second"] = 34.5 }
        });

        await RunOneRoundAsync([new(Delta("before")), new("data: " + malformed + "\n\n"),
            new(Delta("after")), new(metrics), new(FinishAndDone())], output);

        Assert.Equal(new[] { "before", "after" }, TextDeltas(output));
        Assert.All(Payloads(output), frame => Assert.Null(frame["usage"]));
        JsonNode timingFrame = Assert.Single(Payloads(output), frame => frame["timings"] is not null);
        Assert.Equal(34.5, timingFrame["timings"]!["prompt_per_second"]!.GetValue<double>());
        Assert.Single(timingFrame["timings"]!.AsObject());
        Assert.DoesNotContain(output, line => line == "data: " + malformed + "\n\n");
        Assert.Single(output, frame => frame == "data: [DONE]\n\n");
    }

    [Theory]
    [InlineData("data: [DONE]")]
    [InlineData("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":3}}")]
    public async Task Unterminated_Mcp_accounting_tail_does_not_certify_previous_counts(string tail)
    {
        var output = new List<string>();
        string finish = Event(new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject(), ["finish_reason"] = "stop" }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 8, ["completion_tokens"] = 3 }
        });

        await RunOneRoundAsync([new(Delta("completed text")), new(finish), new(tail)], output);

        Assert.Equal(new[] { "completed text" }, TextDeltas(output));
        Assert.All(Payloads(output), frame => Assert.Null(frame["usage"]));
        Assert.Single(output, frame => frame == "data: [DONE]\n\n");
    }

    [Theory]
    [InlineData("data: [DONE]")]
    [InlineData("data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}")]
    public async Task Unterminated_Mcp_marker_cannot_complete_a_round(string tail)
    {
        var output = new List<string>();
        await RunOneRoundAsync([new(Delta("already visible")), new(tail)], output, expectCompleted: false);

        Assert.Equal(new[] { "already visible" }, TextDeltas(output));
        Assert.Contains(Payloads(output), frame => frame["error"] is not null);
        Assert.All(Payloads(output), frame => Assert.Null(frame["usage"]));
    }

    [Fact]
    public async Task Unterminated_Mcp_tool_finish_cannot_commit_a_framed_pending_call()
    {
        var output = new List<string>();
        const string pending = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"one\"," +
            "\"type\":\"function\",\"function\":{\"name\":\"local_lookup\",\"arguments\":\"{}\"}}]}}]}\n\n";
        const string tail = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}";

        await RunOneRoundAsync([new(pending), new(tail)], output, expectCompleted: false);

        Assert.Contains(Payloads(output), frame => frame["error"] is not null);
        Assert.All(Payloads(output), frame => Assert.Null(frame["usage"]));
        Assert.Single(output, frame => frame == "data: [DONE]\n\n");
    }

    private static async Task RunOneRoundAsync(IReadOnlyList<ReadStep> steps, List<string> output,
        bool expectCompleted = true)
    {
        int requests = 0, invocations = 0;
        using var input = new SteppedResponseStream(steps);
        var loop = new StreamingMcpToolLoop(
            new JsonObject { ["messages"] = new JsonArray() },
            new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "local_lookup" } }),
            open: (_, _) =>
            {
                Assert.Equal(1, ++requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(input) });
            },
            invokeTool: (_, _, _) =>
            {
                invocations++;
                throw new InvalidOperationException("The ordinary text fixture must not invoke a tool.");
            },
            writeFrame: (frame, _) => { output.Add(frame); return Task.CompletedTask; },
            maxCallsPerRound: 1, maxCallsPerTurn: 1, maxToolResultCharactersPerTurn: 1000);

        var first = Assert.IsType<HttpResponseMessage>(await loop.OpenFirstAsync(CancellationToken.None));
        Assert.Equal(expectCompleted, await loop.RunAsync(first, CancellationToken.None));
        Assert.Equal(1, requests);
        Assert.Equal(0, invocations);
    }

    private static string Event(JsonObject payload) => "data: " + payload.ToJsonString() + "\n\n";

    private static string Delta(string text) => Event(new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject { ["content"] = text } })
    });

    private static string FinishAndDone() => Event(new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject { ["delta"] = new JsonObject(), ["finish_reason"] = "stop" })
    }) + "data: [DONE]\n\n";

    private static IEnumerable<JsonNode> Payloads(IEnumerable<string> frames) => frames
        .Select(frame => frame.Trim())
        .Where(frame => frame.StartsWith("data: {", StringComparison.Ordinal))
        .Select(frame => JsonNode.Parse(frame[6..])!);

    private static string[] TextDeltas(IEnumerable<string> frames) => Payloads(frames)
        .Select(p => p["choices"] is JsonArray { Count: > 0 } choices
            ? choices[0]?["delta"]?["content"]?.GetValue<string>() : null)
        .OfType<string>().ToArray();

    private sealed record ReadStep(string Data, Action? BeforeRead = null);

    private sealed class SteppedResponseStream(IReadOnlyList<ReadStep> steps) : Stream
    {
        private readonly byte[][] _chunks = steps.Select(step => Encoding.UTF8.GetBytes(step.Data)).ToArray();
        private int _step, _offset;

        private int ReadNext(Span<byte> buffer)
        {
            if (buffer.IsEmpty || _step == _chunks.Length) return 0;
            if (_offset == 0) steps[_step].BeforeRead?.Invoke();
            byte[] chunk = _chunks[_step];
            int count = Math.Min(buffer.Length, chunk.Length - _offset);
            chunk.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset == chunk.Length) { _step++; _offset = 0; }
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadNext(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadNext(buffer.Span));
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
