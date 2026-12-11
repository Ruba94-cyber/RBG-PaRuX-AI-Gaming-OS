using System;
using System.Threading;
using System.Threading.Tasks;

namespace PaRuX.Services;

internal enum VoicePreviewOutcome { Completed, Stopped, TimedOut, Busy }

/// <summary>One transient preview at a time; all methods are called by its UI owner.</summary>
internal sealed class VoicePreviewSession
{
    internal const int MaxTextLength = 500;
    internal const int MaxPlaybackBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);
    private readonly SpeechStreamingPlaybackSession _streaming;
    private CancellationTokenSource? _active;

    internal VoicePreviewSession() : this(new SpeechStreamingPlaybackSession()) { }
    internal VoicePreviewSession(SpeechStreamingPlaybackSession streaming) => _streaming = streaming;

    internal bool IsActive => _active is not null;

    internal void Stop() => _active?.Cancel();

    internal async Task<SpeechPlaybackOutcome> RunStreamingAsync(string text,
        Func<string, SpeechPcmPlaybackQueue, CancellationToken, Task> produce,
        Func<SpeechPlaybackSource, CancellationToken, Task<SpeechSinkExit>> play, CancellationToken lifetime = default)
    {
        if (IsActive || _streaming.IsBusy) return SpeechPlaybackOutcome.Busy;
        if (lifetime.IsCancellationRequested) return SpeechPlaybackOutcome.Stopped;
        ValidateText(text);

        using var owner = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, lifetime);
        _active = owner;
        try
        {
            return await _streaming.RunAsync((queue, ct) => produce(text, queue, ct), play, linked.Token);
        }
        finally
        {
            _active = null;
        }
    }

    private static void ValidateText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            throw new ArgumentException("Expected a short voice preview.", nameof(text));
    }

    internal async Task<VoicePreviewOutcome> RunAsync(string text,
        Func<string, CancellationToken, Task<byte[]>> synthesize,
        Func<byte[], CancellationToken, Task> play, TimeSpan? timeout = null, CancellationToken lifetime = default)
    {
        if (IsActive || _streaming.IsBusy) return VoicePreviewOutcome.Busy;
        if (lifetime.IsCancellationRequested) return VoicePreviewOutcome.Stopped;
        ValidateText(text);

        using var owner = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, deadline.Token, lifetime);
        _active = owner;
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            byte[] wave = await synthesize(text, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (wave.Length is 0 or > MaxPlaybackBytes)
                throw new InvalidOperationException("The audio preview is empty or exceeds the playback limit.");
            await play(wave, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return VoicePreviewOutcome.Completed;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
            return VoicePreviewOutcome.Stopped;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return VoicePreviewOutcome.TimedOut;
        }
        finally
        {
            _active = null;
        }
    }
}
