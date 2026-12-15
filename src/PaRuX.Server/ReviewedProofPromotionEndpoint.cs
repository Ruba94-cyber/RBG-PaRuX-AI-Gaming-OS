using System.Text.Json;
using System.Text.Json.Serialization;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>No downgrade: an older Core has neither this capability nor this action. The established
/// manual transaction must still recompute and bind the reviewed comparison inside the writer.</summary>
internal static class ReviewedProofPromotionEndpoint
{
    private const int MaximumBodyBytes = 4096;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 6
    };

    internal static void Map(WebApplication app)
    {
        var gate = new SemaphoreSlim(1, 1);
        app.MapGet(ReviewedProofPromotionRequest.CapabilityRoute, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(new { protocol = ReviewedProofPromotionRequest.ProtocolV1 });
        });
        app.MapPost(ReviewedProofPromotionRequest.PromoteRoute,
            (HttpContext context, CandidateRecommendationStore store, CandidateRecommendationService service,
                IRecommendationProofSource proofs, LocalAiProcessManager process) =>
                HandleAsync(context, gate, store.Load, proofs, () => !process.GamingActive,
                    (request, binding, ct) => service.PromoteAsync(request.CandidateKey, request.ManagedFileName,
                        request.ExpectedGeneration, request.Confirmed, ct, automatic: false,
                        reviewedPublisherPin: new(request.Challenger.Sha256, request.Challenger.SizeBytes),
                        reviewedProof: binding)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaximumBodyBytes));
    }

    // All body/owner/fresh-proof refusals occur before the only writer-capable delegate.
    internal static async Task<IResult> HandleAsync(HttpContext context, SemaphoreSlim gate,
        Func<CandidateRecommendationSnapshot> readState, IRecommendationProofSource proofs, Func<bool> mayRead,
        Func<ReviewedProofPromotionRequest, ReviewedProofPromotionBinding, CancellationToken, Task<RecommendationTransitionResult>> promote)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!CandidateUtilityEndpoints.IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > MaximumBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (context.Request.QueryString.HasValue) return Results.BadRequest(new { error = "invalid_reviewed_proof_request" });

        CancellationToken caller = context.RequestAborted;
        ReviewedProofPromotionRequest? request;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(caller))
        using (var body = new BoundedReadStream(context.Request.Body, MaximumBodyBytes))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            try { request = await JsonSerializer.DeserializeAsync<ReviewedProofPromotionRequest>(body, Wire, budget.Token)
                    .ConfigureAwait(false); }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid_reviewed_proof_request" }); }
            catch (InvalidDataException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
            { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
        }

        if (request is not { Confirmed: true, Protocol: ReviewedProofPromotionRequest.ProtocolV1 }
            || ReviewedProofPromotionBinding.Capture(request.ExpectedGeneration, request.CandidateKey,
                request.ManagedFileName, request.Challenger, request.Comparison) is not { } binding)
            return Results.BadRequest(new { error = "invalid_reviewed_proof_request" });

        if (!gate.Wait(0, caller))
            return Refuse("transition_in_progress", request.ExpectedGeneration);
        try
        {
            IResult? refusal = await VerifyReadonlyAsync(request, binding, readState, proofs, mayRead, caller)
                .ConfigureAwait(false);
            if (refusal is not null) return refusal;
            caller.ThrowIfCancellationRequested();
            var outcome = await promote(request, binding, caller).ConfigureAwait(false);
            var (status, response) = CandidateRecommendationEndpoints.Map(outcome);
            return Results.Json(response, statusCode: status);
        }
        finally { gate.Release(); }
    }

    private static async Task<IResult?> VerifyReadonlyAsync(ReviewedProofPromotionRequest request,
        ReviewedProofPromotionBinding binding, Func<CandidateRecommendationSnapshot> readState,
        IRecommendationProofSource proofs, Func<bool> mayRead, CancellationToken caller)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (!mayRead()) return Refuse("gaming_active", request.ExpectedGeneration);
            var initial = readState();
            if (initial.Generation != request.ExpectedGeneration) return Refuse("stale_generation", initial.Generation);
            if (initial.Pending is not null) return Refuse("pending_unreconciled", initial.Generation);
            var fresh = await proofs.CreateProofAsync(request.CandidateKey, request.ManagedFileName, budget.Token)
                .ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            if (fresh.Comparison.Disposition != CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
                || fresh.Proof is not { } proof || !binding.Matches(proof, request.ExpectedGeneration)
                || !proofs.IsPolicyCurrent(proof) || !proofs.IsSnapshotCurrent(proof))
                return Refuse("promotion_reviewed_proof_changed", request.ExpectedGeneration);
            if (!mayRead()) return Refuse("gaming_active", request.ExpectedGeneration);
            var current = readState();
            if (current.Generation != request.ExpectedGeneration) return Refuse("stale_generation", current.Generation);
            if (current.Pending is not null) return Refuse("pending_unreconciled", current.Generation);
            budget.Token.ThrowIfCancellationRequested();
            return null;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { return Refuse("promotion_reviewed_proof_unavailable", request.ExpectedGeneration); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        { return Refuse("promotion_reviewed_proof_unavailable", request.ExpectedGeneration); }
    }

    private static IResult Refuse(string reason, long generation)
    {
        var (status, response) = CandidateRecommendationEndpoints.Map(new(RecommendationTransitionResult.Refused, reason, generation));
        return Results.Json(response, statusCode: status);
    }
}
