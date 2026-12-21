using System.Buffers.Binary;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecoveredVideoInlineReadTests
{
    [Fact]
    public async Task Exact_opened_size_returns_all_bytes_without_claiming_decode()
    {
        byte[] framed = [.. Header("ftyp", 16), .. new byte[8],
            .. Header("moov", 16), .. new byte[8], .. Header("mdat", 9), 1];
        using var stream = new ObservedStream(framed, framed.Length);
        Assert.Equal(framed, await MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
    }

    [Fact]
    public async Task Empty_output_is_not_a_completed_video()
    {
        using var stream = new ObservedStream([], 0);
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
        Assert.Equal(0, stream.Requested);
    }

    [Fact]
    public async Task Oversized_opened_artifact_stays_path_only_without_payload_read()
    {
        long length = MediaJobService.MaximumRecoveredArtifactBytes + 1;
        // File length spans a tail payload; the fixture supplies only the
        // headers the path-only inspection may actually read.
        byte[] headers = [.. Header("ftyp", 16), .. new byte[8],
            .. Header("moov", 16), .. new byte[8], .. Header("mdat", checked((uint)(length - 32)))];
        using var stream = new ObservedStream(headers, length);
        Assert.Null(await MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
        Assert.InRange(stream.Requested, 1, 24);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wrong_container_cannot_publish_an_inline_or_path_only_video(bool oversized)
    {
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        long length = oversized ? MediaJobService.MaximumRecoveredArtifactBytes + 1 : bytes.Length;
        using var stream = new ObservedStream(bytes, length);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
    }

    [Fact]
    public async Task Stable_file_size_does_not_hide_an_incomplete_box()
    {
        byte[] bytes = [.. Header("ftyp", 16), .. new byte[8],
            .. Header("moov", 16), .. new byte[8], .. Header("mdat", 20), 1];
        using var stream = new ObservedStream(bytes, bytes.Length);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
    }

    private static byte[] Header(string type, uint size)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, size);
        Encoding.ASCII.GetBytes(type, header.AsSpan(4));
        return header;
    }

    [Fact]
    public async Task Growing_artifact_may_only_read_one_extra_byte_and_cannot_complete()
    {
        using var stream = new ObservedStream([1, 2, 3, 4, 5, 6], 2);
        await Assert.ThrowsAsync<InvalidDataException>(() => MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
        Assert.Equal(3, stream.Requested);
    }

    [Fact]
    public async Task Truncated_artifact_cannot_publish_partial_bytes()
    {
        using var stream = new ObservedStream([1], 3);
        await Assert.ThrowsAsync<EndOfStreamException>(() => MediaJobService.ReadRecoveredVideoInlineAsync(stream, default));
        Assert.Equal(1, stream.Position);
    }

    [Fact]
    public async Task Cancellation_before_and_during_collection_does_not_publish()
    {
        using var retired = new CancellationTokenSource();
        retired.Cancel();
        using var before = new ObservedStream([1, 2], 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaJobService.ReadRecoveredVideoInlineAsync(before, retired.Token));
        Assert.Equal(0, before.Requested);

        using var life = new CancellationTokenSource();
        using var during = new ObservedStream([1, 2], 2) { AfterRead = life.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MediaJobService.ReadRecoveredVideoInlineAsync(during, life.Token));
        Assert.Equal(2, during.Requested);
    }

    [Theory]
    [InlineData(false, 72, true)]
    [InlineData(false, 71, false)]
    [InlineData(true, 72, true)]
    [InlineData(true, 73, false)]
    public async Task Recovered_assembly_admits_only_exact_declared_samples_in_the_returned_snapshot_or_held_stream(
        bool sparse, int samples, bool accepted)
    {
        byte[] joined = VideoConcatFileTests.Joined((uint)samples, (uint)samples);
        long length = sparse ? MediaJobService.MaximumRecoveredArtifactBytes + 1 : joined.Length;
        byte[] visible = joined;
        if (sparse)
        {
            // Place the original movie metadata before the unread sparse media
            // tail. This stream exposes only structural bytes to the reader.
            visible = [.. joined[..28], .. joined[(36 + samples)..],
                .. Header("mdat", checked((uint)(length - (joined.Length - 8 - samples))))];
            int chunkOffsets = visible.AsSpan().IndexOf("stco"u8);
            Assert.True(chunkOffsets > 0);
            BinaryPrimitives.WriteUInt32BigEndian(visible.AsSpan(chunkOffsets + 12), (uint)visible.Length);
        }
        using var stream = new ObservedStream(visible, length);
        if (!accepted)
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                MediaJobService.ReadRecoveredVideoInlineAsync(stream, default, expectedJoinedSamples: 72));
        else
        {
            byte[]? recovered = await MediaJobService.ReadRecoveredVideoInlineAsync(stream, default, expectedJoinedSamples: 72);
            if (sparse) Assert.Null(recovered);
            else Assert.Equal(joined, recovered);
        }
        if (sparse) Assert.InRange(stream.Requested, 1, visible.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovered_exact_count_cannot_certify_samples_pointing_into_the_media_header(bool sparse)
    {
        const int samples = 72;
        byte[] joined = VideoConcatFileTests.Joined(samples, samples);
        long length = sparse ? MediaJobService.MaximumRecoveredArtifactBytes + 1 : joined.Length;
        byte[] visible = sparse
            ? [.. joined[..28], .. joined[(36 + samples)..],
                .. Header("mdat", checked((uint)(length - (joined.Length - 8 - samples))))]
            : joined;
        int chunkOffsets = visible.AsSpan().IndexOf("stco"u8);
        Assert.True(chunkOffsets > 0);
        BinaryPrimitives.WriteUInt32BigEndian(visible.AsSpan(chunkOffsets + 12), sparse ? (uint)visible.Length - 1 : 35);
        using var stream = new ObservedStream(visible, length);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            MediaJobService.ReadRecoveredVideoInlineAsync(stream, default, expectedJoinedSamples: samples));
        if (sparse) Assert.InRange(stream.Requested, 1, visible.Length);
    }

    [Theory]
    [InlineData(true, "root/LOCALAI_VIDEOS", "root/LocalAI_videos", true)]
    [InlineData(false, "root/LOCALAI_VIDEOS", "root/LocalAI_videos", false)]
    [InlineData(false, "root/LocalAI_videos", "root/LocalAI_videos", true)]
    [InlineData(true, "different/LOCALAI_VIDEOS", "root/LocalAI_videos", false)]
    [InlineData(true, "ROOT/LOCALAI_VIDEOS", "root/LocalAI_videos", false)]
    [InlineData(true, "root/OTHER", "root/other", false)]
    public void Only_the_fixed_terminal_directory_alias_matches_under_the_same_canonical_parent(
        bool windows, string clipDirectory, string finalDirectory, bool expected)
    {
        string basePath = Path.GetTempPath();
        Assert.Equal(expected, MediaJobService.SharesRecoveredVideoDirectory(
            Path.GetFullPath(clipDirectory, basePath), Path.GetFullPath(finalDirectory, basePath), windows));
    }

    [Fact]
    public void Both_restart_paths_use_the_bounded_video_collector_before_completion()
    {
        const string relative = "src/PaRuX.Server/MediaJobService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int final = view.IndexOf("comfy.ValidateRecoveredVideoFinalPath(entry.Intent.VideoFinalPath)", StringComparison.Ordinal);
        int recovered = view.IndexOf("await CollectVideoOutputAsync(entry, finalPath, recoveryToken)", StringComparison.Ordinal);
        int complete = view.IndexOf("Complete(entry, recovered);", StringComparison.Ordinal);
        Assert.True(final >= 0 && recovered > final && complete > recovered);
        Assert.Contains("recoveryToken.ThrowIfCancellationRequested();", view[recovered..complete]);
        int reattach = view.IndexOf("string finalPath = await comfy.ResumeVideoAfterRestartAsync", StringComparison.Ordinal);
        Assert.True(reattach >= 0);
        Assert.Contains("return await CollectVideoOutputAsync(entry, finalPath, ct)", view[reattach..]);
        int collector = view.IndexOf("private static async Task<MediaAsset> CollectVideoOutputAsync(", StringComparison.Ordinal);
        Assert.True(collector >= 0);
        int end = view.IndexOf("private static MediaJobProvenance?", collector, StringComparison.Ordinal);
        Assert.True(end > collector);
        string collect = view[collector..end];
        Assert.Contains("ExpectedRecoveredJoinedSamples(entry.Intent, outputPath)", collect);
        Assert.Contains("ReadRecoveredVideoInlineAsync(stream, ct, expectedJoinedSamples)", collect);
        Assert.Contains("RequireCompleteMp4EnvelopeAsync(stream, ct, expectedJoinedSamples)", collect);
        Assert.Contains("RequireCompleteMp4EnvelopeAsync(snapshot, ct, expectedJoinedSamples)", collect);
        Assert.DoesNotContain("File.ReadAllBytes", collect);
        Assert.Contains("StoryClipProvenance.RecordOutput(asset, outputPath, bytes", collect);
    }

    private sealed class ObservedStream(byte[] bytes, long length) : MemoryStream(bytes, writable: false)
    {
        public int Requested { get; private set; }
        public Action? AfterRead { get; init; }
        public override long Length => length;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requested += buffer.Length;
            int count = base.Read(buffer.Span);
            AfterRead?.Invoke();
            return ValueTask.FromResult(count);
        }
    }
}
