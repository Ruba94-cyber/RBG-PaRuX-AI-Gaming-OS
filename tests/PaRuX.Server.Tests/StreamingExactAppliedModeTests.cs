using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StreamingExactAppliedModeTests : IDisposable
{
    private static readonly DisplayModeEntry Previous = new(1920, 1080, 60, 32, -40, 100);
    private static readonly DisplayModeEntry OriginalTarget = new(3840, 2160, 60, 32, -40, 100);
    private static readonly DisplayModeEntry DriverReplacement = new(3840, 2160, 120, 32, -40, 100);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-streaming-mode-receipt-");
    private readonly Fixture _api = new();
    private const string Stable = "fixture-tv-A";
    private const string Request = "3840x2160";
    private static DisplayJournalEntry Proposed => new("receipt", DisplayChangeKind.Resolution, "D1",
        "1920,1080,60,32,-40,100", Request, DateTime.UnixEpoch, StreamingModeService.JournalOwner, Stable);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Later_inventory_cannot_attribute_the_replacement_mode_to_this_session(bool legacy)
    {
        var controller = Controller();
        var journal = Journal();
        DisplayJournalEntry entry = legacy ? Proposed : Prepared(controller);
        journal.Begin(entry);
        if (!legacy) Assert.True(journal.ConfirmObservedMode(entry));
        _api.Now = DriverReplacement;
        _api.Modes = [Previous, DriverReplacement]; // Today's requested-resolution ranking matches the user's mode.

        DisplayRecoveryReport result = journal.RecoverAfterCrash(controller, StreamingModeService.JournalOwner);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Restored);
        Assert.Equal(entry with { AppliedModeObserved = !legacy }, Assert.Single(journal.Pending()));
        Assert.Equal(DriverReplacement, _api.Now);
        Assert.Equal(0, _api.Writes);
    }

    [Fact]
    public void Confirmed_exact_mode_can_restore_even_if_its_old_mode_inventory_changed()
    {
        var controller = Controller();
        var journal = Journal();
        var entry = Prepared(controller);
        journal.Begin(entry);
        Assert.True(journal.ConfirmObservedMode(entry));
        _api.Now = OriginalTarget;
        _api.Modes = [Previous, DriverReplacement]; // The previous mode is still safe; target proof comes from the journal.
        DisplayRecoveryReport result = journal.RecoverAfterCrash(controller, StreamingModeService.JournalOwner);
        Assert.Equal(1, result.Restored);
        Assert.Empty(journal.Pending());
        Assert.Equal(Previous, _api.Now);
        Assert.Equal(1, _api.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Request_without_actual_readback_never_undoes_a_matching_mode_but_already_original_can_clear(bool legacy)
    {
        var controller = Controller();
        var journal = Journal();
        journal.Begin(legacy ? Proposed : Prepared(controller));
        _api.Now = OriginalTarget;
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Single(journal.Pending());
        Assert.Equal(0, _api.Writes);

        _api.Now = Previous;
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Restored);
        Assert.Empty(journal.Pending());
        Assert.Equal(0, _api.Writes);
    }

    [Theory]
    [InlineData("before-test")]
    [InlineData("during-test")]
    public void Inventory_drift_never_commits_a_mode_different_from_the_write_ahead_target(string change)
    {
        var controller = Controller();
        var entry = Prepared(controller);
        if (change == "before-test") _api.Modes = [Previous, DriverReplacement];
        else _api.AtTest = () => _api.Modes = [Previous, DriverReplacement];
        Assert.False(controller.ApplyJournaled(entry));
        Assert.Equal(Previous, _api.Now);
        Assert.Equal(0, _api.Writes);
    }

    [Fact]
    public void Driver_position_drift_during_apply_does_not_confirm_the_owned_target()
    {
        var controller = Controller();
        var entry = Prepared(controller);
        _api.PositionAfterWrite = (Previous.X + 1, Previous.Y);
        Assert.False(controller.ApplyJournaled(entry));
        Assert.Equal(1, _api.Writes);
        Assert.Equal(OriginalTarget with { X = Previous.X + 1 }, _api.Now);
        var journal = Journal();
        journal.Begin(entry);
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(1, _api.Writes);
        Assert.False(Assert.Single(journal.Pending()).AppliedModeObserved);
    }

    [Fact]
    public void Matching_previous_resolution_without_its_position_is_not_restored()
    {
        var controller = Controller();
        var entry = Prepared(controller);
        var journal = Journal();
        journal.Begin(entry);
        Assert.True(journal.ConfirmObservedMode(entry));
        _api.Now = Previous with { Y = Previous.Y + 1 };
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(0, _api.Writes);
        Assert.Single(journal.Pending());
    }

    [Fact]
    public void Readback_cannot_seal_a_replacement_with_the_same_id()
    {
        var controller = Controller();
        var entry = Prepared(controller);
        var journal = Journal();
        journal.Begin(entry);
        Assert.True(journal.CompleteNewestExact(entry));
        var replacement = entry with { CreatedUtc = entry.CreatedUtc.AddTicks(1) };
        journal.Begin(replacement);
        Assert.False(journal.ConfirmObservedMode(entry));
        Assert.Equal(replacement, Assert.Single(journal.Pending()));
    }

    [Fact]
    public void Confirmed_mode_restores_only_the_original_stable_tv_when_the_old_alias_is_reused()
    {
        GamingDisplayModeDto Monitor(string name, string stable) =>
            new(name, true, Previous.X, Previous.Y, Previous.Width, Previous.Height, Previous.RefreshRateHz) { StableId = stable };
        var monitors = new[] { Monitor("D1", Stable) };
        var controller = new WindowsStreamingDisplayController(_api, new GamingDisplayTopologyService(() => monitors));
        var entry = Prepared(controller);
        var journal = Journal();
        journal.Begin(entry);
        Assert.True(journal.ConfirmObservedMode(entry));
        _api.Now = OriginalTarget;
        monitors = [Monitor("D1", "fixture-tv-B")];
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(0, _api.Writes);
        monitors = [Monitor("D1", "fixture-tv-B"), Monitor("D2", Stable)];
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Restored);
        Assert.Equal("D2", _api.LastWrittenAlias);
        Assert.Equal(Previous, _api.Now);
    }

    [Fact]
    public void Position_mismatch_during_restore_never_consumes_the_receipt_or_retries_the_write()
    {
        var controller = Controller();
        var entry = Prepared(controller);
        var journal = Journal();
        journal.Begin(entry);
        Assert.True(journal.ConfirmObservedMode(entry));
        _api.Now = OriginalTarget;
        _api.PositionAfterWrite = (Previous.X + 1, Previous.Y);
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(entry with { AppliedModeObserved = true }, Assert.Single(journal.Pending()));
        Assert.Equal(1, _api.Writes);
    }

    [Fact]
    public async Task Display_identity_lost_in_the_apply_readback_cannot_seal_or_later_undo_the_mode()
    {
        string stable = Stable;
        var topology = new GamingDisplayTopologyService(() =>
            [new GamingDisplayModeDto("D1", true, Previous.X, Previous.Y, Previous.Width, Previous.Height,
                Previous.RefreshRateHz) { StableId = stable }]);
        var controller = new WindowsStreamingDisplayController(_api, topology);
        var journal = Journal();
        var service = new StreamingModeService(new RunningHost(), controller, journal, TimeSpan.FromSeconds(2),
            () => StreamingModeService.FromTopology(topology.Snapshot()));
        _api.AtRead = () => { if (_api.Writes != 0) stable = "replacement-tv"; };

        var started = await service.StartAsync(new StreamingStartRequest(false,
            new("D1", DisplayChangeKind.Resolution, Request, Stable), true), default);
        Assert.Equal(StreamingState.Failed, started.State);
        var tentative = Assert.Single(journal.Pending());
        Assert.False(tentative.AppliedModeObserved);
        Assert.Equal("3840,2160,60,32,-40,100", tentative.ExpectedAppliedMode);
        Assert.Equal(1, _api.Writes);

        _api.AtRead = null;
        stable = Stable;
        Assert.Equal(StreamingState.Failed, (await service.StopAsync()).State);
        Assert.Equal(tentative, Assert.Single(journal.Pending()));
        Assert.Equal(1, _api.Writes);
    }

    [Fact]
    public void Strict_name_only_mode_can_restore_but_an_alias_that_now_has_a_stable_identity_cannot()
    {
        string? learnedIdentity = null;
        var topology = new GamingDisplayTopologyService(() =>
            [new GamingDisplayModeDto("D1", true, Previous.X, Previous.Y, Previous.Width, Previous.Height,
                Previous.RefreshRateHz) { StableId = learnedIdentity }]);
        var controller = new WindowsStreamingDisplayController(_api, topology);
        var entry = Assert.IsType<DisplayJournalEntry>(controller.PrepareJournaled(Proposed with { StableId = null }));
        var journal = Journal();
        journal.Begin(entry);
        Assert.True(controller.ApplyJournaled(entry));
        Assert.True(journal.ConfirmObservedMode(entry));
        learnedIdentity = "new-detectable-target";
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Failed);
        Assert.Equal(1, _api.Writes);
        learnedIdentity = null;
        Assert.Equal(1, journal.RecoverAfterCrash(controller).Restored);
        Assert.Equal(2, _api.Writes);
    }

    private sealed class RunningHost : IStreamingHost
    {
        public SunshineProbe ProbeSunshine() => new(true, true);
        public Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct) => throw new InvalidOperationException("No launch");
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle handle, CancellationToken ct) => throw new InvalidOperationException("No stop");
    }

    private WindowsStreamingDisplayController Controller() =>
        new(_api, new GamingDisplayTopologyService(() => [new GamingDisplayModeDto("D1", true, Previous.X, Previous.Y,
                Previous.Width, Previous.Height, Previous.RefreshRateHz) { StableId = Stable }]),
            _ => throw new InvalidOperationException("No HDR probe"),
            (_, _, _, _) => throw new InvalidOperationException("No HDR mutation"));

    private static DisplayJournalEntry Prepared(WindowsStreamingDisplayController controller)
    {
        var entry = Assert.IsType<DisplayJournalEntry>(controller.PrepareJournaled(Proposed));
        Assert.Equal("3840,2160,60,32,-40,100", entry.ExpectedAppliedMode);
        Assert.False(entry.AppliedModeObserved);
        return entry;
    }

    private DisplayChangeJournal Journal() => new(Path.Combine(_root.FullName, "journal.json"));

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Fixture : IDisplayModeApi
    {
        public DisplayModeEntry Now = Previous;
        public DisplayModeEntry[] Modes = [Previous, OriginalTarget, DriverReplacement];
        public int Writes;
        public string? LastWrittenAlias;
        public Action? AtTest;
        public Action? AtRead;
        public (int X, int Y)? PositionAfterWrite;
        public DisplayModeEntry? Current(string displayId) { AtRead?.Invoke(); return Now; }
        public IReadOnlyList<DisplayModeEntry> Supported(string displayId) => Modes;
        public bool Test(string displayId, DisplayModeEntry mode) { AtTest?.Invoke(); return true; }
        public bool ApplyTemporary(string displayId, DisplayModeEntry mode)
        {
            Writes++;
            LastWrittenAlias = displayId;
            Now = PositionAfterWrite is { } p ? mode with { X = p.X, Y = p.Y } : mode;
            return true;
        }
        public bool ApplyPermanent(string displayId, DisplayModeEntry mode) =>
            throw new InvalidOperationException("No permanent display mutation");
    }
}
