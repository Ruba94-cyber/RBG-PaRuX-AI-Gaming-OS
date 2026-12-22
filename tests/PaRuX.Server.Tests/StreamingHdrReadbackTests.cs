using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Inert HDR-only transaction fixtures; neither the Windows mode API nor native HDR is invoked.</summary>
public sealed class StreamingHdrReadbackTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-hdr-readback-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private sealed class UntouchedModes : IDisplayModeApi
    {
        public DisplayModeEntry? Current(string displayId) => throw new NotSupportedException();
        public IReadOnlyList<DisplayModeEntry> Supported(string displayId) => throw new NotSupportedException();
        public bool Test(string displayId, DisplayModeEntry mode) => throw new NotSupportedException();
        public bool ApplyTemporary(string displayId, DisplayModeEntry mode) => throw new NotSupportedException();
        public bool ApplyPermanent(string displayId, DisplayModeEntry mode) => throw new NotSupportedException();
    }

    private sealed class Fixture
    {
        private string _stable = "tvA";
        private bool _incomplete;
        private string _alias = "D1";
        public string Value = "off";
        public int Writes;
        public Action? DuringRead;
        public Action? DuringWriteAdmission;
        public WindowsStreamingDisplayController Controller { get; }

        public Fixture()
        {
            var topology = new GamingDisplayTopologyService(() => new GamingDisplayTopologyService.TopologyRead(
                new[] { new GamingDisplayModeDto(_alias, true, 0, 0, 1920, 1080, 60) { StableId = _stable } },
                _incomplete));
            Controller = new(new UntouchedModes(), topology, Read, Write);
        }

        public void Interrupt(bool incomplete)
        {
            if (incomplete) _incomplete = true;
            else _stable = "different-tv";
        }

        public void ReconnectAtAnotherAlias()
        {
            _incomplete = false;
            _stable = "tvA";
            _alias = "D2";
        }

        private string? Read(string alias)
        {
            Assert.Equal(_alias, alias);
            DuringRead?.Invoke();
            return Value;
        }

        private bool Write(string alias, string stable, string expected, string requested)
        {
            DuringWriteAdmission?.Invoke();
            Assert.Equal(_alias, alias);
            if (!string.Equals(stable, _stable, StringComparison.OrdinalIgnoreCase)) return false;
            Assert.Equal(Value, expected);
            Writes++;
            Value = requested;
            return true;
        }
    }

    private static DisplayJournalEntry Entry() => new("receipt", DisplayChangeKind.Hdr, "D1", "off", "on",
        DateTime.UnixEpoch, StreamingModeService.JournalOwner, "tvA");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_setter_never_receives_authority_to_mutate_a_replacement_at_the_same_alias(bool restoring)
    {
        var f = new Fixture();
        var prepared = Assert.IsType<DisplayJournalEntry>(f.Controller.PrepareJournaled(Entry()));
        var journal = new DisplayChangeJournal(Path.Combine(_dir, "display.json"));
        journal.Begin(prepared);
        if (restoring)
        {
            Assert.True(f.Controller.ApplyJournaled(prepared));
            Assert.True(journal.ConfirmObservedMode(prepared));
        }
        f.DuringWriteAdmission = () => f.Interrupt(incomplete: false);
        if (restoring)
            Assert.Equal(1, journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner).Failed);
        else
            Assert.False(f.Controller.ApplyJournaled(prepared));
        Assert.Equal(restoring ? 1 : 0, f.Writes);
        Assert.Equal(restoring ? "on" : "off", f.Value);
        Assert.Equal(restoring, Assert.Single(journal.Pending()).AppliedModeObserved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Read_baseline_does_not_attest_a_state_across_monitor_change(bool incomplete)
    {
        var f = new Fixture();
        Assert.Equal("off", f.Controller.Read("D1", DisplayChangeKind.Hdr));
        f.DuringRead = () => f.Interrupt(incomplete);
        Assert.Null(f.Controller.Read("D1", DisplayChangeKind.Hdr));
        Assert.Equal(0, f.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_cannot_complete_if_monitor_changes_inside_post_write_read(bool incomplete)
    {
        var f = new Fixture();
        var entry = Assert.IsType<DisplayJournalEntry>(f.Controller.PrepareJournaled(Entry()));
        f.DuringRead = () => { if (f.Writes == 1) f.Interrupt(incomplete); };

        Assert.False(f.Controller.ApplyJournaled(entry));
        Assert.Equal("on", f.Value); // Setter did run, but cannot prove completion.
        Assert.Equal(1, f.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recovery_preserves_receipt_until_post_write_read_is_bound_to_the_same_monitor(bool incomplete)
    {
        var f = new Fixture();
        var journal = new DisplayChangeJournal(Path.Combine(_dir, "display.json"));
        var prepared = Assert.IsType<DisplayJournalEntry>(f.Controller.PrepareJournaled(Entry()));
        journal.Begin(prepared);
        Assert.True(f.Controller.ApplyJournaled(prepared));
        Assert.True(journal.ConfirmObservedMode(prepared));
        var entry = Assert.Single(journal.Pending());
        f.DuringRead = () => { if (f.Writes == 2) f.Interrupt(incomplete); };

        Assert.Equal(1, journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner).Failed);
        Assert.Equal(entry, Assert.Single(journal.Pending()));
        Assert.Equal("off", f.Value);
        Assert.Equal(2, f.Writes);

        f.DuringRead = null;
        f.ReconnectAtAnotherAlias();
        var report = journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner);
        Assert.Equal(1, report.Restored);
        Assert.True(report.Clean);
        Assert.Empty(journal.Pending());
        Assert.Equal(2, f.Writes); // Already restored, so recovery performs no second restore write.
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Requested_hdr_state_does_not_authorize_rollback_without_an_observed_receipt(bool legacy)
    {
        var f = new Fixture();
        var journal = new DisplayChangeJournal(Path.Combine(_dir, "display.json"));
        var entry = legacy ? Entry() : Assert.IsType<DisplayJournalEntry>(f.Controller.PrepareJournaled(Entry()));
        journal.Begin(entry);
        f.Value = "on"; // A user/driver changed the setting; PaRuX did not call a setter.

        Assert.Equal(1, journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner).Failed);
        Assert.Equal(entry, Assert.Single(journal.Pending()));
        Assert.Equal(0, f.Writes);
        Assert.Equal("on", f.Value);

        f.Value = "off";
        Assert.True(journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner).Clean);
        Assert.Empty(journal.Pending());
        Assert.Equal(0, f.Writes); // Exact observed baseline permits no-write cleanup.
    }

    [Fact]
    public void A_prepared_no_op_requires_exact_readback_but_never_calls_the_setter()
    {
        var f = new Fixture();
        var entry = Assert.IsType<DisplayJournalEntry>(
            f.Controller.PrepareJournaled(Entry() with { AppliedValue = "off" }));
        Assert.True(f.Controller.ApplyJournaled(entry));
        Assert.Equal(0, f.Writes);
    }

    [Fact]
    public void A_late_hdr_readback_without_its_original_identity_stays_unconfirmed_after_reconnect()
    {
        var f = new Fixture();
        var journal = new DisplayChangeJournal(Path.Combine(_dir, "display.json"));
        var entry = Assert.IsType<DisplayJournalEntry>(f.Controller.PrepareJournaled(Entry()));
        journal.Begin(entry);
        f.DuringRead = () => { if (f.Writes > 0) f.Interrupt(incomplete: false); };
        Assert.False(f.Controller.ApplyJournaled(entry));
        f.DuringRead = null;
        f.ReconnectAtAnotherAlias();

        var pending = journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner);
        Assert.Equal(1, pending.Failed);
        Assert.Equal(entry, Assert.Single(journal.Pending()));
        Assert.Equal(1, f.Writes);
        Assert.Equal("on", f.Value);
    }

}
