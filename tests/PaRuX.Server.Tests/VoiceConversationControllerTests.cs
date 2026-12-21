using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Hands-free voice conversation state machine, driven by a fake clock, microphone, speech-to-text,
/// chat and text-to-speech. Proves policy only; real speech through a real microphone is not covered here.
/// </summary>
public class VoiceConversationControllerTests
{
    private sealed class FakeClock : IVoiceClock
    {
        public DateTime UtcNow { get; set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    private sealed class FakeCapture : IVoiceCapture
    {
        private readonly FakeClock _clock;
        private readonly Func<int, double> _level;
        private readonly int _failAt;
        private readonly bool _stall;
        private int _tick;
        public bool Aborted, Finished, Disposed;

        public FakeCapture(FakeClock clock, Func<int, double> level, int failAt = -1, bool stall = false)
        { _clock = clock; _level = level; _failAt = failAt; _stall = stall; }

        public async Task<double> ReadLevelAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_stall) { await Task.Delay(Timeout.Infinite, ct); }
            _clock.UtcNow += TimeSpan.FromMilliseconds(100);
            _tick++;
            if (_failAt >= 0 && _tick >= _failAt) throw new VoiceDeviceLostException();
            return _level(_tick);
        }

        public Task<byte[]> FinishAsync() { Finished = true; return Task.FromResult(new byte[] { 1, 2, 3 }); }
        public Task AbortAsync() { Aborted = true; return Task.CompletedTask; }
        public void Dispose() { Disposed = true; }
    }

    private sealed class FakeMic : IVoiceMicrophone
    {
        private readonly FakeClock _clock;
        public List<FakeCapture> Captures { get; } = new();
        public Func<int, FakeClock, FakeCapture> Factory { get; set; }
        public Action<int>? OnOpen { get; set; }
        public Exception? OpenError { get; set; }
        public int Opens => Captures.Count;

        public FakeMic(FakeClock clock)
        {
            _clock = clock;
            Factory = (_, c) => new FakeCapture(c, Speech());
        }

