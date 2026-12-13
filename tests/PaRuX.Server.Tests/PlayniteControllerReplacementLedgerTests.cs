using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteControllerReplacementLedgerTests
{
    private const string First = "11111111111111111111111111111111";
    private const string Second = "22222222222222222222222222222222";

    [Fact]
    public void Same_workload_has_no_replacement_without_exact_end_and_late_end_cannot_revoke_replacement()
    {
        var ledger = new ManualGamePadSessionLedger();
        var first = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(12, First, "first"));
        Assert.Null(ledger.TryRegisterPlaynite(12, Second, "second"));
        ledger.Finish(first.Identity with { CoreEpoch = Guid.NewGuid() }, exactExitConfirmed: true);
        Assert.Null(ledger.TryRegisterPlaynite(12, Second, "second"));
        ledger.Finish(first.Identity, exactExitConfirmed: true);
        var second = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(12, Second, "second"));
        Assert.Equal(first.Identity.CoreEpoch, second.Identity.CoreEpoch);
        Assert.True(second.Identity.Version > first.Identity.Version);
        Assert.Equal(ManualGamePadSessionStates.Active, ledger.Get(second.Identity)?.State);
        ledger.Finish(first.Identity, exactExitConfirmed: true);
        Assert.Equal(ManualGamePadSessionStates.Active, ledger.Get(second.Identity)?.State);
        Assert.Null(ledger.TryRegisterPlaynite(11, Second, "older workload"));
        Assert.Null(ledger.TryRegister(12, First, "manual cannot replace Playnite"));
    }

    [Fact]
    public void A_later_manual_workload_does_not_collide_with_an_earlier_playnite_replacement_receipt()
    {
        var ledger = new ManualGamePadSessionLedger();
        var first = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(12, First, "first"));
        ledger.Finish(first.Identity, exactExitConfirmed: true);
        var second = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(12, Second, "second"));
        ledger.Finish(second.Identity, exactExitConfirmed: true);

        var manual = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegister(13, First, "manual"));
        Assert.True(manual.Identity.Version > second.Identity.Version);
        ledger.Finish(manual.Identity, exactExitConfirmed: true);
        Assert.Null(ledger.TryRegister(13, First, "repeat manual"));
        Assert.Null(ledger.TryRegisterPlaynite(13, Second, "not a Playnite workload"));
        Assert.Null(ledger.TryRegisterPlaynite(12, Second, "obsolete workload"));
    }

    [Fact]
    public void Unknown_end_does_not_rearm_the_same_workload_even_if_a_late_end_is_reported()
    {
        var ledger = new ManualGamePadSessionLedger();
        var first = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(12, First, "first"));
        ledger.Finish(first.Identity, exactExitConfirmed: false);
        ledger.Finish(first.Identity, exactExitConfirmed: true);
        Assert.Null(ledger.TryRegisterPlaynite(12, Second, "second"));
        Assert.Equal(ManualGamePadSessionStates.Unknown, ledger.Get(first.Identity)?.State);
        Assert.NotNull(ledger.TryRegisterPlaynite(13, Second, "new workload"));
    }

    [Fact]
    public void Overflow_is_refused_without_restarting_receipt_order()
    {
        var ledger = new ManualGamePadSessionLedger();
        var last = Assert.IsType<ManualGamePadSessionReceipt>(ledger.TryRegisterPlaynite(long.MaxValue, First, "last"));
        ledger.Finish(last.Identity, exactExitConfirmed: true);
        Assert.Null(ledger.TryRegisterPlaynite(long.MaxValue, Second, "overflow"));
        Assert.Equal(ManualGamePadSessionStates.Ended, ledger.Get(last.Identity)?.State);
    }
}
