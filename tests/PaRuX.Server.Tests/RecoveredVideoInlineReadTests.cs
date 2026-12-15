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
        Assert.Contains("ReadRecoveredVideoInlineAsync(stream, ct)", collect);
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
