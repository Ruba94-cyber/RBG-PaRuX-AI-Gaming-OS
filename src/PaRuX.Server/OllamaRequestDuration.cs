namespace PaRuX.Server;

/// <summary>Elapsed monotonic time in the native compatibility handler, not a provider metric.</summary>
internal sealed class OllamaRequestDuration
{
    private readonly TimeProvider _clock;
    private readonly long _start;

    private OllamaRequestDuration(TimeProvider clock)
    {
        _clock = clock;
        _start = clock.GetTimestamp();
    }

    internal static OllamaRequestDuration Start(TimeProvider? clock = null) =>
        new(clock ?? TimeProvider.System);

    internal long? ReadNanoseconds()
    {
        Int128 elapsed = (Int128)_clock.GetTimestamp() - _start;
        long frequency = _clock.TimestampFrequency;
        if (elapsed <= 0 || frequency <= 0) return null;
        Int128 nanoseconds = elapsed * 1_000_000_000 / frequency;
        return nanoseconds > 0 && nanoseconds <= long.MaxValue ? (long)nanoseconds : null;
    }
}
