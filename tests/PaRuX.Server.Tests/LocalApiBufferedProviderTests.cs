using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalApiBufferedProviderTests
{
    private const string Request = """{"model":"parux-main","messages":[{"role":"user","content":"inert text"}]}""";

    private static LocalApiServerService Service(HttpClient client) => new(
        new LocalRuntimeService(null!, new LocalAiProcessManager(0), new ExternalTextProviderService()),
        new FakeRoleRouter(), client, ownsRuntime: () => true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Oversized_buffered_completion_rejects_announced_or_incremental_bytes(bool announced)
    {
        int maximum = LocalApiServerService.MaximumBufferedProviderBytes;
        using var content = new IncrementalContent(maximum + 1, announced);
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.OK, content));

        var result = await Service(client).CompleteAsync(Request, default);

        Assert.Equal(502, result.StatusCode);
        Assert.Contains("8 MiB buffered completion limit", result.Body);
        Assert.Equal(announced ? 0 : maximum, content.BytesWritten);
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData("buffered", true)]
    [InlineData("buffered", false)]
    [InlineData("sse", false)]
    [InlineData("chunks", false)]
    public async Task Oversized_diagnostics_keep_upstream_status_and_do_not_start_a_stream(string path, bool announced)
    {
        int maximum = LocalApiServerService.MaximumProviderDiagnosticBytes;
        using var content = new IncrementalContent(maximum + 1, announced);
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.TooManyRequests, content));
        await using var output = new MemoryStream();
        bool started = false;

        var result = await Invoke(Service(client), path, output, () => started = true, default);

        Assert.Equal(429, result.StatusCode);
        Assert.Contains("64 KiB response limit", result.Body);
        Assert.Equal(announced ? 0 : maximum, content.BytesWritten);
        Assert.False(started);
        Assert.Equal(0, output.Length);
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData("buffered")]
    [InlineData("sse")]
    [InlineData("chunks")]
    public async Task Ordinary_small_diagnostic_retains_charset_text_without_stream_callbacks(string path)
    {
        const string text = """{"error":{"message":"réponse normale"}}""";
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.Conflict, Utf16(text)));
        await using var output = new MemoryStream();

        var result = await Invoke(Service(client), path, output, () => throw new InvalidOperationException("No streaming."),
            default);

        Assert.Equal(409, result.StatusCode);
        Assert.Equal(text, result.Body);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Ordinary_small_completion_rewrites_model_without_changing_decoded_payload()
    {
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.OK,
            Utf16("""{"model":"local-default","message":"Caffè ☕","choices":[]}""")));
        var result = await Service(client).CompleteAsync(Request, default);

        Assert.Equal(200, result.StatusCode);
        var decoded = JsonNode.Parse(result.Body)!;
        Assert.Equal("parux-main", decoded["model"]!.GetValue<string>());
        Assert.Equal("Caffè ☕", decoded["message"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("buffered", 200, 502)]
    [InlineData("buffered", 429, 502)]
    [InlineData("chunks", 429, 429)]
    public async Task Provider_deadline_still_applies_when_only_the_body_stalls(string path, int upstream, int expected)
    {
        using var body = new StalledContent();
        using var client = new HttpClient(new FixtureProvider((HttpStatusCode)upstream, body))
            { Timeout = TimeSpan.FromMilliseconds(350) };
        await using var output = new MemoryStream();

        var result = await Invoke(Service(client), path, output, () => throw new InvalidOperationException("No streaming."),
            default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(body.Entered.Task.IsCompletedSuccessfully);
        Assert.True(body.Canceled);
        Assert.True(body.Disposed);
        Assert.Equal(expected, result.StatusCode);
        Assert.Contains("timed out", result.Body);
    }

    [Theory]
    [InlineData("buffered")]
    [InlineData("sse")]
    [InlineData("chunks")]
    public async Task Caller_cancellation_is_not_reported_as_a_provider_failure(string path)
    {
        using var body = new StalledContent();
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.Conflict, body))
            { Timeout = Timeout.InfiniteTimeSpan };
        await using var output = new MemoryStream();
        using var stop = new CancellationTokenSource();
        Task<LocalApiCompletionResult> pending = Invoke(Service(client), path, output,
            () => throw new InvalidOperationException("No streaming."), stop.Token);
        await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(body.Canceled);
        Assert.True(body.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gateway_does_not_open_downstream_SSE_if_provider_stream_is_unavailable(bool throws)
    {
        using var content = new TestStreamContent(_ =>
        {
            if (throws) throw new IOException("private provider details");
            var unreadable = new MemoryStream();
            unreadable.Dispose();
            return Task.FromResult<Stream>(unreadable);
        });
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.OK, content));
        bool started = false;
        int chunks = 0;

        var result = await Service(client).StreamChunksAsync(Request,
            () => { started = true; return Task.CompletedTask; },
            _ => { chunks++; return Task.CompletedTask; }, default);

        Assert.Equal(502, result.StatusCode);
        Assert.Contains("response stream could not be opened", result.Body);
        Assert.DoesNotContain("private provider details", result.Body);
        Assert.False(started);
        Assert.Equal(0, chunks);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task Stream_opening_deadline_refuses_late_admission_and_disposes_the_opened_body()
    {
        var stream = new MemoryStream();
        using var content = new TestStreamContent(async ct =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return stream;
        });
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.OK, content))
            { Timeout = TimeSpan.FromMilliseconds(350) };
        bool started = false;
        var result = await Service(client).StreamChunksAsync(Request,
            () => { started = true; return Task.CompletedTask; }, _ => Task.CompletedTask, default)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(502, result.StatusCode);
        Assert.Contains("timed out", result.Body);
        Assert.False(started);
        Assert.True(content.Disposed);
        Assert.False(stream.CanRead);
    }

    [Fact]
    public async Task Successfully_opened_stream_can_read_chunks_after_opening_deadline_expires()
    {
        CancellationToken openingToken = default;
        using var content = new TestStreamContent(ct =>
        {
            openingToken = ct;
            return Task.FromResult<Stream>(new MemoryStream(
                Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}\n\ndata: [DONE]\n\n")));
        });
        using var client = new HttpClient(new FixtureProvider(HttpStatusCode.OK, content))
            { Timeout = TimeSpan.FromMilliseconds(350) };
        var events = new List<string?>();

        var result = await Service(client).StreamChunksAsync(Request,
            async () =>
            {
                Assert.True(openingToken.CanBeCanceled);
                using var observed = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = openingToken.Register(() => expired.TrySetResult());
                await expired.Task.WaitAsync(observed.Token);
                events.Add("start");
            },
            chunk => { events.Add(chunk.Text); return Task.CompletedTask; }, default);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal(new[] { "start", "hello" }, events);
        Assert.True(content.Disposed);
    }

    private static HttpContent Utf16(string text)
    {
        var content = new ByteArrayContent(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-16" };
        return content;
    }

    private static Task<LocalApiCompletionResult> Invoke(LocalApiServerService service, string path,
        Stream output, Action onStarted, CancellationToken ct) => path switch
    {
        "buffered" => service.CompleteAsync(Request, ct),
        "sse" => service.StreamAsync(Request.Insert(1, "\"stream\":true,"), output, ct),
        _ => service.StreamChunksAsync(Request, () => { onStarted(); return Task.CompletedTask; },
            _ => throw new InvalidOperationException("No streaming."), ct)
    };

    private sealed class FixtureProvider(HttpStatusCode status, HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private abstract class FixtureContent : HttpContent
    {
        public bool Disposed { get; private set; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Fixture requires the cancellable serializer.");
    }

    private sealed class IncrementalContent(int size, bool announce) : FixtureContent
    {
        public int BytesWritten { get; private set; }

        protected override bool TryComputeLength(out long length) { length = size; return announce; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            byte[] output = new byte[16 * 1024];
            Array.Fill(output, (byte)'x');
            while (BytesWritten < size)
            {
                int length = Math.Min(output.Length, size - BytesWritten);
                await stream.WriteAsync(output.AsMemory(0, length), ct);
                BytesWritten += length;
            }
        }
    }

    private sealed class TestStreamContent(Func<CancellationToken, Task<Stream>> open) : FixtureContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            open(cancellationToken);
    }

    private sealed class StalledContent : FixtureContent
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Canceled { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            Entered.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { Canceled = true; throw; }
        }
    }
}
