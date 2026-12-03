namespace PaRuX.Server;

/// <summary>
/// One conservative, measured retry for the exclusive Corporate model-load preflight. The caller supplies the
/// same model admission check; owned retrieval release is not itself evidence of additional available RAM.
/// </summary>
internal static class CorporateMemoryPreflightRecovery
{
    internal static readonly TimeSpan ObservationDelay = TimeSpan.FromMilliseconds(150);

    internal static async Task<HardwareFitEstimate?> RetryOnceAsync(
        HardwareFitEstimate? measuredFit,
        Func<int> releaseIdleRetrieval,
        Func<CancellationToken, Task<HardwareFitEstimate?>> rereadSameModel,
        CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ct.ThrowIfCancellationRequested();
        if (measuredFit is not { Compatible: false, NeededMib: > 0 and < double.PositiveInfinity } ||
            !double.IsFinite(measuredFit.AvailableMib) || measuredFit.AvailableMib < 0)
            return measuredFit;

        int released;
        try { released = releaseIdleRetrieval(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            ct.ThrowIfCancellationRequested();
            System.Diagnostics.Trace.TraceWarning("Corporate model preflight idle retrieval reclaim skipped: " + ex.GetType().Name);
            return measuredFit;
        }
        ct.ThrowIfCancellationRequested();
        if (released <= 0) return measuredFit;

        await (delay ?? Task.Delay)(ObservationDelay, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        HardwareFitEstimate? refreshed = await rereadSameModel(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return refreshed ?? measuredFit;
    }
}
