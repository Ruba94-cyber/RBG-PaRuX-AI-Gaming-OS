using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>What the post-release check could actually prove about the AI hard-off.</summary>
internal enum GamingVramReleaseOutcome
{
    /// <summary>Every PaRuX-owned inference process is gone and used VRAM stopped moving.</summary>
    Verified,
    /// <summary>PaRuX-owned processes are gone, but VRAM could not be measured or had not settled in time (degraded, honest).</summary>
    Unverified,
    /// <summary>A PaRuX-owned inference process is still alive after the bounded wait: the release failed.</summary>
    NotReleased
}

internal sealed record GamingVramReleaseReport(
    GamingVramReleaseOutcome Outcome,
    int? BeforeUsedMib,
    int? AfterUsedMib,
    IReadOnlyList<int> OwnedProcessesStillAlive,
    TimeSpan Waited,
    string Message)
{
    /// <summary>Signed change in used MiB on the same adapter; never attributed to any process.</summary>
    public long? ObservedUsedChangeMib =>
        Outcome == GamingVramReleaseOutcome.Verified && BeforeUsedMib is { } before && AfterUsedMib is { } after
            ? (long)after - before : null;
}

/// <summary>
/// Verifies, with a bounded wait, that a Gaming hard-off really released the GPU instead of trusting that a stop was
/// sent. Only PaRuX-owned processes are judged (a foreign process, including the game, may legitimately hold VRAM, so
/// total VRAM alone never fails the release). Pure and injectable: no hardware is needed to test it.
/// </summary>
internal static class GamingVramReleaseVerifier
{
    internal static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(250);
    internal const int DefaultToleranceMib = 96;

    internal static async Task<GamingVramSample?> ReadBaselineAsync(
        Func<CancellationToken, Task<GamingVramSample?>> sample, CancellationToken ct, TimeSpan? limit = null)
    {
        ct.ThrowIfCancellationRequested();
        TimeSpan maximum = limit ?? NvidiaSmiProbe.Timeout;
        if (maximum <= TimeSpan.Zero) return null;
        var clock = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(maximum);
        try
        {
            var observation = await SafeSampleAsync(sample, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return !budget.IsCancellationRequested && clock.Elapsed < maximum
                && observation is { IsValid: true } ? observation : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static async Task<GamingVramReleaseReport> VerifyAsync(
        GamingVramSample? baseline,
        Func<CancellationToken, Task<GamingVramSample?>> sampleAdapter,
        Func<IReadOnlyList<int>> ownedProcessesAlive,
        CancellationToken ct,
        TimeSpan? maxWait = null,
        TimeSpan? interval = null,
        int toleranceMib = DefaultToleranceMib)
    {
        TimeSpan limit = maxWait ?? DefaultMaxWait;
        TimeSpan step = interval ?? DefaultInterval;
        var watch = Stopwatch.StartNew();
        using var sampleBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sampleBudget.CancelAfter(limit > TimeSpan.Zero ? limit : TimeSpan.Zero);

        Guid? adapter = baseline is { IsValid: true } initial ? initial.Adapter : null;
        int? beforeUsedMib = adapter.HasValue ? baseline?.UsedMib : null;
        bool lostAdapter = false;
        int? previous = null;
        int? last = null;
        bool settled = false;
        bool finalObservation = false;
        IReadOnlyList<int> alive;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            alive = ownedProcessesAlive();
            if (alive.Count == 0)
            {
                int? current = null;
                if (!finalObservation && adapter.HasValue && !lostAdapter
                    && !sampleBudget.IsCancellationRequested && watch.Elapsed < limit)
                {
                    try
                    {
                        // The telemetry provider might overlook cancellation.
                        // Never let its awaited work hold up the Gaming transition.
                        var observation = await SafeSampleAsync(sampleAdapter, sampleBudget.Token)
                            .WaitAsync(sampleBudget.Token).ConfigureAwait(false);
                        if (observation is { IsValid: true } reading && reading.Adapter == adapter)
                            current = reading.UsedMib;
                        else
                            lostAdapter = true; // An interrupted cohort cannot adopt a new adapter or resume measurements.
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested
                        && sampleBudget.IsCancellationRequested)
                    {
                        // Our measurement deadline is an unknown sample, not a cancelled transition.
                    }
                }
                if (sampleBudget.IsCancellationRequested || watch.Elapsed >= limit) current = null;
                ct.ThrowIfCancellationRequested();
                last = current;
                settled = current is int used && previous is int before
                    && Math.Abs((long)used - before) <= toleranceMib;
                previous = current;

                if (current is null || settled || watch.Elapsed >= limit)
                {
                    // Confirm only a potential terminal result after the awaited
                    // probe. Earlier reads are not evidence of present ownership.
                    alive = ownedProcessesAlive();
                    if (alive.Count == 0) break;
                }
            }

            if (alive.Count > 0)
            {
                // No GPU probe can prove release while owned inference is alive.
                // Two observations from opposite sides of its lifetime cannot
                // prove that memory has remained stable since it stopped.
                previous = null;
                last = null;
                settled = false;
            }
            TimeSpan remaining = limit - watch.Elapsed;
            if (finalObservation || sampleBudget.IsCancellationRequested || remaining <= TimeSpan.Zero) break;
            finalObservation = step >= remaining;
            await Task.Delay(finalObservation ? remaining : step, ct).ConfigureAwait(false);
        }

        if (alive.Count > 0)
            return new GamingVramReleaseReport(GamingVramReleaseOutcome.NotReleased, beforeUsedMib, last, alive, watch.Elapsed,
                $"{alive.Count} PaRuX-owned inference process(es) were still running after {watch.Elapsed.TotalSeconds:0.#}s; the GPU was not released.");
        if (last is null)
            return new GamingVramReleaseReport(GamingVramReleaseOutcome.Unverified, beforeUsedMib, null, alive, watch.Elapsed,
                "PaRuX-owned inference processes exited, but GPU memory telemetry is unavailable so the release could not be measured.");
        if (!settled)
            return new GamingVramReleaseReport(GamingVramReleaseOutcome.Unverified, beforeUsedMib, last, alive, watch.Elapsed,
                "PaRuX-owned inference processes exited, but GPU memory was still changing when the bounded wait ended.");
        return new GamingVramReleaseReport(GamingVramReleaseOutcome.Verified, beforeUsedMib, last, alive, watch.Elapsed,
            "PaRuX-owned inference exited and measured used memory settled on the same NVIDIA adapter. The change is whole-card telemetry, not process attribution.");
    }

    private static async Task<GamingVramSample?> SafeSampleAsync(Func<CancellationToken, Task<GamingVramSample?>> sample, CancellationToken ct)
    {
        try { return await sample(ct).ConfigureAwait(false); }
        // Distinguish cancellation of our measurement from a provider-local abort.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
