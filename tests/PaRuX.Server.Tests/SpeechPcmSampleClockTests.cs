using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SpeechPcmSampleClockTests
{
    [Fact]
    public void UnevenAlignedBuffersHaveContiguousSampleDerivedTime()
    {
        var clock = new SpeechPcmSampleClock();
        int remaining = 24_000;
        TimeSpan consumerEnd = TimeSpan.Zero;
        int chunk = 0;
        while (remaining != 0)
        {
            int samples = Math.Min(remaining, ++chunk % 17 + 1);
            var (timestamp, duration) = clock.Next(samples * 2);
            Assert.Equal(consumerEnd, timestamp);
            Assert.True(duration > TimeSpan.Zero);
            consumerEnd = timestamp + duration;
            remaining -= samples;
        }

        Assert.Equal(TimeSpan.FromSeconds(1), consumerEnd);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(SpeechPcmSampleClock.MaxSampleBufferBytes + 2)]
    public void InvalidLengthsDoNotAdvanceTheClock(int bytes)
    {
        var clock = new SpeechPcmSampleClock();
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.Next(bytes));
        var (timestamp, duration) = clock.Next(SpeechPcmSampleClock.MaxSampleBufferBytes);
        Assert.Equal(TimeSpan.Zero, timestamp);
        Assert.Equal(TimeSpan.FromMilliseconds(100), duration);
        Assert.Equal(duration, clock.Next(2).Timestamp);
        Assert.Equal(TimeSpan.Zero, new SpeechPcmSampleClock().Next(2).Timestamp);
    }
}
