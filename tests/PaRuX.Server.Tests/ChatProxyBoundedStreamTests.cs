using Microsoft.AspNetCore.Http;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatProxyBoundedStreamTests
{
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
}
