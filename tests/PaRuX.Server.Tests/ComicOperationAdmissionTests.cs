using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicOperationAdmissionTests
{
    [Fact]
    public void Live_operation_cannot_expire_and_recent_replay_waits_from_completion()
    {
        var clock = new ManualClock();
        var operations = new ComicOperationAdmission(clock);
        var id = Guid.NewGuid();
        IDisposable active = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(id));
        clock.Advance(ComicOperationAdmission.ReplayWindow * 2);
        Assert.Null(operations.TryBegin(id));
        active.Dispose();
        clock.Advance(ComicOperationAdmission.ReplayWindow - TimeSpan.FromTicks(1));
        active.Dispose(); // Double disposal cannot extend the retention window.
        Assert.Null(operations.TryBegin(id));
        clock.Advance(TimeSpan.FromTicks(1));
        using var renewed = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(id));
        active.Dispose(); // Nor can an obsolete claim retire a new claim for the same ID.
        clock.Advance(ComicOperationAdmission.ReplayWindow);
        Assert.Null(operations.TryBegin(id));
    }

    [Fact]
    public void Capacity_refuses_fresh_ids_without_evicting_active_or_recent_operations()
    {
        var clock = new ManualClock();
        var operations = new ComicOperationAdmission(clock);
        var activeId = Guid.NewGuid();
        using var active = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(activeId));
        for (int i = 1; i < ComicOperationAdmission.MaximumTracked; i++)
            Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(Guid.NewGuid())).Dispose();
        Assert.Null(operations.TryBegin(Guid.NewGuid()));
        Assert.Null(operations.TryBegin(Guid.Empty));
        Assert.Null(operations.TryBegin(activeId));
        clock.Advance(ComicOperationAdmission.ReplayWindow);
        using var next = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(Guid.NewGuid()));
        Assert.Null(operations.TryBegin(activeId));
    }

    [Fact]
    public void Requests_competing_for_the_same_id_can_only_obtain_one_claim()
    {
        var operations = new ComicOperationAdmission(new ManualClock());
        var id = Guid.NewGuid();
        int claimed = 0;
        Parallel.For(0, 32, _ =>
        {
            using var lease = operations.TryBegin(id);
            if (lease is not null) Interlocked.Increment(ref claimed);
        });
        Assert.Equal(1, claimed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelled_or_failed_attempt_leaves_a_recent_claim(bool cancel)
    {
        var operations = new ComicOperationAdmission(new ManualClock());
        var id = Guid.NewGuid();
        Assert.ThrowsAny<Exception>((Action)(() =>
        {
            using var lease = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(id));
            if (cancel) throw new OperationCanceledException();
            throw new IOException("Synthetic worker failure.");
        }));
        Assert.Null(operations.TryBegin(id));
        using var different = Assert.IsAssignableFrom<IDisposable>(operations.TryBegin(Guid.NewGuid()));
    }

    [Fact]
    public void The_refusal_only_identifies_the_exact_current_request()
    {
        string request = Guid.NewGuid().ToString("N");
        var refusal = new ComicRoutingRefusal(request, ComicRoutingRefusal.OperationNotFresh);
        Assert.Equal(ComicRoutingRefusal.OperationNotFresh, refusal.GetExactReason(request));
        Assert.Null(refusal.GetExactReason(Guid.NewGuid().ToString("N")));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
