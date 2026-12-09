using PaRuX.Intelligence;
using Microsoft.AspNetCore.Http;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatProxyBoundedStreamTests
{
    [Fact]
    public async Task Overlimit_provider_before_response_start_is_not_mislabeled_as_a_retryable_runtime_failure()
    {
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;

        await ChatProxyFailureResponse.WriteExceptionAsync(context.Response, new SseLineTooLongException(), default);

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.False(context.Response.Headers.ContainsKey("Retry-After"));
        using var body = System.Text.Json.JsonDocument.Parse(output.ToArray());
        Assert.Equal("provider_error", body.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Handoff_to_raw_forwarding_preserves_already_buffered_frames()
    {
        using var source = new StringReader("data: prefetched\r\n\r\ndata: next\r\n\r\ndata: [DONE]\r\n\r\n");
        var reader = new BoundedSseLineReader(source);
        Assert.Equal("data: prefetched", await reader.ReadLineAsync(default));
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;
        await ChatProxyService.PumpRawAsync(reader, context.Response, default);
        Assert.Equal("\ndata: next\n\ndata: [DONE]\n\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Raw_forwarding_refuses_an_ordinary_line_above_the_shared_budget_without_forwarding_it()
    {
        const string prefix = "data: first\n\n";
        const string header = "data: ";
        string large = header + new string('x', BoundedSseLineReader.MaximumLineCharacters - header.Length + 1);
        using var source = new StringReader(prefix + large + "\n\ndata: [DONE]\n\n");
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;
        await Assert.ThrowsAsync<SseLineTooLongException>(() => ChatProxyService.PumpRawAsync(source, context.Response, default));
        Assert.Equal(prefix, Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task Model_comparison_never_publishes_a_partial_or_failed_stream_as_a_valid_answer()
    {
        const string fragment = "data: {\"choices\":[{\"delta\":{\"content\":\"exact response\"}}]}\n\n";
        using var partial = new StringReader(fragment);
        await Assert.ThrowsAsync<IOException>(() => ChatProxyService.ReadComparisonReplyAsync(partial, default));

        const string terminal = "data: [DONE]\n\n";
        using var error = new StringReader(fragment + "data: {\"error\":{\"message\":\"inert failure\"}}\n\n" + terminal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChatProxyService.ReadComparisonReplyAsync(error, default));

        using var completed = new StringReader(fragment + terminal);
        Assert.Equal("exact response", await ChatProxyService.ReadComparisonReplyAsync(completed, default));
    }
    private const string PartialDelta = "data: {\"choices\":[{\"delta\":{\"content\":\"ordinary partial text\"}}]}";

    [Fact]
    public async Task Reader_distinguishes_real_delimiters_and_keeps_an_unterminated_eof_fragment()
    {
        using var source = OpenChunked("one\rtwo\r\nthree\nlast");
        var reader = new BoundedSseLineReader(source);
        Assert.Equal(new BoundedSseLineReader.SseLine("one", true), await reader.ReadFramedLineAsync(default));
        // The physical CRLF pair is split across source reads.
        Assert.Equal(new BoundedSseLineReader.SseLine("two", true), await reader.ReadFramedLineAsync(default));
        Assert.Equal(new BoundedSseLineReader.SseLine("three", true), await reader.ReadFramedLineAsync(default));
        Assert.Equal(new BoundedSseLineReader.SseLine("last", false), await reader.ReadFramedLineAsync(default));
        Assert.Null(await reader.ReadFramedLineAsync(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_and_fallback_forwarding_never_create_a_terminal_frame_from_an_eof_fragment(bool fallback)
    {
        using var source = OpenChunked(PartialDelta + "\r\n\r\ndata:\t[DONE] ");
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;

        await ForwardAsync(source, context.Response, fallback);

        Assert.Equal(PartialDelta + "\n\n", Encoding.UTF8.GetString(output.ToArray()));
        using var comparison = OpenChunked(PartialDelta + "\r\n\r\ndata:\t[DONE] ");
        await Assert.ThrowsAsync<IOException>(() => ChatProxyService.ReadComparisonReplyAsync(comparison, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_and_fallback_keep_final_useful_unterminated_delta_without_inventing_done(bool fallback)
    {
        using var source = OpenChunked(PartialDelta);
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;

        await ForwardAsync(source, context.Response, fallback);

        Assert.Equal(PartialDelta + "\n", Encoding.UTF8.GetString(output.ToArray()));
        using var comparison = OpenChunked(PartialDelta);
        await Assert.ThrowsAsync<IOException>(() => ChatProxyService.ReadComparisonReplyAsync(comparison, default));
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Real_final_line_delimiters_accept_done_even_without_a_further_empty_line(string delimiter)
    {
        string wire = PartialDelta + delimiter + delimiter + "data: [DONE]" + delimiter;
        using var comparison = OpenChunked(wire);
        Assert.Equal("ordinary partial text", await ChatProxyService.ReadComparisonReplyAsync(comparison, default));
        foreach (bool fallback in new[] { false, true })
        {
            using var source = OpenChunked(wire);
            var context = new DefaultHttpContext();
            await using var output = new MemoryStream();
            context.Response.Body = output;
            await ForwardAsync(source, context.Response, fallback);
            Assert.Equal(PartialDelta + "\n\ndata: [DONE]\n", Encoding.UTF8.GetString(output.ToArray()));
        }
    }

    [Fact]
    public async Task A_final_sentinel_is_not_framed_with_android_specific_whitespace()
    {
        using var source = OpenChunked("data:\u001c[DONE]\u001f");
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;

        await ForwardAsync(source, context.Response, fallback: false);

        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task Fallback_handoff_does_not_admit_a_buffered_unterminated_done()
    {
        const string comment = ": inert keep-alive\n";
        string prelude = string.Concat(Enumerable.Repeat(comment, ChatProxyService.MaxPendingRefusalLines + 1));
        using var source = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(prelude + PartialDelta + "\ndata: [DONE]")));
        var context = new DefaultHttpContext();
        await using var output = new MemoryStream();
        context.Response.Body = output;

        await ForwardAsync(source, context.Response, fallback: true);

        Assert.Equal(prelude + PartialDelta + "\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    private static Task ForwardAsync(TextReader reader, HttpResponse downstream, bool fallback) =>
        fallback ? ChatProxyService.StreamWithFallbackAsync(reader, downstream,
            _ => throw new InvalidOperationException("This inert stream must not escalate."), default)
            : ChatProxyService.PumpRawAsync(reader, downstream, default);

    private static StreamReader OpenChunked(string wire) =>
        new(new SingleByteStream(Encoding.UTF8.GetBytes(wire)), Encoding.UTF8);

    private sealed class SingleByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

}
