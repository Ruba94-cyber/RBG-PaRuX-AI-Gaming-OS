using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleTvIncompleteSettingsTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    private static readonly GamingDisplayModeDto Pc = new(@"\\.\DISPLAY1", true, 0, 0, 1920, 1080, 60)
        { StableId = "AAA0001-aaaaaaaaaaaa", FriendlyName = "PC monitor" };
    private static readonly GamingDisplayModeDto Tv = new(@"\\.\DISPLAY2", false, 1920, 0, 3840, 2160, 60)
        { StableId = "BBB0002-bbbbbbbbbbbb", FriendlyName = "Living room TV" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Partial_inventory_cannot_finish_legacy_TV_migration(bool alreadyContainsTarget)
    {
        var settings = new AppSettings { ConsoleTargetDisplayId = Tv.DisplayId,
            ConsoleDisplays = [new(Tv.DisplayId, ConsoleDisplaySelectionPolicy.TvRole)] };
        GamingDisplaySnapshotDto incomplete = new(true, "synthetic", alreadyContainsTarget ? [Pc, Tv] : [Pc])
            { InventoryIncomplete = true };
        Assert.False(ConsoleTvSettingsSync.Apply(settings, incomplete, ConsoleTvSimulation.Mode.Off, Now, out var ignored));
        Assert.Null(ignored);
        Assert.False(settings.ConsoleTvsMigrated);
        Assert.Empty(settings.ConsoleTvs);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
        Assert.Equal(ConsoleDisplaySelectionPolicy.TvRole, Assert.Single(settings.ConsoleDisplays).Role);

        Assert.True(ConsoleTvSettingsSync.Apply(settings, new(true, "synthetic", [Pc, Tv]),
            ConsoleTvSimulation.Mode.Off, Now, out var confirmed));
        Assert.True(settings.ConsoleTvsMigrated);
        Assert.Equal(Tv.StableId, settings.ConsoleTvs.Single(entry => entry.Selected).StableId);
        Assert.Equal(Tv.DisplayId, Assert.Single(confirmed!.ConnectedTvs).DisplayId);
    }

    [Fact]
    public void Partial_alias_reuse_does_not_change_the_saved_stable_selection_or_roles()
    {
        var settings = new AppSettings
        {
            ConsoleTvsMigrated = true,
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = true, LastDisplayId = Tv.DisplayId }],
            ConsoleTargetDisplayId = Tv.DisplayId,
            ConsoleDisplays = [new(Tv.DisplayId, ConsoleDisplaySelectionPolicy.TvRole)]
        };
        var reassignedMonitor = Pc with { DisplayId = Tv.DisplayId };
        var partial = new GamingDisplaySnapshotDto(true, "synthetic", [reassignedMonitor]) { InventoryIncomplete = true };
        Assert.False(ConsoleTvSettingsSync.Apply(settings, partial, ConsoleTvSimulation.Mode.Off, Now, out _));
        Assert.Equal(Tv.StableId, Assert.Single(settings.ConsoleTvs).StableId);
        Assert.Equal(ConsoleDisplaySelectionPolicy.TvRole, Assert.Single(settings.ConsoleDisplays).Role);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Deliberate_owner_selection_or_clear_still_works_without_a_complete_inventory(bool select, bool partial)
    {
        var settings = new AppSettings
        {
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = select, LastDisplayId = Tv.DisplayId }],
            ConsoleTargetDisplayId = Pc.DisplayId,
            ConsoleDisplays = [new(Pc.DisplayId, ConsoleDisplaySelectionPolicy.TvRole)]
        };
        GamingDisplaySnapshotDto? snapshot = partial
            ? new GamingDisplaySnapshotDto(true, "synthetic", [Tv]) { InventoryIncomplete = true }
            : null;

        ConsoleTvSettingsSync.ApplyOwnerSelection(settings, snapshot, Now);

        Assert.True(settings.ConsoleTvsMigrated);
        Assert.Equal(select, Assert.Single(settings.ConsoleTvs).Selected);
        Assert.Equal(select ? ConsoleTvRegistry.DisconnectedTargetPlaceholder : string.Empty, settings.ConsoleTargetDisplayId);
        Assert.Equal(Pc.DisplayId, Assert.Single(settings.ConsoleDisplays).DisplayId);
    }

    [Fact]
    public void Deliberate_selection_with_complete_inventory_keeps_the_existing_live_target_behavior()
    {
        var settings = new AppSettings { ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = true }] };
        ConsoleTvSettingsSync.ApplyOwnerSelection(settings, new(true, "synthetic", [Pc, Tv]), Now);

        Assert.True(settings.ConsoleTvsMigrated);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
        Assert.Equal(ConsoleDisplaySelectionPolicy.TvRole,
            settings.ConsoleDisplays.Single(role => role.DisplayId == Tv.DisplayId).Role);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Manual_primary_choice_and_clear_only_keep_the_new_routing_projection_after_save(bool choose, bool saved)
    {
        var settings = new AppSettings
        {
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = true, LastDisplayId = Tv.DisplayId }],
            ConsoleDisplays = [new(Tv.DisplayId, ConsoleDisplaySelectionPolicy.TvRole)],
            ConsoleTargetDisplayId = Tv.DisplayId,
            ConsoleStartOnTvWhenPresent = true
        };
        var previousTvs = settings.ConsoleTvs;
        var previousRoles = settings.ConsoleDisplays;
        var snapshot = new GamingDisplaySnapshotDto(true, "synthetic", [Pc, Tv]);
        List<ConsoleTvEntry> selected = choose
            ? ConsoleTvRegistry.SelectObservedPrimary([], snapshot, Now)!
            : [];
        int writes = 0;
        Assert.Equal(saved, ConsoleTvSettingsSync.TryCommitOwnerSelection(settings, selected, snapshot, Now, () =>
        {
            writes++;
            Assert.Equal(choose ? Pc.DisplayId : string.Empty, settings.ConsoleTargetDisplayId);
            Assert.True(settings.ConsoleTvsMigrated);
            settings.ConsoleStartOnTvWhenPresent = false; // Independent settings are not rolled back.
            return saved;
        }));

        Assert.Equal(1, writes);
        Assert.False(settings.ConsoleStartOnTvWhenPresent);
        Assert.Equal(saved, settings.ConsoleTvsMigrated);
        Assert.Equal(saved ? choose ? Pc.DisplayId : string.Empty : Tv.DisplayId, settings.ConsoleTargetDisplayId);
        if (!saved)
        {
            Assert.Same(previousTvs, settings.ConsoleTvs);
            Assert.Same(previousRoles, settings.ConsoleDisplays);
        }
    }

    [Fact]
    public void A_reported_failure_never_restores_over_a_replacement_tv_projection()
    {
        var settings = new AppSettings();
        var replacement = new List<ConsoleTvEntry> { new() { StableId = Tv.StableId!, Selected = true } };
        Assert.False(ConsoleTvSettingsSync.TryCommitOwnerSelection(settings, [], null, Now, () =>
        {
            settings.ConsoleTvs = replacement;
            settings.ConsoleTargetDisplayId = Tv.DisplayId;
            return false;
        }));
        Assert.Same(replacement, settings.ConsoleTvs);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Per_card_role_or_forget_does_not_change_live_preferences_after_a_failed_write(bool role, bool saved)
    {
        var settings = new AppSettings
        {
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = !role, LastDisplayId = Tv.DisplayId }],
            ConsoleStartOnTvWhenPresent = true
        };
        var previous = settings.ConsoleTvs;
        var proposed = role ? ConsoleTvRegistry.SetSelected(previous, Tv.StableId!, true)
            : ConsoleTvRegistry.Forget(previous, Tv.StableId!);
        var snapshot = new GamingDisplaySnapshotDto(true, "synthetic", role ? [Pc, Tv] : [Pc]);
        Assert.Equal(saved, ConsoleTvSettingsSync.TryCommitOwnerSelection(settings, proposed, snapshot, Now, () => saved));
        Assert.True(settings.ConsoleStartOnTvWhenPresent);
        Assert.Equal(saved, settings.ConsoleTvsMigrated);
        if (!saved) Assert.Same(previous, settings.ConsoleTvs);
        if (!role && saved) Assert.DoesNotContain(settings.ConsoleTvs, row => row.StableId == Tv.StableId);
        if (role) Assert.Equal(saved, settings.ConsoleTvs.Single(row => row.StableId == Tv.StableId).Selected);
    }

    [Fact]
    public void Per_card_role_and_forget_save_before_redraw_and_reject_retired_card_callbacks()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.ConsoleDisplays.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("bool OwnsCard()", StringComparison.Ordinal);
        int forget = view.IndexOf("forget.Click +=", begin, StringComparison.Ordinal);
        int end = view.IndexOf("panel.Children.Add(forget)", forget, StringComparison.Ordinal);
        Assert.True(begin >= 0 && forget > begin && end > forget);
        string role = view[begin..forget], forgotten = view[forget..end];
        Assert.Contains("ConsoleDisplaysList.Children.Contains(currentCard)", role);
        Assert.Contains("if (updatingRole || !OwnsCard()", role);
        int commit = role.IndexOf("if (!TryCommitExplicitTvChoice(proposed, snapshot))", StringComparison.Ordinal);
        int redraw = role.IndexOf("_dispatcher.TryEnqueue", StringComparison.Ordinal);
        Assert.True(commit >= 0 && redraw > commit);
        Assert.Contains("roleBox.SelectedIndex = current.Selected ? 1 : 0;", role[commit..redraw]);
        Assert.Contains("revision == _consoleCurrentMonitorRevision && OwnsCard()", role[redraw..]);
        Assert.Contains("if (!OwnsCard()) return;", forgotten);
        Assert.Contains("TryCommitExplicitTvChoice(proposed, snapshot) && OwnsCard()", forgotten);
        Assert.DoesNotContain("data.ConsoleTvs =", view[begin..end]);
    }

    [Fact]
    public void Startup_migration_waits_for_complete_inventory_before_refreshing_saved_settings()
    {
        const string relative = "src/PaRuX.App/MainWindow.ConsoleStartup.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = source.IndexOf("private async Task MigrateLegacyTvChoiceAsync()", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string migration = source[method..];
        Assert.Contains("probe < ConsoleStartupMaxProbes && !App.IsShuttingDown", migration);
        Assert.Contains("if (snapshot is { Supported: true, InventoryIncomplete: false }) { RefreshTvSettingsFromSnapshot(snapshot); return; }", migration);
        Assert.Contains("await Task.Delay(ConsoleStartupProbeInterval)", migration);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void Startup_preferences_publish_only_the_successfully_saved_opt_in_or_opt_out(
        bool always, bool before, bool saveSucceeds)
    {
        var settings = new AppSettings
        {
            StartInConsoleMode = always ? before : !before,
            ConsoleStartOnTvWhenPresent = always ? !before : before,
            ConsoleStartOnTvConnection = true,
            ConsoleTargetDisplayId = Tv.DisplayId,
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = true }]
        };
        var originalTvs = settings.ConsoleTvs;
        var preference = always ? ConsoleStartupPreferenceCommit.Preference.AlwaysConsole
            : ConsoleStartupPreferenceCommit.Preference.TvPresentAtStartup;
        bool Read() => always ? settings.StartInConsoleMode : settings.ConsoleStartOnTvWhenPresent;
        bool Other() => always ? settings.ConsoleStartOnTvWhenPresent : settings.StartInConsoleMode;
        int writes = 0;
        var result = ConsoleStartupPreferenceCommit.TryApply(settings, preference, !before, () =>
        {
            writes++;
            Assert.Equal(!before, Read());
            Assert.Equal(!before, Other());
            return saveSucceeds;
        });

        Assert.Equal(saveSucceeds ? ConsoleStartupPreferenceCommit.Result.Saved
            : ConsoleStartupPreferenceCommit.Result.NotSaved, result);
        Assert.Equal(saveSucceeds ? !before : before, Read());
        Assert.Equal(!before, Other());
        Assert.True(settings.ConsoleStartOnTvConnection);
        Assert.Same(originalTvs, settings.ConsoleTvs);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Programmatic_same_value_does_not_save_or_touch_the_other_startup_preference(bool always, bool value)
    {
        var settings = new AppSettings
        {
            StartInConsoleMode = always ? value : !value,
            ConsoleStartOnTvWhenPresent = always ? !value : value
        };
        var preference = always ? ConsoleStartupPreferenceCommit.Preference.AlwaysConsole
            : ConsoleStartupPreferenceCommit.Preference.TvPresentAtStartup;
        var result = ConsoleStartupPreferenceCommit.TryApply(settings, preference, value,
            () => throw new InvalidOperationException("Identical preferences must not write settings."));
        Assert.Equal(ConsoleStartupPreferenceCommit.Result.Unchanged, result);
        Assert.Equal(always ? value : !value, settings.StartInConsoleMode);
        Assert.Equal(always ? !value : value, settings.ConsoleStartOnTvWhenPresent);
    }
    [Theory]
    [InlineData("normal", "minimized", false)]
    [InlineData("minimized", "normal", false)]
    [InlineData("normal", "minimized", true)]
    [InlineData("minimized", "normal", true)]
    public void Confirmed_absence_uses_only_the_durable_desktop_fallback(string previous, string requested, bool saved)
    {
        var settings = new AppSettings
        {
            StartupWithoutTv = previous,
            ConsoleStartOnTvWhenPresent = true,
            ConsoleStartOnTvConnection = true,
            ConsoleTargetDisplayId = Tv.DisplayId,
            ConsoleTvs = [new() { StableId = Tv.StableId!, Selected = true }]
        };
        var selected = settings.ConsoleTvs;
        int writes = 0;
        var result = ConsoleStartupPreferenceCommit.TryApplyWithoutTv(settings, requested, () =>
        {
            writes++;
            Assert.Equal(requested, settings.StartupWithoutTv);
            return saved;
        });
        Assert.Equal(saved ? ConsoleStartupPreferenceCommit.Result.Saved : ConsoleStartupPreferenceCommit.Result.NotSaved, result);
        Assert.Equal(1, writes);
        Assert.Equal(saved ? requested : previous, settings.StartupWithoutTv);
        Assert.Equal(settings.StartupWithoutTv == "minimized" ? ConsoleStartupDecision.Minimize : ConsoleStartupDecision.Normal,
            ConsoleStartupPolicy.Decide(settings.ConsoleStartOnTvWhenPresent, Tv.DisplayId, false, settings.StartupWithoutTv));
        Assert.Equal(ConsoleStartupDecision.EnterConsole,
            ConsoleStartupPolicy.Decide(settings.ConsoleStartOnTvWhenPresent, Tv.DisplayId, true, settings.StartupWithoutTv));
        Assert.True(settings.ConsoleStartOnTvConnection);
        Assert.Equal(Tv.DisplayId, settings.ConsoleTargetDisplayId);
        Assert.Same(selected, settings.ConsoleTvs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("normal")]
    [InlineData("MINIMIZED")]
    [InlineData("")]
    public void Unchanged_or_indeterminate_fallback_selection_does_not_write(string? requested)
    {
        var settings = new AppSettings { StartupWithoutTv = "normal" };
        Assert.Equal(ConsoleStartupPreferenceCommit.Result.Unchanged,
            ConsoleStartupPreferenceCommit.TryApplyWithoutTv(settings, requested,
                () => throw new InvalidOperationException("No validated edit; no write.")));
        Assert.Equal("normal", settings.StartupWithoutTv);
    }

    [Fact]
    public void Failed_fallback_save_does_not_erase_a_replacement_choice()
    {
        var settings = new AppSettings { StartupWithoutTv = "normal" };
        Assert.Equal(ConsoleStartupPreferenceCommit.Result.NotSaved,
            ConsoleStartupPreferenceCommit.TryApplyWithoutTv(settings, "minimized", () =>
            {
                settings.StartupWithoutTv = "replacement";
                return false;
            }));
        Assert.Equal("replacement", settings.StartupWithoutTv);
    }

    [Fact]
    public void Fallback_combo_rolls_back_without_notifying_on_a_failed_save()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.ConsoleDisplays.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private void ConsoleStartWithoutTvCombo_SelectionChanged", StringComparison.Ordinal);
        int end = view.IndexOf("    private GamingDisplaySnapshotDto? _lastConsoleDisplaySnapshot", start, StringComparison.Ordinal);
        string edit = view[start..end];
        Assert.Contains("TryApplyWithoutTv(data, chosen, SettingsStore.Current.TrySave)", edit);
        Assert.Contains("ApplyStartupWithoutTvSelection(ConsoleStartWithoutTvCombo, ConsoleDisplaysStatus, reportSuccess: false)", edit);
        Assert.Contains("_syncingStartupWithoutTv = true;", edit);
        Assert.Contains("console.SelectedIndex = index;", edit);
        Assert.Contains("logon.SelectedIndex = index;", edit);
        Assert.Contains("finally { _syncingStartupWithoutTv = false; }", edit);
        Assert.Contains("if (result == ConsoleStartupPreferenceCommit.Result.NotSaved)", edit);
        Assert.Contains("else if (reportSuccess)", edit);
        Assert.DoesNotContain("SettingsStore.Current.Save()", edit);
    }

    [Fact]
    public void Sign_in_combo_uses_shared_save_and_rejects_retired_controls()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.LogonStartup.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("_logonWindow.SelectionChanged +=", StringComparison.Ordinal);
        int end = view.IndexOf("card.Children.Insert(2, _logonWindow)", start, StringComparison.Ordinal);
        string edit = view[start..end];
        Assert.Contains("_logonLoading || _syncingStartupWithoutTv || !ReferenceEquals(sender, _logonWindow)", edit);
        Assert.Contains("ApplyStartupWithoutTvSelection((ComboBox)sender, _logonStatus, reportSuccess: true)", edit);
        Assert.DoesNotContain("SettingsStore.Current.Save()", edit);
        Assert.DoesNotContain("Saved.", edit);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Console_power_recovery_is_only_admitted_after_a_successfully_saved_disable(bool previous, bool saved)
    {
        var settings = new AppSettings { ConsolePowerProfileEnabled = previous, ConsolePowerPlanId = "old", ConsoleStartOnTvConnection = true };
        int calls = 0;
        var outcome = ConsolePowerPreferenceCommit.TrySetEnabled(settings, !previous, () =>
        {
            calls++;
            Assert.Equal(!previous, settings.ConsolePowerProfileEnabled);
            return saved;
        });
        Assert.Equal(saved && previous, outcome == ConsolePowerPreferenceCommit.Result.SavedDisable);
        Assert.Equal(saved ? !previous : previous, settings.ConsolePowerProfileEnabled);
        Assert.Equal("old", settings.ConsolePowerPlanId);
        Assert.True(settings.ConsoleStartOnTvConnection);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Console_power_apply_will_only_observe_the_new_plan_after_a_successful_save(bool saved)
    {
        var settings = new AppSettings { ConsolePowerProfileEnabled = true, ConsolePowerPlanId = "old" };
        var result = ConsolePowerPreferenceCommit.TrySetPlan(settings, "new", () =>
        {
            Assert.Equal("new", settings.ConsolePowerPlanId);
            return saved;
        });
        Assert.Equal(saved ? ConsolePowerPreferenceCommit.Result.Saved : ConsolePowerPreferenceCommit.Result.NotSaved, result);
        Assert.Equal(saved ? "new" : "old", settings.ConsolePowerPlanId);
        Assert.True(settings.ConsolePowerProfileEnabled);
    }

    [Fact]
    public void Console_power_ignores_programmatic_noop_unspecified_and_disabled_plan_picks()
    {
        var settings = new AppSettings { ConsolePowerProfileEnabled = false, ConsolePowerPlanId = "old" };
        bool NeverSave() => throw new InvalidOperationException("An unchanged or inadmissible control value must not write.");
        Assert.Equal(ConsolePowerPreferenceCommit.Result.Unchanged, ConsolePowerPreferenceCommit.TrySetEnabled(settings, false, NeverSave));
        Assert.Equal(ConsolePowerPreferenceCommit.Result.Unchanged, ConsolePowerPreferenceCommit.TrySetPlan(settings, "new", NeverSave));
        settings.ConsolePowerProfileEnabled = true;
        Assert.Equal(ConsolePowerPreferenceCommit.Result.Unchanged, ConsolePowerPreferenceCommit.TrySetPlan(settings, null, NeverSave));
        Assert.Equal(ConsolePowerPreferenceCommit.Result.Unchanged, ConsolePowerPreferenceCommit.TrySetPlan(settings, "OLD", NeverSave));
        Assert.Equal("old", settings.ConsolePowerPlanId);
    }

    [Fact]
    public void Console_power_controls_use_the_verified_save_before_recovery_or_live_selection()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.ConsoleDisplays.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private void ConsolePowerSwitch_Toggled", StringComparison.Ordinal);
        int end = view.IndexOf("private void GameBarBlockSwitch_Toggled", start, StringComparison.Ordinal);
        string toggle = view[start..end];
        Assert.Contains("TrySetEnabled(data, ConsolePowerSwitch.IsOn, SettingsStore.Current.TrySave)", toggle);
        Assert.Contains("Result.SavedDisable && !data.ConsolePowerProfileEnabled)", toggle);
        Assert.Contains("RestorePowerProfileAsync()", toggle);
        Assert.DoesNotContain("SettingsStore.Current.Save()", toggle);
        start = view.IndexOf("private void ConsolePowerPlanCombo_SelectionChanged", StringComparison.Ordinal);
        end = view.IndexOf("private async Task RefreshConsolePowerPlansAsync", start, StringComparison.Ordinal);
        string plan = view[start..end];
        Assert.Contains("TrySetPlan(SettingsStore.Current.Data, id, SettingsStore.Current.TrySave)", plan);
        Assert.Contains("RenderConsolePowerPreference();", plan);
        Assert.Contains("finally { _syncingOwnedGameRouteSwitch = false; }", plan);
        Assert.DoesNotContain("SettingsStore.Current.Save()", plan);
        Assert.DoesNotContain("RestorePowerProfileAsync()", plan);
    }
}
