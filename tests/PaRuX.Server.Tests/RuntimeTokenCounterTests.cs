using System.Net;
using System.Text.Json;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The chat path counts prompt tokens with the served model's own tokenizer instead of the 3.0
/// characters-per-token heuristic, because measurement on the physical PC showed the heuristic is
/// wrong in both directions: 5.66 characters per token for English prose, 1.16 for git SHAs and hex
/// tokens. These tests pin the properties that make that safe to run on the chat path: counts are
/// real, scoped to the actual tokenizer/runtime generation, cached only inside that scope, and an
/// unreachable tokenizer degrades to the estimate instead of breaking Chat.
/// </summary>
public sealed class RuntimeTokenCounterTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _respond;
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        public StubHandler(Func<string, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            using JsonDocument document = JsonDocument.Parse(body);
            return _respond(document.RootElement.GetProperty("content").GetString() ?? string.Empty);
        }
    }

    private static HttpResponseMessage Tokens(int count) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(new { tokens = Enumerable.Range(0, count).ToArray() }),
            System.Text.Encoding.UTF8,
            "application/json")
    };

    [Fact]
    public async Task Managed_pool_counts_each_text_with_its_already_selected_provider_model()
    {
        var received = new List<string?>();
        using var client = new HttpClient(new RenderedChatStub(async request =>
        {
            Assert.Equal("/tokenize", request.RequestUri!.AbsolutePath);
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            string? model = body.RootElement.TryGetProperty("model", out var selected) ? selected.GetString() : null;
            received.Add(model);
            return Tokens(model == "selected-coding" ? 11 : 4);
        }));
        var counter = new RuntimeTokenCounter(client);
        string managed = LocalRuntimeService.CurrentManagedProviderEndpoint;
        const string text = "the same text";
        var first = await counter.PrepareWithBasisAsync(managed, "selected-coding", "stable-1", [text], default);
        var second = await counter.PrepareWithBasisAsync(managed, "selected-general", "stable-2", [text], default);
        var repeat = await counter.PrepareWithBasisAsync(managed, "selected-coding", "stable-1", [text], default);
        Assert.Equal(new[] { "selected-coding", "selected-general" }, received);
        Assert.Equal(19, first.Count(text));
        Assert.Equal(12, second.Count(text));
        Assert.Equal(19, repeat.Count(text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_managed_alias_or_an_external_provider_keeps_the_existing_tokenize_payload(bool managed)
    {
        using var client = new HttpClient(new RenderedChatStub(async request =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.False(body.RootElement.TryGetProperty("model", out _));
            Assert.Equal("plain", body.RootElement.GetProperty("content").GetString());
            return Tokens(3);
        }));
        var counter = new RuntimeTokenCounter(client);
        string endpoint = managed ? LocalRuntimeService.CurrentManagedProviderEndpoint : "https://provider.invalid";
        var prepared = await counter.PrepareWithBasisAsync(endpoint, managed ? "" : "external-alias",
            "backend=unresolved", ["plain"], default);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, prepared.Basis);
        Assert.Equal(11, prepared.Count("plain"));
    }

    [Fact]
    public async Task Exact_rendered_chat_count_includes_coding_json_schema_without_running_inference()
    {
        Uri? requested = null;
        string? sentBody = null;
        using var client = new HttpClient(new RenderedChatStub(async request =>
        {
            requested = request.RequestUri;
            sentBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"input_tokens":4032}""")
            };
        }));
        var counter = new RuntimeTokenCounter(client);
        var prepared = System.Text.Json.Nodes.JsonNode.Parse(
            CodingRenderedPromptCountContract.BuildProviderPayload(new CodingRenderedPromptCountRequest
            {
                SystemPrompt = "Follow this schema",
                UserPrompt = "Inspect the repo",
                SchemaName = "parux_coding_action",
                JsonSchema = """{"type":"object","properties":{"action":{"type":"string"}}}"""
            }))!.AsObject();

        int? result = await counter.CountRenderedChatPromptCoreAsync(
            LocalRuntimeService.CurrentManagedProviderEndpoint,
            prepared, CancellationToken.None);

        Assert.Equal(4032, result);
        Assert.EndsWith("/v1/chat/completions/input_tokens", requested!.AbsolutePath);
        Assert.Contains("parux_coding_action", sentBody);
        Assert.Contains("response_format", sentBody);
    }

    [Theory]
    [InlineData("""{"input_tokens":4032,"error":{"message":"tokenizer failure"}}""", null)]
    [InlineData("""{"input_tokens":4032,"error":"tokenizer unavailable"}""", null)]
    [InlineData("""{"input_tokens":4032,"error":false}""", null)]
    [InlineData("""{"input_tokens":4032,"error":null}""", 4032)]
    public async Task Rendered_count_requires_an_uncontradicted_success_body(string body, int? expected)
    {
        using var client = new HttpClient(new RenderedChatStub(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        var counter = new RuntimeTokenCounter(client);
        int? count = await counter.CountRenderedChatPromptCoreAsync("http://127.0.0.1:1234",
            new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);
        Assert.Equal(expected, count);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("null", true)]
    [InlineData("\"fixture-model\"", true)]
    [InlineData("\"other-model\"", false)]
    [InlineData("\"FIXTURE-MODEL\"", false)]
    [InlineData("\"\"", false)]
    [InlineData("42", false)]
    public async Task Managed_text_tokenizer_evidence_is_request_bound_and_cache_safe(string? observedModel, bool agrees)
    {
        string suffix = observedModel is null ? string.Empty : ",\"model\":" + observedModel;
        string textResponse = "{\"tokens\":[1,2]" + suffix + "}";
        var received = new List<string>();
        using var client = new HttpClient(new RenderedChatStub(async request =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            received.Add(body.RootElement.GetProperty("model").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(textResponse)
            };
        }));
        var counter = new RuntimeTokenCounter(client);
        string managed = LocalRuntimeService.CurrentManagedProviderEndpoint;
        const string model = "fixture-model", text = "the same text";
        var first = await counter.PrepareWithBasisAsync(managed, model, "stable-fixture", [text], default);
        Assert.Equal(agrees ? RuntimeTokenCounter.CountBasis.Tokenizer : RuntimeTokenCounter.CountBasis.Estimated, first.Basis);

        textResponse = "{\"tokens\":[1,2,3],\"model\":\"fixture-model\"}";
        var again = await counter.PrepareWithBasisAsync(managed, model, "stable-fixture", [text], default);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, again.Basis);
        Assert.Equal((agrees ? 2 : 3) + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, again.Count(text));
        Assert.Equal(agrees ? 1 : 2, received.Count);
        Assert.All(received, alias => Assert.Equal(model, alias));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("null", true)]
    [InlineData("\"fixture-model\"", true)]
    [InlineData("\"other-model\"", false)]
    [InlineData("\"FIXTURE-MODEL\"", false)]
    [InlineData("\"\"", false)]
    [InlineData("42", false)]
    public async Task Managed_rendered_tokenizer_evidence_is_request_bound(string? observedModel, bool agrees)
    {
        string suffix = observedModel is null ? string.Empty : ",\"model\":" + observedModel;
        using var client = new HttpClient(new RenderedChatStub(async request =>
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("fixture-model", body.RootElement.GetProperty("model").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"input_tokens\":42" + suffix + "}")
            };
        }));
        var counter = new RuntimeTokenCounter(client);
        int? result = await counter.CountRenderedChatPromptCoreAsync(LocalRuntimeService.CurrentManagedProviderEndpoint,
            new System.Text.Json.Nodes.JsonObject { ["model"] = "fixture-model" }, default);
        Assert.Equal(agrees ? 42 : null, result);
    }

    [Theory]
    [InlineData("""{"input_tokens":42,"Input_Tokens":5}""", null)]
    [InlineData("""{"input_tokens":42,"Error":{"message":"tokenizer failure"}}""", null)]
    [InlineData("""{"input_tokens":42,"Model":"other-model"}""", null)]
    [InlineData("""{"input_tokens":42,"model":"fixture-model","Model":"fixture-model"}""", null)]
    [InlineData("""{"input_tokens":42,"error":null,"model":null,"Prefill_Metadata":0}""", 42)]
    [InlineData("""{"input_tokens":0,"error":null,"model":null}""", null)]
    public async Task Rendered_evidence_refuses_only_aliases_of_its_recognized_fields(string body, int? expected)
    {
        using var client = new HttpClient(new RenderedChatStub(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        var counter = new RuntimeTokenCounter(client);
        int? actual = await counter.CountRenderedChatPromptCoreAsync(LocalRuntimeService.CurrentManagedProviderEndpoint,
            new System.Text.Json.Nodes.JsonObject { ["model"] = "fixture-model" }, default);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("""{"tokens":[0,1],"Tokens":[0]}""", true, false)]
    [InlineData("""{"tokens":[0,1],"Error":{"message":"tokenizer failure"}}""", true, false)]
    [InlineData("""{"tokens":[0,1],"Model":"other-model"}""", true, false)]
    [InlineData("""{"tokens":[0,1],"model":"fixture-model","Model":"fixture-model"}""", true, false)]
    [InlineData("""{"tokens":[0,1],"error":null,"model":null,"Prefill_Metadata":0}""", true, true)]
    [InlineData("""{"tokens":[0,1],"Model":"external-dialect-metadata"}""", false, true)]
    [InlineData("""{"tokens":[],"error":null}""", true, false)]
    public async Task Text_evidence_does_not_cache_ambiguous_measurements(string response, bool managed, bool accepted)
    {
        string endpoint = managed ? LocalRuntimeService.CurrentManagedProviderEndpoint : "https://provider.invalid";
        const string model = "fixture-model", text = "the same text";
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
        using var client = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(client);

        var first = await counter.PrepareWithBasisAsync(endpoint, model, "fixture-known-generation", [text], default);
        Assert.Equal(accepted ? RuntimeTokenCounter.CountBasis.Tokenizer : RuntimeTokenCounter.CountBasis.Estimated, first.Basis);

        response = """{"tokens":[0,1,2],"model":"fixture-model"}""";
        var corrected = await counter.PrepareWithBasisAsync(endpoint, model, "fixture-known-generation", [text], default);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, corrected.Basis);
        Assert.Equal((accepted ? 2 : 3) + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, corrected.Count(text));
        Assert.Equal(accepted ? 1 : 2, handler.Requests);
    }

    private sealed class RenderedChatStub(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    [Theory]
    [InlineData("""{"tokens":[0,"1"]}""")]
    [InlineData("""{"tokens":[0,{"id":1}]}""")]
    [InlineData("""{"tokens":[0,-1]}""")]
    [InlineData("""{"tokens":[0,1.0]}""")]
    [InlineData("""{"tokens":[0,2147483648]}""")]
    [InlineData("""{"tokens":[0,1],"tokens":[0]}""")]
    [InlineData("""{"tokens":[0,1],"error":{"message":"tokenizer failure"}}""")]
    [InlineData("""{"tokens":[0,1],"error":"tokenizer unavailable"}""")]
    public async Task Malformed_text_tokens_are_never_saved_as_tokenizer_measurements(string malformed)
    {
        string payload = malformed;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload)
        });
        using var client = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(client);
        string[] texts = ["Inert tokenizer test"];
        const string endpoint = "http://127.0.0.1:1234";
        const string identity = "fixture-known-generation";
        RuntimeTokenCounter.PreparedCounter first = await counter.PrepareWithBasisAsync(
            endpoint, "fixture", identity, texts, CancellationToken.None);

        Assert.Equal(RuntimeTokenCounter.CountBasis.Estimated, first.Basis);
        payload = """{"tokens":[0,1,1,2147483647]}""";
        RuntimeTokenCounter.PreparedCounter refreshed = await counter.PrepareWithBasisAsync(
            endpoint, "fixture", identity, texts, CancellationToken.None);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, refreshed.Basis);
        Assert.Equal(4 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, refreshed.Count(texts[0]));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Unframed_oversized_text_token_reply_cannot_publish_its_plausible_prefix()
    {
        const int cap = 4 * 1024 * 1024;
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamingTextTokenContent(cap)
        }));
        var counter = new RuntimeTokenCounter(client);
        RuntimeTokenCounter.PreparedCounter prepared = await counter.PrepareWithBasisAsync(
            "http://127.0.0.1:1234", "fixture", "fixture-known-generation",
            ["Inert tokenizer test"], CancellationToken.None);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Estimated, prepared.Basis);
    }

    private sealed class StreamingTextTokenContent(int cap) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes("""{"tokens":[0,1]}"""));
            await stream.WriteAsync(Enumerable.Repeat((byte)' ', cap).ToArray());
        }
    }

    [Fact]
    public async Task The_runtime_count_is_used_rather_than_the_character_heuristic()
    {
        // 1.16 characters per token: the densest content measured, where the heuristic under-counts.
        var handler = new StubHandler(content => Tokens((int)(content.Length / 1.16)));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        string hashes = string.Join(' ', Enumerable.Repeat("5cfecc4 EED4C8642250FD46", 40));

        Func<string, int> count = await counter.PrepareAsync(
            "http://127.0.0.1:1234", "qwen", new[] { hashes }, CancellationToken.None);

        Assert.True(
            count(hashes) > ConversationWindowPlanner.EstimateTokens(hashes),
            $"Runtime said {count(hashes):N0}, the heuristic {ConversationWindowPlanner.EstimateTokens(hashes):N0}.");
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task A_repeated_message_is_tokenized_once_so_a_long_conversation_pays_for_its_newest_turn()
    {
        var handler = new StubHandler(content => Tokens(content.Length));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        var history = new[] { "first turn", "second turn", "third turn" };

        const string identity = "managed|model=m|backend=text-vulkan;build=one";
        await counter.PrepareAsync("http://127.0.0.1:1234", "qwen", identity, history, CancellationToken.None);
        await counter.PrepareAsync(
            "http://127.0.0.1:1234", "qwen", identity, history.Append("a brand new turn"), CancellationToken.None);

        Assert.Equal(history.Length + 1, handler.Requests);
    }

    [Fact]
    public async Task Counts_are_not_reused_across_models_because_the_tokenizer_changes_with_them()
    {
        var handler = new StubHandler(content => Tokens(content.Length));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));

        await counter.PrepareAsync("http://127.0.0.1:1234", "qwen", new[] { "same text" }, CancellationToken.None);
        await counter.PrepareAsync("http://127.0.0.1:1234", "llama", new[] { "same text" }, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Same_local_default_alias_does_not_reuse_counts_after_actual_tokenizer_identity_changes()
    {
        var handler = new StubHandler(content => Tokens(content.Length));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        const string endpoint = "http://127.0.0.1:1234";
        const string alias = "local-default";
        const string text = "same prompt behind a stable API alias";

        await counter.PrepareAsync(endpoint, alias,
            "managed|model=qwen-rev-a|backend=text-vulkan;build=one", new[] { text }, CancellationToken.None);
        await counter.PrepareAsync(endpoint, alias,
            "managed|model=llama-rev-b|backend=text-vulkan;build=one", new[] { text }, CancellationToken.None);

        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task Same_actual_tokenizer_identity_keeps_cache_reuse_even_when_called_again()
    {
        var handler = new StubHandler(content => Tokens(content.Length));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        const string endpoint = "http://127.0.0.1:1234";
        const string alias = "local-default";
        const string identity = "managed|path=qwen.gguf|length=123|created=1|written=2|backend=text-vulkan;build=x";
        const string text = "repeat me";

        await counter.PrepareAsync(endpoint, alias, identity, new[] { text }, CancellationToken.None);
        await counter.PrepareAsync(endpoint, alias, identity, new[] { text }, CancellationToken.None);

        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void Non_managed_provider_identity_remains_bound_to_its_provider_model_name()
    {
        string first = RuntimeTokenCounter.ResolveRuntimeTokenizerIdentity("http://localhost:9999", "model-a");
        string second = RuntimeTokenCounter.ResolveRuntimeTokenizerIdentity("http://localhost:9999", "model-b");

        Assert.Contains("model-a", first, StringComparison.Ordinal);
        Assert.Contains("model-b", second, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.False(RuntimeTokenCounter.IsStableTokenizerIdentity(first));
        Assert.False(RuntimeTokenCounter.IsStableTokenizerIdentity(second));
    }

    [Fact]
    public async Task Same_unowned_provider_alias_is_measured_again_after_an_unobservable_tokenizer_swap()
    {
        int responseCount = 6;
        using var handler = new StubHandler(_ => Tokens(responseCount));
        using var http = new HttpClient(handler);
        var counter = new RuntimeTokenCounter(http);
        const string endpoint = "http://127.0.0.1:18951";
        const string text = "a prompt sent to the same API alias";
        const string alias = "model";
        string[] duplicateText = [text, text];

        var first = await counter.PrepareWithBasisAsync(endpoint, alias, duplicateText, CancellationToken.None, explicitModelPath: null);
        int overhead = RuntimeTokenCounter.PerMessageTemplateOverheadTokens;
        Assert.Equal(6 + overhead, first.Count(text));
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, first.Basis);
        Assert.Equal(1, handler.Requests);

        responseCount = 17;
        var second = await counter.PrepareWithBasisAsync(endpoint, alias, duplicateText, CancellationToken.None, explicitModelPath: null);
        Assert.Equal(17 + overhead, second.Count(text));
        Assert.Equal(6 + overhead, first.Count(text));
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, second.Basis);
        Assert.Equal(2, handler.Requests);
    }

    /// <summary>
    /// Regression for a live failure on the physical PC. A 19,676-character hex-dense document was
    /// correctly priced at 14,616 tokens and correctly compacted - and the model still answered
    /// with nothing, because the digest the planner built out of it was a string the runtime had
    /// never been asked about, so it was priced at the global 3.0 characters per token. The plan
    /// claimed 5,840 of 7,168 usable tokens while really sending some 13,000 into an 8,192 window.
    /// Text the runtime has not seen is now priced at the ratio this conversation showed.
    /// </summary>
    [Fact]
    public async Task Text_the_runtime_never_saw_is_priced_at_the_ratio_this_conversation_showed()
    {
        var handler = new StubHandler(content => Tokens((int)(content.Length / 1.35)));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        string document = string.Join(' ', Enumerable.Repeat("5cfecc4a2b2d585741e2a20eb5a87 token=EED4C8642250FD46 status=ok", 200));

        Func<string, int> count = await counter.PrepareAsync(
            "http://127.0.0.1:1234", "qwen", new[] { document }, CancellationToken.None);

        // A digest built out of that document - exactly what the planner synthesises and then
        // measures its own plan against.
        string digest = document[..5000];
        int atObservedRatio = (int)(digest.Length / 1.35);

        Assert.InRange(count(digest), (int)(atObservedRatio * 0.9), (int)(atObservedRatio * 1.1));
        Assert.True(
            count(digest) > ConversationWindowPlanner.EstimateTokens(digest),
            $"Priced at {count(digest):N0}, the global heuristic says {ConversationWindowPlanner.EstimateTokens(digest):N0}.");
    }

    [Fact]
    public async Task Preparation_has_one_deadline_and_retains_timely_and_cached_counts()
    {
        const string endpoint = "http://127.0.0.1:1234";
        const string identity = "stable-fixture";
        const string cached = "already measured";
        const string timely = "fast measurement";
        string[] held = Enumerable.Range(1, 24).Select(i => "slow item " + i).ToArray();
        using var provider = new HeldTextTokenizer(held, cached, timely);
        using var client = new HttpClient(provider) { Timeout = Timeout.InfiniteTimeSpan };
        var counter = new RuntimeTokenCounter(client);
        await counter.PrepareWithBasisAsync(endpoint, "fixture", identity, [cached], default);
        try
        {
            Task<RuntimeTokenCounter.PreparedCounter> first = counter.PrepareWithBasisAsync(
                endpoint, "fixture", identity, [timely, .. held, cached], default);
            await provider.FourHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var prepared = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RuntimeTokenCounter.CountBasis.PartlyEstimated, prepared.Basis);
            Assert.Equal(17 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, prepared.Count(timely));
            Assert.Equal(11 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, prepared.Count(cached));
            Assert.Equal(4, provider.Attempts);

            using var competingProvider = new HeldTextTokenizer([], cached, timely);
            using var competingClient = new HttpClient(competingProvider) { Timeout = Timeout.InfiniteTimeSpan };
            var competingCounter = new RuntimeTokenCounter(competingClient);
            var unmeasured = await competingCounter.PrepareWithBasisAsync(
                endpoint, "another fixture", "other-fixture", [held[0]], default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RuntimeTokenCounter.CountBasis.Estimated, unmeasured.Basis);
            Assert.Equal(0, competingProvider.Requests);

            // The final rendered-payload lane does not compete with optional
            // message probes for the four slots.
            Assert.Equal(77, await competingCounter.CountRenderedChatPromptCoreAsync(
                endpoint, new System.Text.Json.Nodes.JsonObject(), default));
        }
        finally
        {
            provider.Release.TrySetResult(true);
        }

        // A transport that ignores cancellation finishes after preparation.
        // Its response cannot enter the cache; a new turn measures again.
        var recovered = await counter.PrepareWithBasisAsync(endpoint, "fixture", identity, [held[0]], default);
        Assert.Equal(RuntimeTokenCounter.CountBasis.Tokenizer, recovered.Basis);
        Assert.Equal(23 + RuntimeTokenCounter.PerMessageTemplateOverheadTokens, recovered.Count(held[0]));
        Assert.Equal(5, provider.Attempts);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_converted_to_estimated_success()
    {
        const string held = "cancellable fixture";
        using var provider = new HeldTextTokenizer([held], "", "");
        using var client = new HttpClient(provider) { Timeout = Timeout.InfiniteTimeSpan };
        var counter = new RuntimeTokenCounter(client);
        using var stop = new CancellationTokenSource();
        Task<RuntimeTokenCounter.PreparedCounter> prepared = counter.PrepareWithBasisAsync(
            "http://127.0.0.1:1234", "fixture", "stable-fixture", [held], stop.Token);
        try
        {
            await provider.FirstHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prepared.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            provider.Release.TrySetResult(true);
        }
    }

    private sealed class HeldTextTokenizer(string[] held, string cached, string timely) : HttpMessageHandler
    {
        private int _attempts, _requests;
        public int Attempts => Volatile.Read(ref _attempts);
        public int Requests => Volatile.Read(ref _requests);
        public TaskCompletionSource<bool> FirstHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> FourHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (request.RequestUri!.AbsolutePath.EndsWith("/input_tokens", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"input_tokens\":77}") };
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            string text = json.RootElement.GetProperty("content").GetString()!;
            if (text == cached) return Tokens(11);
            if (text == timely) return Tokens(17);
            if (!held.Contains(text)) return Tokens(5);
            int attempts = Interlocked.Increment(ref _attempts);
            if (Release.Task.IsCompleted) return Tokens(23);
            if (attempts == 1) FirstHeld.TrySetResult(true);
            if (attempts == 4) FourHeld.TrySetResult(true);
            // Intentionally ignore the request's cancellation only here.
            await Release.Task;
            return Tokens(99);
        }
    }

    [Fact]
    public async Task An_unreachable_tokenizer_falls_back_to_the_estimate_instead_of_breaking_chat()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no runtime"));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));

        Func<string, int> count = await counter.PrepareAsync(
            "http://127.0.0.1:1234", "qwen", new[] { "hello" }, CancellationToken.None);

        Assert.Equal(ConversationWindowPlanner.EstimateTokens("hello"), count("hello"));
    }

    [Fact]
    public async Task A_runtime_with_no_endpoint_is_not_called_at_all()
    {
        var handler = new StubHandler(_ => Tokens(1));
        var counter = new RuntimeTokenCounter(new HttpClient(handler));

        Func<string, int> count = await counter.PrepareAsync(
            string.Empty, "qwen", new[] { "hello" }, CancellationToken.None);

        Assert.Equal(0, handler.Requests);
        Assert.Equal(ConversationWindowPlanner.EstimateTokens("hello"), count("hello"));
    }

    [Fact]
    public void A_response_without_a_token_array_is_treated_as_no_answer()
    {
        using JsonDocument malformed = JsonDocument.Parse("""{"error":"model not loaded"}""");
        using JsonDocument counted = JsonDocument.Parse("""{"tokens":[1,2,3]}""");

        Assert.Equal(0, RuntimeTokenCounter.ParseTokenCount(malformed.RootElement));
        Assert.Equal(3, RuntimeTokenCounter.ParseTokenCount(counted.RootElement));
    }
}
