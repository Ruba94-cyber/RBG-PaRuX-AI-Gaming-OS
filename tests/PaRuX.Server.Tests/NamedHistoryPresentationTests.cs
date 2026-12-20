using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NamedHistoryPresentationTests
{
    [Fact]
    public async Task Valid_snapshot_stays_visible_only_for_the_bounded_window()
    {
        var clock = new Clock();
        int reads = 0, closed = 0;
        await NamedHistoryPresentation.ObserveAsync(() => true, _ => Task.FromResult(++reads > 0),
            () => closed++, default, clock, clock.Advance);
        Assert.Equal(5, reads);
        Assert.Equal(1, closed);
        Assert.Equal(TimeSpan.FromSeconds(30), clock.GetElapsedTime(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revoked_or_unconfirmed_never_retries(bool transportThrows)
    {
        var clock = new Clock();
        int reads = 0, closed = 0;
        await NamedHistoryPresentation.ObserveAsync(() => true, _ =>
        {
            reads++;
            return transportThrows ? Task.FromException<bool>(new IOException("not for display")) : Task.FromResult(false);
        }, () => closed++, default, clock, clock.Advance);
        Assert.Equal(1, reads);
        Assert.Equal(1, closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replaced_view_or_peer_cannot_use_an_old_positive(bool replacedInFlight)
    {
        var clock = new Clock();
        int reads = 0, closed = 0;
        bool current = true;
        await NamedHistoryPresentation.ObserveAsync(() => current, _ =>
        {
            reads++;
            current = false;
            return Task.FromResult(true);
        }, () => closed++, default, clock, (duration, ct) =>
        {
            if (!replacedInFlight) current = false;
            return clock.Advance(duration, ct);
        });
        Assert.Equal(replacedInFlight ? 1 : 0, reads);
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task Dismissed_dialog_cancels_the_only_in_flight_read()
    {
        var clock = new Clock();
        using var dismissal = new CancellationTokenSource();
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        int reads = 0, closed = 0;
        await NamedHistoryPresentation.ObserveAsync(() => true, ct =>
        {
            observed = ct;
            reads++;
            dismissal.Cancel();
            return blocked.Task;
        }, () => closed++, dismissal.Token, clock, clock.Advance);
        blocked.SetResult(true);
        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(1, reads);
        Assert.Equal(0, closed);
    }

    [Fact]
    public async Task Unresponsive_transport_does_not_extend_display_or_accept_a_late_result()
    {
        var clock = new Clock();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        int reads = 0, closed = 0;
        var monitor = NamedHistoryPresentation.ObserveAsync(() => true, ct =>
        {
            observed = ct;
            reads++;
            started.SetResult(true);
            return blocked.Task;
        }, () => closed++, default, clock, clock.Advance);
        await started.Task;
        Assert.Equal(TimeSpan.FromSeconds(2), clock.Timer!.Due);
        clock.Timer.Fire();
        await monitor;
        blocked.SetResult(true);
        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(1, reads);
        Assert.Equal(1, closed);
    }

    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        private long _timestamp;
        public override long GetTimestamp() => _timestamp;
        internal Task Advance(TimeSpan by, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            _timestamp += by.Ticks;
            return Task.CompletedTask;
        }

        internal TestTimer? Timer { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Timer = new(callback, state, dueTime);

        internal sealed class TestTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            internal TimeSpan Due { get; } = due;
            internal void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
