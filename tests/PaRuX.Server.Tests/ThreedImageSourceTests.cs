using System.Buffers.Binary;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ThreedImageSourceTests
{
    [Theory]
    [InlineData(6000, 6000, ".png")]
    [InlineData(512, 2, ".png")]
    [InlineData(10, -20, ".bmp")]
    public void Reads_source_format_from_bytes_and_accepts_bounded_mesh_dimensions(int width, int height, string extension)
    {
        byte[] source = extension == ".bmp" ? Bmp(width, height) : Png(width, height);
        ThreedImageSource result = ThreedImageSource.Read(Convert.ToBase64String(source));
        Assert.Equal(extension, result.Extension);
        Assert.Equal(source, result.Bytes);
    }

    [Theory]
    [InlineData(6001, 6000, "dimensions")]
    [InlineData(12_001, 48, "dimensions")]
    [InlineData(513, 2, "too narrow")]
    [InlineData(1, 2, "dimensions")]
    public void Refuses_out_of_bounds_pixels_or_a_raster_that_cannot_form_triangles(int width, int height, string reason)
    {
        var error = Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read(Convert.ToBase64String(Png(width, height))));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void Refuses_too_large_base64_before_decoding()
    {
        string payload = new('!', ThreedGenerateRequest.MaximumSourceBase64Characters + 1);
        Assert.Contains("16 MiB", Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read(payload)).Message);
    }

    [Fact]
    public void Refuses_truncated_unsigned_and_malformed_sources()
    {
        Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read("no-base64"));
        Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read(Convert.ToBase64String("GIF89a"u8)));
        Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read(Convert.ToBase64String(Bmp(800, int.MinValue))));
        Assert.Throws<InvalidDataException>(() => ThreedImageSource.Read(Convert.ToBase64String(Png(800, 600).AsSpan(0, 8))));
    }

    [Fact]
    public async Task Generation_refuses_invalid_source_before_runtime_admission()
    {
        string settings = Path.Combine(Path.GetTempPath(), "parux-3d-source-test-" + Guid.NewGuid().ToString("N"));
        var service = new ThreedService(new InternetSettingsService(settings));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.GenerateAsync(new ThreedGenerateRequest
        {
            SourceImageBase64 = Convert.ToBase64String("not an image"u8),
            FileName = "claimed.png"
        }, CancellationToken.None));
        Assert.Contains("accepts PNG", error.Message);
        Assert.False(Directory.Exists(settings));
    }

    private static byte[] Png(int width, int height)
    {
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    private static byte[] Bmp(int width, int height)
    {
        byte[] bytes = new byte[54];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        return bytes;
    }
}
