using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Desktop-owner (loopback) endpoints for the recommendation transaction. They add no authority: every
/// promotion still needs an explicit confirmation, a positive proof and the coordinator's final CAS.</summary>
internal static class CandidateRecommendationEndpoints
{
    internal static void MapCandidateRecommendationEndpoints(this WebApplication app)
    {
        ReviewedProofPromotionEndpoint.Map(app);
        ReviewedProofStoredObservationEndpoint.Map(app);
        app.MapGet("/api/v1/models/candidate-recommendation/status", (CandidateRecommendationStore store,
            LocalAiProcessManager process, CandidateRecommendationService service, HttpContext context) =>
        {
            if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                CandidateRecommendationSnapshot snapshot = store.Load();
                return Results.Ok(BuildStatus(snapshot, ManualSelectionGate.GetUserPinReason(
                    CandidateGeneralChatQualitySuite.RouteRole, CandidateGeneralChatQualitySuite.AutoProfile),
                    process.GamingActive, service.LastAutomaticAttempt,
                    snapshot.Active is not null && snapshot.Pending is null ? service.GetWithdrawPolicyBlock() : null));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return Results.Json(Unavailable("store_unreadable", -1), statusCode: StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapPost("/api/v1/models/candidate-recommendation/promote", async (PromoteCandidateRecommendationRequest request,
            CandidateRecommendationService service, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request is null || !ModelDiscoveryIdentity.IsSafeKey(request.CandidateKey)
                || !ModelDownloadProvenanceManifestStore.IsSafeFileName(request.ManagedFileName))
                return Results.BadRequest(new { error = "invalid_candidate_or_filename" });
            // The previous wire confirmation was not bound to a publisher digest. Refuse it rather
            // than treating a re-proven replacement as a file the owner approved.
            if (!request.Confirmed && !request.ReviewedConfirmed)
                return Respond(new(RecommendationTransitionResult.Refused, "consent_required", request.ExpectedGeneration));
            if (request.Confirmed || request.ReviewedPublisherPin is not { } pin || !pin.IsValid())
                return Respond(new(RecommendationTransitionResult.Refused, "promotion_reviewed_pin_missing_or_invalid",
                    request.ExpectedGeneration));
            return Respond(await service.PromoteAsync(request.CandidateKey, request.ManagedFileName,
                request.ExpectedGeneration, request.ReviewedConfirmed, cancellationToken, reviewedPublisherPin: pin)
                .ConfigureAwait(false));
        });

        app.MapPost("/api/v1/models/candidate-recommendation/rollback", async (RollbackCandidateRecommendationRequest request,
            CandidateRecommendationService service, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request is null) return Results.BadRequest(new { error = "invalid_request" });
            if ((request.ReviewedConfirmed
                    && (request.Confirmed || request.ReviewedPrevious?.IsValid() != true))
                || (!request.ReviewedConfirmed && request.ReviewedPrevious is not null))
                return Respond(new(RecommendationTransitionResult.Refused, "rollback_reviewed_previous_changed",
                    request.ExpectedGeneration));
            return Respond(await service.RollbackAsync(request.ExpectedGeneration,
                request.ReviewedConfirmed || request.Confirmed, cancellationToken, request.ReviewedPrevious)
                .ConfigureAwait(false));
        });

        app.MapPost("/api/v1/models/candidate-recommendation/withdraw", async (WithdrawCandidateRecommendationRequest request,
            CandidateRecommendationService service, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request is null) return Results.BadRequest(new { error = "invalid_request" });
            return Respond(await service.WithdrawAsync(request.ExpectedGeneration, request.Confirmed, cancellationToken)
                .ConfigureAwait(false));
        });
    }

    internal static CandidateRecommendationStatusResponse BuildStatus(CandidateRecommendationSnapshot snapshot,
        string? pinReason, bool gaming, CandidateRecommendationService.AutomaticPromotionAttempt? lastAutomatic = null,
        string? withdrawPolicyBlock = null)
    {
        CandidateRecommendationRecord? active = snapshot.GetActiveRecord();
        string state = snapshot.Pending is not null ? "Pending" : active is not null ? "Active"
            : snapshot.Active is not null ? "Historical" : "None";
        CandidateUtilityReviewedPublisherPin? activePin = active?.Proof.Challenger.Identity is { } identity
            ? new(identity.LocalSha256, identity.SizeBytes) : null;
        CandidateRecommendationRollbackTarget? previous = snapshot.GetReviewedPrevious();
        bool previousAvailable = previous is not null;
        return new CandidateRecommendationStatusResponse(snapshot.Generation, state,
            active?.Proof.Challenger.Identity.CandidateKey, active?.Proof.Challenger.Identity.ManagedFileName,
            active?.Proof.Challenger.Identity.Revision, active?.PromotedUtc,
            PreviousAvailable: previousAvailable,
            FallbackAvailable: snapshot.Fallback is not null, pinReason,
            pinReason is null ? null : CandidateReasonText.Explain(pinReason), gaming,
            CanPromote: snapshot.Pending is null && pinReason is null && !gaming,
            CanRollback: previousAvailable && pinReason is null && !gaming,
            lastAutomatic?.ReasonCode, lastAutomatic?.Outcome, lastAutomatic?.AtUtc,
            CanWithdraw: snapshot.Active is not null && snapshot.Pending is null && withdrawPolicyBlock is null,
            WithdrawBlockCode: snapshot.Active is not null && snapshot.Pending is null ? withdrawPolicyBlock : null)
        {
            ExactReadbackProtocol = CandidateRecommendationStatusResponse.ExactReadbackProtocolV1,
            ActivePublisherPin = activePin?.IsValid() == true ? activePin : null,
            PreviousTarget = previous,
            HistoricalWithdrawalTarget = state == "Historical" && withdrawPolicyBlock is null && snapshot.Active is { } historical
                ? new(historical.Proof.Challenger.Identity.CandidateKey, historical.Proof.Challenger.Identity.ManagedFileName,
                    historical.Proof.Challenger.Identity.Revision, historical.PromotedUtc)
                : null
        };
    }

    /// <summary>The single mapping from a coordinator result to the typed HTTP outcome (see the response contract).</summary>
    internal static (int Status, CandidateRecommendationTransitionResponse Body) Map(RecommendationTransitionResult result)
    {
        string reason = result.Reason;
        int status;
        if (result.IsCommitted) status = StatusCodes.Status200OK;
        else if (result.Outcome == RecommendationTransitionResult.FailedRuntimeStopped
            || reason is "gaming_active" or "server_stopping" or "store_unreadable" or "withdraw_policy_unavailable")
            status = StatusCodes.Status503ServiceUnavailable;
        else if (reason == "consent_required") status = StatusCodes.Status400BadRequest;
        else status = StatusCodes.Status409Conflict;
        return (status, new CandidateRecommendationTransitionResponse(result.Outcome, reason,
            CandidateReasonText.Explain(reason), result.Generation, result.RuntimeRestored));
    }

    private static IResult Respond(RecommendationTransitionResult result)
    {
        (int status, CandidateRecommendationTransitionResponse body) = Map(result);
        return Results.Json(body, statusCode: status);
    }

    private static CandidateRecommendationTransitionResponse Unavailable(string reason, long generation) =>
        new(RecommendationTransitionResult.Refused, reason, CandidateReasonText.Explain(reason), generation, null);
}
