using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteTvConnectionGateTests
{
    private const string Tv = "ABC1000-001122334455";
    private const string Other = "ABC1000-BB1122334455";
    private static GamingDisplayModeDto Display(string id, string? stable) => new(id, false, 0, 0, 1920, 1080, 60) { StableId = stable };
    private static GamingDisplaySnapshotDto Snapshot(params GamingDisplayModeDto[] tvs) =>
        new(true, "", new[] { Display("desktop", "XYZ0123-000000000001") }.Concat(tvs).ToArray());
    private static ConsoleTvEntry[] Select(params string[] ids) => ids.Select(i =>
        new ConsoleTvEntry { StableId = i, Name = "Fixture", Selected = true }).ToArray();

    private sealed class ObservationClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan offset) => _ticks += offset.Ticks;
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("incomplete")]
    [InlineData("duplicate-endpoint")]
    [InlineData("unknown-selected")]
    [InlineData("weak-selection")]
    public void Manual_baseline_requires_one_coherent_observation(string scenario)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = scenario == "weak-selection" ? Select("display-123") : Select(Tv);
        var snapshot = scenario switch
        {
            "missing" => null,
            "incomplete" => Snapshot() with { InventoryIncomplete = true },
            "duplicate-endpoint" => Snapshot(Display("desktop", Tv)),
            "unknown-selected" => Snapshot(Display("unknown-display", null)),
            _ => Snapshot()
        };
        Assert.False(gate.TryEstablishExplicitTvBaseline(selected, snapshot));
        Assert.False(gate.HasTvBaseline);
        Assert.False(gate.HasPendingFirstAppearance);
    }

    [Fact]
    public void Manual_disconnected_baseline_allows_only_a_later_ordinary_confirmed_attach()
    {
        var gate = new PlayniteTvConnectionGate();
        var selection = Select(Tv);
        Assert.True(gate.TryEstablishExplicitTvBaseline(selection, Snapshot()));
        Assert.True(gate.HasTvBaseline);
        var tv = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selection, tv, canLaunch: true));
        Assert.True(gate.HasPendingFirstAppearance);
        Assert.False(gate.TryEstablishExplicitTvBaseline(selection, Snapshot()));
        Assert.True(gate.HasPendingFirstAppearance);
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selection, tv, canLaunch: true));
        Assert.False(gate.TryEstablishExplicitTvBaseline(selection, Snapshot()));
        Assert.Null(gate.Observe(true, selection, tv, canLaunch: true));
    }

    [Fact]
    public void Already_connected_manual_baseline_is_not_an_attach_or_reset()
    {
        var gate = new PlayniteTvConnectionGate();
        var selection = Select(Tv);
        var tv = Snapshot(Display("tv", Tv));
        Assert.True(gate.TryEstablishExplicitTvBaseline(selection, tv));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.False(gate.TryEstablishExplicitTvBaseline(Select(Other), Snapshot()));
        Assert.Null(gate.Observe(true, selection, tv, canLaunch: true));
        Assert.Null(gate.Observe(true, selection, tv, canLaunch: true));
        gate.Reset();
        Assert.False(gate.HasTvBaseline);
        Assert.True(gate.TryEstablishExplicitTvBaseline(Select(Other), Snapshot()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_display_rows_interrupt_pending_hot_plug_without_rearming(bool nullInventory)
    {
        var gate = new PlayniteTvConnectionGate();
        var selected = Select(Tv);
        var target = new PlayniteConnectedTvLaunchRequest("tv", Tv);
        var tv = Snapshot(Display("tv", Tv));
        var malformed = nullInventory ? tv with { Displays = null! } : Snapshot(Display("tv", Tv), null!);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, tv, true));
        Assert.True(gate.HasPendingFirstAppearance);

        Assert.Null(gate.Observe(true, selected, malformed, true));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.False(PlayniteTvConnectionGate.Matches(malformed, target));
        Assert.Null(gate.Observe(true, selected, tv, true));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, tv, true));
        Assert.NotNull(gate.Observe(true, selected, tv, true));
    }

    [Theory]
    [InlineData(8000, true)]
    [InlineData(8001, false)]
    [InlineData(-1, false)]
    public void The_same_present_tv_cannot_confirm_an_expired_or_regressed_first_appearance(int elapsed, bool expected)
    {
        var clock = new ObservationClock();
        var gate = new PlayniteTvConnectionGate(clock);
        var selected = Select(Tv);
        var tv = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, tv, true));
        Assert.True(gate.HasPendingFirstAppearance);

        clock.Advance(TimeSpan.FromMilliseconds(elapsed));
        Assert.Equal(expected, gate.Observe(true, selected, tv, true) is not null);
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selected, tv, true)); // Keep the already consumed identity.
    }

    [Theory]
    [InlineData(4000, 4000, true)]
    [InlineData(4000, 4001, false)]
    public void Extra_confirmation_cannot_renew_the_original_appearance_age(int first, int second, bool expected)
    {
        var clock = new ObservationClock();
        var gate = new PlayniteTvConnectionGate(clock);
        var selected = Select(Tv);
        var tv = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, tv, true));
        clock.Advance(TimeSpan.FromMilliseconds(first));
        var witness = Assert.IsType<PlayniteConnectedTvLaunchRequest>(gate.Observe(true, selected, tv, true));
        clock.Advance(TimeSpan.FromMilliseconds(second));
        Assert.Equal(expected, gate.Observe(true, selected, tv, true, witness) is not null);
    }

    [Theory]
    [InlineData(8001)]
    [InlineData(-1)]
    public void Old_isolated_absence_does_not_rearm_but_fresh_disconnect_still_does(int elapsed)
    {
        var clock = new ObservationClock();
        var gate = new PlayniteTvConnectionGate(clock);
        var selected = Select(Tv);
        var tv = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, tv, false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        clock.Advance(TimeSpan.FromMilliseconds(elapsed));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, tv, true));
        Assert.Null(gate.Observe(true, selected, tv, true));

        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        clock.Advance(TimeSpan.FromMilliseconds(350));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        clock.Advance(TimeSpan.FromMilliseconds(350));
        Assert.Null(gate.Observe(true, selected, tv, true));
        clock.Advance(TimeSpan.FromMilliseconds(350));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, tv, true));
    }

    [Theory]
    [InlineData("same", true, true)]
    [InlineData("changed-endpoint", true, false)]
    [InlineData("another-selected", true, false)]
    [InlineData("unknown", true, false)]
    [InlineData("blocked-before-confirmation", true, false)]
    [InlineData("read-only", false, false)]
    public void Delayed_first_appearance_only_requests_one_matching_confirmation(string scenario, bool pending, bool confirmed)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv, Other);
        var tv = Display("tv", Tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false)); // initial baseline
        Assert.Null(gate.Observe(true, selected, Snapshot(), true)); // first event sample still absent
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selected, Snapshot(tv), scenario != "read-only"));
        Assert.Equal(pending, gate.HasPendingFirstAppearance);
        var final = scenario switch
        {
            "changed-endpoint" => Snapshot(Display("other-port", Tv)),
            "another-selected" => Snapshot(tv, Display("other", Other)),
            "unknown" => null,
            _ => Snapshot(tv)
        };
        var request = gate.Observe(true, selected, final, scenario != "blocked-before-confirmation");
        Assert.Equal(confirmed ? new PlayniteConnectedTvLaunchRequest("tv", Tv) : null, request);
        Assert.False(gate.HasPendingFirstAppearance);
    }

    [Theory]
    [InlineData(PlayniteTvProbeTrigger.ReadOnlyBaseline, true, false)]
    [InlineData(PlayniteTvProbeTrigger.ReadOnlyBaseline, false, false)]
    [InlineData(PlayniteTvProbeTrigger.ConnectionChanged, false, true)]
    [InlineData(PlayniteTvProbeTrigger.Removal, true, true)]
    [InlineData(PlayniteTvProbeTrigger.Removal, false, false)]
    public void Burst_coalescing_keeps_only_live_connection_intent(
        PlayniteTvProbeTrigger trigger, bool pending, bool expected) =>
        Assert.Equal(expected, PlayniteTvConnectionGate.CoalesceLaunchIntent(trigger, pending));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Connection_then_removal_requires_the_selected_tv_on_both_observations(bool tvStillConnected)
    {
        var gate = new PlayniteTvConnectionGate();
        var selected = Select(Tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        bool mayLaunch = PlayniteTvConnectionGate.CoalesceLaunchIntent(PlayniteTvProbeTrigger.ConnectionChanged, false);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, connected, mayLaunch));
        mayLaunch = PlayniteTvConnectionGate.CoalesceLaunchIntent(PlayniteTvProbeTrigger.Removal, mayLaunch);

        var result = gate.Observe(true, selected, tvStillConnected ? connected : Snapshot(), mayLaunch);
        Assert.Equal(tvStillConnected ? new PlayniteConnectedTvLaunchRequest("tv", Tv) : null, result);
        if (tvStillConnected) Assert.Null(gate.Observe(true, selected, connected, mayLaunch));
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("another-selected", false)]
    [InlineData("unreadable-selected", false)]
    [InlineData("ambiguous-selected", false)]
    [InlineData("changed-endpoint", false)]
    [InlineData("ineligible", false)]
    public void First_read_witness_needs_fresh_unambiguous_confirmation(string scenario, bool allowed)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv, Other);
        var tv = Display("tv", Tv);
        var connected = Snapshot(tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        var first = Assert.IsType<PlayniteConnectedTvLaunchRequest>(
            gate.Observe(true, selected, connected, true));
        var last = scenario switch
        {
            "another-selected" => Snapshot(tv, Display("other", Other)),
            "unreadable-selected" => Snapshot(tv, Display(" ", Other)),
            "ambiguous-selected" => Snapshot(tv, Display("other", Other), Display("duplicate", Other)),
            "changed-endpoint" => Snapshot(Display("new-tv", Tv)),
            _ => connected
        };
        bool canLaunch = scenario != "ineligible";

        var confirmed = gate.Observe(true, selected, last, canLaunch, confirmFirstRead: first);
        Assert.Equal(allowed ? first : null, confirmed);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("weak-identity", true)]
    public void Recovering_a_selected_identity_on_an_observed_endpoint_does_not_launch(
        string? unidentified, bool interrupted)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("TV", unidentified)), false));
        if (interrupted) Assert.Null(gate.Observe(true, selected, null, true));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));

        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Fact]
    public void A_connection_at_a_distinct_endpoint_is_not_blocked_by_an_unidentified_companion()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var companion = Display("unknown-companion", null);
        var connected = Snapshot(companion, Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(companion), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("weak-identity", true)]
    public void Losing_an_unidentified_endpoint_cannot_prove_a_selected_tv_just_connected(
        string? unidentified, bool interrupted)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var recovered = Snapshot(Display("new-endpoint", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("prior-endpoint", unidentified)), false));
        if (interrupted) Assert.Null(gate.Observe(true, selected, null, true));
        Assert.Null(gate.Observe(true, selected, recovered, true));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selected, recovered, true));

        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, recovered, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("new-endpoint", Tv), gate.Observe(true, selected, recovered, true));
    }

    [Fact]
    public void A_connection_is_allowed_when_an_unidentified_companion_resolves_to_an_unrelated_identity()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("companion", Other), Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("COMPANION", null)), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Late_loss_of_an_unidentified_endpoint_cannot_confirm_the_selected_tv(bool finalRead, bool inactive)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var companion = Display("unknown-companion", null);
        var tv = Display("tv", Tv);
        var connected = Snapshot(companion, tv);
        var relocated = inactive ? Snapshot(tv, companion with { Width = 0 }) : Snapshot(tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(companion), false));
        Assert.Null(gate.Observe(true, selected, connected, true));

        PlayniteConnectedTvLaunchRequest? witness = finalRead
            ? Assert.IsType<PlayniteConnectedTvLaunchRequest>(gate.Observe(true, selected, connected, true))
            : null;
        Assert.Null(gate.Observe(true, selected, relocated, true, confirmFirstRead: witness));
        Assert.Null(gate.Observe(true, selected, relocated, true, confirmFirstRead: witness));
        Assert.Null(gate.Observe(true, selected, relocated, true));

        // Do not permanently disarm an exact later connection.
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(tv), true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, Snapshot(tv), true));
    }

    [Fact]
    public void An_identified_companion_may_leave_before_final_confirmation()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var companion = Display("companion", Other);
        var tv = Display("tv", Tv);
        var connected = Snapshot(companion, tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(companion), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        var witness = Assert.IsType<PlayniteConnectedTvLaunchRequest>(gate.Observe(true, selected, connected, true));
        Assert.Same(witness, gate.Observe(true, selected, Snapshot(tv), true, confirmFirstRead: witness));
    }

    [Fact]
    public void Starts_once_only_after_two_matching_new_observations_and_rearms_after_disconnect()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        for (int i = 0; i < 2; i++)
        {
            Assert.Null(gate.Observe(true, selected, Snapshot(), false));
            Assert.Null(gate.Observe(true, selected, Snapshot(), false));
            Assert.Null(gate.Observe(true, selected, connected, true));
            Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
            Assert.Null(gate.Observe(true, selected, connected, true));
        }
    }

    [Fact]
    public void A_transient_missing_sample_does_not_rearm_an_already_connected_tv()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, connected, false));
        for (int i = 0; i < 2; i++)
        {
            Assert.Null(gate.Observe(true, selected, Snapshot(), false));
            Assert.Null(gate.Observe(true, selected, connected, true));
            Assert.Null(gate.Observe(true, selected, connected, true));
        }
    }

    [Fact]
    public void Unknown_topology_cannot_reset_consumed_presence_or_count_as_an_absence()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, null, false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, null, false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));

        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("weak-identity")]
    public void Active_endpoint_without_a_strong_identity_cannot_rearm_the_selected_tv(string? unidentified)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        var stillActive = Snapshot(Display("tv", unidentified));
        Assert.Null(gate.Observe(true, selected, connected, false));

        Assert.Null(gate.Observe(true, selected, stillActive, false));
        Assert.Null(gate.Observe(true, selected, stillActive, true));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("weak-identity", false)]
    [InlineData(null, true)]
    public void A_new_unidentified_endpoint_cannot_prove_that_a_consumed_tv_was_disconnected(
        string? unidentified, bool interrupt)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("original-tv", Tv));
        var ambiguous = Snapshot(Display("unreadable-replacement", unidentified));
        var recovered = Snapshot(Display("final-tv", Tv));
        Assert.Null(gate.Observe(true, selected, connected, false));
        Assert.Null(gate.Observe(true, selected, ambiguous, true));
        if (interrupt) Assert.Null(gate.Observe(true, selected, null, false));
        Assert.Null(gate.Observe(true, selected, ambiguous, true));
        Assert.Null(gate.Observe(true, selected, ambiguous, true));
        Assert.Null(gate.Observe(true, selected, recovered, true));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selected, recovered, true));
    }

    [Fact]
    public void Resolving_an_ambiguous_endpoint_to_another_identity_starts_two_fresh_absences()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        var unidentified = Snapshot(Display("companion", null));
        var resolved = Snapshot(Display("companion", Other));
        Assert.Null(gate.Observe(true, selected, connected, false));
        Assert.Null(gate.Observe(true, selected, unidentified, false));
        Assert.Null(gate.Observe(true, selected, resolved, false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.False(gate.HasPendingFirstAppearance);

        Assert.Null(gate.Observe(true, selected, resolved, false));
        Assert.Null(gate.Observe(true, selected, resolved, false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Fact]
    public void Unidentified_sample_breaks_absence_but_a_true_disconnect_can_still_rearm()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var companion = Display("different-endpoint", null);
        var connected = Snapshot(companion, Display("tv", Tv));
        var off = Snapshot(companion);
        Assert.Null(gate.Observe(true, selected, connected, false));

        Assert.Null(gate.Observe(true, selected, off, false));
        Assert.Null(gate.Observe(true, selected, Snapshot(companion, Display("tv", null)), false));
        Assert.Null(gate.Observe(true, selected, off, false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));

        Assert.Null(gate.Observe(true, selected, off, false));
        Assert.Null(gate.Observe(true, selected, off, false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tv\n")]
    public void A_known_tv_with_an_unreadable_endpoint_does_not_rearm_even_with_an_active_companion(string? malformed)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        var ambiguous = Snapshot(Display(malformed!, Tv.ToLowerInvariant()));
        var repaired = Snapshot(Display("renamed-tv", Tv));
        Assert.Null(gate.Observe(true, selected, connected, false));

        Assert.Null(gate.Observe(true, selected, ambiguous, false));
        Assert.Null(gate.Observe(true, selected, ambiguous, true));
        Assert.Null(gate.Observe(true, selected, repaired, true));
        Assert.Null(gate.Observe(true, selected, repaired, true));

        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, repaired, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("renamed-tv", Tv),
            gate.Observe(true, selected, repaired, true));
    }

    [Fact]
    public void An_unreadable_endpoint_for_the_selected_tv_interrupts_a_pending_connection_witness()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display(" ", Tv)), true));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("weak-identity")]
    public void Active_row_with_neither_endpoint_nor_identity_cannot_rearm_or_confirm(string? identity)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var tv = Display("tv", Tv);
        var connected = Snapshot(tv);
        var unaddressable = Display(" ", identity);
        var ambiguousAbsence = Snapshot(unaddressable);
        Assert.Null(gate.Observe(true, selected, connected, false));

        // The unaddressable row may be the still-connected TV.
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, ambiguousAbsence, false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));

        // A genuine disconnect can still re-arm, but the incomplete
        // placement snapshot cannot turn a pending witness into a launch.
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        var ambiguousArrival = Snapshot(tv, unaddressable);
        Assert.Null(gate.Observe(true, selected, ambiguousArrival, true));
        Assert.Null(gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("weak-identity")]
    public void Fresh_match_rejects_an_unaddressable_active_row_but_not_valid_or_inactive_companions(string? identity)
    {
        var target = new PlayniteConnectedTvLaunchRequest("tv", Tv);
        var tv = Display("tv", Tv);
        var unaddressable = Display(" ", identity);
        Assert.True(PlayniteTvConnectionGate.Matches(Snapshot(tv, unaddressable with { Width = 0 }), target));
        Assert.True(PlayniteTvConnectionGate.Matches(Snapshot(tv, Display("companion", identity)), target));
        Assert.True(PlayniteTvConnectionGate.Matches(Snapshot(tv, Display(" ", Other)), target));
        Assert.False(PlayniteTvConnectionGate.Matches(Snapshot(tv, unaddressable), target));
    }

    [Fact]
    public void Unaddressable_active_row_at_the_final_read_cannot_reuse_a_cached_witness()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var tv = Display("tv", Tv);
        var connected = Snapshot(tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        var witness = Assert.IsType<PlayniteConnectedTvLaunchRequest>(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, Snapshot(tv, Display("", null)), true, confirmFirstRead: witness));
        Assert.Null(gate.Observe(true, selected, connected, true, confirmFirstRead: witness));
    }

    [Fact]
    public void Malformed_endpoint_for_a_different_display_does_not_block_a_selected_tv()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv), Display("", Other));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(new PlayniteConnectedTvLaunchRequest("tv", Tv), gate.Observe(true, selected, connected, true));
    }

    [Fact]
    public void Startup_toggle_or_selection_changes_while_already_connected_only_baseline()
    {
        var gate = new PlayniteTvConnectionGate();
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(false, Select(Tv), connected, true));
        Assert.Null(gate.Observe(true, Select(Tv), connected, true));
        Assert.Null(gate.Observe(true, Select(Tv), connected, true));
        Assert.Null(gate.Observe(true, Select(Tv, Other), connected, true));
        Assert.Null(gate.Observe(true, Select(Tv, Other), connected, true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Gaming_at_either_observation_never_retries_until_disconnected(bool firstIdle, bool secondIdle)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        Assert.Null(gate.Observe(true, selected, Snapshot(), true));
        Assert.Null(gate.Observe(true, selected, connected, firstIdle));
        Assert.Null(gate.Observe(true, selected, connected, secondIdle));
        Assert.Null(gate.Observe(true, selected, connected, true));
    }

    [Fact]
    public void Unknown_topology_or_changed_display_name_cannot_confirm_the_candidate()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        Assert.Null(gate.Observe(true, selected, Snapshot(), true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("tv", Tv)), true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("new-name", Tv)), true));
        Assert.Null(gate.Observe(true, selected, null, true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("new-name", Tv)), true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("new-name", Tv)), true));
    }

    [Fact]
    public void Incomplete_inventory_cannot_rearm_or_confirm_a_selected_TV()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var connected = Snapshot(Display("tv", Tv));
        var target = new PlayniteConnectedTvLaunchRequest("tv", Tv);

        Assert.Null(gate.Observe(true, selected, connected, false));
        var incomplete = Snapshot() with { InventoryIncomplete = true };
        Assert.Null(gate.Observe(true, selected, incomplete, false));
        Assert.Null(gate.Observe(true, selected, incomplete, false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Null(gate.Observe(true, selected, connected, true));

        Assert.False(PlayniteTvConnectionGate.Matches(connected with { InventoryIncomplete = true }, target));
        Assert.True(PlayniteTvConnectionGate.Matches(connected, target));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, connected, true));
        Assert.Equal(target, gate.Observe(true, selected, connected, true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Fresh_match_agrees_with_connection_gate_about_duplicate_active_endpoints(bool duplicate, bool inactive)
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv);
        var target = new PlayniteConnectedTvLaunchRequest("tv", Tv);
        var companion = Display(duplicate || inactive ? "DESKTOP" : "other", Other);
        if (inactive) companion = companion with { Width = 0 };
        var snapshot = Snapshot(Display("tv", Tv), companion);
        Assert.Null(gate.Observe(true, selected, Snapshot(), false));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("tv", Tv)), true));

        Assert.Equal(duplicate ? null : target, gate.Observe(true, selected, snapshot, true));
        Assert.Equal(!duplicate, PlayniteTvConnectionGate.Matches(snapshot, target));
    }

    [Fact]
    public void Simultaneous_selected_displays_and_duplicate_hardware_identity_do_not_start()
    {
        var gate = new PlayniteTvConnectionGate();
        ConsoleTvEntry[] selected = Select(Tv, Other);
        Assert.Null(gate.Observe(true, selected, Snapshot(), true));
        var both = Snapshot(Display("first", Tv), Display("second", Other));
        Assert.Null(gate.Observe(true, selected, both, true));
        Assert.Null(gate.Observe(true, selected, both, true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("first", Tv), Display("second", Tv)), true));
        Assert.Null(gate.Observe(true, selected, Snapshot(Display("first", Tv)), true));
    }

    [Fact]
    public async Task Boot_absence_bridges_an_attachment_before_first_enumeration_but_requires_two_live_reads()
    {
        var selection = Select(Tv);
        var absence = await ConsoleStartupTvProbe.RunAsync(new FakeConsoleTopologyProvider(Snapshot()),
            () => selection, ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 2);
        Assert.True(absence.TvAbsenceConfirmed);
        Assert.NotNull(absence.StartupAbsenceStarted);
        var current = Snapshot(Display("tv", Tv));
        var ordinary = new PlayniteTvConnectionGate();
        Assert.Null(ordinary.Observe(true, selection, current, false));
        Assert.Null(ordinary.Observe(true, selection, current, true));

        var bridged = new PlayniteTvConnectionGate();
        Assert.True(bridged.TrySeedStartupAbsence(absence, selection, current, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        Assert.False(bridged.HasPendingFirstAppearance);
        Assert.Null(bridged.Observe(true, selection, current, true));
        Assert.True(bridged.HasPendingFirstAppearance);
        Assert.NotNull(bridged.Observe(true, selection, current, true));
        Assert.Null(bridged.Observe(true, selection, current, true));
    }

    [Theory]
    [InlineData("late")]
    [InlineData("wall-age")]
    [InlineData("clock-back")]
    [InlineData("desktop-only")]
    [InlineData("ambiguous")]
    [InlineData("replaced")]
    [InlineData("empty")]
    [InlineData("weak")]
    [InlineData("unsupported")]
    [InlineData("simulated")]
    [InlineData("not-confirmed")]
    [InlineData("already-armed")]
    public async Task Startup_bridge_retires_old_uncertain_or_unowned_absence(string scenario)
    {
        var selection = Select(Tv);
        var absence = await ConsoleStartupTvProbe.RunAsync(new FakeConsoleTopologyProvider(Snapshot()),
            () => selection, ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 2);
        var current = Snapshot(Display("tv", Tv));
        var gate = new PlayniteTvConnectionGate();
        TimeSpan mono = TimeSpan.FromSeconds(1), wall = mono;
        switch (scenario)
        {
            case "late": mono = TimeSpan.FromSeconds(8); break;
            case "wall-age": wall = TimeSpan.FromMinutes(5); break;
            case "clock-back": mono = TimeSpan.FromTicks(-1); break;
            case "desktop-only": current = Snapshot(); break;
            case "ambiguous": current = Snapshot(Display("tv", Tv), Display("other", Tv)); break;
            case "replaced": selection = Select(Other); break;
            case "empty": selection = []; break;
            case "weak": selection = Select("win:desktop"); break;
            case "unsupported": current = current with { InventoryIncomplete = true }; break;
            case "simulated": absence = absence with { ReviewedSimulation = ConsoleTvSimulation.Mode.CurrentPrimary }; break;
            case "not-confirmed": absence = absence with { TvAbsenceConfirmed = false }; break;
            case "already-armed": gate.Observe(true, selection, current, canLaunch: false); break;
        }
        Assert.False(gate.TrySeedStartupAbsence(absence, selection, current, mono, wall));
        Assert.False(gate.HasPendingFirstAppearance);
    }

    [Fact]
    public async Task An_ambiguous_confirmation_cannot_reuse_the_boot_attachment_witness()
    {
        var selection = Select(Tv);
        var absence = await ConsoleStartupTvProbe.RunAsync(new FakeConsoleTopologyProvider(Snapshot()),
            () => selection, ConsoleTvSimulation.Mode.Off, (_, _) => Task.CompletedTask, () => false, maxProbes: 2);
        var current = Snapshot(Display("tv", Tv));
        var gate = new PlayniteTvConnectionGate();
        Assert.True(gate.TrySeedStartupAbsence(absence, selection, current, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        Assert.Null(gate.Observe(true, selection, current, true));
        Assert.True(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selection, Snapshot(Display("tv", Tv), Display("another", Tv)), true));
        Assert.False(gate.HasPendingFirstAppearance);
        Assert.Null(gate.Observe(true, selection, current, true));
    }

    [Fact]
    public void Startup_bridge_binds_one_boot_absence_and_never_dry_run_or_passive_retry()
    {
        static string Source(string leaf)
        {
            string relative = "src/PaRuX.App/MainWindow." + leaf + ".cs";
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            return File.ReadAllText(Path.Combine(root.FullName, relative));
        }
        var watch = Source("PlayniteTvConnection");
        var logon = Source("LogonStartup");
        var console = Source("ConsoleStartup");
        Assert.Contains("reviewedTopology, () => SettingsStore.Current.Data.ConsoleTvs", console);
        Assert.Contains("RememberStartupTvAbsence(probe, hotPlugPreference, reviewedTopology.Peer);", console);
        Assert.Contains("quick ? GamingCoreTopologyProvider.Provider : reviewedTopology", logon);
        Assert.Contains("if (!quick)\n            {\n                RememberStartupTvAbsence(probe, hotPlugPreference, reviewedTopology.Peer);", logon);
        Assert.Contains("Peer = await PlayniteClient.Current.AdmitConnectedTvCoreAsync(OwnsPeer, ct);", watch);
        Assert.Contains("TryReadReviewedCoreIdentity() == Peer", watch);
        Assert.Contains("ReadConnectedTvTopologyAsync(reviewed, OwnsPeer, ct)", watch);
        Assert.Contains("reviewedCore is null || PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore", watch);
        Assert.Contains("absence.Core == observationCore", watch);
        Assert.Contains("ReconcilePlayniteTvConnectionObserverCore(null)", watch);
        Assert.Contains("_initialWatcherAbsence = null;", watch);
        Assert.Contains("pending.Binding.MayCarryStartupAbsence(trigger, _tvConnectionGate.HasTvBaseline", watch);
        Assert.Contains("startupAbsence = pending.Absence;", watch);
        Assert.Contains("_probeStartupAbsence = null;", watch);
        Assert.Contains("TrySeedStartupAbsence(absence.Review, SettingsStore.Current.Data.ConsoleTvs, first", watch);
        Assert.Contains("!startupBridgeAdmitted || startupAbsence is { } held", watch);
        Assert.Contains("ownsAutomaticTv: OwnsProbe", watch);
    }
}
