using System.Text.Json;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechWarmWorkerFramingTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task Readiness_and_multiple_responses_share_the_same_bounded_reader(string delimiter)
    {
        using var source = new StringReader(string.Join(delimiter,
            """{"ready":true}""", """{"ok":true,"text":"ciao"}""", """{"ok":true,"duration":2}""", ""));
        var reader = new BoundedSseLineReader(source);
        using var ready = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        using var text = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        using var voice = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.True(ready.RootElement.GetProperty("ready").GetBoolean());
        Assert.Equal("ciao", text.RootElement.GetProperty("text").GetString());
        Assert.Equal(2, voice.RootElement.GetProperty("duration").GetInt32());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"ready\":true}")]
    [InlineData("{\"ok\":true,\"text\":\"unfinished string\n")]
    [InlineData("[]\n")]
    [InlineData("{\"ok\":true,\"ok\":true}\n")]
    public async Task Empty_partial_or_ambiguous_frames_are_not_acknowledged(string wire)
    {
        using var source = new StringReader(wire);
        var reader = new BoundedSseLineReader(source);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None).AsTask());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task A_transcript_at_the_transport_limit_is_preserved_and_excess_is_refused(
        int excess, bool accepted)
    {
        const string prefix = "{\"ok\":true,\"text\":\"";
        const string suffix = "\"}";
        int length = BoundedSseLineReader.MaximumLineCharacters - prefix.Length - suffix.Length + excess;
        using var source = new StringReader(prefix + new string('a', length) + suffix + "\n");
        var reader = new BoundedSseLineReader(source);
        if (!accepted)
        {
            await Assert.ThrowsAsync<InvalidDataException>(
                () => SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None).AsTask());
            return;
        }
        using JsonDocument result = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.Equal(length, result.RootElement.GetProperty("text").GetString()!.Length);
    }

    [Fact]
    public async Task Cancellation_before_read_does_not_consume_readiness()
    {
        using var source = new StringReader("{\"ready\":true}\n");
        var reader = new BoundedSseLineReader(source);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SpeechWarmWorker.ReadOutputAsync(reader, new CancellationToken(true)).AsTask());
        using JsonDocument result = await SpeechWarmWorker.ReadOutputAsync(reader, CancellationToken.None);
        Assert.True(result.RootElement.GetProperty("ready").GetBoolean());
    }
}
