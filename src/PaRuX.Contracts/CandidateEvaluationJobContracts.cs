using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

public sealed class StartCandidateEvaluationJobRequest
{
    public const string EvaluationOnlyProtocol = "parux.candidate-evaluation-only.v1";

    public string ManagedFileName { get; set; } = string.Empty;
    /// <summary>Exact built-in quality profile; omission preserves the legacy smoke evaluation.</summary>
    public string? QualityProfileId { get; set; }
    /// <summary>Exact publisher revision and bytes reviewed for the General Chat profile only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedPublisherSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReviewedPublisherSizeBytes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedPublisherRevision { get; set; }

    /// <summary>Measure only; this job must not invoke the automatic recommendation hook.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EvaluationOnly { get; set; }

    public bool TryResolveReviewedPublisherPin(out CandidateEvaluationReviewedPublisherPin? pin)
    {
        pin = null;
        if (QualityProfileId != CandidateEvaluationScope.GeneralChatQualityProfileId)
            return !EvaluationOnly && ReviewedPublisherSha256 is null && ReviewedPublisherSizeBytes is null && ReviewedPublisherRevision is null;
        if (ReviewedPublisherSha256 is not { } digest || ReviewedPublisherSizeBytes is not long size
            || ReviewedPublisherRevision is not { } revision)
            return false;
        var received = new CandidateEvaluationReviewedPublisherPin(revision, digest, size);
        if (!received.IsValid()) return false;
        pin = received;
        return true;
    }

    [JsonExtensionData] public Dictionary<string, JsonElement>? OtherFields { get; set; }
}

/// <summary>Exact publisher identity reviewed for one General Chat evaluation request.
/// Canonical candidate keys separately bind the provider, repository, immutable revision and path.</summary>
public sealed record CandidateEvaluationReviewedPublisherPin(string Revision, string Sha256, long SizeBytes)
{
    public bool IsValid() => ModelRevisionIdentity.Normalize(Revision) is { } revision && Revision == revision
        && CandidateUtilityReviewedPublisherPin.IsCanonical(Sha256, SizeBytes);

    public bool Matches(string? revision, string? sha256, long sizeBytes) =>
        Revision == revision && Sha256 == sha256 && SizeBytes == sizeBytes;
}

/// <summary>Point-in-time owner observation of one retained private diagnostic, not usage proof.</summary>
public sealed record CandidateColdHistoryRequest(string ManagedFileName, CandidateEvaluationReviewedPublisherPin Pin);
public sealed record CandidateColdHistoryObservation(string CandidateKey, string ManagedFileName,
    CandidateEvaluationReviewedPublisherPin Pin, string PerformanceRecipe, DateTime RecordedUtc,
    string TerminalStatus, string CacheOutcome, int Repetitions);
public sealed record CandidateColdHistoryResponse(string Outcome, CandidateColdHistoryObservation? Observation = null);

public sealed class CandidateEvaluationJobAccepted
{
    public string JobId { get; set; } = string.Empty;
}

/// <summary>Stable identifiers for the built-in Candidate evidence scope. These identify
/// evaluation workloads, not a general model capability or recommendation profile.</summary>
public static class CandidateEvaluationScope
{
    public const string ChatInstructionFollowingCapability = "chat.instruction_following.smoke";
    public const string ChatInstructionFollowingSuiteId = "parux.chat.instruction_following.smoke";
    public const int ChatInstructionFollowingSuiteVersion = 1;
    /// <summary>A fixed deterministic smoke profile, not one of the user's execution-quality profiles.</summary>
    public const string ChatInstructionFollowingQualityProfileId = "parux.candidate-quality.fixed-smoke";
    public const int ChatInstructionFollowingQualityProfileVersion = 1;
    public const string ChatInstructionFollowingPerformanceWorkloadId = "parux.chat.instruction_following.performance";
    public const int ChatInstructionFollowingPerformanceWorkloadVersion = 3;
    public const int ChatInstructionFollowingPerformanceWorkloadRepetitions = 3;

