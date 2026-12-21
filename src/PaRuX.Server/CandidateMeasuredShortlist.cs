using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record CandidateMatchedLatency(
    int Repetitions, double MeanTimeToFirstTokenMilliseconds, double MeanCompletionMilliseconds);

internal sealed record CandidateMeasuredShortlistItem(string CandidateKey, bool Reference,
    double DecodeTokensPerSecond, DateTimeOffset MeasuredUtc, bool MeetsPolicyMargin)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateUtilityReviewedPublisherPin? ReviewedPublisherPin { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UnmetLatencyMargin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateMatchedLatency? MatchedLatency { get; init; }
}

internal sealed record CandidateMeasuredShortlistResult(string Disposition, string ReasonCode,
    IReadOnlyList<CandidateMeasuredShortlistItem> Items, DateTimeOffset? VerifiedUtc = null,
    string? WorkloadId = null, int? WorkloadVersion = null, string? ReviewCandidateKey = null)
{
    public CandidateComparisonEvidenceRecovery? EvidenceRecovery { get; init; }
    public string? EvidenceRecoveryChallengerKey { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CandidateShortlistEvidenceGap>? EvidenceRecoveryItems { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateMeasuredRuntime? HistoricalRuntime { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EnvironmentDiagnostic { get; init; }

    internal static CandidateMeasuredShortlistResult Refuse(string reason) => new("NoWinner", reason, []);

    internal static CandidateMeasuredShortlistResult RefuseWithoutDecode(
        CandidateUtilityComparisonResult comparison, string challengerKey)
    {
        // A latency-qualified pair still needs a comparable decode rate before
        // the shortlist may rank it. Do not publish a positive reason with NoWinner.
        string reason = comparison.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
            ? "shortlist_decode_measurement_unavailable" : comparison.ReasonCode;
        return Refuse(reason) with
        {
            EvidenceRecovery = comparison.EvidenceRecovery,
            EvidenceRecoveryChallengerKey = comparison.EvidenceRecovery?.Side is "challenger" or "both"
                ? challengerKey : null
        };
    }
}

internal sealed partial class CandidateEvidenceService
{
    private const long ShortlistMaximumAggregateBytes = 16L * 1024 * 1024 * 1024;

    internal static CandidateMeasuredRuntime? ReadShortlistHistoricalRuntime(CandidateProofEnvironment quality,
        CandidateProofEnvironment performance, TextLaunchDescriptor launch, CandidateLaunchHost? host)
    {
        if (host is null || host.Backend is not ("text-cuda" or "text-vulkan")
            || launch.Backend != host.Backend || quality.RuntimeFingerprint != host.RuntimeFingerprint
            || performance.RuntimeFingerprint != host.RuntimeFingerprint
            || !CandidateLaunchScope.Check(quality, performance, launch, launch.ModelPath, host).Admissible)
            return null;
        string prefix = host.Backend + ":b";
        if (!host.RuntimeFingerprint.StartsWith(prefix, StringComparison.Ordinal)) return null;
        ReadOnlySpan<char> digits = host.RuntimeFingerprint.AsSpan(prefix.Length);
        if (digits.Length is < 1 or > 9 || digits[0] == '0') return null;
        int build = 0;
        foreach (char digit in digits)
        {
            if (!char.IsAsciiDigit(digit)) return null;
            build = build * 10 + digit - '0';
        }
        // Only a bounded build number and known backend leave this scope. The
        // fingerprint, binary manifest, host and file identities remain private.
        return new(host.Backend, build);
    }


    internal static bool ValidShortlistSelection(IReadOnlyList<CandidateUtilityComparisonRequest> selection) =>
        selection.Count is 1 or 2
        && selection.All(item => ModelDiscoveryIdentity.IsSafeKey(item.CandidateKey)
            && IsSingleSpeedModelFile(item.ManagedFileName)
            && (item is { ReviewedPublisherSha256: null, ReviewedPublisherSizeBytes: null }
                || (item.ReviewedPublisherSizeBytes is > 0 && item.ReviewedPublisherSha256 is { Length: 64 } sha
                    && ModelDiscoveryIdentity.NormalizeSha256(sha) == sha)))
        && selection.Select(item => item.CandidateKey).Distinct(StringComparer.Ordinal).Count() == selection.Count
        && selection.Select(item => item.ManagedFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == selection.Count;

    private bool IsStandardShortlistChallenger(CandidateEvidenceIdentity identity)
    {
        // A previously acknowledged custom licence or a manually installed model can
        // still be reviewed individually; neither is a default shortlist candidate.
        ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item =>
            item.Key == identity.CandidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
        return candidate is not null
            && GeneralChatPublisherPipeline.AllowsGeneralChat(candidate.DeclaredPipelineTag)
            && ModelLaneClassifier.Assign(candidate.RepoId, identity.ManagedFileName, candidate.DeclaredTags).Lane
                == ModelLaneClassifier.Standard
            && !ModelLicenseReviewRules.RequiresReview(candidate.DeclaredLicense, metadataRetrieved: true);
    }

    /// <summary>Point-in-time, read-only proof over one cohort. Never launches, writes or reserves
    /// promotion. The caller applies a single-flight deadline and request/Gaming cancellation.</summary>
    internal async Task<CandidateMeasuredShortlistResult> ReadMeasuredShortlistAsync(
        CandidateUtilityPolicyDefinition? policy, IReadOnlyList<CandidateUtilityComparisonRequest> selection,
        ICandidateLaunchFenceSource fence, CancellationToken ct, Func<bool> scopeStillCurrent,
        CandidateTrendingShortlist? trending = null)
    {
        if (!ValidShortlistSelection(selection)) return CandidateMeasuredShortlistResult.Refuse("invalid_selection");
        if (selection.Any(item => item.ReviewedPublisherSha256 is null))
            return CandidateMeasuredShortlistResult.Refuse("shortlist_reviewed_pin_missing");
        CandidateUtilityPolicyValidation validation = CandidateUtilityPolicyValidator.Validate(policy);
        if (validation.Readiness != CandidateUtilityPolicyReadiness.WellFormed)
            return CandidateMeasuredShortlistResult.Refuse(validation.ReasonCode);
        if (!CandidateEvaluationProfileCatalog.TryResolve(policy!, out CandidateEvaluationProfileDefinition profile)
            || !profile.ActualLaunchScope)
            return CandidateMeasuredShortlistResult.Refuse("unsupported_evidence_scope");

        CandidateEvaluationEnvironment Environment(string workload) => new()
        {
            HardwareFingerprint = policy!.HardwareFingerprint!,
            RuntimeFingerprint = policy.RuntimeFingerprint!,
            BinaryFingerprint = policy.BinaryFingerprint!,
            ConfigurationFingerprint = policy.ConfigurationFingerprint!,
            WorkloadFingerprint = workload
        };
        CandidateEvaluationEnvironment quality = Environment(profile.QualityWorkloadFingerprint);
        CandidateEvaluationEnvironment performance = Environment(profile.PerformanceWorkloadFingerprint);
        CandidateProofEnvironment qualityScope = CandidateProofEnvironment.From(quality);
        CandidateProofEnvironment performanceScope = CandidateProofEnvironment.From(performance);
        if (!HasCanonicalDigest(quality.HardwareFingerprint, EvaluationHardwareFingerprint.CurrentPrefix)
            || !HasCanonicalDigest(quality.BinaryFingerprint, RuntimeDependencyFingerprint.Prefix))
            return CandidateMeasuredShortlistResult.Refuse("comparison_environment_not_exact");

        var leases = new List<CandidateEvidenceIdentityReadLease>(selection.Count + 1);
        try
        {
            ct.ThrowIfCancellationRequested();
            // One cohort must use one execution-profile epoch. A profile restored
            // during a later model plan is not evidence that the earlier plan was current.
            long routingRevision = _readRoutingRevision();
            if (fence is not ICandidateShortlistLaunchFenceSource exactFence
                || exactFence.ReadVerifiedLaunch() is not { Descriptor: { } live } launch)
                return CandidateMeasuredShortlistResult.Refuse("active_reference_unavailable");
            CandidateEvidenceIdentity? incumbent = TryCaptureDecodeReferenceIdentity(live.ModelPath);
            if (incumbent is null || !IsSingleSpeedModelFile(incumbent.ManagedFileName)
                || !fence.IsLiveExactModel(live.ModelPath, incumbent.LocalSha256))
                return CandidateMeasuredShortlistResult.Refuse("active_reference_unavailable");

            var identities = new List<CandidateEvidenceIdentity>(selection.Count + 1) { incumbent };
            foreach (CandidateUtilityComparisonRequest item in selection)
            {
                if (TryCaptureProvenanceSnapshot(item.CandidateKey, item.ManagedFileName) is not { } identity)
                    return CandidateMeasuredShortlistResult.Refuse("installed_candidate_unavailable");
                // The revision-derived key omits publisher bytes. Do not evaluate a corrected
                // or replaced pin merely because the revision and managed filename still match.
                if (identity.LocalSha256 != item.ReviewedPublisherSha256 || identity.SizeBytes != item.ReviewedPublisherSizeBytes)
                    return CandidateMeasuredShortlistResult.Refuse("shortlist_reviewed_pin_changed");
                // Matching keys and pre/post catalogues are not enough: never compare a pin from
                // an intermediate catalogue epoch to the approved Trending publisher observation.
                if (trending is not null && !trending.Attests(identity))
                    return CandidateMeasuredShortlistResult.Refuse("trending_publisher_pin_mismatch");
                if (!IsStandardShortlistChallenger(identity))
                    return CandidateMeasuredShortlistResult.Refuse("shortlist_requires_standard_candidate");
                identities.Add(identity);
            }
            if (identities.Select(item => item.CandidateKey).Distinct(StringComparer.Ordinal).Count() != identities.Count
                || identities.Select(item => item.LocalSha256).Distinct(StringComparer.Ordinal).Count() != identities.Count)
                return CandidateMeasuredShortlistResult.Refuse("candidate_and_reference_are_not_distinct");

            long remaining = ShortlistMaximumAggregateBytes;
            foreach (CandidateEvidenceIdentity identity in identities)
            {
                if (identity.SizeBytes <= 0 || identity.SizeBytes > remaining)
                    return CandidateMeasuredShortlistResult.Refuse("shortlist_byte_budget_exceeded");
                remaining -= identity.SizeBytes;
                if (!HasVerifiedPublisherPin(identity))
                    return CandidateMeasuredShortlistResult.Refuse("publisher_pin_unavailable");
            }

            // Evaluate one immutable ledger snapshot before hashing any of the selected model files.
            CandidateEvidenceLedger ledger = _ledger.Load();
            DateTime observed = _utcNow();
            if (observed.Kind != DateTimeKind.Utc)
                return CandidateMeasuredShortlistResult.Refuse("measurement_time_inconsistent");
            if (trending is not null && !trending.IsCurrent(observed))
                return CandidateMeasuredShortlistResult.Refuse("not_current_trending_cohort");
            // At the cap the bounded ledger cannot attest that all relevant earlier attempts
            // are still present. More measurement runs cannot restore that accounting.
            bool IsReviewedSubject(CandidateEvidenceIdentity identity) =>
                identities.Any(reviewed => SameIdentity(identity, reviewed));
            string? ledgerDigest = CaptureComparisonLedgerDigest(ledger, qualityScope, performanceScope, IsReviewedSubject);
            if (ledgerDigest is null)
                return CandidateMeasuredShortlistResult.Refuse("comparison_ledger_retention_limit");
            var subjects = new List<CandidateUtilityComparisonSubject>(identities.Count);
            foreach (CandidateEvidenceIdentity identity in identities)
            {
                CandidateQualityReliabilityCohort cohort = BuildQualityReliabilityCohort(identity, quality,
                    policy!.MinimumQualityPassRateBasisPoints!.Value, policy.MinimumQualityRunCount!.Value, ledger);
                CandidateQualityEvidence[] attempts = ProofQualityAttempts(ledger, identity, profile, quality);
                // Only verify the accounting here. A complete but too-small cohort must reach
                // the evaluator so its NoWinner can identify exactly which side needs more runs.
                // Proof construction still requires the separate minimum-run gate.
                if (!QualityAttemptsAreAccountedFor(attempts, cohort) || attempts.Any(item => item.RecordedUtc > observed))
                    return CandidateMeasuredShortlistResult.Refuse("quality_evidence_incomplete_or_incomparable");
                var measurement = FindComparisonPerformance(ledger, identity, policy, performance);
                if (measurement.Evidence is { } record && record.RecordedUtc > observed)
                    return CandidateMeasuredShortlistResult.Refuse("measurement_time_inconsistent");
                subjects.Add(new(identity, cohort, measurement.Evidence, measurement.Complete));
            }

            var rows = new List<CandidateMeasuredShortlistItem>(identities.Count);
            var gaps = new List<CandidateShortlistEvidenceGap>(selection.Count);
            CandidateMeasuredShortlistResult? deferredRecovery = null;
            foreach (CandidateUtilityComparisonSubject candidate in subjects.Skip(1))
            {
                CandidateUtilityComparisonResult comparison = CandidateUtilityComparisonEvaluator.Compare(policy,
                    candidate, subjects[0], new DateTimeOffset(observed));
                if (comparison.DecodeSpeed is not { } speed)
                {
                    var refusal = CandidateMeasuredShortlistResult.RefuseWithoutDecode(comparison, candidate.Identity.CandidateKey);
                    // An actionable rerun hint names evidence for the current
                    // host and exact reviewed files. Even a single challenger
                    // must finish attestation before exposing that hint. A fixed
                    // refusal still overrides provisional guidance in either pair.
                    if (refusal.EvidenceRecovery is not { } recovery)
                        return refusal;
                    deferredRecovery ??= refusal;
                    gaps.Add(new(candidate.Identity.CandidateKey,
                        new(candidate.Identity.LocalSha256, candidate.Identity.SizeBytes), refusal.ReasonCode, recovery));
                    continue;
                }
                if (rows.Count == 0)
                    rows.Add(new(incumbent.CandidateKey, true, speed.ReferenceTokensPerSecond, speed.ReferenceRecordedUtc, false)
                    { MatchedLatency = comparison.ReferenceLatency });
                rows.Add(new(candidate.Identity.CandidateKey, false, speed.CandidateTokensPerSecond, speed.CandidateRecordedUtc,
                    comparison.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin)
                {
                    ReviewedPublisherPin = new(candidate.Identity.LocalSha256, candidate.Identity.SizeBytes),
                    UnmetLatencyMargin = speed.UnmetLatencyMargin,
                    MatchedLatency = comparison.ChallengerLatency
                });
            }

            // Every ranked row already matched the same incumbent's explicit
            // per-repetition reuse conditions; a missing incumbent cannot bridge rows.
            CandidateLaunchHost? host = await exactFence.CaptureHostForLaunchAsync(launch, ct).ConfigureAwait(false);
            if (host is null && !ReferenceEquals(launch, exactFence.ReadVerifiedLaunch()))
                return CandidateMeasuredShortlistResult.Refuse("comparison_scope_changed");
            CandidateLaunchScopeResult incumbentScope = CandidateLaunchScope.Check(
                qualityScope, performanceScope, live, live.ModelPath, host);
            bool comparableHostIdentity = host is not null
                && HasCanonicalDigest(host.HardwareFingerprint, EvaluationHardwareFingerprint.CurrentPrefix)
                && HasCanonicalDigest(host.BinaryFingerprint, RuntimeDependencyFingerprint.Prefix);
            string? environmentDiagnostic = incumbentScope.Outcome switch
            {
                CandidateLaunchScopeOutcome.LaunchConfigurationMismatch => "launch_configuration_mismatch",
                CandidateLaunchScopeOutcome.HostAttestationUnavailable => "host_attestation_unavailable",
                CandidateLaunchScopeOutcome.HardwareChanged when comparableHostIdentity => "hardware_changed",
                CandidateLaunchScopeOutcome.RuntimeChanged when comparableHostIdentity => "runtime_changed",
                CandidateLaunchScopeOutcome.RuntimeDependenciesChanged when comparableHostIdentity => "runtime_dependencies_changed",
                _ => null
            };
            const string environmentRefusal = "comparison_environment_not_exact";
            if (!incumbentScope.Admissible && environmentDiagnostic is null)
                return CandidateMeasuredShortlistResult.Refuse(environmentRefusal);

            // Give an explanation for a guarded refusal, not for unverified
            // metadata. Validate the very same held files and live scope without
            // asking to plan challengers on an already incompatible reference.
            CandidateMeasuredShortlistResult Refuse(string reason) =>
                CandidateMeasuredShortlistResult.Refuse(environmentDiagnostic is not null ? environmentRefusal : reason);

            foreach (CandidateEvidenceIdentity identity in identities)
            {
                ct.ThrowIfCancellationRequested();
                CandidateEvidenceIdentityReadLease? lease = await TryCaptureSnapshotReadLeaseAsync(
                    identity.CandidateKey, identity.ManagedFileName, ct).ConfigureAwait(false);
                if (lease is null)
                    return Refuse("installed_candidate_unavailable");
                leases.Add(lease);
                if (!SameIdentity(lease.Identity, identity))
                    return Refuse("comparison_identity_changed");
                if (identity == incumbent || environmentDiagnostic is not null) continue;
                string path = Path.Combine(_modelsDirectory, identity.ManagedFileName);
                TextLaunchDescriptorResult plan = await fence.PlanAsync(path, ct).ConfigureAwait(false);
                if (routingRevision != _readRoutingRevision())
                    return Refuse("comparison_scope_changed");
                if (!CandidateLaunchScope.Check(qualityScope, performanceScope, plan.Descriptor, path, host).Admissible)
                    return Refuse("comparison_environment_not_exact");
            }

            // Re-attest after hashing all selected files. Do not mix epochs or report the verified subset.
            CandidateLaunchHost? afterHost = await exactFence.CaptureHostForLaunchAsync(launch, ct).ConfigureAwait(false);
            if (host != afterHost || !Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot))
                return Refuse("comparison_scope_changed");
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(launch, exactFence.ReadVerifiedLaunch())
                    || !fence.IsLiveExactModel(live.ModelPath, incumbent.LocalSha256)
                    || identities.Any(identity => !IsManagedFilePathCurrent(identity.ManagedFileName, identity.SizeBytes)
                        || !IsProvenanceSnapshotCurrent(identity) || !HasVerifiedPublisherPin(identity))
                    || !scopeStillCurrent())
                    return Refuse("comparison_scope_changed");
                if (identities.Skip(1).Any(identity => !IsStandardShortlistChallenger(identity)))
                    return Refuse("shortlist_requires_standard_candidate");
                DateTime verifiedUtc = _utcNow();
                if (verifiedUtc.Kind != DateTimeKind.Utc || verifiedUtc < observed)
                    return Refuse("measurement_time_inconsistent");
                if (trending is not null && !trending.IsCurrent(verifiedUtc))
                    return Refuse("trending_cohort_changed");
                // Evidence writers do not take the metadata gate. Recheck the
                // reviewed comparison inputs after scope and clock reads, while excluding a
                // writer from the final point-in-time result. Unrelated attempts do not
                // retire this cohort unless global retention is now incomplete.
                return CandidateEvidenceStore.TryWithGate<CandidateMeasuredShortlistResult>(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (CaptureComparisonLedgerDigest(_ledger.Load(), qualityScope, performanceScope, IsReviewedSubject) != ledgerDigest
                        || routingRevision != _readRoutingRevision()
                        || !ReferenceEquals(launch, exactFence.ReadVerifiedLaunch())
                        || !IsExactActiveReferenceMapping(incumbent))
                        return Refuse("comparison_scope_changed");
                    if (environmentDiagnostic is not null)
                        return Refuse(environmentRefusal) with { EnvironmentDiagnostic = environmentDiagnostic };
                    DateTimeOffset verified = verifiedUtc;
                    if (deferredRecovery is not null)
                    {
                        // This remains a refusal. Report two independent gaps
                        // only after the same held-file, launch, ledger and
                        // Trending rechecks used by measured rows. One gap or
                        // one shared incumbent gap keeps the existing receipt.
                        if (gaps.Count != 2 || gaps.All(item => item.Recovery.Side == "incumbent")
                            && gaps[0].Recovery == gaps[1].Recovery)
                            return deferredRecovery;
                        return new CandidateMeasuredShortlistResult("NoWinner", CandidateShortlistEvidenceGap.CohortReason,
                            [], verified, profile.PerformanceWorkloadId, profile.PerformanceWorkloadVersion)
                        { EvidenceRecoveryItems = gaps.AsReadOnly() };
                    }
                    CandidateMeasuredShortlistItem[] ordered = rows.OrderByDescending(row => row.DecodeTokensPerSecond)
                        .ThenBy(row => row.CandidateKey, StringComparer.Ordinal).ToArray();
                    // Never publish half of an explanatory timing cohort.
                    if (ordered.Any(row => row.MatchedLatency is null))
                        ordered = ordered.Select(row => row with { MatchedLatency = null }).ToArray();
                    var eligible = ordered.Where(row => row.MeetsPolicyMargin).ToArray();
                    // Raw throughput labels measurements only; a faster but lower-quality or slower
                    // completion sample never acquires authority. Ambiguity is explicit.
                    bool uniqueLeader = ordered[0].DecodeTokensPerSecond > ordered[1].DecodeTokensPerSecond;
                    string? review = eligible.Length == 1 && uniqueLeader && ordered[0] == eligible[0]
                        ? eligible[0].CandidateKey : null;
                    string reason = review is not null ? "one_meets_policy_for_review"
                        : !uniqueLeader ? "measured_throughput_tied"
                        : eligible.Length > 1 ? "multiple_policy_qualified" : "no_unique_policy_qualified_leader";
                    return new(review is not null ? "ReviewOnly" : "NoWinner", reason, ordered, verified,
                        profile.PerformanceWorkloadId, profile.PerformanceWorkloadVersion, review)
                    {
                        HistoricalRuntime = ReadShortlistHistoricalRuntime(qualityScope, performanceScope, live, host)
                    };
                }) ?? Refuse("comparison_scope_changed");
            }
            finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        { return CandidateMeasuredShortlistResult.Refuse("shortlist_evidence_unavailable"); }
        finally
        {
            foreach (CandidateEvidenceIdentityReadLease lease in leases) lease.Dispose();
        }
    }
}
