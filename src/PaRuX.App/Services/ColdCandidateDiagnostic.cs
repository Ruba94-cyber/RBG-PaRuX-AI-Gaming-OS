using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>A one-shot, explicit diagnostic on one already reviewed publisher file and one running Core.</summary>
internal sealed class ColdCandidateDiagnostic(GeneralChatCandidateReview review, WorkflowQueueIdentity peer)
{
    internal const string Recipe = "parux.candidate.performance.cold.v1";
    internal const string CapabilityPath = "/api/v1/models/evaluation-jobs/evaluation-only-capability";
    private int _used;

    internal sealed record Capability(string? Protocol, string? PerformanceRecipe)
    {
        internal bool Supported => Protocol == StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol
            && PerformanceRecipe == Recipe;
    }

    internal sealed record StartRequest(string ManagedFileName, string ReviewedPublisherRevision,
        string ReviewedPublisherSha256, long ReviewedPublisherSizeBytes)
    {
        public string PerformanceRecipe => Recipe;
        public string QualityProfileId => CandidateEvaluationScope.GeneralChatQualityProfileId;
        public bool EvaluationOnly => true;
    }

    internal sealed record StartReply(string? JobId, string? Error = null);
    internal sealed record StartOutcome(Receipt? Receipt, string? KnownRefusal);

    internal sealed record Receipt(string JobId, DiscoverSpeedTarget File, WorkflowQueueIdentity Peer)
    {
        internal bool IsUsable => Guid.TryParseExact(JobId, "N", out Guid id) && id != Guid.Empty && JobId == id.ToString("N");
        internal string Route(bool stop) => "/api/v1/models/evaluation-jobs/" + JobId + "/cold-diagnostic"
            + (stop ? "/cancel" : string.Empty);

        internal bool Matches(Status? response)
        {
            if (!IsUsable || response is null || response.JobId != JobId || response.CandidateKey != File.CandidateKey
                || response.PerformanceRecipe != Recipe
                || response.StartedUtc is { Kind: not DateTimeKind.Utc }
                || response.CompletedUtc is { Kind: not DateTimeKind.Utc }
                || response.Repetitions is < 0 or > 3
                || response.CompletedUtc < response.StartedUtc) return false;
            return response.State switch
            {
                "Running" or "Cancelling" => response.StartedUtc.HasValue && !response.CompletedUtc.HasValue
                    && response.CacheOutcome is null && response.Repetitions is null,
                "Completed" => response.CompletedUtc.HasValue && response.Repetitions == 3
                    && response.CacheOutcome is "ColdObserved" or "Unknown" or "ReuseObserved",
                "Cancelled" or "Failed" or "Unavailable" => response.CompletedUtc.HasValue
                    && (response.CacheOutcome is null && response.Repetitions is null
                        || response.CacheOutcome == "NotCompleted" && response.Repetitions.HasValue),
                _ => false
            };
        }
    }

    internal sealed record Status(string? JobId, string? CandidateKey, string? PerformanceRecipe,
        [property: System.Text.Json.Serialization.JsonPropertyName("status")] string? State,
        DateTime? StartedUtc, DateTime? CompletedUtc, string? CacheOutcome, int? Repetitions)
    {
        internal bool IsRunning => State == "Running";
        internal bool IsTerminal => State is "Completed" or "Cancelled" or "Failed" or "Unavailable";
    }

    internal async Task<StartOutcome?> StartAsync(Capability? capability, bool confirmed, Func<bool> stillOwned,
        Func<WorkflowQueueIdentity?> observe, Action markDispatched,
        Func<WorkflowQueueIdentity, string, StartRequest, CancellationToken, Task<StartReply>> send, CancellationToken ct)
    {
        if (capability?.Supported != true || !confirmed || ct.IsCancellationRequested || !stillOwned()
            || observe() != peer || Interlocked.Exchange(ref _used, 1) != 0)
            return null;
        var file = review.File;
        var pin = new CandidateEvaluationReviewedPublisherPin(file.Revision, file.Sha256, file.LocalFile.SizeBytes);
        if (!pin.IsValid() || !CandidateUtilityReviewedPublisherPin.IsCanonical(file.CandidateKey, 1))
            return null;
        var request = new StartRequest(file.LocalFile.FileName, pin.Revision, pin.Sha256, pin.SizeBytes);
        markDispatched();
        var result = await send(peer, file.CandidateKey, request, ct);
        if (ct.IsCancellationRequested || !stillOwned() || observe() != peer) return new(null, null);
        if (result.JobId is null && result.Error is ("candidate_evaluation_on_battery" or "candidate_evaluation_power_unknown"
            or "AI paused by Gaming — Return to AI." or "evaluation_busy" or "candidate_license_evidence_missing"
            or "candidate_license_metadata_changed" or "candidate_license_review_required"
            or "candidate_evaluation_reviewed_pin_changed" or "candidate_provenance_unavailable"
            or GeneralChatPublisherPipeline.EvaluationRefusal))
            return new(null, result.Error);
        Receipt? receipt = result.Error is null && result.JobId is { } id ? new(id, file, peer) : null;
        return new(receipt?.IsUsable == true ? receipt : null, null);
    }

    internal static async Task<Status?> ReadOrStopAsync(Receipt receipt, bool stop, Func<bool> stillOwned,
        Func<WorkflowQueueIdentity?> observe,
        Func<WorkflowQueueIdentity, string, bool, CancellationToken, Task<Status>> send, CancellationToken ct)
    {
        if (!receipt.IsUsable || ct.IsCancellationRequested || !stillOwned() || observe() != receipt.Peer) return null;
        Status result = await send(receipt.Peer, receipt.Route(stop), stop, ct);
        return !ct.IsCancellationRequested && stillOwned() && observe() == receipt.Peer && receipt.Matches(result)
            ? result : null;
    }
}
