using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services
{
    /// <summary>Local music generation through PaRuX Core (ACE-Step 1.5 in the managed ComfyUI). Returns the saved FLAC and its artifact path.</summary>
    public sealed class MusicClient
    {
        public static MusicClient Current { get; } = new MusicClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(Timeout.InfiniteTimeSpan);
        private MusicClient() { }

        public async Task<MediaAsset> GenerateAsync(MusicGenerateRequest request, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var message = new HttpRequestMessage(HttpMethod.Post, server.Endpoint.TrimEnd('/') + "/api/v1/music/generate")
            {
                Content = JsonContent.Create(request)
            };
            message.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(message, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Music generation failed (" + (int)response.StatusCode + "): " + ExtractError(detail));
            }
            MediaAsset? asset = await response.Content.ReadFromJsonAsync<MediaAsset>(cancellationToken: ct).ConfigureAwait(false);
            return asset ?? throw new LocalAiException("PaRuX Core returned no music.");
        }

        internal async Task<MediaAsset> GenerateReviewedAsync(MusicGenerateRequest request, Guid expectedReview, Func<bool> ownsVisit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            WorkflowQueueIdentity core = PaRuXServerController.TryReadReviewedCoreIdentity()
                ?? throw new LocalAiException("The running PaRuX Core is not available for music review.");
            var peer = new ExpectedPeerIdentity(core.ProcessId, core.ProcessStartUtcTicks, core.ImagePath);
            using var transport = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == core.Endpoint.Port && PaRuXServerController.TryReadReviewedCoreIdentity() == core
                    ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Timeout.InfiniteTimeSpan };
            return await ReviewedMusicTransport.SendReviewedAsync(core, PaRuXServerController.TryReadReviewedCoreIdentity, ownsVisit,
                transport, request, expectedReview, ct).ConfigureAwait(false);
        }

        /// <summary>Writes the generated audio into PaRuX's managed audio folder and returns the path.</summary>
        public static async Task<string> SaveAsync(MediaAsset asset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string mediaType = asset.MediaType;
            string encoded = asset.Base64Data;
            if (mediaType != "audio/flac" || encoded is not { Length: > 0 and <= GeneratedMusicFlac.MaximumBase64Characters })
                throw new InvalidDataException("PaRuX Core did not return a bounded FLAC music result.");
            // Create calls this from the UI thread. Decode and inspect the same
            // immutable response snapshot off-thread before creating any file.
            var (bytes, info) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                byte[] decoded = Convert.FromBase64String(encoded);
                return (decoded, GeneratedMusicFlac.Inspect(decoded, ct));
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(bytes.LongLength);
            string id = Guid.NewGuid().ToString("N");
            string path = Path.Combine(AppPaths.GeneratedAudioDir, id + ".flac");
            string staging = Path.Combine(AppPaths.GeneratedAudioDir, "." + id + ".partial");
            bool ownsStaging = false;
            try
            {
                await using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    ownsStaging = true;
                    await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(staging, path, overwrite: false);
                ownsStaging = false;
                asset.MediaType = mediaType;
                asset.DurationSeconds = info.DeclaredDurationSeconds;
                return path;
            }
            finally
            {
                if (ownsStaging)
                {
                    try { File.Delete(staging); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static string ExtractError(string body)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var error)) return error.GetString() ?? body;
            }
            catch (System.Text.Json.JsonException) { }
            return body;
        }
    }
}
