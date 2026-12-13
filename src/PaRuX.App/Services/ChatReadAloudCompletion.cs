using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

/// <summary>Apply a native audio completion only to the attempt still active on the UI thread.</summary>
internal static class ChatReadAloudCompletion
{
    internal static Action ForAttempt<T>(T attempt, Func<T?> current, Action<Action> post, Action stop)
        where T : class =>
        () => post(() =>
        {
            if (ReferenceEquals(current(), attempt)) stop();
        });
}


internal enum ChatReadAloudOutcome { PlaybackStarted, Retired, EngineUnavailable, NoWave }

/// <summary>Exact local playback lifetime, retained until the matching player completes or is explicitly retired.</summary>
internal sealed class ChatReadAloudAttempt : IDisposable
{
    private readonly Conversation _owner;
    private readonly ChatMessage _message;
    private readonly string _ownerId;
    private readonly string? _messageId;
    private readonly string _role;
    private readonly bool _incognito;
    private readonly CancellationTokenSource _stop = new();
    private int _uiStopQueued;

    internal ChatReadAloudAttempt(Conversation owner, ChatMessage message)
    {
        _owner = owner;
        _message = message;
        _ownerId = owner.Id;
        _messageId = message.MessageId;
        _role = message.Role;
        _incognito = owner.IsIncognito;
        Text = message.Content;
        Token = _stop.Token;
    }

    internal string Text { get; }
    internal CancellationToken Token { get; }
    internal bool IsChangedReply(ChatMessage message) =>
        ReferenceEquals(_message, message) &&
        (message.MessageId != _messageId || message.Role != _role || message.Content != Text);

    internal bool Matches(Conversation? current)
    {
        if (Token.IsCancellationRequested || !ReferenceEquals(_owner, current)
            || _owner.Id != _ownerId || _owner.IsIncognito != _incognito
            || IsChangedReply(_message)) return false;

        // Identity comes from the actual displayed message instance, not a matching
        // string, imported row, or another version with the same message identifier.
        try
        {
            foreach (ChatMessage candidate in _owner.Messages)
                if (ReferenceEquals(candidate, _message)) return true;
        }
        catch (InvalidOperationException) { } // A concurrent history update is not an admission.
        return false;
    }

    internal void Retire()
    {
        try { _stop.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { } // Cancellation callback errors must not prevent the owned UI stop.
    }

    internal bool RetireForUi()
    {
        Retire();
        // Streaming updates must not post one Stop callback per token.
        return Interlocked.Exchange(ref _uiStopQueued, 1) == 0;
    }

    internal async Task<ChatReadAloudOutcome> RunReplyAsync(string text, Func<bool> owns,
        Func<CancellationToken, Task<bool>> ready,
        Func<string, CancellationToken, Task<byte[]>> synthesize,
        Func<byte[], CancellationToken, Task> play, Action preparing)
    {
        // This reply path sends text to a speech engine that stages input/output files.
        // Retire private replies even when a caller mistakenly supplies an affirmative UI lease.
        bool OwnsReply() => !_incognito && !_owner.IsIncognito && owns();
        if (!MayContinue(OwnsReply)) return ChatReadAloudOutcome.Retired;
        bool installed = await ready(Token);
        if (!MayContinue(OwnsReply)) return ChatReadAloudOutcome.Retired;
        if (!installed) return ChatReadAloudOutcome.EngineUnavailable;
        preparing();
        return await RunWaveAsync(OwnsReply, async ct => await synthesize(text, ct), play);
    }

    internal async Task<ChatReadAloudOutcome> RunWaveAsync(Func<bool> owns,
        Func<CancellationToken, Task<byte[]?>> load, Func<byte[], CancellationToken, Task> play)
    {
        if (!MayContinue(owns)) return ChatReadAloudOutcome.Retired;
        byte[]? wave = await load(Token);
        if (!MayContinue(owns)) return ChatReadAloudOutcome.Retired;
        if (wave is null || wave.Length == 0) return ChatReadAloudOutcome.NoWave;
        await play(wave, Token);
        return MayContinue(owns) ? ChatReadAloudOutcome.PlaybackStarted : ChatReadAloudOutcome.Retired;
    }

    private bool MayContinue(Func<bool> owns)
    {
        if (!Token.IsCancellationRequested && owns()) return true;
        Retire();
        return false;
    }

    public void Dispose()
    {
        Retire();
        _stop.Dispose();
    }
}