        public Task<IVoiceCapture> OpenAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (OpenError != null) throw OpenError;
            int n = Captures.Count + 1;
            OnOpen?.Invoke(n);
            ct.ThrowIfCancellationRequested();
            FakeCapture cap = Factory(n, _clock);
            Captures.Add(cap);
            return Task.FromResult<IVoiceCapture>(cap);
        }
    }

    /// <summary>3 silent slices, then <paramref name="speechTicks"/> loud slices, then silence.</summary>
    private static Func<int, double> Speech(int speechTicks = 8) => t => t > 3 && t <= 3 + speechTicks ? 0.3 : 0.0;

    private sealed class FakeStt : IVoiceTranscriber
    {
        public Func<int, CancellationToken, Task<string>> Handler { get; set; } = (_, _) => Task.FromResult("hello there");
        public int Calls;
        public Task<string> TranscribeAsync(byte[] wav, CancellationToken ct) => Handler(++Calls, ct);
    }

    private sealed class FakeChat : IVoiceChat
    {
        public Func<int, string, CancellationToken, Task<VoiceReply>> Handler { get; set; } =
            (_, _, _) => Task.FromResult(new VoiceReply(VoiceReplyOutcome.Completed, "Hi, how can I help?"));
        public List<string> Sent { get; } = new();
        public int CancelCalls;
        public Task<VoiceReply> SendAsync(string text, CancellationToken ct) { Sent.Add(text); return Handler(Sent.Count, text, ct); }
        public void CancelReply() => CancelCalls++;
    }

    private sealed class FakeSpeaker : IVoiceSpeaker
    {
        public Func<int, string, CancellationToken, Task> Handler { get; set; } = (_, _, _) => Task.CompletedTask;
        public List<string> Spoken { get; } = new();
        public int StopCalls;
        public Task SpeakAsync(string text, CancellationToken ct) { Spoken.Add(text); return Handler(Spoken.Count, text, ct); }
        public void Stop() => StopCalls++;
    }

    private sealed class FakeEnv : IVoiceEnvironment
    {
        public string? Gaming;
        public string? Engines;
        public string? GamingRefusal() => Gaming;
        public Task<string?> CheckEnginesAsync(CancellationToken ct) => Task.FromResult(Engines);
    }

    private sealed class Rig
    {
        public FakeClock Clock = new();
        public FakeMic Mic;
        public FakeStt Stt = new();
        public FakeChat Chat = new();
        public FakeSpeaker Tts = new();
        public FakeEnv Env = new();
        public VoiceConversationController C;
        public List<VoiceConversationState> States = new();
        public List<string> Texts = new();

        public Rig(VoiceConversationOptions? options = null)
        {
            Mic = new FakeMic(Clock);
            C = new VoiceConversationController(Clock, Mic, Stt, Chat, Tts, Env, options);
            C.Changed += (s, t) => { States.Add(s); Texts.Add(t); };
        }

        public Task<VoiceConversationEnd> Run() => C.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Normal_turn_loop_listens_transcribes_thinks_speaks_and_listens_again()
    {
        var r = new Rig();
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.Equal(new[]
        {
            VoiceConversationState.Starting, VoiceConversationState.Listening, VoiceConversationState.Transcribing,
            VoiceConversationState.Thinking, VoiceConversationState.Speaking, VoiceConversationState.Listening,
            VoiceConversationState.Off
        }, r.States);
        Assert.Equal(new[] { "hello there" }, r.Chat.Sent);
        Assert.Equal(new[] { "Hi, how can I help?" }, r.Tts.Spoken);
        Assert.True(r.Mic.Captures[0].Finished);
        Assert.Equal(VoiceConversationState.Off, r.C.State);
        Assert.False(r.C.IsActive);
    }

    [Fact]
    public async Task Microphone_is_closed_while_the_reply_is_spoken()
    {
        var r = new Rig();
        int opensWhileSpeaking = -1;
        bool disposedWhileSpeaking = false;
        r.Tts.Handler = (_, _, _) => { opensWhileSpeaking = r.Mic.Opens; disposedWhileSpeaking = r.Mic.Captures[0].Disposed; return Task.CompletedTask; };
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };
        await r.Run();
        Assert.Equal(1, opensWhileSpeaking);
        Assert.True(disposedWhileSpeaking);
    }

    [Fact]
    public async Task Barge_in_while_speaking_stops_playback_and_listens_again()
    {
        var r = new Rig();
        r.Tts.Handler = async (_, _, ct) => await Task.Delay(Timeout.Infinite, ct);
        bool bargedIn = false;
        r.C.Changed += (s, _) => { if (s == VoiceConversationState.Speaking && !bargedIn) { bargedIn = true; Assert.True(r.C.BargeIn()); } };
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.True(r.Tts.StopCalls >= 1);
        Assert.Equal(1, r.Mic.Opens); // the 2nd open attempt was stopped by the test hook before a capture existed
        Assert.Equal(0, r.C.ConsecutiveFailures);
        int speaking = r.States.IndexOf(VoiceConversationState.Speaking);
        Assert.Equal(VoiceConversationState.Listening, r.States[speaking + 1]);
        Assert.Contains("Interrupted.", r.Texts[speaking + 1]);
    }

    [Fact]
    public async Task Barge_in_outside_speaking_or_paused_does_nothing()
    {
        var r = new Rig();
        Assert.False(r.C.BargeIn());
        r.Mic.OnOpen = _ => { Assert.False(r.C.BargeIn()); r.C.Stop(); };
        await r.Run();
    }

    [Fact]
    public async Task Silence_pauses_with_an_honest_message_and_resumes_on_press()
    {
        var r = new Rig();
        r.Mic.Factory = (n, c) => new FakeCapture(c, n == 1 ? (_ => 0.0) : Speech());
        bool resumed = false;
        r.C.Changed += (s, t) =>
        {
            if (s == VoiceConversationState.Paused && !resumed)
            {
                resumed = true;
                Assert.Contains("No microphone heard speech", t);
                Assert.True(r.Mic.Captures[0].Aborted);
                Assert.Equal(0, r.Stt.Calls);
                Assert.True(r.C.BargeIn()); // press = resume
            }
        };
        r.Mic.OnOpen = n => { if (n == 3) r.C.Stop(); };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.True(resumed);
        Assert.Single(r.Chat.Sent);
    }

    [Fact]
    public async Task Short_noise_blip_is_not_sent_to_transcription()
    {
        var r = new Rig();
        r.Mic.Factory = (_, c) => new FakeCapture(c, t => t is 4 or 5 ? 0.3 : 0.0); // 200 ms blip
        r.C.Changed += (s, _) => { if (s == VoiceConversationState.Paused) r.C.Stop(); };
        await r.Run();
        Assert.Equal(0, r.Stt.Calls);
        Assert.Contains(VoiceConversationState.Paused, r.States);
    }

    [Fact]
    public async Task Long_speech_is_cut_at_the_utterance_limit()
    {
        var r = new Rig(new VoiceConversationOptions { MaxUtterance = TimeSpan.FromSeconds(5) });
        r.Mic.Factory = (_, c) => new FakeCapture(c, _ => 0.3);
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };
        await r.Run();
        Assert.Equal(1, r.Stt.Calls);
        Assert.True(r.Mic.Captures[0].Finished);
    }

    [Fact]
    public async Task Transcription_failure_is_reported_then_the_next_turn_recovers()
    {
        var r = new Rig();
        r.Stt.Handler = (n, _) => n == 1 ? throw new InvalidOperationException("engine busy") : Task.FromResult("second try");
        r.Mic.OnOpen = n => { if (n == 3) r.C.Stop(); };

        await r.Run();

        Assert.Equal(new[] { "second try" }, r.Chat.Sent);
        string listeningAfterFailure = r.Texts[r.States.IndexOf(VoiceConversationState.Transcribing) + 1];
        Assert.Contains("Transcription failed: engine busy", listeningAfterFailure);
        Assert.Equal(0, r.C.ConsecutiveFailures);
    }

    [Fact]
    public async Task Empty_transcripts_in_a_row_stop_the_mode_without_sending_anything()
    {
        var r = new Rig();
        r.Stt.Handler = (_, _) => Task.FromResult("   ");

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.RepeatedFailures, end.Reason);
        Assert.Contains("3 failed turns", end.Message);
        Assert.Empty(r.Chat.Sent);
        Assert.Equal(3, r.Mic.Opens);
    }

    [Fact]
    public async Task Repeated_reply_failures_stop_the_mode_and_nothing_is_spoken()
    {
        var r = new Rig();
        r.Chat.Handler = (_, _, _) => Task.FromResult(new VoiceReply(VoiceReplyOutcome.Failed, string.Empty, "model not loaded"));

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.RepeatedFailures, end.Reason);
        Assert.Contains("model not loaded", end.Message);
        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(3, r.Chat.Sent.Count);
    }

    [Fact]
    public async Task A_successful_turn_resets_the_failure_count()
    {
        var r = new Rig();
        r.Stt.Handler = (n, _) => Task.FromResult(n is 1 or 2 or 4 or 5 ? "" : "ok");
        r.Mic.OnOpen = n => { if (n == 6) r.C.Stop(); };
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason); // 2 + success + 2 never reaches 3
        Assert.Single(r.Chat.Sent);
    }

    private static async Task WaitForAdapterDeadline(CancellationToken ct)
    {
        var expired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onDeadline = ct.Register(() => expired.TrySetResult(true));
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_adapter_returning_after_the_reply_deadline_never_starts_playback()
    {
        var r = new Rig(new VoiceConversationOptions { ReplyTimeout = TimeSpan.FromMilliseconds(20) });
        r.Chat.Handler = async (_, _, ct) =>
        {
            await WaitForAdapterDeadline(ct);
            return new VoiceReply(VoiceReplyOutcome.Completed, "late answer");
        };
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        Assert.Equal(VoiceConversationEndReason.UserStopped, (await r.Run()).Reason);
        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(1, r.Chat.CancelCalls);
        Assert.Equal(1, r.C.ConsecutiveFailures);
        Assert.Contains("reply did not finish", r.Texts[r.States.IndexOf(VoiceConversationState.Thinking) + 1]);
    }

    [Fact]
    public async Task An_adapter_returning_after_the_playback_deadline_still_counts_as_a_timeout()
    {
        var r = new Rig(new VoiceConversationOptions { SpeakTimeout = TimeSpan.FromMilliseconds(20) });
        r.Tts.Handler = (_, _, ct) => WaitForAdapterDeadline(ct);
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        Assert.Equal(VoiceConversationEndReason.UserStopped, (await r.Run()).Reason);
        Assert.Single(r.Tts.Spoken);
        Assert.Equal(1, r.C.ConsecutiveFailures);
        Assert.Contains("Reading aloud did not finish", r.Texts[r.States.IndexOf(VoiceConversationState.Speaking) + 1]);
    }

    [Fact]
    public async Task Success_at_chat_does_not_reset_consecutive_playback_failures()
    {
        var r = new Rig();
        r.Tts.Handler = (_, _, _) => throw new InvalidOperationException("speech output unavailable");
        r.Mic.OnOpen = n => { if (n == 4) r.C.Stop(); };

        var end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.RepeatedFailures, end.Reason);
        Assert.Equal(3, r.C.ConsecutiveFailures);
        Assert.Equal(3, r.Tts.Spoken.Count);
        Assert.Equal(3, r.Mic.Opens);
    }

    [Fact]
    public async Task Completed_playback_resets_the_count_between_two_sequences_of_failures()
    {
        var r = new Rig();
        r.Tts.Handler = (n, _, _) => n == 3 ? Task.CompletedTask : throw new InvalidOperationException("speech output unavailable");
        r.Mic.OnOpen = n => { if (n == 6) r.C.Stop(); };

        Assert.Equal(VoiceConversationEndReason.UserStopped, (await r.Run()).Reason);
        Assert.Equal(5, r.Tts.Spoken.Count);
        Assert.Equal(2, r.C.ConsecutiveFailures);
    }

    [Fact]
    public async Task Stop_while_transcribing_cancels_the_request_and_leaves_the_mode()
    {
        var r = new Rig();
        CancellationToken seen = default;
        r.Stt.Handler = async (_, ct) =>
        {
            seen = ct;
            Task wait = Task.Delay(Timeout.Infinite, ct);
            r.C.Stop();
            await wait;
            return "";
        };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.True(seen.IsCancellationRequested);
        Assert.Empty(r.Chat.Sent);
        Assert.Equal(VoiceConversationState.Off, r.C.State);
    }

    [Fact]
    public async Task Stop_while_listening_discards_the_recording()
    {
        var r = new Rig();
        r.Mic.Factory = (_, c) => new FakeCapture(c, _ => 0.0);
        r.C.Changed += (s, _) => { if (s == VoiceConversationState.Listening) r.C.Stop(); };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.Equal(0, r.Stt.Calls);
    }

    [Fact]
    public async Task Stop_during_a_capture_aborts_and_releases_the_microphone()
    {
        var r = new Rig();
        r.Mic.Factory = (_, c) => new FakeCapture(c, t => { if (t == 3) r.C.Stop(); return 0.0; });
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.True(r.Mic.Captures[0].Aborted);
        Assert.True(r.Mic.Captures[0].Disposed);
    }

    [Fact]
    public async Task Stop_while_thinking_stops_the_reply_generation()
    {
        var r = new Rig();
        r.Chat.Handler = async (_, _, ct) =>
        {
            Task wait = Task.Delay(Timeout.Infinite, ct);
            r.C.Stop();
            await wait;
            return null!;
        };

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.Equal(1, r.Chat.CancelCalls);
        Assert.Empty(r.Tts.Spoken);
    }

    [Fact]
    public async Task Stop_while_speaking_stops_playback()
    {
        var r = new Rig();
        r.Tts.Handler = async (_, _, ct) =>
        {
            Task wait = Task.Delay(Timeout.Infinite, ct);
            r.C.Stop();
            await wait;
        };
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.UserStopped, end.Reason);
        Assert.Single(r.Tts.Spoken);
        Assert.True(r.Tts.StopCalls >= 1);
    }

    [Fact]
    public async Task Device_lost_while_listening_ends_the_mode_honestly()
    {
        var r = new Rig();
        r.Mic.Factory = (_, c) => new FakeCapture(c, Speech(), failAt: 3);

        VoiceConversationEnd end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.DeviceLost, end.Reason);
        Assert.Contains("microphone", end.Message);
        Assert.True(r.Mic.Captures[0].Aborted);
        Assert.Equal(0, r.Stt.Calls);
    }

    [Fact]
    public async Task A_microphone_that_stops_delivering_audio_counts_as_lost()
    {
        var r = new Rig(new VoiceConversationOptions { LevelStallTimeout = TimeSpan.FromMilliseconds(50) });
        r.Mic.Factory = (_, c) => new FakeCapture(c, _ => 0.0, stall: true);
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.DeviceLost, end.Reason);
    }

    [Theory]
    [InlineData(false, VoiceConversationEndReason.NoMicrophone)]
    [InlineData(true, VoiceConversationEndReason.PermissionDenied)]
    public async Task No_usable_microphone_never_starts_the_loop(bool permission, VoiceConversationEndReason expected)
    {
        var r = new Rig();
        r.Mic.OpenError = new VoiceMicrophoneUnavailableException("no mic here", permission);
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(expected, end.Reason);
        Assert.Equal("no mic here", end.Message);
        Assert.Equal(0, r.Stt.Calls);
    }

    [Fact]
    public async Task Interrupted_reply_is_not_read_aloud_and_is_not_a_failure()
    {
        var r = new Rig();
        r.Chat.Handler = (_, _, _) => Task.FromResult(new VoiceReply(VoiceReplyOutcome.Interrupted, "Hi, how can"));
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        await r.Run();

        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(0, r.C.ConsecutiveFailures);
        string text = r.Texts[r.States.IndexOf(VoiceConversationState.Thinking) + 1];
        Assert.Contains("interrupted", text);
    }

    [Fact]
    public async Task Speech_failure_keeps_the_conversation_going_and_counts_once()
    {
        var r = new Rig();
        r.Tts.Handler = (_, _, _) => throw new InvalidOperationException("tts down");
        r.Mic.OnOpen = n => { if (n == 2) r.C.Stop(); };

        await r.Run();

        Assert.Equal(1, r.C.ConsecutiveFailures);
        Assert.Contains("Couldn't read the reply aloud: tts down", r.Texts[r.States.IndexOf(VoiceConversationState.Speaking) + 1]);
    }

    [Theory]
    [InlineData("transcribe")]
    [InlineData("reply")]
    [InlineData("speak")]
    public async Task Observed_gaming_entry_retires_the_exact_pending_stage_even_after_return(string phase)
    {
        var r = new Rig();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (phase == "transcribe")
            r.Stt.Handler = async (_, token) => { entered.SetResult(token); await release.Task; return "late words"; };
        if (phase == "reply")
            r.Chat.Handler = async (_, _, token) =>
            { entered.SetResult(token); await release.Task; return new VoiceReply(VoiceReplyOutcome.Completed, "late reply"); };
        if (phase == "speak")
            r.Tts.Handler = async (_, _, token) => { entered.SetResult(token); await release.Task; };

        Task<VoiceConversationEnd> mode = r.Run();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            CancellationToken currentStage = await entered.Task.WaitAsync(timeout.Token);
            r.Env.Gaming = "Gaming fixture.";
            r.C.RetireForGaming(r.Env.Gaming);
            r.Env.Gaming = null; // Return before the UI dispatcher sees the positive entry.
            Assert.True(currentStage.IsCancellationRequested);
            r.C.RetireForGaming("A stale duplicate must not replace the first reason.");
            release.SetResult();
            var end = await mode.WaitAsync(timeout.Token);
            Assert.Equal(VoiceConversationEndReason.GamingMode, end.Reason);
            Assert.Equal("Gaming fixture.", end.Message);
            Assert.Equal(1, r.Mic.Opens);
            Assert.Equal(phase == "transcribe" ? 0 : 1, r.Chat.Sent.Count);
            Assert.Equal(phase == "speak" ? 1 : 0, r.Tts.Spoken.Count);
        }
        finally
        {
            release.TrySetResult();
            r.C.Stop();
        }
    }

    [Fact]
    public async Task A_gaming_retirement_before_Run_does_not_open_the_microphone_or_retire_a_successor()
    {
        var retired = new Rig();
        retired.Mic.OnOpen = _ => retired.C.Stop(); // Ensure a regressed fixture terminates without a real microphone.
        retired.C.RetireForGaming("Gaming fixture.");
        var end = await retired.Run();
        Assert.Equal(VoiceConversationEndReason.GamingMode, end.Reason);
        Assert.Equal("Gaming fixture.", end.Message);
        Assert.Empty(retired.States);
        Assert.Equal(0, retired.Mic.Opens);
        Assert.Empty(retired.Chat.Sent);
        Assert.Empty(retired.Tts.Spoken);

        var successor = new Rig();
        successor.Mic.OnOpen = _ => retired.C.RetireForGaming("Late former visit.");
        successor.Stt.Handler = (_, _) =>
        {
            successor.C.Stop();
            return Task.FromResult("No late submission.");
        };
        Assert.Equal(VoiceConversationEndReason.UserStopped, (await successor.Run()).Reason);
        Assert.Equal(1, successor.Mic.Opens);
    }

    [Fact]
    public async Task A_gaming_entry_releases_a_paused_conversation_without_manual_resume()
    {
        var r = new Rig();
        r.Mic.Factory = (_, clock) => new FakeCapture(clock, _ => 0);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.C.Changed += (state, _) =>
        {
            if (state == VoiceConversationState.Paused) paused.TrySetResult();
        };
        Task<VoiceConversationEnd> mode = r.Run();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await paused.Task.WaitAsync(timeout.Token);
            r.C.RetireForGaming("Gaming fixture.");
            Assert.Equal(VoiceConversationEndReason.GamingMode, (await mode.WaitAsync(timeout.Token)).Reason);
            Assert.False(r.C.BargeIn());
            Assert.Equal(1, r.Mic.Opens);
        }
        finally { r.C.Stop(); }
    }

    [Fact]
    public void Actual_view_retires_the_exact_voice_before_the_dispatcher_refresh()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int a = view.IndexOf("private void OnVoiceGamingStateChanged(", StringComparison.Ordinal);
        int b = view.IndexOf("private async void VoiceMode_Click(", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        string handoff = view[a..b];
        int positive = handoff.IndexOf("if (gaming)", StringComparison.Ordinal);
        int latch = handoff.IndexOf("voiceAtEntry?.RetireForGaming", StringComparison.Ordinal);
        int dispatcher = handoff.IndexOf("_dispatcher.TryEnqueue", StringComparison.Ordinal);
        Assert.True(positive >= 0 && latch > positive && dispatcher > latch);
        Assert.Contains("Volatile.Read(ref _voiceConversation)", handoff[positive..latch]);
        Assert.Contains("ObserveVoiceGaming(LocalVoiceEnvironment.IsGamingActive());", handoff[dispatcher..]);
        Assert.Contains("ReferenceEquals(Volatile.Read(ref _voiceConversation), controller)", view[b..]);
        Assert.Contains("CompareExchange(ref _voiceConversation, null, controller)", view[b..]);
    }

    [Fact]
    public async Task Gaming_mode_hard_off_never_opens_the_microphone()
    {
        var r = new Rig();
        r.Env.Gaming = "Gaming Mode is active.";
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.GamingMode, end.Reason);
        Assert.Equal(0, r.Mic.Opens);
    }

    [Fact]
    public async Task Entering_gaming_mode_mid_conversation_ends_it_before_listening_again()
    {
        var r = new Rig();
        r.Tts.Handler = (_, _, _) => { r.Env.Gaming = "Gaming Mode is active."; return Task.CompletedTask; };
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.GamingMode, end.Reason);
        Assert.Equal(1, r.Mic.Opens);
    }

    [Fact]
    public async Task Missing_speech_engines_end_the_mode_before_recording()
    {
        var r = new Rig();
        r.Env.Engines = "The local speech-to-text engine is not installed.";
        VoiceConversationEnd end = await r.Run();
        Assert.Equal(VoiceConversationEndReason.EnginesUnavailable, end.Reason);
        Assert.Equal(0, r.Mic.Opens);
    }

    [Theory]
    [InlineData(false, "none", VoiceConversationEndReason.EnginesUnavailable)]
    [InlineData(true, "none", VoiceConversationEndReason.EnginesUnavailable)]
    [InlineData(false, "stop", VoiceConversationEndReason.UserStopped)]
    [InlineData(true, "stop", VoiceConversationEndReason.UserStopped)]
    [InlineData(false, "gaming", VoiceConversationEndReason.GamingMode)]
    [InlineData(true, "gaming", VoiceConversationEndReason.GamingMode)]
    public async Task Confirmed_engine_assets_lost_after_preflight_ends_without_another_microphone_open(
        bool synthesis, string interrupt, VoiceConversationEndReason expected)
    {
        var r = new Rig();
        int openAttempts = 0;
        r.Mic.OnOpen = _ => openAttempts++;
        void Interrupt()
        {
            if (interrupt == "stop") r.C.Stop();
            if (interrupt == "gaming") r.Env.Gaming = "Gaming Mode is active.";
        }
        if (synthesis)
            r.Tts.Handler = (_, _, _) => { Interrupt(); throw new LocalTtsFilesUnavailableException(); };
        else
            r.Stt.Handler = (_, _) => { Interrupt(); throw new LocalSttFilesUnavailableException(); };

        var end = await r.Run();

        Assert.Equal(expected, end.Reason);
        Assert.Equal(1, openAttempts);
        Assert.True(Assert.Single(r.Mic.Captures).Disposed);
        Assert.Equal(synthesis ? 1 : 0, r.Chat.Sent.Count);
        Assert.Equal(synthesis ? 1 : 0, r.Tts.Spoken.Count);
        Assert.Equal(0, r.C.ConsecutiveFailures);
        if (interrupt == "none")
        {
            Assert.Contains(VoiceMessages.SpeechSetupHint, end.Message);
            Assert.Contains(synthesis ? "local voice" : "speech-to-text", end.Message);
        }
        else Assert.DoesNotContain(VoiceMessages.SpeechSetupHint, end.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Untyped_adapter_failure_still_retries_and_can_complete_a_normal_turn(bool synthesis)
    {
        var r = new Rig();
        if (synthesis)
            r.Tts.Handler = (n, _, _) => n == 1
                ? Task.FromException(new LocalAiException("Transient voice issue.")) : Task.CompletedTask;
        else
            r.Stt.Handler = (n, _) => n == 1
                ? Task.FromException<string>(new LocalAiException("Transient capture issue.")) : Task.FromResult("hello");
        r.Mic.OnOpen = n => { if (n == 3) r.C.Stop(); };

        Assert.Equal(VoiceConversationEndReason.UserStopped, (await r.Run()).Reason);
        Assert.Equal(2, r.Mic.Opens);
        Assert.Equal(synthesis ? 2 : 1, r.Tts.Spoken.Count);
        Assert.Equal(0, r.C.ConsecutiveFailures);
    }

    [Theory]
    [InlineData(false, VoiceConversationEndReason.UserStopped)]
    [InlineData(true, VoiceConversationEndReason.GamingMode)]
    public async Task Stale_transcription_is_not_submitted_after_stop_or_Gaming(
        bool gaming, VoiceConversationEndReason expected)
    {
        var r = new Rig();
        r.Stt.Handler = (_, _) =>
        {
            if (gaming) r.Env.Gaming = "Gaming Mode is active.";
            else r.C.Stop();
            return Task.FromResult("late transcript");
        };
        r.Mic.OnOpen = n => { if (n > 1) r.C.Stop(); };

        var end = await r.Run();

        Assert.Equal(expected, end.Reason);
        Assert.Empty(r.Chat.Sent);
        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(1, r.Mic.Opens);
    }

    [Theory]
    [InlineData(false, VoiceConversationEndReason.UserStopped)]
    [InlineData(true, VoiceConversationEndReason.GamingMode)]
    public async Task Stale_chat_reply_does_not_start_playback_after_stop_or_Gaming(
        bool gaming, VoiceConversationEndReason expected)
    {
        var r = new Rig();
        r.Chat.Handler = (_, _, _) =>
        {
            if (gaming) r.Env.Gaming = "Gaming Mode is active.";
            else r.C.Stop();
            return Task.FromResult(new VoiceReply(VoiceReplyOutcome.Completed, "late reply"));
        };
        r.Mic.OnOpen = n => { if (n > 1) r.C.Stop(); };

        var end = await r.Run();

        Assert.Equal(expected, end.Reason);
        Assert.Single(r.Chat.Sent);
        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(1, r.Mic.Opens);
    }

    [Fact]
    public async Task Terminal_notification_finishes_before_a_new_run_can_claim_the_controller()
    {
        var r = new Rig();
        r.Env.Engines = "Unavailable.";
        Task<VoiceConversationEnd>? overlapping = null;
        bool attempted = false;
        r.C.Changed += (state, _) =>
        {
            if (state != VoiceConversationState.Off || attempted) return;
            attempted = true;
            overlapping = r.C.RunAsync();
        };
        Assert.Equal(VoiceConversationEndReason.EnginesUnavailable, (await r.Run()).Reason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => overlapping!);
        Assert.Equal(VoiceConversationEndReason.EnginesUnavailable, (await r.Run()).Reason);
    }

    [Theory]
    [InlineData(VoiceConversationState.Thinking)]
    [InlineData(VoiceConversationState.Speaking)]
    public async Task State_notification_can_revoke_admission_before_dispatch(VoiceConversationState stopAt)
    {
        var r = new Rig();
        r.C.Changed += (state, _) => { if (state == stopAt) r.C.Stop(); };

        Assert.Equal(VoiceConversationEndReason.UserStopped, (await r.Run()).Reason);
        Assert.Equal(stopAt == VoiceConversationState.Thinking ? 0 : 1, r.Chat.Sent.Count);
        Assert.Empty(r.Tts.Spoken);
        Assert.Equal(1, r.Mic.Opens);
    }

    [Fact]
    public async Task Transcription_returned_after_its_own_deadline_is_not_sent()
    {
        var r = new Rig(new VoiceConversationOptions
        {
            TranscribeTimeout = TimeSpan.FromMilliseconds(20),
            MaxConsecutiveFailures = 1
        });
        r.Stt.Handler = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return "late transcript";
        };
        r.Mic.OnOpen = n => { if (n > 1) r.C.Stop(); };

        var end = await r.Run();

        Assert.Equal(VoiceConversationEndReason.RepeatedFailures, end.Reason);
        Assert.Contains("did not finish", end.Message);
        Assert.Empty(r.Chat.Sent);
    }

    [Fact]
    public async Task Failing_start_notification_does_not_leak_the_controller_lease()
    {
        var r = new Rig();
        r.Env.Engines = "Unavailable.";
        Action<VoiceConversationState, string> failing = (state, _) =>
        {
            if (state == VoiceConversationState.Starting) throw new InvalidOperationException("test listener unavailable");
        };
        r.C.Changed += failing;

        Assert.Equal(VoiceConversationEndReason.Error, (await r.Run()).Reason);
        Assert.Equal(VoiceConversationState.Off, r.C.State);
        r.C.Changed -= failing;
        Assert.Equal(VoiceConversationEndReason.EnginesUnavailable, (await r.Run()).Reason);
    }

    [Fact]
    public async Task Starting_twice_is_rejected()
    {
        var r = new Rig();
        r.Mic.Factory = (_, c) => new FakeCapture(c, _ => 0.0);
        Task<VoiceConversationEnd>? second = null;
        r.C.Changed += (s, _) =>
        {
            if (s == VoiceConversationState.Listening && second == null)
            {
                second = r.C.RunAsync();
                r.C.Stop();
            }
        };
        await r.Run();
        await Assert.ThrowsAsync<InvalidOperationException>(() => second!);
    }
}
