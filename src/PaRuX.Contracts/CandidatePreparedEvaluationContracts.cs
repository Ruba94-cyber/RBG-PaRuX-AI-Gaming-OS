using System;
using System.Security.Cryptography;
using System.Text.Json;

namespace PaRuX.Contracts;

public sealed record CandidateSavedEvaluationStage(string Status, DateTimeOffset? RecordedUtc = null);
public sealed record CandidatePreparedEvaluation(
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

/// <summary>Read-only history scoped to the exact configured policy, not authority or a live launch receipt.</summary>
public sealed record CandidatePreparedEvaluationRead(string Status, string? Scope = null,
    string? PolicyDigest = null, CandidatePreparedEvaluation? Observation = null)
{
    public const string SavedEvidenceScope = "configured_policy_saved_evidence";

    public static string Digest(CandidateUtilityPolicyDefinition policy) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(policy))).ToLowerInvariant();
}
