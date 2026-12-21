using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using static PaRuX.Server.ComfySavedOutputValidator;

namespace PaRuX.Server.Tests;

public sealed class OwnedComfyVideoHistoryTests
{
    private const string Id = "76e32d99-ac55-48ca-abe1-a98a7dd11b23";
    private const string Node = "11";
    private const string Url = "http://127.0.0.1:8188/history/" + Id;
    private const string Complete = """{"status":{"status_str":"success","completed":true},"outputs":{"11":{"images":[{"filename":"owned.mp4","subfolder":"clips","type":"output"}]}}}""";
    private static string Wrap(string row) => "{\"" + Id + "\":" + row + "}";

    [Theory]
    [InlineData("exact", "Complete")]
    [InlineData("typed-error", "Failed")]
    [InlineData("partial", "Pending")]
    [InlineData("truncated", "Pending")]
    [InlineData("missing-status", "Pending")]
    [InlineData("wrong-id", "Pending")]
    [InlineData("wrong-save-node", "Pending")]
    [InlineData("duplicate-id", "Pending")]
    [InlineData("duplicate-status", "Pending")]
    [InlineData("duplicate-field", "Pending")]
    [InlineData("bad-completed-type", "Pending")]
    [InlineData("contradictory", "Pending")]
    [InlineData("wrong-terminal-label", "Pending")]
    [InlineData("duplicate-save-node", "Pending")]
    [InlineData("two-saved-collections", "Pending")]
    [InlineData("typed-preview-and-output", "Complete")]
    [InlineData("one-preview", "Pending")]
    [InlineData("bad-output-type", "Pending")]
    [InlineData("missing-output-type", "Pending")]
    [InlineData("bad-filename-type", "Pending")]
    [InlineData("malformed-subfolder", "Pending")]
    public void ActualHistoryRequiresOneExactTypedTerminal(string mode, string expected)
    {
        string json = mode switch
        {
            "typed-error" => Wrap("""{"status":{"status_str":"error","completed":false,"messages":[["execution_error",{"exception_message":"untrusted detail"}]]}}"""),
            "partial" => "{}",
            "truncated" => Wrap(Complete)[..^3],
            "missing-status" => Wrap("{}"),
            "wrong-id" => "{\"another-job\":" + Complete + "}",
            "wrong-save-node" => Wrap(Complete.Replace("\"11\"", "\"33\"")),
            "duplicate-id" => Wrap(Complete)[..^1] + ",\"" + Id + "\":" + Complete + "}",
            "duplicate-status" => Wrap(Complete.Replace("\"status\":", "\"status\":null,\"status\":")),
            "duplicate-field" => Wrap(Complete.Replace("\"completed\":true", "\"completed\":false,\"completed\":true")),
            "bad-completed-type" => Wrap(Complete.Replace("\"completed\":true", "\"completed\":\"true\"")),
            "contradictory" => Wrap(Complete.Replace("\"success\"", "\"error\"")),
            "wrong-terminal-label" => Wrap(Complete.Replace("\"success\"", "\"running\"")),
            "duplicate-save-node" => Wrap(Complete.Replace("\"11\":", "\"11\":{},\"11\":")),
            "two-saved-collections" => Wrap(Complete.Replace("\"images\":[", "\"videos\":[{\"filename\":\"other.mp4\",\"subfolder\":\"clips\",\"type\":\"output\"}],\"images\":[")),
            "typed-preview-and-output" => Wrap(Complete.Replace("\"images\":[", "\"images\":[{\"type\":\"temp\"},")),
            "one-preview" => Wrap(Complete.Replace("\"type\":\"output\"", "\"type\":\"temp\"")),
            "bad-output-type" => Wrap(Complete.Replace("\"type\":\"output\"", "\"type\":false")),
            "missing-output-type" => Wrap(Complete.Replace(",\"type\":\"output\"", "")),
            "bad-filename-type" => Wrap(Complete.Replace("\"owned.mp4\"", "null")),
            "malformed-subfolder" => Wrap(Complete.Replace("\"clips\"", "[]")),
            _ => Wrap(Complete)
        };
        var evidence = ReadOwnedVideoHistory(Encoding.UTF8.GetBytes(json), Id, Node);
        Assert.Equal(expected, evidence.State.ToString());
        Assert.Equal(expected == "Complete" ? "owned.mp4" : null, evidence.Filename);
        Assert.Equal(expected == "Complete" ? "clips" : null, evidence.Subfolder);
    }

