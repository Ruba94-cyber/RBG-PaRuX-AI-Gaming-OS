using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CompletedMediaArtifactTests
{
    [Theory]
    [InlineData(0L, 3L, false)]
    [InlineData(4L, 3L, true)]
    [InlineData(513L * 1024 * 1024, 8L * 1024 * 1024 * 1024, true)]
    public async Task Empty_and_over_budget_artifacts_fail_before_any_payload_read(long length, long limit, bool budget)
    {
        using var stream = new NoPayloadProbe(length);
        if (budget)
            await Assert.ThrowsAsync<InvalidOperationException>(() => CompletedMediaArtifact.ReadAsync(stream, limit, false, CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => CompletedMediaArtifact.ReadAsync(stream, limit, false, CancellationToken.None));
        Assert.False(stream.ReadAttempted);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_growing_or_truncated_artifact_cannot_publish_its_prefix(int observedSize)
    {
        using var stream = new LengthObservation(new byte[] { 1, 2, 3 }, observedSize);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CompletedMediaArtifact.ReadAsync(stream, 4, false, CancellationToken.None));
    }

    [Fact]
    public async Task Exceeding_the_budget_cannot_be_hidden_by_a_shorter_stale_size()
    {
        using var stream = new LengthObservation(new byte[] { 1, 2, 3, 4, 5 }, 3);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CompletedMediaArtifact.ReadAsync(stream, 3, false, CancellationToken.None));
        Assert.Equal(4L, stream.Position); // at most one byte past the admitted length
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Output_is_the_exact_bounded_bytes_and_only_built_in_video_requires_mp4(bool video)
    {
        byte[] content = video ? Mp4() : Encoding.ASCII.GetBytes("test-media");
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-completed-media-");
        try
        {
            string path = Path.Combine(temp.FullName, video ? "synthetic.mp4" : "synthetic.png");
            File.WriteAllBytes(path, content);
            Assert.Equal(content, await CompletedMediaArtifact.ReadFileAsync(path, content.Length, video, CancellationToken.None));
            if (video)
            {
                File.WriteAllBytes(path, content[..^1]);
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    CompletedMediaArtifact.ReadFileAsync(path, content.Length, true, CancellationToken.None));
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("missing-movie")]
    [InlineData("empty-media")]
    [InlineData("trailer")]
    public async Task Unfinished_video_never_becomes_a_completed_inline_output(string defect)
    {
        using var stream = new MemoryStream(Mp4(defect));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CompletedMediaArtifact.ReadAsync(stream, stream.Length, true, CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_before_admission_does_not_read_output()
    {
        using var stream = new NoPayloadProbe(3);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            CompletedMediaArtifact.ReadAsync(stream, 3, false, stop.Token));
        Assert.False(stream.ReadAttempted);
    }

    [Fact]
    public void Live_builtin_video_and_story_receipts_share_the_bounded_inline_result_bytes()
    {
        const string relative = "src/PaRuX.Server/MediaGenerationService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int final = view.IndexOf("progress?.Report((\"Finalizing media\"", StringComparison.Ordinal);
        int admitted = view.IndexOf("CompletedMediaArtifact.ReadFileAsync(result.Path, maxArtifactBytes,", final, StringComparison.Ordinal);
        int bytes = view.IndexOf("Convert.ToBase64String(bytes)", final, StringComparison.Ordinal);
        int story = view.IndexOf("StoryClipProvenance.RecordOutput(asset, result.Path, bytes", final, StringComparison.Ordinal);
        Assert.True(final >= 0 && admitted > final && bytes > admitted && story > bytes);
        Assert.Contains("requireMp4: type == \"video\", runCt", view[admitted..bytes]);
        Assert.Contains("requirePng: type is \"image\" or \"edit\" or \"img2img\" or \"inpaint\" or \"upscale\"", view[admitted..bytes]);
        Assert.DoesNotContain("ReadAllBytesAsync", view[final..story]);
    }

    [Theory]
    [InlineData("non-png")]
    [InlineData("header-only")]
    [InlineData("truncated")]
    [InlineData("trailing")]
    [InlineData("wrong-extension")]
    public async Task Built_in_still_refuses_incomplete_or_mislabeled_png_while_other_workflows_keep_their_bytes(string defect)
    {
        byte[] content = Png();
        content = defect switch
        {
            "non-png" => Encoding.ASCII.GetBytes("not a PNG"),
            "header-only" => content[..33],
            "truncated" => content[..^1],
            "trailing" => [.. content, 0],
            _ => content
        };
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-completed-still-");
        try
        {
            string path = Path.Combine(temp.FullName, defect == "wrong-extension" ? "still.webp" : "still.png");
            File.WriteAllBytes(path, content);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                CompletedMediaArtifact.ReadFileAsync(path, content.Length, false, CancellationToken.None, requirePng: true));
            Assert.Equal(content, await CompletedMediaArtifact.ReadFileAsync(path, content.Length, false, CancellationToken.None));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task Built_in_still_returns_the_exact_complete_png_bytes()
    {
        byte[] content = Png();
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-completed-still-");
        try
        {
            string path = Path.Combine(temp.FullName, "still.PNG");
            File.WriteAllBytes(path, content);
            Assert.Equal(content, await CompletedMediaArtifact.ReadFileAsync(path, content.Length, false, CancellationToken.None, requirePng: true));
        }
        finally { temp.Delete(recursive: true); }
    }

    private static byte[] Png() =>
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jf2sAAAAASUVORK5CYII=");

    private static byte[] Mp4(string defect = "")
    {
        using var stream = new MemoryStream();
        void Box(string type, int payloadBytes)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, 8 + payloadBytes);
            stream.Write(size);
            stream.Write(Encoding.ASCII.GetBytes(type));
            stream.Write(new byte[payloadBytes]);
        }
        Box("ftyp", 8);
        if (defect != "missing-movie") Box("moov", 8);
        Box("mdat", defect == "empty-media" ? 0 : 1);
        if (defect == "trailer") stream.WriteByte(0);
        return stream.ToArray();
    }

    private sealed class LengthObservation(byte[] bytes, int observed) : MemoryStream(bytes)
    {
        public override long Length => observed;
    }

    private sealed class NoPayloadProbe(long size) : MemoryStream
    {
        internal bool ReadAttempted;
        public override long Length => size;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempted = true;
            throw new InvalidOperationException("The budget check was bypassed.");
        }
    }
}
