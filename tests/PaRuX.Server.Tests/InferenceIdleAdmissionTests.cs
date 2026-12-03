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

    private sealed class Fixture
    {
        private readonly object _loadGate = new();
        private int _inFlight;
        internal int Active => Volatile.Read(ref _inFlight);

        internal sealed class Resource { internal bool Disposed; }
        internal Resource? Current { get; private set; } = new();

        internal Resource Borrow()
        {
            InferenceIdleAdmission.Enter(_loadGate, ref _inFlight);
            // Fast path reads the current resource outside the lock, as production does. A cold load takes the gate.
            if (Current is { } current) return current;
            lock (_loadGate) return Current ??= new();
        }

        internal void Release() => Interlocked.Decrement(ref _inFlight);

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
