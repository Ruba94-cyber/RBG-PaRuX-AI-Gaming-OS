using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Fake process world: a mutable table of processes the tracker observes. Nothing here can be killed or suspended.</summary>
internal sealed class FakeProcessWorld : IProcessSnapshotSource
{
    public static readonly DateTime T0 = new(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
    private readonly Dictionary<int, (ProcEntry Entry, ProcDetail Detail)> _procs = new();
    public int IdentifyCalls;
    public bool SnapshotUnavailable;
    public int? UnreadablePid;
    public Action? AfterCapture;

    public FakeProcessWorld Add(int pid, int parent, string name, double startSeconds = 0, bool window = true, string? path = null)
    {
        _procs[pid] = (new ProcEntry(pid, parent, name),
            new ProcDetail(T0.AddSeconds(startSeconds), path ?? @"C:\Games\" + name, window));
        return this;
    }

    public FakeProcessWorld Remove(params int[] pids) { foreach (int p in pids) _procs.Remove(p); return this; }
    public IReadOnlyList<ProcEntry>? Capture()
    {
        if (SnapshotUnavailable) return null;
        IReadOnlyList<ProcEntry> rows = CapturePresent();
        AfterCapture?.Invoke();
        return rows;
    }
    public bool AnyProcessNamed(HashSet<string> baseNames) => SnapshotUnavailable ||
        CapturePresent().Any(row => baseNames.Contains(PlayniteGameSessionTracker.BaseName(row.Name)));

    public IReadOnlyList<ProcEntry> CapturePresent() => _procs.Values.Select(v => v.Entry).ToList();
    public ProcDetail? Identify(int pid) { IdentifyCalls++; return pid != UnreadablePid && _procs.TryGetValue(pid, out var v) ? v.Detail : null; }
}

public sealed class PlayniteGameSessionTrackerTests
{
    private const int Self = 9999;
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(4), Grace = TimeSpan.FromSeconds(8);

    private static PlayniteGameSessionTracker Tracker() => new(Self, Debounce, Grace);

    private static PlayniteTrackerResult At(PlayniteGameSessionTracker t, FakeProcessWorld w, double seconds, string? folder = null) =>
        t.Sample(w.CapturePresent(), FakeProcessWorld.T0.AddSeconds(seconds), TimeSpan.FromSeconds(seconds), w.Identify, folder);

    private static FakeProcessWorld WithPlaynite() =>
        new FakeProcessWorld().Add(100, 1, "Playnite.FullscreenApp.exe", -60, path: @"C:\P\Playnite.FullscreenApp.exe");

    /// <summary>Runs samples each second until the event shows up or the time runs out.</summary>
    private static (PlayniteTrackerEvent Event, double At) Run(PlayniteGameSessionTracker t, FakeProcessWorld w, double from, double to)
    {
        for (double s = from; s <= to; s++)
        {
            var r = At(t, w, s);
            if (r.Event != PlayniteTrackerEvent.None) return (r.Event, s);
        }
        return (PlayniteTrackerEvent.None, -1);
    }

    [Fact]
    public void Game_started_by_playnite_starts_a_session_only_after_the_debounce()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Assert.Equal(PlayniteTrackerEvent.None, At(t, w, 10).Event);
        Assert.Equal(PlayniteTrackerEvent.None, At(t, w, 13).Event);
        var r = At(t, w, 14);
        Assert.Equal(PlayniteTrackerEvent.Start, r.Event);
        Assert.True(r.GameActive);
        Assert.Equal("game", r.Primary!.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sparse_table_keeps_exact_ancestry_and_reads_only_related_processes(bool reverse)
    {
        var world = new FakeProcessWorld()
            .Add(100, 4, "pLaYnItE.DeskTOPapp.ExE", -50)
            .Add(101, 4, "Playnite.FullscreenApp.exe.exe", -50)
            .Add(200, 100, "wrapper.EXE", 0, window: false)
            .Add(201, 200, "game.exe.exe", 1)
            .Add(202, 101, "unrelated.exe", 2)
            .Add(300, 4, "StEaM.EXE", -100)
            .Add(301, 300, "storegame.exe", 3)
            .Add(302, 300, "steamwebhelper.exe", 1);
        for (int pid = 1000; pid < 2200; pid++)
            world.Add(pid, 4, "ordinary-host-" + pid + ".Exe");
        IReadOnlyList<ProcEntry> table = world.CapturePresent();
        if (reverse) table = table.Reverse().ToArray();
        var trace = new List<int>();
        PlayniteTrackerResult result = Tracker().Sample(table, FakeProcessWorld.T0.AddSeconds(5),
            TimeSpan.FromSeconds(5), pid => { trace.Add(pid); return world.Identify(pid); });

        Assert.True(result.PlayniteAlive);
        Assert.False(result.RestoreEvidenceIncomplete);
        Assert.Equal(new[] { "wrapper", "game.exe", "storegame" }, result.Game.Select(game => game.Name));
        Assert.Equal(reverse ? new[] { 100, 301, 300, 200, 201 } : new[] { 100, 200, 201, 301, 300 }, trace);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_root_keeps_unreadable_generation_but_does_not_infer_ancestry(bool hasUnconfirmedRoot)
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 0);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 0).Event);
        Assert.Equal(PlayniteTrackerEvent.Start, At(tracker, world, 4).Event);

        if (!hasUnconfirmedRoot) world.Remove(100);
        world.Add(201, 200, "possible-child.exe", 2);
        world.Add(300, 4, "steam.exe", -100).Add(301, 300, "unrelated-game.exe", 3);
        var trace = new List<int>();
        ProcDetail? Observe(int pid)
        {
            trace.Add(pid);
            return pid is 100 or 200 ? null : world.Identify(pid);
        }

        PlayniteTrackerResult observed = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(5),
            TimeSpan.FromSeconds(5), Observe);
        Assert.True(observed.GameActive);
        Assert.False(observed.PlayniteAlive);
        Assert.Equal(hasUnconfirmedRoot, observed.RestoreEvidenceIncomplete);
        Assert.Equal(200, Assert.Single(observed.Game).Pid);
        Assert.Null(observed.Primary);
        Assert.Null(observed.ControllerCandidate);
        Assert.Equal(hasUnconfirmedRoot ? new[] { 200, 100 } : new[] { 200 }, trace);
        Assert.False(tracker.ConfirmRestoreIdle(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(6),
            TimeSpan.FromSeconds(6), Observe, installFolder: null, ownedPlaynite: null));
    }

