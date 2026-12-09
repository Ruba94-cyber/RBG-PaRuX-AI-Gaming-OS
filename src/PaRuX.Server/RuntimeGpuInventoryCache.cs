using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Short-lived routing inventory. Wall-clock changes cannot extend how long
/// a detached adapter survives in the cached hardware view.</summary>
internal sealed class RuntimeGpuInventoryCache(Func<GpuInventoryStatus> observe, TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private GpuInventoryStatus? _cached;
    private long _observed;

    internal GpuInventoryStatus Get()
    {
        lock (_gate)
        {
            long now = time.GetTimestamp();
            if (_cached is not null && now >= _observed && time.GetElapsedTime(_observed, now) < Lifetime)
                return _cached;

            // Include probe latency in the cache age; a slow inventory is never
            // granted another five seconds merely because it was slow to finish.
            _cached = observe();
            _observed = now;
            return _cached;
        }
    }
}
