using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoStartImageUploadTests
{
    [Fact]
    public void Shared_desktop_limit_and_core_limit_cannot_diverge()
    {
        Assert.Equal(MediaStartImageValidator.MaximumBytes, VideoStartImageUpload.MaximumBytes);
        Assert.True(VideoStartImageUpload.IsAllowedSize(VideoStartImageUpload.MaximumBytes));
        Assert.False(VideoStartImageUpload.IsAllowedSize(VideoStartImageUpload.MaximumBytes + 1));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(VideoStartImageUpload.MaximumBytes + 1)]
    public async Task Empty_and_oversized_files_are_refused_before_payload_read(long length)
    {
        string path = Path.GetTempFileName();
        try
        {
            using (var file = File.OpenWrite(path)) file.SetLength(length);
            await Assert.ThrowsAsync<InvalidDataException>(() => VideoStartImageUpload.ReadPickedFileAsync(path, default));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Selected_image_bytes_are_preserved_exactly_and_pre_cancel_never_opens()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] expected = StartImageFixtures.Png(1280, 720);
            await File.WriteAllBytesAsync(path, expected);
            byte[] actual = await VideoStartImageUpload.ReadPickedFileAsync(path, default);
            Assert.Equal(expected, actual);
            MediaStartImageValidator.ValidateForVideo(actual, 1280, 720);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                VideoStartImageUpload.ReadPickedFileAsync(path + ".missing", new CancellationToken(canceled: true)));
        }
        finally { File.Delete(path); }
    }
}