    // The general-chat qualification is a separate, held-out suite. Its declared routing scope is
    // deliberately one existing text role/profile pair; it makes no coding, vision, or best-in-class claim.
    public const string GeneralChatCapability = "chat.general.v1";
    public const string GeneralChatSuiteId = "parux.chat.general.heldout";
    public const int GeneralChatSuiteVersion = 4;
    public const string GeneralChatQualityProfileId = "parux.candidate-quality.general-chat";
    public const int GeneralChatQualityProfileVersion = 2;
    public const string GeneralChatRouteRole = "standard";
    public const string GeneralChatAutoProfile = "balanced";
    public const int GeneralChatMinimumSuccessRateBasisPoints = 9000;
    public const int GeneralChatMinimumReliabilityBasisPoints = 9500;
    public const int GeneralChatMinimumFreshProcessRuns = 5;
    public const int GeneralChatMinimumPassesPerCategory = 5;

    // Quality-only diagnostic; not usable by any utility or recommendation policy.
    public const string ReasoningDiagnosticCapability = "chat.reasoning.diagnostic.v1";
    public const string ReasoningDiagnosticSuiteId = "parux.chat.reasoning.diagnostic";
    public const string ReasoningDiagnosticProfileId = "parux.candidate-quality.reasoning-diagnostic";
    public const int ReasoningDiagnosticVersion = 1;

    public const string CodingDiagnosticCapability = "chat.coding.diagnostic.v1";
    public const string CodingDiagnosticSuiteId = "parux.chat.coding.diagnostic";
    public const string CodingDiagnosticProfileId = "parux.candidate-quality.coding-diagnostic";
    public const int CodingDiagnosticVersion = 1;

    public const string ToolUseDiagnosticCapability = "chat.tool-selection.diagnostic.v1";
    public const string ToolUseDiagnosticSuiteId = "parux.chat.tool-selection.diagnostic";
    public const string ToolUseDiagnosticProfileId = "parux.candidate-quality.tool-selection-diagnostic";
    public const int ToolUseDiagnosticVersion = 1;

    public static bool IsSpecialistDiagnosticCapability(string? capability) =>
        capability is ReasoningDiagnosticCapability or CodingDiagnosticCapability or ToolUseDiagnosticCapability;

    public static bool IsSpecialistDiagnosticProfile(string? profileId) =>
        profileId is ReasoningDiagnosticProfileId or CodingDiagnosticProfileId or ToolUseDiagnosticProfileId;

    public static bool IsSpecialistDiagnosticSuite(string? suiteId) =>
        suiteId is ReasoningDiagnosticSuiteId or CodingDiagnosticSuiteId or ToolUseDiagnosticSuiteId;

    public static bool IsExactSpecialistDiagnostic(string? capability, string? suiteId, int? suiteVersion,
        string? profileId, int? profileVersion) => capability switch
    {
        ReasoningDiagnosticCapability => suiteId == ReasoningDiagnosticSuiteId
            && suiteVersion == ReasoningDiagnosticVersion && profileId == ReasoningDiagnosticProfileId
            && profileVersion == ReasoningDiagnosticVersion,
        CodingDiagnosticCapability => suiteId == CodingDiagnosticSuiteId
            && suiteVersion == CodingDiagnosticVersion && profileId == CodingDiagnosticProfileId
            && profileVersion == CodingDiagnosticVersion,
        ToolUseDiagnosticCapability => suiteId == ToolUseDiagnosticSuiteId
            && suiteVersion == ToolUseDiagnosticVersion && profileId == ToolUseDiagnosticProfileId
            && profileVersion == ToolUseDiagnosticVersion,
        _ => false
    };
}

