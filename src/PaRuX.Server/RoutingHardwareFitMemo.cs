using System.Collections.Concurrent;
using System.Diagnostics;

namespace PaRuX.Server;

internal readonly record struct RoutingHardwareFitMemoKey(
    string NormalizedPath, long FileLength, long LastWriteUtcTicks, bool GpuDetected,
    long RoutingInputsStamp, long ExecutionProfileRevision);

/// <summary>Short-lived estimates, scoped to the cache generation in which their observation began.</summary>
internal sealed class RoutingHardwareFitMemo(Func<long>? clock = null)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private const int MaximumEntries = 256;
    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private State _current = new();

    internal sealed class State
    {
        internal readonly ConcurrentDictionary<RoutingHardwareFitMemoKey, (long CapturedAt, HardwareFitEstimate? Estimate)> Entries = new();
    }

    internal State Capture() => Volatile.Read(ref _current);
    internal bool IsCurrent(State observed) => ReferenceEquals(observed, Capture());
    internal void Invalidate() => Interlocked.Exchange(ref _current, new State());

    internal bool TryGet(State observed, RoutingHardwareFitMemoKey key, out HardwareFitEstimate? estimate)
    {
        if (observed.Entries.TryGetValue(key, out var item))
        {
            long now = _clock();
            if (now >= item.CapturedAt && Stopwatch.GetElapsedTime(item.CapturedAt, now) < Ttl
                && IsCurrent(observed))
            {
                estimate = item.Estimate;
                return true;
            }
        }

        estimate = null;
        return false;
    }

    internal void Store(State observed, RoutingHardwareFitMemoKey key, HardwareFitEstimate? estimate)
    {
        if (!IsCurrent(observed)) return;
        // A concurrent invalidation replaces the whole state. Even a late write
        // after the check cannot repopulate the new generation.
        if (observed.Entries.Count >= MaximumEntries) observed.Entries.Clear();
        observed.Entries[key] = (_clock(), estimate);
    }
}
