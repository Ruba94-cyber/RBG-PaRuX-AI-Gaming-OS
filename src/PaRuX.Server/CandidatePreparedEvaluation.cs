using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record CandidateSavedEvaluationStage(string Status, DateTimeOffset? RecordedUtc = null);
internal sealed record CandidatePreparedEvaluation(
    string CandidateKey,
    string ManagedFileName,
    string Revision,
    CandidateUtilityReviewedPublisherPin PublisherPin,
    string Capability,
    string QualitySuiteId,
    int QualitySuiteVersion,
    string QualityProfileId,
    int QualityProfileVersion,
    string PerformanceWorkloadId,
    int PerformanceWorkloadVersion,
    CandidateSavedEvaluationStage LatestQuality,
    CandidateSavedEvaluationStage LatestPerformance,
    int? QualityAttempts,
    int? QualityPassingAttempts,
    DateTimeOffset ObservedUtc);

internal sealed partial class CandidateEvidenceService
{
    /// <summary>
    /// Owner-requested observation of saved evidence for one exact file and configured actual-launch
    /// policy. This neither checks the live launch nor treats separate quality and performance
    /// records as one job. It cannot grant eligibility or advance a comparison.
    /// </summary>
    internal async Task<CandidatePreparedEvaluation?> ReadPreparedEvaluationAsync(
        CandidateUtilityComparisonRequest selection, CandidateUtilityPolicyDefinition? policy,
        Func<bool> policyStillCurrent, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        if (!ValidShortlistSelection([selection]) || selection.ReviewedPublisherSizeBytes is not (> 0 and <= ShortlistMaximumAggregateBytes)
            || selection.ReviewedPublisherSha256 is null
            || CandidateUtilityPolicyValidator.Validate(policy).Readiness != CandidateUtilityPolicyReadiness.WellFormed
            || !CandidateEvaluationProfileCatalog.TryResolve(policy!, out CandidateEvaluationProfileDefinition profile)
            || !profile.ActualLaunchScope) return null;

        CandidateEvaluationEnvironment Scope(string workload) => new()
        {
            HardwareFingerprint = policy!.HardwareFingerprint,
            RuntimeFingerprint = policy.RuntimeFingerprint,
            BinaryFingerprint = policy.BinaryFingerprint,
            ConfigurationFingerprint = policy.ConfigurationFingerprint,
            WorkloadFingerprint = workload
        };
        CandidateEvaluationEnvironment quality = Scope(profile.QualityWorkloadFingerprint);
        CandidateEvaluationEnvironment performance = Scope(profile.PerformanceWorkloadFingerprint);
        if (!HasCanonicalDigest(quality.HardwareFingerprint, EvaluationHardwareFingerprint.CurrentPrefix)
            || !HasCanonicalDigest(quality.BinaryFingerprint, RuntimeDependencyFingerprint.Prefix))
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        CancellationToken ct = budget.Token;
        try
        {
            CandidateEvidenceIdentity? expected = TryCaptureProvenanceSnapshot(selection.CandidateKey, selection.ManagedFileName);
            if (expected is null || expected.LocalSha256 != selection.ReviewedPublisherSha256
                || expected.SizeBytes != selection.ReviewedPublisherSizeBytes || !HasVerifiedPublisherPin(expected)
                || !IsStandardShortlistChallenger(expected) || !policyStillCurrent())
                return null;

            // A missing scoped observation does not justify reading gigabytes. A failed one does:
            // it is evidence to retain, never a reason to choose a different record.
            CandidateEvidenceLedger? before = CandidateEvidenceStore.TryWithGate(() => _ledger.Load());
            if (before is null || !HasPreparedEvidence(before, expected, profile, quality, performance)) return null;
            using CandidateEvidenceIdentityReadLease? lease = await TryCaptureSnapshotReadLeaseAsync(
                selection.CandidateKey, selection.ManagedFileName, ct).ConfigureAwait(false);
            if (lease is null || !SameIdentity(lease.Identity, expected)) return null;
            // Match the existing transition lock order: policy -> metadata -> ledger.
            // No lock is held while hashing the file, and the projection cannot write.
            return CandidateUtilityPolicyStore.TryWithGate<CandidatePreparedEvaluation>(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!policyStillCurrent() || !Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot)) return null;
                try
                {
                    if (!IsManagedFilePathCurrent(expected.ManagedFileName, expected.SizeBytes)
                        || !IsProvenanceSnapshotCurrent(expected) || !HasVerifiedPublisherPin(expected)
                        || !IsStandardShortlistChallenger(expected))
                        return null;
                    return CandidateEvidenceStore.TryWithGate<CandidatePreparedEvaluation>(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        CandidateEvidenceLedger ledger = _ledger.Load();
                        DateTime observed = _utcNow();
                        CandidatePreparedEvaluation? result = ProjectPreparedEvaluation(
                            ledger, expected, policy!, profile, quality, performance, observed);
                        ct.ThrowIfCancellationRequested();
                        return result;
                    });
                }
                finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
            });
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && budget.IsCancellationRequested)
        { return null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            caller.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool HasPreparedEvidence(CandidateEvidenceLedger ledger, CandidateEvidenceIdentity identity,
        CandidateEvaluationProfileDefinition profile, CandidateEvaluationEnvironment quality,
        CandidateEvaluationEnvironment performance) =>
        ProofQualityAttempts(ledger, identity, profile, quality).Length != 0
        || ledger.Performance.Any(item => item.RecordVersion == 3 && SameIdentity(item.Identity, identity)
            && profile.MatchesPerformance(item) && SameEnvironment(item.Environment, performance));

    internal static CandidatePreparedEvaluation? ProjectPreparedEvaluation(
        CandidateEvidenceLedger ledger, CandidateEvidenceIdentity identity,
        CandidateUtilityPolicyDefinition policy, CandidateEvaluationProfileDefinition profile,
        CandidateEvaluationEnvironment quality, CandidateEvaluationEnvironment performance, DateTime observed)
    {
        if (observed.Kind != DateTimeKind.Utc || observed == default
            || !HasPreparedEvidence(ledger, identity, profile, quality, performance)) return null;

        CandidateQualityEvidence[] attempts = ProofQualityAttempts(ledger, identity, profile, quality);
        CandidateQualityEvidence? latestQuality = LatestUnique(attempts, item => item.RecordedUtc);
        CandidateQualityReliabilityCohort cohort = BuildQualityReliabilityCohortFromLedger(identity, quality,
            policy.MinimumQualityPassRateBasisPoints!.Value, policy.MinimumQualityRunCount!.Value, profile, ledger);
        var (latestPerformance, performanceAccounting) = FindComparisonPerformance(ledger, identity, policy, performance);
        bool observedQuality = latestQuality?.RecordedUtc is { Kind: DateTimeKind.Utc } qualityUtc
            && qualityUtc != default && qualityUtc <= observed;
        bool qualityAccounting = cohort.AccountingComplete && attempts.Length == cohort.AttemptCount
            && attempts.All(item => item.RecordedUtc.Kind == DateTimeKind.Utc && item.RecordedUtc != default
                && item.RecordedUtc <= observed && Guid.TryParseExact(item.InvocationId, "N", out Guid invocation) && invocation != Guid.Empty)
            && attempts.Select(item => item.InvocationId).Distinct(StringComparer.Ordinal).Count() == attempts.Length;
        bool observedPerformance = latestPerformance?.RecordedUtc is { Kind: DateTimeKind.Utc } performanceUtc
            && performanceUtc != default && performanceUtc <= observed;
        bool anyExactPerformance = ledger.Performance.Any(item => item.RecordVersion == 3
            && SameIdentity(item.Identity, identity) && profile.MatchesPerformance(item) && SameEnvironment(item.Environment, performance));

        CandidateSavedEvaluationStage qualityStage = !observedQuality
            ? new(attempts.Length == 0 && qualityAccounting ? "not_observed" : "unavailable")
            : new(!ReliabilitySuccess(latestQuality!, policy.MinimumQualityPassRateBasisPoints!.Value, profile) ? "not_passing"
                : qualityAccounting ? "passed" : "unavailable", latestQuality!.RecordedUtc);
        CandidateSavedEvaluationStage performanceStage = !observedPerformance
            ? new(anyExactPerformance ? "unavailable" : "not_observed")
            : new(!PerformanceComplete(latestPerformance!) ? "not_completed"
                : latestPerformance!.Samples.Any(sample => sample.FinishReason != "stop") ? "censored"
                : performanceAccounting ? "completed" : "unavailable", latestPerformance!.RecordedUtc);
        return new(identity.CandidateKey, identity.ManagedFileName, identity.Revision, new(identity.LocalSha256, identity.SizeBytes),
            profile.Capability, profile.QualitySuiteId, profile.QualitySuiteVersion, profile.QualityProfileId,
            profile.QualityProfileVersion, profile.PerformanceWorkloadId, profile.PerformanceWorkloadVersion,
            qualityStage, performanceStage, qualityAccounting ? cohort.AttemptCount : null,
            qualityAccounting ? cohort.SuccessfulRunCount : null, observed);
    }
}
