using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMlGenAiProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-winml-genai-" + Guid.NewGuid().ToString("N"));

    public WindowsMlGenAiProtocolTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Serving_layout_requires_graph_genai_config_and_chat_template()
    {
        File.WriteAllBytes(Path.Combine(_root, "model.onnx"), new byte[] { 1 });
        Assert.False(WindowsMlGenAiProtocol.HasServingLayout(_root, out string missingConfig));
        Assert.Contains("genai_config", missingConfig, StringComparison.OrdinalIgnoreCase);

        File.WriteAllText(Path.Combine(_root, "genai_config.json"), "{}");
        Assert.False(WindowsMlGenAiProtocol.HasServingLayout(_root, out string missingTemplate));
        Assert.Contains("chat_template", missingTemplate, StringComparison.OrdinalIgnoreCase);

        File.WriteAllText(Path.Combine(_root, "chat_template.jinja"), "{{ messages }}");
        Assert.True(WindowsMlGenAiProtocol.HasServingLayout(_root, out _));
    }

    [Theory]
    [InlineData("NvTensorRtRtxExecutionProvider", "NvTensorRtRtx")]
    [InlineData("VitisAIExecutionProvider", "VitisAI")]
    [InlineData("OpenVINOExecutionProvider", "OpenVINO")]
    [InlineData("QNNExecutionProvider", "QNN")]
    public void Windows_ml_provider_names_map_to_documented_genai_aliases(string windowsMl, string genAi)
    {
        Assert.Equal(genAi, WindowsMlGenAiProtocol.ToGenAiProviderName(windowsMl));
        Assert.True(WindowsMlGenAiProtocol.IsSupportedGenAiProvider(windowsMl));
    }

    [Fact]
    public void Provider_not_supported_by_genai_never_receives_promotable_identity()
    {
        Assert.False(WindowsMlGenAiProtocol.IsSupportedGenAiProvider("MIGraphXExecutionProvider"));
        Assert.Throws<NotSupportedException>(() => WindowsMlGenAiProtocol.BuildRuntimeIdentity(new WindowsMlProviderInfo
        {
            Name = "MIGraphXExecutionProvider",
            LibraryFileVersion = "1",
            LibrarySha256 = new string('c', 64)
        }));
    }

    [Fact]
    public void Runtime_identity_round_trips_exact_provider_and_fingerprint()
    {
        string sha = new string('a', 64);
        string identity = WindowsMlGenAiProtocol.BuildRuntimeIdentity(new WindowsMlProviderInfo
        {
            Name = "VitisAIExecutionProvider",
            ReadyState = "Ready",
            LibraryFileVersion = "1.8.68.0",
            LibrarySha256 = sha
        });

        Assert.True(WindowsMlGenAiProtocol.TryParseRuntimeIdentity(identity, out string provider, out string version, out string parsedSha));
        Assert.Equal("VitisAIExecutionProvider", provider);
        Assert.Equal("1.8.68.0", version);
        Assert.Equal(sha, parsedSha);
    }

    [Fact]
    public void Runtime_identity_changes_when_provider_binary_changes()
    {
        string first = WindowsMlGenAiProtocol.BuildRuntimeIdentity(new WindowsMlProviderInfo
        {
            Name = "NvTensorRtRtxExecutionProvider",
            LibraryFileVersion = "1.0",
            LibrarySha256 = new string('1', 64)
        });
        string second = WindowsMlGenAiProtocol.BuildRuntimeIdentity(new WindowsMlProviderInfo
        {
            Name = "NvTensorRtRtxExecutionProvider",
            LibraryFileVersion = "1.0",
            LibrarySha256 = new string('2', 64)
        });
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Invalid_provider_names_and_old_or_unknown_protocol_versions_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ValidateProviderName("../provider"));
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":999,\"type\":\"ready\"}"));
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":3,\"type\":\"ready\"}"));
    }

    [Fact]
    public void Delta_and_prompt_count_require_valid_request_events()
    {
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"id\":\"x\",\"type\":\"delta\"}"));
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"done\"}"));
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"cancelled\"}"));
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"id\":\"x\",\"type\":\"prompt_count\",\"promptTokens\":0}"));

        WindowsMlGenAiWorkerEvent evt = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"id\":\"x\",\"type\":\"delta\",\"content\":\"ok\",\"promptTokens\":8,\"generatedTokens\":1}");
        Assert.Equal("ok", evt.Content);
        Assert.Equal(8, evt.PromptTokens);

        WindowsMlGenAiWorkerEvent counted = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"id\":\"count-1\",\"type\":\"prompt_count\",\"promptTokens\":42}");
        Assert.Equal("prompt_count", counted.Type);
        Assert.Equal(42, counted.PromptTokens);
    }

    [Theory]
    [InlineData("\"apiVersion\":4,\"id\":\"count-1\",\"type\":\"prompt_count\",\"promptTokens\":9,\"error\":null")]
    [InlineData("\"type\":\"prompt_count\",\"promptTokens\":9,\"id\":\"count-1\",\"generatedTokens\":0,\"apiVersion\":4")]
    public void Prompt_count_admits_one_exact_canonical_count_with_or_without_optional_worker_fields(string fields)
    {
        WindowsMlGenAiWorkerEvent evt = WindowsMlGenAiProtocol.ParseWorkerEvent("{" + fields + "}",
            allowOptionalCompletionUsage: true);
        Assert.Equal("count-1", evt.Id);
        Assert.Equal("prompt_count", evt.Type);
        Assert.Equal(9, evt.PromptTokens);
    }

    [Theory]
    [InlineData("\"promptTokens\":9,\"promptTokens\":9")]
    [InlineData("\"promptTokens\":8,\"promptTokens\":9")]
    [InlineData("\"PromptTokens\":9")]
    [InlineData("\"PromptTokens\":8,\"promptTokens\":9")]
    [InlineData("\"promptTokens\":8,\"prompt\\u0054okens\":9")]
    [InlineData("\"promptTokens\":\"9\"")]
    [InlineData("\"promptTokens\":9.0")]
    [InlineData("\"promptTokens\":0")]
    [InlineData("\"promptTokens\":-1")]
    [InlineData("\"promptTokens\":2147483648")]
    [InlineData("\"promptTokens\":null")]
    [InlineData("\"generatedTokens\":9")]
    [InlineData("\"promptTokens\":9,\"error\":\"synthetic failure\"")]
    [InlineData("\"promptTokens\":9,\"error\":\"\" ")]
    [InlineData("\"promptTokens\":9,\"Error\":null")]
    [InlineData("\"promptTokens\":9,\"error\":\"synthetic failure\",\"error\":null")]
    public void Prompt_count_never_admits_ambiguous_malformed_or_error_bearing_usage(string fields)
    {
        string json = """{"apiVersion":4,"id":"count-1","type":"prompt_count",""" + fields + "}";
        Assert.Throws<InvalidDataException>(() =>
            WindowsMlGenAiProtocol.ParseWorkerEvent(json, allowOptionalCompletionUsage: true));
    }

    [Theory]
    [InlineData("""{"apiVersion":"4","id":"count-1","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"ApiVersion":4,"id":"count-1","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":3,"apiVersion":4,"id":"count-1","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"Id":"count-1","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"foreign","id":"count-1","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"count-1","Type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"count-1","type":"PROMPT_COUNT","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"count-1","type":"error","type":"prompt_count","promptTokens":9}""")]
    [InlineData("""{"apiVersion":4,"id":"count-1","type":"prompt_count","type":"error","promptTokens":9}""")]
    public void Prompt_count_cannot_borrow_a_rewritten_worker_identity_or_terminal(string json)
    {
        Assert.Throws<InvalidDataException>(() =>
            WindowsMlGenAiProtocol.ParseWorkerEvent(json, allowOptionalCompletionUsage: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    public void Exact_completion_counts_require_the_same_request_and_fit_its_limit(int generated)
    {
        WindowsMlGenAiWorkerEvent evt = WindowsMlGenAiProtocol.ParseWorkerEvent(
            $$"""{"apiVersion":4,"type":"done","id":"request-a","promptTokens":41,"generatedTokens":{{generated}}}""",
            allowOptionalCompletionUsage: true);

        Assert.Equal(new OwnedChatTokenUsage(41, generated), evt.GetCompletionUsage("request-a", 32));
        Assert.Null(evt.GetCompletionUsage("request-b", 32));
        if (generated > 0) Assert.Null(evt.GetCompletionUsage("request-a", generated - 1));
    }

    [Theory]
    [InlineData(""" ,"promptTokens":41 """)]
    [InlineData(""" ,"generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":"41","generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":0.0 """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":-1 """)]
    [InlineData(""" ,"promptTokens":0,"generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":2147483648,"generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":null """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":{"count":0} """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":0,"generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":41,"PromptTokens":41,"generatedTokens":0 """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":0,"Id":"request-a" """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":0,"error":"interrupted" """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":3,"error":"" """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":3,"Error":null """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":3,"content":"unrelayed" """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":3,"content":"" """)]
    [InlineData(""" ,"promptTokens":41,"generatedTokens":3,"Content":null """)]
    public void Bad_or_ambiguous_accounting_leaves_the_done_marker_usable(string fields)
    {
        WindowsMlGenAiWorkerEvent evt = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"done\",\"id\":\"request-a\"" + fields + "}", allowOptionalCompletionUsage: true);

        Assert.Equal("done", evt.Type);
        Assert.Null(evt.GetCompletionUsage("request-a", 32));
    }

    [Fact]
    public void Actual_worker_shape_with_canonical_null_optional_fields_keeps_exact_counts()
    {
        const string worker = """
            {"apiVersion":4,"id":"request-a","type":"done","content":null,"error":null,
             "promptTokens":41,"generatedTokens":3,"vendor_extension":true}
            """;
        var evt = WindowsMlGenAiProtocol.ParseWorkerEvent(worker, allowOptionalCompletionUsage: true);
        Assert.Equal(new OwnedChatTokenUsage(41, 3), evt.GetCompletionUsage("request-a", 32));
    }

    [Fact]
    public void Benchmark_parser_does_not_opt_in_to_tolerant_chat_accounting()
    {
        const string malformed = """{"apiVersion":4,"type":"done","id":"request-a","promptTokens":41,"generatedTokens":null}""";
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ParseWorkerEvent(malformed));

        WindowsMlGenAiWorkerEvent chat = WindowsMlGenAiProtocol.ParseWorkerEvent(malformed,
            allowOptionalCompletionUsage: true);
        Assert.Equal("done", chat.Type);
        Assert.Null(chat.GetCompletionUsage("request-a", 32));
    }

    [Fact]
    public void Cancelled_is_a_valid_request_scoped_terminal()
    {
        WindowsMlGenAiWorkerEvent evt = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"id\":\"request-1\",\"type\":\"cancelled\",\"promptTokens\":9,\"generatedTokens\":2}");

        Assert.Equal("cancelled", evt.Type);
        Assert.Equal("request-1", evt.Id);
        Assert.Equal(9, evt.PromptTokens);
        Assert.Equal(2, evt.GeneratedTokens);
        Assert.Null(evt.GetCompletionUsage("request-1", 32));
    }

    [Fact]
    public void Ready_handshake_requires_verified_thinking_cancellation_prompt_counting_and_one_device_for_promotion()
    {
        WindowsMlGenAiWorkerEvent ready = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"ready\",\"provider\":\"VitisAIExecutionProvider\","
            + "\"thinkingControl\":\"jinja-enable-thinking\","
            + "\"cancellationControl\":\"request-id-cancel-drain\","
            + "\"promptCountingControl\":\"exact-rendered-prompt-count\","
            + "\"deviceEvidence\":\"single-compatible-ep-device\","
            + "\"compatibleDevices\":[\"VitisAI|NPU|AMD|1022|1502\"]}");

        string device = WindowsMlGenAiProtocol.ValidateReadyHandshake(
            ready, "VitisAIExecutionProvider", requireUnambiguousDevice: true,
            requireThinkingControl: true, requireCancellationControl: true,
            requirePromptCountingControl: true);

        Assert.Equal("VitisAI|NPU|AMD|1022|1502", device);
    }

    [Fact]
    public void Ready_handshake_fails_closed_when_required_controls_or_device_identity_are_missing()
    {
        WindowsMlGenAiWorkerEvent ambiguous = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"ready\",\"provider\":\"OpenVINOExecutionProvider\","
            + "\"thinkingControl\":\"jinja-enable-thinking\","
            + "\"cancellationControl\":\"request-id-cancel-drain\","
            + "\"promptCountingControl\":\"exact-rendered-prompt-count\","
            + "\"deviceEvidence\":\"multiple-compatible-ep-devices\","
            + "\"compatibleDevices\":[\"OpenVINO|CPU|Intel|8086|0001\",\"OpenVINO|GPU|Intel|8086|0002\"]}");
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ValidateReadyHandshake(
            ambiguous, "OpenVINOExecutionProvider", requireUnambiguousDevice: true));

        WindowsMlGenAiWorkerEvent noThinking = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"ready\",\"provider\":\"QNNExecutionProvider\","
            + "\"thinkingControl\":\"not-exposed-by-template\","
            + "\"cancellationControl\":\"request-id-cancel-drain\","
            + "\"promptCountingControl\":\"exact-rendered-prompt-count\","
            + "\"deviceEvidence\":\"single-compatible-ep-device\","
            + "\"compatibleDevices\":[\"QNN|NPU|Qualcomm|17cb|0001\"]}");
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ValidateReadyHandshake(
            noThinking, "QNNExecutionProvider"));

        WindowsMlGenAiWorkerEvent noCancellation = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"ready\",\"provider\":\"QNNExecutionProvider\","
            + "\"thinkingControl\":\"jinja-enable-thinking\","
            + "\"promptCountingControl\":\"exact-rendered-prompt-count\","
            + "\"deviceEvidence\":\"single-compatible-ep-device\","
            + "\"compatibleDevices\":[\"QNN|NPU|Qualcomm|17cb|0001\"]}");
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ValidateReadyHandshake(
            noCancellation, "QNNExecutionProvider"));

        WindowsMlGenAiWorkerEvent noPromptCounting = WindowsMlGenAiProtocol.ParseWorkerEvent(
            "{\"apiVersion\":4,\"type\":\"ready\",\"provider\":\"QNNExecutionProvider\","
            + "\"thinkingControl\":\"jinja-enable-thinking\","
            + "\"cancellationControl\":\"request-id-cancel-drain\","
            + "\"deviceEvidence\":\"single-compatible-ep-device\","
            + "\"compatibleDevices\":[\"QNN|NPU|Qualcomm|17cb|0001\"]}");
        Assert.Throws<InvalidDataException>(() => WindowsMlGenAiProtocol.ValidateReadyHandshake(
            noPromptCounting, "QNNExecutionProvider"));
    }
}
