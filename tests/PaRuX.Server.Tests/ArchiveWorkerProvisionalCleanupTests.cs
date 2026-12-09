using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveWorkerProvisionalCleanupTests
{
    [Fact]
    public async Task Starting_a_stop_does_not_count_as_refusal_until_the_same_process_exits()
    {
        int stopped = 0, observed = 0;
        var result = await ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () => stopped++, () => ++observed > 1 ? ArchiveWorkerExitObservation.Exited : ArchiveWorkerExitObservation.Pending,
            CancellationToken.None);
        Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, result);
        Assert.Equal(1, stopped);
        Assert.Equal(2, observed);
    }

    [Fact]
    public async Task Cancelled_cleanup_without_exit_evidence_still_requests_stop_and_remains_unconfirmed()
    {
        int stopped = 0;
        var outcome = await ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () => stopped++, () => ArchiveWorkerExitObservation.Pending, new CancellationToken(canceled: true));
        Assert.Equal(1, stopped);
        Assert.Equal(ArchiveWorkerLaunchOutcome.Unconfirmed, outcome);
    }

    [Fact]
    public async Task A_probe_error_is_not_an_exit()
    {
        var refused = await ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () => { }, () => throw new IOException("Synthetic observation failure."), CancellationToken.None);
        Assert.Equal(ArchiveWorkerLaunchOutcome.Unconfirmed, refused);
    }

    [Fact]
    public async Task An_unknown_os_result_is_not_a_clean_refusal()
    {
        var refused = await ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () => { }, () => ArchiveWorkerExitObservation.Unknown, CancellationToken.None);
        Assert.Equal(ArchiveWorkerLaunchOutcome.Unconfirmed, refused);
    }

    [Fact]
    public async Task Termination_request_exception_does_not_override_a_positive_exit_observation()
    {
        var refused = await ArchiveWorkerProvisionalCleanup.StopAndObserveAsync(
            () => throw new IOException("Synthetic stop request failure."),
            () => ArchiveWorkerExitObservation.Exited, CancellationToken.None);
        Assert.Equal(ArchiveWorkerLaunchOutcome.RefusedCleanly, refused);
    }
}
