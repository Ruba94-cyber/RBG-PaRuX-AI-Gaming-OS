using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechPcmPlaybackQueueTests
{
    [Fact]
    public async Task FirstBytesAreReadableBeforeSecondFrameAndTerminal()
    {
        var queue = new SpeechPcmPlaybackQueue();
        var laterFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Producer()
        {
            await Write(queue, [1, 2, 3, 4]);
            await laterFrame.Task;
            await Write(queue, [5, 6]);
            queue.Complete();
        }

        Task producer = Producer();
        byte[] destination = [0, 0, 0, 0, 99, 99];
        Assert.False(producer.IsCompleted);
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Data, 4), queue.ReadAvailable(destination));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 99, 99 }, destination);
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.AwaitingData, 0), queue.ReadAvailable(destination));
        laterFrame.SetResult();
        await producer.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, queue.ReadAvailable(destination).BytesRead);
        Assert.Equal(new byte[] { 5, 6 }, destination[..2]);
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Drained, 0), queue.ReadAvailable(destination));
    }

    [Fact]
    public async Task CapacityRequiresAFullSlotToBeConsumedAndPreservesFifoOnWrap()
    {
        var queue = new SpeechPcmPlaybackQueue();
        byte[] pcm = Enumerable.Range(0, SpeechPcmPlaybackQueue.CapacityBytes + 4)
            .Select(i => (byte)(i % 251)).ToArray();
        Task writer = Write(queue, pcm).AsTask();
        Assert.False(writer.IsCompleted);
        Assert.Throws<InvalidOperationException>(queue.Complete);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Write(queue, [9, 9]).AsTask());

        byte[] firstSample = new byte[2];
        Assert.Equal(2, queue.ReadAvailable(firstSample).BytesRead);
        Assert.False(writer.IsCompleted);
        byte[] restOfFirst = new byte[SpeechPcmPlaybackQueue.BlockBytes - 2];
        Assert.Equal(restOfFirst.Length, queue.ReadAvailable(restOfFirst).BytesRead);
        await writer.WaitAsync(TimeSpan.FromSeconds(3));
        queue.Complete();

        byte[] remainder = new byte[SpeechPcmPlaybackQueue.CapacityBytes];
        int remaining = queue.ReadAvailable(remainder).BytesRead;
        byte[] reconstructed = [.. firstSample, .. restOfFirst, .. remainder[..remaining]];
        Assert.Equal(pcm, reconstructed);
        Assert.Equal(SpeechPcmReadState.Drained, queue.ReadAvailable(firstSample).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationOrAbortWakesBlockedWriterAndDiscardsUnreadBytes(bool cancel)
    {
        var queue = new SpeechPcmPlaybackQueue();
        using var owner = new CancellationTokenSource();
        Task writer = Write(queue, new byte[SpeechPcmPlaybackQueue.CapacityBytes + 2], owner.Token).AsTask();
        Assert.False(writer.IsCompleted);
        if (cancel)
        {
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        else
        {
            queue.Abort();
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.WaitAsync(TimeSpan.FromSeconds(3)));
        }

        byte[] destination = [98, 99];
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Aborted, 0), queue.ReadAvailable(destination));
        Assert.Equal(new byte[] { 98, 99 }, destination);
    }

    [Fact]
    public async Task InvalidFormatSizeAndSampleAlignmentNeverReachConsumer()
    {
        var queue = new SpeechPcmPlaybackQueue();
        await Assert.ThrowsAsync<InvalidDataException>(() => Write(queue, []).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => Write(queue, [1, 2, 3]).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => Write(queue,
            new byte[SpeechPcmPlaybackQueue.MaxFrameBytes + 2]).AsTask());
        byte[] validSize = [1, 2];
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.WriteAsync(validSize, 2, 24_000, 1, "pcm_s16le", default).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.WriteAsync(validSize, 1, 44_100, 1, "pcm_s16le", default).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.WriteAsync(validSize, 1, 24_000, 2, "pcm_s16le", default).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            queue.WriteAsync(validSize, 1, 24_000, 1, "pcm_f32le", default).AsTask());
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.ReadAvailable(new byte[3]));
        Assert.Equal(SpeechPcmReadState.AwaitingData, queue.ReadAvailable(validSize).State);
    }

    private static ValueTask Write(SpeechPcmPlaybackQueue queue, byte[] pcm, CancellationToken token = default) =>
        queue.WriteAsync(pcm, pcm.Length / 2, 24_000, 1, "pcm_s16le", token);
}