    [Fact]
    public async Task MalformedThenCompletedUseTheSameReadWithoutAHiddenRetry()
    {
        using var wire = new Replay((n, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(n == 1 ? Wrap("{") : Wrap(Complete)) }));
        using var client = new HttpClient(wire);
        Assert.Equal(HistoryState.Pending, (await Poll(client)).State);
        Assert.Equal(new[] { "GET " + Url }, wire.Requests);
        var completed = await Poll(client);
        Assert.Equal(HistoryState.Complete, completed.State);
        Assert.Equal(new[] { "GET " + Url, "GET " + Url }, wire.Requests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HangingHeadersOrBodyRespectPollBudgetWithoutMaskingCallerCancellation(bool body, bool callerCancels)
    {
        using var owner = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var wire = new Replay(async (_, ct) =>
        {
            if (body) return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TestStream(async (_, token) =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return 0;
                }))
            };
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var client = new HttpClient(wire) { Timeout = Timeout.InfiniteTimeSpan };
        var poll = ObserveOwnedVideoHistoryAsync(client, Url, Id, Node,
            callerCancels ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(150), owner.Token);
        if (callerCancels)
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        }
        else
            Assert.Equal(HistoryState.Pending, (await poll.WaitAsync(TimeSpan.FromSeconds(5))).State);
        Assert.Equal(new[] { "GET " + Url }, wire.Requests);
    }

    [Theory]
    [InlineData("declared-large", 0)]
    [InlineData("streamed-large", OwnedVideoHistoryMaxBytes + 1)]
    [InlineData("declared-incoherent", 7)]
    public async Task CapsActualBytesAndRejectsInconsistentLength(string mode, int expected)
    {
        int count = 0;
        using var wire = new Replay((_, _) =>
        {
            var stream = new TestStream((buffer, _) =>
            {
                int limit = mode == "declared-incoherent" ? 7 : OwnedVideoHistoryMaxBytes + 100;
                int take = Math.Min(buffer.Length, limit - count);
                buffer.Span[..take].Fill((byte)' ');
                count += take;
                return ValueTask.FromResult(take);
            });
            var content = new StreamContent(stream);
            if (mode == "declared-large") content.Headers.ContentLength = OwnedVideoHistoryMaxBytes + 1;
            if (mode == "declared-incoherent") content.Headers.ContentLength = 8;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var client = new HttpClient(wire);
        Assert.Equal(HistoryState.Pending, (await Poll(client)).State);
        Assert.Equal(expected, count);
        Assert.Single(wire.Requests);
    }

    [Fact]
    public void LegacySelectionStillUsesItsFirstOrdinaryImageWithoutAType()
    {
        using var legacy = JsonDocument.Parse("""{"images":[{"filename":"image.png"}]}""");
        Assert.True(TryFirstSavedMedia(legacy.RootElement, out var saved));
        Assert.Equal("image.png", saved.GetProperty("filename").GetString());
    }

    private static Task<OwnedVideoHistory> Poll(HttpClient client) => ObserveOwnedVideoHistoryAsync(
        client, Url, Id, Node, TimeSpan.FromSeconds(5), default);

    private sealed class Replay(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<string> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.Method.Method + " " + request.RequestUri);
            return send(Requests.Count, ct);
        }
    }

    private sealed class TestStream(Func<Memory<byte>, CancellationToken, ValueTask<int>> read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => read(buffer, ct);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
