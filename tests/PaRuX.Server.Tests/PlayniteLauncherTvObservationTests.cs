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
    public void Superseding_a_refresh_retires_its_tv_ticket_without_losing_the_same_selection()
    {
        var observation = new PlayniteLauncherTvObservation();
        var selection = Selected();
        observation.UpdateSelection(selection);
        var older = observation.BeginProbe()!;
        Assert.True(observation.AbandonPendingProbe());
        Assert.False(observation.AbandonPendingProbe());
        var latest = observation.BeginProbe()!;
        observation.CompleteProbe(latest, selection, Snapshot(Display()));
        observation.CompleteProbe(older, selection, Snapshot());
        Assert.Equal("connected", observation.ForSelection(selection));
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
    [InlineData(120, "Windows mode: 3840 × 2160 · 120 Hz", "Modalità Windows: 3840 × 2160 · 120 Hz")]
    [InlineData(0, "Windows mode: 3840 × 2160", "Modalità Windows: 3840 × 2160")]
    [InlineData(2000, "Windows mode: 3840 × 2160", "Modalità Windows: 3840 × 2160")]
    public void One_confirmed_mode_reports_only_bounded_Windows_resolution_and_refresh(
        int refresh, string english, string italian)
    {
        var observation = new PlayniteLauncherTvObservation();
        var selection = Selected();
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(
            Display() with { Width = 3840, Height = 2160, RefreshRateHz = refresh, FriendlyName = "Do not repeat" },
            Display("DISPLAY2", "TST0001-000000000002")));
        Assert.Equal(english, observation.ModeDetailForSelection(selection, (en, _) => en));
        Assert.Equal(italian, observation.ModeDetailForSelection(selection, (_, it) => it));
    }

    [Fact]
    public void Multiple_matching_TVs_report_the_count_instead_of_guessing_the_launch_target()
    {
        var selection = PlayniteLauncherTvObservation.Capture(
            [Tv("TST0001-000000000001"), Tv("TST0001-000000000002")], true, null, []);
        var observation = new PlayniteLauncherTvObservation();
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(Display(),
            Display("DISPLAY2", "TST0001-000000000002") with { Width = 3840, Height = 2160 }));
        Assert.Equal("2 selected TVs in the Windows display list", observation.ModeDetailForSelection(selection, (en, _) => en));
    }

    [Theory]
    [InlineData("selection changed")]
    [InlineData("incomplete")]
    [InlineData("absent")]
    [InlineData("implausible resolution")]
    [InlineData("ambiguous")]
    public void Retired_incomplete_or_ambiguous_details_do_not_leak_the_previous_mode(string scenario)
    {
        var selection = Selected(code: "TST0001");
        var observation = new PlayniteLauncherTvObservation();
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(Display()));
        Assert.NotNull(observation.ModeDetailForSelection(selection, (en, _) => en));
        var pending = observation.BeginProbe()!;
        var snapshot = scenario switch
        {
            "incomplete" => Snapshot(Display()) with { InventoryIncomplete = true },
            "absent" => Snapshot(),
            "implausible resolution" => Snapshot(Display() with { Height = 100000 }),
            "ambiguous" => Snapshot(Display(), Display("DISPLAY2")),
            _ => Snapshot(Display())
        };
        var active = scenario == "selection changed" ? Selected("TST0001-000000000002") : selection;
        observation.CompleteProbe(pending, active, snapshot);
        Assert.Null(observation.ModeDetailForSelection(active, (en, _) => en));
    }

    [Fact]
    public void The_launcher_appends_mode_details_from_the_same_read_only_selection()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "PlayniteLauncherSurface.cs"));
        int a = view.IndexOf("var chosenTvs = CurrentTvSelection();", StringComparison.Ordinal);
        Assert.True(a >= 0, "The launcher row must use a single selected TV observation.");
        int b = view.IndexOf("bool streamOn", a, StringComparison.Ordinal);
        Assert.True(b > a);
        string row = view[a..b];
        Assert.Contains("_tvObservation.ForSelection(chosenTvs)", row);
        Assert.Contains("_tvObservation.ModeDetailForSelection(chosenTvs, T)", row);
        Assert.DoesNotContain("LaunchAsync", row);
        Assert.DoesNotContain("Save", row);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Legacy_status_does_not_publish_presence_or_absence_from_aliased_topology(bool targetPresent)
    {
        var observation = new PlayniteLauncherTvObservation();
        var selection = PlayniteLauncherTvObservation.Capture([], false, "DISPLAY1", [new("DISPLAY1", "tv")]);
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(Display()));
        Assert.Equal("connected", observation.ForSelection(selection));
        Assert.NotNull(observation.ModeDetailForSelection(selection, (en, _) => en));

        var first = Display("DISPLAY2", "TST0001-000000000002");
        var alias = Display("display2", "TST0001-000000000003");
        observation.CompleteProbe(observation.BeginProbe()!, selection,
            targetPresent ? Snapshot(Display(), first, alias) : Snapshot(first, alias));

        Assert.Equal("unknown", observation.ForSelection(selection));
        Assert.Null(observation.ModeDetailForSelection(selection, (en, _) => en));
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(first));
        Assert.Equal("absent", observation.ForSelection(selection));
    }

    [Theory]
    [InlineData(true, true, "unknown")]
    [InlineData(false, true, "unknown")]
    [InlineData(true, false, "connected")]
    [InlineData(false, false, "absent")]
    public void Endpoint_only_status_requires_identifiable_active_rows(bool targetPresent, bool companionActive, string expected)
    {
        var observation = new PlayniteLauncherTvObservation();
        var selection = PlayniteLauncherTvObservation.Capture([], false, "DISPLAY1", [new("DISPLAY1", "tv")]);
        observation.UpdateSelection(selection);
        observation.CompleteProbe(observation.BeginProbe()!, selection, Snapshot(Display()));
        Assert.Equal("connected", observation.ForSelection(selection));

        var other = Display("DISPLAY2", "TST0001-000000000002");
        var unbound = Display(string.Empty, "TST0001-000000000003") with { Width = companionActive ? 1920 : 0 };
        var snapshot = targetPresent ? Snapshot(Display(), other, unbound) : Snapshot(other, unbound);
        observation.CompleteProbe(observation.BeginProbe()!, selection, snapshot);

        Assert.Equal(expected, observation.ForSelection(selection));
        Assert.Equal(expected == "connected", observation.ModeDetailForSelection(selection, (en, _) => en) is not null);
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
