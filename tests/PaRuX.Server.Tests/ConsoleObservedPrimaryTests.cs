using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleObservedPrimaryTests
{
    private static readonly GamingDisplayModeDto Old = FakeConsoleTopologyProvider.SingleMonitor().Displays[0];
    private static readonly GamingDisplayModeDto Primary =
        FakeConsoleTopologyProvider.SingleMonitor("TST0002-000000000002").Displays[0] with { DisplayId = "display-next" };

    [Fact]
    public void FreshPrimaryAddsToOtherChoices()
    {
        var old = ConsoleTvRegistry.SelectCurrentMonitor(null, Snapshot(Old), DateTime.UnixEpoch);
        var selected = ConsoleTvRegistry.SelectObservedPrimary(old, Snapshot(Old with { Primary = false }, Primary),
            DateTime.UnixEpoch.AddSeconds(1));
        Assert.NotNull(selected);
        Assert.Equal(2, selected.Count(t => t.Selected));
        Assert.Single(old, t => t.Selected);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("double-primary")]
    [InlineData("no-primary")]
    [InlineData("bad-primary")]
    [InlineData("alias-collision")]
    [InlineData("identity-collision")]
    [InlineData("incomplete")]
    [InlineData("empty")]
    [InlineData("null-row")]
    public void UnconfirmedPrimaryCannotChangeOwnerChoice(string scenario)
    {
        var old = ConsoleTvRegistry.SelectCurrentMonitor(null, Snapshot(Old), DateTime.UnixEpoch);
        GamingDisplaySnapshotDto? snapshot = scenario switch
        {
            "missing" => null,
            "double-primary" => Snapshot(Old, Primary),
            "no-primary" => Snapshot(Primary with { Primary = false }),
            "bad-primary" => Snapshot(Primary with { Width = 0 }, Old with { Primary = false }),
            "alias-collision" => Snapshot(Primary, Old with { Primary = false, DisplayId = Primary.DisplayId.ToUpperInvariant() }),
            "identity-collision" => Snapshot(Primary, Old with { Primary = false, StableId = Primary.StableId }),
            "incomplete" => Snapshot(Primary) with { InventoryIncomplete = true },
            "empty" => Snapshot(),
            "null-row" => Snapshot(Primary, null!),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Null(ConsoleTvRegistry.SelectObservedPrimary(old, snapshot, DateTime.UnixEpoch.AddSeconds(1)));
        Assert.Equal(Old.StableId, Assert.Single(old, t => t.Selected).StableId);
    }

    private static GamingDisplaySnapshotDto Snapshot(params GamingDisplayModeDto[] displays) => new(true, "", displays);
}
