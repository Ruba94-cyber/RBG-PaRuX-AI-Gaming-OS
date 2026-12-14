using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal enum SpeechPlaybackOutcome { Completed, Stopped, TimedOut, ProviderFailed, SinkFailed, StopUnconfirmed, Busy, LocalAssetsUnavailable }
internal enum SpeechSinkExit { DeviceDrained, EndedEarly }

/// <summary>The sink's read-only view of one PCM FIFO; only one sink may read it.</summary>
internal sealed class SpeechPlaybackSource(SpeechPcmPlaybackQueue queue)
{
    private int _sawAudio;
    private int _sawQueueDrain;

    internal bool SawQueueDrain => Volatile.Read(ref _sawQueueDrain) != 0 && Volatile.Read(ref _sawAudio) != 0;

    internal SpeechPcmReadResult ReadAvailable(Span<byte> destination)
    {
        var result = queue.ReadAvailable(destination);
        if (result.State == SpeechPcmReadState.Data) Volatile.Write(ref _sawAudio, 1);
        if (result.State == SpeechPcmReadState.Drained) Volatile.Write(ref _sawQueueDrain, 1);
        return result;
    }
}

/// <summary>
/// Owns one scoped transport producer and one device sink. Delegates must start without blocking
/// and honor cancellation. The sink reports DeviceDrained only after its native player has ended,
/// and its task must not complete before owned device handles are stopped/released.
/// A fresh turn is refused if an earlier turn has not confirmed both delegates ended.
/// </summary>
internal sealed class SpeechStreamingPlaybackSession
{
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _shutdownTimeout;
    private int _busy;

    internal bool IsBusy => Volatile.Read(ref _busy) != 0;

    internal SpeechStreamingPlaybackSession() : this(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(2)) { }

    internal SpeechStreamingPlaybackSession(TimeSpan timeout, TimeSpan shutdownTimeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (shutdownTimeout <= TimeSpan.Zero || shutdownTimeout > TimeSpan.FromSeconds(5))
            throw new ArgumentOutOfRangeException(nameof(shutdownTimeout));
        _timeout = timeout;
        _shutdownTimeout = shutdownTimeout;
    }

    // The production producer supplied by a future native owner is SpeechClient's authenticated
    // StreamSynthesizeToPlaybackQueueAsync; the coordinator does not open an alternate provider.
    internal async Task<SpeechPlaybackOutcome> RunAsync(
        Func<SpeechPcmPlaybackQueue, CancellationToken, Task> produce,
        Func<SpeechPlaybackSource, CancellationToken, Task<SpeechSinkExit>> play,
        CancellationToken ownerToken)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return SpeechPlaybackOutcome.Busy;

        var turn = new CancellationTokenSource();
        var queue = new SpeechPcmPlaybackQueue();
        var source = new SpeechPlaybackSource(queue);
        using var timeout = new CancellationTokenSource(_timeout);
        using var boundary = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ownerToken);
        Task? producer = null;
        Task<SpeechSinkExit>? sink = null;
        SpeechPlaybackOutcome outcome;
        bool deferredCleanup = false;
        try
        {
            boundary.Token.ThrowIfCancellationRequested();
            sink = InvokeAsync(() => play(source, turn.Token));
            // Do not start synthesis if the device synchronously refuses to open or exits.
            if (sink.IsCompleted)
                outcome = SpeechPlaybackOutcome.SinkFailed;
            else
            {
                producer = InvokeAsync(() => produce(queue, turn.Token));
                outcome = await CoordinateAsync(producer, sink, source, queue, boundary.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (boundary.IsCancellationRequested)
        {
            outcome = ownerToken.IsCancellationRequested ? SpeechPlaybackOutcome.Stopped : SpeechPlaybackOutcome.TimedOut;
        }
        finally
        {
            queue.Abort(); // No queue or unread samples are shared with any later turn.
            Task cleanup = StopAndObserveAsync(turn, producer, sink);
            try { await cleanup.WaitAsync(_shutdownTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                deferredCleanup = true;
                // There is no safe way to force a misbehaving native sink to stop from here.
                // Keep the gate closed until its trusted owner actually finishes cleanup.
                _ = ReleaseWhenStoppedAsync(cleanup);
            }
            if (!deferredCleanup) Volatile.Write(ref _busy, 0);
        }

        return deferredCleanup ? SpeechPlaybackOutcome.StopUnconfirmed
            : ownerToken.IsCancellationRequested ? SpeechPlaybackOutcome.Stopped : outcome;
    }

    private static async Task<SpeechPlaybackOutcome> CoordinateAsync(Task producer, Task<SpeechSinkExit> sink,
        SpeechPlaybackSource source, SpeechPcmPlaybackQueue queue, CancellationToken cancellationToken)
    {
        Task first = await Task.WhenAny(producer, sink).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (ProviderTerminalOutcome(queue) is { } terminal) return terminal;
        if (ReferenceEquals(first, producer) && !producer.IsCompletedSuccessfully)
            return SpeechPlaybackOutcome.ProviderFailed;
        if (ReferenceEquals(first, sink) && !SinkPerformedDrain(sink, source))
            return SpeechPlaybackOutcome.SinkFailed;

        // Queue EOF alone is not a playback success. A sink may have native buffers left.
        await AwaitBothAsync(producer, sink, cancellationToken).ConfigureAwait(false);
        if (ProviderTerminalOutcome(queue) is { } completedTerminal) return completedTerminal;
        return !producer.IsCompletedSuccessfully ? SpeechPlaybackOutcome.ProviderFailed
            : SinkPerformedDrain(sink, source) ? SpeechPlaybackOutcome.Completed
            : SpeechPlaybackOutcome.SinkFailed;
    }

    private static SpeechPlaybackOutcome? ProviderTerminalOutcome(SpeechPcmPlaybackQueue queue) =>
        queue.ProviderFailure switch
        {
            SpeechPcmProviderFailure.TimedOut => SpeechPlaybackOutcome.TimedOut,
            SpeechPcmProviderFailure.LocalAssetsUnavailable => SpeechPlaybackOutcome.LocalAssetsUnavailable,
            SpeechPcmProviderFailure.Failed => SpeechPlaybackOutcome.ProviderFailed,
            _ => null
        };

    private static bool SinkPerformedDrain(Task<SpeechSinkExit> sink, SpeechPlaybackSource source) =>
        sink.IsCompletedSuccessfully && sink.Result == SpeechSinkExit.DeviceDrained && source.SawQueueDrain;

    private static async Task InvokeAsync(Func<Task> action) => await action().ConfigureAwait(false);
    private static async Task<T> InvokeAsync<T>(Func<Task<T>> action) => await action().ConfigureAwait(false);

    private static async Task AwaitBothAsync(Task producer, Task sink, CancellationToken cancellationToken)
    {
        Task both = Task.WhenAll(producer, sink);
        try { await both.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch when (both.IsFaulted || both.IsCanceled) { _ = both.Exception; }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task StopAndObserveAsync(CancellationTokenSource turn, Task? producer, Task? sink)
    {
        using (turn)
        {
            Task combined = Task.WhenAll(turn.CancelAsync(), producer ?? Task.CompletedTask, sink ?? Task.CompletedTask);
            try { await combined.ConfigureAwait(false); }
            catch { _ = combined.Exception; }
        }
    }

    private async Task ReleaseWhenStoppedAsync(Task cleanup)
    {
        await cleanup.ConfigureAwait(false);
        Volatile.Write(ref _busy, 0);
    }
}
