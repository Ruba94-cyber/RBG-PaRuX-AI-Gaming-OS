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
    private CancellationTokenSource? _active;

    internal bool IsActive => _active is not null;

    internal void Stop() => _active?.Cancel();

    internal async Task<VoicePreviewOutcome> RunAsync(string text,
        Func<string, CancellationToken, Task<byte[]>> synthesize,
        Func<byte[], CancellationToken, Task> play, TimeSpan? timeout = null)
    {
        if (_active is not null) return VoicePreviewOutcome.Busy;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            throw new ArgumentException("Expected a short voice preview.", nameof(text));

        using var owner = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(timeout ?? DefaultTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(owner.Token, deadline.Token);
        _active = owner;
        try
        {
            byte[] wave = await synthesize(text, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (wave.Length is 0 or > MaxPlaybackBytes)
                throw new InvalidOperationException("The audio preview is empty or exceeds the playback limit.");
            await play(wave, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return VoicePreviewOutcome.Completed;
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested)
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
