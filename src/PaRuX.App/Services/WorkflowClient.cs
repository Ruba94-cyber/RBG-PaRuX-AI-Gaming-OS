using System;
using System.Linq;
using System.Globalization;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>Desktop client for the server-owned Workflow Builder. Templates create the same
    /// real AgentTask graph as the Core; this client is intentionally thin and keeps server-side
    /// validation authoritative.</summary>
    public sealed class WorkflowClient
    {
        public static WorkflowClient Current { get; } = new WorkflowClient();
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(TimeSpan.FromMinutes(2));
        private WorkflowClient() { }

        public Task<List<WorkflowDto>> ListAsync(CancellationToken ct) =>
            SendAsync<List<WorkflowDto>>(HttpMethod.Get, "/api/v1/workflows", null, ct);

        public Task<WorkflowDto> CreateAsync(CreateWorkflowRequest request, CancellationToken ct) =>
            SendAsync<WorkflowDto>(HttpMethod.Post, "/api/v1/workflows", request, ct);

        private const string AuthoringRoute = "/api/v1/workflows";

        // Only an initial standalone History load may start Core. An existing
        // visit, an adopted history list or a pending Save never reattaches.
        internal async Task<WorkflowAuthoringSnapshot> ReadAuthoringHistoryAsync(
            WorkflowQueueIdentity? requiredPeer, bool allowInitialStart, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            WorkflowQueueIdentity? peer = requiredPeer ?? PaRuXServerController.TryReadReviewedCoreIdentity();
            if (peer is null && allowInitialStart)
            {
                ServerBootstrap started = await PaRuXServerController.Current.EnsureRunningAsync(null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                peer = PaRuXServerController.TryReadReviewedCoreIdentity();
                if (!WorkflowAuthoringSnapshot.MatchesBootstrap(peer, started))
                    throw new LocalAiException("The workflow history Core could not be verified.");
            }
            if (peer is null)
                throw new LocalAiException("The workflow history Core is unavailable.");
            List<WorkflowDto> rows = await SendReviewedScheduleAsync<List<WorkflowDto>>(
                peer, HttpMethod.Get, AuthoringRoute, null, ct, maximumResponseBytes: 16 * 1024 * 1024,
                timeout: TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            return new WorkflowAuthoringSnapshot(peer, rows);
        }

        internal Task<WorkflowDto> SaveAuthoringDraftAsync(WorkflowQueueIdentity peer, CreateWorkflowRequest request,
            CancellationToken ct) => SendReviewedScheduleAsync<WorkflowDto>(
                peer, HttpMethod.Post, AuthoringRoute, request, ct, timeout: TimeSpan.FromSeconds(30));

        public Task<WorkflowRunResult> RunAsync(string id, string? input, CancellationToken ct) =>
            SendAsync<WorkflowRunResult>(HttpMethod.Post,
                "/api/v1/workflows/" + Uri.EscapeDataString(id) + "/run",
                new RunWorkflowRequest { Input = input }, ct);

        public Task<GoalResearchDiscoveryResult> DiscoverGoalSourcesAsync(GoalResearchDiscoveryRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchDiscoveryResult>(HttpMethod.Post, "/api/v1/workflows/goal-research/discover", request, ct);

        public Task<GoalResearchPage> ReadGoalSourceAsync(GoalResearchPageRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchPage>(HttpMethod.Post, "/api/v1/workflows/goal-research/read", request, ct);

        public Task<GoalResearchBatchResult> CollectGoalSourcesAsync(GoalResearchBatchRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchBatchResult>(HttpMethod.Post, "/api/v1/workflows/goal-research/collect", request, ct);

        public Task<GoalResearchScopeApproval> SaveGoalResearchApprovalAsync(ApproveGoalResearchScopeRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchScopeApproval>(HttpMethod.Post, "/api/v1/workflows/goal-research/approvals", request, ct);

        public Task<GoalResearchScopeApproval> SaveGoalResearchDraftApprovalAsync(ApproveGoalResearchDraftRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchScopeApproval>(HttpMethod.Post, "/api/v1/workflows/goal-research/draft-approvals", request, ct);

        internal Task<GoalResearchScopeApproval> CreateGoalResearchDraftRevisionReviewedAsync(WorkflowQueueIdentity peer,
            ApproveGoalResearchDraftRequest request, CancellationToken ct) =>
            SendReviewedScheduleAsync<GoalResearchScopeApproval>(peer, HttpMethod.Post,
                "/api/v1/workflows/goal-research/draft-revisions", request, ct);

        private const string GoalSchedules = "/api/v1/workflows/goal-research/schedules";

        private const string GoalProposals = "/api/v1/workflows/goal-research/proposals";

        public Task<List<GoalResearchProposalReview>> ListGoalResearchProposalsAsync(CancellationToken ct) =>
            SendAsync<List<GoalResearchProposalReview>>(HttpMethod.Get, GoalProposals, null, ct);

        public Task<GoalResearchProposalDecision> ReviewGoalResearchProposalAsync(string proposalId, bool approve, CancellationToken ct) =>
            SendAsync<GoalResearchProposalDecision>(HttpMethod.Post, GoalProposals + "/" + Uri.EscapeDataString(proposalId) + "/review",
                new ReviewGoalResearchProposalRequest(approve, ConfirmReview: true), ct);

        internal Task<List<GoalResearchScheduleOverview>> ListGoalResearchSchedulesReviewedAsync(
            WorkflowQueueIdentity peer, CancellationToken ct) =>
            SendReviewedScheduleAsync<List<GoalResearchScheduleOverview>>(peer, HttpMethod.Get, GoalSchedules, null, ct);

        public Task<GoalResearchScheduleDetails> GetGoalResearchScheduleAsync(string revision, CancellationToken ct) =>
            SendAsync<GoalResearchScheduleDetails>(HttpMethod.Get, GoalSchedules + "/" + Uri.EscapeDataString(revision), null, ct);

        internal Task<GoalResearchScheduleDetails> GetGoalResearchScheduleReviewedAsync(WorkflowQueueIdentity peer,
            string revision, CancellationToken ct) =>
            SendReviewedScheduleAsync<GoalResearchScheduleDetails>(peer, HttpMethod.Get,
                GoalSchedules + "/" + Uri.EscapeDataString(revision), null, ct);

        internal sealed record GoalResearchPolicyReview(GoalResearchScheduleDetails Details, long? PolicyRevision);

        internal Task<GoalResearchPolicyReview> GetGoalResearchPolicyReviewAsync(WorkflowQueueIdentity peer,
            string revision, CancellationToken ct) =>
            SendReviewedScheduleAsync<GoalResearchPolicyReview>(peer, HttpMethod.Get,
                GoalSchedules + "/" + Uri.EscapeDataString(revision), null, ct,
                readResponse: async (response, token) =>
                {
                    if (response.Headers.NonValidated.Contains("Content-Range") || response.Content.Headers.ContentEncoding.Count != 0)
                        throw new LocalAiException("The schedule policy review is unavailable.");
                    var details = await ReviewedAuditHttpBody.ReadAsync<GoalResearchScheduleDetails>(
                        response, 2 * 1024 * 1024, token).ConfigureAwait(false);
                    long? verified = null;
                    if (response.Headers.CacheControl?.NoStore == true
                        && response.Headers.TryGetValues(ReviewedGoalResearchScheduleChange.RevisionHeader, out var values))
                    {
                        string[] header = values.Take(2).ToArray();
                        if (header is [{ } text] && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
                            && value >= 0 && value.ToString(CultureInfo.InvariantCulture) == text)
                            verified = value;
                    }
                    return new(details, verified);
                });

        internal Task<ReviewedGoalResearchScheduleReceipt> SetGoalResearchScheduleReviewedAsync(WorkflowQueueIdentity peer,
            string revision, ReviewedGoalResearchScheduleChange request, CancellationToken ct) =>
            SendReviewedScheduleAsync<ReviewedGoalResearchScheduleReceipt>(peer, HttpMethod.Put,
                GoalSchedules + "/" + Uri.EscapeDataString(revision) + ReviewedGoalResearchScheduleChange.RouteSuffix,
                request, ct, maximumResponseBytes: ReviewedGoalResearchScheduleReceipt.MaximumResponseBytes,
                readResponse: async (response, token) =>
                {
                    if (response.Headers.CacheControl?.NoStore != true || response.Headers.NonValidated.Contains("Content-Range")
                        || response.Content.Headers.ContentEncoding.Count != 0)
                        throw new LocalAiException("The schedule policy outcome could not be confirmed.");
                    var result = await ReviewedAuditHttpBody.ReadAsync<ReviewedGoalResearchScheduleReceipt>(response,
                        ReviewedGoalResearchScheduleReceipt.MaximumResponseBytes, token).ConfigureAwait(false);
                    return result.Matches(revision, request) ? result
                        : throw new LocalAiException("The schedule policy outcome could not be confirmed.");
                });

        public Task<RemoteAccessStatus> GetPairedPhonesAsync(CancellationToken ct) =>
            SendAsync<RemoteAccessStatus>(HttpMethod.Get, "/api/v1/remote/status", null, ct);

        public Task<GoalResearchPhoneGrant> GetGoalResearchPhoneGrantAsync(string revision, CancellationToken ct) =>
            SendAsync<GoalResearchPhoneGrant>(HttpMethod.Get, GoalSchedules + "/" + Uri.EscapeDataString(revision) + "/phone", null, ct);

        internal Task<GoalResearchPhoneGrant> GetGoalResearchPhoneGrantReviewedAsync(WorkflowQueueIdentity peer,
            string revision, CancellationToken ct) =>
            SendReviewedScheduleAsync<GoalResearchPhoneGrant>(peer, HttpMethod.Get,
                GoalSchedules + "/" + Uri.EscapeDataString(revision) + "/phone", null, ct);

        public Task<GoalResearchPhoneGrant> SetGoalResearchPhoneGrantAsync(string revision, SetGoalResearchPhoneRequest request, CancellationToken ct) =>
            SendAsync<GoalResearchPhoneGrant>(HttpMethod.Put, GoalSchedules + "/" + Uri.EscapeDataString(revision) + "/phone", request, ct);

        internal Task<StopGoalResearchRunReceipt> StopGoalResearchRunReviewedAsync(WorkflowQueueIdentity peer,
            string revision, Guid runId, CancellationToken ct) =>
            SendReviewedScheduleAsync<StopGoalResearchRunReceipt>(peer, HttpMethod.Post,
                GoalSchedules + "/" + Uri.EscapeDataString(revision) + "/stop",
                new StopGoalResearchRunRequest(runId), ct, maximumResponseBytes: GoalResearchStopReceiptReader.MaximumResponseBytes,
                readResponse: (response, token) => GoalResearchStopReceiptReader.ReadAsync(response, runId, token));

        private static async Task<T> SendReviewedScheduleAsync<T>(WorkflowQueueIdentity peer, HttpMethod method,
            string route, object? body, CancellationToken ct,
            int maximumResponseBytes = 2 * 1024 * 1024, TimeSpan? timeout = null,
            Func<HttpResponseMessage, CancellationToken, Task<T>>? readResponse = null) where T : class
        {
            // A successor process cannot inherit a dialog's exact run review.
            // Avoid EnsureRunning and fail closed at the original local owner.
            ct.ThrowIfCancellationRequested();
            RequireReviewedSchedulePeer(peer);
            T response = await MediaCheckpointsClient.SendReviewedAsync<T>(peer, route, body, ct,
                method: method, maximumResponseBytes: maximumResponseBytes,
                timeout: timeout ?? TimeSpan.FromSeconds(15), readResponse: readResponse).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            RequireReviewedSchedulePeer(peer);
            return response;
        }

        private static void RequireReviewedSchedulePeer(WorkflowQueueIdentity peer)
        {
            if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                throw new LocalAiException("The reviewed Core is unavailable or changed.");
        }

        public Task DeleteAsync(string id, CancellationToken ct) =>
            SendNoContentAsync(HttpMethod.Delete,
                "/api/v1/workflows/" + Uri.EscapeDataString(id), null, ct);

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
                throw new LocalAiException("Workflow request failed (" + (int)response.StatusCode + "): " + detail);
            }
            T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct).ConfigureAwait(false);
            return value ?? throw new LocalAiException("PaRuX Core returned an empty Workflow response.");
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
                throw new LocalAiException("Workflow request failed (" + (int)response.StatusCode + "): " + detail);
            }
        }
    }
}
