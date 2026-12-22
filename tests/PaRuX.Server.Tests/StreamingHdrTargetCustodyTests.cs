using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StreamingHdrTargetCustodyTests
{
    private const string Alias = @"\\?\DISPLAY#TST0001#same-instance#{fixture}";
    private const string Replacement = @"\\?\DISPLAY#TST0001#other-instance#{fixture}";

    [Theory]
    [InlineData(Alias, Alias, "journal", true)]
    [InlineData(Alias, "\\\\?\\display#tst0001#same-instance#{fixture}", "journal", true)]
    [InlineData(Alias, Replacement, "journal", false)]
    [InlineData(Replacement, Replacement, "other-monitor", false)]
    [InlineData(Alias, Alias, null, false)]
    [InlineData(Alias, null, "journal", false)]
    [InlineData(null, Replacement, "journal", false)]
    [InlineData("short alias", "short alias", "journal", false)]
    public void Exact_ccd_monitor_interface_and_existing_stable_identity_are_both_required(
        string? alias, string? target, string? computedStableId, bool allowed)
    {
        int identify = 0;
        Assert.Equal(allowed, GamingHdrDisplayProbe.MatchesJournalMonitor("journal", alias, target, admitted =>
        {
            identify++;
            Assert.Equal(alias, admitted);
            return computedStableId;
        }));
        Assert.Equal(alias is not null && alias.StartsWith(@"\\?\DISPLAY#", StringComparison.Ordinal) &&
            string.Equals(alias, target, StringComparison.OrdinalIgnoreCase) ? 1 : 0, identify);
    }

    [Fact]
    public void A_full_fixed_width_interface_buffer_is_not_used_as_a_monitor_identity()
    {
        string possiblyTruncated = Alias.PadRight(127, '0');
        Assert.False(GamingHdrDisplayProbe.MatchesJournalMonitor("journal", possiblyTruncated, possiblyTruncated,
            _ => throw new InvalidOperationException("No identity read for a potentially truncated interface")));
    }

    [Theory]
    [InlineData("complete", true, 1)]
    [InlineData("settles", true, 1)]
    [InlineData("replacement before write", false, 0)]
    [InlineData("same target tuple but missing monitor path", false, 0)]
    [InlineData("external setting change", false, 0)]
    [InlineData("external setting changes during final binding", false, 0)]
    [InlineData("driver refuses", false, 1)]
    [InlineData("replacement during readback", false, 1)]
    [InlineData("unchanged", true, 0)]
    [InlineData("never settles", false, 1)]
    public void The_inert_hdr_transport_keeps_exact_target_and_expected_state(
        string scenario, bool accepted, int expectedWrites)
    {
        var current = (adapter: 13, target: 5);
        var replacement = (adapter: 21, target: 7);
        int resolutions = 0, reads = 0, writes = 0, pauses = 0;
        string? actual = "off";
        (int adapter, int target)? Resolve()
        {
            int attempt = ++resolutions;
            if (scenario == "replacement before write" && attempt == 3) return replacement;
            if (scenario == "external setting changes during final binding" && attempt == 3) actual = "on";
            if (scenario == "same target tuple but missing monitor path" && attempt == 2) return null;
            if (scenario == "replacement during readback" && attempt == 5) return replacement;
            return current;
        }

        string? Read((int adapter, int target) identity)
        {
            Assert.Equal(current, identity);
            if (++reads == 2 && scenario == "external setting change") actual = "on";
            return actual;
        }

        bool Write((int adapter, int target) identity, string value)
        {
            Assert.Equal(current, identity);
            Assert.Equal("on", value);
            writes++;
            if (scenario == "driver refuses") return false;
            if (scenario is not ("settles" or "never settles")) actual = value;
            return true;
        }

        void Pause()
        {
            pauses++;
            if (scenario == "settles") actual = "on";
        }

        Assert.Equal(accepted, GamingHdrDisplayProbe.TryChangeHdrOnSameTarget("off",
            scenario == "unchanged" ? "off" : "on", Resolve,
            (a, b) => a == b, Read, Write, Pause));
        Assert.Equal(expectedWrites, writes);
        if (scenario == "never settles") Assert.Equal(20, pauses);
        if (scenario == "settles") Assert.Equal(1, pauses);
    }
}
