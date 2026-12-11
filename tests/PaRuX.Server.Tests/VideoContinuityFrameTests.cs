using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoContinuityFrameTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("parux-continuation-").FullName;
    private string Frame => Path.Combine(_scratch, "continuation.png");

    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l2cAAAAASUVORK5CYII=");

    [Fact]
    public async Task Bounded_exact_png_is_returned_without_resizing()
    {
        byte[] png = Png();
        await File.WriteAllBytesAsync(Frame, png);
        byte[] result = await VideoContinuityFrame.ReadAsync(Frame, default);
        Assert.Equal(png, result);
    }

    [Theory]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII=")]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAoAAAAFgAQAAAAADGvWRAAAAMklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvb2AAAdIANWAAAAAASUVORK5CYII=")]
    public async Task Continuation_can_use_a_native_png_when_decoder_dimensions_are_not_attested(string encoded)
    {
        // Genuine 1-bit grayscale images at 640x360 and 640x352, with valid PNG chunks and pixel data.
        // Wan admits 640x360 in the graph; this gate must not presume the decoder's returned size.
        byte[] png = Convert.FromBase64String(encoded);
        await File.WriteAllBytesAsync(Frame, png);
        Assert.Equal(png, await VideoContinuityFrame.ReadAsync(Frame, default));
    }

    [Theory]
    [InlineData("header-only")]
    [InlineData("missing-iend")]
    [InlineData("trailing-bytes")]
    [InlineData("invalid-format")]
    [InlineData("empty-file")]
    [InlineData("file-missing")]
    [InlineData("directory")]
    [InlineData("oversized-container")]
    public async Task Missing_or_mismatched_derived_frame_cannot_be_returned(string kind)
    {
        string path = Frame;
        byte[] png = Png();
        switch (kind)
        {
            case "header-only": await File.WriteAllBytesAsync(path, png[..33]); break;
            case "missing-iend": await File.WriteAllBytesAsync(path, png[..^12]); break;
            case "trailing-bytes": await File.WriteAllBytesAsync(path, [.. png, 1]); break;
            case "invalid-format": await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, 0xD9]); break;
            case "empty-file": await File.WriteAllBytesAsync(path, []); break;
            case "file-missing": break;
            case "directory": Directory.CreateDirectory(path); break;
            case "oversized-container":
                // Set length without reading or materializing the oversized body.
                using (FileStream oversized = File.Create(path))
                    oversized.SetLength(VideoStartImageUpload.MaximumBytes + 1);
                break;
            default: await File.WriteAllBytesAsync(path, png); break;
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            VideoContinuityFrame.ReadAsync(path, default));
        Assert.Contains("No next clip was submitted", error.Message);
    }

    [Fact]
    public async Task Cancelled_continuation_stays_cancelled_even_when_no_frame_exists()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VideoContinuityFrame.ReadAsync(Frame, cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
