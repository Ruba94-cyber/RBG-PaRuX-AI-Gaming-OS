namespace PaRuX.Server;

/// <summary>Short-lived setup inventory. Wall time is not used to decide reuse,
/// and a slower earlier probe cannot overwrite a later observation.</summary>
internal sealed class MediaSetupInventoryCache<T>(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private (long Observed, long Sequence, T Value)? _cached;
    private long _sequence;

    internal T Read(bool fresh, Func<T> observe, Func<T, bool>? canReuse = null)
    {
        long started;
        long sequence;
        lock (_gate)
        {
            started = _time.GetTimestamp();
            if (!fresh && _cached is { } cached && started >= cached.Observed
                && _time.GetElapsedTime(cached.Observed, started) < Lifetime
                && (canReuse is null || canReuse(cached.Value)))
                return cached.Value;
            sequence = ++_sequence;
        }

        T result = observe();
        lock (_gate)
        {
            if (_cached is not { } newest || sequence > newest.Sequence)
                _cached = (started, sequence, result);
        }
        return result;
    }
}
