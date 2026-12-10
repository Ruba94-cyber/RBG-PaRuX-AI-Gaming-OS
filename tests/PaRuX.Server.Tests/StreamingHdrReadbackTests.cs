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

        private bool Write(string alias, string expected, string requested)
        {
            Assert.Equal(_alias, alias);
            Assert.Equal(Value, expected);
            Writes++;
            Value = requested;
            return true;
        }
    }

    private static DisplayJournalEntry Entry() => new("receipt", DisplayChangeKind.Hdr, "D1", "off", "on",
        DateTime.UnixEpoch, StreamingModeService.JournalOwner, "tvA");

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
        f.DuringRead = () => { if (f.Writes == 1) f.Interrupt(incomplete); };

        Assert.False(f.Controller.ApplyJournaled(Entry()));
        Assert.Equal("on", f.Value); // Setter did run, but cannot prove completion.
        Assert.Equal(1, f.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Recovery_preserves_receipt_until_post_write_read_is_bound_to_the_same_monitor(bool incomplete)
    {
        var f = new Fixture { Value = "on" };
        var journal = new DisplayChangeJournal(Path.Combine(_dir, "display.json"));
        var entry = Entry();
        journal.Begin(entry);
        f.DuringRead = () => { if (f.Writes == 1) f.Interrupt(incomplete); };

        Assert.Equal(1, journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner).Failed);
        Assert.Equal(entry, Assert.Single(journal.Pending()));
        Assert.Equal("off", f.Value);
        Assert.Equal(1, f.Writes);

        f.DuringRead = null;
        f.ReconnectAtAnotherAlias();
        var report = journal.RecoverAfterCrash(f.Controller, StreamingModeService.JournalOwner);
        Assert.Equal(1, report.Restored);
        Assert.True(report.Clean);
        Assert.Empty(journal.Pending());
        Assert.Equal(1, f.Writes); // Already restored, so recovery performs no second write.
    }
}
