using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed record SpeechSynthesisArtifactResult(string FileName, double DurationSeconds, bool ArtifactRegistered, long? TtfaMilliseconds = null);

    internal sealed class LocalTtsFilesUnavailableException()
        : LocalAiException("The selected local voice or its dependencies are unavailable.")
    {
    }

    internal sealed class LocalSttFilesUnavailableException()
        : LocalAiException("The compatible local speech-to-text files are unavailable.")
    {
    }

    public sealed class SpeechClient
    {
        public static SpeechClient Current { get; } = new SpeechClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(3));
        private SpeechClient() { }

        public Task<SpeechEngineStatus> GetStatusAsync(CancellationToken ct) =>
            SendAsync<SpeechEngineStatus>(HttpMethod.Get, "/api/v1/speech/engine", null, ct);

        /// <summary>
        /// Synthesizes text and returns the WAV bytes only. Unlike <see cref="SynthesizeAsync"/> it
        /// writes no managed file and registers no Artifact, so transient playback (Read aloud)
        /// does not fill Artifact Workspace.
        /// </summary>
        public async Task<byte[]> SynthesizeBytesAsync(string text, string? voice, CancellationToken ct)
        {
            SynthesizeResponse result = await SendAsync<SynthesizeResponse>(HttpMethod.Post, SynthesizePath,
                new SynthesizeRequest { Text = text, Voice = voice ?? string.Empty }, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(result.Base64Data))
                throw new LocalAiException("The speech engine returned no audio.");
            return Convert.FromBase64String(result.Base64Data);
        }

        public async Task<SynthesizeResponse> SynthesizeAsync(string text, string? voice, CancellationToken ct)
        {
            SynthesizeResponse result = await SendAsync<SynthesizeResponse>(HttpMethod.Post, SynthesizePath,
                new SynthesizeRequest { Text = text, Voice = voice ?? string.Empty }, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.Base64Data))
            {
                try
                {
                    byte[] audioBytes = Convert.FromBase64String(result.Base64Data);
                    AppPaths.EnsureCreated();
                    StorageQuotaService.EnsureCapacity(audioBytes.LongLength);
                    string managedPath = Path.Combine(AppPaths.GeneratedAudioDir, Guid.NewGuid().ToString("N") + ".wav");
                    await File.WriteAllBytesAsync(managedPath, audioBytes, CancellationToken.None).ConfigureAwait(false);
                    await ArtifactCaptureService.Current.CaptureFileAsync(
                        managedPath,
                        "audio",
                        string.IsNullOrWhiteSpace(result.FileName) ? "speech.wav" : result.FileName,
                        "speech-synthesis",
                        new
                        {
                            voice = voice ?? string.Empty,
                            mediaType = result.MediaType,
                            durationSeconds = result.DurationSeconds,
                            textLength = text?.Length ?? 0
                        },
                        markFinal: true,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Write("Speech artifact capture skipped after successful synthesis: " + ex.Message);
                }
            }

            return result;
        }

        /// <summary>
        /// Opens the low-latency v2 Kokoro stream. The response stays open until a done/error frame
        /// or cancellation. Request-id and sequence validation is duplicated client-side so a stale
        /// frame can never be played merely because a server/transport regression emitted it.
        /// </summary>
        public IAsyncEnumerable<SpeechStreamFrame> StreamSynthesizeAsync(
            string text, string? voice, CancellationToken ct) =>
            StreamSynthesizeCoreAsync(text, voice, SpeechNdjsonTransport.ArtifactMaxFrameBytes, ct);

        private async IAsyncEnumerable<SpeechStreamFrame> StreamSynthesizeCoreAsync(
            string text, string? voice, int maxFrameBytes, [EnumeratorCancellation] CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                server.Endpoint.TrimEnd('/') + "/api/v2/speech/synthesize/stream");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            request.Content = JsonContent.Create(new SynthesizeRequest
            {
                Text = text ?? string.Empty,
                Voice = voice ?? string.Empty
            });

            using HttpResponseMessage response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Continuous speech request failed (" + (int)response.StatusCode + "): " + detail);
            }

            string expectedRequestId = response.Headers.TryGetValues("X-PaRuX-Request-Id", out IEnumerable<string>? ids)
                ? string.Join(string.Empty, ids)
                : string.Empty;
            if (string.IsNullOrWhiteSpace(expectedRequestId))
                throw new LocalAiException("PaRuX Core did not identify the continuous speech stream.");

            await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await foreach (SpeechStreamFrame frame in SpeechNdjsonTransport.ReadFramesAsync(
                stream, expectedRequestId, maxFrameBytes, ct).ConfigureAwait(false))
                yield return frame;
        }

        // Desktop playback consumers can use the same authenticated Core stream as Create,
        // without synthesizing a second full WAV or registering an Artifact. Until a native
        // streaming sink is verified, the Settings preview stays on its buffered local path.
        internal Task StreamSynthesizeToPlaybackQueueAsync(string text, string? voice,
            SpeechPcmPlaybackQueue queue, CancellationToken ct) =>
            SpeechPcmPlaybackPump.RunAsync(
                StreamSynthesizeCoreAsync(text, voice, SpeechNdjsonTransport.PlaybackMaxFrameBytes, ct), queue, ct);

        /// <summary>
        /// Stores continuous PCM frames directly as a local WAV instead of retaining a complete
        /// base64 response and decoded byte array in memory. The file is exposed to Artifact
        /// Workspace only after a valid terminal done frame has finalized the WAV header.
        /// </summary>
        public async Task<SpeechSynthesisArtifactResult> SynthesizeStreamToArtifactAsync(
            string text,
            string? voice,
            CancellationToken ct,
            IProgress<long>? ttfaProgress = null)
        {
            AppPaths.EnsureCreated();
            string managedPath = Path.Combine(AppPaths.GeneratedAudioDir, Guid.NewGuid().ToString("N") + ".wav");
            long? observedTtfa = null;
            async IAsyncEnumerable<SpeechStreamFrame> TrackFrames(
                IAsyncEnumerable<SpeechStreamFrame> frames,
                [EnumeratorCancellation] CancellationToken token)
            {
                await foreach (SpeechStreamFrame frame in frames.WithCancellation(token).ConfigureAwait(false))
                {
                    if (frame != null)
                    {
                        if (!observedTtfa.HasValue && string.Equals(frame.Type, "audio", StringComparison.Ordinal))
                        {
                            observedTtfa = frame.TtfaMilliseconds;
                            if (frame.TtfaMilliseconds > 0)
                            {
                                ttfaProgress?.Report(frame.TtfaMilliseconds);
                            }
                        }
                        yield return frame;
                    }
                }
            }

            // Staging is already inside the managed audio folder and is counted by the
            // quota scan. The no-replace move within that folder adds no bytes.
            SpeechPcmWavStreamResult audio = await SpeechPcmWavStreamWriter.WriteAsync(
                TrackFrames(StreamSynthesizeAsync(text, voice, ct), ct), managedPath, ct,
                ensureCapacity: _ => StorageQuotaService.EnsureCapacity(0)).ConfigureAwait(false);

            ArtifactDto? artifact = null;
            try
            {
                artifact = await ArtifactCaptureService.Current.CaptureFileAsync(
                    managedPath,
                    "audio",
                    "speech.wav",
                    "speech-synthesis",
                    new
                    {
                        voice = voice ?? string.Empty,
                        mediaType = "audio/wav",
                        durationSeconds = audio.DurationSeconds,
                        textLength = text?.Length ?? 0,
                        streamedPcm = true,
                        ttfaMilliseconds = observedTtfa
                    },
                    markFinal: true,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Write("Speech artifact registration skipped after successful synthesis: " + ex.Message);
            }

            return new SpeechSynthesisArtifactResult("speech.wav", audio.DurationSeconds, artifact != null, observedTtfa);
        }

        private const string SynthesizePath = "/api/v1/speech/synthesize";
        private const string TranscribePath = "/api/v1/speech/transcribe";

        public Task<TranscribeResponse> TranscribeAsync(string audioBase64, string fileName, CancellationToken ct) =>
            SendAsync<TranscribeResponse>(HttpMethod.Post, TranscribePath,
                new TranscribeRequest { AudioBase64 = audioBase64, FileName = fileName }, ct);

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (method == HttpMethod.Post && path == TranscribePath
                    && SpeechTranscriptionFailure.IsLocalAssetsUnavailableResponse(response.StatusCode, detail))
                    throw new LocalSttFilesUnavailableException();
                if (method == HttpMethod.Post && path == SynthesizePath
                    && SpeechSynthesisFailure.IsLocalAssetsUnavailableResponse(response.StatusCode, detail))
                    throw new LocalTtsFilesUnavailableException();
                throw new LocalAiException("Speech request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty speech response.");
            return value;
        }
    }
}
