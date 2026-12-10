using System.Reflection;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OllamaMultilineNativeEventTests
{
    private const string Multiline = "data: {\r\n" +
        "data: \"choices\":[{\"delta\":{\"content\":\"caffè \\ud83d\\ude80\"},\"finish_reason\":\"stop\"}],\r\n" +
        "data: \"usage\":{\"prompt_tokens\":8,\"completion_tokens\":3}\r\n" +
        "data: }\r\n";
    private const string SingleFinish = "data: {\"choices\":[{\"finish_reason\":\"stop\"}]}\n\n";
    private static readonly MethodInfo Pump = typeof(LocalApiServerService).GetMethod(
        "PumpSseAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

    [Fact]
    public async Task Fragmented_valid_multiline_event_waits_for_dispatch_and_preserves_usage()
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", false);
        using var transport = new HeldTransport(Multiline, "\r\ndata: [DONE]\r\n\r\n");
        using var source = new InertContent(transport);
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task pumping = FeedAsync(source, translator, true, token.Token);
        try
        {
            await transport.Waiting.Task.WaitAsync(token.Token);
            Assert.False(pumping.IsCompleted);
            Assert.Equal(0, output.Length);
        }
        finally { transport.Release.TrySetResult(); }
        await pumping;
        await translator.WriteDoneAsync(token.Token);
        JsonElement[] frames = Frames(output);
        Assert.Equal(2, frames.Length);
        Assert.Equal("caffè 🚀", frames[0].GetProperty("message").GetProperty("content").GetString());
        Assert.Equal("stop", frames[1].GetProperty("done_reason").GetString());
        Assert.Equal(8, frames[1].GetProperty("prompt_eval_count").GetInt32());
        Assert.Equal(3, frames[1].GetProperty("eval_count").GetInt32());
    }

    [Theory]
    [InlineData("event: unrelated\r\n" + Multiline + "\r\n")]
    [InlineData(Multiline + "event: unrelated\r\n\r\n")]
    [InlineData(Multiline)]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"first body\"},\"finish_reason\":\"stop\"}]}\n"
        + "data: {\"choices\":[{\"delta\":{\"content\":\"second body\"},\"finish_reason\":\"stop\"}]}\n\n")]
    public async Task Custom_incomplete_and_independent_bodies_cannot_publish_or_finish(string fixture)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", false);
        using var source = new StringContent(fixture, Encoding.UTF8, "text/event-stream");
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(source, translator, true));
        Assert.Contains("before the model finished", failure.Message);
        Assert.Equal(0, output.Length);
        using var control = new StringContent(SingleFinish, Encoding.UTF8, "text/event-stream");
        using var clean = new OllamaStreamTranslator(output, "example-model", false);
        await FeedAsync(control, clean, true);
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData("event: error\ndata: {\ndata: \"message\":\"private fixture\"}\n\n")]
    [InlineData("data: {\ndata: \"error\":{\"message\":\"private fixture\"},\ndata: \"choices\":[{\"finish_reason\":\"stop\"}]}\n\n")]
    [InlineData("data: {\ndata: \"choices\":[],\ndata: \"choices\":[{\"finish_reason\":\"stop\"}]}\n\n")]
    public async Task Structural_or_reported_error_in_a_joined_event_refuses_native_completion(string fixture)
    {
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", false);
        using var source = new StringContent(fixture, Encoding.UTF8, "text/event-stream");
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(source, translator, true));
        Assert.Equal("the model reported a streaming error", failure.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Overlong_multiline_native_event_is_refused_before_any_output()
    {
        string payload = "data: {\ndata: " + new string(' ', OllamaStreamTranslator.MaximumEventDataCharacters / 2)
            + "\ndata: " + new string(' ', OllamaStreamTranslator.MaximumEventDataCharacters / 2) + "\n\n";
        using var output = new MemoryStream();
        using var translator = new OllamaStreamTranslator(output, "example-model", false);
        using var source = new StringContent(payload, Encoding.UTF8, "text/event-stream");
        var failure = await Assert.ThrowsAsync<IOException>(() => FeedAsync(source, translator, true));
        Assert.Contains("oversized SSE message", failure.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Raw_proxy_neither_joins_nor_rewrites_multiline_json_fragments()
    {
        using var output = new MemoryStream();
        using var source = new StringContent(Multiline + "\r\n" + SingleFinish, Encoding.UTF8, "text/event-stream");
        await FeedAsync(source, output, false);
        Assert.Equal(Multiline.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n" + SingleFinish,
            Encoding.UTF8.GetString(output.ToArray()));
    }

    private static Task FeedAsync(HttpContent source, Stream output, bool native, CancellationToken token = default) =>
        (Task)Pump.Invoke(null, new object[] { source, output, "example-model", native, token })!;

    private static JsonElement[] Frames(MemoryStream output) =>
        Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }).ToArray();

    private sealed class InertContent(Stream stream) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(stream);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => Task.FromResult(stream);
        protected override Task SerializeToStreamAsync(Stream destination, TransportContext? context) =>
            throw new InvalidOperationException("The fixture must exercise the injected stream.");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class HeldTransport(string before, string after) : Stream
    {
        private readonly byte[] _before = Encoding.UTF8.GetBytes(before);
        private readonly byte[] _after = Encoding.UTF8.GetBytes(after);
        private int _beforeOffset;
        private int _afterOffset;
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_beforeOffset < _before.Length)
            {
                int count = Math.Min(1, buffer.Length);
                _before.AsMemory(_beforeOffset, count).CopyTo(buffer);
                _beforeOffset += count;
                return count;
            }
            Waiting.TrySetResult();
            await Release.Task.WaitAsync(token);
            int next = Math.Min(_after.Length - _afterOffset, buffer.Length);
            _after.AsMemory(_afterOffset, next).CopyTo(buffer);
            _afterOffset += next;
            return next;
        }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
