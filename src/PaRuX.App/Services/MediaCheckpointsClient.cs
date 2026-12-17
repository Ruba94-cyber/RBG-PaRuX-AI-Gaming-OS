using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

namespace PaRuX.Services
{
    /// <summary>
    /// Client for reassigning which real ComfyUI checkpoint (diffusion_models\*.safetensors)
    /// backs image/video/edit generation - see PaRuX.Server's LocalAiPaths.SetMediaCheckpointOverride
    /// for the full design. Follows the exact same bootstrap/token/error-handling shape as
    /// <see cref="ModelRolesClient"/>.
    /// </summary>
    public sealed class MediaCheckpointsClient
    {
        public static MediaCheckpointsClient Current { get; } = new MediaCheckpointsClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(15));
        /// <summary>A Hugging Face discovery refresh reads dozens of repository listings, so it gets its own longer timeout (the server caps it at 4 minutes).</summary>
        private static readonly HttpClient SlowHttp = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(5));
        private MediaCheckpointsClient() { }

        public Task<List<MediaCheckpointStatus>> GetCheckpointsAsync(CancellationToken ct) =>
            SendAsync<List<MediaCheckpointStatus>>(HttpMethod.Get, "/api/v1/media/checkpoints", null, ct);

        internal async Task<InstalledMediaTemplateObservation> InspectInstalledTemplateAsync(string type, string file,
            CancellationToken ct)
        {
            WorkflowQueueIdentity identity = PaRuXServerController.TryReadReviewedCoreIdentity()
                ?? throw new LocalAiException("The running PaRuX Core is not available for review.");
            string route = "/api/v1/media/checkpoints/template-observation?type=" + Uri.EscapeDataString(type)
                + "&file=" + Uri.EscapeDataString(file);
            var observation = await SendReviewedAsync<InstalledMediaTemplateObservation>(identity, route, null, ct,
                method: HttpMethod.Get, maximumResponseBytes: 4096, timeout: TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != identity ||
                observation.Type != type || observation.FileName != file ||
                observation.TemplateBytes is < 1 or > 256 * 1024 ||
                observation.TemplateSha256 is not { Length: 64 } hash ||
                !System.Linq.Enumerable.All(hash, c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new LocalAiException("The selected template observation could not be confirmed.");
            return observation;
        }

        public Task<MediaCheckpointStatus> SetCheckpointAsync(string type, string fileName, CancellationToken ct) =>
            SendAsync<MediaCheckpointStatus>(HttpMethod.Post, "/api/v1/media/checkpoints/" + Uri.EscapeDataString(type),
                new SetMediaCheckpointRequest { FileName = fileName }, ct);

        public Task<MediaCheckpointStatus> ResetCheckpointAsync(string type, CancellationToken ct) =>
            SendAsync<MediaCheckpointStatus>(HttpMethod.Post, "/api/v1/media/checkpoints/" + Uri.EscapeDataString(type) + "/reset", null, ct);

        public Task<List<RecommendedCheckpoint>> GetRecommendedAsync(CancellationToken ct) =>
            SendAsync<List<RecommendedCheckpoint>>(HttpMethod.Get, "/api/v1/media/checkpoints/recommended", null, ct);

        public Task<MediaCheckpointStatus> ActivateAsync(string type, string fileName, CancellationToken ct) =>
            SendAsync<MediaCheckpointStatus>(HttpMethod.Post, "/api/v1/media/checkpoints/activate",
                new ActivateCheckpointRequest { Type = type, FileName = fileName }, ct);

        public Task<MediaLaneStatus> GetLaneAsync(CancellationToken ct) =>
            SendAsync<MediaLaneStatus>(HttpMethod.Get, "/api/v1/media/lane", null, ct);

        public Task<MediaLaneStatus> SetLaneAsync(string lane, CancellationToken ct) =>
            SendAsync<MediaLaneStatus>(HttpMethod.Post, "/api/v1/media/lane", new SetMediaLaneRequest { Lane = lane }, ct);

        public Task<MediaCatalogueResponse> GetCatalogueAsync(string lane, CancellationToken ct) =>
            SendAsync<MediaCatalogueResponse>(HttpMethod.Get, "/api/v1/media/catalogue?lane=" + Uri.EscapeDataString(lane), null, ct);

        /// <summary>Installed LoRAs with their family and how each relates to the active image checkpoint (read-only).</summary>
        public async Task<(string CheckpointFamilyName, List<InstalledLoraChoice> Choices)> GetInstalledLorasAsync(CancellationToken ct)
        {
            System.Text.Json.JsonElement body = await SendAsync<System.Text.Json.JsonElement>(HttpMethod.Get, "/api/v1/media/loras/installed", null, ct).ConfigureAwait(false);
            return CreateLoraStackPresenter.ParseInstalled(body);
        }

        /// <summary>Discovered (not curated) Hugging Face media candidates per capability and lane.</summary>
        public Task<MediaDiscoveryResponse> GetDiscoveryAsync(CancellationToken ct) =>
            SendAsync<MediaDiscoveryResponse>(HttpMethod.Get, "/api/v1/media/discovery", null, ct);

        /// <summary>Explicit read-only upstream Hugging Face search; Core may persist a metadata-only cache, but never downloads or activates a checkpoint.</summary>
        public Task<MediaDiscoverySearchResponse> SearchDiscoveryAsync(string query, string lane, CancellationToken ct) =>
            SendAsync<MediaDiscoverySearchResponse>(HttpMethod.Get,
                "/api/v1/media/discovery/search?query=" + Uri.EscapeDataString(query.Trim()) + "&lane=" + Uri.EscapeDataString(lane), null, ct, SlowHttp);

        /// <summary>Explicit user refresh of the discovered list. Lists models only; never downloads one.</summary>
        public Task<MediaDiscoveryRefreshResultDto> RefreshDiscoveryAsync(CancellationToken ct) =>
            SendAsync<MediaDiscoveryRefreshResultDto>(HttpMethod.Post, "/api/v1/media/discovery/refresh", null, ct, SlowHttp);

        /// <summary>Asks PaRuX Core to read the Hugging Face listing and return the pinned commit, size and resolve URL for one file.</summary>
        public Task<HuggingFaceCheckpointResolution> ResolveHuggingFaceAsync(string repoId, string filePath, CancellationToken ct) =>
            SendAsync<HuggingFaceCheckpointResolution>(HttpMethod.Get,
                "/api/v1/media/checkpoints/huggingface/resolve?repoId=" + Uri.EscapeDataString(repoId)
                + "&filePath=" + Uri.EscapeDataString(filePath), null, ct);

        /// <summary>Moves a downloaded checkpoint into ComfyUI's folder WITHOUT pinning it, so Automatic mode can pick it.</summary>
        public Task<MediaCheckpointStatus> InstallForAutomaticAsync(string type, string fileName, CancellationToken ct) =>
            SendAsync<MediaCheckpointStatus>(HttpMethod.Post, "/api/v1/media/checkpoints/activate",
                new ActivateCheckpointRequest { Type = type, FileName = fileName, AssignOverride = false }, ct);

        internal Task<List<LegacyCheckpointInventoryItem>> ListLegacyCheckpointsAsync(CancellationToken ct) =>
            SendAsync<List<LegacyCheckpointInventoryItem>>(HttpMethod.Get, "/api/v1/media/checkpoints/misplaced", null, ct, SlowHttp);

        internal async Task<(LegacyCheckpointReview Review, WorkflowQueueIdentity Identity)> PrepareLegacyCheckpointCopyAsync(
            LegacyCheckpointInventoryItem selected, CancellationToken ct)
        {
            WorkflowQueueIdentity identity = PaRuXServerController.TryReadReviewedCoreIdentity()
                ?? throw new LocalAiException("The running PaRuX Core is not available for review.");
            LegacyCheckpointReview review = await SendReviewedAsync<LegacyCheckpointReview>(identity,
                "/api/v1/media/checkpoints/misplaced/copy-review", new { selected.FileName, selected.SizeBytes }, ct).ConfigureAwait(false);
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != identity)
                throw new LocalAiException("The reviewed PaRuX Core changed.");
            return (review, identity);
        }

        internal Task<LegacyCheckpointCopyReply> CopyReviewedLegacyCheckpointAsync(string reviewId, WorkflowQueueIdentity reviewedCore)
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                return Task.FromResult(new LegacyCheckpointCopyReply("refused", "review_core_changed"));
            return SendReviewedAsync<LegacyCheckpointCopyReply>(reviewedCore,
                "/api/v1/media/checkpoints/misplaced/copy-reviewed", new { reviewId }, CancellationToken.None, readConflict: true);
        }

        internal static async Task<T> SendReviewedAsync<T>(WorkflowQueueIdentity identity, string route, object? body,
            CancellationToken ct, bool readConflict = false, HttpMethod? method = null,
            int maximumResponseBytes = 8192, TimeSpan? timeout = null,
            Func<System.Net.HttpStatusCode, T?>? knownFailure = null,
            Func<HttpResponseMessage, CancellationToken, Task<T>>? readServiceUnavailable = null) where T : class
        {
            using var client = CreateReviewedClient(identity, maximumResponseBytes, timeout ?? TimeSpan.FromMinutes(5));
            using var request = new HttpRequestMessage(method ?? HttpMethod.Post, new Uri(identity.Endpoint, route));
            if (body != null) request.Content = JsonContent.Create(body);
            request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable && readServiceUnavailable is not null)
                return await readServiceUnavailable(response, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && !(readConflict && response.StatusCode == System.Net.HttpStatusCode.Conflict))
                return knownFailure?.Invoke(response.StatusCode)
                    ?? throw new LocalAiException("Core did not confirm the requested checkpoint action.");
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false)
                ?? throw new LocalAiException("Core returned no checkpoint action receipt.");
        }

        // Some existing reviewed mutations acknowledge with headers and no body.
        internal static async Task<System.Net.HttpStatusCode> SendReviewedStatusAsync(WorkflowQueueIdentity identity,
            string route, CancellationToken ct, TimeSpan timeout)
        {
            using var client = CreateReviewedClient(identity, 8192, timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(identity.Endpoint, route));
            request.Headers.Add("X-PaRuX-Token", identity.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            return response.StatusCode;
        }

        private static HttpClient CreateReviewedClient(WorkflowQueueIdentity identity, int responseLimit, TimeSpan timeout)
        {
            var peer = new ExpectedPeerIdentity(identity.ProcessId, identity.ProcessStartUtcTicks, identity.ImagePath);
            return new HttpClient(AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == identity.Endpoint.Port ? new[] { peer } : Array.Empty<ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false))
            {
                Timeout = timeout,
                MaxResponseContentBufferSize = responseLimit
            };
        }

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, HttpClient? client = null)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await (client ?? Http).SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Media checkpoint request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty media-checkpoint response.");
            return value;
        }
    }
}
