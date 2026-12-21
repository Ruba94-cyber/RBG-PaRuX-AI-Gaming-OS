using System.Runtime.CompilerServices;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MiniLmRunCancellationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Precancelled_item_does_not_create_options_or_enter_native()
    {
        var cancelled = new CancellationToken(canceled: true);
        var exception = Assert.Throws<OperationCanceledException>(() =>
            MiniLmRunCancellation.Run<Options, Payload>(cancelled, () => throw new InvalidOperationException(),
                _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
        Assert.Equal(cancelled, exception.CancellationToken);
    }

    [Fact]
    public void Cancellation_after_options_creation_but_before_run_never_executes_an_item()
    {
        using var cancel = new CancellationTokenSource();
        var options = new Options();
        var exception = Assert.Throws<OperationCanceledException>(() =>
            MiniLmRunCancellation.Run<Options, Payload>(cancel.Token, () =>
            {
                cancel.Cancel();
                return options;
            }, value => value.RequestStop(), _ => throw new InvalidOperationException()));
        Assert.Equal(cancel.Token, exception.CancellationToken);
        Assert.Equal(1, options.StopCount);
        Assert.True(options.Disposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Inflight_cancel_signals_only_that_item_and_waits_for_its_return(
        bool signalFails, bool runReturnsTerminationError)
    {
        using var cancel = new CancellationTokenSource();
        using var independent = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var canReturn = new ManualResetEventSlim();
        var exact = new Options();
        var different = new Options();
        var late = new Payload();
        var independentOutput = new Payload();
        Task<Payload> running = Task.Run(() =>
            MiniLmRunCancellation.Run(cancel.Token, () => exact, value =>
            {
                value.RequestStop();
                if (signalFails) throw SyntheticOnnxFailure();
            }, value =>
            {
                Assert.Same(exact, value);
                entered.Set();
                Assert.True(canReturn.Wait(Timeout));
                if (runReturnsTerminationError) throw SyntheticOnnxFailure();
                return late;
            }));

        try
        {
            Assert.True(entered.Wait(Timeout));
            cancel.Cancel(); // A runtime rejection must not escape this callback.
            Assert.Equal(1, exact.StopCount);
            Assert.False(exact.Disposed);
            Assert.False(running.IsCompleted);
            Assert.False(late.Disposed);
            using (var result = MiniLmRunCancellation.Run(independent.Token, () => different,
                value => value.RequestStop(), value =>
                {
                    Assert.Same(different, value);
                    Assert.Equal(0, value.StopCount);
                    return independentOutput;
                }))
            {
                Assert.Same(independentOutput, result);
                Assert.False(result.Disposed);
            }
            Assert.True(different.Disposed);
            independent.Cancel(); // The completed independent item's callback was detached.
            Assert.Equal(0, different.StopCount);
        }
        finally { canReturn.Set(); }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Timeout));
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.True(exact.Disposed);
        Assert.Equal(!runReturnsTerminationError, late.Disposed);

        using var later = new CancellationTokenSource();
        var laterOptions = new Options();
        using var laterResult = MiniLmRunCancellation.Run(later.Token, () => laterOptions,
            value => value.RequestStop(), value =>
            {
                Assert.Same(laterOptions, value);
                Assert.Equal(0, value.StopCount);
                return new Payload();
            });
        Assert.True(laterOptions.Disposed);
        Assert.False(laterResult.Disposed);
    }

    [Fact]
    public async Task Options_cannot_be_disposed_while_their_exact_stop_callback_is_still_entered()
    {
        using var cancel = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var stopEntered = new ManualResetEventSlim();
        using var allowRunToReturn = new ManualResetEventSlim();
        using var runReturning = new ManualResetEventSlim();
        using var allowStopToReturn = new ManualResetEventSlim();
        var options = new Options();
        Task<Payload> task = Task.Run(() => MiniLmRunCancellation.Run(cancel.Token, () => options,
            value =>
            {
                stopEntered.Set();
                Assert.True(allowStopToReturn.Wait(Timeout));
                value.RequestStop();
            }, _ =>
            {
                entered.Set();
                Assert.True(allowRunToReturn.Wait(Timeout));
                runReturning.Set();
                return new Payload();
            }));
        Task? cancellation = null;
        try
        {
            Assert.True(entered.Wait(Timeout));
            cancellation = Task.Run(cancel.Cancel);
            Assert.True(stopEntered.Wait(Timeout));
            allowRunToReturn.Set();
            Assert.True(runReturning.Wait(Timeout));
            Assert.False(options.Disposed);
            Assert.False(task.IsCompleted);
        }
        finally
        {
            allowRunToReturn.Set();
            allowStopToReturn.Set();
        }
        await cancellation!.WaitAsync(Timeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
        Assert.Equal(1, options.StopCount);
        Assert.True(options.Disposed);
    }

    [Fact]
    public void Native_failure_without_cancellation_is_not_reported_as_cancelled()
    {
        using var source = new CancellationTokenSource();
        var options = new Options();
        var failure = SyntheticOnnxFailure();
        var error = Assert.Throws<OnnxRuntimeException>(() => MiniLmRunCancellation.Run<Options, Payload>(source.Token,
            () => options, value => value.RequestStop(), _ => throw failure));
        Assert.Same(failure, error);
        Assert.True(options.Disposed);
        Assert.Equal(0, options.StopCount);
    }

    // Only the pinned managed exception type is needed; no native library is initialized.
    private static OnnxRuntimeException SyntheticOnnxFailure() =>
        (OnnxRuntimeException)RuntimeHelpers.GetUninitializedObject(typeof(OnnxRuntimeException));

    private sealed class Options : IDisposable
    {
        private int _stopCount;
        private int _disposed;
        internal int StopCount => Volatile.Read(ref _stopCount);
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;
        internal void RequestStop()
        {
            Assert.False(Disposed);
            Interlocked.Increment(ref _stopCount);
        }
        public void Dispose() => Assert.Equal(0, Interlocked.Increment(ref _disposed) - 1);
    }

    private sealed class Payload : IDisposable
    {
        private int _disposed;
        internal bool Disposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose() => Assert.Equal(0, Interlocked.Increment(ref _disposed) - 1);
    }
}
