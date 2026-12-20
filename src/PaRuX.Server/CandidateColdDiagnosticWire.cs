using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record CandidateColdJobStatus(string JobId, string CandidateKey, string Status,
    DateTime? StartedUtc, DateTime? CompletedUtc, string? CacheOutcome, int? Repetitions, string? ErrorCode)
{
    public string PerformanceRecipe => CandidateColdPerformanceRecipe.Id;
}

internal static class CandidateColdDiagnosticWire
{
    internal const string RecipeProperty = "performanceRecipe";

    internal static bool IsOwner(HttpContext context) =>
        !Tunnel.TunnelBoundaryMiddleware.IsTunnel(context) && DesktopOwnerRouteExtensions.IsDesktopOwner(context);

    internal static IResult Capability(CandidateEvaluationJobService jobs, HttpContext context)
    {
        if (!IsOwner(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        return jobs.SupportsColdDiagnostic
            ? Results.Ok(new { protocol = StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol,
                performanceRecipe = CandidateColdPerformanceRecipe.Id })
            : Results.Ok(new { protocol = StartCandidateEvaluationJobRequest.EvaluationOnlyProtocol });
    }

    internal static IResult Start(string key, JsonElement body, CandidateEvaluationJobService jobs, bool gamingMode,
        HttpContext context, JsonSerializerOptions json)
    {
        if (!IsOwner(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (gamingMode)
            return Results.Conflict(new { error = "AI paused by Gaming — Return to AI." });
        if (!TryDecode(body, json,
            out StartCandidateEvaluationJobRequest request, out bool coldDiagnostic))
            return Results.BadRequest(new { error = "invalid_candidate_evaluation_request" });
        if (coldDiagnostic) context.Response.Headers.CacheControl = "no-store";
        if (request.OtherFields is { Count: > 0 } || !ModelDiscoveryIdentity.IsSafeKey(key)
            || !ModelDownloadProvenanceManifestStore.IsSafeFileName(request.ManagedFileName)
            || (request.QualityProfileId is not null
                && !CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(request.QualityProfileId, out _)))
            return Results.BadRequest(new { error = "invalid_candidate_or_filename" });
        if (!request.TryResolveReviewedPublisherPin(out CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin))
            return Results.BadRequest(new { error = "invalid_candidate_reviewed_publisher_pin" });
        try
        {
            CandidateEvaluationStartResult result = jobs.TryStart(key, request.ManagedFileName,
                context.RequestAborted, request.QualityProfileId, reviewedPublisherPin, request.EvaluationOnly, coldDiagnostic);
            return result.Outcome switch
            {
                "Accepted" => Results.Accepted("/api/v1/models/evaluation-jobs/" + result.JobId
                    + (coldDiagnostic ? "/cold-diagnostic" : string.Empty),
                    new CandidateEvaluationJobAccepted { JobId = result.JobId! }),
                "GamingActive" => Results.Conflict(new { error = "AI paused by Gaming — Return to AI." }),
                "Busy" => Busy(),
                CandidateEvaluationJobService.OnBattery => Results.Conflict(new { error = CandidateEvaluationJobService.OnBattery }),
                CandidateEvaluationJobService.PowerUnknown => Results.Conflict(new { error = CandidateEvaluationJobService.PowerUnknown }),
                "NotFound" => Results.NotFound(new { error = "candidate_not_found" }),
                "LicenseEvidenceMissing" => Results.Conflict(new { error = "candidate_license_evidence_missing" }),
                "LicenseMetadataChanged" => Results.Conflict(new { error = "candidate_license_metadata_changed" }),
                "LicenseReviewRequired" => Results.Conflict(new { error = "candidate_license_review_required" }),
                "ProvenanceUnavailable" => Results.Conflict(new { error = "candidate_provenance_unavailable" }),
                GeneralChatPublisherPipeline.EvaluationRefusal =>
                    Results.Conflict(new { error = GeneralChatPublisherPipeline.EvaluationRefusal }),
                "ReviewedPinChanged" => Results.Conflict(new { error = "candidate_evaluation_reviewed_pin_changed" }),
                "Stopping" => Results.Json(new { error = "server_stopping" },
                    statusCode: StatusCodes.Status503ServiceUnavailable),
                "StorageUnavailable" => Results.Json(new { error = "evaluation_history_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable),
                _ => Results.BadRequest(new { error = "invalid_candidate_or_filename" })
            };
        }
        catch (InvalidDataException)
        {
            return Results.Conflict(new { error = "discovery_catalog_invalid" });
        }

        IResult Busy()
        {
            context.Response.Headers.RetryAfter = "5";
            return Results.Conflict(new { error = "evaluation_busy" });
        }
    }

    internal static IResult Observe(string id, CandidateEvaluationJobService jobs, HttpContext context, bool cancel)
    {
        if (!IsOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParseExact(id, "N", out Guid attemptId) || id != attemptId.ToString("N"))
            return Results.NotFound(new { error = "cold_attempt_unknown_or_interrupted" });
        try
        {
            return jobs.ObserveCold(attemptId, cancel) is { } status ? Results.Ok(status)
                : Results.NotFound(new { error = "cold_attempt_unknown_or_interrupted" });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Results.Json(new { error = "cold_receipt_history_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal static async Task<IResult> ReadHistoryAsync(string key, JsonElement body,
        CandidateEvaluationJobService jobs, CandidateEvidenceService evidence, CandidateColdReceiptStore store,
        HttpContext context, CancellationToken gamingCancellation)
    {
        if (!IsOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        if (!ModelDiscoveryIdentity.IsSafeKey(key) || !TryReadHistorySelection(body, out var request))
            return Results.BadRequest(new { error = "invalid_cold_history_selection" });

        using var scope = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, gamingCancellation);
        bool Current() => !scope.IsCancellationRequested && IsOwner(context) && jobs.ColdHistoryAllowed();
        if (!Current()) return Results.Ok(new CandidateColdHistoryResponse("diagnostic_unavailable"));
        try
        {
            CandidateColdHistoryResponse result = await evidence.ReadColdHistoryAsync(key, request, store, Current, scope.Token)
                .ConfigureAwait(false);
            context.RequestAborted.ThrowIfCancellationRequested();
            return Results.Ok(Current() ? result : new CandidateColdHistoryResponse("diagnostic_unavailable"));
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && gamingCancellation.IsCancellationRequested)
        { return Results.Ok(new CandidateColdHistoryResponse("diagnostic_unavailable")); }
    }

    internal static bool TryReadHistorySelection(JsonElement body, out CandidateColdHistoryRequest selection)
    {
        selection = null!;
        if (body.ValueKind != JsonValueKind.Object || body.GetPropertyCount() != 2
            || !body.TryGetProperty("managedFileName", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } file || !ExactTextModelProof.IsEligibleManagedFileName(file)
            || !body.TryGetProperty("pin", out var pin) || pin.ValueKind != JsonValueKind.Object || pin.GetPropertyCount() != 3
            || !pin.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.String
            || !pin.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String
            || !pin.TryGetProperty("sizeBytes", out var bytes) || bytes.ValueKind != JsonValueKind.Number
            || !bytes.TryGetInt64(out long size) || size is < 1 or > 16L * 1024 * 1024 * 1024)
            return false;
        var publisher = new CandidateEvaluationReviewedPublisherPin(revision.GetString()!, sha.GetString()!, size);
        if (!publisher.IsValid()) return false;
        selection = new(file, publisher);
        return true;
    }

    internal static bool TryDecode(JsonElement body, JsonSerializerOptions json,
        out StartCandidateEvaluationJobRequest request, out bool cold)
    {
        request = null!;
        cold = false;
        if (body.ValueKind != JsonValueKind.Object) return false;
        bool hasRecipe = body.EnumerateObject().Any(field =>
            string.Equals(field.Name, RecipeProperty, StringComparison.OrdinalIgnoreCase));
        if (hasRecipe)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in body.EnumerateObject())
            {
                if (!found.Add(property.Name) || property.Name is not (RecipeProperty or "managedFileName"
                    or "qualityProfileId" or "evaluationOnly" or "reviewedPublisherRevision"
                    or "reviewedPublisherSizeBytes" or "reviewedPublisherSha256"))
                    return false;
            }
            if (!body.TryGetProperty(RecipeProperty, out JsonElement recipe)
                || recipe.ValueKind != JsonValueKind.String || recipe.GetString() != CandidateColdPerformanceRecipe.Id
                || !body.TryGetProperty("evaluationOnly", out JsonElement evaluationOnly)
                || evaluationOnly.ValueKind != JsonValueKind.True
                || !body.TryGetProperty("qualityProfileId", out JsonElement qualityProfileId)
                || qualityProfileId.ValueKind != JsonValueKind.String
                || qualityProfileId.GetString() != CandidateEvaluationScope.GeneralChatQualityProfileId)
                return false;
        }
        try
        {
            request = body.Deserialize<StartCandidateEvaluationJobRequest>(json)!;
            if (request is null) return false;
            // Older Core rejects this extra field instead of silently running
            // its routine evaluation when given a cold diagnostic recipe.
            if (hasRecipe && request.OtherFields?.Remove(RecipeProperty) != true) return false;
            if (hasRecipe && !request.TryResolveReviewedPublisherPin(out _)) return false;
            cold = hasRecipe;
            return true;
        }
        catch (JsonException) { return false; }
    }
}
