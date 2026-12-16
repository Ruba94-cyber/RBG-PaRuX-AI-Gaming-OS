using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherSurfaceTests
{
    [Theory]
    [InlineData(410, false, 314, 1)]
    [InlineData(535, false, 439, 1)]
    [InlineData(536, false, 440, 2)]
    [InlineData(900, false, 520, 2)]
    [InlineData(655, true, 559, 1)]
    [InlineData(656, true, 560, 2)]
    [InlineData(1600, true, 640, 2)]
    public void Launcher_tiles_fit_the_measured_window_width_in_DIPs(double window, bool large, double available, int columns)
    {
        Assert.Equal(available, PlayniteLauncherLayoutPolicy.ContentWidth(window, large));
        Assert.Equal(columns, PlayniteLauncherLayoutPolicy.TileColumns(available, large));
    }

    [Fact]
    public void An_unavailable_launching_width_does_not_force_a_wide_grid()
    {
        Assert.True(double.IsNaN(PlayniteLauncherLayoutPolicy.ContentWidth(double.PositiveInfinity, true)));
        Assert.True(double.IsNaN(PlayniteLauncherLayoutPolicy.ContentWidth(0, false)));
        Assert.Equal(1, PlayniteLauncherLayoutPolicy.TileColumns(double.NaN, false));
        Assert.Equal(1, PlayniteLauncherLayoutPolicy.TileColumns(double.PositiveInfinity, true));
    }

    [Fact]
    public void Launcher_reflows_existing_tiles_without_replacing_focus_or_invoking_an_action()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "PlayniteLauncherSurface.cs"));
        Assert.DoesNotContain("_root.MinWidth = large ?", view);
        Assert.Contains("Button[] tiles = [_console, _desktop, _streaming, _settingsButton];", view);
        Assert.Contains("grid.SizeChanged += (_, e) => Reflow(e.NewSize.Width)", view);
        int start = view.IndexOf("void Reflow(double width)", StringComparison.Ordinal);
        int end = view.IndexOf("Reflow(double.NaN);", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string reflow = view[start..end];
        Assert.Contains("if (columns == currentColumns) return;", reflow);
        Assert.Contains("Grid.SetRow(tiles[i], i / columns)", reflow);
        Assert.Contains("Grid.SetColumn(tiles[i], i % columns)", reflow);
        Assert.DoesNotContain(".Focus(", reflow);
        Assert.DoesNotContain("grid.Children.", reflow);
        Assert.DoesNotContain("LaunchAsync", reflow);

        string host = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "MainWindow.PlayniteLauncher.cs"));
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", host);
        Assert.Contains("surface.SetWindowWidth(RootGrid.ActualWidth);", host);
        Assert.Contains("RootGrid.SizeChanged += ResizeLauncher;", host);
        Assert.Contains("RootGrid.SizeChanged -= ResizeLauncher;", host);
        Assert.DoesNotContain("RasterizationScale", host);
    }

    [Fact]
    public void Launcher_opens_controller_settings_only_after_an_explicit_owned_close()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string launcher = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.PlayniteLauncher.cs"));
        Assert.Contains("if (!_disposed && _page == Page.Settings) _openControllerSettings();", view);
        int request = launcher.IndexOf("void RequestControllerSettings()", StringComparison.Ordinal);
        Assert.True(request >= 0);
        string action = launcher[request..launcher.IndexOf("surface = new PlayniteLauncherSurface(", request, StringComparison.Ordinal)];
        Assert.Contains("ReferenceEquals(_plSurface, surface)", action);
        Assert.Contains("ReferenceEquals(_plDialog, dialog)", action);
        Assert.Contains("Volatile.Read(ref _playniteLauncherClosing) != 0", action);
        Assert.Contains("CorporateMode.IsActive || !CanChangePlayniteForeground()", action);
        Assert.Contains("dialog.Hide()", action);
        Assert.Contains("if (!openControllerSettings && args.Result == ContentDialogResult.None && surface.TryBack())", launcher);
        int cleanup = launcher.IndexOf("CleanupPlayniteLauncherSurface(surface, clearOwner: true);", request, StringComparison.Ordinal);
        int navigation = launcher.IndexOf("ShowPadControllerSettings();", request, StringComparison.Ordinal);
        Assert.True(navigation > cleanup && cleanup > request);
        string handoff = launcher[cleanup..navigation];
        Assert.Contains("dialogCompleted && openControllerSettings", handoff);
        Assert.Contains("_pendingLauncherAction is null", handoff);
        Assert.Contains("!CorporateMode.IsActive && CanChangePlayniteForeground()", handoff);
    }

    [Fact]
    public void Launcher_status_labels_and_values_wrap_within_the_dialog_without_renaming_accessible_rows()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string row = view[view.IndexOf("private void Row(", StringComparison.Ordinal)
            ..view.IndexOf("private void Render()", StringComparison.Ordinal)];

        Assert.Contains("var row = new Grid", row);
        Assert.Contains("Width = GridLength.Auto", row);
        Assert.Contains("Width = new GridLength(2, GridUnitType.Star)", row);
        Assert.Contains("Width = new GridLength(3, GridUnitType.Star)", row);
        Assert.Contains("Grid.SetColumn(labelText, 1)", row);
        Assert.Contains("Grid.SetColumn(valueText, 2)", row);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(row, "TextWrapping = TextWrapping.Wrap").Count);
        Assert.DoesNotContain("MinWidth", row);
        Assert.DoesNotContain("MaxLines", row);
        Assert.Contains("SetAutomationId(row, Id + \"_Row_\" + key)", row);
        Assert.Contains("SetName(row, label + \": \" + value)", row);
        Assert.Contains("_rows.Children.Add(row)", row);
    }

    [Fact]
    public void Launcher_switch_arms_return_only_from_its_exact_owned_switch_receipt()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteLauncherSurface.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string method = view[view.IndexOf("private async Task SwitchAsync()", StringComparison.Ordinal)
            ..view.IndexOf("private async Task StreamingAsync(", StringComparison.Ordinal)];
        Assert.Contains("PlayniteLauncherAvailability.ConfirmSwitchReturn(current, result.Value)", method);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch)", method);
        Assert.Contains("if (!IsCurrent()) return;", method);
        Assert.Contains("The switch was not confirmed.", method);
        Assert.DoesNotContain("BeginPlayniteReturnWatch(beforeCounter)", method);
    }

    private static string[] Cmd(params string[] args) => new[] { @"C:\PaRuX\PaRuX.exe" }.Concat(args).ToArray();

    [Theory]
    [InlineData("--playnite-console", PlayniteLauncherAction.Console)]
    [InlineData("--PLAYNITE-DESKTOP", PlayniteLauncherAction.Desktop)]
    [InlineData("--streaming", PlayniteLauncherAction.Streaming)]
    [InlineData("--playnite-settings", PlayniteLauncherAction.Settings)]
    [InlineData("--playnite-launcher", PlayniteLauncherAction.Open)]
    [InlineData("--play", PlayniteLauncherAction.None)]          // the game shortcut argument is not a launcher argument
    [InlineData("--exit", PlayniteLauncherAction.None)]
    [InlineData("--playnite-console-x", PlayniteLauncherAction.None)]
    public void Arguments_are_read_case_insensitively_and_exactly(string arg, PlayniteLauncherAction expected) =>
        Assert.Equal(expected, PlayniteLauncherArguments.Parse(Cmd(arg)).Action);

    [Fact]
    public void The_executable_itself_is_never_an_argument_and_null_is_safe()
    {
        Assert.Equal(PlayniteLauncherAction.None, PlayniteLauncherArguments.Parse(new[] { "--playnite-console" }).Action);
        Assert.Equal(PlayniteLauncherAction.None, PlayniteLauncherArguments.Parse(null).Action);
    }

    [Fact]
    public void Several_arguments_resolve_in_the_owners_order_settings_streaming_console_desktop()
    {
        Assert.Equal(PlayniteLauncherAction.Settings, PlayniteLauncherArguments.Parse(Cmd("--playnite-console", "--streaming", "--playnite-settings")).Action);
        Assert.Equal(PlayniteLauncherAction.Streaming, PlayniteLauncherArguments.Parse(Cmd("--playnite-desktop", "--streaming")).Action);
        Assert.Equal(PlayniteLauncherAction.Console, PlayniteLauncherArguments.Parse(Cmd("--playnite-desktop", "--playnite-console")).Action);
        Assert.True(PlayniteLauncherArguments.Parse(Cmd("--playnite-gamepad", "--playnite-desktop")).Gamepad);
        Assert.False(PlayniteLauncherArguments.Parse(Cmd("--playnite-desktop")).Gamepad);
    }

    [Theory]
    [InlineData(PlayniteLauncherAction.Console)]
    [InlineData(PlayniteLauncherAction.Desktop)]
    [InlineData(PlayniteLauncherAction.Streaming)]
    [InlineData(PlayniteLauncherAction.Settings)]
    [InlineData(PlayniteLauncherAction.Open)]
    public void Arguments_for_an_action_round_trip(PlayniteLauncherAction action) =>
        Assert.Equal(action, PlayniteLauncherArguments.Parse(Cmd(PlayniteLauncherArguments.ArgumentsFor(action))).Action);

    [Theory]
    [InlineData(false, false, PlayniteLauncherAction.None)]
    [InlineData(true, false, PlayniteLauncherAction.Settings)]
    [InlineData(false, true, PlayniteLauncherAction.Streaming)]
    [InlineData(true, true, PlayniteLauncherAction.Settings)]   // a stray Shift never starts streaming when Ctrl is held
    public void Held_modifiers_choose_the_mode_when_no_argument_was_given(bool ctrl, bool shift, PlayniteLauncherAction expected) =>
        Assert.Equal(expected, PlayniteLauncherModeResolver.Resolve(PlayniteLauncherRequest.Nothing, ctrl, shift).Action);

    [Fact]
    public void An_explicit_argument_beats_held_modifiers()
    {
        var request = new PlayniteLauncherRequest(PlayniteLauncherAction.Console, false);
        Assert.Equal(PlayniteLauncherAction.Console, PlayniteLauncherModeResolver.Resolve(request, true, true).Action);
        Assert.Equal(PlayniteLauncherAction.None, PlayniteLauncherModeResolver.Resolve(null, false, false).Action);
    }

    [Fact]
    public void Modifier_sampling_returns_an_early_key_at_once_and_never_sleeps()
    {
        int sleeps = 0;
        var result = PlayniteLauncherModeResolver.Sample((false, true), () => (false, false), _ => sleeps++, () => DateTime.UtcNow,
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        Assert.True(result.Shift);
        Assert.Equal(0, sleeps);
    }

    [Fact]
    public void Modifier_sampling_catches_a_key_that_arrives_inside_the_grace_window_and_is_bounded_otherwise()
    {
        DateTime clock = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        int reads = 0;
        var late = PlayniteLauncherModeResolver.Sample((false, false), () => (false, ++reads >= 4), d => clock += d, () => clock,
            TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(20));
        Assert.True(late.Shift);

        clock = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        int sleeps = 0;
        var none = PlayniteLauncherModeResolver.Sample((false, false), () => (false, false), d => { clock += d; sleeps++; }, () => clock,
            TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(20));
        Assert.Equal((false, false), none);
        Assert.InRange(sleeps, 1, 100);   // stops at the deadline, never loops forever
    }

    [Theory]
    [InlineData(0, true, true, 0, ConsoleProbeStep.Present)]
    [InlineData(0, true, false, 1, ConsoleProbeStep.RetryAfterDelay)]   // absent once: confirm again
    [InlineData(1, true, false, 2, ConsoleProbeStep.Absent)]             // absent twice: decided
    [InlineData(0, false, false, 0, ConsoleProbeStep.RetryAfterDelay)]   // Core not answering yet
    [InlineData(6, false, false, 0, ConsoleProbeStep.GiveUp)]            // budget used up: the owner's fallback applies
    public void The_tv_probe_is_bounded_and_confirms_absence(int index, bool readable, bool present, int absentSeen, ConsoleProbeStep expected) =>
        Assert.Equal(expected, ConsoleStartupProbePolicy.Next(index, ConsoleStartupProbePolicy.DefaultMaxProbes, readable, present, absentSeen, ConsoleStartupProbePolicy.DefaultAbsentConfirmations));

    [Fact]
    public void A_giving_up_probe_means_the_fallback_not_console()
    {
        Assert.Equal(ConsoleProbeStep.GiveUp, ConsoleStartupProbePolicy.Next(6, 7, false, false, 0, 2));
        Assert.Equal(ConsoleStartupDecision.Minimize, ConsoleStartupPolicy.Decide(true, "tv-1", tvPresent: false, ConsoleStartupPolicy.FallbackMinimized));
        Assert.Equal(ConsoleStartupDecision.Normal, ConsoleStartupPolicy.Decide(true, "tv-1", tvPresent: false, "normal"));
    }

    // ---- single-instance request forwarding ------------------------------------------------------------------------------
    private static string TempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-plr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void A_request_is_queued_drained_once_and_the_latest_wins()
    {
        string root = TempRoot();
        try
        {
            Assert.True(PlayniteLauncherRequestChannel.TryEnqueue(root, PlayniteLauncherAction.Console));
            Assert.True(PlayniteLauncherRequestChannel.TryEnqueue(root, PlayniteLauncherAction.Settings));
            Assert.False(PlayniteLauncherRequestChannel.TryEnqueue(root, PlayniteLauncherAction.None));
            var drained = PlayniteLauncherRequestChannel.Drain(root);
            Assert.Equal(new[] { PlayniteLauncherAction.Console, PlayniteLauncherAction.Settings }, drained);
            Assert.Equal(PlayniteLauncherAction.Settings, PlayniteLauncherRequestChannel.PickWinner(drained));
            Assert.Empty(PlayniteLauncherRequestChannel.Drain(root));   // taken: never replayed
            Assert.Equal(PlayniteLauncherAction.None, PlayniteLauncherRequestChannel.PickWinner(Array.Empty<PlayniteLauncherAction>()));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Stale_planted_and_oversized_requests_are_dropped()
    {
        string root = TempRoot();
        try
        {
            string dir = PlayniteLauncherRequestChannel.QueueDirectoryFor(root);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "1-a.plr"), "console");
            File.WriteAllText(Path.Combine(dir, "2-b.plr"), "calc.exe");           // not an action name
            File.WriteAllText(Path.Combine(dir, "3-c.plr"), "2");                  // numeric enum value is refused
            File.WriteAllText(Path.Combine(dir, "4-d.plr"), new string('x', 500)); // oversized
            Assert.Empty(PlayniteLauncherRequestChannel.Drain(root, DateTime.UtcNow.AddMinutes(10)));   // all stale
            File.WriteAllText(Path.Combine(dir, "1-a.plr"), "console");
            File.WriteAllText(Path.Combine(dir, "2-b.plr"), "calc.exe");
            File.WriteAllText(Path.Combine(dir, "3-c.plr"), "2");
            Assert.Equal(new[] { PlayniteLauncherAction.Console }, PlayniteLauncherRequestChannel.Drain(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_queue_is_bounded()
    {
        string root = TempRoot();
        try
        {
            for (int i = 0; i < PlayniteLauncherRequestChannel.MaxQueuedRequests; i++)
                Assert.True(PlayniteLauncherRequestChannel.TryEnqueue(root, PlayniteLauncherAction.Open));
            Assert.False(PlayniteLauncherRequestChannel.TryEnqueue(root, PlayniteLauncherAction.Open));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_launcher_event_never_collides_with_the_game_or_exit_events()
    {
        string root = TempRoot();
        try
        {
            string launcher = PlayniteLauncherRequestChannel.EventNameFor(root);
            Assert.NotEqual(GameLaunchRequestChannel.EventNameFor(root), launcher);
            Assert.NotEqual(AppExitSignal.NameFor(root), launcher);
            Assert.StartsWith("Local\\", launcher);
        }
        finally { Directory.Delete(root, true); }
    }

    // ---- shortcut planning (nothing touches the real desktop) -------------------------------------------------------------
    private const string Exe = @"C:\Apps\PaRuX\PaRuX.exe";
    private const string Folder = @"C:\Fake\Desktop";

    private static ShortcutTarget Target(string exe, string args) => new(exe, args, @"C:\Apps\PaRuX", "", exe, 0);

    [Fact]
    public void A_plan_proposes_one_new_file_per_chosen_action_and_writes_nothing()
    {
        var plan = PlayniteLauncherShortcuts.PlanCreate(Folder, Exe, PlayniteLauncherShortcuts.AllActions, _ => false, _ => null);
        Assert.Equal(4, plan.Count);
        Assert.All(plan, p => Assert.Equal(PlannedShortcutState.Create, p.State));
        Assert.Contains(plan, p => p.Arguments == "--playnite-console" && p.Path == Path.Combine(Folder, "Playnite Console (PaRuX).lnk"));
        Assert.Contains(plan, p => p.Arguments == "--streaming");
        Assert.Single(PlayniteLauncherShortcuts.PlanCreate(Folder, Exe, new[] { PlayniteLauncherAction.Settings, PlayniteLauncherAction.Settings }, _ => false, _ => null));
        Assert.Empty(PlayniteLauncherShortcuts.PlanCreate(Folder, Exe, new[] { PlayniteLauncherAction.None, PlayniteLauncherAction.Open }, _ => false, _ => null));
    }

    [Fact]
    public void An_identical_shortcut_is_left_alone_and_a_different_file_is_never_overwritten()
    {
        string console = Path.Combine(Folder, "Playnite Console (PaRuX).lnk");
        string desktop = Path.Combine(Folder, "Playnite Desktop (PaRuX).lnk");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { console, desktop };
        ShortcutTarget? Read(string p) =>
            p == console ? Target(Exe, "--playnite-console")                   // identical: ours
            : p == desktop ? Target(@"D:\Other\Thing.exe", "")                   // the user's own file with our name
            : null;
        var plan = PlayniteLauncherShortcuts.PlanCreate(Folder, Exe,
            new[] { PlayniteLauncherAction.Console, PlayniteLauncherAction.Desktop }, existing.Contains, Read);
        Assert.Equal(PlannedShortcutState.AlreadyExists, plan[0].State);
        Assert.Equal(console, plan[0].Path);
        Assert.Equal(PlannedShortcutState.Create, plan[1].State);
        Assert.Equal(Path.Combine(Folder, "Playnite Desktop (PaRuX 2).lnk"), plan[1].Path);   // next free name, original untouched
        Assert.DoesNotContain(plan, p => p.State == PlannedShortcutState.Create && p.Path == desktop);
    }

    [Fact]
    public void Removal_proposes_only_shortcuts_that_point_at_this_PaRuX_with_one_of_our_arguments()
    {
        var files = new Dictionary<string, ShortcutTarget?>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(Folder, "a.lnk")] = Target(Exe, "--playnite-desktop"),
            [Path.Combine(Folder, "b.lnk")] = Target(Exe, ""),                          // the user's plain PaRuX shortcut: kept
            [Path.Combine(Folder, "c.lnk")] = Target(Exe, "--play abc"),                // a game shortcut: kept
            [Path.Combine(Folder, "d.lnk")] = Target(@"D:\Other\PaRuX.exe", "--streaming"), // another copy: kept
            [Path.Combine(Folder, "e.lnk")] = null,                                     // unreadable: kept
            [Path.Combine(Folder, "f.lnk")] = Target(Exe, "--streaming"),
        };
        var toRemove = PlayniteLauncherShortcuts.PlanRemove(Folder, Exe, _ => files.Keys, p => files[p]);
        Assert.Equal(new[] { Path.Combine(Folder, "a.lnk"), Path.Combine(Folder, "f.lnk") }, toRemove);
        Assert.Empty(PlayniteLauncherShortcuts.PlanRemove("", Exe, _ => files.Keys, p => files[p]));
    }
    [Theory]
    [InlineData("unchanged", true, 1)]
    [InlineData("changed-target", false, 1)]
    [InlineData("changed-hash", false, 1)]
    [InlineData("changed-details", false, 1)]
    [InlineData("deleted", false, 1)]
    [InlineData("desktop-moved", false, 0)]
    [InlineData("different-installation", false, 0)]
    public void Removal_reobserves_only_the_same_reviewed_desktop_shortcut(
        string scenario, bool allowed, int reads)
    {
        string folder = Path.Combine(Path.GetTempPath(), "fixture-desktop");
        string exe = Path.Combine(Path.GetTempPath(), "fixture-app", "PaRuX.exe");
        string path = Path.Combine(folder, "launcher.lnk");
        var observed = new PlayniteShortcutObservation(Target(exe, "--streaming"), new string('A', 64));
        var plan = PlayniteLauncherShortcuts.ReviewRemoval(folder, exe, _ => [path], _ => observed)!;
        var entry = Assert.Single(plan.Entries);
        int actualReads = 0;
        var now = scenario switch
        {
            "changed-target" => observed with { Target = observed.Target with { TargetPath = exe + ".other" } },
            "changed-details" => observed with { Target = observed.Target with { Description = "new description" } },
            "changed-hash" => observed with { Sha256 = new string('B', 64) },
            "deleted" => null,
            _ => observed
        };
        bool matches = PlayniteLauncherShortcuts.MatchesReviewedRemoval(plan, entry,
            scenario == "desktop-moved" ? folder + "-other" : folder,
            scenario == "different-installation" ? exe + ".other" : exe,
            current => { Assert.Equal(path, current); actualReads++; return now; });
        Assert.Equal(allowed, matches);
        Assert.Equal(reads, actualReads);
    }

    [Fact]
    public void Removal_review_never_observes_an_unrelated_path_or_resurrects_duplicate_aliases()
    {
        string folder = Path.Combine(Path.GetTempPath(), "fixture-desktop");
        string exe = Path.Combine(Path.GetTempPath(), "fixture-app", "PaRuX.exe");
        string child = Path.Combine(folder, "launcher.lnk");
        int reads = 0;
        var plan = PlayniteLauncherShortcuts.ReviewRemoval(folder, exe,
            _ => [Path.Combine(folder + "-other", "launcher.lnk"), Path.Combine(folder, "nested", "launcher.lnk"),
                Path.Combine(folder, "launcher.txt"), "relative.lnk", child, child.ToUpperInvariant(), child],
            path => { Assert.Equal(child, path); reads++; return new(Target(exe, "--streaming"), new string('A', 64)); });
        Assert.NotNull(plan);
        Assert.Equal(child, Assert.Single(plan.Entries).Path);
        Assert.Equal(1, reads);
    }
}
