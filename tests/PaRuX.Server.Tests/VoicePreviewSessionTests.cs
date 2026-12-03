using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VoicePreviewSessionTests
{
    [Fact]
    public async Task StopDuringSynthesisPreventsLateAudioAndBlocksOverlapUntilCleanup()
    {
        var session = new VoicePreviewSession();
        var synthesis = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        bool played = false;
        Task<VoicePreviewOutcome> first = session.RunAsync("preview",
            (_, token) => { observed = token; return synthesis.Task; },
            (_, _) => { played = true; return Task.CompletedTask; });

        Assert.True(session.IsActive);
        session.Stop();
        Assert.True(observed.IsCancellationRequested);
        Assert.Equal(VoicePreviewOutcome.Busy, await session.RunAsync("second",
            (_, _) => throw new InvalidOperationException("unexpected synthesis"),
            (_, _) => throw new InvalidOperationException("unexpected playback")));
        synthesis.SetResult([1, 2]);
        Assert.Equal(VoicePreviewOutcome.Stopped, await first);
        Assert.False(played);
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task StopDuringPlaybackReleasesOwnerAndNextPreviewGetsFreshToken()
    {
        var session = new VoicePreviewSession();
        var playing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<VoicePreviewOutcome> first = session.RunAsync("preview", (_, _) => Task.FromResult<byte[]>([1, 2]),
            async (_, token) =>
            {
                playing.SetResult(token);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var canceled = await playing.Task;
        session.Stop();
        Assert.Equal(VoicePreviewOutcome.Stopped, await first);
        Assert.True(canceled.IsCancellationRequested);
        Assert.False(session.IsActive);
        Assert.Equal(VoicePreviewOutcome.Completed, await session.RunAsync("next",
            (_, _) => Task.FromResult<byte[]>([3, 4]),
            (bytes, token) =>
            {
                Assert.Equal(new byte[] { 3, 4 }, bytes);
                Assert.False(token.IsCancellationRequested);
                Assert.NotEqual(canceled, token);
                return Task.CompletedTask;
            }));
    }

    [Fact]
    public async Task FailureIsNotCompletionAndOwnerIsReleased()
    {
        var session = new VoicePreviewSession();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync("preview",
            (_, _) => Task.FromResult<byte[]>([1]), (_, _) => throw new InvalidOperationException()));
        Assert.False(session.IsActive);
        await Assert.ThrowsAsync<ArgumentException>(() => session.RunAsync(new string('x', VoicePreviewSession.MaxTextLength + 1),
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException()));
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task PreviewDeadlineInterruptsPlaybackWithoutClaimingTheOwnerStoppedIt()
    {
        var session = new VoicePreviewSession();
        var result = await session.RunAsync("preview", (_, _) => Task.FromResult<byte[]>([1]),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), TimeSpan.FromMilliseconds(50))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(VoicePreviewOutcome.TimedOut, result);
        Assert.False(session.IsActive);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(VoicePreviewSession.MaxPlaybackBytes + 1)]
    public async Task EmptyOrOversizedAudioNeverReachesNativePlayback(int bytes)
    {
        var session = new VoicePreviewSession();
        bool played = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync("preview",
            (_, _) => Task.FromResult(new byte[bytes]),
            (_, _) => { played = true; return Task.CompletedTask; }));
        Assert.False(played);
        Assert.False(session.IsActive);
    }
}
