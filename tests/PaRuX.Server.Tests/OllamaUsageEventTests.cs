using System.Reflection;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaUsageEventTests
{
    private const string Answer = """data: {"choices":[{"delta":{"content":"first"}}]}""";
    private const string More = """data: {"choices":[{"delta":{"content":"second"}}]}""";
    private const string Thinking = """data: {"choices":[{"delta":{"reasoning_content":"hidden"}}]}""";
    private const string Finish = """data: {"choices":[{"finish_reason":"stop"}]}""";
    private const string Usage = """data: {"choices":[],"usage":{"prompt_tokens":9,"completion_tokens":2}}""";

    [Theory]
    [InlineData(Usage + "\n")]
    [InlineData(Usage)]
    [InlineData("event: accounting\n" + Usage + "\n\n")]
    [InlineData(Usage + "\nevent: accounting\n\n")]
    [InlineData("data\n" + Usage + "\n\n")]
    [InlineData(Usage + "\ndata: {}\n\n")]
    public async Task Undispatched_or_nonmessage_usage_cannot_certify_a_finished_reply(string tail)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + tail);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Theory]
    [InlineData(More + "\n\n", true)]
    [InlineData(Thinking + "\n\n", false)]
    public async Task Independent_later_output_invalidates_the_previously_dispatched_usage(string later, bool visible)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Usage + "\n\n" + later + Finish + "\n\n" + Usage + "\n\n");
        Assert.Equal(visible ? 3 : 2, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        if (visible) Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: false);
    }

    [Theory]
    [InlineData("")]
    [InlineData("event: accounting\nevent: message\n")]
    [InlineData("event: accounting\nevent\n")]
    [InlineData("event: accounting\nevent:\n")]
    public async Task Normal_usage_and_final_event_type_keep_exact_counts(string eventType)
    {
        var frames = await TranslateAsync(Answer + "\n\n" + Finish + "\n\n" + eventType + Usage + "\n\n" + ": harmless\n\n");
        AssertTerminal(frames, haveUsage: true);
    }

    [Fact]
    public async Task Usage_in_the_same_dispatched_event_as_content_remains_supported()
    {
        const string sameFrame = """data: {"choices":[{"delta":{"content":"first"}}],"usage":{"prompt_tokens":9,"completion_tokens":2}}""";
        var frames = await TranslateAsync(sameFrame + "\n\n" + Finish + "\n\n" + "data: [DONE]\n\n");
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage: true);
    }

    [Fact]
    public async Task Final_dispatched_partial_usage_keeps_its_exact_direction_without_inference()
    {
        const string completionOnly = """data: {"choices":[],"usage":{"prompt_tokens":"unknown","completion_tokens":4}}""";
        var frames = await TranslateAsync(Answer + "\n\n" + More + "\n\n" + Finish + "\n\n"
            + completionOnly + "\n\n" + "data: [DONE]\n\n");
        Assert.Equal(3, frames.Length);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("second", frames[1].GetProperty("message").GetProperty("content").GetString());
        JsonElement terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.False(terminal.TryGetProperty("prompt_eval_count", out _));
        Assert.Equal(4, terminal.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(Usage + "\n", false)]
    [InlineData("event: accounting\n" + Usage + "\n\n", false)]
    [InlineData(Usage + "\n\n", true)]
    public async Task Pumped_natural_eof_cannot_upgrade_unframed_usage(string tail, bool haveUsage)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false);
        using var source = new StringContent(Answer + "\n\n" + Finish + "\n\n" + tail, Encoding.UTF8, "text/event-stream");
        MethodInfo pump = typeof(LocalApiServerService).GetMethod("PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)pump.Invoke(null, new object[] { source, translator, "example-model", true, CancellationToken.None })!;
        await translator.WriteDoneAsync(CancellationToken.None);
        var frames = ReadFrames(output);
        Assert.Equal("first", frames[0].GetProperty("message").GetProperty("content").GetString());
        AssertTerminal(frames, haveUsage);
    }

    private static async Task<JsonElement[]> TranslateAsync(string input)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false);
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        // Framing comes from line endings rather than WriteAsync call boundaries.
        for (int start = 0; start < bytes.Length; start += 7)
            await translator.WriteAsync(bytes.AsMemory(start, Math.Min(7, bytes.Length - start)));
        await translator.WriteDoneAsync(CancellationToken.None);
        return ReadFrames(output);
    }

    private static JsonElement[] ReadFrames(MemoryStream output) =>
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => { using var doc = JsonDocument.Parse(line); return doc.RootElement.Clone(); })
            .ToArray();

    private static void AssertTerminal(JsonElement[] frames, bool haveUsage)
    {
        JsonElement terminal = frames[^1];
        Assert.True(terminal.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.GetProperty("done_reason").GetString());
        Assert.Equal(haveUsage, terminal.TryGetProperty("prompt_eval_count", out JsonElement prompt));
        Assert.Equal(haveUsage, terminal.TryGetProperty("eval_count", out JsonElement completion));
        if (haveUsage)
        {
            Assert.Equal(9, prompt.GetInt32());
            Assert.Equal(2, completion.GetInt32());
        }
    }
}
