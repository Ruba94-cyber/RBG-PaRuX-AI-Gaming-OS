using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace PaRuX.Services;

/// <summary>One-second PCM sample peaks observed while saving one speech output, not a rescan or a loudness meter.</summary>
internal sealed class SpeechPcmTimeline
{
    internal const int MaximumSeconds = 120;

    internal readonly record struct Segment(int FirstSample, int EndSampleExclusive, int Peak)
    {
        internal double? PeakDbfs => Peak == 0 ? null : 20 * Math.Log10(Peak / 32768d);
    }

    private SpeechPcmTimeline(int rate, IReadOnlyList<Segment> sections) => (Rate, Sections) = (rate, sections);
    internal int Rate { get; }
    internal IReadOnlyList<Segment> Sections { get; }

    /// <summary>First interval containing the highest nonzero sample peak, if one was observed.</summary>
    internal int? HighestSamplePeakIndex()
    {
        int peak = 0;
        int? index = null;
        for (int i = 0; i < Sections.Count; i++)
        {
            if (Sections[i].Peak <= peak) continue;
            peak = Sections[i].Peak;
            index = i;
        }
        return index;
    }

    internal sealed class Collector(int rate)
    {
        private readonly int[] _peaks = new int[MaximumSeconds];
        private bool _eligible = rate is 16_000 or 24_000 or 44_100 or 48_000;
        private int _samples;

        internal void Observe(ReadOnlySpan<byte> pcm)
        {
            if (!_eligible) return;
            int count = pcm.Length / 2;
            if ((pcm.Length & 1) != 0 || count > rate * MaximumSeconds - _samples)
            {
                // Refuse the whole review, not just its tail. Saving continues as before.
                _eligible = false;
                return;
            }

            while (count != 0)
            {
                int section = _samples / rate;
                int take = Math.Min(count, rate - _samples % rate);
                int peak = _peaks[section];
                for (int i = 0; i < take * 2; i += 2)
                    peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
                _peaks[section] = peak;
                _samples += take;
                count -= take;
                pcm = pcm[(take * 2)..];
            }
        }

        internal SpeechPcmTimeline? Complete()
        {
            if (!_eligible || _samples == 0) return null;
            var segments = new Segment[(_samples + rate - 1) / rate];
            for (int i = 0; i < segments.Length; i++)
                segments[i] = new(i * rate, Math.Min(_samples, (i + 1) * rate), _peaks[i]);
            return new SpeechPcmTimeline(rate, Array.AsReadOnly(segments));
        }
    }
}