    [Fact]
    public void Rootless_snapshot_only_builds_the_index_and_checks_for_roots()
    {
        var world = new FakeProcessWorld().Add(300, 4, "steam.exe", -100).Add(301, 300, "unrelated-game.exe");
        for (int pid = 1000; pid < 2200; pid++) world.Add(pid, 4, "unrelated.exe");
        var snapshot = new ScanCountingSnapshot(world.CapturePresent());
        var result = Tracker().Sample(snapshot, FakeProcessWorld.T0.AddSeconds(5), TimeSpan.FromSeconds(5),
            _ => throw new InvalidOperationException("No process detail is relevant without a root."));
        Assert.Empty(result.Game);
        Assert.False(result.RestoreEvidenceIncomplete);
        Assert.Equal(2, snapshot.Enumerations);
    }

    private sealed class ScanCountingSnapshot(IReadOnlyList<ProcEntry> rows) : IReadOnlyList<ProcEntry>
    {
        internal int Enumerations { get; private set; }
        public int Count => rows.Count;
        public ProcEntry this[int index] => rows[index];
        public IEnumerator<ProcEntry> GetEnumerator()
        {
            Enumerations++;
            return rows.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void Wall_clock_jumps_do_not_shorten_or_prolong_entry_and_restore()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        DateTime utc = FakeProcessWorld.T0.AddSeconds(10);
        PlayniteTrackerEvent Sample(DateTime wall, double elapsed) =>
            tracker.Sample(world.CapturePresent(), wall, TimeSpan.FromSeconds(elapsed), world.Identify).Event;

        Assert.Equal(PlayniteTrackerEvent.None, Sample(utc, 0));
        Assert.Equal(PlayniteTrackerEvent.None, Sample(utc.AddHours(1), 3));
        Assert.Equal(PlayniteTrackerEvent.Start, Sample(utc.AddHours(-1), 4));
        world.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.None, Sample(utc, 5));
        Assert.Equal(PlayniteTrackerEvent.None, Sample(utc.AddHours(1), 12));
        Assert.Equal(PlayniteTrackerEvent.End, Sample(utc.AddHours(-1), 13));
    }

