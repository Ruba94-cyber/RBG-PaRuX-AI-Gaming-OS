using System.Diagnostics;
using System.Net;
using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("OverheadBenchmarkSerial")]
public sealed class ActiveContextWindowTests
{
    [Fact]
    public void Llama_props_reads_nested_runtime_context()
    {
        using JsonDocument doc = JsonDocument.Parse("{\"default_generation_settings\":{\"n_ctx\":32768}}");
        Assert.Equal(32768, ActiveContextWindow.ParseLlamaProps(doc.RootElement));
    }

    [Fact]
    public void Llama_props_reads_direct_runtime_context()
    {
        using JsonDocument doc = JsonDocument.Parse("{\"n_ctx\":131072}");
        Assert.Equal(131072, ActiveContextWindow.ParseLlamaProps(doc.RootElement));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"default_generation_settings\":{}}")]
    [InlineData("{\"n_ctx\":0}")]
    public void Unknown_or_invalid_managed_shapes_remain_unknown(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal(0, ActiveContextWindow.ParseLlamaProps(doc.RootElement));
    }

    [Fact]
    public async Task Cached_context_requires_the_same_live_launch_and_never_uses_an_equal_replacement()
    {
        const string endpoint = "http://127.0.0.1:49101";
        object? current = new FixtureLaunch(7);
        var transport = new PropsHandler();
        using var http = new HttpClient(transport);
        transport.Read = _ => Task.FromResult(Props(16_384));
        Task<int> Read() => ActiveContextWindow.GetAsync(http, endpoint, default, _ => current);

        Assert.Equal(16_384, await Read());
        Assert.Equal(16_384, await Read());
        Assert.Equal(1, transport.Calls);

        current = new FixtureLaunch(7); // Equal visible identity, independent launch publication.
        transport.Read = _ => Task.FromResult(Props(4_096));
        Assert.Equal(4_096, await Read());
        Assert.Equal(2, transport.Calls);

        current = null;
        Assert.Equal(0, await Read());
        Assert.Equal(2, transport.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Late_inflight_context_and_queued_old_observers_cannot_cross_the_epoch(bool explicitRefresh)
    {
        const string endpoint = "http://127.0.0.1:49102";
        ActiveContextWindow.Invalidate();
        object current = new object();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new PropsHandler();
        transport.Read = _ =>
        {
            if (transport.Calls != 1) return Task.FromResult(Props(4_096));
            entered.TrySetResult();
            return delayed.Task;
        };
        using var http = new HttpClient(transport);
        Task<int> Read() => ActiveContextWindow.GetAsync(http, endpoint, default, _ => current);
        try
        {
            Task<int> previous = Read();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Task<int> queuedPrevious = Read();
            Assert.Equal(1, transport.Calls);

            if (explicitRefresh) ActiveContextWindow.Invalidate();
            else current = new object();
            Task<int> fresh = Read();
            delayed.SetResult(Props(16_384));

            Assert.Equal(0, await previous.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, await queuedPrevious.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(4_096, await fresh.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(4_096, await Read());
            Assert.Equal(2, transport.Calls);
        }
        finally
        {
            if (!delayed.Task.IsCompleted) delayed.SetResult(Props(16_384));
        }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("range")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("wrong-type")]
    [InlineData("wrong-charset")]
    [InlineData("encoding")]
    [InlineData("wrong-length")]
    [InlineData("duplicate-length")]
    [InlineData("different-top")]
    [InlineData("invalid-nested")]
    [InlineData("case-counter")]
    [InlineData("case-container")]
    [InlineData("case-alias")]
    [InlineData("foreign-model")]
    public async Task Unknown_props_never_renews_a_cache_or_prevents_recovery(string invalid)
    {
        const string endpoint = "http://127.0.0.1:49103";
        ActiveContextWindow.Invalidate();
        var transport = new PropsHandler();
        transport.Read = _ =>
        {
            if (transport.Calls > 1) return Task.FromResult(Props(4_096));
            HttpResponseMessage response = Props(32_768);
            switch (invalid)
            {
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "range": response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-5/99"); break;
                case "duplicate": response.Content.Dispose(); response.Content = JsonContent("{\"n_ctx\":32768,\"n_ctx\":4096}"); break;
                case "oversized": response.Content.Dispose(); response.Content = new ByteArrayContent(new byte[2 * 1024 * 1024 + 1]); break;
                case "wrong-type": response.Content.Headers.ContentType = new("text/plain"); break;
                case "wrong-charset": response.Content.Headers.ContentType!.CharSet = "utf-16"; break;
                case "encoding": response.Content.Headers.ContentEncoding.Add("gzip"); break;
                case "wrong-length": response.Content.Headers.ContentLength = 100; break;
                case "duplicate-length": response.Content.Headers.TryAddWithoutValidation("Content-Length", new[] { "16", "16" }); break;
                case "different-top": Replace("{\"n_ctx\":32768,\"default_generation_settings\":{\"n_ctx\":4096}}"); break;
                case "invalid-nested": Replace("{\"n_ctx\":32768,\"default_generation_settings\":{\"n_ctx\":\"4096\"}}"); break;
                case "case-counter": Replace("{\"n_ctx\":32768,\"N_CTX\":4096}"); break;
                case "case-container": Replace("{\"n_ctx\":32768,\"Default_Generation_Settings\":{\"n_ctx\":4096}}"); break;
                case "case-alias": Replace("{\"n_ctx\":32768,\"MODEL_ALIAS\":\"other\"}"); break;
                case "foreign-model": Replace("{\"n_ctx\":32768,\"model_path\":\"other.gguf\"}"); break;
            }
            return Task.FromResult(response);
            void Replace(string json) { response.Content.Dispose(); response.Content = JsonContent(json); }
        };
        using var http = new HttpClient(transport);
        object current = new();
        Task<int> Read() => ActiveContextWindow.GetAsync(http, endpoint, default, _ => current);

        Assert.Equal(0, await Read());
        Assert.Equal(4_096, await Read());
        Assert.Equal(4_096, await Read());
        Assert.Equal(2, transport.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_model_path_and_alias_must_match_the_observed_launch_before_context_is_cached(bool wrongPath)
    {
        const string endpoint = "http://127.0.0.1:49106";
        string model = Path.Combine(Path.GetTempPath(), "fixture-parux-model.gguf");
        string other = Path.Combine(Path.GetTempPath(), "fixture-parux-other.gguf");
        var descriptor = new TextLaunchDescriptor(1, "text-vulkan", [], [], "fixture", model) { ModelAlias = "fixture" };
        var launch = new TextLaunchBinding(new ExpectedPeerIdentity(7, 42, "fixture"), descriptor);
        var transport = new PropsHandler();
        transport.Read = _ =>
        {
            bool first = transport.Calls == 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent(JsonSerializer.Serialize(new
                {
                    n_ctx = 4_096,
                    model_path = first && wrongPath ? other : model,
                    model_alias = first && !wrongPath ? "unrelated" : "fixture",
                    default_generation_settings = new { n_ctx = 4_096 }
                }))
            });
        };
        using var http = new HttpClient(transport);
        Task<int> Read() => ActiveContextWindow.GetAsync(http, endpoint, default, _ => launch);

        Assert.Equal(0, await Read());
        Assert.Equal(4_096, await Read());
        Assert.Equal(4_096, await Read());
        Assert.Equal(2, transport.Calls);
    }

    [Fact]
    public async Task Cancelled_context_read_never_caches_a_late_success()
    {
        const string endpoint = "http://127.0.0.1:49105";
        object live = new();
        var delayed = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new PropsHandler { Read = _ => delayed.Task };
        using var http = new HttpClient(transport);
        using var stop = new CancellationTokenSource();

        Task<int> pending = ActiveContextWindow.GetAsync(http, endpoint, stop.Token, _ => live);
        Assert.Equal(1, transport.Calls);
        stop.Cancel();
        delayed.SetResult(Props(16_384));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        transport.Read = _ => Task.FromResult(Props(4_096));
        Assert.Equal(4_096, await ActiveContextWindow.GetAsync(http, endpoint, default, _ => live));
        Assert.Equal(2, transport.Calls);
    }

    [Fact]
    public void The_opaque_launch_credential_never_authorizes_a_new_key_at_the_old_port()
    {
        const int port = 49104;
        var first = new ProcessStartInfo("unused-fixture");
        var replacement = new ProcessStartInfo("unused-fixture");
        using var oldClient = new HttpClient(new PropsHandler());
        using var newClient = new HttpClient(new PropsHandler());
        try
        {
            object a = ManagedRuntimeCredentials.BeginTextLaunch(first, port);
            Assert.True(ManagedRuntimeCredentials.IsCurrentContextProbeCredential(port, a));
            Assert.False(ManagedRuntimeCredentials.TryAuthorizeContextProbe(oldClient, port + 1, a));
            Assert.True(ManagedRuntimeCredentials.TryAuthorizeContextProbe(oldClient, port, a));
            Assert.True(ReferenceEquals(first.Environment[ManagedRuntimeCredentials.KeyEnvironmentVariable],
                oldClient.DefaultRequestHeaders.Authorization?.Parameter));

            object b = ManagedRuntimeCredentials.BeginTextLaunch(replacement, port);
            Assert.NotSame(a, b);
            Assert.False(ManagedRuntimeCredentials.IsCurrentContextProbeCredential(port, a));
            Assert.False(ManagedRuntimeCredentials.TryAuthorizeContextProbe(newClient, port, a));
            Assert.Null(newClient.DefaultRequestHeaders.Authorization);
            Assert.True(ManagedRuntimeCredentials.TryAuthorizeContextProbe(newClient, port, b));
            Assert.True(ReferenceEquals(replacement.Environment[ManagedRuntimeCredentials.KeyEnvironmentVariable],
                newClient.DefaultRequestHeaders.Authorization?.Parameter));
            Assert.True(ReferenceEquals(first.Environment[ManagedRuntimeCredentials.KeyEnvironmentVariable],
                oldClient.DefaultRequestHeaders.Authorization?.Parameter));
            ManagedRuntimeCredentials.RetireText();
            Assert.False(ManagedRuntimeCredentials.IsCurrentContextProbeCredential(port, b));
        }
        finally { ManagedRuntimeCredentials.ResetForTests(); }
    }

    private sealed record FixtureLaunch(int Identity);

    private sealed class PropsHandler : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Func<CancellationToken, Task<HttpResponseMessage>> Read { get; set; } = _ => Task.FromResult(Props(4_096));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/props", request.RequestUri?.AbsolutePath);
            return Read(cancellationToken);
        }
    }

    private static HttpResponseMessage Props(int tokens) => new(HttpStatusCode.OK)
    {
        Content = JsonContent("{\"n_ctx\":" + tokens + "}")
    };
    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");
}
