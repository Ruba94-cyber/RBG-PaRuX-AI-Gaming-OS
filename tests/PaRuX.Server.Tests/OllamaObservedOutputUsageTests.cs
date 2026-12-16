using System.Reflection;
using System.Text;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaObservedOutputUsageTests
{
    private const string Model = "fixture-model";
    private const string Thinking = """{"content":"","reasoning_content":"hidden"}""";
    private const string Visible = """{"content":"hello"}""";
    private const string Empty = """{"content":""}""";
    private const string Tool = """{"content":"","tool_calls":[{"type":"function","function":{"name":"hint","arguments":"{}"}}]}""";
    private const string ToolDelta = """{"tool_calls":[{"index":0,"id":"call_hint","type":"function","function":{"name":"hint","arguments":"{}"}}]}""";

    [Theory]
    [InlineData(false, false, Visible, 0, null)]
    [InlineData(true, false, Visible, 0, null)]
    [InlineData(false, false, Thinking, 0, null)]
    [InlineData(true, false, Thinking, 0, null)]
    [InlineData(false, true, Thinking, 0, null)]
    [InlineData(true, true, Thinking, 0, null)]
    [InlineData(false, false, Empty, 0, 0)]
    [InlineData(true, false, Empty, 0, 0)]
    [InlineData(false, false, Visible, 3, 3)]
    [InlineData(true, false, Visible, null, null)]
    [InlineData(false, false, Tool, 0, null)]
    [InlineData(false, false, Tool, 3, 3)]
    public void Native_buffered_counts_preserve_only_possible_zero_completion_evidence(bool generate,
        bool includeThinking, string message, int? reportedCompletion, int? expectedCompletion)
    {
        string finish = message == Tool ? "tool_calls" : "stop";
        string body = "{\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\",\"message\":" + message
            + "}],\"usage\":" + Usage(reportedCompletion) + "}";
        MethodInfo frame = typeof(OllamaCompatibilityEndpoints).GetMethod("FrameFromOpenAi",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        string translated = Assert.IsType<string>(frame.Invoke(null, [Model, "fixture", body, generate, includeThinking, false, null,
            message == Tool ? new HashSet<string>(StringComparer.Ordinal) { "hint" } : null]));
        using var doc = JsonDocument.Parse(translated);
        var root = doc.RootElement;
        JsonElement response = generate ? root.GetProperty("response") : root.GetProperty("message").GetProperty("content");
        Assert.Equal(message == Visible ? "hello" : "", response.GetString());
        JsonElement thinking = generate ? root : root.GetProperty("message");
        Assert.Equal(includeThinking && message == Thinking, thinking.TryGetProperty("thinking", out _));
        if (message == Tool) Assert.Single(root.GetProperty("message").GetProperty("tool_calls").EnumerateArray());
        AssertTerminal(root, finish, expectedCompletion);
    }

    [Theory]
    [InlineData(false, false, Visible, 0, null)]
    [InlineData(true, false, Visible, 0, null)]
    [InlineData(false, false, Thinking, 0, null)]
    [InlineData(true, false, Thinking, 0, null)]
    [InlineData(true, true, Thinking, 0, null)]
    [InlineData(false, true, Thinking, 0, null)]
    [InlineData(false, false, Empty, 0, 0)]
    [InlineData(true, false, Empty, 0, 0)]
    [InlineData(false, false, Visible, 3, 3)]
    [InlineData(true, false, Visible, null, null)]
    [InlineData(false, false, ToolDelta, 0, null)]
    [InlineData(false, false, ToolDelta, 3, 3)]
    public async Task Native_streamed_counts_keep_possible_zero_only_without_selected_output(bool generate,
        bool includeThinking, string delta, int? reportedCompletion, int? expectedCompletion)
    {
        using var output = new MemoryStream();
        bool tools = delta == ToolDelta;
        using var stream = new OllamaStreamTranslator(output, Model, generate, includeThinking, false, null,
            offeredTools: tools ? new HashSet<string>(StringComparer.Ordinal) { "hint" } : null);
        string finish = tools ? "tool_calls" : "stop";
        string data = "data: {\"id\":\"fixture\",\"choices\":[{\"index\":0,\"delta\":" + delta + "}]}\n\n"
            + "data: {\"id\":\"fixture\",\"choices\":[{\"index\":0,\"finish_reason\":\"" + finish + "\"}]}\n\n"
            + "data: {\"id\":\"fixture\",\"choices\":[],\"usage\":" + Usage(reportedCompletion) + "}\n\n"
            + "data: [DONE]\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(data));
        await stream.WriteDoneAsync(CancellationToken.None);
        var frames = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(delta == Visible || (includeThinking && delta == Thinking) ? 2 : 1, frames.Length);
        if (frames.Length == 2)
        {
            using var first = JsonDocument.Parse(frames[0]);
            var payload = generate ? first.RootElement : first.RootElement.GetProperty("message");
            if (delta == Visible) Assert.Equal("hello", payload.GetProperty(generate ? "response" : "content").GetString());
            if (delta == Thinking) Assert.Equal("hidden", payload.GetProperty("thinking").GetString());
        }
        using var terminal = JsonDocument.Parse(frames[^1]);
        if (tools) Assert.Single(terminal.RootElement.GetProperty("message").GetProperty("tool_calls").EnumerateArray());
        AssertTerminal(terminal.RootElement, finish, expectedCompletion);
    }

    private static string Usage(int? completion) => completion is int n
        ? "{\"prompt_tokens\":7,\"completion_tokens\":" + n + ",\"total_tokens\":" + (n + 7) + "}"
        : "{\"prompt_tokens\":7,\"completion_tokens\":null}";

    private static void AssertTerminal(JsonElement root, string finish, int? completion)
    {
        Assert.True(root.GetProperty("done").GetBoolean());
        Assert.Equal(finish, root.GetProperty("done_reason").GetString());
        Assert.Equal(7, root.GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(completion.HasValue, root.TryGetProperty("eval_count", out var observed));
        if (completion is int expected) Assert.Equal(expected, observed.GetInt32());
    }
}
