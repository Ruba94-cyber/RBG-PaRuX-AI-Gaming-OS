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
}
