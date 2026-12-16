namespace PaRuX.Server;

/// <summary>Point-in-time admission for an idle assistant stop; this policy does not stop or select a process.</summary>
internal static class PassiveMediaAssistantRelease
{
    // The retained handle authenticates the root only. No descendants are
    // admitted by that evidence, and success requires a positive root-exit observation.
    internal static bool StopRetainedRoot(Func<bool, bool> terminate, Func<bool> hasExited) =>
        terminate(false) && hasExited();

    internal enum Observation { Unavailable, Idle, Busy }
    internal enum StopOutcome { Unconfirmed, DeferredBusy, Exited }

    internal static async Task<bool> TryStopAsync(Func<bool> stillOwned,
        Func<CancellationToken, Task> observeIdle, Func<Func<bool>, bool> stopExact,
        CancellationToken caller, CancellationToken budget) =>
        await ObserveAndTryStopAsync(stillOwned, async token =>
        {
            await observeIdle(token).ConfigureAwait(false);
            return Observation.Idle;
        }, stopExact, caller, budget).ConfigureAwait(false) == StopOutcome.Exited;

    internal static async Task<StopOutcome> ObserveAndTryStopAsync(Func<bool> stillOwned,
        Func<CancellationToken, Task<Observation>> observe, Func<Func<bool>, bool> stopExact,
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

        if (!CanCommit()) return StopOutcome.Unconfirmed;
        Observation observed;
        try { observed = await observe(budget).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { return StopOutcome.Unconfirmed; }
        catch (TimeoutException) { return StopOutcome.Unconfirmed; }
        catch (TextRuntimeStateUnavailableException) { return StopOutcome.Unconfirmed; }

        if (!CanCommit()) return StopOutcome.Unconfirmed;
        if (observed == Observation.Busy) return StopOutcome.DeferredBusy;
        if (observed != Observation.Idle) return StopOutcome.Unconfirmed;
        // The native implementation rechecks this fence with the exact
        // retained handle. An attempted stop cannot become a retry.
        return stopExact(CanCommit) ? StopOutcome.Exited : StopOutcome.Unconfirmed;
    }
}
