using System.Buffers.Binary;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryNarrationSamplePeakTests
{
    [Fact]
    public void Read_only_peak_includes_all_channels_and_distinguishes_full_scale_from_silence()
    {
        byte[] wav = MakeWav(24_000, 2, 2);
        wav.AsSpan(44).Clear();
        Assert.Null(StoryNarrationWav.InspectSignal(wav, default).PeakDbfs);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(46), -16_384);
        var half = StoryNarrationWav.InspectSignal(wav, default);
        Assert.Equal(16_384, half.PeakMagnitude);
        Assert.Equal(-6.0206, half.PeakDbfs!.Value, 4);
        Assert.Equal(0, half.FullScaleSampleCount);

        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(46), short.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(50), short.MaxValue);
        byte[] original = wav.ToArray();
        var full = StoryNarrationWav.InspectSignal(wav, default);
        Assert.Equal(32_768, full.PeakMagnitude);
        Assert.Equal(0d, full.PeakDbfs!.Value);
        Assert.Equal(2, full.FullScaleSampleCount);
        Assert.Equal(original, wav);
    }

    [Fact]
    public void Signal_boundaries_count_stereo_frames_and_do_not_mix_opposite_polarities()
    {
        byte[] wav = MakeWav(24_000, 2, 8);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + 2 * 4), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(46 + 2 * 4), -1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(46 + 5 * 4), 9);
        byte[] original = wav.ToArray();

        var signal = StoryNarrationWav.InspectSignal(wav, default);
        Assert.Equal((2, 6), signal.NonZeroSpan);
        Assert.Equal(2, signal.LeadingZeroFrames);
        Assert.Equal(2, signal.TrailingZeroFrames);
        Assert.Equal(6 / 24_000d, signal.Seconds(6));
        Assert.Equal(9, signal.PeakMagnitude);
        Assert.Equal(original, wav);
    }

    [Fact]
    public void All_zero_track_has_no_span_and_never_double_counts_zero_frames_as_two_bookends()
    {
        var signal = StoryNarrationWav.InspectSignal(MakeWav(16_000, 1, 25), default);
        Assert.Null(signal.NonZeroSpan);
        Assert.Null(signal.LeadingZeroFrames);
        Assert.Null(signal.TrailingZeroFrames);
        Assert.Equal(25, signal.Frames);
    }

    [Theory]
    [InlineData(0, 0, 4)]
    [InlineData(4, 4, 0)]
    public void Mono_first_and_last_sample_have_the_correct_exclusive_boundary(int frame, int leading, int trailing)
    {
        byte[] wav = MakeWav(44_100, 1, 5);
        // Even a single least-significant bit is non-zero. Do not invent an audibility threshold.
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + frame * 2), 1);
        var signal = StoryNarrationWav.InspectSignal(wav, default);
        Assert.Equal((frame, frame + 1), signal.NonZeroSpan);
        Assert.Equal(leading, signal.LeadingZeroFrames);
        Assert.Equal(trailing, signal.TrailingZeroFrames);
    }

    [Fact]
    public void Read_only_peak_refuses_noncanonical_bytes_and_obeys_cancellation()
    {
        byte[] wav = MakeWav(24_000, 1, 2, includeMetadata: true);
        Assert.Throws<InvalidDataException>(() => StoryNarrationWav.InspectSignal(wav, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => StoryNarrationWav.InspectSignal([], cts.Token));
    }

    [Fact]
    public void Chat_peak_uses_only_exact_verified_bytes_and_will_not_publish_after_a_retired_review()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryNarration.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int check = view.IndexOf("private async Task CheckStoryNarrationAsync(", StringComparison.Ordinal);
        int next = view.IndexOf("private async Task CopyStoryNarrationAsync(", check, StringComparison.Ordinal);
        string flow = view[check..next];
        int verify = flow.IndexOf("byte[] verified = await StoryNarrationWav.ReadVerifiedAsync(folder, receipt, cts.Token);", StringComparison.Ordinal);
        int inspect = flow.IndexOf("StoryNarrationWav.InspectSignal(verified, cts.Token)", StringComparison.Ordinal);
        int report = flow.IndexOf("Sample peak:", StringComparison.Ordinal);
        Assert.True(check >= 0 && next > check && verify >= 0 && inspect > verify && report > inspect);
        Assert.Contains("if (!OwnsCheck()) return;", flow[verify..inspect]);
        Assert.Contains("if (!OwnsCheck()) return;", flow[inspect..report]);
        Assert.Contains("persist: false", flow[report..]);
        Assert.Contains("No audible silence, loudness, clipping or fit to video was evaluated.", flow[report..]);
        Assert.Contains("Non-zero PCM spans", flow[inspect..report]);
        Assert.DoesNotContain("SaveAsync", flow);
    }

    private static byte[] MakeWav(int rate, int channels, int frames, bool includeMetadata = false)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(0); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)channels);
        writer.Write(rate); writer.Write(rate * channels * 2); writer.Write((ushort)(channels * 2)); writer.Write((ushort)16);
        if (includeMetadata)
        {
            writer.Write("LIST"u8); writer.Write(12); writer.Write("INFOprivate!"u8);
        }
        writer.Write("data"u8); writer.Write(frames * channels * 2); writer.Write(new byte[frames * channels * 2]);
        buffer.Position = 4;
        writer.Write((int)buffer.Length - 8);
        return buffer.ToArray();
    }

}
