using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaStreamAssistantDeltaTests
{
    private static readonly MethodInfo Pump = typeof(LocalApiServerService).GetMethod(
        "PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(false, """{"delta":{"role":"user","content":"unexpected role"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"role":"tool","content":"unexpected role"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"role":3,"content":"unexpected role"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"role":"assistant","content":12},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"content":["unexpected shape"]},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"content":{"text":"unexpected shape"}},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":"unexpected shape","finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":[],"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"role":"assistant","role":"assistant","content":"same role twice"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"content":"first","content":"second"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"Role":"user","content":"unexpected role"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"content":"value","Content":null},"finish_reason":"stop"}""")]
    [InlineData(false, """{"Delta":{"role":"user","content":"unexpected container"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"delta":{"content":"partial","refusal":"provider-only explanation"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"content":"","audio":{"data":"AA=="}},"finish_reason":"stop"}""")]
    [InlineData(false, """{"delta":{"content":"partial","Refusal":null},"finish_reason":"stop"}""")]
    [InlineData(false, """{"text":"legacy output","finish_reason":"stop"}""")]
    [InlineData(true, """{"text":"legacy extra output","delta":{"content":"visible"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"message":{"role":"assistant","content":"buffered output"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"message":{"role":"assistant","content":"buffered extra output"},"delta":{"content":"visible"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"text":123,"delta":{"content":"visible"},"finish_reason":"stop"}""")]
    [InlineData(true, """{"Text":null,"delta":{"content":"visible"},"finish_reason":"stop"}""")]
    [InlineData(false, """{"Message":null,"delta":{"content":"visible"},"finish_reason":"stop"}""")]
    public async Task Malformed_selected_delta_cannot_become_visible_or_certify_a_native_completion(bool generate, string choice)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate);
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(Event(choice) + "data: [DONE]\n\n", translator));
        Assert.Equal("the model reported a streaming error", failure.Message);
        Assert.Equal(0, output.Length);
        Assert.False(translator.WroteAnyContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejection_after_valid_text_preserves_only_the_earlier_dispatched_text(bool generate)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate);
        string previous = Event("""{"delta":{"role":"assistant","content":"caffè"} }""");
        string invalid = Event("""{"delta":{"role":"system","content":"unexpected role"},"finish_reason":"stop"}""");
        await Assert.ThrowsAsync<IOException>(() => FeedAsync(previous + invalid + "data: [DONE]\n\n", translator));
        using var frame = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        Assert.False(frame.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("caffè", generate ? frame.RootElement.GetProperty("response").GetString()
            : frame.RootElement.GetProperty("message").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_null_empty_and_omitted_delta_preserve_visible_text_and_terminal_usage(bool generate)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate, includeThinking: true);
        string events = Event("""{"delta":{"role":"assistant"}}""")
            + Event("""{"delta":{"content":null,"role":null,"refusal":"","audio":null}}""")
            + Event("""{"delta":{"content":"","provider_extra":"ignored"}}""")
            + Event("""{"delta":null,"text":"","message":null}""")
            + Event("""{"delta":{}}""")
            + Event("""{"delta":{"content":"caffè","reasoning_content":"ragionamento","provider_extra":{"label":"inert"}}}""")
            + Event("""{"finish_reason":"stop"}""")
            + """data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":3}}""" + "\n\ndata: [DONE]\n\n";
        await FeedAsync(events, translator);
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        using var second = JsonDocument.Parse(lines[1]);
        using var last = JsonDocument.Parse(lines[2]);
        var thinking = generate ? first.RootElement : first.RootElement.GetProperty("message");
        Assert.Equal("ragionamento", thinking.GetProperty("thinking").GetString());
        Assert.Equal("caffè", generate ? second.RootElement.GetProperty("response").GetString()
            : second.RootElement.GetProperty("message").GetProperty("content").GetString());
        Assert.True(last.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", last.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(12, last.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(3, last.RootElement.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Mixed_provider_delta_keeps_the_native_thinking_to_answer_transition(bool generate, bool includeThinking)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate, includeThinking,
            includeLogprobs: true, requestedTopLogprobs: null);
        string events = Event("""{"delta":{"reasoning_content":"start"}}""")
            + Event("""{"delta":{"content":"first","reasoning_content":"end"},"logprobs":{"content":[{"token":"first","logprob":-0.1}]}}""")
            + Event("""{"delta":{"content":" second"},"logprobs":{"content":[{"token":" second","logprob":-0.2}]},"finish_reason":"stop"}""")
            + "data: [DONE]\n\n";
        await FeedAsync(events, translator);
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(includeThinking ? 5 : 3, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        if (includeThinking)
        {
            using var lastThinking = JsonDocument.Parse(lines[1]);
            Assert.Equal("start", NativeText(first.RootElement).GetProperty("thinking").GetString());
            Assert.Equal("end", NativeText(lastThinking.RootElement).GetProperty("thinking").GetString());
            Assert.False(lastThinking.RootElement.TryGetProperty("logprobs", out _));
            Assert.Equal(string.Empty, NativeText(lastThinking.RootElement).GetProperty(generate ? "response" : "content").GetString());
        }

        using var firstAnswer = JsonDocument.Parse(lines[includeThinking ? 2 : 0]);
        Assert.Equal("first", NativeText(firstAnswer.RootElement).GetProperty(generate ? "response" : "content").GetString());
        Assert.False(NativeText(firstAnswer.RootElement).TryGetProperty("thinking", out _));
        Assert.Equal("first", firstAnswer.RootElement.GetProperty("logprobs")[0].GetProperty("token").GetString());
        using var lastAnswer = JsonDocument.Parse(lines[^2]);
        Assert.Equal(" second", NativeText(lastAnswer.RootElement).GetProperty(generate ? "response" : "content").GetString());
        using var terminal = JsonDocument.Parse(lines[^1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());

        JsonElement NativeText(JsonElement frame) => generate ? frame : frame.GetProperty("message");
    }

    [Theory]
    [InlineData(false, """{"reasoning_content":"first","reasoning":"other"}""")]
    [InlineData(true, """{"thinking":"first","reasoning_content":"other"}""")]
    [InlineData(false, """{"reasoning_content":42,"reasoning":"plausible"}""")]
    [InlineData(true, """{"Reasoning_content":"wrong case","thinking":"plausible"}""")]
    public async Task Requested_ambiguous_thinking_refuses_the_entire_event_but_opt_out_keeps_the_answer(
        bool generate, string reasoning)
    {
        string events = Event("{\"delta\":{\"content\":\"answer\"," + reasoning[1..] + ",\"finish_reason\":\"stop\"}")
            + "data: [DONE]\n\n";
        using var rejected = new MemoryStream();
        using var strict = new OllamaStreamTranslator(rejected, "example-model", generate, includeThinking: true);
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(events, strict));
        Assert.Equal("the model reported a streaming error", failure.Message);
        Assert.Equal(0, rejected.Length);

        using var accepted = new MemoryStream();
        using var optOut = new OllamaStreamTranslator(accepted, "example-model", generate, includeThinking: false);
        await FeedAsync(events, optOut);
        await optOut.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(accepted.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var answer = JsonDocument.Parse(lines[0]);
        var native = generate ? answer.RootElement : answer.RootElement.GetProperty("message");
        Assert.Equal("answer", native.GetProperty(generate ? "response" : "content").GetString());
        Assert.False(native.TryGetProperty("thinking", out _));
        using var terminal = JsonDocument.Parse(lines[1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Equal_requested_thinking_aliases_emit_one_fragment(bool generate)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", generate, includeThinking: true);
        await FeedAsync(Event("""{"delta":{"reasoning_content":"same","reasoning":"same","thinking":null},"finish_reason":"stop"}""")
            + "data: [DONE]\n\n", translator);
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var frame = JsonDocument.Parse(lines[0]);
        var native = generate ? frame.RootElement : frame.RootElement.GetProperty("message");
        Assert.Equal("same", native.GetProperty("thinking").GetString());
    }

    private static string Event(string choice) => "data: {\"choices\":[" + choice + "]}\n\n";

    private static async Task FeedAsync(string data, OllamaStreamTranslator destination)
    {
        using var body = new StringContent(data, Encoding.UTF8, "text/event-stream");
        await (Task)Pump.Invoke(null, new object[] { body, destination, "example-model", true, CancellationToken.None })!;
    }
}
