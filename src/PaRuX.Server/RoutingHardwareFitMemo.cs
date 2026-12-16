using System.Diagnostics;

namespace PaRuX.Server;

internal readonly record struct RoutingHardwareFitMemoKey(
    string NormalizedPath, long FileLength, long LastWriteUtcTicks, bool GpuDetected,
    long RoutingInputsStamp, long ExecutionProfileRevision);

/// <summary>Short-lived estimates, scoped to the cache generation and start time of their observation.</summary>
internal sealed class RoutingHardwareFitMemo(Func<long>? clock = null)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private const int MaximumEntries = 256;
    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private State _current = new();
    private long _probeOrdinal;

    internal readonly record struct Probe(long StartedAt, long Ordinal);

    internal sealed class State
    {
        internal readonly Dictionary<RoutingHardwareFitMemoKey, (Probe Probe, HardwareFitEstimate? Estimate)> Entries = new();
    }

    internal State Capture() => Volatile.Read(ref _current);
    internal bool IsCurrent(State observed) => ReferenceEquals(observed, Capture());
    internal void Invalidate() => Interlocked.Exchange(ref _current, new State());
    internal Probe BeginProbe()
    {
        long ordinal = Interlocked.Increment(ref _probeOrdinal);
        return new(_clock(), ordinal);
    }

    internal bool TryGet(State observed, RoutingHardwareFitMemoKey key, out HardwareFitEstimate? estimate)
    {
        long now = _clock();
        lock (observed.Entries)
        {
            if (IsCurrent(observed) && observed.Entries.TryGetValue(key, out var item) && IsFresh(item.Probe, now))
            {
                estimate = item.Estimate;
                return true;
            }

            estimate = null;
            return false;
        }
    }

    internal HardwareFitEstimate? Complete(State observed, RoutingHardwareFitMemoKey? key, Probe probe, HardwareFitEstimate? estimate)
    {
        long now = _clock();
        if (!IsFresh(probe, now) || !IsCurrent(observed)) return null;
        if (key is not { } memoKey) return estimate;
        lock (observed.Entries)
        {
            // Invalidation retires the complete state object, including late writes to it.
            if (!IsCurrent(observed)) return null;
            if (observed.Entries.TryGetValue(memoKey, out var previous))
            {
                if (previous.Probe.Ordinal > probe.Ordinal)
                    return IsFresh(previous.Probe, now) ? previous.Estimate : null;
            }
            else if (observed.Entries.Count >= MaximumEntries)
            {
                // Do not evict a fresh newer result just because several unrelated
                // candidates are ranked at once. Only expired observations make room.
                foreach (RoutingHardwareFitMemoKey expired in observed.Entries
                    .Where(entry => entry.Value.Probe.StartedAt <= now && !IsFresh(entry.Value.Probe, now))
                    .Select(entry => entry.Key).ToArray())
                    observed.Entries.Remove(expired);
                if (observed.Entries.Count >= MaximumEntries)
                    return null;
            }

            observed.Entries[memoKey] = (probe, estimate);
            return estimate;
        }
    }

    private static bool IsFresh(Probe probe, long now) =>
        now >= probe.StartedAt && Stopwatch.GetElapsedTime(probe.StartedAt, now) < Ttl;
}
