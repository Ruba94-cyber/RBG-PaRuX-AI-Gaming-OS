using System.Reflection;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaTerminalEventTests
{
    private const string Finish = "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}";
    private const string Usage = "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":9,\"completion_tokens\":2}}";
    private const string Partial = "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n";
    private static readonly MethodInfo Pump = typeof(LocalApiServerService).GetMethod(
        "PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData(Finish + "\n")]
    [InlineData("event: custom\n" + Finish + "\n\n")]
    [InlineData("data:\n" + Finish + "\n\n")]
    public async Task Undispatched_finish_does_not_certify_ollama_success(string tail)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate: false);
        var error = await Assert.ThrowsAsync<IOException>(() => FeedAsync(Partial + tail, translator, ollama: true));
        Assert.Contains("before the model finished", error.Message);
        using var frame = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        Assert.False(frame.RootElement.GetProperty("done").GetBoolean());
    }

    [Theory]
    [InlineData("\n", "")]
    [InlineData("\r\n", "event: custom\r\nevent: message\r\n")]
    public async Task Dispatched_finish_keeps_later_usage_before_natural_eof(string separator, string prefix)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate: true);
        await FeedAsync(Partial + prefix + Finish + separator + separator + Usage + separator + separator,
            translator, ollama: true);
        await translator.WriteDoneAsync(CancellationToken.None);
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var terminal = JsonDocument.Parse(lines[1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(9, terminal.RootElement.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(2, terminal.RootElement.GetProperty("eval_count").GetInt32());
    }

    [Fact]
    public async Task Raw_proxy_behavior_is_unchanged()
    {
        using var output = new MemoryStream();
        await FeedAsync(Partial + Finish + "\n", output, ollama: false);
        Assert.Equal(Partial + Finish + "\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ambiguous_ollama_reason_preserves_text_but_only_real_done_certifies_completion(bool addDone)
    {
        const string data = """data: {"model":"provider-name","choices":[{"delta":{"content":"visible"},"finish_reason":"stop","finish_reason":"length"}]}""";
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate: false);
        string stream = data + "\n\n" + Usage + "\n\n" + (addDone ? "data: [DONE]\n\n" : string.Empty);
        if (addDone)
        {
            await FeedAsync(stream, translator, ollama: true);
            await translator.WriteDoneAsync(CancellationToken.None);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(stream, translator, ollama: true));
            Assert.Contains("before the model finished", failure.Message);
        }

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(addDone ? 2 : 1, lines.Length);
        using var content = JsonDocument.Parse(lines[0]);
        Assert.Equal("local-default", content.RootElement.GetProperty("model").GetString());
        Assert.Equal("visible", content.RootElement.GetProperty("message").GetProperty("content").GetString());
        if (addDone)
        {
            using var terminal = JsonDocument.Parse(lines[1]);
            Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
            Assert.False(terminal.RootElement.TryGetProperty("done_reason", out _));
            Assert.Equal(2, terminal.RootElement.GetProperty("eval_count").GetInt32());
        }
    }

    [Theory]
    [InlineData("data: {\"choices\":[],\"choices\":[{\"finish_reason\":\"stop\"}]}")]
    [InlineData("data: {\"choices\":[{\"delta\":{},\"delta\":{},\"finish_reason\":\"stop\"}]}")]
    [InlineData("data: {\"error\":\"private provider detail\",\"choices\":[{\"finish_reason\":\"stop\"}]}")]
    public async Task Unrelated_duplicate_or_error_frames_still_fail_without_forwarding_provider_data(string data)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate: false);
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(data + "\n\n", translator, ollama: true));
        Assert.Equal("the model reported a streaming error", failure.Message);
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData(false, "error")]
    [InlineData(true, "failed")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "canceled")]
    [InlineData(false, "unsupported")]
    [InlineData(true, "content_filter")]
    public async Task Explicit_provider_failure_cannot_end_as_success_even_after_visible_text(bool generate, string reason)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);
        string terminal = $$"""data: {"choices":[{"delta":{"content":"uncommitted failure text"},"finish_reason":"{{reason}}"}]}""";
        var failure = await Assert.ThrowsAsync<IOException>(() =>
            FeedAsync(Partial + terminal + "\n\n" + "data: [DONE]\n\n", translator, ollama: true));
        Assert.Equal("the model reported a streaming error", failure.Message);
        Assert.True(translator.WroteAnyContent);
        using var partial = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        Assert.False(partial.RootElement.GetProperty("done").GetBoolean());
        Assert.DoesNotContain("uncommitted failure text", partial.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(false, """{"Error":{"message":"private fixture"},"choices":[{"delta":{"content":"unverified"},"finish_reason":"stop"}]}""")]
    [InlineData(true, """{"error":null,"ERROR":"private fixture","choices":[{"delta":{"content":"unverified"},"finish_reason":"stop"}]}""")]
    [InlineData(false, """{"Choices":[{"delta":{"content":"unverified"},"finish_reason":"stop"}]}""")]
    [InlineData(true, """{"choices":[{"delta":{"content":"unverified"},"finish_reason":"stop"}],"Choices":[]}""")]
    [InlineData(true, """{"CHOICES":[],"choices":[{"delta":{"content":"unverified"},"finish_reason":"stop"}]}""")]
    public async Task Case_aliases_in_a_dispatched_envelope_cannot_turn_into_native_success(bool generate, string body)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            FeedAsync(Partial + "data: " + body + "\n\n" + "data: [DONE]\n\n", translator, ollama: true));

        Assert.Equal("the model reported a streaming error", failure.Message);
        using var frame = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        Assert.False(frame.RootElement.GetProperty("done").GetBoolean());
        Assert.DoesNotContain("private fixture", frame.RootElement.GetRawText());
        Assert.DoesNotContain("unverified", frame.RootElement.GetRawText());
    }

    [Fact]
    public async Task Canonical_null_error_and_unrelated_extensions_keep_text_and_native_finish()
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate: false);
        const string body = """{"error":null,"extension":{"Error":"not a root field","Choices":17},"choices":[{"delta":{"content":"visible"},"finish_reason":"stop"}]}""";
        await FeedAsync("data: " + body + "\n\n" + Usage + "\n\n", translator, ollama: true);
        await translator.WriteDoneAsync(CancellationToken.None);

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("visible", first.RootElement.GetProperty("message").GetProperty("content").GetString());
        using var terminal = JsonDocument.Parse(lines[1]);
        Assert.True(terminal.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", terminal.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(2, terminal.RootElement.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(false, """{"choices":[{"finish_reason":"tool_calls"}]}""")]
    [InlineData(true, """{"choices":[{"finish_reason":"function_call"}]}""")]
    [InlineData(true, """{"choices":[{"delta":{"content":"unrepresentable","tool_calls":[{"index":0,"function":{"name":"clock"}}]},"finish_reason":"stop"}]}""")]
    [InlineData(false, """{"choices":[{"delta":{"content":"unrepresentable","function_call":{"name":"clock"}},"finish_reason":"stop"}]}""")]
    [InlineData(false, """{"choices":[{"delta":{"tool_calls":{}},"finish_reason":"stop"}]}""")]
    [InlineData(true, """{"choices":[{"delta":{"Tool_Calls":[{"index":0}]},"finish_reason":"stop"}]}""")]
    public async Task Native_stream_without_tool_lane_never_synthesizes_success_for_a_tool_reply(bool generate, string body)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);

        var failure = await Assert.ThrowsAsync<IOException>(() =>
            FeedAsync(Partial + "data: " + body + "\n\n" + "data: [DONE]\n\n", translator, ollama: true));

        Assert.Equal("the model reported a streaming error", failure.Message);
        using var partial = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        Assert.False(partial.RootElement.GetProperty("done").GetBoolean());
        Assert.DoesNotContain("unrepresentable", partial.RootElement.GetRawText());
        Assert.DoesNotContain("clock", partial.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(true, "[]")]
    [InlineData(false, "null")]
    public async Task Empty_tool_placeholders_preserve_ordinary_native_finish(bool generate, string calls)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);
        string body = $$"""data: {"choices":[{"delta":{"content":"visible","tool_calls":{{calls}},"function_call":null},"finish_reason":"stop"}]}""";
        await FeedAsync(body + "\n\n" + Usage + "\n\n", translator, ollama: true);
        await translator.WriteDoneAsync(CancellationToken.None);

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var text = JsonDocument.Parse(lines[0]);
        Assert.Equal("visible", (generate ? text.RootElement.GetProperty("response") :
            text.RootElement.GetProperty("message").GetProperty("content")).GetString());
        using var last = JsonDocument.Parse(lines[1]);
        Assert.Equal("stop", last.RootElement.GetProperty("done_reason").GetString());
        Assert.Equal(2, last.RootElement.GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData(false, "{}", false)]
    [InlineData(true, "\"bad\"", true)]
    [InlineData(false, "true", true)]
    [InlineData(true, "[null]", false)]
    [InlineData(false, "[[]]", true)]
    [InlineData(true, "[1]", true)]
    [InlineData(true, """[null,{"delta":{"content":"unselected"},"finish_reason":"stop"}]""", true)]
    public async Task Malformed_selected_choice_does_not_become_a_successful_native_completion(
        bool generate, string choices, bool keepEarlierText)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);
        string payload = $$"""data: {"choices":{{choices}}}""";
        string stream = (keepEarlierText ? Partial : "") + payload + "\n\n" + "data: [DONE]\n\n";

        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(stream, translator, ollama: true));

        Assert.Equal("the model reported a streaming error", failure.Message);
        if (!keepEarlierText)
        {
            Assert.Equal(0, output.Length);
            return;
        }

        using var text = JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray()).TrimEnd());
        var reply = text.RootElement;
        Assert.False(reply.GetProperty("done").GetBoolean());
        Assert.Equal("partial", (generate ? reply.GetProperty("response") :
            reply.GetProperty("message").GetProperty("content")).GetString());
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, """ ,"choices":null """)]
    [InlineData(false, """ ,"choices":[] """)]
    public async Task Non_choice_frames_preserve_native_text_and_finish(bool generate, string optionalChoices)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "local-default", generate);
        string heartbeat = $$"""data: {"object":"metadata"{{optionalChoices}}}""";
        await FeedAsync(Partial + heartbeat + "\n\n" + Finish + "\n\n" + Usage + "\n\n"
            + "data: [DONE]\n\n", translator, ollama: true);
        await translator.WriteDoneAsync(CancellationToken.None);

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var last = JsonDocument.Parse(lines[1]);
        Assert.True(last.RootElement.GetProperty("done").GetBoolean());
        Assert.Equal("stop", last.RootElement.GetProperty("done_reason").GetString());
        // An explicit null retains the existing conservative accounting policy.
        if (optionalChoices.Contains("null", StringComparison.Ordinal))
            Assert.False(last.RootElement.TryGetProperty("eval_count", out _));
        else
            Assert.Equal(2, last.RootElement.GetProperty("eval_count").GetInt32());
    }

    private static async Task FeedAsync(string data, Stream output, bool ollama)
    {
        using var body = new StringContent(data, Encoding.UTF8, "text/event-stream");
        await (Task)Pump.Invoke(null, new object[] { body, output, "local-default", ollama, CancellationToken.None })!;
    }
}
