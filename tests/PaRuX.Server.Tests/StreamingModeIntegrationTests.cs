using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Windows adapters, startup recovery wiring and the streaming API. Everything uses fakes: no real display or Sunshine is touched.</summary>
public sealed class StreamingModeIntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-stream-int-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "journal.json");
    public StreamingModeIntegrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ---- fakes ----

    private sealed class FakeModeApi : IDisplayModeApi
    {
        public DisplayModeEntry Now = new(1920, 1080, 60, 32, 0, 0);
        public List<DisplayModeEntry> Modes = new()
        {
            new(1920, 1080, 60, 32, 0, 0), new(1920, 1080, 120, 32, 0, 0), new(2560, 1440, 60, 32, 0, 0), new(3840, 2160, 60, 32, 0, 0)
        };
        public bool RejectTest, RejectApply;
        public readonly List<string> Calls = new();
        public Func<DisplayJournalEntry?>? AtApply; // observes the journal at the moment of the change
        public string? LastAppliedDisplay;
        public Action? AtRead;
        public DisplayModeEntry? Current(string displayId) { AtRead?.Invoke(); return Now; }
        public IReadOnlyList<DisplayModeEntry> Supported(string displayId) => Modes;
        public Action? AtTest;
        public bool Test(string displayId, DisplayModeEntry mode) { Calls.Add("test"); AtTest?.Invoke(); return !RejectTest; }
        public bool ApplyTemporary(string displayId, DisplayModeEntry mode)
        {
            Calls.Add("apply");
            LastAppliedDisplay = displayId;
            AtApply?.Invoke();
            if (RejectApply) return false;
            Now = mode; return true;
        }
        public bool ApplyPermanent(string displayId, DisplayModeEntry mode) { Calls.Add("PERMANENT"); return true; }
    }

    private static GamingDisplayTopologyService Topology(params string[] ids) => new(() =>
        ids.Select(id => new GamingDisplayModeDto(id, true, 0, 0, 1920, 1080, 60)).ToArray());

    private sealed class FakeHost : IStreamingHost
    {
        public SunshineProbe Probe = new(true, false);
        public int Starts, Stops;
        public SunshineProbe ProbeSunshine() => Probe;
        public Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct) { Starts++; return Task.FromResult(new OwnedProcessHandle(7, DateTime.UtcNow)); }
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle h, CancellationToken ct) { Stops++; return Task.FromResult(true); }
    }

    private sealed class MemoryLogger : ILogger
    {
        public readonly List<(LogLevel Level, string Text)> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception)));
    }

    private sealed class ScriptedController : IStreamingDisplayController
    {
        public Func<DisplayJournalEntry, RestoreOutcome> OnRestore = _ => RestoreOutcome.Restored;
        public string? Read(string displayId, DisplayChangeKind kind) => null;
        public bool Apply(string displayId, DisplayChangeKind kind, string value) => false;
        public RestoreOutcome Restore(DisplayJournalEntry entry) => OnRestore(entry);
    }

    // ---- display controller ----

    [Fact]
    public void Controller_changes_resolution_temporarily_and_restores_the_exact_previous_mode()
    {
        var api = new FakeModeApi();
        var c = new WindowsStreamingDisplayController(api, Topology("D1"));
        string? previous = c.Read("D1", DisplayChangeKind.Resolution);
        Assert.Equal("1920,1080,60,32,0,0", previous);

        Assert.True(c.Apply("D1", DisplayChangeKind.Resolution, "3840x2160"));
        Assert.Equal(3840, api.Now.Width);
        Assert.DoesNotContain("PERMANENT", api.Calls);

        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1", previous!, "3840x2160", DateTime.UtcNow, "t");
        Assert.Equal(RestoreOutcome.Restored, c.Restore(entry));
        Assert.Equal(new DisplayModeEntry(1920, 1080, 60, 32, 0, 0), api.Now);
        Assert.DoesNotContain("PERMANENT", api.Calls);
    }

    [Fact]
    public void Controller_refresh_rate_keeps_resolution_and_resolution_prefers_current_refresh()
    {
        var api = new FakeModeApi();
        var c = new WindowsStreamingDisplayController(api, Topology("D1"));
        Assert.True(c.Apply("D1", DisplayChangeKind.RefreshRate, "120"));
        Assert.Equal(new DisplayModeEntry(1920, 1080, 120, 32, 0, 0), api.Now);
        Assert.True(c.Apply("D1", DisplayChangeKind.Resolution, "2560x1440"));
        Assert.Equal(2560, api.Now.Width);
    }

    [Theory]
    [InlineData("1234x999")]   // not listed
    [InlineData("abc")]
    [InlineData("-1920x1080")]
    [InlineData("1920x")]
    public void Controller_rejects_unlisted_or_malformed_resolution_without_calling_windows_apply(string value)
    {
        var api = new FakeModeApi();
        var c = new WindowsStreamingDisplayController(api, Topology("D1"));
        Assert.False(c.Apply("D1", DisplayChangeKind.Resolution, value));
        Assert.DoesNotContain("apply", api.Calls);
    }

    [Fact]
    public void Controller_refuses_unknown_monitor_hdr_and_driver_rejection()
    {
        var api = new FakeModeApi();
        var c = new WindowsStreamingDisplayController(api, Topology("D1"));
        Assert.Null(c.Read("OTHER", DisplayChangeKind.Resolution));
        Assert.False(c.Apply("OTHER", DisplayChangeKind.Resolution, "3840x2160"));
        Assert.Null(c.Read("D1", DisplayChangeKind.Hdr));
        Assert.False(c.Apply("D1", DisplayChangeKind.Hdr, "on"));
        Assert.Equal(RestoreOutcome.Failed, c.Restore(new DisplayJournalEntry("h", DisplayChangeKind.Hdr, "D1", "off", "on", DateTime.UtcNow, "t")));
        api.RejectTest = true;
        Assert.False(c.Apply("D1", DisplayChangeKind.Resolution, "3840x2160"));
        Assert.DoesNotContain("apply", api.Calls);
    }

    [Fact]
    public async Task Hdr_session_journals_original_state_and_restores_the_same_tv_after_rename()
    {
        GamingDisplayModeDto Monitor(string name, string stable) =>
            new GamingDisplayModeDto(name, true, 0, 0, 3840, 2160, 60) { StableId = stable };
        var monitors = new[] { Monitor("D1", "tvA") };
        var topology = new GamingDisplayTopologyService(() => monitors);
        var journal = new DisplayChangeJournal(JournalPath);
        var states = new Dictionary<string, string> { ["D1"] = "off", ["D2"] = "on" };
        var writes = new List<string>();
        var controller = new WindowsStreamingDisplayController(new FakeModeApi(), topology,
            id => states.GetValueOrDefault(id), (id, stable, before, after) =>
            {
                Assert.Equal("tvA", stable);
                Assert.Single(journal.Pending());
                if (states[id] != before) return false;
                writes.Add(id + ":" + after);
                states[id] = after;
                return true;
            });
        var svc = new StreamingModeService(new FakeHost(), controller, journal, TimeSpan.FromSeconds(2),
            () => StreamingModeService.FromTopology(topology.Snapshot()));
        Assert.False(controller.Apply("D1", DisplayChangeKind.Hdr, "on")); // raw writes are unavailable
        var start = await svc.StartAsync(new StreamingStartRequest(true,
            new StreamingDisplayTarget("D1", DisplayChangeKind.Hdr, "on", "tvA"), true), default);
        Assert.Equal(StreamingState.Active, start.State);
        Assert.Equal("on", states["D1"]);
        var confirmed = Assert.Single(journal.Pending());
        Assert.Equal("off", confirmed.PreviousValue);
        Assert.Equal("on", confirmed.ExpectedAppliedMode);
        Assert.True(confirmed.AppliedModeObserved);
        monitors = new[] { Monitor("D1", "tvB") };
        Assert.Equal(StreamingState.Failed, (await svc.StopAsync()).State);
        Assert.Single(journal.Pending());
        Assert.Single(writes);
        monitors = new[] { Monitor("D1", "tvB"), Monitor("D2", "tvA") };
        Assert.Equal(StreamingState.Idle, (await svc.StopAsync()).State);
        Assert.Equal("off", states["D2"]);
        Assert.Equal("on", states["D1"]);
        Assert.Equal(new[] { "D1:on", "D2:off" }, writes);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Hdr_start_refusal_cannot_undo_an_independent_change_after_the_journal_is_written()
    {
        var topology = new GamingDisplayTopologyService(() =>
            [new GamingDisplayModeDto("D1", true, 0, 0, 1920, 1080, 60) { StableId = "tvA" }]);
        var journal = new DisplayChangeJournal(JournalPath);
        string current = "off";
        int writes = 0;
        var controller = new WindowsStreamingDisplayController(new FakeModeApi(), topology,
            _ =>
            {
                if (journal.Pending().Count != 0 && current == "off") current = "on";
                return current;
            },
            (_, _, _, value) => { writes++; current = value; return true; });
        var svc = new StreamingModeService(new FakeHost(), controller, journal, TimeSpan.FromSeconds(2),
            () => StreamingModeService.FromTopology(topology.Snapshot()));

        var start = await svc.StartAsync(new StreamingStartRequest(true,
            new StreamingDisplayTarget("D1", DisplayChangeKind.Hdr, "on", "tvA"), true), default);

        Assert.Equal(StreamingState.Failed, start.State);
        Assert.True(start.DisplayRestorePending);
        Assert.False(Assert.Single(journal.Pending()).AppliedModeObserved);
        Assert.Equal("on", current);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(false, "3840x2160")]
    [InlineData(true, "120")]
    public void Journaled_streaming_mode_never_applies_after_the_display_alias_moves(bool refreshRate, string requested)
    {
        DisplayChangeKind kind = refreshRate ? DisplayChangeKind.RefreshRate : DisplayChangeKind.Resolution;
        string stable = "tvA";
        var api = new FakeModeApi { AtTest = () => stable = "tvB" };
        var controller = new WindowsStreamingDisplayController(api, new GamingDisplayTopologyService(() =>
            [new GamingDisplayModeDto("D1", true, 0, 0, 1920, 1080, 60) { StableId = stable }]));
        var entry = new DisplayJournalEntry("e", kind, "D1", "1920,1080,60,32,0,0", requested,
            DateTime.UtcNow, StreamingModeService.JournalOwner, "tvA");

        entry = Assert.IsType<DisplayJournalEntry>(controller.PrepareJournaled(entry));
        Assert.False(controller.ApplyJournaled(entry));
        Assert.Contains("test", api.Calls);
        Assert.DoesNotContain("apply", api.Calls);
        Assert.Equal(RestoreOutcome.Failed, controller.Restore(entry));
        Assert.DoesNotContain("apply", api.Calls);
    }

    [Fact]
    public void Journaled_streaming_refuses_an_alias_conflict_hidden_by_read_only_normalization()
    {
        var topology = new GamingDisplayTopologyService(() =>
        [
            new GamingDisplayModeDto("D1", true, 0, 0, 1920, 1080, 60) { StableId = "tvA" },
            new GamingDisplayModeDto("d1", false, 0, 0, 1920, 1080, 60) { StableId = "tvB" }
        ]);
        Assert.Single(topology.Snapshot().Displays);
        var api = new FakeModeApi();
        var controller = new WindowsStreamingDisplayController(api, topology);
        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1",
            "1920,1080,60,32,0,0", "3840x2160", DateTime.UtcNow, StreamingModeService.JournalOwner, "tvA");

        entry = entry with { ExpectedAppliedMode = "on" };
        Assert.False(controller.ApplyJournaled(entry));
        Assert.False(controller.ApplyJournaled(entry with { StableId = null }));
        Assert.Equal(RestoreOutcome.Failed, controller.Restore(entry));
        Assert.Empty(api.Calls);
    }

    [Fact]
    public void Streaming_restore_does_not_retire_a_journal_on_another_monitors_matching_mode()
    {
        string stable = "tvA";
        var api = new FakeModeApi { AtRead = () => stable = "tvB" };
        var controller = new WindowsStreamingDisplayController(api, new GamingDisplayTopologyService(() =>
            [new GamingDisplayModeDto("D1", true, 0, 0, 1920, 1080, 60) { StableId = stable }]));
        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1",
            "1920,1080,60,32,0,0", "3840x2160", DateTime.UtcNow, StreamingModeService.JournalOwner, "tvA");

        Assert.Equal(RestoreOutcome.Failed, controller.Restore(entry));
        Assert.DoesNotContain("apply", api.Calls);
    }

    [Fact]
    public void Journaled_streaming_mode_does_not_apply_or_restore_over_an_unrelated_change()
    {
        var changed = new DisplayModeEntry(2560, 1440, 60, 32, 0, 0);
        var api = new FakeModeApi();
        api.AtTest = () => api.Now = changed;
        var controller = new WindowsStreamingDisplayController(api, Topology("D1"));
        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1",
            "1920,1080,60,32,0,0", "3840x2160", DateTime.UtcNow, StreamingModeService.JournalOwner);

        entry = Assert.IsType<DisplayJournalEntry>(controller.PrepareJournaled(entry));
        Assert.False(controller.ApplyJournaled(entry));
        Assert.Equal(RestoreOutcome.Failed, controller.Restore(entry));
        Assert.Equal(changed, api.Now);
        Assert.DoesNotContain("apply", api.Calls);
    }

    [Fact]
    public void Hdr_controller_refuses_stale_snapshot_and_unknown_color_without_writing()
    {
        var topology = new GamingDisplayTopologyService(() => new[] {
            new GamingDisplayModeDto("D1", true, 0, 0, 3840, 2160, 60) { StableId = "tvA" }
        });
        int writes = 0;
        var controller = new WindowsStreamingDisplayController(new FakeModeApi(), topology,
            _ => "on", (_, _, _, _) => { writes++; return true; });
        var entry = new DisplayJournalEntry("h", DisplayChangeKind.Hdr, "D1", "off", "on",
            DateTime.UtcNow, StreamingModeService.JournalOwner, "tvA");
        entry = entry with { ExpectedAppliedMode = "on" };
        Assert.False(controller.ApplyJournaled(entry));
        Assert.False(controller.ApplyJournaled(entry with { StableId = null }));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void Controller_restore_outcomes_for_gone_monitor_unreadable_topology_and_corrupt_token()
    {
        var api = new FakeModeApi();
        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1", "1920,1080,60,32,0,0", "x", DateTime.UtcNow, "t");
        Assert.Equal(RestoreOutcome.NotApplicable, new WindowsStreamingDisplayController(api, Topology("D2")).Restore(entry));
        Func<IReadOnlyList<GamingDisplayModeDto>> read = () => throw new InvalidOperationException("driver busy");
        var unreadable = new GamingDisplayTopologyService(read);
        Assert.Equal(RestoreOutcome.Failed, new WindowsStreamingDisplayController(api, unreadable).Restore(entry));
        Assert.Equal(RestoreOutcome.Failed, new WindowsStreamingDisplayController(api, Topology("D1"))
            .Restore(entry with { PreviousValue = "garbage" }));
        api.Modes.Clear(); // previous mode no longer listed: keep the restore point
        api.Now = new DisplayModeEntry(3840, 2160, 60, 32, 0, 0);
        Assert.Equal(RestoreOutcome.Failed, new WindowsStreamingDisplayController(api, Topology("D1")).Restore(entry));
    }

    [Fact]
    public void Controller_recovers_stable_monitor_after_windows_name_changes_and_never_touches_reused_name()
    {
        var api = new FakeModeApi { Now = new DisplayModeEntry(3840, 2160, 60, 32, 0, 0) };
        var entry = new DisplayJournalEntry("e", DisplayChangeKind.Resolution, "D1",
            "1920,1080,60,32,0,0", "3840x2160", DateTime.UtcNow, "t", "tvA");
        GamingDisplayModeDto A(string name, string stable) =>
            new GamingDisplayModeDto(name, true, 0, 0, 1920, 1080, 60) { StableId = stable };
        var monitors = new[] { A("D1", "tvB") };
        var controller = new WindowsStreamingDisplayController(api, new GamingDisplayTopologyService(() => monitors));
        Assert.Equal(RestoreOutcome.Failed, controller.Restore(entry));
        Assert.DoesNotContain("apply", api.Calls);
        monitors = new[] { A("D1", "tvB"), A("D2", "tvA") };
        Assert.Equal(RestoreOutcome.Restored, controller.Restore(entry));
        Assert.Equal("D2", api.LastAppliedDisplay);
        Assert.Equal(1920, api.Now.Width);
    }

    [Fact]
    public async Task Service_writes_the_journal_before_the_display_is_changed_and_removes_it_after_restore()
    {
        var api = new FakeModeApi();
        var journal = new DisplayChangeJournal(JournalPath);
        DisplayJournalEntry? pendingAtApply = null;
        api.AtApply = () =>
        {
            pendingAtApply = Assert.Single(journal.Pending(StreamingModeService.JournalOwner));
            return null;
        };
        var svc = new StreamingModeService(new FakeHost(), new WindowsStreamingDisplayController(api, Topology("D1")), journal, TimeSpan.FromSeconds(2));

        StreamingStatus started = await svc.StartAsync(new StreamingStartRequest(true, new StreamingDisplayTarget("D1", DisplayChangeKind.Resolution, "3840x2160"), true), default);
        Assert.Equal(StreamingState.Active, started.State);
        Assert.NotNull(pendingAtApply);
        Assert.Equal("3840,2160,60,32,0,0", pendingAtApply.ExpectedAppliedMode);
        Assert.False(pendingAtApply.AppliedModeObserved);
        Assert.True(Assert.Single(journal.Pending(StreamingModeService.JournalOwner)).AppliedModeObserved);

        StreamingStatus stopped = await svc.StopAsync();
        Assert.Equal(StreamingState.Idle, stopped.State);
        Assert.Empty(journal.Pending());
        Assert.Equal(1920, api.Now.Width);
    }

    // ---- host ----

    [Fact]
    public async Task Host_never_stops_a_process_it_did_not_start_and_probe_reports_installed_and_running()
    {
        var host = new WindowsStreamingHost(() => null, () => true);
        Assert.False(await host.StopOwnedSunshineAsync(new OwnedProcessHandle(Environment.ProcessId, DateTime.UtcNow), default));
        Assert.Equal(new SunshineProbe(true, true), host.ProbeSunshine());
        Assert.Equal(new SunshineProbe(false, false), new WindowsStreamingHost(() => null, () => false).ProbeSunshine());
        Assert.Equal(new SunshineProbe(true, false), new WindowsStreamingHost(() => "C:\\x\\sunshine.exe", () => false).ProbeSunshine());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new WindowsStreamingHost(() => null, () => false).StartSunshineAsync(default));
    }

    // ---- startup recovery wiring ----

    private DisplayChangeJournal SeedJournal(int entries, string? path = null)
    {
        var journal = new DisplayChangeJournal(path ?? JournalPath);
        for (int i = 0; i < entries; i++)
            journal.Begin(new DisplayJournalEntry("id" + i, DisplayChangeKind.Resolution, "D1", "1920,1080,60,32,0,0", "x", DateTime.UtcNow, StreamingModeService.JournalOwner));
        return journal;
    }

    [Fact]
    public async Task Startup_recovery_restores_journaled_changes_and_logs()
    {
        DisplayChangeJournal journal = SeedJournal(2);
        int restored = 0;
        var svc = new StreamingModeService(new FakeHost(), new ScriptedController { OnRestore = _ => { restored++; return RestoreOutcome.Restored; } }, journal, TimeSpan.FromSeconds(1));
        var log = new MemoryLogger();
        Assert.Equal(StreamingRecoveryOutcome.Clean, await StreamingStartupRecovery.RunAsync(svc, log, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, restored);
        Assert.Empty(journal.Pending());
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("restored 2"));
    }

    [Fact]
    public async Task Startup_recovery_reports_incomplete_when_restore_fails_and_keeps_the_journal()
    {
        DisplayChangeJournal journal = SeedJournal(1);
        var svc = new StreamingModeService(new FakeHost(), new ScriptedController { OnRestore = _ => RestoreOutcome.Failed }, journal, TimeSpan.FromSeconds(1));
        Assert.Equal(StreamingRecoveryOutcome.Incomplete, await StreamingStartupRecovery.RunAsync(svc, new MemoryLogger(), TimeSpan.FromSeconds(5)));
        Assert.Single(journal.Pending());
    }

    [Fact]
    public async Task Startup_recovery_is_bounded_and_never_throws()
    {
        DisplayChangeJournal journal = SeedJournal(1);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hang = new StreamingModeService(new FakeHost(), new ScriptedController
        {
            OnRestore = _ =>
            {
                entered.SetResult();
                return release.Wait(TimeSpan.FromSeconds(5)) ? RestoreOutcome.Restored : RestoreOutcome.Failed;
            }
        }, journal, TimeSpan.FromSeconds(1));
        var log = new MemoryLogger();
        Task<StreamingRecoveryOutcome> attempt = StreamingStartupRecovery.RunAsync(hang, log, TimeSpan.FromMilliseconds(150));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(StreamingRecoveryOutcome.TimedOut, await attempt);
            Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("did not finish"));
        }
        finally { release.Set(); }

        // WaitAsync bounded the caller, not the old driver work. Drain that journal before cleanup,
        // and use a separate file for the throwing adapter rather than reusing its pending ID.
        Assert.Empty(await Task.Run(() => journal.Pending()).WaitAsync(TimeSpan.FromSeconds(5)));
        var boom = new StreamingModeService(new FakeHost(), new ScriptedController { OnRestore = _ => throw new NotSupportedException("x") },
            SeedJournal(1, Path.Combine(_dir, "throwing-journal.json")), TimeSpan.FromSeconds(1));
        Assert.Equal(StreamingRecoveryOutcome.Failed, await StreamingStartupRecovery.RunAsync(boom, new MemoryLogger(), TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Status_remains_responsive_and_reports_pending_while_native_recovery_is_busy()
    {
        DisplayChangeJournal journal = SeedJournal(1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var svc = new StreamingModeService(new FakeHost(), new ScriptedController
        {
            OnRestore = _ =>
            {
                entered.SetResult();
                return release.Wait(TimeSpan.FromSeconds(10)) ? RestoreOutcome.Restored : RestoreOutcome.Failed;
            }
        }, journal, TimeSpan.FromSeconds(1));
        Task<DisplayRecoveryReport> recovery = Task.Run(svc.RecoverAfterCrash);
        Task<StreamingStatus>? read = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            read = Task.Run(svc.Status);
            StreamingStatus whileRestoring = await read.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(whileRestoring.DisplayRestorePending);
            var denied = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.StartAsync(new StreamingStartRequest(false, null, false), CancellationToken.None));
            Assert.Contains("still running", denied.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StopAsync());
        }
        finally
        {
            release.Set();
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));
            if (read is not null) await read.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True((await recovery).Clean);
        Assert.False(svc.Status().DisplayRestorePending);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Startup_recovery_with_an_empty_journal_is_clean_and_logged_as_information()
    {
        var svc = new StreamingModeService(new FakeHost(), new ScriptedController(), new DisplayChangeJournal(JournalPath), TimeSpan.FromSeconds(1));
        var log = new MemoryLogger();
        Assert.Equal(StreamingRecoveryOutcome.Clean, await StreamingStartupRecovery.RunAsync(svc, log, TimeSpan.FromSeconds(5)));
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Information);
    }

    [Fact]
    public void Program_composes_the_streaming_services_and_recovers_once_at_startup_outside_testing()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "PaRuX.Server", "Program.cs"));
        Assert.Contains("AddSingleton<IStreamingHost, WindowsStreamingHost>", src, StringComparison.Ordinal);
        Assert.Contains("new StreamingModeService(", src, StringComparison.Ordinal);
        int testingGuard = src.IndexOf("if (!app.Environment.IsEnvironment(\"Testing\"))", StringComparison.Ordinal);
        int recovery = src.IndexOf("StreamingStartupRecovery.RunAsync(", StringComparison.Ordinal);
        Assert.True(testingGuard >= 0 && recovery > testingGuard, "Streaming recovery must sit inside the non-Testing startup block.");
        Assert.Equal(recovery, src.LastIndexOf("StreamingStartupRecovery.RunAsync(", StringComparison.Ordinal));
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
            if (Directory.Exists(Path.Combine(dir, "src", "PaRuX.Server")) && Directory.Exists(Path.Combine(dir, "tests"))) return dir;
        throw new DirectoryNotFoundException("repository root");
    }
}

