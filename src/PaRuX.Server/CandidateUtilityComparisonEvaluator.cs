using System.Globalization;
using System.Numerics;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum CandidateUtilityComparisonDisposition
{
    NoWinner,
    CandidateMeetsReferenceMargin
}

internal sealed record CandidateUtilityComparisonResult(
    CandidateUtilityComparisonDisposition Disposition,
    string ReasonCode,
    CandidateDecodeSpeedComparison? DecodeSpeed = null)
{
    internal CandidateComparisonLedgerWitness? DecodeSpeedLedger { get; init; }
    internal CandidateComparisonLedgerWitness? PositiveEvidenceLedger { get; init; }
    internal CandidateProofIdentity? VerifiedActiveReference { get; init; }
    internal CandidateComparisonEvidenceRecovery? EvidenceRecovery { get; init; }
    internal CandidateMatchedLatency? ChallengerLatency { get; init; }
    internal CandidateMatchedLatency? ReferenceLatency { get; init; }
}

internal sealed record CandidateComparisonLedgerWitness(
    CandidateEvidenceIdentity Challenger,
    CandidateEvidenceIdentity Incumbent,
    CandidateProofEnvironment Quality,
    CandidateProofEnvironment Performance,
    string ScopeDigest);

/// <summary>Exact, already-collected evidence for one side of a comparison. It has no route or state-change authority.</summary>
internal sealed record CandidateUtilityComparisonSubject(
    CandidateEvidenceIdentity Identity,
    CandidateQualityReliabilityCohort Quality,
    CandidatePerformanceEvidence? Performance,
    bool PerformanceAccountingComplete);

/// <summary>Pure fail-closed comparison. A positive result means only that the explicit policy margin is met.</summary>
internal static class CandidateUtilityComparisonEvaluator
{
    private const double MaximumComparableMetric = 1e20;

