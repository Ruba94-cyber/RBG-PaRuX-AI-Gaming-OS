using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The completed job locates a file; only a current positive whole-proof pair opens owner consent.</summary>
internal sealed class SimpleManualAdoptionReview(SimpleEvaluationComparison completed)
{
    internal sealed record Review(CandidateRecommendationStatusResponse State,
        CandidatePairRecommendationProofWitness Witness, CandidateDecodeSpeedComparison Speed);
    internal sealed record PrepareResult(Review? Match, string Reason);
    internal sealed record Outcome(string State, string? Reason = null);
    internal sealed record Ports(
        Func<WorkflowQueueIdentity?> Observe,
        Func<WorkflowQueueIdentity, CancellationToken, Task<string?>> Capability,
        Func<WorkflowQueueIdentity, SimpleCandidateEvaluation.Receipt, CancellationToken, Task<CandidateEvaluationJobStatus>> ReadJob,
        Func<WorkflowQueueIdentity, CancellationToken, Task<CandidateRecommendationStatusResponse>> ReadRecommendation,
        Func<WorkflowQueueIdentity, CandidateUtilityComparisonRequest, CancellationToken, Task<CandidateUtilityComparisonResponse>> ReadPair,
        Func<WorkflowQueueIdentity, ReviewedProofPromotionRequest, ReviewedProofStoredObservationRequest,
            CancellationToken, Task<CandidateRecommendationTransitionResponse>> Send,
        Func<WorkflowQueueIdentity, ReviewedProofStoredObservationRequest, CancellationToken, Task<bool>> ReadStoredProof,
        Func<DateTimeOffset> Now);

    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(2);
    private int _confirmed;
    private WorkflowQueueIdentity Peer => completed.Receipt.Peer;
    private DiscoverSpeedTarget File => completed.File.File;
    private bool Owns(Ports ports, Func<bool> stillCurrent, CancellationToken ct) =>
        !ct.IsCancellationRequested && stillCurrent() && ports.Observe() == Peer;

