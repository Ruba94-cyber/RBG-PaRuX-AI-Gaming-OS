using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
    /// <summary>MiB freed on the card between the baseline and the final sample; null when either is unknown.</summary>
    public long? ReleasedMib => BeforeUsedMib is { } b && AfterUsedMib is { } a ? Math.Max(0, (long)b - a) : null;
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

    internal static async Task<GamingVramReleaseReport> VerifyAsync(
        int? beforeUsedMib,
        Func<CancellationToken, Task<int?>> sampleUsedMib,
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
                if (!finalObservation && !sampleBudget.IsCancellationRequested && watch.Elapsed < limit)
                {
                    try
                    {
                        // The telemetry provider might overlook cancellation.
                        // Never let its awaited work hold up the Gaming transition.
                        current = await SafeSampleAsync(sampleUsedMib, sampleBudget.Token)
                            .WaitAsync(sampleBudget.Token).ConfigureAwait(false);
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
        long? freed = beforeUsedMib is { } b ? Math.Max(0, (long)b - last.Value) : null;
        return new GamingVramReleaseReport(GamingVramReleaseOutcome.Verified, beforeUsedMib, last, alive, watch.Elapsed,
            freed is { } f
                ? $"PaRuX-owned inference exited and GPU memory settled; about {f} MiB was released."
                : "PaRuX-owned inference exited and GPU memory settled.");
    }

    private static async Task<int?> SafeSampleAsync(Func<CancellationToken, Task<int?>> sample, CancellationToken ct)
    {
        try { return await sample(ct).ConfigureAwait(false); }
        // Distinguish cancellation of our measurement from a provider-local abort.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}
