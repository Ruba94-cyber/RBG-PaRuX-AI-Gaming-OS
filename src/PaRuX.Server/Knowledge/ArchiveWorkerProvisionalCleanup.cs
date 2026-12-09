namespace PaRuX.Server.Knowledge;

internal enum ArchiveWorkerExitObservation { Pending, Exited, Unknown }

/// <summary>Refusing a launch is not a clean refusal when a provisional child was already created.
/// Only a positive exit observation for the same retained process handle proves cleanup.</summary>
internal static class ArchiveWorkerProvisionalCleanup
{
    internal static async Task<ArchiveWorkerLaunchOutcome> StopAndObserveAsync(
        Action requestTermination, Func<ArchiveWorkerExitObservation> observe, CancellationToken deadline)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        try { requestTermination(); }
        catch (Exception) { } // A failed termination request is not an exit observation.

        try
        {
            while (true)
            {
                ArchiveWorkerExitObservation state = observe();
                if (state == ArchiveWorkerExitObservation.Exited)
                    return ArchiveWorkerLaunchOutcome.RefusedCleanly;
                if (state != ArchiveWorkerExitObservation.Pending || limit.IsCancellationRequested)
                    return ArchiveWorkerLaunchOutcome.Unconfirmed;
                try { await Task.Delay(15, limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (limit.IsCancellationRequested)
                {
                    // One final non-blocking check is permitted; never infer exit from the deadline.
                }
            }
        }
        catch (Exception) { return ArchiveWorkerLaunchOutcome.Unconfirmed; }
    }
}
