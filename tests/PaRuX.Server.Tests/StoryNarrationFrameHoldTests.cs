using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryNarrationFrameHoldTests
{
    [Theory]
    [InlineData(12_000, 12)]
    [InlineData(12_001, 13)]
    [InlineData(19_501, 20)]
    [InlineData(24_000, 24)]
    public void ExplicitModeRoundsOnlyToTheFirstWholeFrameThatContainsTheExactSavedPcm(int samples, int expected)
    {
        var request = Request(samples);
        Assert.DoesNotContain("HoldLastFrameForNarration", JsonSerializer.Serialize(request));
        Assert.False(StoryNarrationTrack.Admit(request)!.HoldLastFrame);
        var opted = request with { HoldLastFrameForNarration = true };
        Assert.Contains("HoldLastFrameForNarration", JsonSerializer.Serialize(opted));
        var track = Assert.IsType<StoryNarrationTrack>(StoryNarrationTrack.Admit(opted));
        Assert.True(track.HoldLastFrame);
        Assert.Equal(expected, track.RequiredFramesAt24Fps(0));
        Assert.Equal(0, track.RequiredFramesAt24Fps(1));
    }

    [Fact]
    public async Task OptedNarrationWithoutExactVisualWitnessOrWithShorterWitnessCannotWritePartialAudio()
    {
        var track = StoryNarrationTrack.Admit(Request(12_001) with { HoldLastFrameForNarration = true })!;
        using var buffer = new MemoryStream();
        Task Resample(string _, string __, int ___, CancellationToken ____) =>
            throw new InvalidOperationException("The duration must refuse before opening a file or resampling.");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            track.AppendSceneAsync(0, 0, 500_000, "unused", buffer, Resample, default));
        await Assert.ThrowsAsync<StoryNarrationTooLongException>(() =>
            track.AppendSceneAsync(0, 0, 500_000, "unused", buffer, Resample, default, exactVideoFrames: 12));
        Assert.Equal(0, buffer.Length);
    }

    private static StoryNarratedExportRequest Request(int frames)
    {
        string Id() => Guid.NewGuid().ToString("N");
        string first = Id(), second = Id();
        var selection = new StoryClipCheckRequest(Id(), new[] { first, second }
            .Select(rev => new StoryClipCheckItem(Id(), rev, new string('A', 64), new string('B', 64))).ToList());
        const int rate = 24_000;
        using var wav = new MemoryStream();
        using var data = new BinaryWriter(wav);
        data.Write("RIFF"u8); data.Write(36 + frames * 2); data.Write("WAVEfmt "u8);
        data.Write(16); data.Write((short)1); data.Write((short)1); data.Write(rate);
        data.Write(rate * 2); data.Write((short)2); data.Write((short)16);
        data.Write("data"u8); data.Write(frames * 2);
        data.Write(new byte[frames * 2]);
        byte[] bytes = wav.ToArray();
        return new(selection, [new(first, Convert.ToHexString(SHA256.HashData(bytes)), bytes)]);
    }
}
