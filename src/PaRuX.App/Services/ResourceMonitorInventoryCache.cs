using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Short-lived desktop observation only, never runtime routing authority.</summary>
internal sealed class ResourceMonitorInventoryCache(
    Func<CancellationToken, Task<RuntimeManagerHardwareStatus>> observe, TimeProvider time)
{
    private static readonly TimeSpan InventoryTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Observation? _previous;

    private sealed record Observation(RuntimeManagerHardwareStatus? Status, long CompletedAt);

    private bool IsFresh(Observation observation, TimeSpan duration)
    {
        long now = time.GetTimestamp();
        return now >= observation.CompletedAt && time.GetElapsedTime(observation.CompletedAt, now) < duration;
    }

    internal async Task<RuntimeManagerHardwareStatus?> GetAsync(CancellationToken ct)
    {
        // Publish the status and its monotonic sample tick as a single reference.
        if (Volatile.Read(ref _previous) is { Status: { } cached } previous && IsFresh(previous, InventoryTtl))
            return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_previous is { } current)
            {
                if (current.Status is { } status && IsFresh(current, InventoryTtl))
                    return status;
                if (current.Status is null && IsFresh(current, FailureRetryDelay))
                    return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var status = await observe(timeout.Token).ConfigureAwait(false);
                Volatile.Write(ref _previous, new(status, time.GetTimestamp()));
                return status;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Optional Core inventory: continue with independently observed OS telemetry.
                Volatile.Write(ref _previous, new(null, time.GetTimestamp()));
                return null;
            }
        }
        finally { _gate.Release(); }
    }
}
