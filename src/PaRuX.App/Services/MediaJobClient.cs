using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed class MediaJobClient
    {
        private static readonly HttpClient Http = PaRuXServerController.CreateControlPlaneClient(Timeout.InfiniteTimeSpan);
        public static MediaJobClient Current { get; } = new MediaJobClient();
        private MediaJobClient() { }

        public Task<MediaAsset> RunAsync(MediaJobRequest request, IProgress<MediaJobStatus> progress, CancellationToken ct)
            => RunAsync(request, progress, ct, null);

        /// <summary>Re-attaches to a job that already exists on the server (for example after an app restart) and polls it to its end.</summary>
        public async Task<MediaAsset> AttachAsync(string jobId, IProgress<MediaJobStatus> progress, CancellationToken ct,
            string? expectedType = null) =>
            (await RunCoreAsync(null, progress, ct, null, jobId, expectedType).ConfigureAwait(false)).Asset;

        internal Task<(MediaAsset Asset, MediaJobProvenance? Provenance)> RunWithReceiptAsync(
            MediaJobRequest request, IProgress<MediaJobStatus> progress, CancellationToken ct,
            Action<CreateVideoJobReview>? acceptedVideo = null, Action? verifyBeforeCreate = null) =>
            RunCoreAsync(request, progress, ct, null, null,
                verifyBeforeCreate: verifyBeforeCreate, acceptedVideo: acceptedVideo);

        internal static async Task<CreateVideoJobReview.StatusResponse?> ReadReviewedVideoJobAsync(
            WorkflowQueueIdentity core, string id, CancellationToken ct)
        {
            if (!MediaJobReceiptPolicy.IsJobId(id)) return null;
            return await MediaCheckpointsClient.SendReviewedAsync<CreateVideoJobReview.StatusResponse>(core,
                "/api/v2/mobile/media-jobs/" + id, null, ct, method: HttpMethod.Get,
                maximumResponseBytes: 32 * 1024, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        internal static async Task<bool> StopReviewedVideoJobAsync(WorkflowQueueIdentity core, string id, CancellationToken ct)
        {
            if (!MediaJobReceiptPolicy.IsJobId(id) || ct.IsCancellationRequested
                || PaRuXServerController.TryReadReviewedCoreIdentity() != core) return false;
            return await MediaCheckpointsClient.SendReviewedStatusAsync(core, "/api/v1/jobs/" + id + "/cancel",
                ct, timeout: TimeSpan.FromSeconds(2)).ConfigureAwait(false) == System.Net.HttpStatusCode.Accepted;
        }

        /// <summary>Asks the server about one job. Job is null when the server answered 404; Reachable is false when it could not be asked.</summary>
        public async Task<(MediaJobStatus? Job, bool Reachable)> TryGetStatusAsync(string jobId, CancellationToken ct)
        {
            if (!MediaJobReceiptPolicy.IsJobId(jobId)) return (null, false);
            try
            {
                ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
                using var poll = new HttpRequestMessage(HttpMethod.Get, server.Endpoint.TrimEnd('/') + "/api/v1/jobs/" + Uri.EscapeDataString(jobId));
                poll.Headers.Add("X-PaRuX-Token", server.Token);
                using HttpResponseMessage response = await Http.SendAsync(poll, ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (null, true);
                if (!response.IsSuccessStatusCode) return (null, false);
                MediaJobStatus? status = await response.Content.ReadFromJsonAsync<MediaJobStatus>(cancellationToken: ct).ConfigureAwait(false);
                return !MediaJobReceiptPolicy.Matches(status, jobId, null) ? (null, false) : (status, true);
            }
            catch (OperationCanceledException) { throw; }
            catch { return (null, false); }
        }

        public async Task<MediaAsset> RunAsync(MediaJobRequest? request, IProgress<MediaJobStatus> progress, CancellationToken ct,
            Action<string>? onJobCreated, string? existingJobId = null, Action? verifyBeforeCreate = null) =>
            (await RunCoreAsync(request, progress, ct, onJobCreated, existingJobId, verifyBeforeCreate: verifyBeforeCreate).ConfigureAwait(false)).Asset;

        private async Task<(MediaAsset Asset, MediaJobProvenance? Provenance)> RunCoreAsync(
            MediaJobRequest? request, IProgress<MediaJobStatus> progress, CancellationToken ct,
            Action<string>? onJobCreated, string? existingJobId, string? expectedType = null,
            Action? verifyBeforeCreate = null, Action<CreateVideoJobReview>? acceptedVideo = null)
        {
            if (existingJobId is not null && !MediaJobReceiptPolicy.IsJobId(existingJobId))
                throw new LocalAiException("The saved media job identifier is unreadable.");
            expectedType ??= request?.Type.Trim().ToLowerInvariant();
            ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
            string root = server.Endpoint.TrimEnd('/');
            string? jobId = existingJobId;
            try
            {
                if (jobId == null)
                {
                    using var create = new HttpRequestMessage(HttpMethod.Post, root + "/api/v1/jobs");
                    create.Headers.Add("X-PaRuX-Token", server.Token);
                    create.Content = JsonContent.Create(request);
                    verifyBeforeCreate?.Invoke();
                    var reviewedCore = expectedType == "video" && acceptedVideo is not null
                        ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
                    ct.ThrowIfCancellationRequested();
                    using HttpResponseMessage accepted = await Http.SendAsync(create, ct).ConfigureAwait(false);
                    MediaJobStatus? created = await accepted.Content.ReadFromJsonAsync<MediaJobStatus>(cancellationToken: ct).ConfigureAwait(false);
                    if (accepted.StatusCode == System.Net.HttpStatusCode.BadRequest
                        && MediaNegativePromptInput.IsGraphRefusal(request, created?.Error))
                        throw new LocalAiException(MediaNegativePromptInput.UnsupportedGraphMessage);
                    if (!accepted.IsSuccessStatusCode || created == null) throw new LocalAiException("The media job could not be created.");
                    if (!MediaJobReceiptPolicy.Matches(created, created.Id, expectedType))
                        throw new LocalAiException("Core returned an unconfirmed media job receipt.");
                    jobId = created.Id;
                    if (reviewedCore is not null && CreateVideoJobReview.Capture(server, reviewedCore,
                            PaRuXServerController.TryReadReviewedCoreIdentity(), created) is { } reviewed)
                        acceptedVideo?.Invoke(reviewed);
                }
                onJobCreated?.Invoke(jobId);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    using var poll = new HttpRequestMessage(HttpMethod.Get, root + "/api/v1/jobs/" + jobId);
                    poll.Headers.Add("X-PaRuX-Token", server.Token);
                    using HttpResponseMessage response = await Http.SendAsync(poll, ct).ConfigureAwait(false);
                    MediaJobStatus? status = await response.Content.ReadFromJsonAsync<MediaJobStatus>(cancellationToken: ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode || status == null) throw new LocalAiException("The media job disappeared.");
                    if (!MediaJobReceiptPolicy.Matches(status, jobId, expectedType))
                        throw new LocalAiException("Core returned a status for a different media job.");
                    expectedType ??= status.Type;
                    if (status.Status == "completed")
                    {
                        MediaAsset asset = status.Asset ?? throw new LocalAiException("The media job returned no file.");
                        progress?.Report(status);
                        return (asset, status.Provenance);
                    }
                    progress?.Report(status);
                    if (status.Status == "failed")
                    {
                        if (status.ErrorDetail != null) throw new MediaDependencyJobException(status.ErrorDetail);
                        throw new LocalAiException(status.Error ?? "Media generation failed.");
                    }
                    if (status.Status == "cancelled") throw new OperationCanceledException(ct);
                    // 400ms rather than 1s: a fast generation can finish its whole sampling pass in
                    // just a few seconds, and a 1s poll only samples that a handful of times -
                    // real, moving server-side progress (see ComfyWorkflowRunner's websocket
                    // listener) still looked like it jumped in big steps just from being polled too
                    // coarsely. Still cheap: this is a local HTTP round trip against 127.0.0.1.
                    await Task.Delay(400, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (!string.IsNullOrWhiteSpace(jobId))
                    await MediaJobCancellation.RequestCancellationAsync(Http, root, server.Token, jobId,
                        boundedCreateVideo: expectedType == "video" && acceptedVideo is not null).ConfigureAwait(false);
                throw;
            }
        }

        public async Task<MediaCompanionPlan> GetCompanionPlanAsync(string type, CancellationToken ct)
        {
            ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
            string root = server.Endpoint.TrimEnd('/');
            using var request = new HttpRequestMessage(HttpMethod.Get,
                root + "/api/v1/media/companions?type=" + Uri.EscapeDataString(type));
            request.Headers.Add("X-PaRuX-Token", server.Token);
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            MediaCompanionPlan? plan = await response.Content.ReadFromJsonAsync<MediaCompanionPlan>(cancellationToken: ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || plan == null)
                throw new LocalAiException("The media companion plan could not be loaded (HTTP " + (int)response.StatusCode + ").");
            return plan;
        }

        public async Task<MediaCompanionFetchResult> FetchCompanionsAsync(MediaCompanionPlan plan, CancellationToken ct)
        {
            ServerBootstrap server = PaRuXServerController.Current.GetCurrentBootstrap();
            string root = server.Endpoint.TrimEnd('/');
            using var request = new HttpRequestMessage(HttpMethod.Post, root + "/api/v1/media/companions/fetch");
            request.Headers.Add("X-PaRuX-Token", server.Token);
            request.Content = JsonContent.Create(MediaCompanionRemediationText.CreateFetchRequest(plan));
            using HttpResponseMessage response = await Http.SendAsync(request, ct).ConfigureAwait(false);
            MediaCompanionFetchResult? result = await response.Content.ReadFromJsonAsync<MediaCompanionFetchResult>(cancellationToken: ct).ConfigureAwait(false);
            if (result == null || (!response.IsSuccessStatusCode && result.Ok))
                throw new LocalAiException("The media companion fetch returned an unreadable or inconsistent response.");
            return result;
        }
    }
}
