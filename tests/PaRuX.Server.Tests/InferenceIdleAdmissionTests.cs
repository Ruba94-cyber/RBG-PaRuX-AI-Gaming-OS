using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InferenceIdleAdmissionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    [Fact]
    public void When_unload_has_claimed_idle_the_new_borrow_waits_then_reloads()
    {
        var fixture = new Fixture();
        var original = fixture.Current;
        Assert.NotNull(original);
        Fixture.Resource? borrowed = null;
        Exception? failure = null;
        using var calling = new ManualResetEventSlim();
        var reader = new Thread(() =>
        {
            calling.Set();
            try { borrowed = fixture.Borrow(); }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };

        bool unloaded;
        try
        {
            unloaded = fixture.TryUnload(() =>
            {
                reader.Start();
                Assert.True(calling.Wait(Limit), "The reader did not attempt admission.");
                // The only wait after the signal is Monitor.Enter inside the production admission helper.
                Assert.True(SpinWait.SpinUntil(() => !reader.IsAlive ||
                    (reader.ThreadState & ThreadState.WaitSleepJoin) != 0, Limit));
                Assert.True(reader.IsAlive, "Inference entered after the idle check but before disposal.");
                Assert.False(original.Disposed);
                Assert.Equal(0, fixture.Active);
            });
        }
        finally
        {
            if ((reader.ThreadState & ThreadState.Unstarted) == 0) Assert.True(reader.Join(Limit));
        }

        Assert.True(unloaded);
        Assert.Null(failure);
        Assert.True(original.Disposed);
        Assert.NotNull(borrowed);
        Assert.NotSame(original, borrowed);
        Assert.False(borrowed.Disposed);
        fixture.Release();
    }

    [Fact]
    public void When_inference_already_holds_a_lease_idle_unload_refuses_then_can_retry()
    {
        var fixture = new Fixture();
        Fixture.Resource borrowed = fixture.Borrow();
        Assert.Same(fixture.Current, borrowed);
        Assert.False(fixture.TryUnload());
        Assert.False(borrowed.Disposed);
        fixture.Release();

        Assert.True(fixture.TryUnload());
        Assert.True(borrowed.Disposed);
        Assert.NotSame(borrowed, fixture.Borrow());
        fixture.Release();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Shutdown_closes_admission_and_only_the_last_borrow_can_dispose(bool borrowBeforeClose)
    {
        object gate = new();
        int active = 0, releases = 0;
        bool closed = false;
        void DisposeFixture() => releases++;
        if (borrowBeforeClose)
        {
            Assert.True(InferenceIdleAdmission.TryEnter(gate, ref active, ref closed));
            Assert.True(InferenceIdleAdmission.TryEnter(gate, ref active, ref closed));
        }

        bool closeOwnsCleanup = InferenceIdleAdmission.Close(gate, ref active, ref closed);
        Assert.Equal(!borrowBeforeClose, closeOwnsCleanup);
        if (closeOwnsCleanup) DisposeFixture();
        Assert.False(InferenceIdleAdmission.TryEnter(gate, ref active, ref closed));
        Assert.False(InferenceIdleAdmission.Close(gate, ref active, ref closed));
        if (borrowBeforeClose)
        {
            Assert.Equal(0, releases);
            Assert.False(InferenceIdleAdmission.ExitForShutdown(gate, ref active, ref closed));
            Assert.Equal(0, releases);
            Assert.True(InferenceIdleAdmission.ExitForShutdown(gate, ref active, ref closed));
            DisposeFixture();
        }
        Assert.Equal(1, releases);
        Assert.False(InferenceIdleAdmission.Close(gate, ref active, ref closed));
        Assert.False(InferenceIdleAdmission.TryEnter(gate, ref active, ref closed));
        Assert.Equal(0, active);
    }

    private sealed class Fixture
    {
        private readonly object _loadGate = new();
        private int _inFlight;
        private bool _closed;
        internal int Active => Volatile.Read(ref _inFlight);

        internal sealed class Resource { internal bool Disposed; }
        internal Resource? Current { get; private set; } = new();

        internal Resource Borrow()
        {
            Assert.True(InferenceIdleAdmission.TryEnter(_loadGate, ref _inFlight, ref _closed));
            // Fast path reads the current resource outside the lock, as production does. A cold load takes the gate.
            if (Current is { } current) return current;
            lock (_loadGate) return Current ??= new();
        }

        internal void Release() => InferenceIdleAdmission.ExitForShutdown(_loadGate, ref _inFlight, ref _closed);

        internal bool TryUnload(Action? afterIdleClaim = null)
        {
            lock (_loadGate)
            {
                if (Active != 0 || Current is not { } current) return false;
                afterIdleClaim?.Invoke();
                current.Disposed = true;
                Current = null;
                return true;
            }
        }
    }
}
