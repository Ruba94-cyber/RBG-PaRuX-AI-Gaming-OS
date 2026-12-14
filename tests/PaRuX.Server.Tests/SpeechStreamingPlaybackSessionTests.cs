using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechStreamingPlaybackSessionTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task ActualPumpProvidesInitialPcmBeforeTerminalAndQueueEofStillWaitsForDevice()
    {
        var session = new SpeechStreamingPlaybackSession();
        var allowProducerFinish = Gate();
        var firstPcm = Gate();
        var sawEof = Gate();
        var allowDeviceDrain = Gate();
        async IAsyncEnumerable<SpeechStreamFrame> Frames()
        {
            yield return new() { Type = "start", RequestId = "turn" };
            yield return new() { Type = "audio", RequestId = "turn", Sequence = 1, Samples = 1, Base64Data = "AQI=" };
            await allowProducerFinish.Task;
            yield return new() { Type = "done", RequestId = "turn", Sequence = 2, Samples = 1 };
        }

        Task<SpeechPlaybackOutcome> run = session.RunAsync(
            (queue, ct) => SpeechPcmPlaybackPump.RunAsync(Frames(), queue, ct),
            async (source, ct) =>
            {
                byte[] sample = new byte[2];
                while (true)
                {
                    await Task.Delay(1, ct);
                    switch (source.ReadAvailable(sample).State)
                    {
                        case SpeechPcmReadState.Data:
                            Assert.Equal(new byte[] { 1, 2 }, sample);
                            firstPcm.TrySetResult();
                            break;
                        case SpeechPcmReadState.Drained:
                            sawEof.TrySetResult();
                            await allowDeviceDrain.Task.WaitAsync(ct);
                            return SpeechSinkExit.DeviceDrained;
                    }
                }
            }, default);

        await firstPcm.Task.WaitAsync(TestLimit);
        Assert.False(run.IsCompleted);
        allowProducerFinish.SetResult();
        await sawEof.Task.WaitAsync(TestLimit);
        Assert.False(run.IsCompleted);
        allowDeviceDrain.SetResult();
        Assert.Equal(SpeechPlaybackOutcome.Completed, await run.WaitAsync(TestLimit));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SinkExitWithoutObservedQueueDrainStopsProducer(bool misleadingExit)
    {
        var started = Gate();
        var producerStopped = Gate();
        var session = new SpeechStreamingPlaybackSession();
        var result = await session.RunAsync(async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { producerStopped.SetResult(); }
        }, async (_, ct) =>
        {
            await started.Task.WaitAsync(ct);
            return misleadingExit ? SpeechSinkExit.DeviceDrained : SpeechSinkExit.EndedEarly;
        }, default).WaitAsync(TestLimit);

        Assert.Equal(SpeechPlaybackOutcome.SinkFailed, result);
        Assert.True(producerStopped.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ProviderFailureAbortsUnreadPcmAndWaitsForSinkToStop()
    {
        var sinkStopped = Gate();
        var session = new SpeechStreamingPlaybackSession();
        var result = await session.RunAsync(async (queue, ct) =>
        {
            await queue.WriteAsync(new byte[] { 1, 2 }, 1, 24_000, 1, "pcm_s16le", ct);
            throw new IOException("inert provider failure");
        }, async (source, ct) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                Assert.Equal(SpeechPcmReadState.Aborted, source.ReadAvailable(new byte[2]).State);
                sinkStopped.SetResult();
            }
            return SpeechSinkExit.EndedEarly;
        }, default).WaitAsync(TestLimit);
        Assert.Equal(SpeechPlaybackOutcome.ProviderFailed, result);
        Assert.True(sinkStopped.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("speech_timeout", false, "TimedOut")]
    [InlineData("speech_timeout", true, "Stopped")]
    [InlineData(SpeechSynthesisFailure.LocalAssetsUnavailable, false, "LocalAssetsUnavailable")]
    [InlineData(SpeechSynthesisFailure.LocalAssetsUnavailable, true, "Stopped")]
    [InlineData("unknown_future_code", false, "ProviderFailed")]
    [InlineData(null, false, "ProviderFailed")]
    public async Task Server_terminal_cause_survives_sink_exit_before_transport_disposal(
        string? errorCode, bool stop, string expected)
    {
        var session = new SpeechStreamingPlaybackSession();
        using var owner = new CancellationTokenSource();
        var allowDisposal = Gate();
        var disposalEntered = Gate();
        var sinkSawAbort = Gate();
        var coordinatorCancelledTurn = Gate();
        async IAsyncEnumerable<SpeechStreamFrame> Frames()
        {
            try
            {
                yield return new() { Type = "start", RequestId = "turn" };
                yield return new() { Type = "audio", RequestId = "turn", Sequence = 1, Samples = 1, Base64Data = "AQI=" };
                yield return new() { Type = "error", RequestId = "turn", Sequence = 2,
                    ErrorCode = errorCode, Error = "fixture-internal-provider-detail" };
            }
            finally
            {
                disposalEntered.TrySetResult();
                await allowDisposal.Task;
            }
        }

        Task<SpeechPlaybackOutcome> run = session.RunAsync(async (queue, ct) =>
        {
            using var registration = ct.Register(() => coordinatorCancelledTurn.TrySetResult());
            await SpeechPcmPlaybackPump.RunAsync(Frames(), queue, ct);
        }, async (source, ct) =>
        {
            var bytes = new byte[2];
            while (true)
            {
                await Task.Delay(1, ct);
                if (source.ReadAvailable(bytes).State != SpeechPcmReadState.Aborted) continue;
                sinkSawAbort.TrySetResult();
                return SpeechSinkExit.EndedEarly;
            }
        }, owner.Token);

        try
        {
            await disposalEntered.Task.WaitAsync(TestLimit);
            await sinkSawAbort.Task.WaitAsync(TestLimit);
            // The producer cannot fault until disposal is released. The sink already
            // ended, so the coordinator must classify by the queue's terminal reason.
            await coordinatorCancelledTurn.Task.WaitAsync(TestLimit);
            Assert.False(run.IsCompleted);
            if (stop) owner.Cancel();
        }
        finally { allowDisposal.TrySetResult(); }

        Assert.Equal(expected, (await run.WaitAsync(TestLimit)).ToString());
        Assert.Equal(SpeechPlaybackOutcome.Completed, await SuccessfulRun(session));
    }

    [Fact]
    public void First_queue_terminal_cause_cannot_be_overwritten()
    {
        var timedOut = new SpeechPcmPlaybackQueue();
        timedOut.Abort(SpeechPcmProviderFailure.TimedOut);
        timedOut.Abort(SpeechPcmProviderFailure.Failed);
        Assert.Equal(SpeechPcmProviderFailure.TimedOut, timedOut.ProviderFailure);

        var stopped = new SpeechPcmPlaybackQueue();
        stopped.Abort();
        stopped.Abort(SpeechPcmProviderFailure.TimedOut);
        Assert.Equal(SpeechPcmProviderFailure.None, stopped.ProviderFailure);

        var completed = new SpeechPcmPlaybackQueue();
        completed.Complete();
        completed.Abort(SpeechPcmProviderFailure.TimedOut);
        Assert.Equal(SpeechPcmProviderFailure.None, completed.ProviderFailure);
    }

    [Fact]
    public async Task DeviceFailureStopsAnActiveProducer()
    {
        var started = Gate();
        var producerStopped = Gate();
        var result = await new SpeechStreamingPlaybackSession().RunAsync(async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { producerStopped.SetResult(); }
        }, async (_, ct) =>
        {
            await started.Task.WaitAsync(ct);
            throw new InvalidOperationException("inert device failure");
        }, default).WaitAsync(TestLimit);
        Assert.Equal(SpeechPlaybackOutcome.SinkFailed, result);
        Assert.True(producerStopped.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task OwnerCancellationStopsBothAndAllowsFreshTurn()
    {
        var session = new SpeechStreamingPlaybackSession();
        using var owner = new CancellationTokenSource();
        var producerStarted = Gate();
        var producerStopped = Gate();
        var sinkStopped = Gate();
        var run = session.RunAsync(async (_, ct) =>
        {
            producerStarted.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { producerStopped.SetResult(); }
        }, async (_, ct) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { sinkStopped.SetResult(); }
            return SpeechSinkExit.EndedEarly;
        }, owner.Token);

        await producerStarted.Task.WaitAsync(TestLimit);
        Assert.Equal(SpeechPlaybackOutcome.Busy, await SuccessfulRun(session));
        owner.Cancel();
        Assert.Equal(SpeechPlaybackOutcome.Stopped, await run.WaitAsync(TestLimit));
        Assert.True(producerStopped.Task.IsCompletedSuccessfully);
        Assert.True(sinkStopped.Task.IsCompletedSuccessfully);
        Assert.Equal(SpeechPlaybackOutcome.Completed, await SuccessfulRun(session));
    }

    [Fact]
    public async Task TimeoutAndUncooperativeSinkReportUnconfirmedStopWithoutOverlapping()
    {
        var sinkFinished = Gate();
        var backup = new SpeechStreamingPlaybackSession(TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(80));
        var producerStopped = Gate();
        try
        {
            var outcome = await backup.RunAsync(async (_, ct) =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { producerStopped.SetResult(); }
            }, async (_, _) =>
            {
                await sinkFinished.Task; // A deliberately non-cooperative test double.
                return SpeechSinkExit.EndedEarly;
            }, default).WaitAsync(TestLimit);
            Assert.Equal(SpeechPlaybackOutcome.StopUnconfirmed, outcome);
            Assert.True(producerStopped.Task.IsCompletedSuccessfully);
            Assert.Equal(SpeechPlaybackOutcome.Busy, await SuccessfulRun(backup));
        }
        finally { sinkFinished.TrySetResult(); }
    }

    [Fact]
    public async Task SynchronousSinkRefusalDoesNotOpenTransport()
    {
        bool producerStarted = false;
        var result = await new SpeechStreamingPlaybackSession().RunAsync(
            (_, _) => { producerStarted = true; return Task.CompletedTask; },
            (_, _) => throw new InvalidOperationException("fixture device unavailable"), default);
        Assert.Equal(SpeechPlaybackOutcome.SinkFailed, result);
        Assert.False(producerStarted);
    }

    [Fact]
    public async Task EmptyQueueEofCannotClaimDeviceDrain()
    {
        var result = await new SpeechStreamingPlaybackSession().RunAsync(
            (queue, _) => { queue.Complete(); return Task.CompletedTask; },
            async (source, ct) =>
            {
                while (source.ReadAvailable(new byte[2]).State != SpeechPcmReadState.Drained)
                    await Task.Delay(1, ct);
                return SpeechSinkExit.DeviceDrained;
            }, default).WaitAsync(TestLimit);
        Assert.Equal(SpeechPlaybackOutcome.SinkFailed, result);
    }

    private static Task<SpeechPlaybackOutcome> SuccessfulRun(SpeechStreamingPlaybackSession session) => session.RunAsync(
        async (queue, ct) =>
        {
            await queue.WriteAsync(new byte[] { 1, 2 }, 1, 24_000, 1, "pcm_s16le", ct);
            queue.Complete();
        },
        async (source, ct) =>
        {
            while (source.ReadAvailable(new byte[2]).State != SpeechPcmReadState.Drained)
                await Task.Delay(1, ct);
            return SpeechSinkExit.DeviceDrained;
        }, default);

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