    internal static CandidateUtilityComparisonResult Compare(CandidateUtilityPolicyDefinition? policy,
        CandidateUtilityComparisonSubject? candidate, CandidateUtilityComparisonSubject? referenceCandidate,
        DateTimeOffset? observationTime = null)
    {
        CandidateUtilityPolicyValidation policyValidation = CandidateUtilityPolicyValidator.Validate(policy);
        if (policyValidation.Readiness != CandidateUtilityPolicyReadiness.WellFormed)
            return NoWinner(policyValidation.ReasonCode);
        if (candidate is null || referenceCandidate is null)
            return NoWinner("candidate_or_reference_evidence_missing");
        if (!CandidateEvidenceStore.ValidIdentity(candidate.Identity)
            || !CandidateEvidenceStore.ValidIdentity(referenceCandidate.Identity)
            || candidate.Identity.CandidateKey == referenceCandidate.Identity.CandidateKey
            || candidate.Identity.LocalSha256 == referenceCandidate.Identity.LocalSha256)
            return NoWinner("candidate_and_reference_are_not_distinct");

        string? candidateQualityFailure = QualityFailure(candidate, policy!);
        string? referenceQualityFailure = QualityFailure(referenceCandidate, policy!);
        const string insufficientRuns = "quality_insufficient_runs";
        // Missing runs are recovery guidance only when neither side has a
        // prior non-recoverable result. Otherwise a run on the other side
        // cannot resolve this comparison.
        if (candidateQualityFailure is not null and not insufficientRuns)
            return NoWinner(candidateQualityFailure);
        if (referenceQualityFailure is not null and not insufficientRuns)
            return NoWinner(referenceQualityFailure);
        if (candidateQualityFailure is not null || referenceQualityFailure is not null)
            return InsufficientEvidence(insufficientRuns, "fresh_quality_runs",
                candidateQualityFailure == insufficientRuns, referenceQualityFailure == insufficientRuns);
        // Speed can never buy back task quality: a challenger that clears the floor but is measurably less
        // reliable than the incumbent is not an improvement, however fast it is.
        if ((candidate.Quality.ReliabilityBasisPoints ?? 0) < (referenceCandidate.Quality.ReliabilityBasisPoints ?? 0))
            return NoWinner("candidate_quality_below_incumbent");
        bool candidatePerformanceReady = PerformanceReady(candidate, policy!);
        bool referencePerformanceReady = PerformanceReady(referenceCandidate, policy!);
        if (!candidatePerformanceReady || !referencePerformanceReady)
            return InsufficientEvidence("performance_evidence_incomplete_or_incomparable", "completed_performance",
                !candidatePerformanceReady, !referencePerformanceReady);

        // A comparison with an explicit observation instant cannot use either
        // side's future evidence, even to declare a latency win without speed.
        if (observationTime is { } observed && (candidate.Performance!.RecordedUtc > observed
            || referenceCandidate.Performance!.RecordedUtc > observed))
            return NoWinner("measurement_time_inconsistent");

        // completion_ms of a length-capped sample is right-censored (the answer was cut at max_tokens), so
        // it can never support a completion-latency win or loss against a naturally finished sample.
        if (candidate.Performance!.Samples.Any(sample => sample.FinishReason != "stop")
            || referenceCandidate.Performance!.Samples.Any(sample => sample.FinishReason != "stop"))
            return NoWinner("completion_latency_censored");

        // A known mismatch beats an unknown repetition. Otherwise the gate needs
        // positive cache parity evidence for each matched repetition, not just
        // the absence of a demonstrated difference.
        if (CacheConditionsDiffer(candidate.Performance, referenceCandidate.Performance))
            return NoWinner("performance_cache_conditions_differ");
        if (!CacheConditionsVerified(candidate.Performance, referenceCandidate.Performance))
            return NoWinner("performance_cache_conditions_unverified");

        // PerformanceReady pins both sides to the same workload and repetition count.
        // Compare equal-sized totals directly; averaging doubles before applying the
        // basis-point margin can invent or erase a difference at the exact boundary.
        if (!TryLatencyTotals(candidate.Performance.Samples, out BigInteger candidateValue, out BigInteger candidateTtftValue)
            || !TryLatencyTotals(referenceCandidate.Performance.Samples, out BigInteger referenceValue, out BigInteger referenceTtftValue))
            return NoWinner("performance_metric_invalid_or_out_of_range");
        int margin = policy!.MinimumCompletionLatencyMarginBasisPoints!.Value;
        int ttftMargin = policy.MinimumTimeToFirstTokenMarginBasisPoints!.Value;
        bool completionMet = candidateValue * 10000 <= referenceValue * (10000 - margin);
        bool ttftMet = candidateTtftValue * 10000 <= referenceTtftValue * (10000 - ttftMargin);
        bool marginMet = completionMet && ttftMet;
        CandidateDecodeSpeedComparison? decodeSpeed = observationTime is { } now
            ? CompareDecodeSpeed(candidate.Performance!, referenceCandidate.Performance!, now) : null;
        if (decodeSpeed is not null && !marginMet)
            decodeSpeed = decodeSpeed with
            {
                UnmetLatencyMargin = completionMet ? "first_token" : ttftMet ? "completion" : "both"
            };
        CandidateUtilityComparisonResult result = marginMet
            ? new(CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin, "candidate_meets_reference_margin", decodeSpeed)
            : new(CandidateUtilityComparisonDisposition.NoWinner, "candidate_does_not_meet_reference_margin", decodeSpeed);
        // Reuse the exact totals used for the policy, not mutable timing summaries.
        // The published means are explanatory only and cannot decide a margin.
        return decodeSpeed is not null ? result with
        {
            ChallengerLatency = MatchedLatency(candidateValue, candidateTtftValue, candidate.Performance.Samples.Count),
            ReferenceLatency = MatchedLatency(referenceValue, referenceTtftValue, referenceCandidate.Performance.Samples.Count)
        } : result;
    }

    private static CandidateMatchedLatency? MatchedLatency(BigInteger completion, BigInteger firstToken, int count)
    {
        if (count != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadRepetitions) return null;
        double scale = 1e28 * count;
        double meanFirst = (double)firstToken / scale, meanComplete = (double)completion / scale;
        return IsComparableMetric(meanFirst) && IsComparableMetric(meanComplete) && meanFirst <= meanComplete
            ? new(count, meanFirst, meanComplete) : null;
    }

    // Called after existing performance eligibility has attested the
    // same workload and repetition count for the compared records.
    internal static bool CacheConditionsDiffer(CandidatePerformanceEvidence left, CandidatePerformanceEvidence right)
    {
        for (int index = 0; index < left.Samples.Count; index++)
            if (CacheConditionsDiffer(left.Samples[index], right.Samples[index]))
                return true;
        return false;
    }

    private static bool CacheConditionsVerified(CandidatePerformanceEvidence left, CandidatePerformanceEvidence right)
    {
        for (int index = 0; index < left.Samples.Count; index++)
        {
            CandidatePerformanceSample a = left.Samples[index], b = right.Samples[index];
            if (a.CachedPromptTokens == 0 && b.CachedPromptTokens == 0) continue;
            // Each tokenizer can express the same reuse share with different token totals.
            // Compare totals without rounding; a missing count or whole prompt is unknown.
            if (a.CachedPromptTokens is not (> 0 and int aReuse)
                || b.CachedPromptTokens is not (> 0 and int bReuse)
                || a.WholePromptTokens is not (> 0 and int aWhole)
                || b.WholePromptTokens is not (> 0 and int bWhole)
                || (long)aReuse * bWhole != (long)bReuse * aWhole)
                return false;
        }
        // This only compares reported per-prompt reuse, not runtime cold starts or thermal state.
        return true;
    }

