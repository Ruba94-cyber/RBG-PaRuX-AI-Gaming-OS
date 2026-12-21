using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed record ManagedModelDeleteOutcome(
        bool Deleted, string Message, IReadOnlyList<string> TextRolesToReset, bool OtherBlockers);

    /// <summary>
    /// The first-class Model Hub client. Text GGUF downloads and compatible media checkpoints use
    /// the same PaRuX Core download queue/budget/integrity boundary; activation remains explicit
    /// because text models and ComfyUI diffusion checkpoints have different runtime destinations.
    /// Stable download-source metadata is journaled before a transfer starts so preserved .partial
    /// bytes remain resumable even if PaRuX Core itself restarts.
    /// </summary>
    public sealed class ModelDownloadClient
    {
        public static ModelDownloadClient Current { get; } = new ModelDownloadClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(30));
        private static readonly HttpClient BroadDiscoveryHttp = CreateBroadDiscoveryClient();
        private ModelDownloadClient() { }

        private static HttpClient CreateBroadDiscoveryClient()
        {
            // Core can spend 60 seconds observing the public feeds. Allow time
            // for its bounded receipt without extending other control-plane calls.
            HttpClient client = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromSeconds(70));
            client.MaxResponseContentBufferSize = ModelDiscoveryRefreshReceipt.MaximumResponseBytes;
            return client;
        }

        /// <summary>Replaces only the mutable resolve-ref segment of a Hugging Face file URL with
        /// the exact immutable commit inspected by the terms/repository-details flow.</summary>
        public static void PinRequestToRevision(ModelDownloadRequest request, string revision)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string? normalizedRevision = ModelRevisionIdentity.Normalize(revision);
            if (normalizedRevision == null)
                throw new InvalidDataException("The repository did not provide a valid immutable commit SHA.");
            if (!Uri.TryCreate(request.DownloadUrl, UriKind.Absolute, out Uri? uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase)
                || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
                throw new InvalidDataException("The selected file is not a Hugging Face HTTPS resolve URL.");

            string[] pathSegments = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped)
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (pathSegments.Length < 5
                || !string.Equals(Uri.UnescapeDataString(pathSegments[0]) + "/" + Uri.UnescapeDataString(pathSegments[1]),
                    request.RepoId, StringComparison.Ordinal)
                || !string.Equals(pathSegments[2], "resolve", StringComparison.Ordinal)
                || !string.Equals(Uri.UnescapeDataString(pathSegments[^1]), request.FileName, StringComparison.Ordinal))
                throw new InvalidDataException("The selected file URL does not match its repository and file name.");

            pathSegments[3] = normalizedRevision;
            string pinnedUrl = uri.GetLeftPart(UriPartial.Authority) + "/" + string.Join('/', pathSegments) + uri.Query;
            request.Revision = normalizedRevision;
            request.DownloadUrl = pinnedUrl;
        }

        public Task<List<ModelSearchResult>> SearchAsync(string query, int limit, CancellationToken ct) =>
            SendAsync<List<ModelSearchResult>>(HttpMethod.Get,
                "/api/v1/models/search?query=" + Uri.EscapeDataString(query) + "&limit=" + limit, null, ct);

        public Task<AiStorageBudgetStatus> GetBudgetAsync(CancellationToken ct) =>
            SendAsync<AiStorageBudgetStatus>(HttpMethod.Get, "/api/v1/models/budget", null, ct);

        public Task<ModelRepoDetails> GetDetailsAsync(string repoId, CancellationToken ct) =>
            SendAsync<ModelRepoDetails>(HttpMethod.Get,
                "/api/v1/models/details?repoId=" + Uri.EscapeDataString(repoId), null, ct);

        public Task<ModelDownloadPlan> GetDownloadPlanAsync(
            string repoId, string? quantization, string setName, string? directory, int partCount, CancellationToken ct) =>
            SendAsync<ModelDownloadPlan>(HttpMethod.Get,
                "/api/v1/models/download-plan?repoId=" + Uri.EscapeDataString(repoId)
                + (string.IsNullOrWhiteSpace(quantization) ? string.Empty : "&quantization=" + Uri.EscapeDataString(quantization))
                + "&setName=" + Uri.EscapeDataString(setName)
                + (directory == null ? string.Empty : "&directory=" + Uri.EscapeDataString(directory))
                + "&partCount=" + partCount, null, ct);

        public Task<List<ModelDownloadStatus>> StartDownloadPlanAsync(ModelDownloadPlanRequest request, CancellationToken ct) =>
            // Older Core builds cannot silently ignore the exact pins on the legacy route.
            SendAsync<List<ModelDownloadStatus>>(HttpMethod.Post, request.ExpectedPublisherFiles != null
                ? "/api/v1/models/download-plan/start-publisher-pinned"
                : "/api/v1/models/download-plan/start-verified", request, ct);

        internal Task<ManualGgufDownloadReview> ReviewManualGgufAsync(WorkflowQueueIdentity peer,
            string repoId, ModelQuantChoice choice, CancellationToken ct) =>
            SendManualGgufAsync<ManualGgufDownloadReview>(peer, HttpMethod.Get,
                "/api/v1/models/download-plan/exact-review?repoId=" + Uri.EscapeDataString(repoId)
                + (string.IsNullOrWhiteSpace(choice.Quantization) ? string.Empty : "&quantization=" + Uri.EscapeDataString(choice.Quantization))
                + "&setName=" + Uri.EscapeDataString(choice.SetName)
                + (choice.Directory == null ? string.Empty : "&directory=" + Uri.EscapeDataString(choice.Directory))
                + "&partCount=" + choice.PartCount.ToString(System.Globalization.CultureInfo.InvariantCulture), null, ct);

        internal Task<ManualGgufDownloadReceipt> StartManualGgufAsync(WorkflowQueueIdentity peer,
            ModelDownloadPlanRequest request, CancellationToken ct) =>
            SendManualGgufAsync<ManualGgufDownloadReceipt>(peer, HttpMethod.Post,
                "/api/v1/models/download-plan/start-exact-reviewed", request, ct);

        internal async Task<ModelDownloadPlan> ReviewGuidedTextWeightsAsync(WorkflowQueueIdentity peer,
            string repoId, ModelQuantChoice choice, CancellationToken ct)
        {
            ModelDownloadPlan plan = await SendManualGgufAsync<ModelDownloadPlan>(peer, HttpMethod.Get,
                "/api/v1/models/download-plan/text-weights-review?repoId=" + Uri.EscapeDataString(repoId)
                + (string.IsNullOrWhiteSpace(choice.Quantization) ? string.Empty : "&quantization=" + Uri.EscapeDataString(choice.Quantization))
                + "&setName=" + Uri.EscapeDataString(choice.SetName)
                + "&directory=" + Uri.EscapeDataString(choice.Directory ?? "")
                + "&partCount=" + choice.PartCount.ToString(System.Globalization.CultureInfo.InvariantCulture), null, ct,
                requireWholeReply: true).ConfigureAwait(false);
            if (plan is not { TextWeightsOnly: true, SupportsExpectedPublisherFiles: true, Projector: null })
                throw new LocalAiException("Core did not confirm a text-only weight plan.");
            return plan;
        }

        internal async Task<IReadOnlyList<ModelDownloadStatus>> StartReviewedTextWeightsPlanAsync(WorkflowQueueIdentity peer,
            ModelDownloadPlanRequest request, CancellationToken ct)
        {
            if (request.ExpectedPublisherFiles is not { Count: > 0 } pins
                || ModelRevisionIdentity.Normalize(request.Revision) is not { } revision)
                throw new LocalAiException("An exact text-weight plan is required.");
            GuidedTextWeightsDownloadReceipt receipt = await SendManualGgufAsync<GuidedTextWeightsDownloadReceipt>(
                peer, HttpMethod.Post, "/api/v1/models/download-plan/start-publisher-pinned-text-weights",
                request, ct, requireWholeReply: true, guidedQuotaRevision: revision).ConfigureAwait(false);
            if (!receipt.TextWeightsOnly || receipt.Revision != revision
                || !ModelHubSplitSetPresentation.MatchesPinnedJobs(receipt.Jobs, revision, pins))
                throw new LocalAiException("Core did not confirm the admitted text-weight request.");
            return receipt.Jobs;
        }

        private static readonly JsonSerializerOptions ManualGgufWireJson = new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false,
            AllowDuplicateProperties = false,
            MaxDepth = 24
        };

        private static async Task<T> SendManualGgufAsync<T>(WorkflowQueueIdentity peer, HttpMethod method,
            string path, object? body, CancellationToken ct, int maximumResponseBytes = 512 * 1024,
            bool requireWholeReply = false, string? guidedQuotaRevision = null) where T : class
        {
            RequireReviewedRecommendationCore(peer, ct);
            using HttpClient client = CreateRecommendationPeerClient(peer, TimeSpan.FromSeconds(30), maximumResponseBytes);
            using var request = new HttpRequestMessage(method, new Uri(peer.Endpoint, path));
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
            Guid admissionId = guidedQuotaRevision is null ? Guid.Empty : Guid.NewGuid();
            if (admissionId != Guid.Empty)
                request.Headers.Add(GuidedTextWeightsQuotaRefusal.HeaderName, admissionId.ToString("N"));
            // No reconnect or alternate route. The response is both byte-bounded and bound to the reviewed process.
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (guidedQuotaRevision is not null && response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                bool exactRefusal = await CandidateManualChatReview.ReadGuidedQuotaRefusalAsync(response, guidedQuotaRevision, admissionId, ct)
                    .ConfigureAwait(false);
                RequireReviewedRecommendationCore(peer, ct);
                if (exactRefusal) throw new GuidedTextWeightsQuotaRefusedException();
            }
            if (!response.IsSuccessStatusCode)
                throw new LocalAiException("Core did not confirm the exact GGUF request (HTTP " + (int)response.StatusCode + ").");
            T? value = requireWholeReply
                ? await CandidateManualChatReview.ReadWholeReviewedReplyAsync<T>(response, maximumResponseBytes,
                    "Core did not return a whole reviewed text-weight receipt.", ct).ConfigureAwait(false)
                : await response.Content.ReadFromJsonAsync<T>(ManualGgufWireJson, ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(peer, ct);
            return value ?? throw new LocalAiException("Core did not return an exact GGUF receipt.");
        }

        /// <summary>Curated "which text model should I get" picks.</summary>
        public Task<List<RecommendedModel>> GetRecommendedAsync(CancellationToken ct) =>
            SendAsync<List<RecommendedModel>>(HttpMethod.Get, "/api/v1/models/recommended", null, ct);

        public Task<ModelDiscoveryCatalog> GetDiscoveryCatalogAsync(CancellationToken ct) =>
            SendAsync<ModelDiscoveryCatalog>(HttpMethod.Get, "/api/v1/models/discovery", null, ct);

        /// <summary>Refreshes public model metadata only after an explicit user action.</summary>
        public async Task<ModelDiscoveryRefreshResult> RefreshDiscoveryAsync(CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct)
                .ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/discovery/refresh");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            request.Content = JsonContent.Create(new { });
            using HttpResponseMessage response = await BroadDiscoveryHttp.SendAsync(request, ct).ConfigureAwait(false);
            return await ModelDiscoveryRefreshReceipt.ReadAsync(response, ct).ConfigureAwait(false);
        }

        /// <summary>Checks only the named public repositories. A cooldown or fetch failure is a
        /// typed outcome from Core, so the view can preserve its existing catalog.</summary>
        public async Task<ModelDiscoveryRefreshResult> RefreshExplicitDiscoveryAsync(
            ModelDiscoveryExplicitRefreshRequest input, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct)
                .ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/discovery/refresh-explicit");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            request.Content = JsonContent.Create(input);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK
                && response.StatusCode != System.Net.HttpStatusCode.TooManyRequests
                && response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable
                && response.StatusCode != System.Net.HttpStatusCode.Conflict)
                throw new LocalAiException("Specific repository check was rejected (" +
                    (int)response.StatusCode + ").");
            ModelDiscoveryRefreshResult? result = await response.Content
                .ReadFromJsonAsync<ModelDiscoveryRefreshResult>(cancellationToken: ct).ConfigureAwait(false);
            if (result == null || result.Outcome is not
                ("refreshed" or "cooldown" or "failed" or "offline" or "cancelled_internet_off" or "refused"))
                throw new LocalAiException("Core returned an invalid repository-check outcome.");
            return result;
        }

        /// <summary>Persist the user's explicit decision to hide one exact Candidate identity.</summary>
        public Task IgnoreCandidateAsync(string candidateKey, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/discovery/" + Uri.EscapeDataString(candidateKey) + "/ignore", null, ct);

        /// <summary>Defer the grouped discovery notice for one exact Candidate revision.</summary>
        public Task DeferCandidateNoticeAsync(string candidateKey, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/discovery/" + Uri.EscapeDataString(candidateKey) + "/notice/later", null, ct);

        /// <summary>Dismiss a notice only after its requested local evaluation was accepted.</summary>
        public Task MarkCandidateNoticeHandledAsync(string candidateKey, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/discovery/" + Uri.EscapeDataString(candidateKey) + "/notice/handled", null, ct);

        public async Task<CandidateEvaluationJobAccepted> StartCandidateEvaluationJobAsync(
            string candidateKey, string managedFileName, CancellationToken ct,
            string? qualityProfileId = null, CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin = null)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/discovery/" + Uri.EscapeDataString(candidateKey) + "/evaluation-jobs");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            request.Content = JsonContent.Create(new StartCandidateEvaluationJobRequest
            {
                ManagedFileName = managedFileName,
                QualityProfileId = qualityProfileId,
                ReviewedPublisherSha256 = reviewedPublisherPin?.Sha256,
                ReviewedPublisherRevision = reviewedPublisherPin?.Revision,
                ReviewedPublisherSizeBytes = reviewedPublisherPin?.SizeBytes
            });
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Conflict
                    && TryGetCandidateEvaluationRejectionCode(detail) is { } errorCode)
                    throw new CandidateEvaluationStartRejectedException(errorCode);
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }

            CandidateEvaluationJobAccepted? accepted = await response.Content
                .ReadFromJsonAsync<CandidateEvaluationJobAccepted>(cancellationToken: ct).ConfigureAwait(false);
            return accepted ?? throw new LocalAiException("PaRuX Core returned an empty Candidate evaluation response.");
        }

        private static string? TryGetCandidateEvaluationRejectionCode(string json)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("error", out JsonElement error)
                    || error.ValueKind != JsonValueKind.String) return null;
                string? value = error.GetString();
                return value is "candidate_license_evidence_missing" or "candidate_license_metadata_changed"
                    or "candidate_license_review_required" or "candidate_provenance_unavailable"
                    or "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown"
                    or "candidate_evaluation_reviewed_pin_changed" or GeneralChatPublisherPipeline.EvaluationRefusal
                    ? value : null;
            }
            catch (JsonException) { return null; }
        }

        public async Task<List<CandidateEvaluationJobStatus>> ListCandidateEvaluationJobsAsync(CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/evaluation-jobs");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }
            List<CandidateEvaluationJobStatus>? value = await response.Content
                .ReadFromJsonAsync<List<CandidateEvaluationJobStatus>>(cancellationToken: ct).ConfigureAwait(false);
            return value ?? throw new LocalAiException("PaRuX Core returned an empty evaluation-job history response.");
        }

        /// <summary>Explicitly revalidates existing speed evidence. It never starts a benchmark or activates a model.</summary>
        internal async Task<DiscoverSpeedRead> ReadVerifiedCandidateSpeedAsync(
            DiscoverSpeedTarget target, WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            // The benchmark receipt belongs to the exact Core that provided the
            // reviewed inventory. A card read never starts or reattaches to Core.
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                return new("review_core_changed");

            try
            {
                DiscoverSpeedRead response = await MediaCheckpointsClient.SendReviewedAsync<DiscoverSpeedRead>(
                    reviewedCore, "/api/v1/models/candidate-utility/verified-speed", new
                    {
                        candidateKey = target.CandidateKey,
                        managedFileName = target.LocalFile.FileName,
                        reviewedPublisherSha256 = target.Sha256,
                        reviewedPublisherSizeBytes = target.LocalFile.SizeBytes
                    }, ct, maximumResponseBytes: 8192, timeout: TimeSpan.FromSeconds(30), knownFailure: status => status switch
                    {
                        System.Net.HttpStatusCode.Conflict => new("gaming"),
                        System.Net.HttpStatusCode.TooManyRequests => new("busy"),
                        _ => null
                    }).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                    ? response : new("review_core_changed");
            }
            catch (Exception ex) when (ex is HttpRequestException or LocalAiException
                && !ct.IsCancellationRequested && PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
            {
                return new("review_core_changed");
            }
        }

        /// <summary>Owner click only: reads saved stages from the exact reviewed Core; no startup or evaluation.</summary>
        internal async Task<CandidatePreparedEvaluationRead> ReadPreparedCandidateEvaluationAsync(
            CandidateUtilityComparisonRequest selection, WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                return new("review_core_changed");
            try
            {
                var response = await MediaCheckpointsClient.SendReviewedAsync<CandidatePreparedEvaluationRead>(
                    reviewedCore, "/api/v1/models/candidate-utility/prepared-evaluation", selection, ct,
                    maximumResponseBytes: 8192, timeout: TimeSpan.FromSeconds(30), knownFailure: status => status switch
                    {
                        System.Net.HttpStatusCode.Conflict => new("gaming"),
                        System.Net.HttpStatusCode.TooManyRequests => new("busy"),
                        _ => new("unavailable")
                    }).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                    ? response : new("review_core_changed");
            }
            catch (Exception ex) when (ex is HttpRequestException or LocalAiException
                && !ct.IsCancellationRequested && PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
            {
                return new("review_core_changed");
            }
        }

        /// <summary>Reads explicit Candidate utility policy readiness; no policy is synthesized.</summary>
        public Task<CandidateUtilityPolicyStatus> GetCandidateUtilityPolicyAsync(CancellationToken ct) =>
            SendAsync<CandidateUtilityPolicyStatus>(HttpMethod.Get,
                "/api/v1/models/candidate-utility/policy", null, ct);

        /// <summary>Reads the exact Core-owned scope for explicit Candidate comparison criteria.</summary>
        public Task<CandidateUtilityPolicyCalibrationContext> GetCandidateUtilityPolicyContextAsync(
            CancellationToken ct, string? qualityProfileId = null) =>
            SendAsync<CandidateUtilityPolicyCalibrationContext>(HttpMethod.Get,
                "/api/v1/models/candidate-utility/policy/context"
                    + (qualityProfileId is null ? string.Empty : "?qualityProfileId=" + Uri.EscapeDataString(qualityProfileId)), null, ct);

        /// <summary>Saves only explicit criteria against the exact context most recently shown to the user.</summary>
        public Task<CandidateUtilityPolicyStatus> ConfigureCandidateUtilityPolicyAsync(
            CandidateUtilityPolicyConfigurationRequest request, CancellationToken ct) =>
            SendAsync<CandidateUtilityPolicyStatus>(HttpMethod.Put,
                "/api/v1/models/candidate-utility/policy/configure", request, ct);

        /// <summary>Explicitly removes the persisted comparison criteria; it creates no replacement defaults.</summary>
        public Task<CandidateUtilityPolicyStatus> ResetCandidateUtilityPolicyAsync(CancellationToken ct) =>
            SendAsync<CandidateUtilityPolicyStatus>(HttpMethod.Delete,
                "/api/v1/models/candidate-utility/policy", null, ct);

        /// <summary>Requests an explicit, read-only comparison of stored evidence. Core remains the
        /// authority for exact provenance, evidence scope, policy and active-reference checks.</summary>
        internal async Task<CandidateUtilityComparisonResponse> CompareCandidateUtilityAsync(
            CandidateUtilityComparisonRequest request, WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            DateTimeOffset requestedUtc = DateTimeOffset.UtcNow;
            CandidateUtilityComparisonResponse response = await ReadReviewedRecommendationAsync<CandidateUtilityComparisonResponse>(
                reviewedCore, HttpMethod.Post, "/api/v1/models/candidate-utility/compare", request, ct,
                TimeSpan.FromSeconds(35), request.IncludeRecommendationProofWitness ? FullPairWireJson : null).ConfigureAwait(false);
            return ModelDiscoverPolicy.BindPairVerificationToRead(response, requestedUtc, DateTimeOffset.UtcNow);
        }

        internal Task<CandidateRecommendationStatusResponse> ReadReviewedCandidateRecommendationStatusAsync(
            WorkflowQueueIdentity reviewedCore, CancellationToken ct) =>
            ReadReviewedRecommendationAsync<CandidateRecommendationStatusResponse>(reviewedCore, HttpMethod.Get,
                "/api/v1/models/candidate-recommendation/status", null, ct, TimeSpan.FromSeconds(5));

        // The Simple path must not use a status with ambiguous, aliased or coerced
        // exact proof fields. Legacy read-only and Advanced behavior is unchanged.
        internal Task<CandidateRecommendationStatusResponse> ReadSimpleManualAdoptionStatusAsync(
            WorkflowQueueIdentity reviewedCore, CancellationToken ct) =>
            ReadReviewedRecommendationAsync<CandidateRecommendationStatusResponse>(reviewedCore, HttpMethod.Get,
                "/api/v1/models/candidate-recommendation/status", null, ct, TimeSpan.FromSeconds(5), FullPairWireJson);

        internal async Task<bool> ReadPreviouslyConfirmedStoredRecommendationAsync(WorkflowQueueIdentity reviewedCore,
            ReviewedProofStoredObservationRequest exact, CancellationToken ct)
        {
            RequireReviewedRecommendationCore(reviewedCore, ct);
            DateTimeOffset started = DateTimeOffset.UtcNow;
            if (!exact.IsFreshAt(started)) return false;
            const int maximumReplyBytes = 512;
            using HttpClient client = CreateRecommendationPeerClient(reviewedCore, TimeSpan.FromSeconds(5), maximumReplyBytes);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(reviewedCore.Endpoint, ReviewedProofStoredObservationRequest.Route))
            { Content = JsonContent.Create(exact) };
            request.Headers.Add("X-PaRuX-Token", reviewedCore.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.Headers.CacheControl is not { NoStore: true }) return false;
            var reply = await CandidateManualChatReview.ReadWholeReviewedReplyAsync<ReviewedProofStoredObservation>(
                response, maximumReplyBytes, "Core did not confirm the stored recommendation observation.", ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(reviewedCore, ct);
            DateTimeOffset finished = DateTimeOffset.UtcNow;
            return reply.ExactProofCurrentlyStored && reply.ObservedUtc.Offset == TimeSpan.Zero
                && exact.IsFreshAt(finished) && started <= reply.ObservedUtc && reply.ObservedUtc <= finished;
        }

        private static async Task<T> ReadReviewedRecommendationAsync<T>(WorkflowQueueIdentity reviewedCore,
            HttpMethod method, string route, object? body, CancellationToken ct, TimeSpan timeout,
            JsonSerializerOptions? responseWire = null) where T : class
        {
            RequireReviewedRecommendationCore(reviewedCore, ct);
            using HttpClient client = CreateRecommendationPeerClient(reviewedCore, timeout);
            using var request = new HttpRequestMessage(method, new Uri(reviewedCore.Endpoint, route));
            if (body is not null) request.Content = JsonContent.Create(body);
            request.Headers.Add("X-PaRuX-Token", reviewedCore.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new LocalAiException("Core did not confirm the requested review.");
            T? value = await response.Content.ReadFromJsonAsync<T>(
                responseWire ?? (method == HttpMethod.Get ? RecommendationWireJson : null), ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(reviewedCore, ct);
            return value ?? throw new LocalAiException("Core returned no recommendation review receipt.");
        }

        private static void RequireReviewedRecommendationCore(WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                throw new LocalAiException("The reviewed Core changed. Refresh Model Hub and compare again.");
        }

        internal async Task<CandidateMeasuredShortlistRead> ReadMeasuredShortlistAsync(
            IReadOnlyList<CandidateUtilityComparisonRequest> challengers, WorkflowQueueIdentity reviewedCore,
            CancellationToken ct, bool trending = false)
        {
            // Do not probe with another peer or start Core. The inventory, request
            // transport and accepted response must belong to one reviewed process.
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != reviewedCore)
                return new("NoWinner", "comparison_core_changed", [], null, null, null, null);
            DateTimeOffset requestedUtc = DateTimeOffset.UtcNow;
            CandidateMeasuredShortlistRead response = await MediaCheckpointsClient.SendReviewedAsync<CandidateMeasuredShortlistRead>(
                reviewedCore, "/api/v1/models/candidate-utility/measured-shortlist" + (trending ? "?cohort=trending" : string.Empty),
                challengers, ct, maximumResponseBytes: 16 * 1024, timeout: TimeSpan.FromSeconds(35),
                readResponse: (reply, token) => CandidateManualChatReview.ReadWholeReviewedReplyAsync<CandidateMeasuredShortlistRead>(
                    reply, 16 * 1024, "Core did not confirm the measured shortlist.", token)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore
                ? ModelDiscoverPolicy.BindShortlistVerificationToRead(response, requestedUtc, DateTimeOffset.UtcNow)
                : new("NoWinner", "comparison_core_changed", [], null, null, null, null);
        }

        /// <summary>Read-only status of the scoped recommendation; reading it changes nothing.</summary>
        internal async Task<CandidateRecommendationStatusResponse?> ReadRunningCandidateRecommendationStatusAsync()
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            CancellationToken ct = budget.Token;
            ServerBootstrap? core = await PaRuXServerController.Current.TryGetAuthenticatedRunningAsync(ct).ConfigureAwait(false);
            if (core is null) return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                core.Endpoint.TrimEnd('/') + "/api/v1/models/candidate-recommendation/status");
            request.Headers.Add("X-PaRuX-Token", core.Token);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await response.Content.LoadIntoBufferAsync(16 * 1024, ct).ConfigureAwait(false);
            return await response.Content.ReadFromJsonAsync<CandidateRecommendationStatusResponse>(
                RecommendationWireJson, ct).ConfigureAwait(false);
        }

        private static readonly JsonSerializerOptions RecommendationWireJson = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true };

        private static readonly JsonSerializerOptions FullPairWireJson = new(RecommendationWireJson)
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 8
        };

        public Task<CandidateRecommendationStatusResponse> GetCandidateRecommendationStatusAsync(CancellationToken ct) =>
            SendAsync<CandidateRecommendationStatusResponse>(HttpMethod.Get,
                "/api/v1/models/candidate-recommendation/status", null, ct);

        /// <summary>Explicit, confirmed promotion. Core's typed outcome is returned for 200/400/409/503 alike so the
        /// UI can show its plain-language reason instead of a transport error.</summary>
        internal Task<CandidateRecommendationTransitionResponse> PromoteCandidateRecommendationAsync(
            PromoteCandidateRecommendationRequest request, WorkflowQueueIdentity reviewedCore, CancellationToken ct) =>
            SendRecommendationTransitionAsync("/api/v1/models/candidate-recommendation/promote", request, ct, reviewedCore);

        internal async Task<string?> ReadReviewedProofPromotionCapabilityAsync(
            WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(reviewedCore);
            try
            {
                var capability = await ReadReviewedRecommendationAsync<ReviewedProofPromotionCapability>(reviewedCore,
                    HttpMethod.Get, ReviewedProofPromotionRequest.CapabilityRoute, null, ct, TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                return capability.Protocol;
            }
            catch (LocalAiException) { return null; } // A legacy or unverified Core cannot open this action.
        }

        private sealed record ReviewedProofPromotionCapability(string? Protocol);

        internal Task<CandidateRecommendationTransitionResponse> PromoteReviewedProofAsync(ReviewedProofPromotionRequest request,
            WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(reviewedCore);
            return SendRecommendationTransitionAsync(ReviewedProofPromotionRequest.PromoteRoute, request, ct,
                reviewedCore, reviewedTimeout: TimeSpan.FromMinutes(2));
        }

        internal Task<CandidateRecommendationTransitionResponse> RollbackCandidateRecommendationAsync(
            RollbackCandidateRecommendationRequest request, WorkflowQueueIdentity reviewedCore, CancellationToken ct) =>
            SendRecommendationTransitionAsync("/api/v1/models/candidate-recommendation/rollback", request, ct, reviewedCore);

        internal Task<CandidateRecommendationTransitionResponse> WithdrawCandidateRecommendationAsync(
            WithdrawCandidateRecommendationRequest request, WorkflowQueueIdentity reviewedCore, CancellationToken ct) =>
            SendRecommendationTransitionAsync("/api/v1/models/candidate-recommendation/withdraw", request, ct, reviewedCore);

        private static async Task<CandidateRecommendationTransitionResponse> SendRecommendationTransitionAsync(
            string path, object body, CancellationToken ct, WorkflowQueueIdentity? reviewedCore = null,
            TimeSpan? reviewedTimeout = null)
        {
            // Reviewed transitions do not run the reconnect/start helper.
            // A reread before dispatch plus a connection-bound OS peer check
            // prevents reusing the action against a replacement process.
            ServerBootstrap? server = null;
            if (reviewedCore is null)
                server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            else
                RequireReviewedRecommendationCore(reviewedCore, ct);
            using HttpClient? reviewedClient = reviewedCore is null ? null
                : reviewedTimeout is { } timeout ? CreateRecommendationPeerClient(reviewedCore, timeout)
                : CreateRecommendationPeerClient(reviewedCore, TimeSpan.FromSeconds(30));
            Uri target = reviewedCore is null ? new Uri(server!.Endpoint.TrimEnd('/') + path) : new Uri(reviewedCore.Endpoint, path);
            using var request = new HttpRequestMessage(HttpMethod.Post, target) { Content = JsonContent.Create(body) };
            request.Headers.Add("X-PaRuX-Token", reviewedCore?.OwnerToken ?? server!.Token);
            using HttpResponseMessage response = await (reviewedClient ?? Http).SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            CandidateRecommendationTransitionResponse? typed = null;
            try
            {
                using var bodyBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bodyBudget.CancelAfter(TimeSpan.FromSeconds(5));
                await response.Content.LoadIntoBufferAsync(8 * 1024, bodyBudget.Token).ConfigureAwait(false);
                typed = await response.Content.ReadFromJsonAsync<CandidateRecommendationTransitionResponse>(
                    RecommendationWireJson, bodyBudget.Token).ConfigureAwait(false);
            }
            catch (System.Text.Json.JsonException) { }
            if (!RecommendationTransitionNotice.MatchesHttpOutcome((int)response.StatusCode, typed))
                throw new LocalAiException("PaRuX Core returned an unexpected recommendation response (" + (int)response.StatusCode + ").");
            // A response from a retired review does not reconcile the current UI.
            // The caller records uncertainty and does not retry the POST.
            if (reviewedCore is not null) RequireReviewedRecommendationCore(reviewedCore, ct);
            return typed!;
        }

        private static HttpClient CreateRecommendationPeerClient(WorkflowQueueIdentity reviewedCore, TimeSpan timeout,
            int maximumResponseBytes = 16 * 1024)
        {
            var peer = new PaRuX.Server.ExpectedPeerIdentity(reviewedCore.ProcessId,
                reviewedCore.ProcessStartUtcTicks, reviewedCore.ImagePath);
            return new HttpClient(PaRuX.Server.AttestedLoopbackHttp.CreateHandler(
                endpoint => endpoint.Port == reviewedCore.Endpoint.Port ? new[] { peer } : Array.Empty<PaRuX.Server.ExpectedPeerIdentity>(),
                allowUnattestedWhenPlatformUnsupported: false)) { Timeout = timeout, MaxResponseContentBufferSize = maximumResponseBytes };
        }

        public async Task<CandidateEvaluationJobStatus?> GetCandidateEvaluationJobAsync(
            string jobId, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/evaluation-jobs/" + Uri.EscapeDataString(jobId));
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }
            CandidateEvaluationJobStatus? value = await response.Content
                .ReadFromJsonAsync<CandidateEvaluationJobStatus>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty evaluation-job response.");
            return value;
        }

        public async Task<CandidateEvaluationJobStatus?> CancelCandidateEvaluationJobAsync(
            string jobId, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/evaluation-jobs/" + Uri.EscapeDataString(jobId) + "/cancel");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }
            CandidateEvaluationJobStatus? value = await response.Content
                .ReadFromJsonAsync<CandidateEvaluationJobStatus>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty cancellation response.");
            return value;
        }

        /// <summary>The same picks, ranked against this machine's GPU and memory, with a sentence
        /// per model explaining the verdict. This is what first-run shows instead of a search box.</summary>
        public Task<FirstModelAdvice> GetAdviceForThisPcAsync(CancellationToken ct) =>
            SendAsync<FirstModelAdvice>(HttpMethod.Get, "/api/v1/models/recommended/for-this-pc", null, ct);

        /// <summary>Automatically assigns all system roles (standard, coding, reasoning, fast, etc.)
        /// using locally available models matching machine capabilities and memory.</summary>
        public Task<RoleAutoAssignResponse> AutoAssignRolesAsync(CancellationToken ct = default) =>
            SendAsync<RoleAutoAssignResponse>(HttpMethod.Post, "/api/v1/models/roles/auto-assign", null, ct);

        /// <summary>Current Image/Video/Edit diffusion checkpoint assignments.</summary>
        public Task<List<MediaCheckpointStatus>> ListMediaCheckpointsAsync(CancellationToken ct) =>
            SendAsync<List<MediaCheckpointStatus>>(HttpMethod.Get, "/api/v1/media/checkpoints", null, ct);

        /// <summary>Only same-family media checkpoints verified compatible with PaRuX's existing
        /// ComfyUI workflow text-encoder/VAE pairing are exposed here.</summary>
        public Task<List<RecommendedCheckpoint>> GetRecommendedMediaCheckpointsAsync(CancellationToken ct) =>
            SendAsync<List<RecommendedCheckpoint>>(HttpMethod.Get, "/api/v1/media/checkpoints/recommended", null, ct);

        /// <summary>Moves one already-downloaded compatible checkpoint into ComfyUI's managed
        /// diffusion_models folder and assigns it to Image/Video/Edit. Core performs all path and
        /// type validation; the client never sends a filesystem path.</summary>
        public Task<MediaCheckpointStatus> ActivateMediaCheckpointAsync(
            RecommendedCheckpoint checkpoint, CancellationToken ct) =>
            SendAsync<MediaCheckpointStatus>(HttpMethod.Post, "/api/v1/media/checkpoints/activate",
                new ActivateCheckpointRequest { Type = checkpoint.Type, FileName = checkpoint.FileName }, ct);

        public async Task<List<ModelDownloadStatus>> ListDownloadsAsync(CancellationToken ct)
        {
            List<ModelDownloadStatus> jobs = await SendAsync<List<ModelDownloadStatus>>(
                HttpMethod.Get, "/api/v1/models/downloads", null, ct).ConfigureAwait(false);
            jobs.AddRange(ModelDownloadResumeCatalog.Current.ListResumable(jobs));
            return jobs.OrderByDescending(j => j.CreatedUtc).ToList();
        }

        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModelDownloadStatus, WorkflowQueueIdentity>
            _reviewedDownloadPeers = new();

        internal async Task<List<ModelDownloadStatus>> ListModelHubDownloadsAsync(CancellationToken ct)
        {
            await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            if (PaRuXServerController.TryReadReviewedCoreIdentity() is { } peer)
            {
                try
                {
                    var jobs = await SendManualGgufAsync<List<ModelDownloadStatus>>(peer, HttpMethod.Get,
                        "/api/v1/models/downloads", null, ct, maximumResponseBytes: 4 * 1024 * 1024).ConfigureAwait(false);
                    foreach (ModelDownloadStatus job in jobs)
                        if (LandedSplitVerificationRequest.Observe(job) is not null) _reviewedDownloadPeers.Add(job, peer);
                    jobs.AddRange(ModelDownloadResumeCatalog.Current.ListResumable(jobs));
                    return jobs.OrderByDescending(j => j.CreatedUtc).ToList();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                { /* Ordinary browsing may continue, but no unattested row gains verify-only authority. */ }
            }
            return await ListDownloadsAsync(ct).ConfigureAwait(false);
        }

        internal WorkflowQueueIdentity? ReadLandedVerificationPeer(ModelDownloadStatus job) =>
            _reviewedDownloadPeers.TryGetValue(job, out var peer) &&
            PaRuXServerController.TryReadReviewedCoreIdentity() == peer ? peer : null;

        internal async Task<LandedSplitVerificationAccepted> RequestLandedVerificationAsync(ModelDownloadStatus displayed,
            LandedSplitVerificationRequest intent, WorkflowQueueIdentity peer, CancellationToken ct)
        {
            if (ReadLandedVerificationPeer(displayed) != peer || LandedSplitVerificationRequest.Observe(displayed) != intent)
                throw new LocalAiException("The exact paused verification review changed.");
            RequireReviewedRecommendationCore(peer, ct);
            const int maximumReplyBytes = 2048;
            using HttpClient client = CreateRecommendationPeerClient(peer, TimeSpan.FromSeconds(10), maximumReplyBytes);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(peer.Endpoint, LandedSplitVerificationRequest.Route))
            { Content = JsonContent.Create(intent) };
            request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.Headers.CacheControl is not { NoStore: true })
                throw new LocalAiException("Core did not confirm the paused verification review.");
            var reply = await CandidateManualChatReview.ReadWholeReviewedReplyAsync<LandedSplitVerificationAccepted>(
                response, maximumReplyBytes, "Core did not confirm the local verification admission.", ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(peer, ct);
            return reply.Confirms(intent) ? reply
                : throw new LocalAiException("Core did not confirm the exact paused verification review.");
        }

        public Task<ModelDownloadTransferSettings> GetTransferSettingsAsync(CancellationToken ct) =>
            SendAsync<ModelDownloadTransferSettings>(HttpMethod.Get, "/api/v1/models/download-settings", null, ct);

        public Task SaveTransferSettingsAsync(ModelDownloadTransferSettings settings, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Put, "/api/v1/models/download-settings", settings, ct);

        public Task<ModelDownloadCredentialStatus> GetHubCredentialStatusAsync(CancellationToken ct) =>
            SendAsync<ModelDownloadCredentialStatus>(HttpMethod.Get, "/api/v1/models/download-credentials", null, ct);

        public Task SaveHubCredentialAsync(string? token, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Put, "/api/v1/models/download-credentials",
                new ModelDownloadCredentialUpdate { Token = token }, ct);

        public Task ClearHubCredentialAsync(CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete, "/api/v1/models/download-credentials", null, ct);

        public Task<List<ManagedModelInfo>> ListManagedModelsAsync(CancellationToken ct) =>
            SendAsync<List<ManagedModelInfo>>(HttpMethod.Get, "/api/v1/models/library", null, ct);

        internal static async Task<ManagedSplitUpdateReview> ReadManagedSplitUpdateAsync(
            WorkflowQueueIdentity reviewedCore, ManagedSplitUpdateReviewRequest review, CancellationToken ct)
        {
            RequireReviewedRecommendationCore(reviewedCore, ct);
            const int maximumReplyBytes = 8 * 1024;
            using HttpClient client = CreateRecommendationPeerClient(reviewedCore, TimeSpan.FromMinutes(4.5), maximumReplyBytes);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(reviewedCore.Endpoint, "/api/v1/updates/models/review-split"))
            {
                Content = JsonContent.Create(review)
            };
            request.Headers.Add("X-PaRuX-Token", reviewedCore.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.Headers.CacheControl is not { NoStore: true })
                throw new LocalAiException("Core did not confirm a current whole-set review.");
            var reply = await CandidateManualChatReview.ReadWholeReviewedReplyAsync<ManagedSplitUpdateReview>(
                response, maximumReplyBytes, "Core did not return a whole set comparison.", ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(reviewedCore, ct);
            return ReviewedSplitUpdatePolicy.Matches(review, reply) ? reply
                : throw new LocalAiException("Core did not confirm the exact reviewed split model.");
        }

        internal static async Task<ManagedSplitLocalReview> ReadManagedSplitLocalAsync(
            WorkflowQueueIdentity reviewedCore, ManagedSplitUpdateReviewRequest review, CancellationToken ct)
        {
            RequireReviewedRecommendationCore(reviewedCore, ct);
            const int maximumReplyBytes = 8 * 1024;
            using HttpClient client = CreateRecommendationPeerClient(reviewedCore, TimeSpan.FromSeconds(45), maximumReplyBytes);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(reviewedCore.Endpoint, "/api/v1/updates/models/review-split-local"))
            {
                Content = JsonContent.Create(review)
            };
            request.Headers.Add("X-PaRuX-Token", reviewedCore.OwnerToken);
            DateTimeOffset requested = DateTimeOffset.UtcNow;
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.Headers.CacheControl is not { NoStore: true })
                throw new LocalAiException("Core did not confirm a current local split-set review.");
            var reply = await CandidateManualChatReview.ReadWholeReviewedReplyAsync<ManagedSplitLocalReview>(
                response, maximumReplyBytes, "Core did not return a local split-set review.", ct).ConfigureAwait(false);
            RequireReviewedRecommendationCore(reviewedCore, ct);
            return ReviewedSplitUpdatePolicy.Matches(review, reply, requested, DateTimeOffset.UtcNow) ? reply
                : throw new LocalAiException("Core did not confirm the exact reviewed local split set.");
        }

        // Explicit Chat picker refresh observes the already-running local
        // inventory only. Never start Core or retry on a replacement process.
        internal async Task<List<ManagedModelInfo>> ReadReviewedManagedModelsAsync(
            WorkflowQueueIdentity peer, CancellationToken ct, bool includeSplitUpdateReview = false)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The local inventory Core changed.");
            List<ManagedModelInfo> models = await MediaCheckpointsClient.SendReviewedAsync<List<ManagedModelInfo>>(
                peer, includeSplitUpdateReview
                    ? "/api/v1/models/library?includeSplitUpdateReview=true&includeIncompleteSplitUpdateReview=true"
                    : "/api/v1/models/library",
                null, ct, method: HttpMethod.Get, maximumResponseBytes: 4 * 1024 * 1024, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The local inventory Core changed.");
            return models;
        }

        public Task<List<ExternalModelCandidate>> ListExternalModelsAsync(CancellationToken ct) =>
            SendAsync<List<ExternalModelCandidate>>(HttpMethod.Get, "/api/v1/models/library/external", null, ct);

        /// <summary>Split sets in the managed library that are still missing parts. They are not models: each one
        /// carries the parts it lacks and cannot be loaded.</summary>
        public Task<List<ManagedModelInfo>> ListIncompleteSplitSetsAsync(CancellationToken ct) =>
            SendAsync<List<ManagedModelInfo>>(HttpMethod.Get, "/api/v1/models/library/split-sets", null, ct);

        /// <summary>Guarded delete: a 409 means PaRuX refused (assigned / loaded / linked / user-managed) and the outcome says why.
        /// TextRolesToReset lists the text roles to switch to Automatic first (empty when the refusal is not about a role).</summary>
        public async Task<ManagedModelDeleteOutcome> DeleteManagedModelCheckedAsync(string fileName, CancellationToken ct)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Delete,
                server.Endpoint.TrimEnd('/') + "/api/v1/models/library/" + Uri.EscapeDataString(fileName));
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return new ManagedModelDeleteOutcome(true, string.Empty, Array.Empty<string>(), false);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string message = body;
            var roles = new List<string>();
            bool otherBlockers = false;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err)) message = err.GetString() ?? body;
                if (doc.RootElement.TryGetProperty("blockers", out var blockers))
                    foreach (var b in blockers.EnumerateArray())
                    {
                        string kind = b.TryGetProperty("kind", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                        if (kind == "assigned-role" && b.TryGetProperty("role", out var r) && r.GetString() is { } role) roles.Add(role);
                        else otherBlockers = true;
                    }
            }
            catch (System.Text.Json.JsonException) { }
            if (response.StatusCode != System.Net.HttpStatusCode.Conflict)
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + body);
            return new ManagedModelDeleteOutcome(false, message, roles, otherBlockers);
        }

        public Task DeleteManagedModelAsync(string fileName, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete, "/api/v1/models/library/" + Uri.EscapeDataString(fileName), null, ct);

        public Task<ManagedModelInfo> ImportManagedModelAsync(ImportManagedModelRequest request, CancellationToken ct) =>
            SendAsync<ManagedModelInfo>(HttpMethod.Post, "/api/v1/models/library/import", request, ct);

        public Task<ManagedModelInfo> ImportExternalModelAsync(ExternalModelImportRequest request, CancellationToken ct) =>
            SendAsync<ManagedModelInfo>(HttpMethod.Post, "/api/v1/models/library/import-external", request, ct);

        internal Task<ManagedModelAliasReceipt> SetReviewedAliasAsync(
            ManagedModelAliasReview review, WorkflowQueueIdentity peer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The reviewed model-library Core changed.");
            return MediaCheckpointsClient.SendReviewedAsync<ManagedModelAliasReceipt>(peer,
                "/api/v1/models/library/reviewed-alias", review, ct, maximumResponseBytes: 4096, timeout: TimeSpan.FromSeconds(5));
        }

        public Task<ManagedModelInfo> SetAliasAsync(string fileName, string alias, CancellationToken ct) =>
            SendAsync<ManagedModelInfo>(HttpMethod.Post, "/api/v1/models/library/" + Uri.EscapeDataString(fileName) + "/alias",
                new SetManagedModelAliasRequest { Alias = alias }, ct);

        // A missing route means this Core cannot verify the selected publisher file. Never
        // fall back to the legacy URL endpoint or its client-side synthetic resume catalog.
        public Task<ModelDownloadStatus> StartOfficialGgufDownloadAsync(ModelDownloadRequest request, CancellationToken ct) =>
            SendAsync<ModelDownloadStatus>(HttpMethod.Post, "/api/v1/models/downloads/verified-gguf", request, ct,
                verifiedGgufReview: true);

        internal sealed class VerifiedGgufInternetUnavailableException()
            : LocalAiException(UiText.Pick(
                "Internet is off or changed. Enable Internet in PaRuX and review this file again.",
                "Internet è disattivato o l’autorizzazione è cambiata. Attiva Internet in PaRuX e riesamina il file."));

        internal static bool IsVerifiedGgufInternetUnavailable(int status, string body)
        {
            if (status != 409 || body.Length is 0 or > 2048) return false;
            try
            {
                using var doc = JsonDocument.Parse(body, new JsonDocumentOptions
                { MaxDepth = 4, AllowDuplicateProperties = false });
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("code", out JsonElement code)
                    && code.ValueKind == JsonValueKind.String
                    && code.GetString() == "official_gguf_internet_unavailable";
            }
            catch (JsonException) { return false; }
        }

        public async Task<ModelDownloadStatus> StartDownloadAsync(ModelDownloadRequest request, CancellationToken ct)
        {
            if (ModelDownloadResumeCatalog.IsSyntheticId(request.ResumeFromDownloadId))
            {
                if (!ModelDownloadResumeCatalog.Current.TryResolve(request.ResumeFromDownloadId!, out ModelDownloadRequest resumed))
                    throw new LocalAiException("The persisted partial download is no longer available to resume.");
                request = resumed;
            }
            else if (string.IsNullOrWhiteSpace(request.ResumeFromDownloadId))
            {
                // Write before contacting the Core: even a process/Core crash after the first byte
                // must leave enough stable source identity to resume those bytes later.
                ModelDownloadResumeCatalog.Current.Remember(request);
            }

            return await SendAsync<ModelDownloadStatus>(
                HttpMethod.Post, "/api/v1/models/downloads", request, ct).ConfigureAwait(false);
        }

        internal async Task<ModelDownloadStatus> StartReviewedCandidateDownloadAsync(
            string key, ModelDownloadLicenseEvidence licence, CandidateUtilityReviewedPublisherPin pin,
            WorkflowQueueIdentity reviewedCore, CancellationToken ct)
        {
            if (!pin.IsValid()) throw new ArgumentException("An exact publisher pin is required.", nameof(pin));
            RequireReviewedRecommendationCore(reviewedCore, ct);
            var receipt = await MediaCheckpointsClient.SendReviewedAsync<ModelDownloadStatus>(reviewedCore,
                "/api/v1/models/discovery/" + Uri.EscapeDataString(key) + "/downloads",
                new StartCandidateDownloadRequest { LicenseEvidence = licence, ReviewedPublisherPin = pin },
                ct, maximumResponseBytes: 16 * 1024, timeout: TimeSpan.FromSeconds(30),
                readResponse: ReviewedCandidateCardTransfer.ReadReplyAsync).ConfigureAwait(false);
            RequireReviewedRecommendationCore(reviewedCore, ct);
            return receipt;
        }

        internal Task<List<ModelDownloadStatus>> StartReviewedOnboardingPlanAsync(WorkflowQueueIdentity peer,
            ModelDownloadPlanRequest request, CancellationToken ct) =>
            SendManualGgufAsync<List<ModelDownloadStatus>>(peer, HttpMethod.Post, request.ExpectedPublisherFiles != null
                ? "/api/v1/models/download-plan/start-publisher-pinned"
                : "/api/v1/models/download-plan/start-verified", request, ct);

        internal Task<FirstModelAdvice> ReadReviewedOnboardingAdviceAsync(WorkflowQueueIdentity peer, CancellationToken ct) =>
            SendManualGgufAsync<FirstModelAdvice>(peer, HttpMethod.Get, "/api/v1/models/recommended/for-this-pc",
                null, ct, maximumResponseBytes: 8 * 1024 * 1024);

        internal Task<List<ModelDownloadStatus>> ReadReviewedOnboardingDownloadsAsync(WorkflowQueueIdentity peer,
            CancellationToken ct) =>
            SendManualGgufAsync<List<ModelDownloadStatus>>(peer, HttpMethod.Get, "/api/v1/models/downloads", null, ct);

        internal Task<ChatRoutingPreferenceDto> ReadReviewedOnboardingChatPreferenceAsync(WorkflowQueueIdentity peer,
            CancellationToken ct) =>
            SendManualGgufAsync<ChatRoutingPreferenceDto>(peer, HttpMethod.Get, "/api/v1/chat/model-routing", null, ct);

        internal Task<RoleAutoAssignResponse> AssignReviewedOnboardingRolesAsync(WorkflowQueueIdentity peer,
            CancellationToken ct) =>
            SendManualGgufAsync<RoleAutoAssignResponse>(peer, HttpMethod.Post, "/api/v1/models/roles/auto-assign", null, ct);

        internal async Task RequestReviewedOnboardingStopAsync(WorkflowQueueIdentity peer, string id, CancellationToken ct)
        {
            if (!Guid.TryParseExact(id, "N", out Guid value) || value == Guid.Empty || id != value.ToString("N"))
                throw new ArgumentException("Expected an exact Core download identifier.", nameof(id));
            RequireReviewedRecommendationCore(peer, ct);
            using HttpClient client = CreateRecommendationPeerClient(peer, TimeSpan.FromSeconds(4), 16 * 1024);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(peer.Endpoint, "/api/v1/models/downloads/" + Uri.EscapeDataString(id) + "/cancel"));
            request.Headers.Add("X-PaRuX-Token", peer.OwnerToken);
            using HttpResponseMessage response = await client.SendAsync(request, ct).ConfigureAwait(false);
            // Acceptance is not terminal evidence; only a subsequent same-Core observation can settle this ID.
            RequireReviewedRecommendationCore(peer, ct);
        }

        public Task CancelDownloadAsync(string id, CancellationToken ct)
        {
            // Synthetic rows represent a transfer that already ended with the previous Core
            // process; there is no live server job to cancel. Model Hub only presents Resume for
            // these rows, but keeping this guard makes the client contract robust to future UI use.
            if (ModelDownloadResumeCatalog.IsSyntheticId(id)) return Task.CompletedTask;
            return SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/downloads/" + Uri.EscapeDataString(id) + "/cancel", null, ct);
        }

        public Task PauseDownloadAsync(string id, CancellationToken ct)
        {
            if (ModelDownloadResumeCatalog.IsSyntheticId(id)) return Task.CompletedTask;
            return SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/downloads/" + Uri.EscapeDataString(id) + "/pause", null, ct);
        }

        /// <summary>
        /// Pause/Resume alone left no way to actually discard a paused or failed download - a real
        /// gap behind the "can't even cancel a download" report, since the job (and its .partial
        /// bytes) would otherwise sit there forever with only Resume offered. Synthetic rows (a
        /// resumable transfer persisted across a Core restart, see ModelDownloadResumeCatalog) have
        /// no live server job to delete; Model Hub only offers Remove for real, live job rows, so
        /// this mirrors CancelDownloadAsync's guard for contract robustness rather than a case it
        /// expects to hit today.
        /// </summary>
        public Task RemoveDownloadAsync(string id, CancellationToken ct)
        {
            if (ModelDownloadResumeCatalog.IsSyntheticId(id)) return Task.CompletedTask;
            return SendNoContentAsync(HttpMethod.Delete,
                "/api/v1/models/downloads/" + Uri.EscapeDataString(id), null, ct);
        }

        public Task<List<ModelBenchmarkSummary>> ListBenchmarkModelsAsync(CancellationToken ct) =>
            SendAsync<List<ModelBenchmarkSummary>>(HttpMethod.Get, "/api/v1/models/benchmarks/models", null, ct);

        public Task<ModelBenchmarkRun> StartBenchmarkAsync(ModelBenchmarkRequest request, CancellationToken ct) =>
            SendAsync<ModelBenchmarkRun>(HttpMethod.Post, "/api/v1/models/benchmarks", request, ct);

        public Task<ModelBenchmarkRun> GetBenchmarkAsync(string id, CancellationToken ct) =>
            SendAsync<ModelBenchmarkRun>(HttpMethod.Get,
                "/api/v1/models/benchmarks/" + Uri.EscapeDataString(id), null, ct);

        public Task CancelBenchmarkAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Post,
                "/api/v1/models/benchmarks/" + Uri.EscapeDataString(id) + "/cancel", null, ct);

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
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }
        }

        private static async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct,
            bool verifiedGgufReview = false)
        {
            ServerBootstrap server = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, server.Endpoint.TrimEnd('/') + path);
            request.Headers.Add("X-PaRuX-Token", server.Token);
            if (body != null) request.Content = JsonContent.Create(body);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (verifiedGgufReview && IsVerifiedGgufInternetUnavailable((int)response.StatusCode, detail))
                    throw new VerifiedGgufInternetUnavailableException();
                throw new LocalAiException("Model Hub request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            if (value == null) throw new LocalAiException("PaRuX Core returned an empty Model Hub response.");
            return value;
        }
    }
}
