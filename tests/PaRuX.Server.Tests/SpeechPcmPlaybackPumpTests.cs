using System.Runtime.CompilerServices;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechPcmPlaybackPumpTests
{
    [Fact]
    public async Task InitialPcmIsAvailableBeforeLaterFrameAndSuccessfulTerminal()
    {
        var queue = new SpeechPcmPlaybackQueue();
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<SpeechStreamFrame> Frames()
        {
            yield return Start();
            yield return Audio(1, [1, 2, 3, 4]);
            await next.Task;
            yield return Audio(2, [5, 6]);
            yield return Done(3, 3);
        }

        Task run = SpeechPcmPlaybackPump.RunAsync(Frames(), queue, default);
        Assert.False(run.IsCompleted);
        byte[] destination = new byte[4];
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Data, 4), queue.ReadAvailable(destination));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, destination);
        Assert.Equal(SpeechPcmReadState.AwaitingData, queue.ReadAvailable(destination).State);
        next.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Data, 2), queue.ReadAvailable(destination));
        Assert.Equal(new byte[] { 5, 6 }, destination[..2]);
        Assert.Equal(SpeechPcmReadState.Drained, queue.ReadAvailable(destination).State);
    }

    [Fact]
    public async Task CancelWhileWaitingForNextFrameAbortsUnreadSamplesAndDisposesProducer()
    {
        var queue = new SpeechPcmPlaybackQueue();
        using var owner = new CancellationTokenSource();
        bool disposed = false;
        async IAsyncEnumerable<SpeechStreamFrame> Frames([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                yield return Start();
                yield return Audio(1, [1, 2]);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally { disposed = true; }
        }

        Task run = SpeechPcmPlaybackPump.RunAsync(Frames(), queue, owner.Token);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(disposed);
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Aborted, 0), queue.ReadAvailable(new byte[4]));
    }

    [Fact]
    public async Task CancelWhileQueueIsFullDoesNotReadNextTransportFrame()
    {
        var queue = new SpeechPcmPlaybackQueue();
        using var owner = new CancellationTokenSource();
        bool nextPulled = false;
        async IAsyncEnumerable<SpeechStreamFrame> Frames()
        {
            yield return Start();
            yield return Audio(1, new byte[SpeechPcmPlaybackQueue.CapacityBytes + 2]);
            await Task.Yield();
            nextPulled = true;
            yield return Done(2, 1);
        }

        Task run = SpeechPcmPlaybackPump.RunAsync(Frames(), queue, owner.Token);
        Assert.False(run.IsCompleted);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(nextPulled);
        Assert.Equal(SpeechPcmReadState.Aborted, queue.ReadAvailable(new byte[4]).State);
    }

    [Theory]
    [InlineData("missing terminal")]
    [InlineData("wrong request")]
    [InlineData("wrong sequence")]
    [InlineData("wrong format")]
    [InlineData("wrong sample count")]
    [InlineData("oversized frame")]
    [InlineData("invalid base64")]
    [InlineData("error")]
    [InlineData("after terminal")]
    public async Task InvalidOrUnfinishedTurnsNeverReportCleanDrain(string failure)
    {
        var queue = new SpeechPcmPlaybackQueue();
        var next = Audio(2, [3, 4]);
        var done = Done(2, 1);
        SpeechStreamFrame[] tail;
        switch (failure)
        {
            case "missing terminal": tail = []; break;
            case "wrong request": next.RequestId = "previous"; tail = [next]; break;
            case "wrong sequence": next.Sequence = 3; tail = [next]; break;
            case "wrong format": next.SampleRate = 44_100; tail = [next]; break;
            case "wrong sample count": done.Samples = 2; tail = [done]; break;
            case "oversized frame": next.Samples = int.MaxValue; tail = [next]; break;
            case "invalid base64": next.Base64Data = "!!!!"; tail = [next]; break;
            case "error": next.Type = "error"; next.Error = "raw diagnostic"; tail = [next]; break;
            default: tail = [done, Done(3, 1)]; break;
        }

        async IAsyncEnumerable<SpeechStreamFrame> Frames()
        {
            yield return Start();
            yield return Audio(1, [1, 2]);
            await Task.Yield();
            foreach (var frame in tail) yield return frame;
        }

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => SpeechPcmPlaybackPump.RunAsync(Frames(), queue, default));
        Assert.DoesNotContain("raw diagnostic", ex.Message);
        Assert.Equal(new SpeechPcmReadResult(SpeechPcmReadState.Aborted, 0), queue.ReadAvailable(new byte[4]));
    }

    private static SpeechStreamFrame Start() => new() { Type = "start", RequestId = "current" };
    private static SpeechStreamFrame Audio(int sequence, byte[] pcm) => new()
    {
        Type = "audio", RequestId = "current", Sequence = sequence,
        Samples = pcm.Length / 2, Base64Data = Convert.ToBase64String(pcm)
    };
    private static SpeechStreamFrame Done(int sequence, int samples) => new()
    {
        Type = "done", RequestId = "current", Sequence = sequence, Samples = samples
    };
}
