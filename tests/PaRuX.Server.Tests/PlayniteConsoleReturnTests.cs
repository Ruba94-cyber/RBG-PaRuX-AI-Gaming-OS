using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteConsoleReturnTests
{
    private const string Line = "Playnite-first Console handoff: Playnite closed, returning to PaRuX";

    private static PlayniteStatusDto Status(long counter, bool ownedAlive = false, bool running = false,
        bool componentRunning = false, int games = 0, bool returnPref = true, string? mode = null) => new()
    {
        Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = returnPref },
        Component = new PlayniteComponentDto { Running = componentRunning },
        Session = new PlayniteSessionDto
        {
            PaRuXLaunchedPlaynite = ownedAlive, PlayniteRunning = running, LaunchedMode = mode,
            TrackedProcessCount = games, PaRuXLaunchedClosedCounter = counter
        }
    };

    // ---- pure policy -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Owned_playnite_closed_and_nothing_else_running_returns()
    {
        Assert.Equal(PlayniteReturnDecision.ReturnToPaRuX, PlayniteConsoleReturnPolicy.Decide(5, Status(6), forceReturn: false));
    }

    [Fact]
    public void Explicit_console_handoff_returns_even_when_the_optional_preference_is_off()
    {
        var s = Status(6, returnPref: false);
        Assert.Equal(PlayniteReturnDecision.SettledNoReturn, PlayniteConsoleReturnPolicy.Decide(5, s, forceReturn: false));
        Assert.Equal(PlayniteReturnDecision.ReturnToPaRuX, PlayniteConsoleReturnPolicy.Decide(5, s, forceReturn: true));
    }

    [Fact]
    public void A_running_game_started_through_playnite_blocks_the_return()
    {
        Assert.Equal(PlayniteReturnDecision.WaitForGame, PlayniteConsoleReturnPolicy.Decide(5, Status(6, games: 1), forceReturn: true));
        Assert.Equal(PlayniteReturnDecision.ReturnToPaRuX, PlayniteConsoleReturnPolicy.Decide(5, Status(6, games: 0), forceReturn: true));
    }

    [Fact]
    public void A_playnite_started_by_the_user_never_returns()
    {
        var closed = Status(0);
        Assert.Equal(PlayniteReturnDecision.KeepWatching,
            PlayniteConsoleReturnPolicy.Decide(0, Status(0, running: true), true, externalOwned: true, observedExternalRunning: true));
        Assert.Equal(PlayniteReturnDecision.SettledNoReturn,
            PlayniteConsoleReturnPolicy.Decide(0, closed, true, externalOwned: true, observedExternalRunning: true));
        // Never observed running: nothing settles, nothing returns.
        Assert.Equal(PlayniteReturnDecision.KeepWatching,
            PlayniteConsoleReturnPolicy.Decide(0, closed, true, externalOwned: true, observedExternalRunning: false));
    }

    [Fact]
    public void A_still_alive_playnite_or_unknown_status_keeps_watching()
    {
        Assert.Equal(PlayniteReturnDecision.KeepWatching, PlayniteConsoleReturnPolicy.Decide(5, null, true));
        Assert.Equal(PlayniteReturnDecision.KeepWatching, PlayniteConsoleReturnPolicy.Decide(5, Status(5, ownedAlive: true), true));
        Assert.Equal(PlayniteReturnDecision.KeepWatching, PlayniteConsoleReturnPolicy.Decide(5, Status(6, componentRunning: true), true));
    }

    // ---- watcher with a fake status source ---------------------------------------------------------------------------------

    private sealed class Script
    {
        private readonly Queue<PlayniteStatusDto?> _steps;
        public int Polls; public int Delays;
        public bool UseExplicitObservations; public readonly List<string> Log = new();
        public Script(params PlayniteStatusDto?[] steps) => _steps = new Queue<PlayniteStatusDto?>(steps);
        public Task<PlayniteStatusDto?> Poll(CancellationToken _)
        {
            Polls++;
            // The last sample repeats forever: a stable end state, not a crash.
            var status = _steps.Count > 1 ? _steps.Dequeue() : _steps.Peek();
            if (status is not null && !UseExplicitObservations) status.Session.ProcessObservationSequence = Polls;
            return Task.FromResult(status);
        }
        public Task Delay(TimeSpan _, CancellationToken __) { Delays++; return Task.CompletedTask; }
    }

    private static Task<PlayniteReturnWatchOutcome> Run(Script s, long? baseline, bool force = true, bool external = false,
        bool externalRunning = false, int maxIdle = 40, Func<bool>? shuttingDown = null, Func<Task<bool>>? release = null) =>
        PlayniteReturnWatcher.RunAsync(s.Poll, s.Delay, shuttingDown ?? (() => false), s.Log.Add, baseline, force, external,
            externalRunning, Line, TimeSpan.FromSeconds(3), maxIdle, releaseOnOwnedDesktopReplacement: release);

    [Theory]
    [InlineData(PlayniteModes.Console, PlayniteModes.Desktop)]
    [InlineData(PlayniteModes.Desktop, PlayniteModes.Console)]
    public async Task Confirmed_owned_switch_keeps_its_pre_close_anchor_when_replacement_exits_before_first_poll(
        string oldMode, string targetMode)
    {
        string folder = Path.Combine(Path.GetTempPath(), "parux-switch-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var env = new FakeEnv();
            var host = new FakeHost();
            var launcher = new PlayniteLauncher(host, env, _ => true);
            var before = OwnedSwitchStatus(launcher.ObservationEpoch, oldMode, 0);
            before.Component.Folder = folder;
            before.Component.DesktopExe = Path.Combine(folder, "Playnite.DesktopApp.exe");
            before.Component.FullscreenExe = Path.Combine(folder, "Playnite.FullscreenApp.exe");
            File.WriteAllText(before.Component.DesktopExe, "Synthetic fixture, never executed.");
            File.WriteAllText(before.Component.FullscreenExe, "Synthetic fixture, never executed.");
            Assert.Null(launcher.Launch(before.Component, before.Settings, oldMode, null, explicitRequest: true).SwitchReturnAnchor);
            var result = launcher.Switch(before.Component, before.Settings, gameRunning: false, displayId: null);
            Assert.Equal(targetMode, result.Mode);
            var anchor = Assert.IsType<PlayniteSwitchReturnAnchor>(PlayniteLauncherAvailability.ConfirmSwitchReturn(before, result));
            Assert.Equal(0, anchor.BeforeCloseCounter);
            Assert.Equal(2, host.Starts.Count);

            Assert.IsType<FakeHost.Proc>(host.Last).ExitNow();
            var closed = Status(launcher.ClosedCounter);
            closed.Session.LauncherEpoch = launcher.ObservationEpoch;
            var script = new Script(closed);
            var outcome = await PlayniteReturnWatcher.RunAsync(script.Poll, script.Delay, () => false, script.Log.Add,
                anchor.BeforeCloseCounter, false, false, false, Line, TimeSpan.Zero, expectedLauncherEpoch: anchor.LauncherEpoch);
            Assert.Equal(PlayniteReturnWatchOutcome.Returned, outcome);
            Assert.Equal(1, script.Polls);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("no-ack")]
    [InlineData("refused")]
    [InlineData("already-running")]
    [InlineData("same-mode")]
    [InlineData("stale-counter")]
    [InlineData("other-core")]
    [InlineData("wrong-previous-mode")]
    [InlineData("no-exact-precheck")]
    public void Missing_ambiguous_or_stale_switch_receipts_do_not_admit_a_return_watch(string drift)
    {
        Guid epoch = Guid.NewGuid();
        var before = OwnedSwitchStatus(epoch, PlayniteModes.Console, 7);
        var result = new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "started", Mode = PlayniteModes.Desktop,
            SwitchReturnAnchor = new(epoch, 7, PlayniteModes.Console)
        };
        switch (drift)
        {
            case "no-ack": result.SwitchReturnAnchor = null; break;
            case "refused": result.Ok = false; result.Outcome = "refused"; break;
            case "already-running": result.Outcome = "already-running"; break;
            case "same-mode": result.Mode = PlayniteModes.Console; break;
            case "stale-counter": before.Session.PaRuXLaunchedClosedCounter++; break;
            case "other-core": before.Session.LauncherEpoch = Guid.NewGuid(); break;
            case "wrong-previous-mode": result.SwitchReturnAnchor = new(epoch, 7, PlayniteModes.Desktop); break;
            case "no-exact-precheck": before.Session.ProcessSnapshotUnavailable = true; break;
        }
        Assert.Null(PlayniteLauncherAvailability.ConfirmSwitchReturn(before, result));
    }

    [Fact]
    public async Task Confirmed_switch_does_not_return_on_a_close_from_a_different_launcher_epoch()
    {
        var foreign = Status(99);
        foreign.Session.LauncherEpoch = Guid.NewGuid();
        var script = new Script(foreign);
        var outcome = await PlayniteReturnWatcher.RunAsync(script.Poll, script.Delay, () => false, script.Log.Add,
            7, true, false, false, Line, TimeSpan.Zero, expectedLauncherEpoch: Guid.NewGuid());
        Assert.Equal(PlayniteReturnWatchOutcome.Cancelled, outcome);
        Assert.Empty(script.Log);
    }

    [Fact]
    public void Settings_switch_does_not_dispatch_retired_prechecks_or_watch_unconfirmed_results()
    {
        string view = Src("src", "PaRuX.App", "Views", "SettingsView.Playnite.cs");
        int from = view.IndexOf("private async Task SwitchPlayniteAsync()", StringComparison.Ordinal);
        int to = view.IndexOf("private async Task TogglePlayniteSkipAsync()", from, StringComparison.Ordinal);
        string action = view[from..to];
        Assert.Contains("Unloaded += onUnload;", action);
        Assert.Contains("if (Visibility != Visibility.Visible) retired = true;", action);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);", action);
        Assert.Contains("!retired && IsLoaded && Visibility == Visibility.Visible", action);
        Assert.Contains("displayReview == _consoleCurrentMonitorRevision", action);
        string settings = Src("src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        Assert.Contains("if (_selectedSettingsCategory == \"Gaming & AI Sharing\" && category != _selectedSettingsCategory)\n                _consoleCurrentMonitorRevision++;", settings);
        Assert.Contains("_selectedSettingsCategory == \"Gaming & AI Sharing\"", action);
        Assert.Contains("GetLiveStatusAsync();\n                if (!IsCurrent()) return;", action);
        int send = action.IndexOf("await PlayniteClient.Current.SwitchReviewedAsync(displayId, reviewedSource);", StringComparison.Ordinal);
        int post = action.IndexOf("if (!IsCurrent() || !string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal)) return;", StringComparison.Ordinal);
        int receipt = action.IndexOf("ConfirmSwitchReturn", StringComparison.Ordinal);
        int watch = action.IndexOf("BeginPlayniteReturnWatch", StringComparison.Ordinal);
        Assert.True(send >= 0 && send < post && post < receipt && receipt < watch);
        Assert.Contains("!string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal)", action);
        Assert.Contains("var before = await PlayniteClient.Current.GetLiveStatusAsync();", action);
        Assert.Contains("ConfirmSwitchReturn(before.Value, result.Value)", action);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch)", action);
        Assert.Equal(1, action.Split("SwitchReviewedAsync(displayId, reviewedSource)", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("BeginPlayniteReturnWatch()", action);
    }

    [Fact]
    public void Controller_switch_wires_the_exact_receipt_and_fences_both_awaits()
    {
        string view = Src("src", "PaRuX.App", "MainWindow.PlayniteStartup.cs");
        int from = view.IndexOf("private async Task PadSwitchPlayniteAsync()", StringComparison.Ordinal);
        int to = view.IndexOf("\n    }", from, StringComparison.Ordinal);
        string action = view[from..to];
        Assert.Contains("consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)", action);
        Assert.Contains("!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()", action);
        Assert.Contains("bool SameDisplay() => string.Equals(displayId, PlayniteDisplayId(), StringComparison.Ordinal)", action);
        Assert.Contains("bool OwnsAction() => IsCurrent() && SameDisplay();", action);
        Assert.Contains("bool SameCore() => peer is not null && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;", action);
        Assert.Contains("bool CanDispatch() => OwnsAction() && SameCore();", action);
        int admission = action.IndexOf("AdmitControllerSwitchCoreAsync(OwnsAction, CancellationToken.None)", StringComparison.Ordinal);
        int read = action.IndexOf("ReadControllerSwitchStatusAsync(peer, CanDispatch)", StringComparison.Ordinal);
        int validate = action.IndexOf("if (!IsCurrent() || !SameCore()) return;", StringComparison.Ordinal);
        int display = action.IndexOf("if (!SameDisplay())", StringComparison.Ordinal);
        const string send = "SwitchControllerAtReviewedCoreAsync(peer, displayId, reviewedSource, CanDispatch)";
        int dispatch = action.IndexOf(send, StringComparison.Ordinal);
        int consume = action.IndexOf("if (!CanDispatch()) return;", dispatch, StringComparison.Ordinal);
        int receipt = action.IndexOf("ConfirmSwitchReturn(before, result)", StringComparison.Ordinal);
        Assert.True(admission >= 0 && read > admission && validate > read && display > validate
            && dispatch > display && consume > dispatch && receipt > consume);
        Assert.Equal(1, action.Split(send, StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("GetLiveStatusAsync", action);
        Assert.DoesNotContain("SwitchReviewedAsync", action);
        Assert.Contains("if (anchor is null)", action);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch)", action);

        string client = Src("src", "PaRuX.App", "Services", "PlayniteClient.cs");
        int begin = client.IndexOf("AdmitControllerSwitchCoreAsync", StringComparison.Ordinal);
        int routes = client.IndexOf("ReadControllerSwitchStatusAsync", begin, StringComparison.Ordinal);
        int transport = client.IndexOf("private static async Task<T?> SendReviewedStartupRequestAsync", routes, StringComparison.Ordinal);
        Assert.True(begin >= 0 && routes > begin && transport > routes);
        string coldBoundary = client[begin..routes];
        Assert.Contains("MatchesBootstrap(peer, started)", coldBoundary);
        Assert.Equal(1, coldBoundary.Split("EnsureRunningAsync", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("EnsureRunningAsync", client[routes..transport]);
        Assert.Contains("Root + \"/switch-reviewed\"", client[routes..transport]);
        Assert.Contains("Outcome: \"refused\"", client[routes..transport]);
    }

    private static PlayniteStatusDto OwnedSwitchStatus(Guid epoch, string mode, long counter)
    {
        var status = Status(counter, ownedAlive: true, running: true, mode: mode);
        status.Session.LauncherEpoch = epoch;
        status.Component.Detected = true;
        status.Component.DesktopExe = "Desktop.exe";
        status.Component.FullscreenExe = "Fullscreen.exe";
        return status;
    }

    [Fact]
    public async Task Closing_fullscreen_returns_once_and_writes_the_return_line()
    {
        var s = new Script(Status(5, ownedAlive: true), Status(5, ownedAlive: true), Status(6));
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5));
        Assert.Equal(new[] { Line }, s.Log);
        Assert.Equal(3, s.Polls);   // returned on the first settled sample, no loop afterwards
    }

    [Fact]
    public async Task A_stale_process_snapshot_right_after_the_close_does_not_swallow_the_return()
    {
        // Counter already bumped while the snapshot still shows Playnite: the old watch advanced its baseline here and never returned.
        var s = new Script(Status(5, ownedAlive: true), Status(6, running: true), Status(6, componentRunning: true), Status(6));
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5));
        Assert.Contains(Line, s.Log);
    }

    [Fact]
    public async Task A_mode_switch_follows_the_replacement_and_returns_only_when_that_one_closes()
    {
        var s = new Script(Status(5, ownedAlive: true), Status(6, ownedAlive: true), Status(6, ownedAlive: true), Status(7));
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5));
        Assert.Equal(4, s.Polls);
    }

    [Fact]
    public async Task Confirmed_owned_Desktop_releases_once_but_keeps_watching_for_the_later_return()
    {
        PlayniteStatusDto Desktop(long counter, int games = 0, bool owned = true) =>
            Status(counter, ownedAlive: owned, running: true, games: games, mode: PlayniteModes.Desktop);
        var s = new Script(
            Desktop(5), Desktop(5),                    // Counter unchanged: not the Fullscreen replacement.
            Desktop(6), null,                          // Unknown resets an isolated positive sample.
            Desktop(6), Desktop(6, games: 1),          // Tracked game resets the idle confirmation.
            Desktop(6, owned: false),                  // External Desktop is not an owned replacement.
            Desktop(6), Desktop(6), Desktop(6), Status(7));
        var releasePolls = new List<int>();

        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            releasePolls.Add(s.Polls);
            return Task.FromResult(true);
        }));

        Assert.Equal(new[] { 9 }, releasePolls);
        Assert.Equal(11, s.Polls);
        Assert.Equal(new[] { Line }, s.Log);
    }

    [Theory]
    [InlineData(10, false, true)]
    [InlineData(9, false, true)]
    [InlineData(0, false, true)]
    [InlineData(-1, false, true)]
    [InlineData(10, true, true)]
    [InlineData(10, false, false)]
    public async Task Cached_or_regressed_snapshot_cannot_settle_a_close(long sequence, bool external, bool bringForward)
    {
        var before = Status(5, ownedAlive: !external, running: true);
        before.Session.ProcessObservationSequence = 10;
        var staleClose = Status(6, returnPref: bringForward);
        staleClose.Session.ProcessObservationSequence = sequence;
        var stillPlaying = Status(6, games: 1, returnPref: bringForward);
        stillPlaying.Session.ProcessObservationSequence = 11;
        var freshClose = Status(6, returnPref: bringForward);
        freshClose.Session.ProcessObservationSequence = 12;
        var s = new Script(before, staleClose, stillPlaying, freshClose) { UseExplicitObservations = true };
        Assert.Equal(external || !bringForward ? PlayniteReturnWatchOutcome.SettledNoReturn : PlayniteReturnWatchOutcome.Returned,
            await Run(s, 5, force: false, external: external));
        Assert.Equal(4, s.Polls);
    }

    [Theory]
    [InlineData("stall", false, true)]
    [InlineData("stall", false, false)]
    [InlineData("stall", true, true)]
    [InlineData("monotonic regression", false, true)]
    public async Task A_late_close_and_its_replay_cannot_settle_until_a_new_recent_observation(
        string timing, bool external, bool bringForward)
    {
        var before = Status(5, ownedAlive: !external, running: true);
        before.Session.ProcessObservationSequence = 10;
        var late = Status(6, returnPref: bringForward);
        late.Session.ProcessObservationSequence = 11;
        var runningGame = Status(6, games: 1, returnPref: bringForward);
        runningGame.Session.ProcessObservationSequence = 12;
        var final = Status(6, returnPref: bringForward);
        final.Session.ProcessObservationSequence = 13;
        var s = new Script(before, late, late, runningGame, final) { UseExplicitObservations = true };
        var clock = new ReturnObservationClock { Ticks = TimeSpan.FromSeconds(60).Ticks };

        var outcome = await PlayniteReturnWatcher.RunAsync(ct =>
        {
            if (s.Polls == 1) clock.Ticks += timing == "stall" ? TimeSpan.FromSeconds(40).Ticks : -1;
            return s.Poll(ct);
        }, (_, _) =>
        {
            clock.Ticks += TimeSpan.FromSeconds(3).Ticks;
            return Task.CompletedTask;
        }, () => false, s.Log.Add, 5, false, external, external, Line, TimeSpan.FromSeconds(3), clock: clock);

        Assert.Equal(external || !bringForward ? PlayniteReturnWatchOutcome.SettledNoReturn
            : PlayniteReturnWatchOutcome.Returned, outcome);
        Assert.Equal(5, s.Polls);
    }

    [Fact]
    public async Task The_inclusive_status_window_preserves_a_recent_legacy_close()
    {
        var s = new Script(Status(6)) { UseExplicitObservations = true };
        var clock = new ReturnObservationClock();
        var outcome = await PlayniteReturnWatcher.RunAsync(ct =>
        {
            clock.Ticks += TimeSpan.FromSeconds(8).Ticks;
            return s.Poll(ct);
        }, s.Delay, () => false, s.Log.Add, 5, true, false, false, Line, TimeSpan.FromSeconds(3), clock: clock);
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, outcome);
        Assert.Equal(1, s.Polls);
    }

    [Theory]
    [InlineData(false, true, PlayniteReturnWatchOutcome.Returned)]
    [InlineData(false, false, PlayniteReturnWatchOutcome.SettledNoReturn)]
    [InlineData(true, true, PlayniteReturnWatchOutcome.SettledNoReturn)]
    public async Task Zero_processes_during_game_exit_grace_do_not_settle_the_return_watch(
        bool external, bool bringForward, PlayniteReturnWatchOutcome expected)
    {
        var grace = Status(6, returnPref: bringForward);
        grace.Session.GameSessionActive = true;
        var s = new Script(grace, Status(6, games: 1, returnPref: bringForward), Status(6, returnPref: bringForward));

        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(5, grace, forceReturn: true));
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(5, grace));
        Assert.False(PlayniteReturnWatchPolicy.ExternalCloseSettled(grace, observedRunning: true));
        Assert.True(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(grace));
        Assert.Equal(expected, await Run(s, 5, force: false, external: external, externalRunning: external));
        Assert.Equal(3, s.Polls);
    }

    [Fact]
    public async Task Zero_processes_during_game_exit_grace_reset_Desktop_release_confirmation()
    {
        PlayniteStatusDto Desktop() => Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var grace = Desktop();
        grace.Session.GameSessionActive = true;
        var s = new Script(Desktop(), grace, Desktop(), Desktop(), Status(7));
        var releasePolls = new List<int>();

        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            releasePolls.Add(s.Polls);
            return Task.FromResult(true);
        }));

        Assert.Equal(new[] { 4 }, releasePolls);
    }

    [Fact]
    public void Live_Core_status_projects_confirmed_game_session_independently_of_process_count()
    {
        string service = Src("src", "PaRuX.Server", "Orchestration", "Gaming", "Playnite", "PlayniteSessionService.cs");
        Assert.Contains("GameSessionActive = _last?.GameActive ?? false,", service);
        Assert.Contains("TrackedProcessCount = _last?.Game.Count ?? 0,", service);
    }

    [Fact]
    public async Task Repeated_process_observation_never_turns_a_close_into_proof()
    {
        var before = Status(5, ownedAlive: true, running: true);
        before.Session.ProcessObservationSequence = 10;
        var closed = Status(6);
        closed.Session.ProcessObservationSequence = 10;
        var s = new Script(before, closed) { UseExplicitObservations = true };
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, await Run(s, 5, maxIdle: 5));
        Assert.Equal(6, s.Polls);
        Assert.Empty(s.Log);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 5)]
    public async Task Early_cleanup_waits_for_a_distinct_process_observation(bool interrupted, int expectedReleasePoll)
    {
        PlayniteStatusDto Desktop(long observed)
        {
            var status = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
            status.Session.ProcessObservationSequence = observed;
            return status;
        }
        var closed = Status(7);
        closed.Session.ProcessObservationSequence = 13;
        var s = interrupted
            ? new Script(Desktop(10), null, Desktop(10), Desktop(11), Desktop(12), closed)
            : new Script(Desktop(10), Desktop(10), Desktop(11), closed);
        s.UseExplicitObservations = true;
        var releasePolls = new List<int>();
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            releasePolls.Add(s.Polls);
            return Task.FromResult(true);
        }));
        Assert.Equal(new[] { expectedReleasePoll }, releasePolls);
    }

    private sealed class ReturnObservationClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Theory]
    [InlineData("exact deadline", 2)]
    [InlineData("stall before next read", 3)]
    [InlineData("slow status read", 4)]
    [InlineData("monotonic regression", 3)]
    public async Task Early_cleanup_requires_a_recent_pair_of_distinct_idle_replacement_reads(
        string timing, int expectedReleasePoll)
    {
        PlayniteStatusDto Desktop() => Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(Desktop(), Desktop(), Desktop(), Desktop(), Status(7));
        var clock = new ReturnObservationClock { Ticks = TimeSpan.FromSeconds(30).Ticks };
        var chosen = new List<int>();
        var outcome = await PlayniteReturnWatcher.RunAsync(ct =>
        {
            if (s.Polls == 1 && timing == "slow status read") clock.Ticks += TimeSpan.FromSeconds(41).Ticks;
            return s.Poll(ct);
        }, (_, _) =>
        {
            clock.Ticks += s.Polls == 1 ? timing switch
            {
                "exact deadline" => TimeSpan.FromSeconds(8).Ticks,
                "stall before next read" => TimeSpan.FromSeconds(40).Ticks,
                "monotonic regression" => -1,
                _ => TimeSpan.FromSeconds(3).Ticks
            } : TimeSpan.FromSeconds(3).Ticks;
            return Task.CompletedTask;
        }, () => false, s.Log.Add, 5, true, false, false, Line, TimeSpan.FromSeconds(3),
            releaseOnOwnedDesktopReplacement: () =>
            {
                chosen.Add(s.Polls);
                return Task.FromResult(true);
            }, clock: clock);
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, outcome);
        Assert.Equal(new[] { expectedReleasePoll }, chosen);
        Assert.Equal(5, s.Polls);
    }

    [Fact]
    public async Task Legacy_status_without_observation_sequence_can_return_but_not_release_early()
    {
        var desktop = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(desktop, desktop, Status(7)) { UseExplicitObservations = true };
        int attempts = 0;
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            attempts++;
            return Task.FromResult(true);
        }));
        Assert.Equal(0, attempts);
    }

    [Fact]
    public async Task Early_cleanup_deferral_does_not_stop_the_return_watcher()
    {
        var desktop = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(desktop, desktop, desktop, Status(7));
        var attempts = new List<int>();
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            attempts.Add(s.Polls);
            return Task.FromResult(s.Polls > 2);
        }));
        Assert.Equal(new[] { 2, 3 }, attempts);
        Assert.Equal(4, s.Polls);
    }

    [Fact]
    public async Task Held_early_cleanup_does_not_delay_detection_of_Desktop_close_or_send_another_stop()
    {
        var desktop = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(desktop, desktop, desktop, Status(7));
        var stopReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var watch = Run(s, 5, release: () =>
        {
            attempts++;
            return stopReply.Task;
        });
        try
        {
            Assert.Equal(PlayniteReturnWatchOutcome.Returned, await watch.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(stopReply.Task.IsCompleted);
            Assert.Equal(1, attempts);
            Assert.Equal(4, s.Polls);
            Assert.Equal(new[] { Line }, s.Log);
        }
        finally { stopReply.TrySetResult(true); }
    }

    [Fact]
    public async Task A_cleanup_failure_is_observed_before_retry()
    {
        var desktop = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(desktop, desktop, desktop, Status(7));
        int attempts = 0;
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
            ++attempts == 1
                ? Task.FromException<bool>(new InvalidOperationException("test"))
                : Task.FromResult(true)));
        Assert.Equal(2, attempts);
        Assert.Contains("Playnite Console support cleanup could not be completed: InvalidOperationException", s.Log);
        Assert.Equal(Line, s.Log[^1]);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, null)]
    public async Task Desktop_cleanup_does_not_apply_to_external_or_unbound_start(bool external, int? baseline)
    {
        var desktop = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var s = new Script(desktop, desktop, Status(7));
        int releases = 0;
        Assert.Equal(external ? PlayniteReturnWatchOutcome.SettledNoReturn : PlayniteReturnWatchOutcome.Returned,
            await Run(s, baseline, external: external, release: () =>
            {
                releases++;
                return Task.FromResult(true);
            }));
        Assert.Equal(0, releases);
    }

    [Fact]
    public async Task The_return_waits_for_a_game_that_outlives_playnite()
    {
        var s = new Script(Status(5, ownedAlive: true), Status(6, games: 1), Status(6, games: 1), Status(6));
        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5));
        Assert.Equal(4, s.Polls);
        Assert.Single(s.Log, l => l.Contains("waiting for the game"));
        Assert.Equal(Line, s.Log[^1]);
    }

    [Fact]
    public async Task A_user_started_playnite_closing_never_returns_and_logs_no_return_line()
    {
        var s = new Script(Status(0, running: true), Status(0));
        Assert.Equal(PlayniteReturnWatchOutcome.SettledNoReturn, await Run(s, 0, external: true, externalRunning: true));
        Assert.DoesNotContain(Line, s.Log);
    }

    [Fact]
    public async Task The_watch_ends_by_itself_and_never_loops_forever()
    {
        var s = new Script(Status(5));   // never started anything alive and nothing closed after the baseline
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, await Run(s, 5, maxIdle: 4));
        Assert.Equal(4, s.Polls);

        var shut = new Script(Status(5, ownedAlive: true));
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, await Run(shut, 5, shuttingDown: () => shut.Delays >= 2));
        Assert.Equal(2, shut.Polls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_during_a_live_poll_does_not_process_the_late_sample(bool desktopReplacement)
    {
        bool retired = false;
        int polls = 0, releases = 0, delays = 0;
        var log = new List<string>();
        var status = desktopReplacement
            ? Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop)
            : Status(6);

        var outcome = await PlayniteReturnWatcher.RunAsync(_ =>
        {
            if (++polls == (desktopReplacement ? 2 : 1)) retired = true;
            return Task.FromResult<PlayniteStatusDto?>(status);
        }, (_, _) => { delays++; return Task.CompletedTask; }, () => retired, log.Add,
            5, true, false, false, Line, TimeSpan.Zero,
            releaseOnOwnedDesktopReplacement: () => { releases++; return Task.FromResult(true); });

        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, outcome);
        Assert.Equal(desktopReplacement ? 2 : 1, polls);
        Assert.Equal(desktopReplacement ? 1 : 0, delays);
        Assert.Equal(0, releases);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_live_poll_does_not_return_or_escape(bool pollObservesCancellation)
    {
        using var cts = new CancellationTokenSource();
        var log = new List<string>();
        int delays = 0;

        var outcome = await PlayniteReturnWatcher.RunAsync(token =>
        {
            Assert.Equal(cts.Token, token);
            cts.Cancel();
            return pollObservesCancellation
                ? Task.FromCanceled<PlayniteStatusDto?>(token)
                : Task.FromResult<PlayniteStatusDto?>(Status(6));
        }, (_, _) => { delays++; return Task.CompletedTask; }, () => false, log.Add,
            5, true, false, false, Line, TimeSpan.Zero, ct: cts.Token);

        Assert.Equal(PlayniteReturnWatchOutcome.Cancelled, outcome);
        Assert.Equal(0, delays);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(false, true, PlayniteReturnWatchOutcome.Returned)]
    [InlineData(false, false, PlayniteReturnWatchOutcome.SettledNoReturn)]
    [InlineData(true, true, PlayniteReturnWatchOutcome.SettledNoReturn)]
    public async Task A_snapshot_outage_cannot_settle_any_kind_of_close(
        bool external, bool returnPreference, PlayniteReturnWatchOutcome expected)
    {
        var unavailable = Status(6, returnPref: returnPreference);
        unavailable.Session.ProcessSnapshotUnavailable = true;
        var s = new Script(unavailable, Status(6, returnPref: returnPreference));

        Assert.Equal(PlayniteReturnDecision.KeepWatching,
            PlayniteConsoleReturnPolicy.Decide(5, unavailable, forceReturn: false,
                externalOwned: external, observedExternalRunning: external));
        Assert.Equal(expected, await Run(s, 5, force: false, external: external, externalRunning: external));
        Assert.Equal(2, s.Polls);
    }

    [Fact]
    public async Task An_unavailable_sample_cannot_complete_or_continue_Desktop_confirmation()
    {
        var available = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        var unavailable = Status(6, ownedAlive: true, running: true, mode: PlayniteModes.Desktop);
        unavailable.Session.ProcessSnapshotUnavailable = true;
        var s = new Script(available, unavailable, available, available, Status(7));
        var releasePolls = new List<int>();

        Assert.Equal(PlayniteReturnWatchOutcome.Returned, await Run(s, 5, release: () =>
        {
            releasePolls.Add(s.Polls);
            return Task.FromResult(true);
        }));

        Assert.Equal(new[] { 4 }, releasePolls);
    }

    [Fact]
    public async Task An_unavailable_sample_cannot_seed_the_close_baseline()
    {
        var unavailable = Status(5);
        unavailable.Session.ProcessSnapshotUnavailable = true;
        var s = new Script(unavailable, Status(6));
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, await Run(s, baseline: null, maxIdle: 3));
        Assert.Empty(s.Log);
    }

    [Fact]
    public async Task A_failing_status_source_counts_as_idle_instead_of_returning()
    {
        var s = new Script((PlayniteStatusDto?)null);
        Assert.Equal(PlayniteReturnWatchOutcome.TimedOut, await Run(s, 5, maxIdle: 3));
        Assert.Empty(s.Log);
    }

    // ---- source contract ---------------------------------------------------------------------------------------------------

    private static string Src(params string[] parts)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        return File.ReadAllText(Path.Combine(new[] { dir ?? throw new InvalidOperationException("repo root not found") }.Concat(parts).ToArray()));
    }

    [Fact]
    public void The_app_wires_the_return_raise_and_log_line_through_the_tested_seams()
    {
        string src = Src("src", "PaRuX.App", "MainWindow.PlayniteStartup.cs");
        Assert.Contains("Playnite-first Console handoff: Playnite closed, returning to PaRuX", src);
        Assert.Contains("PlayniteReturnWatcher.RunAsync", src);
        // d4bad2041 made the return poll passive; 09e8d05c9 bound the controller switch's live read to one Core.
        Assert.Contains("PlayniteClient.Current.ObserveRunningReturnStatusAsync", src);
        Assert.Contains("PlayniteClient.Current.ReadControllerSwitchStatusAsync(peer, CanDispatch)", src);
        Assert.Contains("ReturnToPaRuXAfterPlaynite", src);
        Assert.Contains("if (automaticTv == null && reviewedStartupTv == null && PlayniteFullscreenFocusPolicy.FromLaunch(result.Value) is { } focus)", src);
        string returnMethod = src.Split("private bool ReturnToPaRuXAfterPlaynite(long consoleEpoch)", StringSplitOptions.None)[1]
            .Split("private void RaisePlayniteFullscreen(", StringSplitOptions.None)[0];
        Assert.Contains("GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()", returnMethod);
        Assert.Contains("PadBringForward();", src);
    }

    [Fact]
    public void A_fullscreen_focus_retry_requires_the_exact_unretired_console_handoff()
    {
        string view = Src("src", "PaRuX.App", "MainWindow.PlayniteStartup.cs");
        string raise = view.Split("private void RaisePlayniteFullscreen(long consoleEpoch, PlayniteOwnedFullscreenFocus target)", StringSplitOptions.None)[1];
        Assert.Contains("bool MayRaise() => _playniteConsoleHandoffActive", raise);
        Assert.Contains("consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)", raise);
        Assert.Contains("consoleEpoch == Volatile.Read(ref _ownedPlayniteConsoleHandoffEpoch)", raise);
        Assert.Contains("consoleEpoch != Volatile.Read(ref _retiredPlayniteForegroundEpoch)", raise);
        Assert.Contains("&& CanChangePlayniteForeground();", raise);
        Assert.Contains("MayRaise, TimeSpan.FromSeconds(12)", raise);
        int observed = view.IndexOf("expectedLauncherEpoch: expectedLauncherEpoch,", view.IndexOf("await PlayniteReturnWatcher.RunAsync", StringComparison.Ordinal), StringComparison.Ordinal);
        int confirm = view.IndexOf("ConfirmPlayniteForegroundAsync(witness, sequence, consoleEpoch, CanReturn, ct)", observed, StringComparison.Ordinal);
        int exactStatus = view.IndexOf("ObserveReviewedForegroundAsync(exactCore, ct)", confirm, StringComparison.Ordinal);
        int enqueue = view.IndexOf("QueueForegroundAsync(witness,", exactStatus, StringComparison.Ordinal);
        int retire = view.IndexOf("Volatile.Write(ref _retiredPlayniteForegroundEpoch, consoleEpoch);",
            view.IndexOf("private bool ReturnToPaRuXAfterPlaynite(", enqueue, StringComparison.Ordinal), StringComparison.Ordinal);
        int foreground = view.IndexOf("PadBringForward();", retire, StringComparison.Ordinal);
        Assert.True(observed >= 0 && confirm > observed && exactStatus > confirm && enqueue > exactStatus && retire > enqueue && foreground > retire);

        string helper = Src("src", "PaRuX.App", "Services", "ForegroundWindowHelper.cs");
        string loop = helper.Split("public static async Task<bool> BringOwnedFullscreenForwardAsync", StringSplitOptions.None)[1];
        Assert.Contains("Process.GetProcessById(expected.Pid)", loop);
        Assert.Contains("process.MainModule?.FileName", loop);
        Assert.Contains("PlayniteFullscreenFocusPolicy.Matches(expected", loop);
        Assert.Contains("GetWindowThreadProcessId(window, out uint liveOwner)", loop);
        Assert.Contains("BringToForeground(window, StillOwnsWindow, (uint)expected.Pid)", loop);
        Assert.DoesNotContain("GetProcessesByName", helper);
        int show = helper.IndexOf("ShowWindow(hwnd,", StringComparison.Ordinal);
        int set = helper.IndexOf("SetForegroundWindow(hwnd);", show, StringComparison.Ordinal);
        int guard = helper.LastIndexOf("if (!MayFocus()) return false;", set, StringComparison.Ordinal);
        Assert.True(show > 0 && guard > show && set > guard);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("legacy")]
    [InlineData("unowned")]
    [InlineData("contradictory-owner")]
    [InlineData("desktop")]
    [InlineData("already-running")]
    [InlineData("no-start")]
    [InlineData("relative")]
    public void Delayed_raise_requires_exact_new_owned_fullscreen_launch(string scenario)
    {
        var exact = new PlayniteOwnedFullscreenFocus(47, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Path.GetFullPath(Path.Combine("fixture", "Playnite.FullscreenApp.exe")));
        var launch = new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "started", Mode = PlayniteModes.Console,
            OwnedLaunchReturnAnchor = new(Guid.NewGuid(), 3), OwnedFullscreenFocus = exact
        };
        switch (scenario)
        {
            case "legacy": launch.OwnedFullscreenFocus = null; break;
            case "unowned": launch.OwnedLaunchReturnAnchor = null; break;
            case "contradictory-owner": launch.ExistingProcessOwnedByPaRuX = false; break;
            case "desktop": launch.Mode = PlayniteModes.Desktop; break;
            case "already-running": launch.Outcome = "already-running"; break;
            case "no-start": launch.OwnedFullscreenFocus = exact with { StartedUtc = DateTime.MinValue }; break;
            case "relative": launch.OwnedFullscreenFocus = exact with { ExecutablePath = "Playnite.FullscreenApp.exe" }; break;
        }
        Assert.Equal(scenario == "exact" ? exact : null, PlayniteFullscreenFocusPolicy.FromLaunch(launch));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("pid")]
    [InlineData("same-pid-new-generation")]
    [InlineData("same-name-other-installation")]
    [InlineData("other-window-owner")]
    [InlineData("missing-image")]
    public void Delayed_raise_target_must_match_the_observed_generation_image_and_window_owner(string scenario)
    {
        var utc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string path = Path.GetFullPath(Path.Combine("fixture", "Playnite.FullscreenApp.exe"));
        var expected = new PlayniteOwnedFullscreenFocus(47, utc, path);
        Assert.Equal(scenario == "exact", PlayniteFullscreenFocusPolicy.Matches(expected,
            scenario == "pid" ? 48 : 47,
            scenario == "same-pid-new-generation" ? utc.AddTicks(1) : utc,
            scenario == "missing-image" ? null : scenario == "same-name-other-installation"
                ? Path.GetFullPath(Path.Combine("other", "Playnite.FullscreenApp.exe")) : path,
            scenario == "other-window-owner" ? 48u : 47u));
    }

    [Fact]
    public void The_foreground_helper_uses_the_documented_calls_and_never_minimizes()
    {
        string src = Src("src", "PaRuX.App", "Services", "ForegroundWindowHelper.cs");
        Assert.Contains("AllowSetForegroundWindow", src);
        Assert.Contains("SetForegroundWindow", src);
        Assert.Contains("ShowWindow", src);
        Assert.DoesNotContain("SW_MINIMIZE", src);
        Assert.DoesNotContain("SW_HIDE", src);
        string pad = Src("src", "PaRuX.App", "MainWindow.PadActions.cs");
        Assert.Contains("ForegroundWindowHelper.BringToForeground", pad);
    }

    [Fact]
    public void The_status_endpoint_offers_a_live_refresh_for_the_watch()
    {
        string ep = Src("src", "PaRuX.Server", "Orchestration", "Gaming", "Playnite", "PlayniteEndpoints.cs");
        Assert.Contains("bool live = false", ep);
        Assert.Contains("status?live=true", Src("src", "PaRuX.App", "Services", "PlayniteClient.cs"));
    }
    [Fact]
    public void Reviewed_desktop_switch_has_no_unreviewed_or_older_core_fallback()
    {
        string client = Src("src", "PaRuX.App", "Services", "PlayniteClient.cs");
        string endpoint = Src("src", "PaRuX.Server", "Orchestration", "Gaming", "Playnite", "PlayniteEndpoints.cs");
        int start = endpoint.IndexOf("app.MapPost(root + \"/switch-reviewed\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string route = endpoint[start..endpoint.IndexOf("app.MapGet(root + \"/install/plan\"", start, StringComparison.Ordinal)];
        Assert.Contains("reviewedSource: source", route);
        Assert.Contains("!ct.IsCancellationRequested && !session.GameRunningAtDispatch && !runtime.GamingMode", route);
        Assert.Contains(".RequireDesktopOwner()", route);
        Assert.Contains("Root + \"/switch-reviewed\", new PlayniteReviewedSwitchRequest(displayId, source)", client);
        Assert.DoesNotContain("Root + \"/switch\"", client);
    }
    [Fact]
    public void Older_Core_can_report_an_owned_process_but_cannot_admit_a_reviewed_switch_request()
    {
        var status = OwnedSwitchStatus(Guid.NewGuid(), PlayniteModes.Desktop, 12);
        Assert.True(PlayniteLauncherAvailability.FromStatus(status).CanSwitch);
        Assert.Null(PlayniteLauncherAvailability.ReviewSwitch(status));
        status.ReviewedSwitchSupported = true;
        Assert.Equal(new PlayniteSwitchReturnAnchor(status.Session.LauncherEpoch, 12, PlayniteModes.Desktop),
            PlayniteLauncherAvailability.ReviewSwitch(status));
        status.Session.ProcessSnapshotUnavailable = true;
        Assert.Null(PlayniteLauncherAvailability.ReviewSwitch(status));
    }
}
