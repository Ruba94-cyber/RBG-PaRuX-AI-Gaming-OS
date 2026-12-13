using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherTvObservationTests
{
    private static ConsoleTvEntry Tv(string id, string? code = null) =>
        new() { StableId = id, MonitorCode = code, Selected = true };

    private static PlayniteLauncherTvObservation.Selection Selected(string id = "TST0001-000000000001",
        string? code = null) => PlayniteLauncherTvObservation.Capture([Tv(id, code)], true, "stale", []);

    private static GamingDisplayModeDto Display(string endpoint = "DISPLAY1", string id = "TST0001-000000000001",
        string? code = null) => new(endpoint, true, 0, 0, 1920, 1080, 60) { StableId = id, MonitorCode = code };

    private static GamingDisplaySnapshotDto Snapshot(params GamingDisplayModeDto[] displays) => new(true, "", displays);

    [Theory]
    [InlineData("matched", "connected")]
    [InlineData("absent", "absent")]
    [InlineData("unsupported", "unknown")]
    [InlineData("partial", "unknown")]
    [InlineData("missing", "unknown")]
    [InlineData("duplicate-id", "unknown")]
    [InlineData("duplicate-alias", "unknown")]
    [InlineData("replacement", "connected")]
    [InlineData("ambiguous-replacement", "unknown")]
    [InlineData("remembered-other", "absent")]
    public void UsesRememberedSelectionAndUsableEvidence(string scenario, string expected)
    {
        var selection = Selected(code: "TST0001");
        if (scenario == "remembered-other")
            selection = PlayniteLauncherTvObservation.Capture(
                [Tv("TST0001-000000000001", "TST0001"), new ConsoleTvEntry { StableId = "TST0001-000000000002" }],
                true, "stale", []);

        var snapshot = scenario switch
        {
            "matched" => Snapshot(Display()),
            "absent" => Snapshot(),
            "unsupported" => Snapshot(Display()) with { Supported = false },
            "partial" => Snapshot(Display()) with { InventoryIncomplete = true },
            "missing" => null,
            "duplicate-id" => Snapshot(Display(), Display("DISPLAY2")),
            "duplicate-alias" => Snapshot(Display(), Display("display1", "TST0001-000000000002")),
            "replacement" or "remembered-other" => Snapshot(Display("DISPLAY2", "TST0001-000000000002", "TST0001")),
            _ => Snapshot(Display("DISPLAY2", "TST0001-000000000002", "TST0001"),
                Display("DISPLAY3", "TST0001-000000000003", "TST0001"))
        };
        var observation = new PlayniteLauncherTvObservation();
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, snapshot);
        Assert.Equal(expected, observation.ForSelection(selection));
    }

    [Fact]
    public void ChangeAndReturnRetiresOldTicketEvenAfterNewerResult()
    {
        var observation = new PlayniteLauncherTvObservation();
        var a = Selected();
        var b = Selected("TST0001-000000000002");
        observation.UpdateSelection(a);
        var old = observation.BeginProbe()!;
        Assert.Null(observation.BeginProbe());
        observation.UpdateSelection(b);
        observation.UpdateSelection(a);
        Assert.Equal("unknown", observation.ForSelection(a));
        observation.CompleteProbe(observation.BeginProbe()!, a, Snapshot());
        observation.CompleteProbe(old, a, Snapshot(Display()));
        Assert.Equal("absent", observation.ForSelection(a));
    }

    [Fact]
    public void CachedPositiveIsNeverAttributedToNewOrClearedSelection()
    {
        var observation = new PlayniteLauncherTvObservation();
        var a = Selected();
        var clear = PlayniteLauncherTvObservation.Capture([], true, "stale", []);
        observation.UpdateSelection(a);
        observation.CompleteProbe(observation.BeginProbe()!, a, Snapshot(Display()));
        Assert.Equal("connected", observation.ForSelection(a));
        Assert.Equal("unknown", observation.ForSelection(Selected("TST0001-000000000002")));
        Assert.Equal("none", observation.ForSelection(clear));
        observation.UpdateSelection(clear);
        Assert.Null(observation.BeginProbe());
    }

    [Theory]
    [InlineData("single", "connected")]
    [InlineData("missing", "absent")]
    [InlineData("role", "unknown")]
    [InlineData("duplicate", "unknown")]
    [InlineData("geometry", "unknown")]
    public void LegacyEndpointRequiresUniqueEligibleObservation(string scenario, string expected)
    {
        var observation = new PlayniteLauncherTvObservation();
        var selection = PlayniteLauncherTvObservation.Capture([], false, "DISPLAY1",
            [new("DISPLAY1", scenario == "role" ? "monitor" : "tv")]);
        observation.UpdateSelection(selection);
        var snapshot = scenario switch
        {
            "missing" => Snapshot(),
            "duplicate" => Snapshot(Display(), Display("display1")),
            "geometry" => Snapshot(Display() with { Width = 0 }),
            _ => Snapshot(Display())
        };
        observation.CompleteProbe(observation.BeginProbe()!, selection, snapshot);
        Assert.Equal(expected, observation.ForSelection(selection));
    }
}
