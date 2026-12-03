using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Deterministic queued-callback scenarios; real filesystem delivery has separate smoke tests.</summary>
public sealed class KnowledgeFolderWatcherDebounceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-watch-deadline-");
    private readonly ManualClock _clock = new();
    private readonly List<string> _calls = [];

    [Fact]
    public void A_queued_callback_cannot_consume_a_newer_quiet_window_and_two_bursts_run_once_each()
    {
        using var watcher = NewWatcher();
        var (change, timer) = Watch(watcher);
        change("first.txt");
        _clock.Advance(80);
        change("newest.txt");
        _clock.Advance(20); // old callback was queued for t=100
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(80), timer.DueIn);
        _clock.Advance(79);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        _clock.Advance(1);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(new[] { "source" }, _calls);

        _clock.Advance(200);
        change("next-burst.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(new[] { "source", "source" }, _calls);
    }

    [Fact]
    public void Old_filesystem_and_timer_callbacks_cannot_modify_a_replacement_with_the_same_source_id()
    {
        using var watcher = NewWatcher();
        var (oldChange, oldTimer) = Watch(watcher);
        oldChange("old.txt");
        var (freshChange, freshTimer) = Watch(watcher);
        Assert.True(oldTimer.WasDisposed);
        int freshChanges = freshTimer.ScheduleCount;
        oldChange("late-old.txt");
        oldTimer.DeliverQueued();
        Assert.Equal(freshChanges, freshTimer.ScheduleCount);

        freshChange("new.txt");
        _clock.Advance(100);
        oldTimer.DeliverQueued();
        Assert.Empty(_calls);
        freshTimer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_gaming_retry_cannot_shorten_the_latest_fresh_quiet_interval()
    {
        bool gaming = true;
        using var watcher = NewWatcher(() => gaming);
        var (change, timer) = Watch(watcher);
        change("first.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);

        _clock.Advance(260);
        change("newest.txt"); // quiet ends at t=460, original Gaming retry was t=400.
        gaming = false;
        _clock.Advance(40);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(60), timer.DueIn);
        _clock.Advance(60);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_failed_gaming_probe_defers_without_losing_the_pending_burst()
    {
        bool probeUnavailable = true;
        using var watcher = NewWatcher(() => probeUnavailable
            ? throw new InvalidOperationException("inert unavailable mode fixture")
            : false);
        var (change, timer) = Watch(watcher);
        change("pending.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);
        probeUnavailable = false;
        _clock.Advance(300);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Gaming_probe_cannot_claim_an_event_that_arrived_during_the_probe()
    {
        Action? duringProbe = null;
        using var watcher = NewWatcher(() => { var action = duringProbe; duringProbe = null; action?.Invoke(); return false; });
        var (change, timer) = Watch(watcher);
        duringProbe = () => change("new-during-probe.txt");
        change("old.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(100), timer.DueIn);
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Gaming_probe_cannot_claim_a_replacement_registration()
    {
        Action? duringProbe = null;
        using var watcher = NewWatcher(() => { var action = duringProbe; duringProbe = null; action?.Invoke(); return false; });
        var (change, timer) = Watch(watcher);
        duringProbe = () => Watch(watcher).Change("replacement.txt");
        change("old.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.True(timer.WasDisposed);
        _clock.Advance(100);
        _clock.Timers[^1].DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Failure_during_setup_never_leaves_a_live_registration()
    {
        using var watcher = NewWatcher();
        _clock.FailNewTimer = true;
        Assert.Throws<InvalidOperationException>(() => Watch(watcher));
        Assert.False(watcher.IsWatching("source"));
        _clock.FailNewTimer = false;
        var (change, timer) = Watch(watcher);
        change("recovered.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    private KnowledgeFolderWatcher NewWatcher(Func<bool>? gaming = null) =>
        new(_calls.Add, gaming ?? (() => false), TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(300), Path.Combine(_root.FullName, "app-data"), _clock);

    private (Action<string> Change, ManualTimer Timer) Watch(KnowledgeFolderWatcher watcher)
    {
        var folder = _root.CreateSubdirectory("source-folder").FullName;
        Assert.True(watcher.Watch("source", folder, consentBroad: true));
        var callback = watcher.CaptureChangeCallbackForTests("source");
        return (path => callback(Path.Combine(folder, path)), _clock.Timers[^1]);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public List<ManualTimer> Timers { get; } = [];
        public bool FailNewTimer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (FailNewTimer) throw new InvalidOperationException("fixture timer setup failed");
            var timer = new ManualTimer(callback, state);
            Timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool WasDisposed;
        public int ScheduleCount;
        public TimeSpan DueIn;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.False(WasDisposed);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            ScheduleCount++;
            DueIn = dueTime;
            return true;
        }

        // Simulate a callback already queued by the timer thread, even when
        // Change or Dispose happened before that callback got to execute.
        public void DeliverQueued() => callback(state);
        public void Dispose() => WasDisposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