    private static bool CacheConditionsDiffer(CandidatePerformanceSample challenger, CandidatePerformanceSample reference)
    {
        if (challenger.CachedPromptTokens is not int challengerReuse ||
            reference.CachedPromptTokens is not int referenceReuse)
            return false;
        if ((challengerReuse == 0) != (referenceReuse == 0))
            return true;
        // The Candidate llama runner stores timed prompt_n separately from
        // cached tokens, including when terminal whole-prompt usage is absent.
        // The disjoint portions bound total prompt tokens from below and
        // therefore the reuse share from above.
        if (challenger.WholePromptTokens is > 0 and int challengerWhole)
        {
            if (reference.WholePromptTokens is > 0 and int referenceWhole)
                return (long)challengerReuse * referenceWhole != (long)referenceReuse * challengerWhole;
            return ExceedsMaximumReuseShare(challengerReuse, challengerWhole, referenceReuse, reference.PromptTokens);
        }
        return reference.WholePromptTokens is > 0 and int knownReferenceWhole
            && ExceedsMaximumReuseShare(referenceReuse, knownReferenceWhole, challengerReuse, challenger.PromptTokens);
    }

    private static bool ExceedsMaximumReuseShare(int knownReuse, int knownWhole, int otherReuse, int otherTimed)
    {
        // Both admitted counts are nonnegative Int32s. Even a single
        // Int32 multiplied by the sum of two Int32s fits exactly in Int64.
        long otherMinimumWhole = (long)otherReuse + otherTimed;
        return otherTimed > 0 && (long)knownReuse * otherMinimumWhole > (long)otherReuse * knownWhole;
    }

    private static CandidateDecodeSpeedComparison? CompareDecodeSpeed(CandidatePerformanceEvidence candidate,
        CandidatePerformanceEvidence reference, DateTimeOffset now)
    {
        if (candidate.RecordedUtc > now || reference.RecordedUtc > now) return null;
        if (!TryDecodeFromSamples(candidate, out double challenger)
            || !TryDecodeFromSamples(reference, out double incumbent)) return null;
        string order = challenger == incumbent ? "EqualMeasuredThroughput"
            : challenger > incumbent ? "HigherCandidateMeasuredThroughput" : "HigherReferenceMeasuredThroughput";
        return new(order, challenger, incumbent, candidate.RecordedUtc, reference.RecordedUtc, now);
    }

