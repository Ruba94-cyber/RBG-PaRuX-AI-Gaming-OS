using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExLlamaV3LocalInferenceEngineTests
{
    [Fact]
    public void Worker_ready_event_uses_exact_v2_protocol()
    {
        ExLlamaWorkerEvent evt = ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(
            "{\"apiVersion\":2,\"type\":\"ready\"}");

        Assert.Equal(2, evt.ApiVersion);
        Assert.Equal("ready", evt.Type);
    }

    [Fact]
    public void Worker_delta_preserves_unicode_content()
    {
        ExLlamaWorkerEvent evt = ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(
            "{\"apiVersion\":2,\"id\":\"abc\",\"type\":\"delta\",\"content\":\"Ciao 👋\"}");

        Assert.Equal("abc", evt.Id);
        Assert.Equal("Ciao 👋", evt.Content);
    }

    [Fact]
    public void Worker_reasoning_event_preserves_separate_reasoning_content()
    {
        ExLlamaWorkerEvent evt = ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(
            "{\"apiVersion\":2,\"id\":\"abc\",\"type\":\"reasoning\",\"content\":\"Analizzo prima i vincoli…\"}");

        Assert.Equal("abc", evt.Id);
        Assert.Equal("reasoning", evt.Type);
        Assert.Equal("Analizzo prima i vincoli…", evt.Content);
    }

    [Theory]
    [InlineData("{\"apiVersion\":1,\"type\":\"ready\"}")]
    [InlineData("{\"apiVersion\":3,\"type\":\"ready\"}")]
    [InlineData("{\"apiVersion\":1,\"type\":\"delta\"}")]
    [InlineData("{\"apiVersion\":1,\"type\":\"reasoning\"}")]
    [InlineData("not-json")]
    public void Worker_protocol_fails_closed_on_incompatible_events(string line)
    {
        Assert.Throws<InvalidDataException>(() => ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(line));
    }

    [Theory]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":0}""", "abc", 3, 0)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3}""", "abc", 3, 3)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":4}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3}""", "other", 3, null)]
    [InlineData(""","promptTokens":41,"generatedTokens":3""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":"3"}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":false}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3.0}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3,"completionTokens":2}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"PromptTokens":41,"completionTokens":3}""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3},"CompletionUsage":null""", "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3},"Id":"abc" """, "abc", 3, null)]
    [InlineData(""","completionUsage":{"promptTokens":41,"completionTokens":3},"error":"" """, "abc", 3, null)]
    public void Completion_usage_requires_exact_optional_proof(string fields, string requestId, int maximum, int? expected)
    {
        var evt = ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(
            "{\"apiVersion\":2,\"id\":\"abc\",\"type\":\"done\"" + fields + "}");
        var usage = evt.GetCompletionUsage(requestId, maximum);
        Assert.Equal(expected, usage?.Completion);
        Assert.Equal(expected is null ? (int?)null : 41, usage?.Prompt);
        Assert.Equal("done", evt.Type);
    }

    [Fact]
    public void Oversized_terminal_keeps_legacy_completion_without_exact_usage()
    {
        var line = "{\"apiVersion\":2,\"id\":\"abc\",\"type\":\"done\",\"generatedTokens\":3,\"content\":\""
            + new string('x', 4096)
            + "\",\"completionUsage\":{\"promptTokens\":41,\"completionTokens\":3}}";
        var evt = ExLlamaV3LocalInferenceEngine.ParseWorkerEvent(line);
        Assert.Equal("done", evt.Type);
        Assert.Equal(3, evt.GeneratedTokens);
        Assert.Equal(4096, evt.Content?.Length);
        Assert.Null(evt.GetCompletionUsage("abc", 3));
    }

    [Fact]
    public void Built_in_descriptor_advertises_only_capabilities_implemented_by_direct_adapter()
    {
        var registry = new LocalInferenceEngineRegistry();
        LocalInferenceEngineDescriptor? descriptor = registry.FindDescriptor(LocalInferenceEngineRegistry.ExLlamaV3Id);

        Assert.NotNull(descriptor);
        Assert.Equal(EngineImplementationState.Integrated, descriptor!.ImplementationState);
        Assert.True(descriptor.Capabilities.HasFlag(LocalInferenceCapabilities.Text));
        Assert.False(descriptor.Capabilities.HasFlag(LocalInferenceCapabilities.ToolCalling));
        Assert.False(descriptor.Capabilities.HasFlag(LocalInferenceCapabilities.Vision));
        Assert.False(descriptor.Capabilities.HasFlag(LocalInferenceCapabilities.ContinuousBatching));
    }
}
