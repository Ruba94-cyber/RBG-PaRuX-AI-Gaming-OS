using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed class SimpleCandidateEvaluation(GeneralChatCandidateReview candidate, WorkflowQueueIdentity peer)
{
    internal const int MaximumStartResponseBytes = 4096;
    private int _used;
    internal WorkflowQueueIdentity Peer { get; } = peer;
    internal GeneralChatCandidateReview Candidate { get; } = candidate;
    internal sealed record Receipt(string JobId, string CandidateKey, WorkflowQueueIdentity Peer)
    {
        internal GeneralChatCandidateReview? ReviewedCandidate { get; init; }
        internal bool Matches(CandidateEvaluationJobStatus? status) =>
            status?.JobId == JobId && status.CandidateKey == CandidateKey
            && status.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId;
    }

    internal sealed record Capability(string? Protocol);
    internal sealed record StartReply(string? JobId, string? Error = null)
    {
        // An ordinary success/conflict body cannot assert that a 503 was attested.
        internal bool ConfirmedServiceRefusal { get; init; }
    }
    internal sealed record Outcome(Receipt? Accepted, string? KnownRefusal);

    internal static async Task<StartReply> ReadStartResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var unconfirmed = new StartReply(null);
        if (response.StatusCode is not (HttpStatusCode.Accepted or HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable)
            || response.Content.Headers.ContentLength is > MaximumStartResponseBytes
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return unconfirmed;
        try
        {
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length > MaximumStartResponseBytes) return unconfirmed;
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return unconfirmed;
            var properties = document.RootElement.EnumerateObject();
            if (!properties.MoveNext()) return unconfirmed;
            JsonProperty property = properties.Current;
            if (property.Value.ValueKind != JsonValueKind.String || properties.MoveNext()) return unconfirmed;
            string? value = property.Value.GetString();
            if (response.StatusCode == HttpStatusCode.Accepted)
                return property.NameEquals("jobId") && IsCanonicalJobId(value) ? new StartReply(value) : unconfirmed;
            if (!property.NameEquals("error")) return unconfirmed;
            if (response.StatusCode == HttpStatusCode.Conflict) return new StartReply(null, value);
            return value is "evaluation_history_unavailable" or "server_stopping"
                ? new StartReply(null, value) { ConfirmedServiceRefusal = true }
                : unconfirmed;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return unconfirmed;
        }
    }

    private static bool IsCanonicalJobId(string? value) =>
        Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && value == id.ToString("N");

    internal async Task<Outcome?> StartAsync(bool confirmed, Func<bool> stillCurrent,
        Func<WorkflowQueueIdentity?> observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<Capability?>> checkCapability,
        Func<WorkflowQueueIdentity, string, StartCandidateEvaluationJobRequest, CancellationToken, Task<StartReply>> send,
        CancellationToken ct)
    {
        if (!confirmed || ct.IsCancellationRequested || !stillCurrent() || observe() != Peer
            || Interlocked.Exchange(ref _used, 1) != 0)
            return null;
        var file = Candidate.File;
        var request = new StartCandidateEvaluationJobRequest
        {
            ManagedFileName = file.LocalFile.FileName,
            QualityProfileId = CandidateEvaluationScope.GeneralChatQualityProfileId,
            EvaluationOnly = true,
            ReviewedPublisherRevision = file.Revision,
            ReviewedPublisherSha256 = file.Sha256,
            ReviewedPublisherSizeBytes = file.LocalFile.SizeBytes
        };
        if (!request.TryResolveReviewedPublisherPin(out _) || !CandidateUtilityReviewedPublisherPin.IsCanonical(file.CandidateKey, 1))
            return null;

        var support = await checkCapability(Peer, ct);
        if (ct.IsCancellationRequested || !stillCurrent() || observe() != Peer)
            return new(null, "review_changed_before_dispatch");
        if (support?.Protocol != StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol)
            return new(null, "evaluation_only_not_supported");

        var reply = await send(Peer, file.CandidateKey, request, ct);
        // After dispatch a changed peer or unusable response is not evidence that
        // no job ran. The caller must not retry the request automatically.
        if (observe() != Peer || ct.IsCancellationRequested)
            return new(null, null);
        if (reply.ConfirmedServiceRefusal && reply.JobId is null && stillCurrent()
            && (reply.Error is "evaluation_history_unavailable" or "server_stopping"))
            return new(null, reply.Error);
        // The Core's refusal and acceptance envelopes are disjoint. A reply
        // carrying both is not evidence that dispatch failed.
        if (reply.JobId is null && stillCurrent()
            && (reply.Error is "candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown"
            or "AI paused by Gaming — Return to AI." or "evaluation_busy" or "candidate_license_evidence_missing"
            or "candidate_license_metadata_changed" or "candidate_license_review_required"
            or "candidate_evaluation_reviewed_pin_changed" or "candidate_provenance_unavailable"
            or GeneralChatPublisherPipeline.EvaluationRefusal))
            return new(null, reply.Error);
        return reply.Error is null && IsCanonicalJobId(reply.JobId)
            ? new(new Receipt(reply.JobId!, file.CandidateKey, Peer) { ReviewedCandidate = Candidate }, null)
            : new(null, null);
    }
}
