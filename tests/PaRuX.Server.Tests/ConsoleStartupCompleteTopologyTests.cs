using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleStartupCompleteTopologyTests
{
    private static readonly GamingDisplayModeDto Pc = new(@"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 60)
        { StableId = "AAA0001-aaaaaaaaaaaa" };
    private static readonly GamingDisplayModeDto Tv = new(@"\\.\DISPLAY2", false, 1920, 0, 3840, 2160, 60)
        { StableId = "BBB0002-bbbbbbbbbbbb" };
    private static GamingDisplaySnapshotDto Snapshot(bool partial, params GamingDisplayModeDto[] displays) =>
        new(true, "synthetic", displays) { InventoryIncomplete = partial };

    [Fact]
    public async Task Startup_presence_and_absence_cannot_be_reused_after_an_owner_changes_the_selected_tv()
    {
        var selection = new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true };
        var old = new ConsoleTvEntry { StableId = "DDD0004-dddddddddddd", Selected = false };
        ConsoleTvEntry[] selected = [selection, old];
        Task<ConsoleStartupTvProbe.Result> Run(params GamingDisplaySnapshotDto[] samples) =>
            ConsoleStartupTvProbe.RunAsync(new Provider(samples), () => selected,
                ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 2);
        var present = await Run(Snapshot(false, Pc, Tv));
        var absent = await Run(Snapshot(false, Pc), Snapshot(false, Pc));
        Assert.True(present.TvPresent);
        Assert.True(absent.TvAbsenceConfirmed);

        bool PathStillOwnsStartup(ConsoleStartupTvProbe.Result review, bool requiresPresence) =>
            // The startup toggle stays enabled in both scenarios; only the owner's
            // selection changes between the initial review and pending handoff.
            ConsoleStartupPolicy.PreferenceStillEnabled(false, false, true)
            && (requiresPresence ? review.MatchesProjectedTvStartup(selected, Tv.DisplayId) : review.MatchesTvSelection(selected));

        Assert.True(PathStillOwnsStartup(present, requiresPresence: true));
        Assert.True(PathStillOwnsStartup(absent, requiresPresence: false));
        Assert.False(PathStillOwnsStartup(absent, requiresPresence: true));
        selection.Name = "A renamed TV";
        selection.LastDisplayId = "different-alias";
        old.Name = "Unrelated changed history";
        selected = [old, selection];
        Assert.True(PathStillOwnsStartup(present, requiresPresence: true));

        selection.Selected = false;
        old.Selected = true;
        Assert.False(PathStillOwnsStartup(present, requiresPresence: true));
        Assert.False(PathStillOwnsStartup(absent, requiresPresence: false));
        selected = [];
        Assert.False(PathStillOwnsStartup(present, requiresPresence: true));
    }

    [Fact]
    public async Task Pending_same_model_fallback_is_retired_when_its_exact_replacement_becomes_remembered_unselected()
    {
        const string modelCode = "BBB0002";
        var selected = new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true, MonitorCode = modelCode };
        var replacement = Tv with { StableId = "BBB0002-dddddddddddd", MonitorCode = modelCode };
        var observation = Snapshot(false, Pc, replacement);
        var review = await ConsoleStartupTvProbe.RunAsync(new Provider(observation), () => [selected],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.True(review.TvPresent);

        var unrelated = new ConsoleTvEntry { StableId = Pc.StableId!, Name = "Unrelated remembered display" };
        Assert.True(review.MatchesProjectedTvStartup([selected, unrelated], replacement.DisplayId));
        Assert.False(review.MatchesProjectedTvStartup([selected, unrelated], Pc.DisplayId));
        Assert.False(review.MatchesProjectedTvStartup([selected, unrelated], null));
        // A remembered identity blocks this fallback even with no stored model code.
        var remembered = new ConsoleTvEntry { StableId = replacement.StableId!, Selected = false };
        Assert.True(review.MatchesTvSelection([selected, unrelated, remembered]));
        Assert.False(review.MatchesProjectedTvStartup([selected, unrelated, remembered], replacement.DisplayId));

        var exact = await ConsoleStartupTvProbe.RunAsync(new Provider(Snapshot(false, Pc, Tv)), () => [selected],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.True(exact.MatchesProjectedTvStartup([selected, unrelated, remembered], Tv.DisplayId));
        var afterRefresh = ConsoleTvRegistry.Sync([selected], exact.Snapshot, [], "old-alias", DateTime.UnixEpoch, migrateLegacy: false);
        Assert.Contains(afterRefresh.Tvs, entry => entry.StableId == Pc.StableId && !entry.Selected);
        Assert.Equal(Tv.DisplayId, afterRefresh.TargetDisplayId);
        Assert.True(exact.MatchesProjectedTvStartup(afterRefresh.Tvs, afterRefresh.TargetDisplayId));

        var another = new ConsoleTvEntry { StableId = Pc.StableId!, Selected = true };
        var simultaneous = await ConsoleStartupTvProbe.RunAsync(new Provider(Snapshot(false, Pc, Tv)), () => [selected, another],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.True(simultaneous.MatchesProjectedTvStartup([selected, another], simultaneous.DisplayId!.ToLowerInvariant()));
        string unreviewedAlias = simultaneous.DisplayId == Tv.DisplayId ? Pc.DisplayId : Tv.DisplayId;
        Assert.False(simultaneous.MatchesProjectedTvStartup([selected, another], unreviewedAlias));
    }

    [Fact]
    public async Task Startup_review_pins_the_observed_hardware_and_refuses_a_weak_endpoint()
    {
        const string model = "BBB0002";
        var selected = new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true, MonitorCode = model };
        var replacement = Tv with { StableId = model + "-dddddddddddd", MonitorCode = model };
        var topology = Snapshot(false, Pc, replacement);
        var reviewed = await ConsoleStartupTvProbe.RunAsync(new Provider(topology), () => [selected],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        var witness = Assert.IsType<PlayniteConnectedTvLaunchRequest>(reviewed.ReviewedStartupTarget([selected], Tv.DisplayId));
        Assert.Equal(replacement.StableId, witness.StableDisplayId);
        Assert.True(PlayniteTvConnectionGate.Matches(topology, witness));
        Assert.False(PlayniteTvConnectionGate.Matches(Snapshot(false, Pc, Tv), witness));
        Assert.Null(reviewed.ReviewedStartupTarget([selected], Pc.DisplayId));
        var weak = replacement with { StableId = null };
        var weakReview = await ConsoleStartupTvProbe.RunAsync(new Provider(Snapshot(false, Pc, weak)), () => [selected],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.Null(weakReview.ReviewedStartupTarget([selected], Tv.DisplayId));
    }

    [Fact]
    public void Normal_and_logon_startup_carry_the_review_into_existing_preflight_and_fallback_checks()
    {
        string normal = Source("ConsoleStartup");
        string logon = Source("LogonStartup");
        string launcher = Source("PlayniteStartup");
        InOrder(normal, "ConsoleStartupTvProbe.RunAsync", "!probe.MatchesTvSelection(SettingsStore.Current.Data.ConsoleTvs)",
            "switch (ConsoleStartupPolicy.DecideFromTvProbe(current.ConsoleStartOnTvWhenPresent, probe, current.StartupWithoutTv))",
            "bool OwnsReviewedTvStartup()", "probe.ReviewedStartupTarget(SettingsStore.Current.Data.ConsoleTvs, PlayniteDisplayId()) == reviewedTv",
            "if (!OwnsReviewedTvStartup()) return;", "ownsStartupPreference: OwnsReviewedTvStartup, reviewedStartupTv: reviewedTv",
            "if (OwnsReviewedTvStartup() && TryMinimizeForPlayniteConsole())", "case ConsoleStartupDecision.Minimize:",
            "if (probe.MatchesTvSelection(SettingsStore.Current.Data.ConsoleTvs)");
        InOrder(logon, "tvReview = probe;", "}, tvReview);", "var (settings, probe, tvReview)", "ownsStartupPreference: explicitConsole ? null",
            "(!tvDependent || tvReview?.ReviewedStartupTarget", "reviewedStartupTv: reviewedTv",
            "tvReview is null || (ConsoleStartupPreferenceStillEnabled(alwaysConsole: false)",
            "&& tvReview.MatchesTvSelection(current.ConsoleTvs)",
            "LogonStartupPolicy.MayApplyDesktopMinimize(plan, current.StartupWithoutTv, currentTvReview)",
            "ownsStartupPreference: ownsStartupPreference, reviewedStartupTv: reviewedStartupTv");
        InOrder(launcher, "ownsStartupPreference?.Invoke() ?? true", "TryReadReviewedCoreIdentity() is not { } peer",
            "IsReviewedStartupTvStillPresentAsync(", "LaunchReviewedTvStartupAsync(", "IsReviewedStartupTvStillPresentAsync(",
            "GetStatusAsync(cancellationToken)",
            "if (!CanDispatchManual())", "ReadAsync(cancellationToken)", "if (!CanDispatchManual())",
            "if (automaticTv == null && !CanDispatchManual())", "LaunchAsync(PlayniteModes.Console, PlayniteDisplayId()",
            "LaunchForConnectedTvAsync(automaticTv",
            "if (automaticTv == null && !CanDispatchManual())", "ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff");
    }

    private static string Source(string partialName)
    {
        string relative = "src/PaRuX.App/MainWindow." + partialName + ".cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int found = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing or out of order: " + snippet);
            position = found + snippet.Length;
        }
    }

    [Fact]
    public async Task Partial_absences_do_not_trigger_fallback_before_the_chosen_tv_wakes()
    {
        var complete = Snapshot(false, Pc, Tv);
        var provider = new Provider(Snapshot(true, Pc), Snapshot(true, Pc), complete);
        var result = await Probe(provider);
        Assert.True(result.TvPresent);
        Assert.Equal(Tv.DisplayId, result.DisplayId);
        Assert.Same(complete, result.Snapshot);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Interrupted_absences_are_not_consecutive()
    {
        var provider = new Provider(Snapshot(false, Pc), null, Snapshot(false, Pc), Snapshot(false, Pc, Tv));
        Assert.True((await Probe(provider)).TvPresent);
        Assert.Equal(4, provider.Calls);
    }

    [Fact]
    public async Task Partial_presence_cannot_enter_console_or_replace_the_last_complete_inventory()
    {
        var complete = Snapshot(false, Pc);
        var provider = new Provider(complete, Snapshot(true, Pc, Tv), Snapshot(true, Pc, Tv));
        var result = await Probe(provider, 3);
        Assert.False(result.TvPresent);
        Assert.Null(result.DisplayId);
        Assert.Same(complete, result.Snapshot);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Two_complete_absences_still_choose_the_existing_fallback()
    {
        var complete = Snapshot(false, Pc);
        var provider = new Provider(complete, complete, Snapshot(false, Pc, Tv));
        var result = await Probe(provider);
        Assert.False(result.TvPresent);
        Assert.Same(complete, result.Snapshot);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task An_exact_tv_in_complete_inventory_still_enters_console_immediately()
    {
        var complete = Snapshot(false, Pc, Tv);
        var provider = new Provider(complete);
        var result = await Probe(provider);
        Assert.True(result.TvPresent);
        Assert.Equal(Tv.DisplayId, result.DisplayId);
        Assert.Same(complete, result.Snapshot);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Without_any_selected_tv_the_startup_probe_never_reads_topology()
    {
        var provider = new Provider(Snapshot(false, Pc, Tv));
        var result = await ConsoleStartupTvProbe.RunAsync(provider, () => [],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.False(result.HasSelection);
        Assert.False(result.TvPresent);
        Assert.Null(result.Snapshot);
        Assert.Equal(0, provider.Calls);
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("stable-identity")]
    [InlineData("unreadable-endpoint")]
    public async Task An_ambiguous_complete_sample_cannot_start_or_reconfirm_absence(string defect)
    {
        var complete = Snapshot(false, Pc, Tv);
        var duplicate = Tv with { DisplayId = "other-output" };
        var ambiguous = defect switch
        {
            "endpoint" => Snapshot(false, Pc, Tv, Tv with { StableId = "CCC0003-cccccccccccc" }),
            "stable-identity" => Snapshot(false, Pc, Tv, duplicate),
            _ => Snapshot(false, Pc, Tv with { DisplayId = string.Empty })
        };
        var provider = new Provider(Snapshot(false, Pc), ambiguous, Snapshot(false, Pc), complete);
        var result = await Probe(provider);
        Assert.True(result.TvPresent);
        Assert.Equal(4, provider.Calls);
        Assert.Same(complete, result.Snapshot);
    }

    [Fact]
    public async Task Unknown_same_model_pair_does_not_replace_the_last_usable_snapshot_or_look_absent()
    {
        var gone = Snapshot(false, Pc);
        var first = Tv with { StableId = "BBB0002-cccccccccccc", MonitorCode = "BBB0002" };
        var second = first with { DisplayId = "other-output", StableId = "BBB0002-dddddddddddd" };
        var ambiguous = Snapshot(false, Pc, first, second);
        var provider = new Provider(gone, ambiguous, ambiguous);
        var result = await ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true, MonitorCode = first.MonitorCode }],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 3);
        Assert.False(result.TvPresent);
        Assert.Same(gone, result.Snapshot);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Distinct_selected_tvs_and_one_same_model_replacement_preserve_routing()
    {
        var other = Tv with { DisplayId = "other-output", StableId = "CCC0003-cccccccccccc" };
        var replacement = Tv with { StableId = "BBB0002-dddddddddddd", MonitorCode = "BBB0002" };
        var provider = new Provider(Snapshot(false, Pc, replacement, other));
        var result = await ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true,
                MonitorCode = replacement.MonitorCode, LastSeenUtc = DateTime.UnixEpoch.AddDays(1) },
                new ConsoleTvEntry { StableId = other.StableId!, Selected = true }],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        Assert.True(result.TvPresent);
        Assert.Equal(replacement.DisplayId, result.DisplayId);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Selection_replaced_between_reads_cannot_borrow_the_previous_absence_confirmation()
    {
        var gone = Snapshot(false, Pc);
        var replacement = Tv with { StableId = "CCC0003-cccccccccccc" };
        var present = Snapshot(false, Pc, replacement);
        var provider = new Provider(gone, gone, present);
        string selectedId = Tv.StableId!;
        var result = await ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = selectedId, Selected = true }],
            ConsoleTvSimulation.Mode.Off, (_, _) =>
            {
                selectedId = replacement.StableId!;
                return Task.CompletedTask;
            }, () => false);
        Assert.True(result.TvPresent);
        Assert.Same(present, result.Snapshot);
        Assert.Equal(3, provider.Calls);
    }

    [Fact]
    public async Task Old_in_flight_inventory_cannot_admit_the_new_selection()
    {
        var replacement = Tv with { StableId = "CCC0003-cccccccccccc" };
        var old = Snapshot(false, Pc, replacement);
        var current = Snapshot(false, Pc, replacement with { DisplayId = "new-output" });
        var provider = new PendingProvider(current);
        string selectedId = Tv.StableId!;
        var probe = ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = selectedId, Selected = true }],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);

        selectedId = replacement.StableId!;
        provider.First.SetResult(old);
        var result = await probe;
        Assert.True(result.TvPresent);
        Assert.Equal("new-output", result.DisplayId);
        Assert.Same(current, result.Snapshot);
        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task Clearing_selection_during_a_read_stops_probing_without_retaining_old_topology()
    {
        var stale = Snapshot(false, Pc, Tv);
        var provider = new PendingProvider(stale);
        ConsoleTvEntry[] selected = [new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true }];
        var probe = ConsoleStartupTvProbe.RunAsync(provider, () => selected,
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 2);
        selected = [];
        provider.First.SetResult(stale);
        var result = await probe;
        Assert.False(result.HasSelection);
        Assert.False(result.TvPresent);
        Assert.Null(result.Snapshot);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Case_alias_and_renamed_history_do_not_reset_the_same_selection()
    {
        var complete = Snapshot(false, Pc, Tv);
        var provider = new PendingProvider(complete);
        var selected = new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true };
        var probe = ConsoleStartupTvProbe.RunAsync(provider, () => [selected],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);
        selected.StableId = selected.StableId.ToUpperInvariant();
        selected.Name = "A renamed monitor";
        selected.LastSeenUtc = DateTime.UnixEpoch;
        provider.First.SetResult(complete);
        var result = await probe;
        Assert.True(result.TvPresent);
        Assert.Same(complete, result.Snapshot);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task Shutdown_during_an_uninterruptible_probe_cannot_publish_presence()
    {
        var complete = Snapshot(false, Pc, Tv);
        var provider = new PendingProvider(complete);
        bool stopping = false;
        var probe = ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true }],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => stopping);
        stopping = true;
        provider.First.SetResult(complete);
        var result = await probe;
        Assert.False(result.TvPresent);
        Assert.Null(result.Snapshot);
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("unavailable")]
    [InlineData("ambiguous")]
    public async Task Ordinary_startup_stays_visible_after_an_inconclusive_final_observation(string finalObservation)
    {
        var absent = Snapshot(false, Pc);
        var ambiguous = Snapshot(false, Pc, Tv, Tv with { StableId = "CCC0003-cccccccccccc" });
        var result = await Probe(new Provider(absent, finalObservation switch
        {
            "partial" => Snapshot(true, Pc),
            "ambiguous" => ambiguous,
            _ => null
        }), maxProbes: 2);

        Assert.True(result.HasSelection);
        Assert.False(result.TvPresent);
        Assert.False(result.TvAbsenceConfirmed);
        Assert.Equal(ConsoleStartupDecision.Normal,
            ConsoleStartupPolicy.DecideFromTvProbe(true, result, ConsoleStartupPolicy.FallbackMinimized));
    }

    [Fact]
    public async Task Ordinary_startup_still_honors_confirmed_absence_and_preserves_the_reviewed_connected_target()
    {
        var absent = Snapshot(false, Pc);
        var confirmed = await Probe(new Provider(absent, absent), maxProbes: 2);
        Assert.True(confirmed.TvAbsenceConfirmed);
        Assert.Equal(ConsoleStartupDecision.Minimize,
            ConsoleStartupPolicy.DecideFromTvProbe(true, confirmed, ConsoleStartupPolicy.FallbackMinimized));

        var present = await Probe(new Provider(Snapshot(false, Pc, Tv)));
        Assert.Equal(Tv.DisplayId, present.DisplayId);
        Assert.Equal(ConsoleStartupDecision.EnterConsole,
            ConsoleStartupPolicy.DecideFromTvProbe(true, present, ConsoleStartupPolicy.FallbackMinimized));
        Assert.Equal(ConsoleStartupDecision.Normal,
            ConsoleStartupPolicy.DecideFromTvProbe(false, present, ConsoleStartupPolicy.FallbackMinimized));
    }

    [Fact]
    public async Task Ordinary_startup_without_a_chosen_tv_still_honors_the_configured_fallback()
    {
        var provider = new Provider();
        var result = await ConsoleStartupTvProbe.RunAsync(provider, () => [],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false);

        Assert.False(result.HasSelection);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(ConsoleStartupDecision.Minimize,
            ConsoleStartupPolicy.DecideFromTvProbe(true, result, ConsoleStartupPolicy.FallbackMinimized));
        Assert.Equal(ConsoleStartupDecision.Normal,
            ConsoleStartupPolicy.DecideFromTvProbe(true, result, ConsoleStartupPolicy.FallbackNormal));
    }

    [Theory]
    [InlineData(true, "minimized", LogonWindow.Minimized)]
    [InlineData(false, "normal", LogonWindow.Normal)]
    [InlineData(false, "minimized", LogonWindow.Minimized)]
    public async Task Sign_in_describes_only_confirmed_absence_and_keeps_the_requested_fallback(
        bool confirmed, string fallback, LogonWindow expectedWindow)
    {
        var absent = Snapshot(false, Pc);
        var result = await Probe(new Provider(absent, confirmed ? absent : Snapshot(true, Pc)), maxProbes: 2);
        bool absenceEvidence = result.TvAbsenceConfirmed;
        // Use the production result and policy together; an incomplete final
        // read must not borrow an older snapshot as confirmation of absence.
        var observation = new LogonProbe(result.HasSelection, result.TvPresent, null, false)
            { TvAbsenceConfirmed = absenceEvidence };
        var plan = LogonStartupPolicy.Decide(new(true, false, false), new(PlayniteLauncherAction.None, "none"),
            new(false, true, fallback, null, 0, false, false, false), observation);
        Assert.Equal(confirmed, absenceEvidence);
        Assert.Equal(expectedWindow, plan.Window);
        Assert.Equal(confirmed ? "The chosen TV is not connected." : "Could not confirm whether the chosen TV is connected.",
            plan.Reason.En);
    }

    [Fact]
    public void Sign_in_preview_no_longer_promises_a_removed_native_console_fallback()
    {
        var plan = LogonStartupPolicy.Decide(new(true, false, false), new(PlayniteLauncherAction.None, "none"),
            new(true, false, "normal", null, 0, false, false, false), new(false, false, null, false));
        Assert.Contains("stays in its normal window", Assert.Single(plan.Steps, step => step.Code == "playnite").Text.En);
    }

    private sealed class PendingProvider(GamingDisplaySnapshotDto next) : IConsoleTopologyProvider
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<GamingDisplaySnapshotDto?> First { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<GamingDisplaySnapshotDto?> ReadAsync(CancellationToken ct) =>
            Calls++ == 0 ? First.Task : Task.FromResult<GamingDisplaySnapshotDto?>(next);
    }

    private static Task<ConsoleStartupTvProbe.Result> Probe(Provider provider, int maxProbes = 7) =>
        ConsoleStartupTvProbe.RunAsync(provider,
            () => [new ConsoleTvEntry { StableId = Tv.StableId!, Selected = true }],
            ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: maxProbes);

    private sealed class Provider(params GamingDisplaySnapshotDto?[] observations) : IConsoleTopologyProvider
    {
        public int Calls { get; private set; }

        public Task<GamingDisplaySnapshotDto?> ReadAsync(CancellationToken ct) =>
            Task.FromResult(observations[Calls++]);
    }
}
