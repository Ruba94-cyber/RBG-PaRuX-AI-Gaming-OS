using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalGameTextureHeaderTests
{
    [Theory]
    [InlineData("DXT1")]
    [InlineData("DXT2")]
    [InlineData("DXT3")]
    [InlineData("DXT4")]
    [InlineData("DXT5")]
    public async Task Legacy_DDS_inspection_reads_only_the_fixed_header(string encoding)
    {
        using var source = new MemoryStream(Header(encoding, length: 192));
        DdsTextureHeader header = await LocalGameTextureHeader.InspectDdsAsync(source);
        Assert.Equal(new DdsTextureHeader(1024, 512, encoding), header);
        Assert.Equal(128, source.Position);
        Assert.True(source.CanRead);
    }

    [Theory]
    [InlineData("XZY1", true)]
    [InlineData("DXT1", false)]
    [InlineData("DX10", false)]
    public async Task Unknown_or_unflagged_format_does_not_claim_pixel_format(string encoding, bool fourCcFlag)
    {
        using var source = new MemoryStream(Header(encoding, length: 192, fourCcFlag));
        var header = await LocalGameTextureHeader.InspectDdsAsync(source);
        Assert.Null(header.RecognizedFormat);
        Assert.Equal((1024, 512), (header.Width, header.Height));
        Assert.Equal(128, source.Position);
    }

    [Fact]
    public async Task DX10_reads_only_extension_and_does_not_certify_the_pixel_format()
    {
        using var source = new MemoryStream(Header("DX10", length: 192));
        var header = await LocalGameTextureHeader.InspectDdsAsync(source);
        Assert.Null(header.RecognizedFormat);
        Assert.Equal(148, source.Position);
    }

    [Theory]
    [InlineData(0, 0)] // incorrect magic
    [InlineData(4, 123)]
    [InlineData(76, 31)]
    [InlineData(12, 0)]
    [InlineData(16, 0)]
    [InlineData(12, 16_385)]
    [InlineData(16, 16_385)]
    public async Task Invalid_header_or_out_of_policy_dimensions_read_no_payload(int offset, uint value)
    {
        byte[] bytes = Header("DX10", length: 192);
        Put(bytes, offset, value);
        using var source = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGameTextureHeader.InspectDdsAsync(source).AsTask());
        Assert.Equal(128, source.Position);
    }

    [Theory]
    [InlineData("DXT5", 127)]
    [InlineData("DX10", 128)]
    [InlineData("DX10", 147)]
    public async Task Incomplete_headers_are_refused(string encoding, int length)
    {
        using var source = new MemoryStream(Header(encoding, length: 192).AsSpan(0, length).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGameTextureHeader.InspectDdsAsync(source).AsTask());
    }

    [Fact]
    public async Task Cancelled_inspection_reads_no_bytes()
    {
        using var source = new MemoryStream(Header("DXT1", length: 128));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalGameTextureHeader.InspectDdsAsync(source, cancellation.Token).AsTask());
        Assert.Equal(0, source.Position);
    }

    [Theory]
    [InlineData(24, 0x00, 0)]
    [InlineData(24, 0x30, 7)]
    [InlineData(32, 0x20, 0)]
    [InlineData(32, 0x28, 255)]
    public async Task Tga_reports_plausible_structure_and_reads_only_eighteen_bytes(
        int bitsPerPixel, int descriptor, int imageIdLength)
    {
        using var source = new MemoryStream(TgaBytes(bitsPerPixel, descriptor, imageIdLength));
        var header = await LocalGameTextureHeader.InspectTgaAsync(source);
        Assert.Equal(new TgaTextureHeader(3, 2, bitsPerPixel), header);
        Assert.Equal(18, source.Position);
        Assert.True(source.CanRead);
    }

    [Theory]
    [InlineData(1, 1)] // declares a palette
    [InlineData(2, 10)] // compressed (not supported by this inspector)
    [InlineData(2, 3)] // grayscale (not supported by this inspector)
    [InlineData(2, 0)] // no image
    [InlineData(6, 1)] // claims palette metadata despite no color map
    [InlineData(12, 0)] // width zero
    [InlineData(15, 65)] // height exceeds inspection limit
    [InlineData(16, 16)] // unsupported pixel depth
    [InlineData(17, 0x40)] // reserved descriptor bit
    [InlineData(17, 8)] // incompatible attribute bit count in 24-bit layout
    public async Task Tga_refuses_layouts_outside_the_narrow_subset_without_reading_pixels(int offset, byte value)
    {
        byte[] bytes = TgaBytes(24, 0, 0);
        bytes[offset] = value;
        using var source = new MemoryStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGameTextureHeader.InspectTgaAsync(source).AsTask());
        Assert.Equal(18, source.Position);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(40)]
    public async Task Tga_refuses_short_header_or_insufficient_declared_image_length(int length)
    {
        byte[] fixture = TgaBytes(32, 8, 8);
        using var source = new MemoryStream(fixture.AsSpan(0, length).ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGameTextureHeader.InspectTgaAsync(source).AsTask());
        Assert.True(source.Position <= 18);
    }

    [Fact]
    public async Task Tga_compares_length_from_the_actual_header_offset()
    {
        byte[] fixture = TgaBytes(24, 0, 0);
        using var source = new MemoryStream(new byte[24 + fixture.Length - 1]);
        source.Position = 24;
        source.Write(fixture, 0, fixture.Length - 1);
        source.Position = 24;
        await Assert.ThrowsAsync<InvalidDataException>(() => LocalGameTextureHeader.InspectTgaAsync(source).AsTask());
        Assert.Equal(42, source.Position);
    }

    [Fact]
    public async Task Tga_cancellation_reads_no_bytes()
    {
        using var source = new MemoryStream(TgaBytes(32, 8, 0));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalGameTextureHeader.InspectTgaAsync(source, cancellation.Token).AsTask());
        Assert.Equal(0, source.Position);
    }

    private static byte[] TgaBytes(int bitsPerPixel, int descriptor, int imageIdLength)
    {
        byte[] fixture = new byte[18 + imageIdLength + 3 * 2 * (bitsPerPixel / 8)];
        fixture[0] = (byte)imageIdLength;
        fixture[2] = 2;
        fixture[12] = 3;
        fixture[14] = 2;
        fixture[16] = (byte)bitsPerPixel;
        fixture[17] = (byte)descriptor;
        return fixture;
    }

    private static byte[] Header(string encoding, int length, bool fourCcFlag = true)
    {
        byte[] fixture = new byte[length];
        "DDS "u8.CopyTo(fixture);
        Put(fixture, 4, 124);
        Put(fixture, 12, 512);
        Put(fixture, 16, 1024);
        Put(fixture, 76, 32);
        Put(fixture, 80, fourCcFlag ? 4u : 0u);
        Encoding.ASCII.GetBytes(encoding).CopyTo(fixture, 84);
        return fixture;
    }

    private static void Put(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
}
