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
