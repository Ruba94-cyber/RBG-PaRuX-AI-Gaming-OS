using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>One opt-in retry for AUTO selection. This cannot make a model fit by itself:
/// a fresh estimate after an owned idle-cache release is still mandatory.</summary>
internal static class RoutingRetrievalMemoryRecovery
{
    internal static async Task<bool> WaitForFreshFitAsync(bool allowReclaim, bool sampleUsable,
        IReadOnlyList<CandidateEvidenceDto> candidates, Func<int> releaseOwnedIdleCaches,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!allowReclaim || !sampleUsable || candidates.Count == 0 ||
            candidates.Any(candidate => candidate.HardwareCompatible == true))
            return false;

        int released;
        try { released = releaseOwnedIdleCaches(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ct.ThrowIfCancellationRequested();
            System.Diagnostics.Trace.TraceWarning("AUTO retrieval memory reclaim skipped: " + ex.GetType().Name);
            return false;
        }
        ct.ThrowIfCancellationRequested();
        if (released <= 0) return false;

        await (delay ?? Task.Delay)(CorporateMemoryPreflightRecovery.ObservationDelay, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return true;
    }
}
