using System;

namespace PaRuX.Services;

/// <summary>Presentation timeline for aligned, fixed-format PCM. Times come from sample count, not arrival time.</summary>
internal sealed class SpeechPcmSampleClock
{
    private long _samples;
    internal const int MaxSampleBufferBytes = SpeechPcmPlaybackQueue.BlockBytes;

    internal (TimeSpan Timestamp, TimeSpan Duration) Next(int byteCount)
    {
        if (byteCount < SpeechPcmPlaybackQueue.SampleBytes || byteCount > MaxSampleBufferBytes
            || byteCount % SpeechPcmPlaybackQueue.SampleBytes != 0)
            throw new ArgumentOutOfRangeException(nameof(byteCount));

        long endSamples = checked(_samples + byteCount / SpeechPcmPlaybackQueue.SampleBytes);
        long toTicks(long samples) =>
            checked(samples * TimeSpan.TicksPerSecond) / SpeechPcmPlaybackQueue.SampleRate;
        long start = toTicks(_samples);
        long end = toTicks(endSamples);
        _samples = endSamples;
        return (TimeSpan.FromTicks(start), TimeSpan.FromTicks(end - start));
    }
}
