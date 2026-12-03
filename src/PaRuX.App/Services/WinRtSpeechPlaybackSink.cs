using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace PaRuX.Services;

/// <summary>
/// One owned Windows streaming playback turn. Intentionally not enabled in Settings until the
/// native player lifecycle, device routing and Stop behavior have been verified on Windows.
/// </summary>
internal static class WinRtSpeechPlaybackSink
{
    internal static Task<SpeechSinkExit> PlayAsync(SpeechPlaybackSource source, CancellationToken cancellationToken) =>
        new Turn(source, cancellationToken).RunAsync();

    private sealed class Turn(SpeechPlaybackSource input, CancellationToken cancellationToken)
    {
        private static readonly TimeSpan DataCheckInterval = TimeSpan.FromMilliseconds(20);
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(500);
        private readonly object _sync = new();
        private readonly CancellationTokenSource _stopCallbacks = new();
        private readonly TaskCompletionSource<SpeechSinkExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SpeechPcmSampleClock _clock = new();
        private readonly byte[] _pcm = new byte[SpeechPcmSampleClock.MaxSampleBufferBytes];
        private TaskCompletionSource? _pendingRequests;
        private int _requestCount;
        private bool _reading;
        private bool _requestFailed;
        private bool _stopping;
        private bool _sentEof;

        internal async Task<SpeechSinkExit> RunAsync()
        {
            using (_stopCallbacks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var descriptor = new AudioStreamDescriptor(AudioEncodingProperties.CreatePcm(
                    SpeechPcmPlaybackQueue.SampleRate, SpeechPcmPlaybackQueue.Channels, 16));
                var stream = new MediaStreamSource(descriptor) { CanSeek = false, BufferTime = TimeSpan.Zero };
                using var media = MediaSource.CreateFromMediaStreamSource(stream);
                using var player = new MediaPlayer();
                stream.SampleRequested += OnSampleRequested;
                stream.Closed += OnClosed;
                player.MediaEnded += OnEnded;
                player.MediaFailed += OnFailed;
                SpeechSinkExit outcome;
                try
                {
                    player.Source = media;
                    cancellationToken.ThrowIfCancellationRequested();
                    player.Play();
                    outcome = await _exit.Task.WaitAsync(cancellationToken);
                }
                finally
                {
                    Task pending;
                    lock (_sync)
                    {
                        _stopping = true;
                        pending = _pendingRequests?.Task ?? Task.CompletedTask;
                    }

                    stream.SampleRequested -= OnSampleRequested;
                    stream.Closed -= OnClosed;
                    player.MediaEnded -= OnEnded;
                    player.MediaFailed -= OnFailed;

                    // Resolve pending deferrals before dropping the owned player/source. The
                    // coordinator's shutdown deadline refuses overlap if native cleanup stalls.
                    await _stopCallbacks.CancelAsync();
                    await pending;
                    try { player.Pause(); }
                    finally { player.Source = null; }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return _requestFailed ? SpeechSinkExit.EndedEarly : outcome;
            }
        }

        private async void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            lock (_sync)
            {
                if (_stopping || _exit.Task.IsCompleted || cancellationToken.IsCancellationRequested) return;
                if (_reading || _requestCount >= 2)
                {
                    // The previous deferral may still be unwinding, but concurrent reads
                    // of the one nonseekable stream could reorder samples.
                    FailRequest();
                    return;
                }
                _reading = true;
                if (_requestCount++ == 0)
                    _pendingRequests = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            MediaStreamSourceSampleRequestDeferral? deferral = null;
            CancellationToken stop = _stopCallbacks.Token;
            try
            {
                MediaStreamSourceSampleRequest request = args.Request;
                deferral = request.GetDeferral();
                var progress = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    stop.ThrowIfCancellationRequested();
                    var read = input.ReadAvailable(_pcm);
                    switch (read.State)
                    {
                        case SpeechPcmReadState.Data:
                            using (var writer = new DataWriter())
                            {
                                writer.WriteBytes(_pcm[..read.BytesRead]);
                                var time = _clock.Next(read.BytesRead);
                                var sample = MediaStreamSample.CreateFromBuffer(writer.DetachBuffer(), time.Timestamp);
                                sample.Duration = time.Duration;
                                lock (_sync)
                                {
                                    if (!_stopping && !_exit.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
                                        request.Sample = sample;
                                }
                            }
                            return;
                        case SpeechPcmReadState.Drained:
                            lock (_sync)
                            {
                                if (!_stopping && !_exit.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
                                {
                                    _sentEof = true;
                                    request.Sample = null;
                                }
                            }
                            return;
                        case SpeechPcmReadState.Aborted:
                            FailRequest();
                            return;
                        default:
                            // Starvation is neither a zero-length sample nor end of stream.
                            if (progress.Elapsed >= ProgressInterval)
                            {
                                request.ReportSampleProgress(0);
                                progress.Restart();
                            }
                            await Task.Delay(DataCheckInterval, stop).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception) { FailRequest(); }
            finally
            {
                // Complete may make the platform deliver its next request immediately.
                // No access to the shared PCM buffer or sample clock follows this point.
                lock (_sync) _reading = false;
                try { deferral?.Complete(); }
                catch (Exception) { FailRequest(); }
                finally
                {
                    lock (_sync)
                    {
                        if (--_requestCount == 0)
                        {
                            _pendingRequests!.TrySetResult();
                            _pendingRequests = null;
                        }
                    }
                }
            }
        }

        private void FailRequest()
        {
            lock (_sync)
            {
                _requestFailed = true;
                _exit.TrySetResult(SpeechSinkExit.EndedEarly);
            }
        }

        private void OnEnded(MediaPlayer sender, object args)
        {
            lock (_sync)
                if (!_stopping)
                    _exit.TrySetResult(_sentEof ? SpeechSinkExit.DeviceDrained : SpeechSinkExit.EndedEarly);
        }

        private void OnClosed(MediaStreamSource sender, MediaStreamSourceClosedEventArgs args)
        {
            lock (_sync)
                if (!_stopping && !_sentEof)
                    _exit.TrySetResult(SpeechSinkExit.EndedEarly);
            // A normal source close after EOF is not a substitute for MediaEnded.
        }

        private void OnFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => FailRequest();
    }
}
