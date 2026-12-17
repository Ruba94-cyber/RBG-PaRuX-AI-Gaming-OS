using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechNdjsonTransportTests
{
    private const string Request = "fixture-turn";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SplitWireFramesReachWavWriterWithoutChangingBytesOrDuration()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string file = Path.Combine(directory, "inert-fixture.wav");
            byte[] pcm = [1, 2, 3, 4, 5, 6];
            using var stream = new SplitStream([.. "\r\n"u8, .. Frame(Start()), .. Frame(Audio(pcm)),
                .. Frame(Done(), "\r\n")], fragment: 3);
            var result = await SpeechPcmWavStreamWriter.WriteAsync(
                SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024), file, default);

            var wave = await File.ReadAllBytesAsync(file);
            Assert.Equal(pcm, wave[44..]);
            Assert.Equal(pcm.Length, result.DataBytes);
            Assert.Equal(3d / 24_000, result.DurationSeconds);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task AFullFrameMayUseItsEntireLimitButOneExtraByteIsRejectedBeforeMoreReads()
    {
        byte[] first = Frame(Start());
        int allowed = first.Length - 1;
        using var exact = new SplitStream([.. first, .. Frame(Done())], fragment: 25);
        await using (var frames = SpeechNdjsonTransport.ReadFramesAsync(exact, Request, allowed).GetAsyncEnumerator())
            Assert.True(await frames.MoveNextAsync());

        using var overlong = new SplitStream(Enumerable.Repeat((byte)' ', allowed + 500).ToArray(), fragment: 13);
        await using var refused = SpeechNdjsonTransport.ReadFramesAsync(overlong, Request, allowed).GetAsyncEnumerator();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => refused.MoveNextAsync().AsTask());
        Assert.Contains("byte limit", error.Message);
        Assert.Equal(allowed + 1, overlong.BytesDelivered);
        Assert.True(overlong.LargestRequest <= allowed + 1);
    }

    [Fact]
    public async Task InvalidUtf8InUnusedJsonPropertyIsRejectedEvenWhenSplit()
    {
        using var stream = new SplitStream([.. "{\"type\":\"start\",\"requestId\":\"fixture-turn\",\"sequence\":0,\"unused\":\""u8,
            0xc3, 0xff, .. "\"}\n"u8], fragment: 1);
        await using var reader = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EofWithoutFramedTerminalIsNeverSuccessful(bool unterminated)
    {
        byte[] bytes = Frame(Start());
        if (unterminated) bytes = [.. bytes, .. Frame(Done())[..^1]];
        using var stream = new SplitStream(bytes, fragment: 5);
        await using var reader = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
        Assert.Contains(unterminated ? "unterminated" : "terminal", failure.Message);
    }

    [Fact]
    public async Task TransportPausedAtYieldAndCancellationStopsBlockedByteRead()
    {
        byte[] wire = Frame(Start());
        using var stream = new SplitStream(wire, fragment: wire.Length, blockAfterEnd: true);
        using var owner = new CancellationTokenSource();
        await using var reader = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024, owner.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(1, stream.Reads);
        Assert.Equal(wire.Length, stream.BytesDelivered);
        // No read until a consuming playback pump asks for the next frame.
        var waiting = reader.MoveNextAsync().AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(2, stream.Reads);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData("other", 1, "audio")]
    [InlineData(Request, 2, "audio")]
    [InlineData(Request, 1, "start")]
    [InlineData(Request, 1, "unknown")]
    public async Task InvalidIdentitySequenceOrTypeNotDelivered(string request, int sequence, string type)
    {
        var wrong = new SpeechStreamFrame { Type = type, RequestId = request, Sequence = sequence };
        using var stream = new SplitStream([.. Frame(Start()), .. Frame(wrong)], fragment: 9);
        await using var reader = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData("implicit zero sequence")]
    [InlineData("quoted sequence")]
    [InlineData("aliased request identity")]
    [InlineData("duplicate request identity")]
    [InlineData("duplicate type")]
    [InlineData("escaped alias")]
    [InlineData("missing PCM rate")]
    [InlineData("missing PCM channels")]
    [InlineData("missing PCM format")]
    public async Task Start_is_not_an_identity_or_pcm_receipt_when_required_frame_metadata_is_ambiguous(string fault)
    {
        string json = "{\"type\":\"start\",\"requestId\":\"fixture-turn\",\"sequence\":0,"
            + "\"sampleRate\":24000,\"channels\":1,\"format\":\"pcm_s16le\"}";
        json = fault switch
        {
            "implicit zero sequence" => json.Replace("\"sequence\":0,", ""),
            "quoted sequence" => json.Replace("\"sequence\":0", "\"sequence\":\"0\""),
            "aliased request identity" => json.Replace("\"requestId\"", "\"RequestId\""),
            "duplicate request identity" => json.Insert(1, "\"requestId\":\"another-fixture\","),
            "duplicate type" => json.Insert(1, "\"type\":\"audio\","),
            "escaped alias" => json.Insert(1, "\"REQU\\u0065STID\":\"fixture-turn\","),
            "missing PCM rate" => json.Replace("\"sampleRate\":24000,", ""),
            "missing PCM channels" => json.Replace("\"channels\":1,", ""),
            "missing PCM format" => json.Replace(",\"format\":\"pcm_s16le\"", ""),
            _ => json
        };
        using var stream = new SplitStream(Encoding.UTF8.GetBytes(json + "\n"), fragment: 2);
        await using var frames = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidDataException>(() => frames.MoveNextAsync().AsTask());
    }

    [Theory]
    [InlineData("audio rate missing")]
    [InlineData("audio PCM repeated")]
    [InlineData("terminal total repeated")]
    [InlineData("terminal format missing")]
    public async Task Only_unambiguous_audio_and_completion_can_reach_the_consumer(string fault)
    {
        string audio = JsonSerializer.Serialize(Audio([1, 2]), Json);
        string done = JsonSerializer.Serialize(Done(), Json);
        bool audioIsValid = fault.StartsWith("terminal", StringComparison.Ordinal);
        switch (fault)
        {
            case "audio rate missing": audio = audio.Replace("\"sampleRate\":24000,", ""); break;
            case "audio PCM repeated": audio = audio.Insert(1, "\"base64Data\":\"AwQ=\","); break;
            case "terminal total repeated": done = done.Insert(1, "\"samples\":7,"); break;
            case "terminal format missing": done = done.Replace("\"format\":\"pcm_s16le\",", ""); break;
        }
        using var stream = new SplitStream([.. Frame(Start()), .. Encoding.UTF8.GetBytes(audio + "\n" + done + "\n")], fragment: 7);
        await using var frames = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal("start", frames.Current.Type);
        if (audioIsValid)
        {
            Assert.True(await frames.MoveNextAsync());
            Assert.Equal([1, 2], Convert.FromBase64String(frames.Current.Base64Data));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => frames.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task Explicit_zero_identity_and_old_omitted_terminal_totals_preserve_adjacent_pcm_and_unknown_metadata()
    {
        string done = "{\"type\":\"done\",\"requestId\":\"fixture-turn\",\"sequence\":2,"
            + "\"sampleRate\":24000,\"channels\":1,\"format\":\"pcm_s16le\",\"laterFeature\":{\"sequence\":6}}\n";
        using var stream = new SplitStream([.. Frame(Start()), .. Frame(Audio([1, 2])), .. Encoding.UTF8.GetBytes(done)], fragment: 1);
        await using var frames = SpeechNdjsonTransport.ReadFramesAsync(stream, Request, 1024).GetAsyncEnumerator();
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(0, frames.Current.Sequence);
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal([1, 2], Convert.FromBase64String(frames.Current.Base64Data));
        Assert.True(await frames.MoveNextAsync());
        Assert.Equal(0, frames.Current.Samples);
        Assert.Equal(0, frames.Current.DurationSeconds);
        Assert.False(await frames.MoveNextAsync());
    }

    private static SpeechStreamFrame Start() => new() { Type = "start", RequestId = Request };
    private static SpeechStreamFrame Audio(byte[] bytes) => new()
    {
        Type = "audio", RequestId = Request, Sequence = 1, Samples = bytes.Length / 2, Base64Data = Convert.ToBase64String(bytes)
    };
    private static SpeechStreamFrame Done() => new()
    {
        Type = "done", RequestId = Request, Sequence = 2, Samples = 3, DurationSeconds = 3d / 24_000
    };
    private static byte[] Frame(SpeechStreamFrame frame, string terminator = "\n") =>
        [.. JsonSerializer.SerializeToUtf8Bytes(frame, Json), .. Encoding.UTF8.GetBytes(terminator)];

    private sealed class SplitStream(byte[] data, int fragment, bool blockAfterEnd = false) : MemoryStream(data)
    {
        internal int BytesDelivered { get; private set; }
        internal int LargestRequest { get; private set; }
        internal int Reads { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ++Reads;
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            if (blockAfterEnd && Position == Length)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            int read = await base.ReadAsync(buffer[..Math.Min(fragment, buffer.Length)], cancellationToken);
            BytesDelivered += read;
            return read;
        }
    }
}
