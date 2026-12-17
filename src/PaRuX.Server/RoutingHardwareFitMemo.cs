using System.Diagnostics;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal readonly record struct RoutingHardwareFitMemoKey(
    string NormalizedPath, long FileLength, long LastWriteUtcTicks, bool GpuDetected,
    long RoutingInputsStamp, long ExecutionProfileRevision, RoutingFitBudget? Budget = null);

/// <summary>One in-memory observation for an ordinary routing fit cohort, not an evaluation receipt.</summary>
internal readonly record struct RoutingFitObservation(
    RuntimeHardwareProfile Hardware, SystemRamSnapshot? Ram, bool InventoryComplete)
{
    internal static RoutingFitObservation Capture(
        RuntimeHardwareProfile hardware, SystemRamSnapshot? ram, GpuInventoryStatus inventory)
    {
        bool cacheableInventory = inventory is { Available: true, Source: "dxgi" }
            && (!hardware.AcceleratorEligible || hardware.SelectedDxgiLuid is long luid && luid != 0
                && inventory.Adapters.Count(adapter => adapter.DxgiLuid == luid) == 1);
        return new(hardware, ram, cacheableInventory);
    }

    // An ordinary captured observation cannot cross into the Corporate CPU path.
    // Null denotes an existing non-ordinary/no-capture path, not hardware evidence.
    internal static bool ModeAllows(RoutingFitObservation? observation, bool corporateActive) =>
        observation is null || !corporateActive;

    internal RoutingFitBudget WithRamBudget(long availableRamBytes) =>
        new(Hardware, availableRamBytes, Ram?.IsValid == true, InventoryComplete);
}

/// <summary>The exact normalized inputs used for one ordinary fit estimate.</summary>
internal readonly record struct RoutingFitBudget(
    RuntimeHardwareProfile Hardware, long AvailableRamBytes, bool RamValid, bool InventoryComplete)
{
    private long DedicatedBytes => Hardware.AcceleratorEligible && !Hardware.UsesSharedSystemMemoryAsPrimary
        ? Hardware.DedicatedVideoMemoryBytes : 0;

    internal bool CanEstimate => RamValid || DedicatedBytes > 0;

    internal bool Cacheable => RamValid && InventoryComplete
        && (!Hardware.AcceleratorEligible || Hardware.SelectedDxgiLuid is not (null or 0));

    internal double CapacityMib
    {
        get
        {
            long ram = AvailableRamBytes;
            if (Hardware.UsesSharedSystemMemoryAsPrimary)
                ram = Math.Min(Math.Min(ram, Hardware.SharedSystemMemoryLimitBytes), Hardware.UsableSystemRamBytes);
            return DedicatedBytes / 1024d / 1024d + ram / 1024d / 1024d;
        }
    }
}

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
                    // Effective RAM can move between requests. A fresh typed estimate
                    // remains useful to its caller even if this exact tuple cannot be retained.
                    return memoKey.Budget is not null ? estimate : null;
            }

            observed.Entries[memoKey] = (probe, estimate);
            return estimate;
        }
    }

    private static bool IsFresh(Probe probe, long now) =>
        now >= probe.StartedAt && Stopwatch.GetElapsedTime(probe.StartedAt, now) < Ttl;
}
