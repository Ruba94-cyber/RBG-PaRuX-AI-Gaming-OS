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
}
