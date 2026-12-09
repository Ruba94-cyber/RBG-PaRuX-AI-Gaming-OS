using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReplyStreamReaderTests
{
    private const string Usage = """{"usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}""";

    [Fact]
    public async Task Incremental_usage_is_only_observable_after_framed_done_and_closed_transport()
    {
        using var source = new StringReader("data: " + Usage + "\r\n\r\n: keep alive\r\ndata: [DONE]\r\n\r\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage);
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(15, stream.CompletedUsage?.TotalTokens);
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: [DONE]")]
    public async Task Truncation_does_not_finalize_previously_reported_usage(string final)
    {
        using var source = new StringReader("data: " + Usage + "\n\n" + final);
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        var error = await Assert.ThrowsAsync<ChatReplyStreamException>(() =>
            stream.ReadPayloadAsync(CancellationToken.None).AsTask());

        Assert.Null(stream.CompletedUsage);
        Assert.Equal(ChatReplyStreamFailure.Incomplete, error.Failure);
    }

    [Theory]
    [InlineData("""{"error":{"message":"private provider diagnostic"}}""")]
    [InlineData("""{"\u0065rror":{"message":"private provider diagnostic"}}""")]
    public async Task A_provider_error_cannot_be_mistaken_for_a_successful_reply_even_if_core_appends_done(string errorFrame)
    {
        using var source = new StringReader("data: " + Usage + "\n\ndata: " + errorFrame + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        var error = await Assert.ThrowsAsync<ChatReplyStreamException>(() =>
            stream.ReadPayloadAsync(CancellationToken.None).AsTask());

        Assert.Null(stream.CompletedUsage);
        Assert.Equal(ChatReplyStreamFailure.ProviderError, error.Failure);
        Assert.DoesNotContain("private provider diagnostic", error.Message);
    }

    [Fact]
    public async Task A_payload_that_merely_contains_the_word_error_does_not_abort_the_reply()
    {
        const string content = """{"choices":[{"delta":{"content":"An \"error\" example."}}],"error":null}""";
        using var source = new StringReader("data: " + content + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(content, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage);
    }

    [Theory]
    [InlineData("engine_fallback")]
    [InlineData("cloud_fallback")]
    [InlineData("model_routed")]
    [InlineData("switched_uncensored")]
    public async Task Changed_routes_cannot_borrow_old_counts_or_use_control_metadata(string routeEvent)
    {
        string route = "{\"parux_event\":\"" + routeEvent + "\",\"usage\":{\"prompt_tokens\":999}}";
        const string final = """{"usage":{"completion_tokens":9}}""";
        using var source = new StringReader("data: " + Usage + "\n\ndata: " + route + "\n\ndata: " + final + "\n\ndata: [DONE]\n\n");
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(route, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Equal(final, await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(await stream.ReadPayloadAsync(CancellationToken.None));
        Assert.Null(stream.CompletedUsage?.PromptTokens);
        Assert.Equal(9, stream.CompletedUsage?.CompletionTokens);
    }

    [Fact]
    public async Task Cancellation_while_draining_after_done_does_not_publish_usage()
    {
        using var stop = new CancellationTokenSource();
        using var source = new CancelOnSecondRead("data: " + Usage + "\n\ndata: [DONE]\n\n", stop);
        var stream = new ChatReplyStreamReader(source);
        Assert.Equal(Usage, await stream.ReadPayloadAsync(stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadPayloadAsync(stop.Token).AsTask());
        Assert.Null(stream.CompletedUsage);
        await Assert.ThrowsAsync<ChatReplyStreamException>(() => stream.ReadPayloadAsync(CancellationToken.None).AsTask());
    }

    private sealed class CancelOnSecondRead(string payload, CancellationTokenSource stop) : TextReader
    {
        private bool _initialRead;
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_initialRead)
            {
                stop.Cancel();
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            _initialRead = true;
            payload.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(payload.Length);
        }
    }
}
