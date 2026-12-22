using System.Net;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class CandidateUtilityEndpoints
{
    private const int MaximumSpeedReadRequestBytes = 1024;

    internal static void MapCandidateUtilityEndpoints(this WebApplication app)
    {
        // Explicit owner action only. A single managed file can be several GB; this lane does not queue scans.
        var speedReadGate = new SemaphoreSlim(1, 1);
        app.MapPost("/api/v1/models/candidate-utility/check-local-file",
            (CandidateEvidenceService evidence, LocalAiProcessManager process,
                HttpContext context, CancellationToken cancellationToken) => ReadLocalFileCheckAsync(
                    context, speedReadGate, evidence, () => process.GamingActive, cancellationToken));

        app.MapPost("/api/v1/models/candidate-utility/verified-speed",
            (CandidateEvidenceService evidence, ITextPerformanceRuntime runtime, LocalAiProcessManager process,
                HttpContext context, CancellationToken cancellationToken) => ReadVerifiedSpeedAsync(
                    context, speedReadGate, evidence, runtime, () => process.GamingActive, cancellationToken));

        app.MapPost("/api/v1/models/candidate-utility/prepared-evaluation",
            (CandidateEvidenceService evidence, CandidateUtilityPolicyStore policies, LocalAiProcessManager process,
                HttpContext context, CancellationToken cancellationToken) => ReadSingleCandidateEvidenceAsync(
                    context, speedReadGate, () => process.GamingActive, cancellationToken,
                    "invalid_prepared_evaluation_request", (selection, ct) => ReadPreparedEvaluationAsync(
                        selection, evidence, policies, ct)));

        app.MapPost("/api/v1/models/candidate-utility/measured-shortlist",
            (CandidateEvidenceService evidence, CandidateUtilityPolicyStore policies,
                ICandidateLaunchFenceSource fence, LocalAiProcessManager process, ModelDiscoveryService discovery,
                LocalRuntimeService runtime, HttpContext context, CancellationToken cancellationToken) => ReadMeasuredShortlistAsync(
                    context, speedReadGate, evidence, policies, fence, discovery, () => process.GamingActive,
                    () => runtime.GamingCancellationToken, cancellationToken));

        app.MapGet("/api/v1/models/candidate-utility/policy/context", async (
            CandidateUtilityPolicyCalibrationService calibration,
            LocalAiProcessManager process,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            string? qualityProfileId = context.Request.Query["qualityProfileId"].FirstOrDefault();
            // Actual-launch scopes are calibrated against the planned launch of the live incumbent model.
            CandidateUtilityPolicyContextResult result = await calibration.GetContextAsync(cancellationToken, qualityProfileId,
                    NullIfEmpty(process.GetActiveTextModelPath()))
                .ConfigureAwait(false);
            return result.Context is { } ready
                ? Results.Ok(ready)
                : Results.Json(new { error = "candidate_utility_calibration_context_unavailable", reasonCode = result.ReasonCode },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPut("/api/v1/models/candidate-utility/policy/configure", async (
            CandidateUtilityPolicyConfigurationRequest request,
            CandidateUtilityPolicyCalibrationService calibration,
            CandidateUtilityPolicyStore store,
            LocalAiProcessManager process,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            CandidateUtilityPolicyContextResult contextResult = await calibration.GetContextAsync(cancellationToken,
                    request.QualityProfileId, NullIfEmpty(process.GetActiveTextModelPath()))
                .ConfigureAwait(false);
            if (contextResult.Context is not { } current)
                return Results.Json(new
                {
                    error = "candidate_utility_calibration_context_unavailable",
                    reasonCode = contextResult.ReasonCode
                }, statusCode: StatusCodes.Status503ServiceUnavailable);
            if (!string.Equals(request.ContextFingerprint, current.ContextFingerprint, StringComparison.Ordinal))
                return Results.Json(new { error = "candidate_utility_calibration_context_changed" },
                    statusCode: StatusCodes.Status409Conflict);

            CandidateUtilityPolicyDefinition policy = CandidateUtilityPolicyCalibrationService.CreatePolicy(current, request);
            CandidateUtilityPolicyValidation validation = CandidateUtilityPolicyValidator.Validate(policy);
            if (validation.Readiness != CandidateUtilityPolicyReadiness.WellFormed)
                return Results.BadRequest(new { error = validation.ReasonCode, readiness = validation.Readiness.ToString() });
            try { return Results.Ok(ToPolicyResponse(store.Save(policy))); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "candidate_utility_policy_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapGet("/api/v1/models/candidate-utility/policy", (CandidateUtilityPolicyStore store, HttpContext context) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Ok(ToPolicyResponse(store.Load())); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "candidate_utility_policy_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPut("/api/v1/models/candidate-utility/policy", (HttpContext context) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(new { error = "candidate_utility_policy_requires_current_context" },
                statusCode: StatusCodes.Status410Gone);
        });

        app.MapDelete("/api/v1/models/candidate-utility/policy", (CandidateUtilityPolicyStore store, HttpContext context) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Ok(ToPolicyResponse(store.Save(null))); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "candidate_utility_policy_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPost("/api/v1/models/candidate-utility/compare", async (
            CandidateUtilityComparisonRequest request,
            CandidateUtilityPolicyStore policies,
            CandidateEvidenceService evidence,
            CandidateUtilityPolicyCalibrationService calibration,
            LocalAiProcessManager process,
            RuntimeManagerService runtime,
            LocalRuntimeService local,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            context.Response.Headers.CacheControl = "no-store";
            if (request.IncludeRecommendationProofWitness && process.GamingActive) return GamingConflict();
            CandidateUtilityPolicySnapshot policySnapshot;
            try { policySnapshot = policies.Load(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "candidate_utility_policy_unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            CandidateUtilityPolicyDefinition? policy = policySnapshot.Policy;
            if (policy is null)
                return Results.Ok(NoWinner("policy_not_configured", null));
            if (!CandidateEvaluationProfileCatalog.TryResolve(policy, out CandidateEvaluationProfileDefinition profile))
                return Results.Ok(NoWinner("unsupported_evidence_scope", policy.Capability));

            CandidateUtilityReviewedPublisherPin? reviewedPublisherPin =
                CandidateUtilityReviewedPublisherPin.FromRequest(request);
            if (reviewedPublisherPin is null)
                return Results.Ok(NoWinner("comparison_reviewed_pin_missing_or_invalid", policy.Capability));
            if (profile.ActualLaunchScope
                && !evidence.IsReviewedComparisonPublisherPinCurrent(request.CandidateKey, request.ManagedFileName, reviewedPublisherPin))
                return Results.Ok(NoWinner("comparison_reviewed_pin_changed", policy.Capability));

            // Actual-launch scopes: the Candidate's planned launch must be exactly the incumbent's planned launch,
            // otherwise the two cannot be compared under one AUTO configuration.
            string? candidatePath = profile.ActualLaunchScope && ModelDownloadProvenanceManifestStore.IsSafeFileName(request.ManagedFileName)
                ? Path.Combine(evidence.ModelsDirectory, request.ManagedFileName) : null;
            CandidatePairPositivePublication.Scope? reviewedPublication = profile.ActualLaunchScope
                ? new(process.GetVerifiedCurrentTextLaunchBinding(), ExecutionProfileStore.Current.RoutingRevision,
                    local.CaptureGamingEpochRetirement()) : null;
            string? incumbentPath = NullIfEmpty(process.GetActiveTextModelPath());
            CandidateEvidenceIdentity? expectedDecodeReference = profile.ActualLaunchScope
                ? evidence.TryCaptureDecodeReferenceIdentity(incumbentPath) : null;
            if (profile.ActualLaunchScope && (expectedDecodeReference is not { } exactReference
                || !evidence.IsReviewedComparisonPublisherPinCurrent(exactReference.CandidateKey, exactReference.ManagedFileName,
                    new(exactReference.LocalSha256, exactReference.SizeBytes))))
                return Results.Ok(NoWinner("active_model_file_unavailable", policy.Capability));

            CandidateUtilityPolicyCalibrationService.EvaluationScope scope = await calibration.ResolveScopeAsync(
                profile, candidatePath, cancellationToken).ConfigureAwait(false);
            if (scope.Quality is not { } quality || scope.Performance is not { } performance)
                return Results.Ok(NoWinner(scope.ReasonCode, policy.Capability));
            CandidateUtilityPolicyCalibrationService.EvaluationScope? incumbentScope = null;
            if (profile.ActualLaunchScope)
            {
                incumbentScope = await calibration.ResolveScopeAsync(profile, incumbentPath, cancellationToken)
                    .ConfigureAwait(false);
                if (incumbentScope.Quality is null
                    || !CandidateUtilityPolicyCalibrationService.SameExecutionEnvironment(quality.Environment, incumbentScope.Quality.Environment))
                    return Results.Ok(NoWinner("comparison_launch_not_comparable", policy.Capability));
            }

            CandidateProofIdentity? expectedChallenger = request.IncludeRecommendationProofWitness
                && evidence.TryCaptureProvenanceSnapshot(request.CandidateKey, request.ManagedFileName) is { } snapshot
                ? CandidateProofIdentity.From(snapshot) : null;
            var activeSource = new ActiveTextModelIdentitySource(process, runtime);
            CandidateUtilityComparisonResult result = await evidence.CompareCandidateToActiveReferenceCandidateAsync(
                policy,
                request.CandidateKey,
                request.ManagedFileName,
                quality.Environment,
                performance.Environment,
                activeSource, cancellationToken, expectedDecodeReferencePath: incumbentPath,
                expectedDecodeReference: expectedDecodeReference,
                reviewedPublisherPin: reviewedPublisherPin).ConfigureAwait(false);
            CandidateUtilityPolicySnapshot currentPolicy;
            try { currentPolicy = policies.Load(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return Results.Ok(NoWinner("candidate_utility_policy_unavailable", policy.Capability)); }
            if (currentPolicy.Policy is null || !SamePolicy(policy, currentPolicy.Policy))
                return Results.Ok(NoWinner("comparison_policy_changed_during_comparison", policy.Capability));

            CandidateUtilityPolicyCalibrationService.EvaluationScope after = await calibration.ResolveScopeAsync(
                profile, candidatePath, cancellationToken).ConfigureAwait(false);
            if (!SameRuntimeScope(quality, after.Quality) || !SameRuntimeScope(performance, after.Performance))
                return Results.Ok(NoWinner("comparison_environment_changed_during_comparison", policy.Capability));

            if (!evidence.IsReviewedComparisonPublisherPinCurrent(request.CandidateKey, request.ManagedFileName,
                    reviewedPublisherPin))
                return Results.Ok(NoWinner("comparison_reviewed_pin_changed", policy.Capability));

            bool policyMarginMet = result.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin;
            if (profile.ActualLaunchScope && (policyMarginMet || result.DecodeSpeed is not null || result.EvidenceRecovery is not null)
                && (expectedDecodeReference is not { } previouslyReviewed
                    || !ReferenceCurrent(CandidateProofIdentity.From(previouslyReviewed))))
                return Results.Ok(NoWinner("active_runtime_changed_during_comparison", policy.Capability));
            CandidatePairRecommendationProofWitness? witness = null;
            bool proofReadBusy = false;
            if (request.IncludeRecommendationProofWitness && policyMarginMet
                && profile.Capability == CandidateEvaluationScope.GeneralChatCapability
                && !process.GamingActive && expectedChallenger is not null
                && result.VerifiedActiveReference is { } expectedReference
                && context.RequestServices.GetService<IRecommendationProofSource>() is { } proofSource)
            {
                proofReadBusy = !speedReadGate.Wait(0, cancellationToken);
                if (!proofReadBusy)
                {
                    try
                    {
                        witness = await CandidatePairProofWitnessRead.ReadAsync(request, reviewedPublisherPin, expectedChallenger,
                            expectedReference, CandidateUtilityProofDigest.Policy(policy), CandidateProofEnvironment.From(quality.Environment),
                            CandidateProofEnvironment.From(performance.Environment), proofSource, activeSource, incumbentPath!,
                            () => !process.GamingActive, cancellationToken).ConfigureAwait(false);
                    }
                    finally { speedReadGate.Release(); }
                }
            }

            var response = new CandidateUtilityComparisonResponse(
                result.Disposition.ToString(),
                result.ReasonCode,
                policy.Capability,
                RequiresHumanReview: true,
                IsRecommendation: false,
                PromotionPerformed: false,
                RoutingChanged: false,
                Interpretation: policyMarginMet
                    ? "configured_policy_margin_met_requires_human_review"
                    : "no_candidate_recommendation",
                ManualPinReason: profile.ActualLaunchScope
                    ? ManualSelectionGate.GetUserPinReason(profile.RouteRole!, profile.AutoProfile!) : null,
                DecodeSpeed: evidence.ReadCurrentComparisonDecodeSpeed(result, cancellationToken))
            {
                ReviewedPublisherPin = reviewedPublisherPin,
                EvidenceRecovery = result.EvidenceRecovery
            };
            CandidateUtilityComparisonResponse observed = CandidatePairProofWitnessRead.Attach(response,
                request.IncludeRecommendationProofWitness, witness, proofReadBusy);
            bool PolicyCurrent()
            {
                try { return policies.Load().Policy is { } current && SamePolicy(policy, current); }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                { return false; }
            }
            bool ReferenceCurrent(CandidateProofIdentity reference) =>
                evidence.TryCaptureDecodeReferenceIdentity(incumbentPath) is { } liveReference
                && CandidateProofIdentity.From(liveReference) == reference
                && evidence.IsReviewedComparisonPublisherPinCurrent(reference.CandidateKey, reference.ManagedFileName,
                    new CandidateUtilityReviewedPublisherPin(reference.LocalSha256, reference.SizeBytes));

            return Results.Ok(CandidatePairPositivePublication.AtPublication(observed, reviewedPublication,
                expectedDecodeReference is null ? null : CandidateProofIdentity.From(expectedDecodeReference),
                result.VerifiedActiveReference, incumbentPath, quality.Environment.ConfigurationFingerprint,
                process.GetVerifiedCurrentTextLaunchBinding, () => ExecutionProfileStore.Current.RoutingRevision,
                () => process.GamingActive, () => IsDesktopLoopbackOwner(context), PolicyCurrent,
                () => evidence.IsReviewedComparisonPublisherPinCurrent(request.CandidateKey, request.ManagedFileName, reviewedPublisherPin),
                ReferenceCurrent, () => observed is { Disposition: "NoWinner", DecodeSpeed: { } speed }
                    ? evidence.ReadCurrentComparisonDecodeSpeed(result, cancellationToken) == speed
                    : evidence.IsCurrentPositiveComparisonEvidence(result, cancellationToken),
                activeSource, cancellationToken));
        });
    }

    private static async Task<IResult> ReadMeasuredShortlistAsync(HttpContext context, SemaphoreSlim gate,
        CandidateEvidenceService evidence, CandidateUtilityPolicyStore policies, ICandidateLaunchFenceSource fence,
        ModelDiscoveryService discovery, Func<bool> isGamingActive, Func<CancellationToken> captureGamingEpoch,
        CancellationToken caller)
    {
        if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        // Retiring the authorized request's exact runtime epoch is permanent.
        // Marker polling is independent: a quick Gaming on/off must not make
        // a comparison from before the transition publishable again.
        CancellationToken gamingEpoch = captureGamingEpoch();
        if (isGamingActive() || gamingEpoch.IsCancellationRequested) return GamingConflict();
        bool trending = context.Request.QueryString.HasValue;
        if (trending && (context.Request.Query.Count != 1 || !context.Request.Query.TryGetValue("cohort", out var cohort)
                        || cohort.Count != 1 || !string.Equals(cohort[0], "trending", StringComparison.Ordinal)))
            return Results.BadRequest(new { error = "invalid_measured_shortlist" });
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        const int maxRequestBytes = 2048;
        if (context.Request.ContentLength > maxRequestBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (!gate.Wait(0, caller))
            return Results.Json(new { error = "verified_speed_read_busy" }, statusCode: StatusCodes.Status429TooManyRequests);

        try
        {
            using var work = CancellationTokenSource.CreateLinkedTokenSource(caller);
            using var stopMonitoring = new CancellationTokenSource();
            using var gaming = new CancellationTokenSource();
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(work.Token, gaming.Token, gamingEpoch);
            work.CancelAfter(TimeSpan.FromSeconds(30));
            Task monitor = CancelOnGamingAsync(isGamingActive, gaming, stopMonitoring.Token);
            IResult result;
            try
            {
                result = await ReadMeasuredShortlistCoreAsync(context, evidence, policies, fence, maxRequestBytes,
                    trending ? () => discovery.GetCatalog() : null, combined.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested && combined.IsCancellationRequested)
            { result = Results.Ok(CandidateMeasuredShortlistResult.Refuse("shortlist_time_budget_exceeded")); }
            finally
            {
                await stopMonitoring.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
            caller.ThrowIfCancellationRequested();
            if (gaming.IsCancellationRequested || isGamingActive() || gamingEpoch.IsCancellationRequested) return GamingConflict();
            return work.IsCancellationRequested
                ? Results.Ok(CandidateMeasuredShortlistResult.Refuse("shortlist_time_budget_exceeded")) : result;
        }
        finally { gate.Release(); }
    }

    private static async Task<IResult> ReadMeasuredShortlistCoreAsync(HttpContext context,
        CandidateEvidenceService evidence, CandidateUtilityPolicyStore policies, ICandidateLaunchFenceSource fence,
        int maxRequestBytes, Func<ModelDiscoveryCatalog>? readTrendingCatalog, CancellationToken ct)
    {
        var selection = new List<CandidateUtilityComparisonRequest>(2);
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (var body = new BoundedReadStream(context.Request.Body, maxRequestBytes))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                using JsonDocument document = await JsonDocument.ParseAsync(body,
                    new JsonDocumentOptions { MaxDepth = 3 }, budget.Token).ConfigureAwait(false);
                if (document.RootElement.ValueKind != JsonValueKind.Array
                    || document.RootElement.GetArrayLength() is not (1 or 2))
                    return Results.BadRequest(new { error = "invalid_measured_shortlist" });
                foreach (JsonElement item in document.RootElement.EnumerateArray())
                {
                    if (!TryReadEvidenceSelection(item, out var selected, allowPublisherPin: true))
                        return Results.BadRequest(new { error = "invalid_measured_shortlist" });
                    selection.Add(selected);
                }
            }
            catch (JsonException)
            { return Results.BadRequest(new { error = "invalid_measured_shortlist" }); }
            catch (InvalidDataException)
            { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            { return Results.StatusCode(StatusCodes.Status408RequestTimeout); }
        }
        if (!CandidateEvidenceService.ValidShortlistSelection(selection))
            return Results.BadRequest(new { error = "invalid_measured_shortlist" });

        CandidateTrendingShortlist? TrendingSnapshot()
        {
            ct.ThrowIfCancellationRequested();
            try { return CandidateTrendingShortlist.Capture(readTrendingCatalog!(), selection, DateTime.UtcNow); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return null; }
        }
        CandidateTrendingShortlist? trending = readTrendingCatalog is null ? null : TrendingSnapshot();
        if (readTrendingCatalog is not null && trending is null)
            return Results.Ok(CandidateMeasuredShortlistResult.Refuse("not_current_trending_cohort"));

        CandidateUtilityPolicyDefinition? policy;
        try { policy = policies.Load().Policy; }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return Results.Ok(CandidateMeasuredShortlistResult.Refuse("candidate_utility_policy_unavailable")); }
        bool PolicyStillCurrent() => policy is not null && policies.Load().Policy is { } current && SamePolicy(policy, current);
        CandidateMeasuredShortlistResult result = await evidence.ReadMeasuredShortlistAsync(policy, selection, fence, ct,
            PolicyStillCurrent, trending).ConfigureAwait(false);
        if (trending is not null && !trending.SameAs(TrendingSnapshot()))
            result = CandidateMeasuredShortlistResult.Refuse("trending_cohort_changed");
        return Results.Ok(result);
    }

    private static bool TryReadEvidenceSelection(JsonElement element,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CandidateUtilityComparisonRequest? selected,
        bool allowPublisherPin = false)
    {
        selected = null;
        if (element.ValueKind != JsonValueKind.Object) return false;
        string? key = null, file = null, sha = null;
        long? size = null;
        try
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                JsonElement value = property.Value;
                if (key is null && property.NameEquals("candidateKey") && value.ValueKind == JsonValueKind.String) key = value.GetString();
                else if (file is null && property.NameEquals("managedFileName") && value.ValueKind == JsonValueKind.String) file = value.GetString();
                else if (allowPublisherPin && sha is null && property.NameEquals("reviewedPublisherSha256")
                    && value.ValueKind == JsonValueKind.String) sha = value.GetString();
                else if (allowPublisherPin && size is null && property.NameEquals("reviewedPublisherSizeBytes")
                    && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long bytes)) size = bytes;
                else return false;
            }
        }
        // JSON framing can be valid even when a string has an unmatched surrogate.
        catch (InvalidOperationException) { return false; }
        if (key is null || file is null) return false;
        selected = new(key, file) { ReviewedPublisherSha256 = sha, ReviewedPublisherSizeBytes = size };
        return true;
    }

    private static async Task<IResult> ReadPreparedEvaluationAsync(CandidateUtilityComparisonRequest selection,
        CandidateEvidenceService evidence, CandidateUtilityPolicyStore policies, CancellationToken ct)
    {
        try
        {
            CandidateUtilityPolicyDefinition? ReadPolicy() =>
                CandidateUtilityPolicyStore.TryWithGate(() => policies.Load().Policy);
            CandidateUtilityPolicyDefinition? requested = ReadPolicy();
            bool PolicyStillCurrent() => requested is not null && ReadPolicy() is { } live
                && SamePolicy(requested, live);
            CandidatePreparedEvaluation? observation = await evidence.ReadPreparedEvaluationAsync(
                selection, requested, PolicyStillCurrent, ct).ConfigureAwait(false);
            if (observation is not null && PolicyStillCurrent())
                return Results.Ok(new CandidatePreparedEvaluationRead("observed",
                    CandidatePreparedEvaluationRead.SavedEvidenceScope,
                    CandidatePreparedEvaluationRead.Digest(requested!), observation));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        ct.ThrowIfCancellationRequested();
        return Results.Ok(new { status = "unavailable" });
    }

    internal static Task<IResult> ReadLocalFileCheckAsync(HttpContext context, SemaphoreSlim gate,
        CandidateEvidenceService evidence, Func<bool> isGamingActive, CancellationToken cancellationToken) =>
        ReadSingleCandidateEvidenceAsync(context, gate, isGamingActive, cancellationToken,
            "invalid_candidate_file_check_request", async (selection, ct) =>
                Results.Ok(new { status = await evidence.CheckReviewedStandardFileAsync(selection, ct)
                    .ConfigureAwait(false) }));

    private static async Task<IResult> ReadVerifiedSpeedAsync(HttpContext context, SemaphoreSlim gate,
        CandidateEvidenceService evidence, ITextPerformanceRuntime runtime, Func<bool> isGamingActive,
        CancellationToken cancellationToken)
        => await ReadSingleCandidateEvidenceAsync(context, gate, isGamingActive, cancellationToken,
            "invalid_verified_speed_request", async (selection, ct) =>
            {
                CandidateDecodeSpeedObservation? observation = await evidence.TryReadVerifiedDecodeSpeedAsync(
                    selection.CandidateKey, selection.ManagedFileName, selection.ReviewedPublisherSha256!,
                    selection.ReviewedPublisherSizeBytes!.Value, runtime, ct).ConfigureAwait(false);
                return observation is null
                    ? Results.Ok(new { status = "unavailable" })
                    : Results.Ok(new { status = observation.Status, observation });
            }).ConfigureAwait(false);

    private static async Task<IResult> ReadSingleCandidateEvidenceAsync(HttpContext context, SemaphoreSlim gate,
        Func<bool> isGamingActive, CancellationToken cancellationToken, string invalidRequestCode,
        Func<CandidateUtilityComparisonRequest, CancellationToken, Task<IResult>> read)
    {
        if (!IsDesktopLoopbackOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        if (isGamingActive()) return GamingConflict();
        if (context.Request.QueryString.HasValue)
            return Results.BadRequest(new { error = invalidRequestCode });
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > MaximumSpeedReadRequestBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (!gate.Wait(0, cancellationToken))
            return Results.Json(new { error = "verified_speed_read_busy" },
                statusCode: StatusCodes.Status429TooManyRequests);

        try
        {
            CandidateUtilityComparisonRequest? selected;
            using (var inputBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var body = new BoundedReadStream(context.Request.Body, MaximumSpeedReadRequestBytes))
            {
                inputBudget.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    using JsonDocument document = await JsonDocument.ParseAsync(body,
                        new JsonDocumentOptions { MaxDepth = 3 }, inputBudget.Token).ConfigureAwait(false);
                    if (!TryReadEvidenceSelection(document.RootElement, out selected, allowPublisherPin: true))
                        return Results.BadRequest(new { error = invalidRequestCode });
                }
                catch (JsonException)
                {
                    return Results.BadRequest(new { error = invalidRequestCode });
                }
                catch (InvalidDataException)
                {
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                    && inputBudget.IsCancellationRequested)
                {
                    return Results.StatusCode(StatusCodes.Status408RequestTimeout);
                }
            }

            if (selected.ReviewedPublisherSha256 is null
                || selected.ReviewedPublisherSizeBytes is null
                || !CandidateEvidenceService.ValidShortlistSelection([selected]))
                return Results.BadRequest(new { error = invalidRequestCode });
            if (isGamingActive()) return GamingConflict();

            using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var stopMonitoring = new CancellationTokenSource();
            Task monitor = CancelOnGamingAsync(isGamingActive, work, stopMonitoring.Token);
            IResult result;
            try
            {
                result = await read(selected, work.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                && work.IsCancellationRequested)
            {
                return GamingConflict();
            }
            finally
            {
                await stopMonitoring.CancelAsync().ConfigureAwait(false);
                await monitor.ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (work.IsCancellationRequested || isGamingActive()) return GamingConflict();
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task CancelOnGamingAsync(Func<bool> isGamingActive, CancellationTokenSource work,
        CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                if (!isGamingActive()) continue;
                await work.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static IResult GamingConflict() => Results.Conflict(new { error = "gaming_active" });

    private static bool SamePolicy(CandidateUtilityPolicyDefinition expected,
        CandidateUtilityPolicyDefinition current) =>
        string.Equals(System.Text.Json.JsonSerializer.Serialize(expected),
            System.Text.Json.JsonSerializer.Serialize(current), StringComparison.Ordinal);

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool SameRuntimeScope(TextQualityRuntimeSpec expected, TextQualityRuntimeSpec? current) =>
        current is not null
        && string.Equals(expected.Executable, current.Executable, StringComparison.OrdinalIgnoreCase)
        && string.Equals(expected.Backend, current.Backend, StringComparison.Ordinal)
        && SameEnvironment(expected.Environment, current.Environment);

    private static bool SameEnvironment(CandidateEvaluationEnvironment? expected,
        CandidateEvaluationEnvironment? current) =>
        CandidateEvidenceStore.ValidEnvironment(expected)
        && CandidateEvidenceStore.ValidEnvironment(current)
        && expected!.HardwareFingerprint == current!.HardwareFingerprint
        && expected.RuntimeFingerprint == current.RuntimeFingerprint
        && expected.BinaryFingerprint == current.BinaryFingerprint
        && expected.ConfigurationFingerprint == current.ConfigurationFingerprint
        && expected.WorkloadFingerprint == current.WorkloadFingerprint;

    internal static bool IsDesktopLoopbackOwner(HttpContext context)
    {
        IPAddress? remoteAddress = context.Connection.RemoteIpAddress;
        return remoteAddress is not null
            && IPAddress.IsLoopback(remoteAddress)
            && string.Equals(context.Items["PaRuXOwner"] as string, "desktop", StringComparison.Ordinal);
    }

    private static CandidateUtilityPolicyStatus ToPolicyResponse(CandidateUtilityPolicySnapshot snapshot) =>
        new(snapshot.Policy is not null, snapshot.Validation.Readiness.ToString(),
            snapshot.Validation.ReasonCode, snapshot.Policy);

    private static CandidateUtilityComparisonResponse NoWinner(string reasonCode, string? capability) => new(
        CandidateUtilityComparisonDisposition.NoWinner.ToString(),
        reasonCode,
        capability,
        RequiresHumanReview: true,
        IsRecommendation: false,
        PromotionPerformed: false,
        RoutingChanged: false,
        Interpretation: "no_candidate_recommendation");
}
