using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaRequestDurationTests
{
    private sealed class Clock(long rate, long now) : TimeProvider
    {
        public override long TimestampFrequency => rate;
        public long Now = now;
        public int Reads;
        public override long GetTimestamp() { Reads++; return Now; }
    }

    [Theory]
    [InlineData(true, "stop", true)]
    [InlineData(false, "length", true)]
    [InlineData(true, "length", true)]
    [InlineData(false, "stop", true)]
    [InlineData(false, null, false)]
    [InlineData(true, "unknown", false)]
    public void Buffered_native_reply_includes_observed_elapsed_time_only_for_a_confirmed_terminal(
        bool generate, string? finish, bool expected)
    {
        var clock = new Clock(25_000_000, 170);
        var duration = OllamaRequestDuration.Start(clock);
        clock.Now += 37_147;
        var body = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0, ["finish_reason"] = finish,
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = "test output" }
            }),
            // Upstream wall/load numbers are not the wall time of this native route.
            ["total_duration"] = 337, ["load_duration"] = 18
        };
        var frame = JsonNode.Parse(OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            "parux-test", "observed", body.ToJsonString(), generate, false, false, null, null,
            OllamaStructuredFormat.None, duration: duration))!.AsObject();
        Assert.Equal(expected, frame.ContainsKey("total_duration"));
        if (expected) Assert.Equal(1_485_880L, frame["total_duration"]!.GetValue<long>());
        Assert.False(frame.ContainsKey("load_duration"));
        Assert.False(frame.ContainsKey("eval_count"));
        Assert.Equal("test output", (generate ? frame["response"] : frame["message"]!["content"])!.GetValue<string>());
        Assert.Equal(expected ? 2 : 1, clock.Reads);
    }

    [Fact]
    public void Buffered_cannot_attribute_elapsed_to_an_ambiguous_choice_or_failure()
    {
        var clock = new Clock(1_000, 1);
        var duration = OllamaRequestDuration.Start(clock);
        clock.Now++;
        const string multi = """
            {"choices":[{"index":0,"finish_reason":"stop","message":{"content":"first"}},
                        {"index":1,"finish_reason":"stop","message":{"content":"second"}}]}
            """;
        const string failed = """{"error":{"message":"provider failed"}}""";
        string Render(string body) => OllamaCompatibilityEndpoints.FrameWithStructuredFormat(
            "parux-test", "observed", body, false, false, false, null, null, OllamaStructuredFormat.None,
            duration: duration);
        Assert.DoesNotContain("total_duration", Render(multi));
        Assert.Throws<OllamaCompatibilityEndpoints.OllamaCompatibilityException>(() => Render(failed));
        Assert.Equal(1, clock.Reads);
    }

    [Theory]
    [InlineData(false, true, "stop", true)]
    [InlineData(true, true, "length", true)]
    [InlineData(false, true, "length", true)]
    [InlineData(true, true, "stop", true)]
    [InlineData(false, false, "stop", false)]
    [InlineData(false, true, null, false)]
    [InlineData(false, true, "multi", false)]
    [InlineData(false, true, "conflict", false)]
    [InlineData(false, true, "late-choice", false)]
    public async Task Native_stream_emits_total_once_at_the_exact_terminal_not_deltas(
        bool generate, bool dispatchedDone, string? finish, bool expected)
    {
        var clock = new Clock(1_000_000, -10);
        var timer = OllamaRequestDuration.Start(clock);
        using var output = new MemoryStream();
        var stream = new OllamaStreamTranslator(output, "parux-test", generate, false, false, null,
            requestDuration: timer);
        async Task Emit(string json)
        {
            _ = await stream.WriteSseLineAsync("data: " + json, CancellationToken.None);
            _ = await stream.WriteSseLineAsync("", CancellationToken.None);
        }
        await Emit("""{"id":"test","model":"provider-test","choices":[{"index":0,"delta":{"content":"test output"}}]}""");
        string Stop(string reason) => new JsonObject
        {
            ["id"] = "test", ["model"] = "provider-test",
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["finish_reason"] = reason })
        }.ToJsonString();
        if (finish == "multi")
            await Emit("""{"choices":[{"index":0,"finish_reason":"stop"},{"index":1,"finish_reason":"stop"}]}""");
        else if (finish is "conflict" or "late-choice")
        {
            await Emit(Stop("stop"));
            await Emit(finish == "conflict" ? Stop("length") : Stop("stop"));
        }
        else if (finish != null)
            await Emit(Stop(finish));
        if (dispatchedDone) await Emit("[DONE]");
        Assert.Equal(1, clock.Reads);
        clock.Now += 31_971;
        await stream.WriteDoneAsync(CancellationToken.None);
        var frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.False(frames[0].ContainsKey("total_duration"));
        Assert.True(frames[1]["done"]!.GetValue<bool>());
        Assert.Equal(expected, frames[1].ContainsKey("total_duration"));
        if (expected) Assert.Equal(31_971_000L, frames[1]["total_duration"]!.GetValue<long>());
        Assert.Equal(expected ? 2 : 1, clock.Reads);
    }

    [Fact]
    public async Task Native_error_and_cancel_cannot_publish_or_sample_a_total()
    {
        var clock = new Clock(1_000, 0);
        using var output = new MemoryStream();
        var stream = new OllamaStreamTranslator(output, "test", false, false, false, null,
            requestDuration: OllamaRequestDuration.Start(clock));
        await stream.WriteErrorAsync("synthetic refusal", CancellationToken.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await stream.WriteDoneAsync(new CancellationToken(canceled: true)));
        string data = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("synthetic refusal", data);
        Assert.DoesNotContain("total_duration", data);
        Assert.Equal(1, clock.Reads);
    }

    [Theory]
    [InlineData(0, 100, 200)]
    [InlineData(-1, 100, 200)]
    [InlineData(1000, 100, 100)]
    [InlineData(1000, 100, 99)]
    [InlineData(1, long.MinValue, long.MaxValue)]
    [InlineData(long.MaxValue, 0, 1)]
    public void Invalid_or_subnanosecond_clock_does_not_invent_zero(long rate, long start, long end)
    {
        var clock = new Clock(rate, start);
        var duration = OllamaRequestDuration.Start(clock);
        clock.Now = end;
        Assert.Null(duration.ReadNanoseconds());
    }
}