    [Fact]
    public void A_long_pause_with_the_same_game_generation_requires_a_fresh_start_debounce()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 10).Event);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 11).Event);

        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 121).Event);
        Assert.False(tracker.GameActive);
        Assert.Equal((PlayniteTrackerEvent.Start, 125d), Run(tracker, world, 122, 125));
    }

    [Fact]
    public void A_long_pause_does_not_restore_AI_until_absence_has_been_freshly_observed()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        Assert.Equal((PlayniteTrackerEvent.Start, 14d), Run(tracker, world, 10, 14));
        world.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 15).Event);

        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 121).Event);
        Assert.True(tracker.GameActive);
        Assert.Equal((PlayniteTrackerEvent.End, 129d), Run(tracker, world, 122, 129));
    }

    [Fact]
    public void A_gap_does_not_clear_an_active_exact_owned_controller_candidate()
    {
        string folder = Path.Combine(Path.GetTempPath(), "fixture-installed-playnite");
        var world = new FakeProcessWorld()
            .Add(100, 1, "Playnite.FullscreenApp.exe", -60, path: Path.Combine(folder, "Playnite.FullscreenApp.exe"))
            .Add(200, 100, "game.exe", 10, path: Path.Combine(folder, "game.exe"));
        var tracker = Tracker();
        var owner = (100, FakeProcessWorld.T0.AddSeconds(-60));
        PlayniteTrackerResult Sample(double elapsed) => tracker.Sample(world.CapturePresent(),
            FakeProcessWorld.T0.AddSeconds(elapsed), TimeSpan.FromSeconds(elapsed), world.Identify, folder, owner);

        Assert.Equal(PlayniteTrackerEvent.None, Sample(10).Event);
        var started = Sample(14);
        Assert.Equal(PlayniteTrackerEvent.Start, started.Event);
        Assert.Equal(owner, started.ControllerCandidate?.OwnedRoot);

        var afterGap = Sample(121);
        Assert.Equal(PlayniteTrackerEvent.None, afterGap.Event);
        Assert.True(afterGap.GameActive);
        Assert.Equal(started.ControllerCandidate, afterGap.ControllerCandidate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_game_cannot_admit_a_different_image_path_for_the_same_generation(bool originallyUnknown)
    {
        string folder = Path.Combine(Path.GetTempPath(), "fixture-installed-playnite");
        string game = Path.Combine(folder, "game.exe");
        string alternate = Path.Combine(Path.GetTempPath(), "fixture-other-game", "game.exe");
        var world = new FakeProcessWorld()
            .Add(100, 1, "Playnite.FullscreenApp.exe", -60, path: Path.Combine(folder, "Playnite.FullscreenApp.exe"))
            .Add(200, 100, "game.exe", 10, path: game);
        var tracker = Tracker();
        var owner = (100, FakeProcessWorld.T0.AddSeconds(-60));
        bool pathUnavailable = originallyUnknown;
        PlayniteTrackerResult Sample(double elapsed) => tracker.Sample(world.CapturePresent(),
            FakeProcessWorld.T0.AddSeconds(elapsed), TimeSpan.FromSeconds(elapsed),
            pid =>
            {
                ProcDetail? detail = world.Identify(pid);
                return detail is not null && pid == 200 && pathUnavailable ? detail with { Path = null } : detail;
            },
            folder, owner);

        Assert.Equal(PlayniteTrackerEvent.None, Sample(10).Event);
        if (originallyUnknown)
        {
            var unconfirmed = Sample(14);
            Assert.Equal(PlayniteTrackerEvent.Start, unconfirmed.Event);
            Assert.Null(unconfirmed.ControllerCandidate);
            pathUnavailable = false;
            Assert.Equal(game, Sample(15).ControllerCandidate?.Path);
        }
        else
        {
            world.Add(200, 100, "game.exe", 10, path: alternate);
            var unconfirmed = Sample(14);
            Assert.Equal(PlayniteTrackerEvent.Start, unconfirmed.Event);
            Assert.Null(unconfirmed.ControllerCandidate);
        }

        world.Add(200, 100, "game.exe", 10, path: alternate);
        var conflicting = Sample(16);
        Assert.True(conflicting.GameActive);
        Assert.Single(conflicting.Game);
        Assert.Null(conflicting.ControllerCandidate);

        string equivalent = Path.Combine(folder, "subfolder", "..", "game.exe");
        world.Add(200, 100, "game.exe", 10, path: equivalent);
        Assert.Equal(equivalent, Sample(17).ControllerCandidate?.Path);

        // A confirmed new generation owns its own first observed path.
        world.Add(200, 100, "game.exe", 18, path: alternate);
        Assert.Equal(alternate, Sample(18).ControllerCandidate?.Path);
    }

    [Fact]
    public void A_regressed_observation_clock_does_not_immediately_skip_a_fresh_debounce()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 10).Event);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 13).Event);
        var reset = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(15),
            TimeSpan.FromSeconds(7), world.Identify);
        Assert.Equal(PlayniteTrackerEvent.None, reset.Event);
        var resumed = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(16),
            TimeSpan.FromSeconds(11), world.Identify);
        Assert.Equal(PlayniteTrackerEvent.Start, resumed.Event);
    }

    [Fact]
    public void Rapid_start_and_stop_never_starts_a_session()
    {
        var w = WithPlaynite().Add(200, 100, "stub.exe", 10);
        var t = Tracker();
        At(t, w, 10); At(t, w, 12);
        w.Remove(200);
        Assert.Equal((PlayniteTrackerEvent.None, -1), Run(t, w, 13, 60));
        Assert.False(t.GameActive);
    }

    [Fact]
    public void Repeated_rapid_start_stop_cycles_never_start_a_session()
    {
        var w = WithPlaynite();
        var t = Tracker();
        for (int i = 0; i < 5; i++)
        {
            w.Add(200 + i, 100, "stub" + i + ".exe", i * 10);
            At(t, w, i * 10 + 1);
            w.Remove(200 + i);
            At(t, w, i * 10 + 3);
        }
        Assert.False(t.GameActive);
    }

    [Fact]
    public void Nested_launchers_are_followed_to_the_real_game()
    {
        var w = WithPlaynite().Add(201, 100, "cmd.exe", 10).Add(202, 201, "launcher.exe", 11).Add(203, 202, "game.exe", 12);
        var t = Tracker();
        var (ev, _) = Run(t, w, 12, 30);
        Assert.Equal(PlayniteTrackerEvent.Start, ev);
        Assert.Equal(3, At(t, w, 31).Game.Count);
    }

    [Fact]
    public void Table_order_does_not_matter_for_deep_trees()
    {
        var w = new FakeProcessWorld().Add(203, 202, "game.exe", 12).Add(202, 201, "launcher.exe", 11)
            .Add(201, 100, "cmd.exe", 10).Add(100, 1, "Playnite.DesktopApp.exe", -5);
        var t = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(t, w, 12, 30).Event);
    }

    [Fact]
    public void Child_exiting_first_keeps_the_session_while_the_parent_lives()
    {
        var w = WithPlaynite().Add(201, 100, "launcher.exe", 10).Add(202, 201, "game.exe", 11);
        var t = Tracker();
        Run(t, w, 11, 30);
        w.Remove(202);   // game child exits, launcher still alive
        Assert.Equal(PlayniteTrackerEvent.None, Run(t, w, 31, 60).Event);
        Assert.True(t.GameActive);
    }

    [Fact]
    public void Parent_exiting_first_keeps_the_session_while_the_child_lives()
    {
        var w = WithPlaynite().Add(201, 100, "launcher.exe", 10).Add(202, 201, "game.exe", 11);
        var t = Tracker();
        Run(t, w, 11, 30);
        w.Remove(201);   // launcher exits, orphaned game continues
        Assert.Equal(PlayniteTrackerEvent.None, Run(t, w, 31, 90).Event);
        Assert.True(t.GameActive);
    }

    [Fact]
    public void Session_ends_only_after_the_grace_when_everything_exited()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        w.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.None, At(t, w, 40).Event);
        Assert.Equal(PlayniteTrackerEvent.None, At(t, w, 47).Event);
        Assert.Equal(PlayniteTrackerEvent.End, At(t, w, 48).Event);
        Assert.False(t.GameActive);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unreadable_successor_breaks_empty_grace_without_starting_or_ending_another_session(bool resolves)
    {
        var world = WithPlaynite().Add(200, 100, "first-game.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(tracker, world, 10, 30).Event);
        world.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 31).Event);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 35).Event);
        world.Add(201, 100, "next-game.exe", 36);
        world.UnreadablePid = 201;

        for (int tick = 36; tick <= 49; tick++)
        {
            var uncertain = At(tracker, world, tick);
            Assert.True(uncertain.RestoreEvidenceIncomplete);
            Assert.Empty(uncertain.Game);
            Assert.Null(uncertain.ControllerCandidate);
            Assert.Equal(PlayniteTrackerEvent.None, uncertain.Event);
            Assert.True(uncertain.GameActive);
        }

        world.UnreadablePid = null;
        if (resolves)
        {
            for (int tick = 50; tick <= 62; tick++)
            {
                var sameSession = At(tracker, world, tick);
                Assert.Equal(PlayniteTrackerEvent.None, sameSession.Event);
                Assert.True(sameSession.GameActive);
                Assert.Equal(201, Assert.Single(sameSession.Game).Pid);
            }
            world.Remove(201);
        }
        else world.Remove(201);

        int firstClear = resolves ? 63 : 50;
        for (int tick = firstClear; tick < firstClear + 8; tick++)
        {
            var clear = At(tracker, world, tick);
            Assert.False(clear.RestoreEvidenceIncomplete);
            Assert.Equal(PlayniteTrackerEvent.None, clear.Event);
            Assert.True(clear.GameActive);
        }
        Assert.Equal(PlayniteTrackerEvent.End, At(tracker, world, firstClear + 8).Event);
    }

    [Fact]
    public void Crash_with_error_reporter_still_ends_the_session()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        w.Remove(200).Add(300, 1, "WerFault.exe", 40).Add(301, 100, "WerFault.exe", 40);
        Assert.Equal(PlayniteTrackerEvent.End, Run(t, w, 40, 70).Event);
    }

    [Fact]
    public void Crash_handler_child_does_not_hold_the_session_open()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10).Add(210, 200, "UnityCrashHandler64.exe", 11);
        var t = Tracker();
        Run(t, w, 11, 30);
        w.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.End, Run(t, w, 31, 60).Event);
    }

    [Fact]
    public void Closing_playnite_while_the_game_runs_does_not_end_the_session()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        w.Remove(100);   // Playnite closed, game orphaned
        Assert.Equal(PlayniteTrackerEvent.None, Run(t, w, 31, 120).Event);
        var r = At(t, w, 121);
        Assert.True(r.GameActive);
        Assert.False(r.PlayniteAlive);
        w.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.End, Run(t, w, 122, 150).Event);
    }

    [Fact]
    public void Relaunch_within_the_grace_is_the_same_session()
    {
        var w = WithPlaynite().Add(200, 100, "launcher-stub.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        w.Remove(200);
        At(t, w, 33);
        w.Add(201, 100, "game.exe", 34);
        Assert.Equal(PlayniteTrackerEvent.None, Run(t, w, 34, 80).Event);
        Assert.True(t.GameActive);
    }

    [Fact]
    public void Relaunch_after_the_end_is_a_new_session()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(t, w, 10, 30).Event);
        w.Remove(200);
        Assert.Equal(PlayniteTrackerEvent.End, Run(t, w, 31, 60).Event);
        w.Add(300, 100, "other-game.exe", 70);
        Assert.Equal(PlayniteTrackerEvent.Start, Run(t, w, 70, 100).Event);
    }

    [Fact]
    public void Foreign_processes_are_never_tracked()
    {
        var w = WithPlaynite().Add(500, 1, "chrome.exe", 5).Add(501, 500, "chrome-gpu.exe", 5).Add(502, 4, "other.exe", 5);
        var t = Tracker();
        var r = At(t, w, 20);
        Assert.Empty(r.Game);
        Assert.Equal((PlayniteTrackerEvent.None, -1), Run(t, w, 21, 80));
    }

    [Fact]
    public void Without_playnite_nothing_is_tracked_and_nothing_is_identified()
    {
        var w = new FakeProcessWorld().Add(500, 1, "game.exe", 5).Add(501, 500, "child.exe", 6);
        var t = Tracker();
        Assert.Empty(At(t, w, 20).Game);
        Assert.Equal(0, w.IdentifyCalls);
    }

    [Fact]
    public void A_reused_parent_id_is_not_a_parent()
    {
        // The child started long before this Playnite: its recorded parent id was reused.
        var w = WithPlaynite().Add(200, 100, "old.exe", -3600);
        Assert.Empty(At(Tracker(), w, 20).Game);
    }

    [Fact]
    public void A_tracked_id_reused_by_another_program_is_dropped()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        w.Remove(200).Add(200, 1, "unrelated.exe", 40);
        var r = At(t, w, 41);
        Assert.DoesNotContain(r.Game, g => g.Pid == 200);
    }

    [Fact]
    public void Same_name_reuse_by_an_unrelated_process_does_not_keep_gaming_active()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(tracker, world, 10, 14).Event);
        world.Add(200, 1, "game.exe", 20); // Simulation: same PID and image, but replacement start time and ancestry.
        Assert.Empty(At(tracker, world, 20).Game);
        Assert.Equal(PlayniteTrackerEvent.End, At(tracker, world, 28).Event);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_overlapping_process_does_not_inherit_the_unconfirmed_primary_debounce(bool temporarilyUnreadable)
    {
        var world = WithPlaynite().Add(200, 100, "transient-wrapper.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 10).Event);
        world.Add(201, 100, "second-game.exe", 13);
        Assert.Equal(200, At(tracker, world, 13).Primary?.Pid);
        if (temporarilyUnreadable) world.UnreadablePid = 200;
        else world.Remove(200);

        var changed = At(tracker, world, 14);
        Assert.Equal(201, changed.Primary?.Pid);
        Assert.Equal(PlayniteTrackerEvent.None, changed.Event);
        Assert.False(changed.GameActive);
        Assert.Equal(PlayniteTrackerEvent.None, At(tracker, world, 17).Event);
        Assert.Equal(PlayniteTrackerEvent.Start, At(tracker, world, 18).Event);
    }

    [Fact]
    public void Same_name_relaunch_is_readmitted_with_fresh_start_and_debounce()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        At(tracker, world, 10);
        world.Add(200, 100, "game.exe", 14);
        var replacement = At(tracker, world, 14);
        Assert.Equal(PlayniteTrackerEvent.None, replacement.Event);
        Assert.Equal(FakeProcessWorld.T0.AddSeconds(14), replacement.Primary?.StartUtc);
        Assert.Equal(PlayniteTrackerEvent.Start, At(tracker, world, 18).Event);
    }

    [Fact]
    public void Aged_windowless_refusal_does_not_follow_a_reused_launcher_child_pid()
    {
        var world = WithPlaynite().Add(150, 1, "steam.exe", 0).Add(200, 150, "game.exe", 10, window: false);
        var tracker = Tracker();
        Assert.Empty(At(tracker, world, 131).Game);
        world.Add(200, 150, "game.exe", 10, window: true);
        Assert.Empty(At(tracker, world, 132).Game); // Existing generation was already classified as a leftover.
        world.Add(200, 150, "game.exe", 133, window: true);
        Assert.Equal(FakeProcessWorld.T0.AddSeconds(133), At(tracker, world, 133).Primary?.StartUtc);
    }

    [Fact]
    public void Temporarily_unreadable_tracked_identity_is_not_a_new_ancestor_or_primary()
    {
        var world = WithPlaynite().Add(200, 100, "game.exe", 10);
        var tracker = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(tracker, world, 10, 14).Event);
        world.Add(210, 200, "helper-game.exe", 20);
        var gap = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(20), TimeSpan.FromSeconds(20),
            pid => pid == 200 ? null : world.Identify(pid));
        Assert.True(gap.GameActive);
        Assert.Null(gap.Primary);
        Assert.DoesNotContain(gap.Game, game => game.Pid == 210);

        var restored = At(tracker, world, 21);
        Assert.True(restored.GameActive);
        Assert.NotNull(restored.Primary);
        Assert.Contains(restored.Game, game => game.Pid == 210);
    }

    [Theory]
    [InlineData("CefSharp.BrowserSubprocess.exe")]
    [InlineData("Playnite.Common.exe")]
    [InlineData("conhost.exe")]
    [InlineData("crashpad_handler.exe")]
    [InlineData("vc_redist.x64.exe")]
    [InlineData("MyGameUpdater.exe")]
    public void Helper_processes_are_never_the_game(string name)
    {
        var w = WithPlaynite().Add(200, 100, name, 10);
        var t = Tracker();
        Assert.Empty(At(t, w, 20).Game);
        Assert.Equal((PlayniteTrackerEvent.None, -1), Run(t, w, 21, 60));
    }

    [Fact]
    public void Playnite_switching_its_own_mode_is_not_a_game()
    {
        var w = WithPlaynite().Add(200, 100, "Playnite.DesktopApp.exe", 10, path: @"C:\P\Playnite.DesktopApp.exe");
        Assert.Empty(At(Tracker(), w, 20).Game);
    }

    [Theory]
    [InlineData("svchost.exe")]
    [InlineData("explorer.exe")]
    [InlineData("PaRuX.Server.exe")]
    [InlineData("PaRuXHelper.exe")]
    public void Windows_security_and_paRuX_processes_are_never_tracked(string name)
    {
        var w = WithPlaynite().Add(200, 100, name, 10);
        Assert.Empty(At(Tracker(), w, 20).Game);
    }

    [Fact]
    public void Own_process_id_is_never_tracked()
    {
        var w = WithPlaynite().Add(Self, 100, "game.exe", 10);
        Assert.Empty(At(Tracker(), w, 20).Game);
    }

    [Fact]
    public void Store_launcher_child_with_a_window_is_adopted_while_playnite_runs()
    {
        var w = WithPlaynite().Add(300, 1, "steam.exe", -100).Add(301, 300, "bigGame.exe", 10, window: true);
        var t = Tracker();
        Assert.Equal(PlayniteTrackerEvent.Start, Run(t, w, 10, 30).Event);
    }

    [Fact]
    public void Store_child_waits_for_readable_launcher_identity_without_aborting_the_sample()
    {
        var world = WithPlaynite().Add(300, 1, "steam.exe", -100)
                                  .Add(301, 300, "bigGame.exe", 10)
                                  .Add(302, 100, "direct.exe", 10);
        var tracker = Tracker();
        ProcDetail? MissingLauncher(int pid) => pid == 300 ? null : world.Identify(pid);
        var partial = tracker.Sample(world.CapturePresent(), FakeProcessWorld.T0.AddSeconds(12), TimeSpan.FromSeconds(12), MissingLauncher);
        Assert.Equal(302, Assert.Single(partial.Game).Pid);
        var complete = At(tracker, world, 13);
        Assert.Contains(complete.Game, game => game.Pid == 301);
        Assert.Equal(2, complete.Game.Count);
    }

    [Fact]
    public void Store_launcher_helper_children_are_not_games()
    {
        var w = WithPlaynite().Add(300, 1, "steam.exe", -100).Add(301, 300, "steamwebhelper.exe", 10).Add(302, 300, "gameoverlayui.exe", 10);
        Assert.Empty(At(Tracker(), w, 20).Game);
    }

    [Fact]
    public void Windowless_store_launcher_child_is_not_adopted()
    {
        var w = WithPlaynite().Add(300, 1, "steam.exe", -100).Add(301, 300, "daemon.exe", 10, window: false);
        Assert.Empty(At(Tracker(), w, 30).Game);
    }

    [Fact]
    public void Store_launcher_child_is_ignored_when_playnite_is_not_running()
    {
        var w = new FakeProcessWorld().Add(300, 1, "steam.exe", -100).Add(301, 300, "bigGame.exe", 10);
        Assert.Empty(At(Tracker(), w, 30).Game);
    }

    [Fact]
    public void Store_launcher_child_older_than_the_playnite_session_is_not_adopted()
    {
        var w = WithPlaynite().Add(300, 1, "steam.exe", -300).Add(301, 300, "alreadyRunning.exe", -200, window: true);
        Assert.Empty(At(Tracker(), w, 30).Game);
    }

    [Fact]
    public void Playnite_from_another_folder_is_not_the_located_installation()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Assert.Empty(At(t, w, 20, folder: @"D:\OtherPlaynite").Game);
    }

    [Fact]
    public void Tracked_set_is_capped()
    {
        var w = WithPlaynite();
        for (int i = 0; i < 400; i++) w.Add(1000 + i, 100, "child" + i + ".exe", 10);
        Assert.True(At(Tracker(), w, 20).Game.Count <= PlayniteGameSessionTracker.MaxTracked);
    }

    [Fact]
    public void Reset_forgets_the_session()
    {
        var w = WithPlaynite().Add(200, 100, "game.exe", 10);
        var t = Tracker();
        Run(t, w, 10, 30);
        Assert.True(t.GameActive);
        t.Reset();
        Assert.False(t.GameActive);
    }

    [Fact]
    public void Tracker_has_no_way_to_act_on_processes()
    {
        // The tracker's only inputs are a snapshot and an identity lookup; its API exposes no terminate/suspend/start member.
        var members = typeof(PlayniteGameSessionTracker).GetMethods().Select(m => m.Name).ToArray();
        Assert.DoesNotContain(members, n => n.Contains("Kill", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Suspend", StringComparison.OrdinalIgnoreCase) || n.Contains("Terminate", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Start", StringComparison.OrdinalIgnoreCase));
    }
}
