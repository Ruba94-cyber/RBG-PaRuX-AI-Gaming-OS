using System.Linq;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RawPadEdgeTranslatorTests
{
    private static Xbox360Report R(ushort buttons = 0, short lx = 0, short ly = 0, short rx = 0, short ry = 0, byte lt = 0, byte rt = 0) =>
        new(buttons, lt, rt, lx, ly, rx, ry);

    private static RawPadEdgeTranslator Primed()
    {
        var t = new RawPadEdgeTranslator();
        t.Feed(R(), 0, false);
        return t;
    }

    private static ConsoleNavigationAction[] Actions(System.Collections.Generic.IReadOnlyList<RawPadNavigationEvent> e) =>
        e.Where(x => !x.IsAccept).Select(x => x.Action).ToArray();

    [Fact]
    public void Console_raw_admission_walks_the_bounded_inventory_without_changing_xinput_precedence()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string poll = view[view.IndexOf("internal void Poll()", StringComparison.Ordinal)
            ..view.IndexOf("private void TryConnect(PollVisit visit)", StringComparison.Ordinal)];
        string connect = view[view.IndexOf("private void TryConnect(PollVisit visit)", StringComparison.Ordinal)
            ..view.IndexOf(" PollXInputSlots(", view.IndexOf("private void TryConnect(PollVisit visit)", StringComparison.Ordinal), StringComparison.Ordinal)];
        int xinput = poll.IndexOf("PollXInputSlots(", StringComparison.Ordinal);
        Assert.True(xinput >= 0 && xinput < poll.IndexOf("TryConnect(visit);", StringComparison.Ordinal));
        Assert.Contains("_list().Take(MaximumRawScanCandidates)", connect);
        Assert.Contains("duplicate.Contains(pick.Id)", connect);
        Assert.Contains("opened.DeviceId, pick.Id, StringComparison.Ordinal", connect);
        Assert.Contains("_translator.Reset();", connect);
        Assert.DoesNotContain("FirstOrDefault(", connect);
    }

    [Fact]
    public void Raw_reader_failure_backs_off_only_the_exact_reader_and_keeps_siblings_eligible()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));

        int read = view.IndexOf("source.TryRead(out state)", StringComparison.Ordinal);
        int owned = view.IndexOf("if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source)", read, StringComparison.Ordinal);
        int quarantine = view.IndexOf("_rawReadFailures[id] = (failedAt, threw ? RawReadRetryMilliseconds : RawUnavailableRetryMilliseconds);", owned, StringComparison.Ordinal);
        int retry = view.IndexOf("_ticksToScan = 0;", quarantine, StringComparison.Ordinal);
        int scan = view.IndexOf("private void TryConnect(PollVisit visit)", retry, StringComparison.Ordinal);
        int expires = view.IndexOf("now - item.Value.At >= item.Value.RetryMs", scan, StringComparison.Ordinal);
        int skip = view.IndexOf("_rawReadFailures.ContainsKey(pick.Id)", expires, StringComparison.Ordinal);
        int open = view.IndexOf("opened = _open(pick.Id);", skip, StringComparison.Ordinal);
        Assert.True(read >= 0 && owned > read && quarantine > owned && retry > quarantine
            && scan > retry && expires > scan && skip > expires && open > skip);
    }

    [Fact]
    public void WinUI_arbitration_is_retired_only_on_a_fresh_launcher_start()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int start = view.IndexOf("public void Start(DispatcherQueue", StringComparison.Ordinal);
        int startTimer = view.IndexOf("_timer.Start();", start, StringComparison.Ordinal);
        string visit = view[start..startTimer];
        int alreadyRunning = visit.IndexOf("if (_timer is not null) return;", StringComparison.Ordinal);
        int retire = visit.IndexOf("_winUiKeysSeen = false;", StringComparison.Ordinal);
        int create = visit.IndexOf("_timer = queue.CreateTimer();", StringComparison.Ordinal);
        Assert.True(alreadyRunning >= 0 && retire > alreadyRunning && create > retire);
        int tick = view.IndexOf("private void OnTick(", StringComparison.Ordinal);
        Assert.Contains("if (!ReferenceEquals(sender, _timer)) return;", view[tick..view.IndexOf("internal void Poll()", tick, StringComparison.Ordinal)]);
    }

    [Fact]
    public void Raw_and_XInput_dispatch_bind_each_edge_to_the_polling_visit()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("if (!PollXInputSlots(visit)) return;", view);
        Assert.Contains("DispatchOwned(visit, _translator.Feed(", view);
        Assert.Contains("if (!DispatchOwned(visit, _xinputTranslators[slot].Feed(", view);
        Assert.Contains("IsCurrentVisit(visit) && !_winUiKeysSeen && !SafeGameActive()", view);
        int check = view.IndexOf("if (!OwnsPoll(visit)) return false;", StringComparison.Ordinal);
        int dispatch = view.IndexOf("Dispatch(@event);", StringComparison.Ordinal);
        Assert.True(check >= 0 && check < dispatch);
    }

    [Fact]
    public void Launcher_foreground_is_required_before_raw_sampling_or_dispatch()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string sampler = File.ReadAllText(Path.Combine(root.FullName, relative));
        string window = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.PadNavigation.cs"));
        int poll = sampler.IndexOf("internal void Poll()", StringComparison.Ordinal);
        int foreground = sampler.IndexOf("bool foreground = OwnsForeground();", poll, StringComparison.Ordinal);
        int xinput = sampler.IndexOf("if (!PollXInputSlots(", poll, StringComparison.Ordinal);
        Assert.True(poll >= 0 && foreground > poll && xinput > foreground);
        Assert.Contains("SuspendObservation();", sampler[foreground..xinput]);
        Assert.Contains("&& !SafeGameActive() && OwnsForeground()", sampler);
        Assert.Contains("LauncherIsForeground = IsConsoleLauncherForeground;", window);
        Assert.Contains("window != 0 && window == GetForegroundWindow()", window);
        Assert.Contains("WindowActivationState.Deactivated", window);
        Assert.Contains("_consoleRawPad?.SuspendObservation();", window);
    }

    [Fact]
    public void Raw_scan_open_and_sample_cannot_cross_a_same_timer_observation_reset()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int suspend = view.IndexOf("public void SuspendObservation()", StringComparison.Ordinal);
        int stop = view.IndexOf("public void Stop()", suspend, StringComparison.Ordinal);
        Assert.Contains("_observationRevision++;", view[suspend..stop]);
        Assert.Contains("visit.Revision == _observationRevision;", view);

        int scan = view.IndexOf("private void TryConnect(PollVisit visit)", StringComparison.Ordinal);
        int inventoryRead = view.IndexOf("_list().Take(", scan, StringComparison.Ordinal);
        int mappingRead = view.IndexOf("_resolveMapping(pick);", scan, StringComparison.Ordinal);
        int open = view.IndexOf("opened = _open(pick.Id);", scan, StringComparison.Ordinal);
        int bind = view.IndexOf("_source = opened;", scan, StringComparison.Ordinal);
        Assert.Contains("if (!OwnsScan()) return;", view[inventoryRead..mappingRead]);
        Assert.Contains("if (!OwnsScan()) return;", view[mappingRead..open]);
        Assert.Contains("if (!OwnsScan()) return;", view[open..bind]);

        int read = view.IndexOf("source.TryRead(out state)", StringComparison.Ordinal);
        int sleep = view.IndexOf("PadFrameControls.IsAsleepFrame(state)", read, StringComparison.Ordinal);
        int mappedFeed = view.IndexOf("_translator.Feed(report, now", sleep, StringComparison.Ordinal);
        Assert.Contains("if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source)", view[read..sleep]);
        Assert.Contains("if (!IsCurrentVisit(visit) || !ReferenceEquals(_source, source)", view[sleep..mappedFeed]);
    }

    [Fact]
    public void Raw_console_uses_the_same_normalized_sleep_sentinel_as_other_pad_navigation()
    {
        const string relative = "src/PaRuX.App/Services/ConsoleRawPadNavigator.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));

        int poll = view.IndexOf("internal void Poll()", StringComparison.Ordinal);
        int check = view.IndexOf("if (PadFrameControls.IsAsleepFrame(state))", poll, StringComparison.Ordinal);
        int map = view.IndexOf("GenericPadMapper.Map(state, mapping)", poll, StringComparison.Ordinal);
        Assert.True(poll >= 0 && poll < check && check < map);
        Assert.Contains("_translator.Reset();", view[check..map]);

        var mapping = new PadMapping { Buttons = new() { [0] = Xbox360Report.A }, LeftXAxis = 0, LeftYAxis = 1 };
        var translator = new RawPadEdgeTranslator();
        var neutral = new RawGamepadState(new[] { false }, new[] { 0d, 0d }, -1);
        var accept = new RawGamepadState(new[] { true }, new[] { 0d, 0d }, -1);
        var left = new RawGamepadState(new[] { false }, new[] { -.75d, 0d }, -1);
        var asleep = new RawGamepadState(new[] { false }, new[] { -1d, -1d }, -1);
        Assert.Empty(Feed(neutral, 1000));
        Assert.True(Assert.Single(Feed(accept, 1016)).IsAccept);
        Assert.Equal(ConsoleNavigationAction.Left, Assert.Single(Feed(left, 1032)).Action);
        Assert.Empty(Feed(asleep, 1048));
        Assert.Empty(Feed(accept, 1064)); // First awake frame is not a new Accept.
        Assert.Empty(Feed(neutral, 1080));
        Assert.True(Assert.Single(Feed(accept, 1096)).IsAccept);

        IReadOnlyList<RawPadNavigationEvent> Feed(RawGamepadState state, long now)
        {
            if (!PadFrameControls.IsAsleepFrame(state))
                return translator.Feed(GenericPadMapper.Map(state, mapping), now, false);
            translator.Reset();
            return Array.Empty<RawPadNavigationEvent>();
        }
    }

    [Fact]
    public void FirstFrameIsOnlyABaseline()
    {
        var t = new RawPadEdgeTranslator();
        Assert.Empty(t.Feed(R((ushort)(Xbox360Report.A | Xbox360Report.DpadUp)), 0, false));
        Assert.Empty(t.Feed(R((ushort)(Xbox360Report.A | Xbox360Report.DpadUp)), 16, false));
    }

    [Theory]
    [InlineData(Xbox360Report.DpadUp, ConsoleNavigationAction.Up)]
    [InlineData(Xbox360Report.DpadDown, ConsoleNavigationAction.Down)]
    [InlineData(Xbox360Report.DpadLeft, ConsoleNavigationAction.Left)]
    [InlineData(Xbox360Report.DpadRight, ConsoleNavigationAction.Right)]
    public void DpadFiresOnceOnPress(ushort bit, ConsoleNavigationAction expected)
    {
        var t = Primed();
        Assert.Equal(new[] { expected }, Actions(t.Feed(R(bit), 16, false)));
        Assert.Empty(t.Feed(R(bit), 32, false));
    }

    [Theory]
    [InlineData(30000, 0, ConsoleNavigationAction.Right)]
    [InlineData(-30000, 0, ConsoleNavigationAction.Left)]
    [InlineData(0, 30000, ConsoleNavigationAction.Up)]
    [InlineData(0, -30000, ConsoleNavigationAction.Down)]
    public void LeftStickFiresDirection(int x, int y, ConsoleNavigationAction expected)
    {
        var t = Primed();
        Assert.Equal(new[] { expected }, Actions(t.Feed(R(lx: (short)x, ly: (short)y), 16, false)));
    }

    [Fact]
    public void StickInsideDeadZoneIsSilent()
    {
        var t = Primed();
        Assert.Empty(t.Feed(R(lx: 15000, ly: -15999, rx: 20000, ry: 15999), 16, false));
    }

    [Fact]
    public void DiagonalStickPicksTheDominantAxis()
    {
        var t = Primed();
        Assert.Equal(new[] { ConsoleNavigationAction.Right }, Actions(t.Feed(R(lx: 30000, ly: 20000), 16, false)));
    }

    [Fact]
    public void HeldDirectionRepeatsAfter400ThenEvery110()
    {
        var t = Primed();
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 1000, false)));
        Assert.Empty(t.Feed(R(Xbox360Report.DpadDown), 1399, false));
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 1400, false)));
        Assert.Empty(t.Feed(R(Xbox360Report.DpadDown), 1509, false));
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 1510, false)));
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 1620, false)));
    }

    [Fact]
    public void StalledTickDoesNotBurst()
    {
        var t = Primed();
        t.Feed(R(Xbox360Report.DpadDown), 0, false);
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 2000, false)));
        Assert.Empty(t.Feed(R(Xbox360Report.DpadDown), 2050, false));
    }

    [Fact]
    public void ADirectionHeldLongerThanTheCapStopsRepeatingUntilReleased()
    {
        var t = Primed();
        int events = 0;
        for (long now = 0; now <= 10_000; now += 16)
            events += t.Feed(R(Xbox360Report.DpadUp), now, false).Count;
        // About 3 s of repeats (400 ms, then every 110 ms), never the ~90 a stuck input would otherwise produce.
        Assert.InRange(events, 1, 30);
        t.Feed(R(), 10_100, false);
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadUp), 10_200, false)));   // released and pressed again: works at once
    }

    [Fact]
    public void ReleaseThenPressFiresImmediatelyAgain()
    {
        var t = Primed();
        t.Feed(R(Xbox360Report.DpadUp), 16, false);
        t.Feed(R(), 32, false);
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadUp), 48, false)));
    }

    [Fact]
    public void ChangingDirectionFiresAtOnceAndRestartsTheDelay()
    {
        var t = Primed();
        t.Feed(R(Xbox360Report.DpadUp), 0, false);
        Assert.Equal(new[] { ConsoleNavigationAction.Down }, Actions(t.Feed(R(Xbox360Report.DpadDown), 100, false)));
        Assert.Empty(t.Feed(R(Xbox360Report.DpadDown), 450, false));
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadDown), 500, false)));
    }

    [Fact]
    public void SimultaneousDpadFavoursVerticalAndNeverEmitsTwoMoves()
    {
        var t = Primed();
        Assert.Equal(new[] { ConsoleNavigationAction.Up },
            Actions(t.Feed(R((ushort)(Xbox360Report.DpadUp | Xbox360Report.DpadLeft)), 16, false)));
    }

    [Fact]
    public void SimultaneousButtonsEachFireOnce()
    {
        var t = Primed();
        ushort mask = (ushort)(Xbox360Report.A | Xbox360Report.RightShoulder | Xbox360Report.Start | Xbox360Report.B);
        var e = t.Feed(R(mask), 16, false);
        Assert.Single(e, x => x.IsAccept);
        Assert.Equal(new[] { ConsoleNavigationAction.Exit, ConsoleNavigationAction.NextPage, ConsoleNavigationAction.FocusSearch },
            Actions(e));
        Assert.Empty(t.Feed(R(mask), 32, false));
    }

    [Fact]
    public void ButtonMappings()
    {
        var t = Primed();
        Assert.Single(t.Feed(R(Xbox360Report.A), 16, false), x => x.IsAccept);
        t.Feed(R(), 32, false);
        Assert.Equal(new[] { ConsoleNavigationAction.PreviousPage }, Actions(t.Feed(R(Xbox360Report.LeftShoulder), 48, false)));
        t.Feed(R(), 64, false);
        Assert.Equal(new[] { ConsoleNavigationAction.SwitchWorkspace }, Actions(t.Feed(R(Xbox360Report.Back), 80, false)));
    }

    [Fact]
    public void TriggersNeverSwitchWorkspace()
    {
        var t = Primed();
        Assert.Empty(t.Feed(R(lt: 255), 16, false));
        Assert.Empty(t.Feed(R(lt: 255), 32, false));
        t.Feed(R(), 48, false);
        Assert.Empty(t.Feed(R(rt: 200), 64, false));
    }

    [Fact]
    public void RightStickScrollsAndRepeats()
    {
        var t = Primed();
        Assert.Equal(new[] { ConsoleNavigationAction.ScrollUp }, Actions(t.Feed(R(ry: 30000), 0, false)));
        Assert.Empty(t.Feed(R(ry: 30000), 399, false));
        Assert.Equal(new[] { ConsoleNavigationAction.ScrollUp }, Actions(t.Feed(R(ry: 30000), 400, false)));
        Assert.Equal(new[] { ConsoleNavigationAction.ScrollDown }, Actions(t.Feed(R(ry: -30000), 410, false)));
    }

    [Fact]
    public void BusyDropsExitPagingScrollSearchAndSwitchButKeepsAcceptAndMoves()
    {
        var t = Primed();
        ushort all = (ushort)(Xbox360Report.A | Xbox360Report.B | Xbox360Report.LeftShoulder | Xbox360Report.RightShoulder |
            Xbox360Report.Start | Xbox360Report.Back | Xbox360Report.DpadRight);
        var e = t.Feed(R(all, ry: 30000, lt: 255), 16, true);
        Assert.Single(e, x => x.IsAccept);
        Assert.Equal(new[] { ConsoleNavigationAction.Right }, Actions(e));
    }

    [Fact]
    public void PressWhileBusyIsConsumedNotReplayedWhenBusyEnds()
    {
        var t = Primed();
        Assert.Empty(Actions(t.Feed(R(Xbox360Report.B), 16, true)));
        Assert.Empty(t.Feed(R(Xbox360Report.B), 32, false));
        t.Feed(R(), 48, false);
        Assert.Equal(new[] { ConsoleNavigationAction.Exit }, Actions(t.Feed(R(Xbox360Report.B), 64, false)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Directions_held_at_a_fresh_baseline_never_auto_repeat_even_near_boot(bool rightStick)
    {
        var translator = new RawPadEdgeTranslator();
        var held = rightStick ? R(ry: 30000) : R(Xbox360Report.DpadDown);
        var expected = rightStick ? ConsoleNavigationAction.ScrollUp : ConsoleNavigationAction.Down;

        Assert.Empty(translator.Feed(held, 0, false));
        Assert.Empty(translator.Feed(held, 400, false));
        Assert.Empty(translator.Feed(held, 1000, false));
        Assert.Empty(translator.Feed(held, 4000, false));
        Assert.Empty(translator.Feed(R(), 4016, false));
        Assert.Equal(expected, Assert.Single(translator.Feed(held, 4032, false)).Action);
        Assert.Equal(expected, Assert.Single(translator.Feed(held, 4432, false)).Action);
    }

    [Fact]
    public void ResetModelsDisconnectAndHeldButtonsDoNotFireOnReconnect()
    {
        var t = Primed();
        t.Feed(R(Xbox360Report.DpadUp), 16, false);
        t.Reset();
        ushort held = (ushort)(Xbox360Report.DpadUp | Xbox360Report.A);
        Assert.Empty(t.Feed(R(held), 5000, false));
        Assert.Empty(t.Feed(R(held), 5100, false));
        t.Feed(R(), 5200, false);
        Assert.Single(Actions(t.Feed(R(Xbox360Report.DpadUp), 5216, false)));
    }
}
