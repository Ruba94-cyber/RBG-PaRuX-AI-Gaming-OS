using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechPcmWavStreamWriterTests
{
    [Fact]
    public async Task Writes_valid_wav_from_multiple_incremental_pcm_frames()
    {
        string directory = CreateTempDirectory();
        try
        {
            string path = Path.Combine(directory, "speech.wav");
            byte[] pcmA = { 0x01, 0x00, 0xFE, 0xFF };
            byte[] pcmB = { 0x10, 0x00, 0x20, 0x00 };
            byte[] allPcm = pcmA.Concat(pcmB).ToArray();
            long reportedBytes = 0;

            SpeechPcmWavStreamResult result = await SpeechPcmWavStreamWriter.WriteAsync(
                Frames(Start(), Audio(pcmA, 2), Audio(pcmB, 2), Done(4d / 24_000, 4)),
                path,
                CancellationToken.None,
                new InlineProgress<long>(value => reportedBytes = value));

            byte[] wav = await File.ReadAllBytesAsync(path);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
            Assert.Equal((uint)(wav.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
            Assert.Equal((uint)16, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16, 4)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
            Assert.Equal((uint)24_000, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
            Assert.Equal((uint)48_000, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28, 4)));
            Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32, 2)));
            Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
            Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
            Assert.Equal((uint)allPcm.Length, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));
            Assert.Equal(allPcm, wav.AsSpan(44).ToArray());
            Assert.Equal(allPcm.Length, reportedBytes);
            Assert.Equal(allPcm.Length, result.DataBytes);
            Assert.Equal(allPcm.Length + 44L, result.FileBytes);
            Assert.Equal(4d / 24_000, result.DurationSeconds);
            Assert.Null(result.Timeline);
        }
        finally { DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task Saved_timeline_tracks_exact_intervals_across_chunks_without_changing_written_pcm()
    {
        using var root = new OwnedFixture();
        byte[] first = new byte[23_999 * 2];
        byte[] next = new byte[(24_000 + 4) * 2];
        BinaryPrimitives.WriteInt16LittleEndian(next, -8192); // Last sample in section 0.
        BinaryPrimitives.WriteInt16LittleEndian(next.AsSpan(2), short.MinValue); // First in section 1.
        int samples = first.Length / 2 + next.Length / 2;
        var result = await SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio(first, first.Length / 2), Audio(next, next.Length / 2), Done(0, samples)),
            root.Pathname, default, captureTimeline: true);
        var timeline = Assert.IsType<SpeechPcmTimeline>(result.Timeline);
        Assert.Equal(24_000, timeline.Rate);
        Assert.Collection(timeline.Sections,
            first => Assert.Equal(new SpeechPcmTimeline.Segment(0, 24_000, 8192), first),
            second => Assert.Equal(new SpeechPcmTimeline.Segment(24_000, 48_000, 32768), second),
            last =>
            {
                Assert.Equal(new SpeechPcmTimeline.Segment(48_000, samples, 0), last);
                Assert.Null(last.PeakDbfs);
            });
        Assert.Equal(first.Concat(next).ToArray(), (await File.ReadAllBytesAsync(root.Pathname))[44..]);
    }

    [Fact]
    public void Overlong_or_unknown_rate_timeline_refuses_to_present_a_prefix()
    {
        var longReview = new SpeechPcmTimeline.Collector(16_000);
        byte[] sec = new byte[16_000 * 2];
        for (int i = 0; i < SpeechPcmTimeline.MaximumSeconds; i++) longReview.Observe(sec);
        Assert.Equal(SpeechPcmTimeline.MaximumSeconds, longReview.Complete()!.Sections.Count);
        longReview.Observe(new byte[2]);
        Assert.Null(longReview.Complete());
        var unknown = new SpeechPcmTimeline.Collector(32_000);
        unknown.Observe(sec);
        Assert.Null(unknown.Complete());
    }

    [Fact]
    public async Task Timeline_does_not_make_an_incomplete_stream_a_saved_output()
    {
        using var root = new OwnedFixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio([0, 0], 1)), root.Pathname, default, captureTimeline: true));
        Assert.False(File.Exists(root.Pathname));
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(0, 0.00017)]
    [InlineData(4, 0.00017)]
    public async Task Legacy_or_rounded_summary_reports_duration_from_saved_samples(int totalSamples, double duration)
    {
        using var root = new OwnedFixture();
        byte[] pcm = [1, 0, 2, 0, 3, 0, 4, 0];
        var result = await SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio(pcm, 4), Done(duration, totalSamples)), root.Pathname, default);

        Assert.Equal(4d / 24_000, result.DurationSeconds);
        byte[] wav = await File.ReadAllBytesAsync(root.Pathname);
        Assert.Equal(pcm, wav.AsSpan(44).ToArray());
        Assert.Equal(new[] { root.Pathname }, Directory.GetFiles(root.DirectoryName));
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(5, 0)]
    [InlineData(-1, 0)]
    [InlineData(4, 0.5)]
    [InlineData(0, 5d / 24_000)]
    [InlineData(0, -0.5)]
    public async Task Contradictory_terminal_summary_leaves_no_artifact_or_staging(
        int totalSamples, double duration)
    {
        using var root = new OwnedFixture();
        bool reachedPublication = false;
        Exception? error = await Record.ExceptionAsync(() => SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio([1, 0, 2, 0, 3, 0, 4, 0], 4), Done(duration, totalSamples)),
            root.Pathname, default, ensureCapacity: _ => reachedPublication = true));
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
        Assert.False(reachedPublication);
        Assert.IsType<InvalidDataException>(error);
    }

    [Fact]
    public async Task Writes_audio_before_waiting_for_the_terminal_frame()
    {
        string directory = CreateTempDirectory();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var audioWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string path = Path.Combine(directory, "speech.wav");

        async IAsyncEnumerable<SpeechStreamFrame> GatedFrames([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return Start();
            yield return Audio(new byte[] { 0x01, 0x00 }, 1);
            await allowDone.Task.WaitAsync(ct);
            yield return Done(1d / 24_000);
        }

        try
        {
            Task<SpeechPcmWavStreamResult> write = SpeechPcmWavStreamWriter.WriteAsync(
                GatedFrames(cancellation.Token),
                path,
                cancellation.Token,
                new InlineProgress<long>(_ => audioWritten.TrySetResult(true)));

            await audioWritten.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(write.IsCompleted);
            allowDone.TrySetResult(true);
            await write.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(File.Exists(path));
        }
        finally
        {
            allowDone.TrySetResult(true);
            DeleteTempDirectory(directory);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Error_or_truncated_stream_never_exposes_a_partial_wav(bool emitError)
    {
        string directory = CreateTempDirectory();
        string path = Path.Combine(directory, "speech.wav");
        try
        {
            IAsyncEnumerable<SpeechStreamFrame> frames = emitError
                ? Frames(Start(), Audio(new byte[] { 0x01, 0x00 }, 1), Error("worker failed"))
                : Frames(Start(), Audio(new byte[] { 0x01, 0x00 }, 1));

            await Assert.ThrowsAsync<InvalidDataException>(() => SpeechPcmWavStreamWriter.WriteAsync(
                frames,
                path,
                CancellationToken.None));

            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        }
        finally { DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task Empty_success_frame_is_rejected_without_an_artifact()
    {
        string directory = CreateTempDirectory();
        string path = Path.Combine(directory, "speech.wav");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => SpeechPcmWavStreamWriter.WriteAsync(
                Frames(Start(), Done(0)),
                path,
                CancellationToken.None));

            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        }
        finally { DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task Cancellation_removes_partial_output_and_propagates()
    {
        string directory = CreateTempDirectory();
        string path = Path.Combine(directory, "speech.wav");
        using var cancellation = new CancellationTokenSource();
        var audioWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<SpeechStreamFrame> NeverCompletes([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return Start();
            yield return Audio(new byte[] { 0x01, 0x00 }, 1);
            audioWritten.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        try
        {
            Task<SpeechPcmWavStreamResult> write = SpeechPcmWavStreamWriter.WriteAsync(
                NeverCompletes(cancellation.Token),
                path,
                cancellation.Token);
            await audioWritten.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            Assert.False(File.Exists(path));
            Assert.Empty(Directory.GetFiles(directory, "*.partial"));
        }
        finally { DeleteTempDirectory(directory); }
    }

    [Fact]
    public async Task Quota_refusal_keeps_the_final_name_unpublished_and_removes_only_the_staging_file()
    {
        using var root = new OwnedFixture();
        await Assert.ThrowsAsync<IOException>(() => SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio([0x01, 0x00], 1), Done(0)), root.Pathname, default,
            ensureCapacity: bytes =>
            {
                Assert.Equal(46, bytes);
                Assert.False(File.Exists(root.Pathname));
                throw new IOException("Synthetic quota refusal.");
            }));
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task Cancellation_during_prepublication_admission_leaves_no_copy()
    {
        using var root = new OwnedFixture();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio([0x01, 0x00], 1), Done(0)), root.Pathname, cancellation.Token,
            ensureCapacity: _ => cancellation.Cancel()));
        Assert.Empty(Directory.GetFiles(root.DirectoryName));
    }

    [Fact]
    public async Task A_new_destination_collision_preserves_its_contents_and_never_uses_it_as_the_result()
    {
        using var root = new OwnedFixture();
        byte[] other = [0xA1, 0xB2, 0xC3];
        await Assert.ThrowsAnyAsync<IOException>(() => SpeechPcmWavStreamWriter.WriteAsync(
            Frames(Start(), Audio([0x01, 0x00], 1), Done(0)), root.Pathname, default,
            ensureCapacity: _ => File.WriteAllBytes(root.Pathname, other)));
        Assert.Equal(other, await File.ReadAllBytesAsync(root.Pathname));
        Assert.Equal(new[] { root.Pathname }, Directory.GetFiles(root.DirectoryName));
    }

    private sealed class OwnedFixture : IDisposable
    {
        public string DirectoryName { get; } = CreateTempDirectory();
        public string Pathname => Path.Combine(DirectoryName, "speech.wav");
        public void Dispose() => DeleteTempDirectory(DirectoryName);
    }

    private static SpeechStreamFrame Start() => new() { Type = "start", RequestId = "test", Sequence = 0 };

    private static SpeechStreamFrame Audio(byte[] pcm, int samples) => new()
    {
        Type = "audio",
        RequestId = "test",
        Sequence = 1,
        Base64Data = Convert.ToBase64String(pcm),
        Samples = samples
    };

    private static SpeechStreamFrame Done(double duration, int samples = 0) => new()
    {
        Type = "done",
        RequestId = "test",
        Sequence = 2,
        Samples = samples,
        DurationSeconds = duration
    };

    private static SpeechStreamFrame Error(string detail) => new()
    {
        Type = "error",
        RequestId = "test",
        Sequence = 2,
        Error = detail
    };

    private static async IAsyncEnumerable<SpeechStreamFrame> Frames(params SpeechStreamFrame[] frames)
    {
        foreach (SpeechStreamFrame frame in frames) yield return frame;
        await Task.CompletedTask;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "parux-speech-stream-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

public sealed class SpeechSavedPeakReviewTests
{
    [Fact]
    public void Highest_pcm_peak_selects_first_exact_interval_across_chunk_boundaries()
    {
        const int rate = 16_000;
        var collector = new SpeechPcmTimeline.Collector(rate);
        byte[] firstPart = new byte[(rate - 1) * 2];
        BinaryPrimitives.WriteInt16LittleEndian(firstPart, 12_000);
        collector.Observe(firstPart);
        byte[] rest = new byte[(rate + 2) * 2];
        BinaryPrimitives.WriteInt16LittleEndian(rest.AsSpan(2), short.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(rest.AsSpan((rate + 1) * 2), short.MinValue);
        collector.Observe(rest);

        var timeline = Assert.IsType<SpeechPcmTimeline>(collector.Complete());
        Assert.Equal(1, timeline.HighestSamplePeakIndex());
        Assert.Equal(new[] { 12_000, 32_768, 32_768 }, timeline.Sections.Select(section => section.Peak));
        Assert.Equal(new SpeechPcmTimeline.Segment(rate * 2, rate * 2 + 1, 32_768), timeline.Sections[2]);
    }

    [Fact]
    public void All_zero_intervals_have_no_peak_to_jump_to()
    {
        var collector = new SpeechPcmTimeline.Collector(16_000);
        collector.Observe(new byte[2]);
        Assert.Null(Assert.IsType<SpeechPcmTimeline>(collector.Complete()).HighestSamplePeakIndex());
    }

    [Fact]
    public void Jump_uses_the_owned_existing_review_without_starting_playback_or_opening_files()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.SpeechTimeline.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Create_TTS_ReviewHighestSamplePeak", view);
        int start = view.IndexOf("private void SelectHighestSpeechPeak()", StringComparison.Ordinal);
        int end = view.IndexOf("private void ShowSpeechInterval()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string flow = view[start..end];
        Assert.Contains("IsCurrentTranscriptionVisit(_speechTimelineVisit)", flow);
        Assert.Contains("_speechTimelineSection.Items.Count != exact.Sections.Count", flow);
        Assert.Contains("_speechTimelineSection.SelectedIndex = index;", flow);
        Assert.Contains("ShowSpeechInterval();", flow);
        Assert.DoesNotContain("File.", flow);
        Assert.DoesNotContain("Play(", flow);
    }
}
