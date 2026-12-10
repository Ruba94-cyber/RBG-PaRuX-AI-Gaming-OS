using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaDispatchedTextTests
{
    private const string Visible = """data: {"choices":[{"delta":{"content":"visible"}}]}""";
    private const string Foreign = """data: {"choices":[{"delta":{"content":"not part of the chat","reasoning_content":"not part of thinking"}}]}""";
    private const string Stop = """data: {"choices":[{"finish_reason":"stop","delta":{}}]}""";
    private const string Usage = """data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}""";

    [Fact]
    public async Task Splitting_the_separator_does_not_publish_text_before_dispatch()
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false, includeThinking: true);
        await translator.WriteAsync(Encoding.UTF8.GetBytes(Visible + "\r\n"));
        Assert.False(translator.WroteAnyContent);
        Assert.Equal(0, output.Length);
        await translator.WriteAsync(Encoding.UTF8.GetBytes("\r\n"));
        Assert.True(translator.WroteAnyContent);
        Assert.Single(Frames(output));
    }

    [Theory]
    [InlineData("event: unrelated\n" + Foreign + "\n\n")]
    [InlineData(Foreign + "\nevent: unrelated\n\n")]
    [InlineData("data\n" + Foreign + "\n\n")]
    [InlineData(Foreign + "\ndata: {}\n\n")]
    [InlineData(Foreign + "\n")]
    public async Task Foreign_or_undispatched_output_stays_out_of_the_native_reply(string tail)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false, includeThinking: true);
        using var source = new StringContent(Visible + "\n\n" + Stop + "\n\n" + Usage + "\n\n" + tail,
            Encoding.UTF8, "text/event-stream");
        MethodInfo pump = typeof(LocalApiServerService).GetMethod("PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        await (Task)pump.Invoke(null, new object[] { source, translator, "example-model", true, CancellationToken.None })!;
        await translator.WriteDoneAsync(CancellationToken.None);
        JsonElement[] frames = Frames(output);
        Assert.Equal(2, frames.Length);
        Assert.Equal("visible", frames[0].GetProperty("message").GetProperty("content").GetString());
        Assert.False(frames[0].GetProperty("message").TryGetProperty("thinking", out _));
        Assert.Equal("stop", frames[1].GetProperty("done_reason").GetString());
        Assert.Equal(12, frames[1].GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(3, frames[1].GetProperty("eval_count").GetInt32());
    }

    [Fact]
    public async Task Ignored_custom_logprob_frame_cannot_break_the_real_reply()
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate: false,
            includeThinking: false, includeLogprobs: true, requestedTopLogprobs: null);
        const string valid = """data: {"choices":[{"delta":{"content":"visible"},"logprobs":{"content":[{"token":"visible","logprob":-0.1}]}}]}""";
        await translator.WriteAsync(Encoding.UTF8.GetBytes("event: diagnostic\n" + Foreign + "\n\n" + valid + "\n\n"));
        var onlyFrame = Assert.Single(Frames(output));
        Assert.True(translator.HasLogprobs);
        Assert.Equal("visible", onlyFrame.GetProperty("message").GetProperty("content").GetString());
    }

    private static JsonElement[] Frames(MemoryStream output) => Encoding.UTF8.GetString(output.ToArray())
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }).ToArray();
}
