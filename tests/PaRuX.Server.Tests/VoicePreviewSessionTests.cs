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
    [Fact]
    public async Task Already_canceled_preview_lifetime_never_starts_either_local_route()
    {
        var session = new VoicePreviewSession();
        var stopped = new CancellationToken(canceled: true);
        Assert.Equal(VoicePreviewOutcome.Stopped, await session.RunAsync("preview",
            (_, _) => throw new InvalidOperationException("unexpected synthesis"),
            (_, _) => throw new InvalidOperationException("unexpected playback"), lifetime: stopped));
        Assert.Equal(SpeechPlaybackOutcome.Stopped, await session.RunStreamingAsync("preview",
            (_, _, _) => throw new InvalidOperationException("unexpected producer"),
            (_, _) => throw new InvalidOperationException("unexpected sink"), lifetime: stopped));
        Assert.False(session.IsActive);
    }

    [Fact]
    public async Task Preview_lifetime_cancellation_ignores_late_synthesis_without_replaying()
    {
        using var lifetime = new CancellationTokenSource();
        var session = new VoicePreviewSession();
        var bytes = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        int played = 0;
        var held = session.RunAsync("preview", (_, token) => { observed = token; return bytes.Task; },
            (_, _) => { played++; return Task.CompletedTask; }, lifetime: lifetime.Token);
        lifetime.Cancel();
        Assert.True(observed.IsCancellationRequested);
        bytes.SetResult([1, 2]);
        Assert.Equal(VoicePreviewOutcome.Stopped, await held.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, played);
        Assert.Equal(VoicePreviewOutcome.Completed, await session.RunAsync("next",
            (_, token) => { Assert.False(token.IsCancellationRequested); return Task.FromResult<byte[]>([3]); },
            (_, _) => { played++; return Task.CompletedTask; }));
        Assert.Equal(1, played);
    }

    [Fact]
    public async Task Preview_lifetime_cancels_the_active_buffered_player_before_reporting_stop()
    {
        using var lifetime = new CancellationTokenSource();
        var session = new VoicePreviewSession();
        var playing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool disposed = false;
        var active = session.RunAsync("preview", (_, _) => Task.FromResult<byte[]>([1]),
            async (_, token) =>
            {
                playing.SetResult(token);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { disposed = true; }
            }, lifetime: lifetime.Token);
        CancellationToken observed = await playing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lifetime.Cancel();
        Assert.Equal(VoicePreviewOutcome.Stopped, await active.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(observed.IsCancellationRequested);
        Assert.True(disposed);
        Assert.False(session.IsActive);
    }

    [Fact]
    public void Settings_brackets_one_attempt_with_a_Gaming_subscription_and_preserves_unconfirmed_stop()
    {
        const string viewPath = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int begin = view.IndexOf("private async void TtsSpeak_Click", StringComparison.Ordinal);
        int end = view.IndexOf("private static async Task PlayTtsPreviewAsync", begin, StringComparison.Ordinal);
        string click = view[begin..end];
        Assert.Contains("using var gamingBoundary = new CancellationTokenSource()", click);
        Assert.True(click.IndexOf("gaming.StateChanged += OnGamingChanged", StringComparison.Ordinal)
            < click.IndexOf("OnGamingChanged(null, EventArgs.Empty)", StringComparison.Ordinal));
        Assert.Contains("gaming.StateChanged -= OnGamingChanged", click);
        Assert.Contains("WinRtSpeechPlaybackSink.PlayAsync, gamingToken", click);
        Assert.Contains("lifetime: gamingToken", click);
        Assert.Contains("SpeechPlaybackOutcome.StopUnconfirmed =>", click);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfirmedStreamingStopBlocksBufferedAndStreamingUntilNativeCleanup(bool cancelLifetime)
    {
        using var lifetime = new CancellationTokenSource();
        var coordinator = new SpeechStreamingPlaybackSession(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(50));
        var session = new VoicePreviewSession(coordinator);
        var producerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSink = new TaskCompletionSource<SpeechSinkExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = TimeSpan.FromSeconds(5);

        Task<SpeechPlaybackOutcome> running = session.RunStreamingAsync("preview",
            async (_, _, ct) =>
            {
                producerStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            (_, _) => releaseSink.Task, lifetime.Token); // Inert stand-in for a still-pending native shutdown.
        try
        {
            await producerStarted.Task.WaitAsync(deadline);
            if (cancelLifetime) lifetime.Cancel();
            else session.Stop(); // Same owner stop as leaving Settings.
            Assert.Equal(SpeechPlaybackOutcome.StopUnconfirmed, await running.WaitAsync(deadline));
            Assert.False(session.IsActive);
            Assert.True(coordinator.IsBusy);
            Assert.Equal(VoicePreviewOutcome.Busy, await session.RunAsync("now buffered",
                (_, _) => throw new InvalidOperationException("unexpected synthesis"),
                (_, _) => throw new InvalidOperationException("unexpected playback")));
            Assert.Equal(SpeechPlaybackOutcome.Busy, await session.RunStreamingAsync("restart",
                (_, _, _) => throw new InvalidOperationException("unexpected producer"),
                (_, _) => throw new InvalidOperationException("unexpected sink")));
        }
        finally
        {
            releaseSink.TrySetResult(SpeechSinkExit.EndedEarly);
        }

        using var waiting = new CancellationTokenSource(deadline);
        while (coordinator.IsBusy) await Task.Delay(10, waiting.Token);
        Assert.Equal(VoicePreviewOutcome.Completed, await session.RunAsync("now buffered",
            (_, _) => Task.FromResult<byte[]>([1, 2]),
            (_, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task ActiveBufferedPreviewBlocksExperimentalStreaming()
    {
        var session = new VoicePreviewSession();
        var synthesis = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<VoicePreviewOutcome> first = session.RunAsync("preview", (_, _) => synthesis.Task,
            (_, _) => throw new InvalidOperationException("unexpected playback"));
        try
        {
            Assert.Equal(SpeechPlaybackOutcome.Busy, await session.RunStreamingAsync("streaming",
                (_, _, _) => throw new InvalidOperationException("unexpected producer"),
                (_, _) => throw new InvalidOperationException("unexpected sink")));
        }
        finally
        {
            session.Stop();
            synthesis.TrySetResult([1, 2]);
        }
        Assert.Equal(VoicePreviewOutcome.Stopped, await first.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ExperimentalPreviewRejectsOverlongTextBeforeAnySynthesisOrPlayback()
    {
        var session = new VoicePreviewSession();
        await Assert.ThrowsAsync<ArgumentException>(() => session.RunStreamingAsync(
            new string('x', VoicePreviewSession.MaxTextLength + 1),
            (_, _, _) => throw new InvalidOperationException("unexpected producer"),
            (_, _) => throw new InvalidOperationException("unexpected sink")));
        Assert.False(session.IsActive);
    }
}
