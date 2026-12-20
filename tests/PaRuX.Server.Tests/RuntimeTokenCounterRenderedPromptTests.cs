using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeTokenCounterRenderedPromptTests
{
    private sealed class RenderedHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public string? Path { get; private set; }
        public JsonObject? Body { get; private set; }
        public int ReturnedTokens { get; set; } = 321;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Path = request.RequestUri?.AbsolutePath;
            string json = request.Content == null
                ? "{}"
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Body = JsonNode.Parse(json) as JsonObject;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { input_tokens = ReturnedTokens }),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    [Fact]
    public async Task Final_counter_preserves_prompt_semantics_and_strips_only_execution_hints()
    {
        var handler = new RenderedHandler { ReturnedTokens = 777 };
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        var payload = new JsonObject
        {
            ["model"] = "local-default",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }),
            ["stream"] = true,
            ["cache_prompt"] = true,
            ["n_cache_reuse"] = 2048,
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function" }),
            ["response_format"] = new JsonObject { ["type"] = "json_schema" },
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = true }
        };

        // Test a non-default managed port without opening a real socket. The old
        // constant must not authorize a probe once another local port is selected.
        using var port = LocalAiPaths.UseTextPortForTests(23456);
        int? rejected = await counter.TryCountRenderedChatPromptAsync(
            LocalRuntimeService.ManagedProviderEndpoint, payload, CancellationToken.None);
        Assert.Null(rejected);
        Assert.Equal(0, handler.Requests);

        int? counted = await counter.CountRenderedChatPromptCoreAsync(
            LocalRuntimeService.CurrentManagedProviderEndpoint, payload, CancellationToken.None);

        Assert.Equal(777, counted);
        Assert.Equal(1, handler.Requests);
        Assert.Equal("/v1/chat/completions/input_tokens", handler.Path);
        Assert.NotNull(handler.Body);
        Assert.False(handler.Body!.ContainsKey("stream"));
        Assert.False(handler.Body.ContainsKey("cache_prompt"));
        Assert.False(handler.Body.ContainsKey("n_cache_reuse"));
        Assert.True(handler.Body.ContainsKey("tools"));
        Assert.True(handler.Body.ContainsKey("response_format"));
        Assert.True(handler.Body.ContainsKey("chat_template_kwargs"));
    }

    [Fact]
    public async Task Non_managed_provider_is_never_probed_with_llama_specific_final_counter()
    {
        var handler = new RenderedHandler();
        var counter = new RuntimeTokenCounter(new HttpClient(handler));

        int? counted = await counter.TryCountRenderedChatPromptAsync(
            "http://127.0.0.1:9999",
            new JsonObject { ["messages"] = new JsonArray() },
            CancellationToken.None);

        Assert.Null(counted);
        Assert.Equal(0, handler.Requests);
    }

    [Fact]
    public async Task One_verified_identical_first_round_avoids_second_render_but_grown_round_is_measured()
    {
        var runtime = new ExpectedPeerIdentity(11, 100, "owned-local-runtime");
        var handler = new RenderedHandler { ReturnedTokens = 777 };
        var counter = new RuntimeTokenCounter(new HttpClient(handler));
        string endpoint = LocalRuntimeService.CurrentManagedProviderEndpoint;
        var body = new JsonObject
        {
            ["model"] = "local-default",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "text" }),
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function" }),
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
            ["stream"] = true
        };
        var reuse = new RenderedToolPromptReuse();
        int? actual = await counter.CountRenderedChatPromptCoreAsync(endpoint, body, default);
        reuse.Observe(endpoint, runtime, runtime, body, actual);
        var exactFirst = (JsonObject)body.DeepClone();
        exactFirst["n_cache_reuse"] = 1024;
        int? first = reuse.Take(endpoint, runtime, exactFirst, default) ??
            await counter.CountRenderedChatPromptCoreAsync(endpoint, exactFirst, default);
        Assert.Equal(777, first);
        Assert.Equal(1, handler.Requests);
        exactFirst["messages"]!.AsArray().Add(new JsonObject { ["role"] = "tool", ["content"] = "inert fixture" });
        handler.ReturnedTokens = 900;
        int? second = reuse.Take(endpoint, runtime, exactFirst, default) ??
            await counter.CountRenderedChatPromptCoreAsync(endpoint, exactFirst, default);
        Assert.Equal(900, second);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(2, handler.Body!["messages"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("messages")]
    [InlineData("tools")]
    [InlineData("model")]
    [InlineData("chat_template_kwargs")]
    [InlineData("response_format")]
    [InlineData("stream_options")]
    public void A_change_in_any_counted_field_requires_an_independent_measurement(string field)
    {
        var runtime = new ExpectedPeerIdentity(11, 100, "owned-local-runtime");
        const string endpoint = "owned-endpoint";
        var early = new JsonObject { [field] = "before" };
        var reuse = new RenderedToolPromptReuse();
        reuse.Observe(endpoint, runtime, runtime, early, 500);
        Assert.True(reuse.HasProof);
        Assert.Null(reuse.Take(endpoint, runtime, new JsonObject { [field] = "changed" }, default));
        Assert.False(reuse.HasProof);
        Assert.Null(reuse.Take(endpoint, runtime, early, default));
    }

    [Fact]
    public void Cancelled_restarted_unknown_or_newer_unmeasured_counts_are_never_reused()
    {
        var first = new ExpectedPeerIdentity(11, 100, "owned-local-runtime");
        var restarted = first with { StartTimeUtcTicks = 200 };
        const string endpoint = "owned-endpoint";
        var payload = new JsonObject { ["model"] = "owned-model" };
        var reuse = new RenderedToolPromptReuse();
        reuse.Observe(endpoint, first, restarted, payload, 300);
        Assert.False(reuse.HasProof);
        reuse.Observe(endpoint, first, first, payload, 300);
        Assert.Null(reuse.Take(endpoint, restarted, payload, default));
        reuse.Observe(endpoint, first, first, payload, 300);
        Assert.Null(reuse.Take("other-endpoint", first, payload, default));
        reuse.Observe(endpoint, first, first, payload, 300);
        reuse.Observe(endpoint, first, first, payload, null);
        Assert.False(reuse.HasProof);
        reuse.Observe(endpoint, first, first, payload, 300);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => reuse.Take(endpoint, first, payload, stop.Token));
        Assert.Null(reuse.Take(endpoint, first, payload, default));
        reuse.Observe(endpoint, null, null, payload, 300);
        Assert.False(reuse.HasProof);
        reuse.Observe(endpoint, first, first, new JsonObject { ["content"] = new string('x', 256 * 1024) }, 500);
        Assert.False(reuse.HasProof);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"input_tokens\":0}")]
    [InlineData("{\"input_tokens\":\"bad\"}")]
    [InlineData("{\"input_tokens\":1,\"input_tokens\":2}")]
    [InlineData("{\"input_tokens\":2147483648}")]
    public async Task Missing_or_invalid_final_count_degrades_to_unknown_instead_of_faking_a_number(string responseJson)
    {
        var handler = new RawHandler(responseJson);
        var counter = new RuntimeTokenCounter(new HttpClient(handler));

        int? counted = await counter.CountRenderedChatPromptCoreAsync(
            LocalRuntimeService.ManagedProviderEndpoint,
            new JsonObject { ["messages"] = new JsonArray() },
            CancellationToken.None);

        Assert.Null(counted);
    }

    [Fact]
    public async Task Unknown_length_reply_stops_copy_at_the_actual_cap_even_with_a_valid_prefix()
    {
        int maximum = RuntimeTokenCounter.MaximumRenderedTokenResponseBytes;
        using var content = new ChunkedContent(maximum + 1024, false);
        using var http = new HttpClient(new ContentHandler(content));
        var counter = new RuntimeTokenCounter(http);

        Assert.Null(await Invoke(counter, CancellationToken.None));
        Assert.InRange(content.BytesAttempted, maximum + 1, maximum + ChunkedContent.ChunkSize);
        Assert.False(content.Finished);
    }

    [Theory]
    [InlineData("partial", false, false)]
    [InlineData("accepted", false, false)]
    [InlineData("range", false, false)]
    [InlineData("raw-range", false, false)]
    [InlineData("malformed-length", false, false)]
    [InlineData("repeated-length", false, false)]
    [InlineData("short-body", true, false)]
    [InlineData("long-body", true, false)]
    [InlineData("exact", true, true)]
    [InlineData("unadvertised", true, true)]
    public async Task A_rendered_count_requires_a_whole_framed_success(
        string shape, bool readsBody, bool expectedCount)
    {
        const int bodyBytes = 128;
        using var content = new ChunkedContent(bodyBytes, false);
        var status = shape switch
        {
            "partial" => HttpStatusCode.PartialContent,
            "accepted" => HttpStatusCode.Accepted,
            _ => HttpStatusCode.OK
        };
        switch (shape)
        {
            case "range": content.Headers.ContentRange = new(0, bodyBytes - 1, bodyBytes * 2); break;
            case "raw-range": Assert.True(content.Headers.TryAddWithoutValidation("Content-Range", "invalid")); break;
            case "malformed-length": Assert.True(content.Headers.TryAddWithoutValidation("Content-Length", "bad")); break;
            case "repeated-length":
                Assert.True(content.Headers.TryAddWithoutValidation("Content-Length", new[] { "128", "128" }));
                break;
            case "short-body": content.Headers.ContentLength = bodyBytes + 1; break;
            case "long-body": content.Headers.ContentLength = bodyBytes - 1; break;
            case "exact": content.Headers.ContentLength = bodyBytes; break;
        }
        using var http = new HttpClient(new ContentHandler(content, status));
        Assert.Equal(expectedCount ? 321 : (int?)null, await Invoke(new RuntimeTokenCounter(http), CancellationToken.None));
        Assert.Equal(readsBody ? bodyBytes : 0, content.BytesAttempted);
    }

    [Fact]
    public async Task Declared_large_reply_is_rejected_before_the_content_is_read()
    {
        using var content = new ChunkedContent(RuntimeTokenCounter.MaximumRenderedTokenResponseBytes + 1, true);
        using var http = new HttpClient(new ContentHandler(content));
        Assert.Null(await Invoke(new RuntimeTokenCounter(http), CancellationToken.None));
        Assert.Equal(0, content.BytesAttempted);
    }

    [Fact]
    public async Task Exact_cap_and_smaller_HttpClient_cap_are_respected()
    {
        using var exact = new ChunkedContent(RuntimeTokenCounter.MaximumRenderedTokenResponseBytes, false);
        using var exactHttp = new HttpClient(new ContentHandler(exact));
        Assert.Equal(321, await Invoke(new RuntimeTokenCounter(exactHttp), CancellationToken.None));
        Assert.True(exact.Finished);

        using var smaller = new ChunkedContent(200, false);
        using var smallerHttp = new HttpClient(new ContentHandler(smaller)) { MaxResponseContentBufferSize = 128 };
        Assert.Null(await Invoke(new RuntimeTokenCounter(smallerHttp), CancellationToken.None));
        Assert.False(smaller.Finished);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bounded_decode_retains_declared_charset_and_BOM_detection(bool bomOnly)
    {
        const string json = "{\"input_tokens\":19}";
        using HttpContent content = bomOnly
            ? new ByteArrayContent(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(json)).ToArray())
            : new StringContent(json, Encoding.Unicode, "application/json");
        using var http = new HttpClient(new ContentHandler(content));
        Assert.Equal(19, await Invoke(new RuntimeTokenCounter(http), CancellationToken.None));
    }

    [Fact]
    public async Task Whole_response_timeout_after_headers_cannot_return_late_body_count()
    {
        using var content = new HeldContent();
        using var http = new HttpClient(new ContentHandler(content)) { Timeout = TimeSpan.FromMilliseconds(250) };
        Task<int?> pending = Invoke(new RuntimeTokenCounter(http), CancellationToken.None);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { content.Release.TrySetResult(); }
        await content.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Caller_Stop_after_headers_is_cancellation_and_never_the_late_count()
    {
        using var stopped = new CancellationTokenSource();
        using var content = new HeldContent();
        using var http = new HttpClient(new ContentHandler(content));
        Task<int?> pending = Invoke(new RuntimeTokenCounter(http), stopped.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stopped.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { content.Release.TrySetResult(); }
        await content.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static Task<int?> Invoke(RuntimeTokenCounter counter, CancellationToken ct) =>
        counter.CountRenderedChatPromptCoreAsync(LocalRuntimeService.CurrentManagedProviderEndpoint,
            new JsonObject { ["messages"] = new JsonArray() }, ct);

    private sealed class ContentHandler(HttpContent content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private sealed class ChunkedContent(int size, bool declared) : HttpContent
    {
        internal const int ChunkSize = 64;
        internal int BytesAttempted { get; private set; }
        internal bool Finished { get; private set; }

        protected override bool TryComputeLength(out long length) { length = declared ? size : 0; return declared; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] chunk = new byte[ChunkSize];
            Array.Fill(chunk, (byte)' ');
            "{\"input_tokens\":321}"u8.CopyTo(chunk);
            for (int remaining = size; remaining > 0; remaining -= ChunkSize)
            {
                int length = Math.Min(remaining, ChunkSize);
                BytesAttempted += length;
                await stream.WriteAsync(chunk.AsMemory(0, length));
                Array.Fill(chunk, (byte)' ');
            }
            Finished = true;
        }
    }

    private sealed class HeldContent : HttpContent
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Started.SetResult();
            try
            {
                await Release.Task;  // Deliberately completes without cooperating with the passed cancellation token.
                await stream.WriteAsync("{\"input_tokens\":44}"u8.ToArray());
            }
            finally { Finished.SetResult(); }
        }
    }

    private sealed class RawHandler : HttpMessageHandler
    {
        private readonly string _json;
        public RawHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
    }
}
