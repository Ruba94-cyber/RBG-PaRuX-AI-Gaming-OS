using System.Net.WebSockets;
using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserCdpMessageBufferTests
{
    [Fact]
    public void Exact_limit_accepts_fragments_and_can_reset_for_the_next_message()
    {
        using var buffer = new BrowserCdpMessageBuffer(7);
        buffer.Append(WebSocketMessageType.Text, "{\"n\""u8);
        buffer.Append(WebSocketMessageType.Text, ":1}"u8);
        using (JsonDocument doc = buffer.Parse())
            Assert.Equal(1, doc.RootElement.GetProperty("n").GetInt32());
        buffer.Reset();
        buffer.Append(WebSocketMessageType.Text, "{}"u8);
        using JsonDocument next = buffer.Parse();
        Assert.Equal(JsonValueKind.Object, next.RootElement.ValueKind);
    }

    [Fact]
    public void Fragment_crossing_the_aggregate_limit_is_rejected_before_it_is_copied()
    {
        using var buffer = new BrowserCdpMessageBuffer(7);
        buffer.Append(WebSocketMessageType.Text, "{\"n\":1}"u8);
        Assert.Throws<InvalidDataException>(() => buffer.Append(WebSocketMessageType.Text, " "u8));
        using JsonDocument doc = buffer.Parse();
        Assert.Equal(1, doc.RootElement.GetProperty("n").GetInt32());
    }

    [Fact]
    public void Binary_frames_are_not_interpreted_as_control_messages()
    {
        using var buffer = new BrowserCdpMessageBuffer();
        Assert.Throws<InvalidDataException>(() => buffer.Append(WebSocketMessageType.Binary, "{}"u8));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"id":1,"id":2}""")]
    public void Invalid_or_ambiguous_envelopes_do_not_parse(string json)
    {
        using var buffer = new BrowserCdpMessageBuffer();
        buffer.Append(WebSocketMessageType.Text, System.Text.Encoding.UTF8.GetBytes(json));
        Exception? error = Record.Exception(() => { using JsonDocument doc = buffer.Parse(); });
        Assert.True(error is JsonException or InvalidDataException);
    }
}
