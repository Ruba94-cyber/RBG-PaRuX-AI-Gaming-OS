using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatReadAloudScopeTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    internal static readonly byte[] NeutralWav = MakeNeutralWav();

    [Fact]
    public async Task A_late_installed_reply_after_switch_away_and_back_never_synthesizes_or_plays()
    {
        var (owner, reply) = Chat();
        var (other, _) = Chat();
        Conversation current = owner;
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        var waiting = Gate();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int synthesis = 0, playback = 0;
        var reading = attempt.RunReplyAsync(attempt.Text, () => attempt.Matches(current),
            _ => { waiting.TrySetResult(); return ready.Task; },
            (_, _) => { synthesis++; return Task.FromResult(NeutralWav); },
            (_, _) => { playback++; return Task.CompletedTask; }, () => { });

        await waiting.Task.WaitAsync(Guard);
        current = other;
        attempt.Retire(); // Source lifetime event; the old transport deliberately ignores cancellation.
        current = owner;
        ready.SetResult(true);

        Assert.Equal(ChatReadAloudOutcome.Retired, await reading.WaitAsync(Guard));
        Assert.True(attempt.Token.IsCancellationRequested);
        Assert.Equal(0, synthesis);
        Assert.Equal(0, playback);
    }

    [Fact]
    public async Task A_late_complete_WAV_cannot_play_after_the_original_view_unloads()
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        var entered = Gate();
        var late = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken workerToken = default;
        int plays = 0;
        var reading = attempt.RunReplyAsync(attempt.Text, () => attempt.Matches(owner),
            _ => Task.FromResult(true),
            (text, ct) =>
            {
                Assert.Equal("The small lighthouse shines.", text);
                workerToken = ct;
                entered.TrySetResult();
                return late.Task;
            },
            (_, _) => { plays++; return Task.CompletedTask; }, () => { });

        await entered.Task.WaitAsync(Guard);
        attempt.Dispose(); // UI unload stops and releases the active attempt while the worker is in flight.
        late.SetResult(NeutralWav);
        Assert.True(workerToken.IsCancellationRequested);
        Assert.Equal(ChatReadAloudOutcome.Retired, await reading.WaitAsync(Guard));
        Assert.Equal(0, plays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queued_retirement_and_late_results_from_one_playback_kind_cannot_stop_the_replacement(bool firstIsReply)
    {
        var (firstChat, firstMessage) = Chat();
        var (secondChat, secondMessage) = Chat();
        using var first = new ChatReadAloudAttempt(firstChat, firstMessage);
        using var second = new ChatReadAloudAttempt(secondChat, secondMessage);
        ChatReadAloudAttempt? active = first;
        Conversation visible = firstChat;
        bool Owns(ChatReadAloudAttempt attempt) => ReferenceEquals(active, attempt) && attempt.Matches(visible);
        var queued = new Queue<Action>();
        int stops = 0, latePlays = 0, newPlays = 0;
        var delayed = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<byte[]> Delay() => delayed.Task;
        Task FirstPlayer(byte[] _, CancellationToken __) { latePlays++; return Task.CompletedTask; }

        Task<ChatReadAloudOutcome> old = firstIsReply
            ? first.RunReplyAsync(first.Text, () => Owns(first), _ => Task.FromResult(true),
                (_, _) => Delay(), FirstPlayer, () => { })
            : first.RunWaveAsync(() => Owns(first), async _ => await Delay(), FirstPlayer);
        Assert.True(first.RetireForUi());
        Assert.False(first.RetireForUi());
        ChatReadAloudCompletion.ForAttempt(first, () => active, queued.Enqueue,
            () => { stops++; active = null; })();

        active = second;
        visible = secondChat;
        Task NewPlayer(byte[] bytes, CancellationToken ct)
        {
            Assert.Equal(NeutralWav, bytes);
            Assert.False(ct.IsCancellationRequested);
            newPlays++;
            return Task.CompletedTask;
        }

        var replacement = firstIsReply
            ? second.RunWaveAsync(() => Owns(second), _ => Task.FromResult<byte[]?>(NeutralWav), NewPlayer)
            : second.RunReplyAsync(second.Text, () => Owns(second), _ => Task.FromResult(true),
                (_, _) => Task.FromResult(NeutralWav), NewPlayer, () => { });
        Assert.Equal(ChatReadAloudOutcome.PlaybackStarted, await replacement.WaitAsync(Guard));
        queued.Dequeue()();
        delayed.SetResult(NeutralWav);

        Assert.Equal(ChatReadAloudOutcome.Retired, await old.WaitAsync(Guard));
        Assert.Equal(0, latePlays);
        Assert.Equal(1, newPlays);
        Assert.Equal(0, stops);
        Assert.Same(second, active);
        Assert.False(second.Token.IsCancellationRequested);
        ChatReadAloudCompletion.ForAttempt(second, () => active, queued.Enqueue,
            () => { stops++; active = null; })();
        queued.Dequeue()();
        Assert.Equal(1, stops);
        Assert.Null(active);
    }

    [Fact]
    public async Task Retirement_while_the_player_is_opening_cancels_the_matching_intake_and_cannot_report_playing()
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        var opening = Gate();
        var returnFromPlayer = Gate();
        CancellationToken playerToken = default;
        var result = attempt.RunWaveAsync(() => attempt.Matches(owner),
            _ => Task.FromResult<byte[]?>(NeutralWav), async (bytes, ct) =>
            {
                Assert.Equal(NeutralWav, bytes);
                playerToken = ct;
                opening.TrySetResult();
                await returnFromPlayer.Task; // Simulates a native opener that returned after its old UI was retired.
            });
        await opening.Task.WaitAsync(Guard);
        attempt.Retire();
        returnFromPlayer.SetResult();

        Assert.Equal(ChatReadAloudOutcome.Retired, await result.WaitAsync(Guard));
        Assert.True(playerToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData("different chat")]
    [InlineData("replaced message")]
    [InlineData("updated text")]
    [InlineData("message id")]
    [InlineData("chat id")]
    [InlineData("incognito change")]
    public void Same_text_and_saved_ids_are_not_enough_to_authorize_an_old_view(string change)
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        Conversation current = owner;
        switch (change)
        {
            case "different chat":
                current = new Conversation { Id = owner.Id };
                current.Messages.Add(reply);
                break;
            case "replaced message":
                owner.Messages[0] = new() { Role = reply.Role, MessageId = reply.MessageId, Content = reply.Content };
                break;
            case "updated text":
                reply.Content += " A gull circles above.";
                Assert.True(attempt.IsChangedReply(reply));
                break;
            case "message id": reply.MessageId = Guid.NewGuid().ToString("N"); break;
            case "chat id": owner.Id = Guid.NewGuid().ToString("N"); break;
            case "incognito change": owner.IsIncognito = true; break;
        }
        Assert.False(attempt.Matches(current));
    }

    [Fact]
    public async Task An_unavailable_local_engine_still_reports_unavailable_without_synthesis_or_playback()
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        Assert.Equal(ChatReadAloudOutcome.EngineUnavailable,
            await attempt.RunReplyAsync(attempt.Text, () => attempt.Matches(owner), _ => Task.FromResult(false),
                (_, _) => throw new InvalidOperationException("No synthesis expected"),
                (_, _) => throw new InvalidOperationException("No playback expected"), () => throw new InvalidOperationException()));
    }

    [Fact]
    public async Task Preparing_status_cannot_authorize_synthesis_after_reentrant_retirement()
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        bool ran = false;
        Assert.Equal(ChatReadAloudOutcome.Retired, await attempt.RunReplyAsync(attempt.Text, () => attempt.Matches(owner),
            _ => Task.FromResult(true), (_, _) => { ran = true; return Task.FromResult(NeutralWav); },
            (_, _) => Task.CompletedTask, attempt.Retire));
        Assert.False(ran);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Private_reply_is_refused_even_when_the_caller_claims_the_view_is_current(
        bool privateAtCapture, bool privateAtAdmission)
    {
        var (owner, reply) = Chat();
        owner.IsIncognito = privateAtCapture;
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        owner.IsIncognito = privateAtAdmission;
        int callbacks = 0;
        var result = await attempt.RunReplyAsync(attempt.Text, () => { callbacks++; return true; },
            _ => { callbacks++; return Task.FromResult(true); },
            (_, _) => { callbacks++; return Task.FromResult(NeutralWav); },
            (_, _) => { callbacks++; return Task.CompletedTask; }, () => callbacks++);
        Assert.Equal(ChatReadAloudOutcome.Retired, result);
        Assert.True(attempt.Token.IsCancellationRequested);
        Assert.Equal(0, callbacks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_private_owner_state_after_readiness_or_preparation_never_reaches_synthesis(bool changeDuringReadiness)
    {
        var (owner, reply) = Chat();
        using var attempt = new ChatReadAloudAttempt(owner, reply);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int prepared = 0, synthesized = 0, played = 0;
        var reading = attempt.RunReplyAsync(attempt.Text, () => true,
            _ => ready.Task, (_, _) => { synthesized++; return Task.FromResult(NeutralWav); },
            (_, _) => { played++; return Task.CompletedTask; },
            () => { prepared++; owner.IsIncognito = true; });
        if (changeDuringReadiness) owner.IsIncognito = true;
        ready.SetResult(true);
        Assert.Equal(ChatReadAloudOutcome.Retired, await reading.WaitAsync(Guard));
        Assert.Equal(changeDuringReadiness ? 0 : 1, prepared);
        Assert.Equal(0, synthesized);
        Assert.Equal(0, played);
    }

    [Fact]
    public void Incognito_reply_control_is_unavailable_and_handler_refuses_before_using_the_reply()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int setup = view.IndexOf("private void ConfigureReadAloudButton(", StringComparison.Ordinal);
        Assert.True(setup >= 0);
        int buttonGuard = view.IndexOf("if (owner.IsIncognito)", setup, StringComparison.Ordinal);
        Assert.True(buttonGuard >= 0);
        int hidden = view.IndexOf("button.Visibility = Visibility.Collapsed;", buttonGuard, StringComparison.Ordinal);
        Assert.True(hidden >= 0);
        int disabled = view.IndexOf("button.IsEnabled = false;", hidden, StringComparison.Ordinal);
        Assert.True(disabled >= 0);
        int refused = view.IndexOf("return;", disabled, StringComparison.Ordinal);
        Assert.True(refused >= 0);
        int attached = view.IndexOf("button.Click +=", refused, StringComparison.Ordinal);
        Assert.True(attached >= 0);
        int handler = view.IndexOf("private async Task ToggleReadAloudAsync(", attached, StringComparison.Ordinal);
        Assert.True(handler >= 0);
        int admission = view.IndexOf("if (owner.IsIncognito || !ReferenceEquals(owner, ChatSession.Current.Conversation)) return;",
            handler, StringComparison.Ordinal);
        int attemptStart = view.IndexOf("var attempt = new ChatReadAloudAttempt(", handler, StringComparison.Ordinal);
        int status = view.IndexOf("ShowTransientStatus(", handler, StringComparison.Ordinal);
        Assert.True(setup >= 0 && buttonGuard > setup && hidden > buttonGuard && disabled > hidden && refused > disabled
            && attached > refused && handler > attached && admission > handler && attemptStart > admission && status > admission);
    }

    [Fact]
    public void Real_view_and_player_use_the_owned_attempt_without_a_microphone_or_new_voice()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        string narration = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.StoryNarration.cs"));
        string player = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/VoiceDevices.cs"));
        Assert.Contains("Unloaded += (_, _) => StopReadAloud()", view);
        Assert.Contains("RetireReadAloudForUi(Volatile.Read(ref _readAloudAttempt))", view);
        Assert.Contains("attempt.Matches(ChatSession.Current.Conversation)", view);
        Assert.Contains("SpeechClient.Current.SynthesizeBytesAsync(value, null, ct)", view);
        Assert.Contains("var prepared = SpeechTextPreparer.PrepareForPlayback(attempt.Text);", view);
        Assert.Contains("attempt.RunReplyAsync(prepared.Text, Owns", view);
        Assert.Contains("ShowTransientStatus(prepared.Truncated", view);
        Assert.Contains("Preparazione della voce in locale…\"), Owns)", view);
        Assert.Contains("if (stillCurrent?.Invoke() == false) return;", view);
        Assert.Contains("attempt.RunWaveAsync(ExactScene", narration);
        Assert.Contains("ReadStoryNarrationAsync(marker, ct)", narration);
        Assert.Contains("ToggleReadAloudAsync(button, owner, message)", view);
        Assert.Contains("ToggleStoryNarrationAsync(play, owner, marker)", narration);
        int start = player.IndexOf("internal async Task PlayVerifiedAsync(", StringComparison.Ordinal);
        int nativePlay = player.IndexOf("player.Play();", start, StringComparison.Ordinal);
        int priorCheck = player.LastIndexOf("ct.ThrowIfCancellationRequested();", nativePlay, StringComparison.Ordinal);
        int catchAfter = player.IndexOf("catch", nativePlay, StringComparison.Ordinal);
        Assert.True(start >= 0 && nativePlay > start && priorCheck > start && catchAfter > nativePlay);
        Assert.Equal("ct.ThrowIfCancellationRequested();", player[priorCheck..nativePlay].Trim());
        Assert.Contains("ct.ThrowIfCancellationRequested();", player[(nativePlay + "player.Play();".Length)..catchAfter]);
    }

    [Fact]
    public void Rebuilding_chat_retires_only_the_exact_story_narration_stop_card_before_clear()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        string windowed = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.RenderWindow.cs"));
        string narration = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.StoryNarration.cs"));

        Assert.Contains("WatchStoryNarrationCard(button, attempt);", narration);
        Assert.Contains("button.Unloaded += Detached;", narration);
        Assert.Contains("StopReadAloudIf(attempt);", narration[narration.IndexOf("void Detached(", StringComparison.Ordinal)..]);
        Assert.Contains("StopReadAloudIf(card.Attempt);", narration);
        Assert.Contains("card.Button.Unloaded -= card.Unloaded;", view);
        Assert.Contains("StopStoryNarrationBeforeMessageVisualReset();\n            MessagesPanel.Children.Clear();", view.Replace("\r\n", "\n"));
        Assert.Contains("StopStoryNarrationBeforeMessageVisualReset();\n            MessagesPanel.Children.Clear();", windowed.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Cached_chat_hide_stops_only_narration_and_new_playback_requires_the_visible_source()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        string narration = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.StoryNarration.cs"));
        Assert.Contains("RegisterPropertyChangedCallback(VisibilityProperty", view);
        Assert.Contains("if (Visibility != Visibility.Visible) StopHiddenStoryNarration();", view);
        Assert.Contains("if (_activeNarrationPlayback is not null) StopReadAloud();", narration);
        Assert.Contains("if (XamlRoot is not { } root || !OwnsStoryNarrationPlaybackView(button, root)) return;", narration);
        Assert.Contains("bool Owns() => OwnsStoryNarrationPlaybackView(button, root) && OwnsReadAloud(attempt, root);", narration);
        Assert.Contains("IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)", narration);
        Assert.Contains("&& button.IsLoaded && ReferenceEquals(button.XamlRoot, root);", narration);
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static (Conversation, ChatMessage) Chat()
    {
        var owner = new Conversation();
        var message = new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N"),
            Content = "The small lighthouse shines." };
        owner.Messages.Add(message);
        return (owner, message);
    }

    private static byte[] MakeNeutralWav()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(42); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1);
        writer.Write((short)1); writer.Write(24000); writer.Write(48000);
        writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(6);
        writer.Write((short)-2); writer.Write((short)0); writer.Write((short)2);
        return stream.ToArray();
    }
}
