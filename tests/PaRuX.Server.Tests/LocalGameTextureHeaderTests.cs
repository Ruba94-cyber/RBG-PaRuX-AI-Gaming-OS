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
