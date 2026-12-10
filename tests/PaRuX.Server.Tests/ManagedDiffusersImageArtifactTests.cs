using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedDiffusersImageArtifactTests
{
    // One fixed synthetic PNG. The Core check tests the envelope, not compressed pixels.
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l2cAAAAASUVORK5CYII=");

    [Fact]
    public void Accepts_exact_requested_dimensions_and_budget()
    {
        byte[] image = Png();
        ManagedDiffusersImageArtifact.RequireMatchingPng(image, 1, 1, image.Length);
    }

    [Fact]
    public void Refuses_wrong_dimensions_and_over_budget_bytes()
    {
        byte[] image = Png();
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(image, 2, 1, 1024));
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(image, 1, 1, image.Length - 1));
    }

    [Fact]
    public void Refuses_non_png_and_header_only_output()
    {
        byte[] image = Png();
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng("not an image"u8, 1, 1, 1024));
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(image[..33], 1, 1, 1024));
    }

    [Fact]
    public void Refuses_bad_header_truncated_chunks_and_trailing_bytes()
    {
        byte[] image = Png(), otherHeader = Png(), wrongLength = Png();
        otherHeader[12] = (byte)'X';
        wrongLength[11] = 12;
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(otherHeader, 1, 1, 1024));
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(wrongLength, 1, 1, 1024));
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(image[..^1], 1, 1, 1024));
        byte[] trailing = [.. image, 0];
        Assert.Throws<InvalidDataException>(() => ManagedDiffusersImageArtifact.RequireMatchingPng(trailing, 1, 1, 1024));
    }

    [Fact]
    public async Task Single_handle_reads_the_sampled_bytes_and_probes_exact_eof()
    {
        byte[] image = Png();
        using var stream = new SampledStream(image, image.Length);
        Assert.Equal(image, await ManagedDiffusersImageArtifact.ReadBoundedAsync(stream, image.Length, default));
        Assert.Equal(2, stream.ReadCalls);
    }

    [Fact]
    public async Task Invalid_length_nonseekable_and_nonzero_start_refuse_before_reading()
    {
        byte[] image = Png();
        using var tooLarge = new SampledStream(image, image.Length + 1);
        using var unrepresentable = new SampledStream(image, (long)Array.MaxLength + 1);
        using var nonseekable = new SampledStream(image, image.Length, canSeek: false);
        using var empty = new SampledStream([], 0);
        using var offStart = new SampledStream(image, image.Length) { Position = 1 };
        foreach (var stream in new[] { tooLarge, unrepresentable, nonseekable, empty, offStart })
        {
            long budget = ReferenceEquals(stream, unrepresentable) ? long.MaxValue : image.Length;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ManagedDiffusersImageArtifact.ReadBoundedAsync(stream, budget, default));
            Assert.Equal(0, stream.ReadCalls);
        }
    }

    [Fact]
    public async Task Growth_and_shrinkage_refuse_without_enlarging_the_destination()
    {
        byte[] image = Png();
        using var grown = new SampledStream([.. image, 1, 2, 3], image.Length);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedDiffusersImageArtifact.ReadBoundedAsync(grown, image.Length, default));
        Assert.Equal(image.Length + 1, grown.Position);
        using var shrunk = new SampledStream(image[..^1], image.Length);
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ManagedDiffusersImageArtifact.ReadBoundedAsync(shrunk, image.Length, default));
    }

    [Fact]
    public async Task Cancellation_before_allocation_and_during_the_eof_probe_never_returns_an_artifact()
    {
        byte[] image = Png();
        using var before = new CancellationTokenSource();
        before.Cancel();
        using var neverRead = new SampledStream(image, image.Length);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManagedDiffusersImageArtifact.ReadBoundedAsync(neverRead, image.Length, before.Token));
        Assert.Equal(0, neverRead.ReadCalls);

        using var during = new CancellationTokenSource();
        using var cancelled = new SampledStream(image, image.Length, onRead: call =>
        {
            if (call == 2) during.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManagedDiffusersImageArtifact.ReadBoundedAsync(cancelled, image.Length, during.Token));
        Assert.Equal(2, cancelled.ReadCalls);
    }

    [Fact]
    public async Task Missing_and_unreadable_paths_report_fixed_messages_without_path_or_inner_exception()
    {
        var owned = Directory.CreateTempSubdirectory("parux-diffusers-fixture-");
        try
        {
            string missing = Path.Combine(owned.FullName, "never-created.png");
            var absent = await Assert.ThrowsAsync<InvalidDataException>(() =>
                ManagedDiffusersImageArtifact.ReadBoundedAsync(missing, 1024, default));
            Assert.Equal("The Diffusers process completed without an output image.", absent.Message);
            Assert.Null(absent.InnerException);
            var unreadable = await Assert.ThrowsAsync<InvalidDataException>(() =>
                ManagedDiffusersImageArtifact.ReadBoundedAsync(owned.FullName, 1024, default));
            Assert.Equal("The Diffusers output image could not be opened or read.", unreadable.Message);
            Assert.Null(unreadable.InnerException);
        }
        finally { owned.Delete(); }
    }

    private sealed class SampledStream(byte[] bytes, long sampledLength, bool canSeek = true, Action<int>? onRead = null)
        : MemoryStream(bytes, writable: false)
    {
        internal int ReadCalls { get; private set; }
        public override long Length => sampledLength;
        public override bool CanSeek => canSeek;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            onRead?.Invoke(ReadCalls);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