    internal async Task<PrepareResult> PrepareAsync(Ports ports, Func<bool> stillCurrent, CancellationToken ct)
    {
        bool Current() => Owns(ports, stillCurrent, ct);
        if (!Current() || !new CandidateEvaluationReviewedPublisherPin(File.Revision, File.Sha256,
            File.LocalFile.SizeBytes).IsValid()) return new(null, "review_changed");
        string? protocol = await ports.Capability(Peer, ct);
        if (!Current()) return new(null, "review_changed");
        if (protocol != ReviewedProofPromotionRequest.ProtocolV1) return new(null, "unsupported");
        async Task<bool> IsExactJobAsync()
        {
            var job = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadJob(Peer, completed.Receipt, token), ct, Current);
            return SimpleEvaluationComparison.Capture(completed.Receipt, job, ports.Now().UtcDateTime) == completed;
        }
        if (!await IsExactJobAsync()) return new(null, "review_changed");
        var state = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadRecommendation(Peer, token), ct, Current);
        if (state is not null && state.ExactReadbackProtocol != CandidateRecommendationStatusResponse.ExactReadbackProtocolV1)
            return new(null, "unsupported");
        if (!Ready(state)) return new(null, "unavailable");
        var request = new CandidateUtilityComparisonRequest(File.CandidateKey, File.LocalFile.FileName)
        {
            IncludeRecommendationProofWitness = true, ReviewedPublisherSha256 = File.Sha256,
            ReviewedPublisherSizeBytes = File.LocalFile.SizeBytes
        };
        var pair = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadPair(Peer, request, token), ct, Current);
        if (pair is null || !pair.RequiresHumanReview || pair.IsRecommendation || pair.PromotionPerformed || pair.RoutingChanged
            || pair.Capability != CandidateEvaluationScope.GeneralChatCapability)
            return new(null, "unavailable");
        if (pair.Disposition == "NoWinner")
        {
            // A negative comparison is still evidence about an exact pair.
            // Do not label the current candidate defeated by a stale incumbent.
            if (pair is not { Interpretation: "no_candidate_recommendation", ManualPinReason: null }
                || pair.ReviewedPublisherPin != CandidateUtilityReviewedPublisherPin.FromRequest(request)
                || pair.ReasonCode is not ("candidate_does_not_meet_reference_margin"
                    or "candidate_quality_below_incumbent" or "quality_below_reliability_floor"))
                return new(null, "unavailable");
            var unchanged = await CandidateUtilityReadFence.ReadAsync(
                token => ports.ReadRecommendation(Peer, token), ct, Current);
            return new(null, unchanged == state && await IsExactJobAsync() ? "no_winner" : "review_changed");
        }
        if (pair is not { Disposition: "CandidateMeetsReferenceMargin", ReasonCode: "candidate_meets_reference_margin",
                Interpretation: "configured_policy_margin_met_requires_human_review", ManualPinReason: null,
                RecommendationProofStatus: "available", RecommendationProofWitness: { } witness, DecodeSpeed: { } speed }
            || pair.ReviewedPublisherPin != CandidateUtilityReviewedPublisherPin.FromRequest(request)
            || !ValidWitness(witness)
            || speed.CandidateRecordedUtc.Offset != TimeSpan.Zero || speed.ReferenceRecordedUtc.Offset != TimeSpan.Zero)
            return new(null, "unavailable");
        DateTimeOffset pairedAt = ports.Now();
        if (!ReviewIsFresh(speed.VerifiedUtc, pairedAt)) return new(null, "review_expired");
        if (ModelDiscoverPolicy.VerifiedPairSpeedText(speed, pairedAt, false) is null)
            return new(null, "unavailable");

        var current = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadRecommendation(Peer, token), ct, Current);
        // Recommendation state and the completed job are separate reads. A current
        // recommendation snapshot must not hide a changed completion receipt.
        if (current != state || !await IsExactJobAsync()) return new(null, "review_changed");
        // Finish the exact status checks before presenting time-limited consent.
        // Another read can exhaust the deadline but cannot renew it.
        DateTimeOffset readyAt = ports.Now();
        if (readyAt < pairedAt || !ReviewIsFresh(speed.VerifiedUtc, readyAt))
            return new(null, "review_expired");
        return new(new(state!, witness, speed), "review_ready");
    }

    // This is a private validation input, not a result, proof, or consent to change anything.
    // The operator's acceptance command independently verifies the current Core and both pins.
    internal string? CreateWindowsValidationInput(Review review, DateTimeOffset now)
    {
        if (!ReviewIsFresh(review.Speed.VerifiedUtc, now) || !Ready(review.State)
            || ModelDiscoverPolicy.VerifiedPairSpeedText(review.Speed, now, false) is null || !ValidWitness(review.Witness)
            || !new CandidateEvaluationReviewedPublisherPin(File.Revision, File.Sha256, File.LocalFile.SizeBytes).IsValid()
            || File.LocalFile.SizeBytes is <= 0 or > 16L * 1024 * 1024 * 1024
            || review.Witness.ReferencePublisherPin.SizeBytes is <= 0 or > 16L * 1024 * 1024 * 1024
            || !IsPublicPublisherTuple(File)) return null;

        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            issuedUtc = review.Speed.VerifiedUtc,
            candidateKey = File.CandidateKey,
            managedFileName = File.LocalFile.FileName,
            publisherRepository = File.RepoId,
            publisherRevision = File.Revision,
            publisherFile = File.RepoFilePath,
            publisherSha256 = File.Sha256,
            publisherSizeBytes = File.LocalFile.SizeBytes,
            referenceCandidateKey = review.Witness.ReferenceCandidateKey,
            referenceManagedFileName = review.Witness.ReferenceManagedFileName,
            referenceRevision = review.Witness.ReferenceRevision,
            referenceSha256 = review.Witness.ReferencePublisherPin.Sha256,
            referenceSizeBytes = review.Witness.ReferencePublisherPin.SizeBytes
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        return bytes.Length <= 4096 ? System.Text.Encoding.UTF8.GetString(bytes) : null;
    }

    private static bool IsPublicPublisherTuple(DiscoverSpeedTarget file)
    {
        if (file.RepoId is not { Length: > 0 and <= 193 } || file.RepoId.Contains("..", StringComparison.Ordinal)
            || !System.Text.RegularExpressions.Regex.IsMatch(file.RepoId,
                @"\A[A-Za-z0-9](?:[A-Za-z0-9_.-]{0,94}[A-Za-z0-9])?/[A-Za-z0-9](?:[A-Za-z0-9_.-]{0,94}[A-Za-z0-9])?\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            || file.RepoFilePath is not { Length: > 5 and <= 512 }
            || !file.RepoFilePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) return false;
        string[] parts = file.RepoFilePath.Split('/');
        if (parts.Length > 16 || parts[^1] != file.LocalFile.FileName) return false;
        foreach (string part in parts)
        {
            if (part.Length is < 1 or > 240 || part != part.Trim() || part.EndsWith(".", StringComparison.Ordinal))
                return false;
            foreach (char ch in part)
                if (char.IsControl(ch) || char.IsSurrogate(ch)
                    || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format
                    || ch is '\\' or '"' or '<' or '>' or ':' or '|' or '?' or '*' or '#' or '%') return false;
        }

        // Candidate IDs are deterministic hashes of this public publisher tuple, not session credentials.
        // Never allow an arbitrary 64-character value from UI state to become a validation input.
        byte[] key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"huggingface\n{file.RepoId}\n{file.Revision}\n{file.RepoFilePath}"));
        return Convert.ToHexString(key).ToLowerInvariant() == file.CandidateKey;
    }

    internal async Task<Outcome> ConfirmAsync(Review displayed, bool confirmed, Ports ports,
        Func<bool> stillCurrent, CancellationToken ct)
    {
        if (!confirmed || !Owns(ports, stillCurrent, ct) || Interlocked.Exchange(ref _confirmed, 1) != 0)
            return new("not_sent", "review_changed");
        // Repeat the exact read after consent. An equivalent new verification time is fine;
        // neither changed numerical evidence nor a replacement whole proof may inherit consent.
        var confirmedAt = ports.Now();
        if (!ReviewIsFresh(displayed.Speed.VerifiedUtc, confirmedAt))
            return new("not_sent", "review_expired");
        var current = await PrepareAsync(ports, stillCurrent, ct);
        if (current.Match is not { } now || now.State != displayed.State || now.Witness != displayed.Witness
            || (now.Speed with { VerifiedUtc = displayed.Speed.VerifiedUtc }) != displayed.Speed
            || !Owns(ports, stillCurrent, ct))
            return new("not_sent", current.Match is null ? current.Reason : "review_changed");

        var request = new ReviewedProofPromotionRequest(ReviewedProofPromotionRequest.ProtocolV1, true,
            displayed.State.Generation, File.CandidateKey, File.LocalFile.FileName,
            new(File.Revision, File.Sha256, File.LocalFile.SizeBytes), displayed.Witness);
        // A new observation proves the evidence, not a new owner's consent.
        // The re-read itself can outlast the original displayed review.
        DateTimeOffset dispatchAt = ports.Now();
        if (dispatchAt < confirmedAt || dispatchAt < now.Speed.VerifiedUtc ||
            !ReviewIsFresh(displayed.Speed.VerifiedUtc, dispatchAt))
            return new("not_sent", "review_expired");
        if (!Owns(ports, stillCurrent, ct)) return new("not_sent", "review_changed");

        // Preserve the single exact expected stored observation for both immediate
        // successful read-back and the owner's separate unconfirmed-outcome check.
        var expectedStored = new ReviewedProofStoredObservationRequest(request.ExpectedGeneration, request.CandidateKey,
            request.ManagedFileName, request.Challenger, request.Comparison, dispatchAt);
        CandidateRecommendationTransitionResponse receipt;
        try { receipt = await ports.Send(Peer, request, expectedStored, ct); }
        catch (Exception) { return new("unknown"); }
        if (!Owns(ports, stillCurrent, ct)) return new("unknown");
        if (receipt is { Outcome: "Committed", ReasonCode: "committed", RuntimeRestored: null }
            && receipt.Generation == displayed.State.Generation + 2)
        {
            try
            {
                var observed = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadRecommendation(Peer, token),
                    ct, () => Owns(ports, stillCurrent, ct));
                if (observed is { State: "Active" } && observed.Generation == receipt.Generation
                    && observed.ActiveCandidateKey == File.CandidateKey && observed.ActiveManagedFileName == File.LocalFile.FileName
                    && observed.ActiveRevision == File.Revision
                    && observed.ExactReadbackProtocol == CandidateRecommendationStatusResponse.ExactReadbackProtocolV1
                    && observed.ActivePublisherPin == new CandidateUtilityReviewedPublisherPin(File.Sha256, File.LocalFile.SizeBytes))
                {
                    bool CanObserve() => Owns(ports, stillCurrent, ct) && expectedStored.IsFreshAt(ports.Now());
                    // Matching public pins in the summary cannot confirm the exact pair
                    // evidence. Only a separate, bounded read of the durable proof can.
                    if (CanObserve() && await ports.ReadStoredProof(Peer, expectedStored, ct) && CanObserve())
                        return new("committed");
                }
            }
            catch (Exception) { }
            return new("unknown");
        }
        // Core can positively attest a failed load and verified restoration after
        // the exact Pending record was aborted. Confirm the unchanged predecessor
        // on the same Core before unblocking another explicit review.
        if (receipt is { Outcome: "FailedRestored", RuntimeRestored: true }
            && receipt.Generation == displayed.State.Generation + 2
            && receipt.ReasonCode is "challenger_load_failed" or "challenger_unhealthy" or "challenger_not_admissible")
        {
            try
            {
                var observed = await CandidateUtilityReadFence.ReadAsync(token => ports.ReadRecommendation(Peer, token),
                    ct, () => Owns(ports, stillCurrent, ct));
                if (observed == (displayed.State with { Generation = receipt.Generation }))
                    return new("restored", receipt.ReasonCode);
            }
            catch (Exception) { }
            return new("unknown");
        }
        if (receipt is { Outcome: "Refused", RuntimeRestored: null }
            && receipt.Generation == displayed.State.Generation && receipt.ReasonCode is
                "promotion_reviewed_proof_changed" or "promotion_reviewed_proof_unavailable"
                or "transition_in_progress" or "pending_unreconciled" or "gaming_active" or "server_stopping"
                or "manual_pin_scoped" or "stale_generation")
            return new("refused", receipt.ReasonCode);
        return new("unknown");
    }

    internal static bool ReviewIsFresh(DateTimeOffset verifiedAt, DateTimeOffset now) =>
        verifiedAt.Offset == TimeSpan.Zero && now.Offset == TimeSpan.Zero &&
        verifiedAt > DateTimeOffset.UnixEpoch && verifiedAt <= now && now - verifiedAt <= ReviewLifetime;

    internal static bool Ready(CandidateRecommendationStatusResponse? state) => state is
        { CanPromote: true, GamingActive: false, ManualPinReason: null, State: "None" or "Active" or "Historical" }
        && state.Generation >= 0 && state.Generation <= long.MaxValue - 2
        && (state.State == "Active" ? state.ActivePublisherPin?.IsValid() == true : state.ActivePublisherPin is null);

    private bool ValidWitness(CandidatePairRecommendationProofWitness witness) => ValidWitness(File, witness);

    internal static bool ValidWitness(DiscoverSpeedTarget file, CandidatePairRecommendationProofWitness witness) =>
        CandidateUtilityReviewedPublisherPin.IsCanonical(witness.ProofSha256, 1)
        && CandidateUtilityReviewedPublisherPin.IsCanonical(witness.ReferenceCandidateKey, 1)
        && witness.ReferenceCandidateKey != file.CandidateKey
        && witness.ReferencePublisherPin is { } reference && reference.IsValid() && reference.Sha256 != file.Sha256
        && ModelRevisionIdentity.Normalize(witness.ReferenceRevision) == witness.ReferenceRevision
        && witness.ReferenceRevision is { Length: 40 or 64 }
        && !string.Equals(witness.ReferenceManagedFileName, file.LocalFile.FileName, StringComparison.OrdinalIgnoreCase)
        && witness.ReferenceManagedFileName is { Length: > 5 and <= 240 } name
        && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && name.Trim() == name
        && !System.Linq.Enumerable.Any(name, c => char.IsControl(c) || char.IsSurrogate(c)
            || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format
            || c is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*');
}