/// <summary>Safe control-plane summary. Generated text, model paths and raw evidence stay internal.</summary>
public sealed class CandidateEvaluationJobStatus
{
    public string JobId { get; set; } = string.Empty;
    public string CandidateKey { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Phase { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public string? QualityStatus { get; set; }
    public int? QualityPassCount { get; set; }
    public int? QualityExpectedCount { get; set; }
    public string? PerformanceStatus { get; set; }
    public int? Repetitions { get; set; }
    public long? GeneratedTokenCount { get; set; }
    public double? PromptTokensPerSecond { get; set; }
    public double? DecodeTokensPerSecond { get; set; }
    public double? CompletionMilliseconds { get; set; }
    public double? TimeToFirstTokenMilliseconds { get; set; }
    /// <summary>Optional for legacy summaries; identifies the exact quality scope and, where applicable,
    /// the paired local performance workload used by this job.</summary>
    public string? Capability { get; set; }
    public string? QualitySuiteId { get; set; }
    public int? QualitySuiteVersion { get; set; }
    public string? QualityProfileId { get; set; }
    public int? QualityProfileVersion { get; set; }
    public string? QualityInvocationId { get; set; }
    public string? PerformanceWorkloadId { get; set; }
    public int? PerformanceWorkloadVersion { get; set; }
    public string? Eligibility { get; set; }
    public string? ErrorCode { get; set; }
    /// <summary>Optional: the versioned (ld1) launch identity the evidence was measured under, its canonical
    /// semantic arguments, and the names (never values) of launch-relevant environment variables.</summary>
    public string? EvaluationLaunchFingerprint { get; set; }
    public List<string>? EvaluationLaunchArguments { get; set; }
    public List<string>? EvaluationLaunchEnvironmentNames { get; set; }
    /// <summary>Bounded reason when the actual launch could not be described or reproduced exactly.</summary>
    public string? EvaluationLaunchRefusal { get; set; }
    /// <summary>Request shaping contract used for the evidence (e.g. production-chat-request-v1).</summary>
    public string? RequestParity { get; set; }
    /// <summary>Optional: ids of the quality cases that did not pass in this run (never prompts or answers).</summary>
    public List<string>? QualityFailedCaseIds { get; set; }
    /// <summary>True when at least one latency sample hit the answer-token cap, so the completion time is
    /// only a lower bound (and cannot win a latency comparison).</summary>
    public bool? CompletionLatencyIsLowerBound { get; set; }
    /// <summary>Optional same-Core read of a retained exact completed job. Never a comparison or recommendation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CandidateObservedRepetitions? ObservedRepetitions { get; set; }
}

/// <summary>Bounded historical ranges and reported reuse coverage for one recorded performance stage.</summary>
public sealed record CandidateObservedRepetitions(
    string JobId, DateTime RecordedUtc, int Count, int ZeroReuse, int PositiveReuse, int UnknownReuse,
    int Capped, bool ObservedReuseVaries, double MinimumTtftMilliseconds, double MaximumTtftMilliseconds,
    double MinimumDecodeTokensPerSecond, double MaximumDecodeTokensPerSecond)
{
    public bool Matches(CandidateEvaluationJobStatus status) => status.Status == "Completed" && status.Phase == "Done"
        && status.QualityStatus == "Completed" && status.PerformanceStatus == "Completed"
        && status.Capability == CandidateEvaluationScope.GeneralChatCapability
        && status.QualitySuiteId == CandidateEvaluationScope.GeneralChatSuiteId
        && status.QualitySuiteVersion == CandidateEvaluationScope.GeneralChatSuiteVersion
        && status.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId
        && status.QualityProfileVersion == CandidateEvaluationScope.GeneralChatQualityProfileVersion
        && status.PerformanceWorkloadId == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
        && status.PerformanceWorkloadVersion == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion
        && status.EvaluationLaunchRefusal is null && status.RequestParity == "production-chat-request-v1"
        && status.EvaluationLaunchFingerprint is { Length: 75 } launch
        && launch.StartsWith("ld1-sha256:", StringComparison.Ordinal)
        && launch[11..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && Guid.TryParseExact(JobId, "N", out Guid id) && id != Guid.Empty && JobId == id.ToString("N")
        && JobId == status.JobId && RecordedUtc.Kind == DateTimeKind.Utc
        && status.StartedUtc.Kind == DateTimeKind.Utc && status.CompletedUtc is { Kind: DateTimeKind.Utc } completed
        && RecordedUtc >= status.StartedUtc && RecordedUtc <= completed
        && Count is >= 2 and <= 16 && Count == status.Repetitions && Capped >= 0 && Capped <= Count
        && status.CompletionLatencyIsLowerBound == (Capped > 0)
        && ZeroReuse >= 0 && PositiveReuse >= 0 && UnknownReuse >= 0
        && (long)ZeroReuse + PositiveReuse + UnknownReuse == Count
        && (!ObservedReuseVaries || PositiveReuse > 0 && ZeroReuse + PositiveReuse >= 2)
        && BoundedRange(MinimumTtftMilliseconds, MaximumTtftMilliseconds)
        && BoundedRange(MinimumDecodeTokensPerSecond, MaximumDecodeTokensPerSecond);

    private static bool BoundedRange(double lower, double upper) =>
        double.IsFinite(lower) && double.IsFinite(upper) && lower > 0 && lower <= upper && upper <= 1_000_000_000;
}
