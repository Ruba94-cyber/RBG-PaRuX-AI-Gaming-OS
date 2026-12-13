namespace PaRuX.Server;

/// <summary>Point-in-time admission for an idle assistant stop; this policy does not stop or select a process.</summary>
internal static class PassiveMediaAssistantRelease
{
    // The retained handle authenticates the root only. No descendants are
    // admitted by that evidence, and success requires a positive root-exit observation.
    internal static bool StopRetainedRoot(Func<bool, bool> terminate, Func<bool> hasExited) =>
        terminate(false) && hasExited();

    internal static async Task<bool> TryStopAsync(Func<bool> stillOwned,
        Func<CancellationToken, Task> observeIdle, Func<Func<bool>, bool> stopExact,
        CancellationToken caller, CancellationToken budget)
    {
        // Ownership observation can block on process/port information. A
        // successful result is not permission if its caller or budget retired
        // while it was being observed.
        bool CanCommit()
        {
            caller.ThrowIfCancellationRequested();
            bool current = !budget.IsCancellationRequested && stillOwned();
            caller.ThrowIfCancellationRequested();
            return current && !budget.IsCancellationRequested;
        }

        if (!CanCommit()) return false;
        try { await observeIdle(budget).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return false; }
        catch (TimeoutException) { return false; }
        catch (TextRuntimeStateUnavailableException) { return false; }

        // The native implementation must recheck this fence with the exact
        // retained handle, immediately before committing its stop. Cancellation
        // after that point cannot undo the native operation or its result.
        return CanCommit() && stopExact(CanCommit);
    }
}
