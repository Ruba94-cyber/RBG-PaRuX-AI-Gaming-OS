using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VisionObservationReplyTests
{
    private static string Valid(string content = "\"A red detail.\"") =>
        "{\"model\":\"local-coder\",\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":" + content + "}}]}";

    [Theory]
    [InlineData(true, "A red detail.")]
    [InlineData(false, "Red\nBlue")]
    public async Task Production_reader_accepts_only_completed_bounded_whole_vision_text(bool single, string expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:19070");
        string input = single ? Valid() : Valid("[{\"type\":\"text\",\"text\":\"Red\"},{\"type\":\"text\",\"text\":\"Blue\"}]");
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        string actual = await VisionSubagentService.ReadVerifiedReplyAsync(request, (_, _) =>
            Task.FromResult(Response(bytes, declareLength: single)), () => true, 600, TimeSpan.FromSeconds(2), default);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("redirect")]
    [InlineData("range")]
    [InlineData("encoded")]
    [InlineData("wrong-type")]
    [InlineData("wrong-charset")]
    [InlineData("declared-large")]
    [InlineData("streamed-large")]
    [InlineData("wrong-length")]
    [InlineData("double-length")]
    [InlineData("wrong-model")]
    [InlineData("missing-model")]
    [InlineData("two-choices")]
    [InlineData("non-final")]
    [InlineData("duplicate-key")]
    [InlineData("tool")]
    [InlineData("refusal")]
    [InlineData("non-text-part")]
    [InlineData("utf8")]
    [InlineData("characters")]
    [InlineData("trailing")]
    [InlineData("changed-before-body")]
    [InlineData("changed-after-body")]
    public async Task Production_reader_never_returns_evidence_from_an_unverified_observation(string fault)
    {
        string input = fault switch
        {
            "wrong-model" => Valid().Replace("local-coder", "different", StringComparison.Ordinal),
            "missing-model" => Valid().Replace("\"model\":\"local-coder\",", "", StringComparison.Ordinal),
            "two-choices" => Valid()[..^2] + ",{\"finish_reason\":\"stop\"}]}",
            "non-final" => Valid().Replace("\"stop\"", "\"length\"", StringComparison.Ordinal),
            "duplicate-key" => Valid().Replace("\"role\":\"assistant\"", "\"role\":\"user\",\"role\":\"assistant\"", StringComparison.Ordinal),
            "tool" => Valid().Replace("\"role\":\"assistant\"", "\"role\":\"assistant\",\"tool_calls\":[{}]", StringComparison.Ordinal),
            "refusal" => Valid().Replace("\"role\":\"assistant\"", "\"role\":\"assistant\",\"refusal\":\"no\"", StringComparison.Ordinal),
            "non-text-part" => Valid("[{\"type\":\"image_url\",\"text\":\"Not text evidence\"}]"),
            "characters" => Valid("\"" + new string('x', 610) + "\""),
            "streamed-large" => Valid() + new string(' ', VisionSubagentService.MaximumReplyBytes),
            "trailing" => Valid() + "{}",
            "utf8" => Valid().Replace("red", "~", StringComparison.Ordinal),
            _ => Valid()
        };
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        if (fault == "utf8") bytes[Array.IndexOf(bytes, (byte)'~')] = 0xff;
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:19070");
        int checks = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => VisionSubagentService.ReadVerifiedReplyAsync(request, (_, _) =>
        {
            var response = Response(bytes, declareLength: fault is not ("double-length" or "streamed-large"));
            switch (fault)
            {
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "redirect": response.StatusCode = HttpStatusCode.TemporaryRedirect; break;
                case "range": response.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-5/6"); break;
                case "encoded": response.Content.Headers.TryAddWithoutValidation("Content-Encoding", "identity"); break;
                case "wrong-type": response.Content.Headers.ContentType!.MediaType = "text/plain"; break;
                case "wrong-charset": response.Content.Headers.ContentType!.CharSet = "latin1"; break;
                case "declared-large": response.Content.Headers.ContentLength = VisionSubagentService.MaximumReplyBytes + 1; break;
                case "wrong-length": response.Content.Headers.ContentLength = bytes.Length + 1; break;
                case "double-length": response.Content.Headers.TryAddWithoutValidation("Content-Length", ["100", "100"]); break;
            }
            return Task.FromResult(response);
        }, () => ++checks < (fault == "changed-before-body" ? 2 : fault == "changed-after-body" ? 3 : int.MaxValue),
            600, TimeSpan.FromSeconds(2), default));
        Assert.DoesNotContain("A red detail", error.Message);
    }

    [Fact]
    public async Task Refused_http_does_not_read_or_expose_error_body_and_old_turn_cannot_send()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:19070");
        int sends = 0;
        Task<HttpResponseMessage> Send(HttpRequestMessage _, CancellationToken __)
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            { Content = new StreamContent(new NoReadStream()) });
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => VisionSubagentService.ReadVerifiedReplyAsync(
            request, Send, () => false, 600, TimeSpan.FromSeconds(2), default));
        Assert.Equal(0, sends);
        await Assert.ThrowsAsync<InvalidOperationException>(() => VisionSubagentService.ReadVerifiedReplyAsync(
            request, Send, () => true, 600, TimeSpan.FromSeconds(2), default));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_read_budget_and_original_stop_cancel_the_body(bool userStop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:19070");
        using var stop = new CancellationTokenSource();
        Task<HttpResponseMessage> Send(HttpRequestMessage _, CancellationToken __)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new WaitingStream(userStop ? stop : null)) };
            response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
            return Task.FromResult(response);
        }
        Task<string> outcome = VisionSubagentService.ReadVerifiedReplyAsync(
            request, Send, () => true, 600, TimeSpan.FromMilliseconds(userStop ? 2000 : 60), stop.Token);
        if (userStop) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outcome);
        else Assert.Contains("timed out", (await Assert.ThrowsAsync<InvalidOperationException>(() => outcome)).Message);
    }

    private static HttpResponseMessage Response(byte[] bytes, bool declareLength)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(bytes)) };
        response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=utf-8");
        if (declareLength) response.Content.Headers.ContentLength = bytes.Length;
        return response;
    }

    private sealed class NoReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new Exception("Error response body must not be read.");
    }

    private sealed class WaitingStream(CancellationTokenSource? userStop) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            userStop?.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
