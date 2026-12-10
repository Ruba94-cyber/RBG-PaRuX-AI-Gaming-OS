using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GamingDisplayModeServiceTests : IDisposable
{
    private const string Monitor = @"\\.\DISPLAY1";
    private const string FirstMonitor = "ABC1000-001122334455";
    private const string SecondMonitor = "ABC1000-001122334456";
    private readonly string _record = Path.Combine(Path.GetTempPath(), "parux-display-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose() { try { File.Delete(_record); } catch { } }

    private sealed class FakeApi : IDisplayModeApi
    {
        public DisplayModeEntry Now = new(1920, 1080, 60, 32, 0, 0);
        public bool Accept = true, FailTemporary, FailPermanent, FailRevert, FailEnumeration;
        public readonly List<string> Log = new();
        public readonly List<DisplayModeEntry> Modes = new()
        {
            new(1920, 1080, 60, 32, 0, 0), new(3840, 2160, 60, 32, 0, 0), new(3840, 2160, 120, 32, 0, 0),
        };
        public Func<DisplayModeEntry, DisplayModeEntry?>? RestoreReadback;
        public bool CurrentUnavailable;
        public Action? OnCurrent;
        public Action? OnPermanentAccepted;
        public Action? OnTemporaryAccepted;
        private bool _restoreAccepted;
        public DisplayModeEntry? Current(string id)
        {
            OnCurrent?.Invoke();
            return CurrentUnavailable ? null :
                _restoreAccepted && RestoreReadback is { } readback ? readback(Now) : Now;
        }
        public Action? OnSupported;
        public IReadOnlyList<DisplayModeEntry> Supported(string id)
        {
            OnSupported?.Invoke();
            return FailEnumeration ? throw new InvalidOperationException("Display temporarily disconnected.") : Modes;
        }
        public Action? OnTest;
        public bool Test(string id, DisplayModeEntry m) { Log.Add("test"); OnTest?.Invoke(); return Accept; }
        public bool ApplyTemporary(string id, DisplayModeEntry m)
        {
            if (FailTemporary || (FailRevert && m.Width == 1920)) return false;
            Log.Add($"temp {m.Width}x{m.Height}@{m.RefreshRateHz}");
            _restoreAccepted = m.Width == 1920;
            Now = m;
            OnTemporaryAccepted?.Invoke();
            return true;
        }
        public bool ApplyPermanent(string id, DisplayModeEntry m)
        {
            if (FailPermanent) return false;
            Log.Add($"perm {m.Width}x{m.Height}@{m.RefreshRateHz}");
            OnPermanentAccepted?.Invoke();
            return true;
        }
    }

    // Simulates a process crash: the change is applied and journaled but the service is never disposed.
    private static void Crash(GamingDisplayModeService service, GamingDisplayModeChangeRequest request) => service.Request(request);

    private bool _monitorPresent = true;
    private string? _stableDisplayId;
    private bool _topologyIncomplete;
    private bool _gamingFlag;

    private GamingDisplayModeService Make(FakeApi api, bool gaming = false, TimeSpan? timeout = null, TimeProvider? clock = null) =>
        new(api, new GamingDisplayTopologyService(() => new GamingDisplayTopologyService.TopologyRead(
                _monitorPresent
                    ? new[] { new GamingDisplayModeDto(Monitor, true, 0, 0, 1920, 1080, 60) { StableId = _stableDisplayId } }
                    : new[] { new GamingDisplayModeDto(@"\.\DISPLAY2", true, 0, 0, 1920, 1080, 60) },
                _topologyIncomplete)),
            () => gaming || _gamingFlag, _record, timeout ?? TimeSpan.FromMinutes(5), clock);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partial_topology_cannot_admit_or_finish_testing_a_display_write(bool duringTest)
    {
        var api = new FakeApi();
        if (duringTest) api.OnTest = () => _topologyIncomplete = true;
        else _topologyIncomplete = true;
        using var service = Make(api);

        if (duringTest)
            Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        else
            Assert.Throws<ArgumentException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        Assert.Equal(duringTest ? new[] { "test" } : Array.Empty<string>(), api.Log);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Partial_topology_leaves_the_confirmed_target_unsaved_until_inventory_recovers()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        _topologyIncomplete = true;

        Assert.True(service.Confirm().Pending);
        Assert.Empty(api.Log);
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        _topologyIncomplete = false;
        Assert.False(service.Confirm().Pending);
        Assert.Equal("perm 3840x2160@60", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partial_omission_never_discards_the_display_restore_point(bool restart)
    {
        var api = new FakeApi();
        using var original = Make(api);
        original.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        _topologyIncomplete = true;
        _monitorPresent = false;

        using var restarted = restart ? Make(api) : null;
        GamingDisplayModeService service = restarted ?? original;
        if (restart) Assert.False(service.RecoverPendingAfterRestart());
        else Assert.True(service.Revert().Pending);
        Assert.True(service.Status().Pending);
        Assert.Empty(api.Log);
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        _topologyIncomplete = false;
        _monitorPresent = true;
        Assert.False(service.Revert().Pending);
        Assert.Equal("temp 1920x1080@60", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void A_partial_inventory_after_listing_restore_modes_still_blocks_the_write()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        api.OnSupported = () => _topologyIncomplete = true;

        Assert.True(service.Revert().Pending);
        Assert.Empty(api.Log);
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        api.OnSupported = null;
        _topologyIncomplete = false;
        Assert.False(service.Revert().Pending);
        Assert.Equal("temp 1920x1080@60", Assert.Single(api.Log));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_partial_inventory_after_a_write_does_not_complete_display_verification(bool confirm, bool restart)
    {
        var api = new FakeApi();
        using var original = Make(api);
        original.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        if (confirm) api.OnPermanentAccepted = () => _topologyIncomplete = true;
        else api.OnTemporaryAccepted = () => _topologyIncomplete = true;

        using var restarted = restart ? Make(api) : null;
        GamingDisplayModeService service = restarted ?? original;
        if (restart) Assert.False(service.RecoverPendingAfterRestart());
        else Assert.True((confirm ? service.Confirm() : service.Revert()).Pending);
        Assert.True(service.Status().Pending);
        Assert.Equal(confirm ? "perm 3840x2160@60" : "temp 1920x1080@60", Assert.Single(api.Log));
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        _topologyIncomplete = false;
        api.OnPermanentAccepted = null;
        api.OnTemporaryAccepted = null;
        Assert.False((confirm ? service.Confirm() : service.Revert()).Pending);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Same_alias_and_mode_are_not_enough_when_the_monitor_changes_during_preflight()
    {
        _stableDisplayId = FirstMonitor;
        var api = new FakeApi { OnTest = () => _stableDisplayId = SecondMonitor };
        using var service = Make(api);

        Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        Assert.Equal("test", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_reused_alias_cannot_confirm_or_restore_another_monitor(bool confirm, bool restart)
    {
        _stableDisplayId = FirstMonitor;
        var api = new FakeApi();
        using var original = Make(api, clock: new ManualClock());
        original.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        _stableDisplayId = SecondMonitor;

        using var restarted = restart ? Make(api, clock: new ManualClock()) : null;
        GamingDisplayModeService service = restarted ?? original;
        bool finished = restart
            ? service.RecoverPendingAfterRestart()
            : !(confirm ? service.Confirm() : service.Revert()).Pending;
        Assert.Empty(api.Log);
        Assert.False(finished);
        Assert.True(service.Status().Pending);
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        _stableDisplayId = FirstMonitor;
        Assert.False(service.Revert().Pending);
        Assert.Equal("temp 1920x1080@60", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void A_monitor_change_inside_current_mode_read_cannot_save_the_previous_monitor_mode()
    {
        _stableDisplayId = FirstMonitor;
        var api = new FakeApi();
        using var service = Make(api, clock: new ManualClock());
        service.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        api.OnCurrent = () => _stableDisplayId = SecondMonitor;

        Assert.True(service.Confirm().Pending);
        Assert.Empty(api.Log);
        Assert.Equal(receipt, File.ReadAllBytes(_record));

        api.OnCurrent = null;
        _stableDisplayId = FirstMonitor;
        Assert.False(service.Confirm().Pending);
        Assert.Equal("perm 3840x2160@60", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void A_disconnected_identified_monitor_keeps_its_restore_point_for_reconnect()
    {
        _stableDisplayId = FirstMonitor;
        var api = new FakeApi();
        using var service = Make(api, clock: new ManualClock());
        service.Request(new(Monitor, 3840, 2160, 60));
        byte[] receipt = File.ReadAllBytes(_record);
        api.Log.Clear();
        _monitorPresent = false;

        Assert.True(service.Revert().Pending);
        Assert.Equal(receipt, File.ReadAllBytes(_record));
        Assert.Empty(api.Log);

        _monitorPresent = true;
        Assert.False(service.Revert().Pending);
        Assert.Equal("temp 1920x1080@60", Assert.Single(api.Log));
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Hot_unplugged_monitor_does_not_leave_the_change_pending_forever()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        _monitorPresent = false;
        var status = service.Revert();
        Assert.False(status.Pending);
        Assert.False(File.Exists(_record));
        _monitorPresent = true;
        api.Now = new(1920, 1080, 60, 32, 0, 0); // replugged monitor starts from its default mode
        Assert.True(service.Request(new(Monitor, 3840, 2160, 60)).Pending);
    }

    [Fact]
    public void Unplugged_monitor_after_restart_clears_the_stale_journal()
    {
        var api = new FakeApi();
        Crash(Make(api), new(Monitor, 3840, 2160, 60));
        _monitorPresent = false;
        api.Log.Clear();
        using var restarted = Make(api);
        Assert.False(restarted.RecoverPendingAfterRestart());
        Assert.False(restarted.Status().Pending);
        Assert.False(File.Exists(_record));
        Assert.DoesNotContain(api.Log, x => x.StartsWith("temp", StringComparison.Ordinal));
    }

    [Fact]
    public void Dispose_with_an_unconfirmed_change_restores_the_previous_mode()
    {
        var api = new FakeApi();
        var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        service.Dispose();
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Dispose_after_confirm_does_not_touch_the_display()
    {
        var api = new FakeApi();
        var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        service.Confirm();
        api.Log.Clear();
        service.Dispose();
        Assert.Empty(api.Log);
        Assert.Equal(3840, api.Now.Width);
    }

    [Fact]
    public void Gaming_starting_during_the_driver_test_prevents_the_change()
    {
        var api = new FakeApi { OnTest = () => { } };
        using var service = Make(api);
        api.OnTest = () => _gamingFlag = true;
        Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        Assert.DoesNotContain(api.Log, l => l.StartsWith("temp"));
        Assert.False(File.Exists(_record));
        Assert.False(service.Status().Pending);
    }

    [Fact]
    public async Task Stale_timer_callback_never_reverts_a_newer_change()
    {
        var api = new FakeApi();
        using var service = Make(api, timeout: TimeSpan.FromMilliseconds(400));
        service.Request(new(Monitor, 3840, 2160, 60));
        service.Confirm();
        service.Request(new(Monitor, 1920, 1080, 60)); // new pending, new generation
        service.Confirm();
        service.Request(new(Monitor, 3840, 2160, 120));
        // Only the latest change's own timeout may revert it.
        await Task.Delay(100);
        Assert.True(service.Status().Pending);
        Assert.Equal(120, api.Now.RefreshRateHz);
        for (int i = 0; i < 50 && api.Now.Width != 1920; i++) await Task.Delay(50);
        Assert.Equal(1920, api.Now.Width);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("position")]
    [InlineData("unavailable")]
    public void Request_rechecks_the_exact_restore_state_after_the_driver_test(string change)
    {
        var api = new FakeApi();
        using var service = Make(api);
        api.OnTest = () =>
        {
            switch (change)
            {
                case "refresh": api.Now = api.Now with { RefreshRateHz = 75 }; break;
                case "position": api.Now = api.Now with { X = 64 }; break;
                case "unavailable": api.CurrentUnavailable = true; break;
            }
        };

        var error = Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));

        Assert.Contains("live display mode", error.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "test" }, api.Log);
        Assert.False(File.Exists(_record));
        Assert.False(service.Status().Pending);
        Assert.Equal(change == "refresh" ? 75 : 60, api.Now.RefreshRateHz);
        Assert.Equal(change == "position" ? 64 : 0, api.Now.X);
    }

    [Fact]
    public void Request_tests_then_applies_temporarily_and_records_a_restore_point()
    {
        var api = new FakeApi();
        using var service = Make(api);
        var status = service.Request(new(Monitor, 3840, 2160, 60));
        Assert.True(status.Pending);
        Assert.Equal(new[] { "test", "temp 3840x2160@60" }, api.Log);
        Assert.True(File.Exists(_record));
    }

    [Fact]
    public void Confirm_cannot_save_after_elapsed_deadline_even_before_the_timer_callback_runs()
    {
        var clock = new ManualClock();
        var api = new FakeApi();
        using var service = Make(api, timeout: TimeSpan.FromSeconds(15), clock: clock);
        Assert.Equal(15, service.Request(new(Monitor, 3840, 2160, 120)).SecondsRemaining);

        clock.JumpUtc(TimeSpan.FromHours(3));
        clock.AdvanceElapsed(TimeSpan.FromSeconds(5));
        Assert.Equal(10, service.Status().SecondsRemaining);

        clock.JumpUtc(TimeSpan.FromHours(-6));
        clock.AdvanceElapsed(TimeSpan.FromSeconds(10));
        Assert.Equal(0, service.Status().SecondsRemaining);
        Assert.False(service.Confirm().Pending);
        Assert.DoesNotContain(api.Log, x => x.StartsWith("perm", StringComparison.Ordinal));
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));

        api.Log.Clear();
        clock.FireDue();
        Assert.Empty(api.Log);
    }

    [Fact]
    public void Confirm_saves_the_mode_and_clears_the_restore_point()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 120));
        var status = service.Confirm();
        Assert.False(status.Pending);
        Assert.Contains("perm 3840x2160@120", api.Log);
        Assert.False(File.Exists(_record));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Confirm_requires_the_exact_live_mode_before_and_after_the_save(bool afterSave, bool unavailable)
    {
        var clock = new ManualClock();
        var api = new FakeApi();
        using var service = Make(api, clock: clock);
        service.Request(new(Monitor, 3840, 2160, 120));
        byte[] originalRecord = File.ReadAllBytes(_record);

        void ChangeReadback()
        {
            if (unavailable) api.CurrentUnavailable = true;
            else api.Now = api.Now with { Y = 1 };
        }

        if (afterSave) api.OnPermanentAccepted = ChangeReadback;
        else ChangeReadback();

        var status = service.Confirm();
        Assert.True(status.Pending);
        Assert.True(status.SecondsRemaining > 0);
        Assert.Equal(originalRecord, File.ReadAllBytes(_record));
        Assert.Equal(afterSave ? 1 : 0, api.Log.Count(entry => entry.StartsWith("perm ", StringComparison.Ordinal)));
        Assert.Contains(afterSave ? "accepted the save" : "not saved", status.Message);

        api.CurrentUnavailable = false;
        clock.FireDue();
        Assert.False(service.Status().Pending);
        Assert.Equal(new DisplayModeEntry(1920, 1080, 60, 32, 0, 0), api.Now);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Failed_permanent_confirm_keeps_pending_restore_journal_and_allows_manual_revert()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 120));
        api.FailPermanent = true;
        var status = service.Confirm();
        Assert.True(status.Pending);
        Assert.True(File.Exists(_record));
        Assert.Equal(3840, api.Now.Width);
        Assert.Contains("unconfirmed", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(service.Revert().Pending);
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Failed_startup_restore_remains_retryable_without_confirming_the_old_mode()
    {
        var api = new FakeApi();
        Crash(Make(api), new(Monitor, 3840, 2160, 60));
        api.FailRevert = true;
        using var restarted = Make(api);
        Assert.False(restarted.RecoverPendingAfterRestart());
        Assert.True(File.Exists(_record));
        Assert.True(restarted.Status().Pending);
        Assert.Throws<InvalidOperationException>(() => restarted.Confirm());

        api.FailRevert = false;
        Assert.False(restarted.Revert().Pending);
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Restart_does_not_apply_an_unavailable_saved_display_mode()
    {
        var api = new FakeApi();
        Crash(Make(api), new(Monitor, 3840, 2160, 120));
        api.Modes.RemoveAll(m => m.Width == 1920);
        api.Log.Clear();
        using var restarted = Make(api);
        Assert.False(restarted.RecoverPendingAfterRestart());
        Assert.DoesNotContain(api.Log, x => x.StartsWith("temp", StringComparison.Ordinal));
        Assert.True(File.Exists(_record));
        Assert.True(restarted.Status().Pending);
        Assert.True(restarted.Revert().Pending);
        api.Modes.Add(new(1920, 1080, 60, 32, 0, 0));
        Assert.False(restarted.Revert().Pending);
    }

    [Fact]
    public void Revert_restores_the_previous_mode()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        Assert.False(service.Revert().Pending);
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public async Task Unconfirmed_change_reverts_by_itself_after_the_timeout()
    {
        var api = new FakeApi();
        using var service = Make(api, timeout: TimeSpan.FromMilliseconds(150));
        service.Request(new(Monitor, 3840, 2160, 60));
        for (int i = 0; i < 50 && api.Now.Width != 1920; i++) await Task.Delay(50);
        Assert.Equal(1920, api.Now.Width);
        Assert.False(service.Status().Pending);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Failed_revert_keeps_the_restore_record_for_a_retry()
    {
        var api = new FakeApi();
        using var service = Make(api);
        service.Request(new(Monitor, 3840, 2160, 60));
        api.FailRevert = true;
        Assert.True(service.Revert().Pending);
        Assert.True(File.Exists(_record));
        api.FailRevert = false;
        Assert.False(service.Revert().Pending);
        Assert.Equal(1920, api.Now.Width);
    }

    [Theory]
    [InlineData("manual", false)]
    [InlineData("manual", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    [InlineData("timer", false)]
    [InlineData("timer", true)]
    public void Restore_requires_positive_exact_readback_before_clearing_the_journal(string trigger, bool wrongPosition)
    {
        var clock = new ManualClock();
        var api = new FakeApi();
        using var service = Make(api, clock: clock);
        service.Request(new(Monitor, 3840, 2160, 60));
        byte[] originalRecord = File.ReadAllBytes(_record);
        api.RestoreReadback = mode => wrongPosition ? mode with { X = 1 } : null;

        using var restarted = trigger == "restart" ? Make(api) : null;
        var recovering = restarted ?? service;
        if (restarted is not null)
            Assert.False(restarted.RecoverPendingAfterRestart());
        else if (trigger == "timer")
            clock.FireDue();
        else
            Assert.True(service.Revert().Pending);

        Assert.Contains("could not verify", recovering.Status().Message);
        Assert.True(recovering.Status().Pending);
        Assert.Equal(originalRecord, File.ReadAllBytes(_record));
        Assert.Contains("temp 1920x1080@60", api.Log);
        api.RestoreReadback = null;
        Assert.False(recovering.Revert().Pending);
        Assert.False(File.Exists(_record));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private long _timestamp;
        private Action? _fire;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void JumpUtc(TimeSpan interval) => _now += interval;
        public void AdvanceElapsed(TimeSpan interval) => _timestamp += interval.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            _fire = () => { JumpUtc(dueTime); AdvanceElapsed(dueTime); callback(state); };
            return new FixtureTimer();
        }

        public void FireDue() => (Interlocked.Exchange(ref _fire, null) ?? throw new InvalidOperationException())();

        private sealed class FixtureTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void Restart_recovery_reverts_a_change_that_was_never_confirmed()
    {
        var api = new FakeApi();
        Crash(Make(api), new(Monitor, 3840, 2160, 60));
        Assert.Equal(3840, api.Now.Width);
        using var restarted = Make(api);
        Assert.True(restarted.RecoverPendingAfterRestart());
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Driver_enumeration_failure_retains_display_journal_for_later_manual_retry()
    {
        var api = new FakeApi();
        Crash(Make(api), new(Monitor, 3840, 2160, 60));
        api.FailEnumeration = true;
        using var restarted = Make(api);
        Assert.False(restarted.RecoverPendingAfterRestart());
        Assert.True(restarted.Status().Pending);
        Assert.True(File.Exists(_record));
        api.FailEnumeration = false;
        Assert.False(restarted.Revert().Pending);
        Assert.Equal(1920, api.Now.Width);
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Gaming_unknown_monitor_unsupported_mode_and_driver_rejection_change_nothing()
    {
        var api = new FakeApi();
        Assert.Throws<InvalidOperationException>(() => Make(api, gaming: true).Request(new(Monitor, 3840, 2160, 60)));
        using var service = Make(api);
        Assert.Throws<ArgumentException>(() => service.Request(new(@"\\.\DISPLAY9", 3840, 2160, 60)));
        Assert.Throws<ArgumentException>(() => service.Request(new(Monitor, 1234, 777, 60)));
        api.Accept = false;
        Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        Assert.DoesNotContain(api.Log, l => l.StartsWith("temp"));
        Assert.False(File.Exists(_record));
    }

    [Fact]
    public void Apply_failure_deletes_the_record_and_second_request_is_refused_while_pending()
    {
        var api = new FakeApi { FailTemporary = true };
        using var service = Make(api);
        Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 60)));
        Assert.False(File.Exists(_record));
        api.FailTemporary = false;
        service.Request(new(Monitor, 3840, 2160, 60));
        Assert.Throws<InvalidOperationException>(() => service.Request(new(Monitor, 3840, 2160, 120)));
    }

    [Fact]
    public void Requesting_the_current_mode_is_a_no_op()
    {
        var api = new FakeApi();
        using var service = Make(api);
        Assert.False(service.Request(new(Monitor, 1920, 1080, 60)).Pending);
        Assert.Empty(api.Log);
    }
}

public sealed class GamingDisplayModeListTests
{
    [Fact]
    public void Modes_are_distinct_sorted_largest_first_and_only_for_known_monitors()
    {
        var topology = new GamingDisplayTopologyService(() => new[] { new GamingDisplayModeDto(@"\.\DISPLAY1", true, 0, 0, 1920, 1080, 60) });
        var api = new ListApi();
        using var service = new GamingDisplayModeService(api, topology, () => false,
            Path.Combine(Path.GetTempPath(), "parux-modes-" + Guid.NewGuid().ToString("N") + ".json"), TimeSpan.FromMinutes(1));
        var modes = service.Modes(@"\.\DISPLAY1");
        Assert.Equal(new[] { (3840, 2160, 120), (3840, 2160, 60), (1920, 1080, 60) },
            modes.Select(m => (m.Width, m.Height, m.RefreshRateHz)).ToArray());
        Assert.Throws<ArgumentException>(() => service.Modes(@"\.\DISPLAY7"));
    }

    private sealed class ListApi : IDisplayModeApi
    {
        public DisplayModeEntry? Current(string id) => null;
        public IReadOnlyList<DisplayModeEntry> Supported(string id) => new DisplayModeEntry[]
        {
            new(1920, 1080, 60, 32, 0, 0), new(1920, 1080, 60, 16, 0, 0), new(3840, 2160, 60, 32, 0, 0),
            new(3840, 2160, 120, 32, 0, 0), new(640, 480, 1, 32, 0, 0),
        };
        public bool Test(string id, DisplayModeEntry m) => true;
        public bool ApplyTemporary(string id, DisplayModeEntry m) => true;
        public bool ApplyPermanent(string id, DisplayModeEntry m) => true;
    }
}
