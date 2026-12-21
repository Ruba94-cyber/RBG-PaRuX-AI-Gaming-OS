using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;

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
                verifyBeforeCreate: verifyBeforeCreate, acceptedVideo: acceptedVideo,
                createImageStop: request.Type is "image" or "img2img" or "edit" or "inpaint");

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

        private sealed record ReviewedImageVideoBody(string JobId, string MediaType, byte[] Bytes);
        private static readonly ConditionalWeakTable<MediaAsset, ReviewedImageVideoBody> ReviewedBodies = new();

        internal static byte[]? TakeReviewedImageVideoBody(MediaAsset asset, string exactJobId)
        {
            lock (ReviewedBodies)
            {
                if (!ReviewedBodies.TryGetValue(asset, out var body) || body.JobId != exactJobId
                    || body.MediaType != asset.MediaType || !string.IsNullOrEmpty(asset.Base64Data) || asset.FilePath is not null) return null;
                ReviewedBodies.Remove(asset);
                return body.Bytes;
            }
        }

        internal sealed class CreateImageStopUnconfirmedException(CancellationToken cancellationToken)
            : OperationCanceledException("Stopped waiting; the image job's terminal state is unconfirmed.", cancellationToken);

        internal sealed class ReviewedImageVideoStopUnconfirmedException(bool acknowledged) : LocalAiException(
            acknowledged ? "Core acknowledged the stop request; the video's terminal state is unconfirmed."
                : "Core did not confirm the stop request; the video may still be active.")
        {
            internal bool Acknowledged { get; } = acknowledged;
        }

        internal async Task<MediaAsset> RunRetainedImageVideoAsync(MediaJobRequest request, IProgress<MediaJobStatus> progress,
            WorkflowQueueIdentity peer, Action<string>? onJobCreated, Action verifyScope, Action postAttempted, Action<string> knownNegativeTerminal, CancellationToken ct)
        {
            if (request.Type != "video" || string.IsNullOrEmpty(request.SourceImageBase64))
                throw new LocalAiException("The saved image is unavailable for this retry.");
            void Require()
            {
                ct.ThrowIfCancellationRequested();
                verifyScope();
                if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)
                    throw new LocalAiException("The reviewed local Core changed. No different Core was used.");
            }

            var expected = new ExpectedPeerIdentity(peer.ProcessId, peer.ProcessStartUtcTicks, peer.ImagePath);
            using var client = new HttpClient(AttestedLoopbackHttp.CreateHandler(
                endpoint =>
                {
                    Require();
                    return endpoint.Port == peer.Endpoint.Port ? new[] { expected } : Array.Empty<ExpectedPeerIdentity>();
                }, allowUnattestedWhenPlatformUnsupported: false)) { Timeout = Timeout.InfiniteTimeSpan };
            return (await RunCoreAsync(request, progress, ct, onJobCreated, null,
                verifyBeforeCreate: Require, retainedPeer: peer, retainedClient: client, retainedPostAttempted: postAttempted,
                retainedKnownNegative: knownNegativeTerminal).ConfigureAwait(false)).Asset;
        }

        private async Task<(MediaAsset Asset, MediaJobProvenance? Provenance)> RunCoreAsync(
            MediaJobRequest? request, IProgress<MediaJobStatus> progress, CancellationToken ct,
            Action<string>? onJobCreated, string? existingJobId, string? expectedType = null,
            Action? verifyBeforeCreate = null, Action<CreateVideoJobReview>? acceptedVideo = null,
            WorkflowQueueIdentity? retainedPeer = null, HttpClient? retainedClient = null, Action? retainedPostAttempted = null,
            Action<string>? retainedKnownNegative = null, bool createImageStop = false)
        {
            if (existingJobId is not null && !MediaJobReceiptPolicy.IsJobId(existingJobId))
                throw new LocalAiException("The saved media job identifier is unreadable.");
            expectedType ??= request?.Type.Trim().ToLowerInvariant();
            ServerBootstrap? server = retainedPeer is null ? PaRuXServerController.Current.GetCurrentBootstrap() : null;
            string root = (retainedPeer?.Endpoint.AbsoluteUri ?? server!.Endpoint).TrimEnd('/');
            string token = retainedPeer?.OwnerToken ?? server!.Token;
            HttpClient transport = retainedClient ?? Http;
            string? jobId = existingJobId;
            bool observedCancelled = false;
            var completion = retainedPeer is null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead;
            try
            {
                if (jobId == null)
                {
                    using var create = new HttpRequestMessage(HttpMethod.Post, root + "/api/v1/jobs");
                    if (retainedPeer is not null) RequireRetainedConnection(create);
                    create.Headers.Add("X-PaRuX-Token", token);
                    create.Content = JsonContent.Create(request);
                    verifyBeforeCreate?.Invoke();
                    var reviewedCore = expectedType == "video" && acceptedVideo is not null
                        ? PaRuXServerController.TryReadReviewedCoreIdentity() : null;
                    ct.ThrowIfCancellationRequested();
                    retainedPostAttempted?.Invoke();
                    using var createDeadline = retainedPeer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
                    createDeadline?.CancelAfter(TimeSpan.FromSeconds(30));
                    var createToken = createDeadline?.Token ?? ct;
                    using HttpResponseMessage accepted = await transport.SendAsync(create, completion, createToken).ConfigureAwait(false);
                    MediaJobStatus? created = retainedPeer is null
                        ? await accepted.Content.ReadFromJsonAsync<MediaJobStatus>(cancellationToken: ct).ConfigureAwait(false)
                        : await ReviewedImageVideoWire.ReadReceiptAsync(accepted, System.Net.HttpStatusCode.Accepted, createToken).ConfigureAwait(false);
                    if (accepted.StatusCode == System.Net.HttpStatusCode.BadRequest
                        && MediaNegativePromptInput.IsGraphRefusal(request, created?.Error))
                        throw new LocalAiException(MediaNegativePromptInput.UnsupportedGraphMessage);
                    if (!accepted.IsSuccessStatusCode || created == null) throw new LocalAiException("The media job could not be created.");
                    if (!MediaJobReceiptPolicy.Matches(created, created.Id, expectedType))
                        throw new LocalAiException("Core returned an unconfirmed media job receipt.");
                    jobId = created.Id;
                    if (reviewedCore is not null && CreateVideoJobReview.Capture(server!, reviewedCore,
                            PaRuXServerController.TryReadReviewedCoreIdentity(), created) is { } reviewed)
                        acceptedVideo?.Invoke(reviewed);
                }
                if (retainedPeer is not null) verifyBeforeCreate?.Invoke();
                onJobCreated?.Invoke(jobId);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (retainedPeer is not null) verifyBeforeCreate?.Invoke();
                    string pollPath = retainedPeer is null ? "/api/v1/jobs/" : "/api/v2/mobile/media-jobs/";
                    using var poll = new HttpRequestMessage(HttpMethod.Get, root + pollPath + jobId);
                    if (retainedPeer is not null) RequireRetainedConnection(poll);
                    poll.Headers.Add("X-PaRuX-Token", token);
                    using var pollDeadline = retainedPeer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pollDeadline?.CancelAfter(TimeSpan.FromSeconds(5));
                    var pollToken = pollDeadline?.Token ?? ct;
                    using HttpResponseMessage response = await transport.SendAsync(poll, completion, pollToken).ConfigureAwait(false);
                    MediaJobStatus? status = retainedPeer is null
                        ? await response.Content.ReadFromJsonAsync<MediaJobStatus>(cancellationToken: ct).ConfigureAwait(false)
                        : await ReviewedImageVideoWire.ReadReceiptAsync(response, System.Net.HttpStatusCode.OK, pollToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode || status == null) throw new LocalAiException("The media job disappeared.");
                    if (!MediaJobReceiptPolicy.Matches(status, jobId, expectedType))
                        throw new LocalAiException("Core returned a status for a different media job.");
                    if (retainedPeer is not null) verifyBeforeCreate?.Invoke();
                    expectedType ??= status.Type;
                    if (status.Status == "completed")
                    {
                        MediaAsset asset = status.Asset ?? throw new LocalAiException("The media job returned no file.");
                        if (retainedPeer is not null)
                        {
                            if (!ReviewedImageVideoWire.IsCompletedInline(status))
                                throw new LocalAiException("The exact video has no verified inline result.");
                            using var binaryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            binaryDeadline.CancelAfter(TimeSpan.FromMinutes(6));
                            using var binary = new HttpRequestMessage(HttpMethod.Get, root + "/api/v1/media/" + jobId);
                            RequireRetainedConnection(binary);
                            binary.Headers.Add("X-PaRuX-Token", token);
                            verifyBeforeCreate?.Invoke();
                            using var delivered = await transport.SendAsync(binary, HttpCompletionOption.ResponseHeadersRead,
                                binaryDeadline.Token).ConfigureAwait(false);
                            verifyBeforeCreate?.Invoke();
                            byte[] bytes = await ReviewedImageVideoWire.ReadBinaryAsync(delivered, status, binaryDeadline.Token).ConfigureAwait(false);
                            verifyBeforeCreate?.Invoke();
                            ReviewedBodies.Add(asset, new(jobId, asset.MediaType, bytes));
                        }
                        progress?.Report(status);
                        return (asset, status.Provenance);
                    }
                    if (status.Status is "failed" or "cancelled")
                        retainedKnownNegative?.Invoke(status.Status);
                    progress?.Report(status);
                    if (status.Status == "failed")
                    {
                        if (status.ErrorDetail != null) throw new MediaDependencyJobException(status.ErrorDetail);
                        throw new LocalAiException(status.Error ?? "Media generation failed.");
                    }
                    if (status.Status == "cancelled")
                    {
                        observedCancelled = true;
                        throw new OperationCanceledException(ct);
                    }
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
                if (retainedPeer is not null)
                {
                    if (observedCancelled || !ct.IsCancellationRequested || !MediaJobReceiptPolicy.IsJobId(jobId)) throw;
                    // The generation connection's guard captured the cancelled operation token.
                    // Give one independent, fresh reviewed connection to its exact already-accepted job.
                    bool acknowledged = false;
                    try
                    {
                        using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        acknowledged = await StopReviewedVideoJobAsync(retainedPeer, jobId!, stopDeadline.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or LocalAiException) { }
                    throw new ReviewedImageVideoStopUnconfirmedException(acknowledged);
                }
                // Only Create's already accepted, exact image receipt uses this stop policy.
                // A local cancellation and even a stop response are not a terminal observation.
                if (createImageStop && MediaJobReceiptPolicy.IsJobId(jobId))
                {
                    if (observedCancelled) throw;
                    await MediaJobCancellation.RequestCancellationAsync(Http, root, token, jobId!,
                        boundedCreateVideo: true).ConfigureAwait(false);
                    throw new CreateImageStopUnconfirmedException(ct);
                }
                if (!string.IsNullOrWhiteSpace(jobId))
                    await MediaJobCancellation.RequestCancellationAsync(Http, root, token, jobId,
                        boundedCreateVideo: expectedType == "video" && acceptedVideo is not null).ConfigureAwait(false);
                throw;
            }
        }

        private static void RequireRetainedConnection(HttpRequestMessage request)
        {
            request.Version = System.Net.HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.ConnectionClose = true;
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
