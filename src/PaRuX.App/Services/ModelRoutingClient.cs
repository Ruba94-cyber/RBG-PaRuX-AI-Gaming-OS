using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed class ModelRoutingClient
    {
        public static ModelRoutingClient Current { get; } = new ModelRoutingClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(15));
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        private readonly object _forcedNextChatGate = new object();
        private RouteRequest? _forcedNextChatRoute;

        private ModelRoutingClient() { }

        public Task<ChatRoutingPreferenceDto> GetChatPreferenceAsync(CancellationToken ct) =>
            SendAsync<ChatRoutingPreferenceDto>(HttpMethod.Get, "/api/v1/chat/model-routing", null, ct);

        public Task<ChatRoutingPreferenceDto> SetChatPreferenceAsync(
            SetChatRoutingPreferenceRequest request, CancellationToken ct) =>
            SendAsync<ChatRoutingPreferenceDto>(HttpMethod.Post, "/api/v1/chat/model-routing", request, ct);

        internal async Task<(List<ManagedModelInfo> Models, WorkflowQueueIdentity? Peer)> ReadManagedInventoryForReviewAsync(
            CancellationToken ct)
        {
            // The normal read-only Hub inventory can start Core as before; only a list actually
            // received on a peer-attested connection can authorize review of a row.
            await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is { } peer)
            {
                try
                {
                    List<ManagedModelInfo> inventory = await MediaCheckpointsClient.SendReviewedAsync<List<ManagedModelInfo>>(
                        peer, "/api/v1/models/library", null, ct, method: HttpMethod.Get,
                        maximumResponseBytes: 4 * 1024 * 1024, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                    return (inventory, PaRuXServerController.TryReadReviewedCoreIdentity() == peer ? peer : null);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                { /* Browsing can continue without an authoritative peer for any Use action. */ }
            }
            return (await ModelDownloadClient.Current.ListManagedModelsAsync(ct).ConfigureAwait(false), null);
        }

        internal Task<ChatRoutingPreferenceDto> UseReviewedLocalModelAsync(
            DiscoverLocalFile reviewed, WorkflowQueueIdentity originalPeer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != originalPeer)
                throw new LocalAiException("The Core that supplied this model inventory has changed.");
            return MediaCheckpointsClient.SendReviewedAsync<ChatRoutingPreferenceDto>(originalPeer,
                "/api/v1/chat/model-routing/reviewed-local",
                new { reviewed.FileName, reviewed.SizeBytes, LastWriteUtc = reviewed.LastWriteTimeUtc }, ct);
        }

        private const string ReviewedSelectionIntentRoute = "/api/v1/chat/model-routing/reviewed-intent";

        // No network discovery, server startup, or unguarded old-Core fallback for this confirmation.
        internal async Task<string> ReadReviewedSelectionIntentAsync(WorkflowQueueIdentity peer, CancellationToken ct)
        {
            RequireReviewedPeer(peer, ct);
            var capture = await MediaCheckpointsClient.SendReviewedAsync<ReviewedChatSelectionIntent>(
                peer, ReviewedSelectionIntentRoute, null, ct, method: HttpMethod.Get,
                maximumResponseBytes: CandidateManualChatReview.MaximumIntentObservationBytes, timeout: TimeSpan.FromSeconds(10),
                readResponse: (response, token) => CandidateManualChatReview.ReadSelectionIntentReplyAsync<ReviewedChatSelectionIntent>(
                    response, CandidateManualChatReview.MaximumIntentObservationBytes, token)).ConfigureAwait(false);
            RequireReviewedPeer(peer, ct);
            return ValidSelectionIntent(capture.Intent) ? capture.Intent
                : throw new LocalAiException("Core did not confirm the routing preference review.");
        }

        internal async Task<ChatRoutingPreferenceDto> UseReviewedLocalModelWithIntentAsync(
            DiscoverLocalFile reviewed, WorkflowQueueIdentity peer, string intent, CancellationToken ct)
        {
            RequireReviewedPeer(peer, ct);
            if (!ValidSelectionIntent(intent)) throw new LocalAiException("The routing preference review is invalid.");
            var receipt = await MediaCheckpointsClient.SendReviewedAsync<ReviewedChatSelectionReceipt>(
                peer, ReviewedSelectionIntentRoute,
                new ReviewedChatSelectionRequest(reviewed.FileName, reviewed.SizeBytes, reviewed.LastWriteTimeUtc, intent), ct,
                maximumResponseBytes: CandidateManualChatReview.MaximumIntentWriteReceiptBytes, timeout: TimeSpan.FromSeconds(10),
                readResponse: (response, token) => CandidateManualChatReview.ReadSelectionIntentReplyAsync<ReviewedChatSelectionReceipt>(
                    response, CandidateManualChatReview.MaximumIntentWriteReceiptBytes, token)).ConfigureAwait(false);
            if (!ValidSelectionIntent(receipt.Intent) || receipt.Intent == intent
                || receipt.Intent[..32] != intent[..32] || receipt.Preference is null)
                throw new LocalAiException("Core did not confirm this reviewed selection write.");
            string current = await ReadReviewedSelectionIntentAsync(peer, ct).ConfigureAwait(false);
            return current == receipt.Intent ? receipt.Preference
                : throw new LocalAiException("The reviewed selection changed again. Check Chat.");
        }

        private static bool ValidSelectionIntent(string? value) => value is { Length: 64 }
            && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

        private static void RequireReviewedPeer(WorkflowQueueIdentity peer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The Core that supplied this model inventory has changed.");
        }

        public Task<AutoRoutingTuningDto> GetAutoTuningAsync(CancellationToken ct) =>
            SendAsync<AutoRoutingTuningDto>(HttpMethod.Get, "/api/v1/chat/model-routing/tuning", null, ct);

        public Task<AutoRoutingTuningDto> SetAutoTuningAsync(
            SetAutoRoutingTuningRequest request, CancellationToken ct) =>
            SendAsync<AutoRoutingTuningDto>(HttpMethod.Post, "/api/v1/chat/model-routing/tuning", request, ct);

        public Task<AutoRoutingTuningDto> ResetAutoTuningAsync(CancellationToken ct) =>
            SendAsync<AutoRoutingTuningDto>(HttpMethod.Delete, "/api/v1/chat/model-routing/tuning", null, ct);

        public Task<CandidatePoolResponse> GetCandidatesAsync(string role, CancellationToken ct) =>
            SendAsync<CandidatePoolResponse>(HttpMethod.Get,
                "/api/v1/router/candidates/" + Uri.EscapeDataString(role), null, ct);

        public Task AddCandidateAsync(string role, string fileName, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/router/candidates/" + Uri.EscapeDataString(role),
                new AddCandidateRequest { FileName = fileName }, ct);

        public Task RemoveCandidateAsync(string role, string fileName, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete,
                "/api/v1/router/candidates/" + Uri.EscapeDataString(role) + "/" + Uri.EscapeDataString(fileName), null, ct);

        public Task<RouteDecisionDto> ResolveAsync(
            string role, string mode, string? exactCandidateFileName, CancellationToken ct) =>
            SendAsync<RouteDecisionDto>(HttpMethod.Post, "/api/v1/router/resolve",
                new RouteRequest
                {
                    Role = role,
                    Mode = mode,
                    ExactCandidateFileName = string.IsNullOrWhiteSpace(exactCandidateFileName)
                        ? null : exactCandidateFileName
                }, ct);

        public void QueueForcedNextChat(string role, string exactCandidateFileName)
        {
            lock (_forcedNextChatGate)
            {
                _forcedNextChatRoute = new RouteRequest
                {
                    Role = role,
                    Mode = RouteMode.Manual,
                    ExactCandidateFileName = exactCandidateFileName,
                    ExactManagedModelFileName = exactCandidateFileName
                };
            }
        }

        internal bool HasForcedNextChatRoute
        {
            get
            {
                lock (_forcedNextChatGate)
                    return _forcedNextChatRoute is not null;
            }
        }

        public RouteRequest? TakeForcedNextChatRoute()
        {
            lock (_forcedNextChatGate)
            {
                RouteRequest? route = _forcedNextChatRoute;
                _forcedNextChatRoute = null;
                return route;
            }
        }

        public Task<CodingModelSelectionDto> GetCodingModelSelectionAsync(CancellationToken ct) =>
            SendAsync<CodingModelSelectionDto>(HttpMethod.Get, "/api/v1/coding/model-selection", null, ct);

        public Task SetCodingModelSelectionModeAsync(string mode, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Put, "/api/v1/coding/model-selection/mode",
                new SetCodingModelSelectionModeRequest { Mode = mode }, ct);

        public Task<RuntimeBackendRaceResult> RunBackendRaceAsync(
            RuntimeBackendRaceRequest request, CancellationToken ct) =>
            SendAsync<RuntimeBackendRaceResult>(HttpMethod.Post,
                "/api/v1/runtime/performance/backend-race", request, ct);

        public async Task<IReadOnlyList<ScopedRoutingOverrideDto>> GetCapabilityOverridesAsync(CancellationToken ct)
        {
            try
            {
                return await SendAsync<List<ScopedRoutingOverrideDto>>(
                    HttpMethod.Get, "/api/v1/chat/capability-overrides", null, ct).ConfigureAwait(false);
            }
            catch
            {
                return Array.Empty<ScopedRoutingOverrideDto>();
            }
        }

        public async Task<ScopedRoutingOverrideDto?> GetCapabilityOverrideAsync(
            string role, string profile, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            string path = "/api/v1/chat/capability-overrides/" + Uri.EscapeDataString(role) + "/" + Uri.EscapeDataString(profile);
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NoContent || response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Capability override request failed (" + (int)response.StatusCode + "): " + detail);
            }
            return await response.Content.ReadFromJsonAsync<ScopedRoutingOverrideDto>(JsonOptions, ct).ConfigureAwait(false);
        }

        public Task<ScopedRoutingOverrideDto> SetCapabilityOverrideAsync(
            string role, string profile, SetScopedRoutingOverrideRequest request, CancellationToken ct)
        {
            string path = "/api/v1/chat/capability-overrides/" + Uri.EscapeDataString(role) + "/" + Uri.EscapeDataString(profile);
            return SendAsync<ScopedRoutingOverrideDto>(HttpMethod.Put, path, request, ct);
        }

        public Task DeleteCapabilityOverrideAsync(string role, string profile, CancellationToken ct)
        {
            string path = "/api/v1/chat/capability-overrides/" + Uri.EscapeDataString(role) + "/" + Uri.EscapeDataString(profile);
            return SendNoContentAsync(HttpMethod.Delete, path, null, ct);
        }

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
                throw new LocalAiException("Model routing request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty model-routing response.");
            return value;
        }

        private static async Task SendNoContentAsync(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Model routing request failed (" + (int)response.StatusCode + "): " + detail);
            }
        }
    }
}
