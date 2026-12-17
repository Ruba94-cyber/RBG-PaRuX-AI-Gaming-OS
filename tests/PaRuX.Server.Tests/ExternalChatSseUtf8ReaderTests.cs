using System.Text;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ExternalChatSseUtf8ReaderTests
{
    [Fact]
    public async Task InvalidBytesCannotReplaceTextOrConsumeAnEarlierCompleteEventFromSameRead()
    {
        byte[] stream = [.. "data: clean\n\ndata: broken"u8, 0xC0, 0xAF, .. "\n\ndata: usage\n\ndata: [DONE]\n\n"u8];
        var reader = new ExternalChatSseUtf8Reader(new MemoryStream(stream));
        var dispatch = new ExternalChatSseDispatch();
        var data = Assert.IsType<BoundedSseLineReader.SseLine>(await reader.ReadFramedLineAsync(default));
        Assert.True(data.IsTerminated);
        Assert.Null(dispatch.AcceptTerminatedLine(data.Text));
        var delimiter = Assert.IsType<BoundedSseLineReader.SseLine>(await reader.ReadFramedLineAsync(default));
        Assert.True(delimiter.IsTerminated);
        Assert.Equal("clean", dispatch.AcceptTerminatedLine(delimiter.Text));
        await Assert.ThrowsAsync<DecoderFallbackException>(async () => await reader.ReadFramedLineAsync(default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(512)]
    public async Task LeadingUtf8BomAndSplitNonLatinCharactersPreserveMixedLineEndings(int readSize)
    {
        byte[] bytes = Encoding.UTF8.GetBytes("\uFEFFdata: 日本語🙂�\r\n\rdata: two\n\uFEFFlast");
        var reader = new ExternalChatSseUtf8Reader(new FragmentedMemoryStream(bytes, readSize));
        var dispatch = new ExternalChatSseDispatch();
        var first = Assert.IsType<BoundedSseLineReader.SseLine>(await reader.ReadFramedLineAsync(default));
        Assert.Null(dispatch.AcceptTerminatedLine(first.Text));
        var separator = Assert.IsType<BoundedSseLineReader.SseLine>(await reader.ReadFramedLineAsync(default));
        Assert.Equal("日本語🙂�", dispatch.AcceptTerminatedLine(separator.Text));
        Assert.Equal(new BoundedSseLineReader.SseLine("data: two", true), await reader.ReadFramedLineAsync(default));
        Assert.Equal(new BoundedSseLineReader.SseLine("\uFEFFlast", false), await reader.ReadFramedLineAsync(default));
        Assert.Null(await reader.ReadFramedLineAsync(default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utf16BomOrTruncatedMultibyteSuffixIsNotACompletion(bool utf16)
    {
        byte[] bytes = utf16
            ? [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("data: [DONE]\r\n\r\n")]
            : [.. "data: finished"u8, 0xE2, 0x82];
        var reader = new ExternalChatSseUtf8Reader(new FragmentedMemoryStream(bytes, 1));
        await Assert.ThrowsAsync<DecoderFallbackException>(async () => await reader.ReadFramedLineAsync(default));
    }

    [Theory]
    [InlineData('界', 0)]
    [InlineData('界', 1)]
    [InlineData('a', 1)]
    public async Task RetainsCharacterBoundaryForBothAsciiAndMultibyteLines(char value, int extra)
    {
        int size = BoundedSseLineReader.MaximumLineCharacters + extra;
        var reader = new ExternalChatSseUtf8Reader(new MemoryStream(Encoding.UTF8.GetBytes(
            "\uFEFF" + new string(value, size) + "\n")));
        if (extra == 0)
            Assert.Equal(size, (await reader.ReadFramedLineAsync(default))!.Value.Text.Length);
        else
            await Assert.ThrowsAsync<SseLineTooLongException>(async () => await reader.ReadFramedLineAsync(default));
    }

    private sealed class FragmentedMemoryStream(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }
}