    private static string? QualityFailure(CandidateUtilityComparisonSubject subject,
        CandidateUtilityPolicyDefinition policy)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveCapability(policy.Capability,
                out CandidateEvaluationProfileDefinition profile))
            return "unsupported_evidence_scope";
        CandidateQualityReliabilityCohort quality = subject.Quality;
        if (quality.Identity is null || !SameIdentity(quality.Identity, subject.Identity))
            return "quality_identity_mismatch";
        if (quality.Environment is null || !EnvironmentMatchesPolicy(quality.Environment, policy,
                profile.QualityWorkloadFingerprint))
            return "quality_environment_mismatch";
        if (quality.EstimatorId != policy.QualityReliabilityEstimatorId
            || quality.QualityPassRateFloorBasisPoints != policy.MinimumQualityPassRateBasisPoints)
            return "quality_policy_scope_mismatch";
        if (!quality.AccountingComplete)
            return "quality_accounting_incomplete";
        if (!quality.MeetsMinimumRunCount || quality.AttemptCount < policy.MinimumQualityRunCount)
            return "quality_insufficient_runs";
        if (quality.AttemptCount <= 0 || quality.SuccessfulRunCount is < 0
            || quality.SuccessfulRunCount > quality.AttemptCount
            || quality.ReliabilityBasisPoints is < 0 or > 10000
            || quality.ReliabilityBasisPoints != (int)((long)quality.SuccessfulRunCount * 10000 / quality.AttemptCount))
            return "quality_reliability_invalid";
        return quality.ReliabilityBasisPoints >= policy.MinimumQualityReliabilityBasisPoints
            ? null : "quality_below_reliability_floor";
    }

    private static bool PerformanceReady(CandidateUtilityComparisonSubject subject,
        CandidateUtilityPolicyDefinition policy)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveCapability(policy.Capability,
                out CandidateEvaluationProfileDefinition profile))
            return false;
        CandidatePerformanceEvidence? evidence = subject.Performance;
        if (!subject.PerformanceAccountingComplete || evidence is null) return false;
        try { CandidateEvidenceStore.Validate(evidence); }
        catch (InvalidDataException) { return false; }
        return evidence.RecordVersion == 3 && SameIdentity(evidence.Identity, subject.Identity)
            && profile.MatchesPerformance(evidence)
            && evidence.Environment is not null
            && EnvironmentMatchesPolicy(evidence.Environment, policy,
                profile.PerformanceWorkloadFingerprint)
            && evidence.ExecutionStatus == "Completed" && evidence.Completed && !evidence.Cancelled
            && !evidence.Truncated && !evidence.ExternalFallbackUsed
            && evidence.ExpectedRepetitions == profile.PerformanceExpectedRepetitions
            && evidence.Repetitions == evidence.ExpectedRepetitions
            && evidence.Samples.Count == evidence.ExpectedRepetitions;
    }

    private static bool EnvironmentMatchesPolicy(CandidateEvaluationEnvironment environment,
        CandidateUtilityPolicyDefinition policy, string workloadFingerprint) =>
        CandidateEvidenceStore.ValidEnvironment(environment)
        && environment.HardwareFingerprint == policy.HardwareFingerprint
        && environment.RuntimeFingerprint == policy.RuntimeFingerprint
        && environment.BinaryFingerprint == policy.BinaryFingerprint
        && environment.ConfigurationFingerprint == policy.ConfigurationFingerprint
        && environment.WorkloadFingerprint == workloadFingerprint;

    private static bool TryDecodeFromSamples(CandidatePerformanceEvidence evidence, out double rate)
    {
        rate = 0;
        decimal milliseconds = 0;
        foreach (CandidatePerformanceSample sample in evidence.Samples)
        {
            if (!IsComparableMetric(sample.DecodeMilliseconds)
                || !TryExactDecimal(sample.DecodeMilliseconds, out decimal duration)) return false;
            decimal total = milliseconds + duration;
            // Do not turn a rounding artefact from repetition order into a measured leader.
            // If these admitted timings cannot be added exactly, omit only the advisory speed.
            if (total - milliseconds != duration || total - duration != milliseconds) return false;
            milliseconds = total;
        }
        decimal scaledTokens = 1000m * evidence.TokenCount;
        if (milliseconds <= 0 || scaledTokens <= 0
            || milliseconds < scaledTokens / (decimal)MaximumComparableMetric) return false;
        rate = (double)(scaledTokens / milliseconds);
        return IsComparableMetric(rate);
    }

    private static bool IsComparableMetric(double value) => double.IsFinite(value)
        && value > 0 && value <= MaximumComparableMetric;

    private static bool TryLatencyTotals(IReadOnlyList<CandidatePerformanceSample> samples,
        out BigInteger completion, out BigInteger firstToken)
    {
        completion = firstToken = 0;
        foreach (CandidatePerformanceSample sample in samples)
        {
            if (!IsComparableMetric(sample.CompletionMilliseconds)
                || !IsComparableMetric(sample.TimeToFirstTokenMilliseconds)
                || !TryExactDecimal(sample.CompletionMilliseconds, out decimal duration)
                || !TryExactDecimal(sample.TimeToFirstTokenMilliseconds, out decimal ttft))
                return false;
            completion += ExactLatencyUnits(duration);
            firstToken += ExactLatencyUnits(ttft);
        }
        return true;
    }

    // Convert each admitted decimal to a shared 10^-28 ms unit before adding
    // or applying the basis-point margin. Decimal arithmetic can otherwise round
    // away a small repetition, incorrectly admitting a boundary candidate.
    private static BigInteger ExactLatencyUnits(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        int scale = (bits[3] >> 16) & 0xFF;
        BigInteger magnitude = ((BigInteger)(uint)bits[2] << 64)
            + ((BigInteger)(uint)bits[1] << 32) + (uint)bits[0];
        return magnitude * BigInteger.Pow(10, 28 - scale);
    }

    private static bool TryExactDecimal(double metric, out decimal value)
    {
        value = 0;
        string roundTripText = metric.ToString("R", CultureInfo.InvariantCulture);
        return decimal.TryParse(roundTripText, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && value > 0 && (double)value == metric;
    }

    private static bool SameIdentity(CandidateEvidenceIdentity a, CandidateEvidenceIdentity b) =>
        a.Provider == b.Provider && a.CandidateKey == b.CandidateKey && a.RepoId == b.RepoId
        && a.Revision == b.Revision && a.RepoFilePath == b.RepoFilePath
        && a.PinnedSourceUrl == b.PinnedSourceUrl && a.ManagedFileName == b.ManagedFileName
        && a.SizeBytes == b.SizeBytes && a.LocalSha256 == b.LocalSha256;

    private static CandidateUtilityComparisonResult InsufficientEvidence(string reasonCode, string need,
        bool challenger, bool incumbent) =>
        NoWinner(reasonCode) with
        {
            EvidenceRecovery = new(challenger && incumbent ? "both" : challenger ? "challenger" : "incumbent", need)
        };

    private static CandidateUtilityComparisonResult NoWinner(string reasonCode) =>
        new(CandidateUtilityComparisonDisposition.NoWinner, reasonCode);
}
