using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>
/// Bridges one local continuous speech turn to the bounded PCM FIFO. A queue read is not a
/// measurement of speaker playback. The consumer owns the device, deadline and Stop lifecycle.
/// </summary>
internal static class SpeechPcmPlaybackPump
{
    private const int MaxAudioFrames = 512;
    private const int MaxAudioBytes = VoicePreviewSession.MaxPlaybackBytes;

    internal static async Task RunAsync(IAsyncEnumerable<SpeechStreamFrame> frames,
        SpeechPcmPlaybackQueue queue, CancellationToken cancellationToken)
    {
        string? requestId = null;
        int nextSequence = 0, audioBytes = 0;
        bool sawDone = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await foreach (var frame in frames.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (sawDone || frame is null || frame.Sequence != nextSequence++
                    || frame.SampleRate != SpeechPcmPlaybackQueue.SampleRate
                    || frame.Channels != SpeechPcmPlaybackQueue.Channels
                    || !string.Equals(frame.Format, SpeechPcmPlaybackQueue.Format, StringComparison.Ordinal))
                    throw InvalidStream();

                if (requestId is null)
                {
                    if (frame.Type != "start" || string.IsNullOrWhiteSpace(frame.RequestId)
                        || frame.RequestId.Length > 128 || frame.Samples != 0 || !string.IsNullOrEmpty(frame.Base64Data))
                        throw InvalidStream();
                    requestId = frame.RequestId;
                    continue;
                }

                if (!string.Equals(frame.RequestId, requestId, StringComparison.Ordinal)) throw InvalidStream();
                if (frame.Type == "audio")
                {
                    if (nextSequence > MaxAudioFrames + 1 || frame.Samples <= 0
                        || frame.Samples > SpeechPcmPlaybackQueue.MaxFrameBytes / SpeechPcmPlaybackQueue.SampleBytes)
                        throw InvalidStream();
                    int frameBytes = frame.Samples * SpeechPcmPlaybackQueue.SampleBytes;
                    if (frameBytes > MaxAudioBytes - audioBytes
                        || frame.Base64Data is null || frame.Base64Data.Length != ((frameBytes + 2) / 3) * 4)
                        throw InvalidStream();
                    var pcm = new byte[frameBytes];
                    if (!Convert.TryFromBase64String(frame.Base64Data, pcm, out int written) || written != frameBytes)
                        throw InvalidStream();
                    await queue.WriteAsync(pcm, frame.Samples, frame.SampleRate, frame.Channels,
                        frame.Format, cancellationToken).ConfigureAwait(false);
                    audioBytes += frameBytes;
                }
                else if (frame.Type == "done")
                {
                    if (audioBytes == 0 || frame.Samples != audioBytes / SpeechPcmPlaybackQueue.SampleBytes
                        || !string.IsNullOrEmpty(frame.Base64Data))
                        throw InvalidStream();
                    sawDone = true;
                }
                else if (frame.Type == "error" && frame.Samples == 0 && string.IsNullOrEmpty(frame.Base64Data))
                {
                    // Record the terminal cause before the sink sees the abort or transport disposal
                    // delays completion of the producer task. Never copy provider diagnostic text.
                    queue.Abort(frame.ErrorCode switch
                    {
                        "speech_timeout" => SpeechPcmProviderFailure.TimedOut,
                        SpeechSynthesisFailure.LocalAssetsUnavailable => SpeechPcmProviderFailure.LocalAssetsUnavailable,
                        _ => SpeechPcmProviderFailure.Failed
                    });
                    throw InvalidStream();
                }
                else throw InvalidStream();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!sawDone) throw InvalidStream();
            queue.Complete();
        }
        catch
        {
            queue.Abort();
            throw;
        }
    }

    private static InvalidDataException InvalidStream() => new("Invalid or incomplete local speech stream.");
}
