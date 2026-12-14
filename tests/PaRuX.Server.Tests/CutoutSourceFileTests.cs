using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CutoutSourceFileTests
{
    [Fact]
    public async Task One_opened_file_preserves_its_exact_bytes_and_does_not_change_the_source()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 23, 42];
            await File.WriteAllBytesAsync(path, bytes);
            Assert.Equal(bytes, await CutoutSourceFile.ReadAsync(path, default));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData((long)CutoutRemoveRequest.MaximumEncodedBytes + 1)]
    public async Task Refuses_outside_the_Core_limit_before_reading_any_payload(long length)
    {
        using var source = new ReportedLengthStream(length, []);
        Assert.Equal(CutoutImageInspector.MaxEncodedBytes, CutoutRemoveRequest.MaximumEncodedBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => CutoutSourceFile.ReadOpenedAsync(source, default));
        Assert.False(source.ReadAttempted);
    }

    [Fact]
    public async Task Refuses_short_growing_and_cancelled_snapshots()
    {
        using var shortSource = new ReportedLengthStream(6, [1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => CutoutSourceFile.ReadOpenedAsync(shortSource, default));
        using var growing = new ReportedLengthStream(2, [1, 2], afterReadLength: 3);
        await Assert.ThrowsAsync<InvalidDataException>(() => CutoutSourceFile.ReadOpenedAsync(growing, default));
        using var cancelled = new ReportedLengthStream(2, [1, 2]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CutoutSourceFile.ReadOpenedAsync(cancelled, new CancellationToken(true)));
        Assert.False(cancelled.ReadAttempted);
        using var cts = new CancellationTokenSource();
        using var cancelDuringRead = new ReportedLengthStream(2, [1, 2], afterRead: cts.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CutoutSourceFile.ReadOpenedAsync(cancelDuringRead, cts.Token));
        Assert.True(cancelDuringRead.ReadAttempted);
    }

    private sealed class ReportedLengthStream(long length, byte[] bytes, long? afterReadLength = null,
        Action? afterRead = null) : MemoryStream(bytes)
    {
        public bool ReadAttempted { get; private set; }
        public override long Length => ReadAttempted && afterReadLength is { } changed ? changed : length;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadAttempted = true;
            var result = base.ReadAsync(buffer, cancellationToken);
            afterRead?.Invoke();
            return result;
        }
    }
}