/// <summary>Streaming API contract: auth, consent flags, Gaming hard-off, status shape. Uses a test server with fakes.</summary>
public sealed class StreamingEndpointsContractTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private StreamingModeService _service = null!;
    private int _starts, _stops;
    private bool _canStop = true;
    private readonly Display _display = new();
    private bool _gaming, _displayPending;
    private string _dir = Path.Combine(Path.GetTempPath(), "parux-stream-api-" + Guid.NewGuid().ToString("N"));

    private sealed class Host : IStreamingHost
    {
        public Action? OnStart;
        public Func<bool>? OnStop;
        public SunshineProbe ProbeSunshine() => new(true, false);
        public Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct) { OnStart?.Invoke(); return Task.FromResult(new OwnedProcessHandle(9, DateTime.UtcNow)); }
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle h, CancellationToken ct) => Task.FromResult(OnStop?.Invoke() ?? true);
    }

    private sealed class Display : IStreamingDisplayController
    {
        public string Value = "1920,1080,60,32,0,0";
        public string? Read(string id, DisplayChangeKind k) => Value;
        public bool Apply(string id, DisplayChangeKind k, string v) { Value = v; return true; }
        public bool CanRestore = true;
        public int Restores;
        public RestoreOutcome Restore(DisplayJournalEntry e)
        {
            Restores++;
            if (!CanRestore) return RestoreOutcome.Failed;
            Value = e.PreviousValue;
            return RestoreOutcome.Restored;
        }
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _service = new StreamingModeService(new Host { OnStart = () => _starts++, OnStop = () => { _stops++; return _canStop; } }, _display,
            new DisplayChangeJournal(Path.Combine(_dir, "j.json")), TimeSpan.FromSeconds(2));
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_service);
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = context.Request.Headers["X-Owner"].ToString();
            await next();
        });
        StreamingEndpoints.Map(_app, () => _gaming, () => _displayPending);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string owner, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Owner", owner);
        return _client.SendAsync(request);
    }

    [Theory]
    [InlineData("device:phone")]
    [InlineData("web:session")]
    [InlineData("")]
    public async Task Non_desktop_principals_get_403_on_every_streaming_route(string owner)
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, StreamingEndpoints.StatusRoute, owner)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, owner,
            new { allowStartSunshine = true, allowDisplayChange = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, StreamingEndpoints.StopRoute, owner)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, StreamingRecoveryObservation.Route, owner)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, StreamingRecoveryObservation.Route, owner,
            new StreamingRecoveryRequest(Guid.NewGuid()))).StatusCode);
        Assert.Equal(0, _starts);
        Assert.Equal(StreamingState.Idle, _service.Status().State);
    }

    [Fact]
    public async Task Status_reports_idle_with_the_documented_shape()
    {
        HttpResponseMessage response = await Send(HttpMethod.Get, StreamingEndpoints.StatusRoute, "desktop");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<StreamingStatusDto>();
        Assert.Equal("Idle", dto!.State);
        Assert.False(dto.SunshineOwnedByPaRuX);
        Assert.False(dto.DisplayRestorePending);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"allowStartSunshine\":true}")]
    [InlineData("{\"allowDisplayChange\":true}")]
    public async Task Missing_consent_flags_are_a_400_and_change_nothing(string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, StreamingEndpoints.StartRoute)
        { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Owner", "desktop");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.SendAsync(request)).StatusCode);
        Assert.Equal(0, _starts);
        Assert.Equal(StreamingState.Idle, _service.Status().State);
    }

    [Theory]
    [InlineData("Hdr", "on")]
    [InlineData("Bogus", "x")]
    [InlineData("1", "x")]
    public async Task Hdr_without_stable_identity_and_unknown_display_kinds_are_rejected(string kind, string value)
    {
        HttpResponseMessage r = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", new
        { allowStartSunshine = true, allowDisplayChange = true, display = new { displayId = "D1", kind, value } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, _starts);
    }

    [Theory]
    [InlineData("on")]
    [InlineData("OFF")]
    public void Hdr_api_parses_explicit_state_with_stable_identity(string value)
    {
        Assert.True(StreamingEndpoints.TryParseDisplay(new StreamingDisplayRequest("D1", "Hdr", value, "tvA"), out var target, out _));
        Assert.Equal(DisplayChangeKind.Hdr, target!.Kind);
        Assert.Equal(value.ToLowerInvariant(), target.Value);
        Assert.False(StreamingEndpoints.TryParseDisplay(new StreamingDisplayRequest("D1", "Hdr", "toggle", "tvA"), out _, out _));
    }

    [Fact]
    public async Task A_display_target_without_display_consent_is_a_400()
    {
        HttpResponseMessage r = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", new
        { allowStartSunshine = true, allowDisplayChange = false, display = new { displayId = "D1", kind = "Resolution", value = "3840x2160" } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, _starts);
    }

    [Fact]
    public async Task Start_is_refused_with_409_while_gaming_or_while_a_display_change_is_pending()
    {
        object body = new { allowStartSunshine = true, allowDisplayChange = false };
        _gaming = true;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", body)).StatusCode);
        _gaming = false; _displayPending = true;
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", body)).StatusCode);
        Assert.Equal(0, _starts);
        // Stop stays available while Gaming: it only undoes what PaRuX did.
        _gaming = true;
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, StreamingEndpoints.StopRoute, "desktop")).StatusCode);
    }

    [Fact]
    public async Task Start_with_consent_activates_then_stop_restores_and_a_second_start_is_a_409()
    {
        object body = new { allowStartSunshine = true, allowDisplayChange = true,
            display = new { displayId = "D1", kind = "Resolution", value = "3840x2160" } };
        HttpResponseMessage started = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", body);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var dto = await started.Content.ReadFromJsonAsync<StreamingStatusDto>();
        Assert.Equal("Active", dto!.State);
        Assert.True(dto.SunshineOwnedByPaRuX);
        Assert.True(dto.DisplayRestorePending);
        Assert.Equal(1, _starts);

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop", body)).StatusCode);

        HttpResponseMessage stopped = await Send(HttpMethod.Post, StreamingEndpoints.StopRoute, "desktop");
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        var after = await stopped.Content.ReadFromJsonAsync<StreamingStatusDto>();
        Assert.Equal("Idle", after!.State);
        Assert.False(after.DisplayRestorePending);
    }

    [Fact]
    public async Task Reviewed_stop_is_single_use_and_keeps_real_retained_cleanup_reachable()
    {
        async Task<StreamingRecoveryObservation> Read()
        {
            using var response = await Send(HttpMethod.Get, StreamingRecoveryObservation.Route, "desktop");
            Assert.True(response.Headers.CacheControl?.NoStore == true);
            return (await response.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        }
        var idle = await Read();
        Assert.False(idle.CanStop);
        Assert.Equal(HttpStatusCode.Conflict,
            (await Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(idle.Revision))).StatusCode);

        using var started = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop",
            new { allowStartSunshine = true, allowDisplayChange = false });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var active = await Read();
        Assert.True(active.CanStop);
        Assert.NotEqual(idle.Revision, active.Revision);
        _gaming = true;
        _canStop = false;
        using var first = await Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(active.Revision));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl?.NoStore == true);
        var pending = (await first.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        Assert.Equal("Failed", pending.State);
        Assert.True(pending.OwnedCleanupPending);
        Assert.True(pending.CanStop);
        Assert.False(pending.IsClear);
        Assert.Equal(pending, await Read());
        Assert.Equal(1, _stops);

        Assert.Equal(HttpStatusCode.Conflict,
            (await Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(active.Revision))).StatusCode);
        Assert.Equal(1, _stops);
        _canStop = true;
        HttpResponseMessage[] concurrent = await Task.WhenAll(
            Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(pending.Revision)),
            Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(pending.Revision)));
        using var success = Assert.Single(concurrent, reply => reply.StatusCode == HttpStatusCode.OK);
        using var superseded = Assert.Single(concurrent, reply => reply.StatusCode == HttpStatusCode.Conflict);
        var result = (await success.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        Assert.True(result.IsClear);
        Assert.NotEqual(pending.Revision, result.Revision);
        Assert.Equal(result, await Read());
        Assert.Equal(2, _stops);
    }

    [Fact]
    public async Task Reviewed_retry_retains_the_exact_display_journal_until_synthetic_restore_succeeds()
    {
        const string previous = "1920,1080,60,32,0,0";
        using var start = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop",
            new { allowStartSunshine = true, allowDisplayChange = true,
                display = new { displayId = "D1", kind = "Resolution", value = "3840x2160" } });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.NotEqual(previous, _display.Value);

        async Task<StreamingRecoveryObservation> Read()
        {
            using var response = await Send(HttpMethod.Get, StreamingRecoveryObservation.Route, "desktop");
            return (await response.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        }
        var active = await Read();
        _display.CanRestore = false;
        using var first = await Send(HttpMethod.Post, StreamingRecoveryObservation.Route,
            "desktop", new StreamingRecoveryRequest(active.Revision));
        var pending = (await first.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        Assert.True(pending.CanStop);
        Assert.True(pending.DisplayRestorePending);
        Assert.False(pending.OwnedCleanupPending);
        Assert.False(pending.IsClear);

        var journal = new DisplayChangeJournal(Path.Combine(_dir, "j.json"));
        var entry = Assert.Single(journal.Pending(StreamingModeService.JournalOwner));
        Assert.Equal(previous, entry.PreviousValue);
        Assert.Equal(1, _display.Restores);
        _display.CanRestore = true;
        using var second = await Send(HttpMethod.Post, StreamingRecoveryObservation.Route,
            "desktop", new StreamingRecoveryRequest(pending.Revision));
        var finished = (await second.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        Assert.True(finished.IsClear);
        Assert.Equal(previous, _display.Value);
        Assert.Equal(2, _display.Restores);
        Assert.Empty(journal.Pending(StreamingModeService.JournalOwner));
    }

    [Fact]
    public void Only_the_reviewed_stop_post_has_the_small_recovery_body_bound()
    {
        var endpoints = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        var matching = endpoints.Where(endpoint => endpoint.RoutePattern.RawText == StreamingRecoveryObservation.Route).ToArray();
        var post = Assert.Single(matching, endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true);
        var get = Assert.Single(matching, endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true);
        Assert.Equal(128, post.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize);
        Assert.Null(get.Metadata.GetMetadata<IRequestSizeLimitMetadata>());
        var legacy = Assert.Single(endpoints, endpoint => endpoint.RoutePattern.RawText == StreamingEndpoints.StopRoute);
        Assert.Null(legacy.Metadata.GetMetadata<IRequestSizeLimitMetadata>());
    }

    [Theory]
    [InlineData("{\"revision\":\"{id}\",\"revision\":\"{id}\"}")]
    [InlineData("{\"revision\":\"{id}\",\"anotherField\":false}")]
    [InlineData("{\"Revision\":\"{id}\"}")]
    [InlineData("{\"revision\":false}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task Malformed_review_with_active_scope_is_a_400_and_does_not_stop(string shape)
    {
        using var start = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop",
            new { allowStartSunshine = true, allowDisplayChange = false });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var active = _service.ObserveRecovery();
        using var request = new HttpRequestMessage(HttpMethod.Post, StreamingRecoveryObservation.Route)
        {
            Content = new StringContent(shape.Replace("{id}", active.Revision.ToString("D"), StringComparison.Ordinal),
                System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Owner", "desktop");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(active, _service.ObserveRecovery());
        Assert.Equal(0, _stops);
    }

    [Fact]
    public async Task Failed_start_without_retained_cleanup_never_offers_a_reviewed_retry()
    {
        using var failed = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop",
            new { allowStartSunshine = false, allowDisplayChange = false });
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        using var status = await Send(HttpMethod.Get, StreamingRecoveryObservation.Route, "desktop");
        var observed = (await status.Content.ReadFromJsonAsync<StreamingRecoveryObservation>())!;
        Assert.Equal("Failed", observed.State);
        Assert.False(observed.CanStop);
        Assert.Equal(HttpStatusCode.Conflict,
            (await Send(HttpMethod.Post, StreamingRecoveryObservation.Route, "desktop", new StreamingRecoveryRequest(observed.Revision))).StatusCode);
        Assert.Equal(0, _stops);
    }

    [Fact]
    public async Task Sunshine_not_running_without_consent_fails_honestly_with_409_and_starts_nothing()
    {
        // The fake host reports Sunshine installed and not running; without consent PaRuX must not start it.
        HttpResponseMessage r = await Send(HttpMethod.Post, StreamingEndpoints.StartRoute, "desktop",
            new { allowStartSunshine = false, allowDisplayChange = false });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var dto = await r.Content.ReadFromJsonAsync<StreamingStatusDto>();
        Assert.Equal("Failed", dto!.State);
        Assert.Equal(0, _starts);
    }
}

public sealed class StreamingEndpointsSecurityTests : IClassFixture<ApiSecurityTests.PaRuXFactory>
{
    private readonly ApiSecurityTests.PaRuXFactory _factory;
    public StreamingEndpointsSecurityTests(ApiSecurityTests.PaRuXFactory factory) => _factory = factory;

    [Theory]
    [InlineData("GET", "/api/v1/gaming/streaming")]
    [InlineData("POST", "/api/v1/gaming/streaming/start")]
    [InlineData("POST", "/api/v1/gaming/streaming/stop")]
    [InlineData("GET", StreamingRecoveryObservation.Route)]
    [InlineData("POST", StreamingRecoveryObservation.Route)]
    public async Task Streaming_routes_require_authentication_in_the_real_app(string method, string path)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { allowStartSunshine = false, allowDisplayChange = false });
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
