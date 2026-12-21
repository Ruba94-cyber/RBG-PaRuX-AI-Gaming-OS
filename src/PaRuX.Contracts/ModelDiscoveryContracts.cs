namespace PaRuX.Contracts;

/// <summary>Desktop-only explicit discovery input. Repository IDs are validated again by Core;
/// publisher URLs, revisions, files and credentials are never client-selected here.</summary>
public sealed class ModelDiscoveryExplicitRefreshRequest
{
    public List<string>? RepositoryIds { get; set; }
}

/// <summary>Untrusted publisher metadata observed during an explicit discovery refresh.
/// Candidate is not an installed, validated, or recommended model.</summary>
public sealed class ModelDiscoveryCandidate
{
    // Publisher coverage, not the number of Simple review options or the evaluation budget.
    public const int MaximumTrendingFeedPosition = 16;
    public string Key { get; set; } = string.Empty;
    public string Provider { get; set; } = "huggingface";
    public int ProviderAdapterVersion { get; set; } = 1;
    public string RepoId { get; set; } = string.Empty;
    public string Revision { get; set; } = string.Empty;
    public string RepoFilePath { get; set; } = string.Empty;
    public string PinnedUrl { get; set; } = string.Empty;
    public string Lifecycle { get; set; } = "Candidate";
    public string Disposition { get; set; } = "active";
    public string? DeclaredLicense { get; set; }
    public string? DeclaredPipelineTag { get; set; }
    /// <summary>GGUF architecture name the publisher metadata declares (for example "qwen4exp"); untrusted, used only to ask the
    /// installed runtime whether it can load the family. Null when not declared.</summary>
    public string? DeclaredArchitecture { get; set; }
    public List<string> DeclaredTags { get; set; } = new();
    public long? DeclaredSizeBytes { get; set; }
    public string? DeclaredSha256 { get; set; }
    /// <summary>Optional public repository signals, never measured model quality or throughput.</summary>
    public DateTime? PublisherUpdatedUtc { get; set; }
    public long? PublisherDownloads { get; set; }
    /// <summary>Provider explicitly reported public and ungated. Applies only to this row's LastSeenUtc observation.</summary>
    public bool PublicUngatedVerified { get; set; }
    /// <summary>Provenance labels of the public feeds that listed this repository revision
    /// (popular, new, recently_updated, trending). Discovery provenance only: never quality evidence.</summary>
    public List<string> DiscoveryCohorts { get; set; } = new();
    /// <summary>The one-based repository position in the bounded publisher Trending response,
    /// not a score, benchmark or recommendation. Legacy or explicit-only rows have no position.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TrendingFeedPosition { get; set; }
    /// <summary>Exact immutable revision positively matched between Trending and repository details.
    /// Missing on legacy or unverified rows, which do not attest a current Trending shortlist.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TrendingFeedRevision { get; set; }
    /// <summary>Older feed labels retained only for a read-only historical view. Never grants eligibility.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UnavailableCohortHistory { get; set; }
    public string IntegrityStatus { get; set; } = "unverified";
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime? IgnoredUtc { get; set; }
    public bool NoticePending { get; set; }
    public DateTime? NoticeDeferredUntilUtc { get; set; }
}

public sealed class ModelDiscoveryCatalog
{
    public int SchemaVersion { get; set; } = 1;
    public List<ModelDiscoveryCandidate> Candidates { get; set; } = new();
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    /// <summary>Successful broad-cohort observation; exact repository lookups never renew it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastBroadSuccessUtc { get; set; }
    /// <summary>Historical date of a positively observed bounded Standard Trending feed with no known
    /// Trending gaps or catalog clipping. Never a current shortlist, eligibility, or freshness receipt.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastConfirmedBoundedTrendingUtc { get; set; }
    /// <summary>Unavailable feeds in the exact stored broad observation. Null means its breadth
    /// was not recorded; an empty list means no configured feed was wholly unavailable.
    /// This does not attest individual repository details or capacity.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UnavailableBroadCohorts { get; set; }
    /// <summary>Otherwise available feeds with positively failed repository detail checks.
    /// No repository IDs or provider data are retained here. Null is legacy/unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? IncompleteBroadRepositoryCohorts { get; set; }
    /// <summary>The most recent broad attempt failed. Exact lookup success cannot clear this.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool BroadRefreshFailed { get; set; }
    /// <summary>When the stored broad discovery was capacity-limited. An exact repository lookup
    /// does not reset or renew this observation. Absence does not prove broad completeness.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CapacityLimitedBroadRefreshUtc { get; set; }
    public DateTime? NextRefreshUtc { get; set; }
    public string? LastErrorCode { get; set; }
}

public sealed class ModelDiscoveryRefreshResult
{
    public string Outcome { get; set; } = string.Empty;
    public int CandidateCount { get; set; }
    /// <summary>Observation timestamp for a successful refresh performed by this call, never a cached or refused result.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ObservedUtc { get; set; }
    public DateTime? NextRefreshUtc { get; set; }
    public string? ErrorCode { get; set; }
    public string? ReasonCode { get; set; }
    /// <summary>Public feed categories unavailable during this individual refresh, if any.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UnavailableCohorts { get; set; }
    /// <summary>Otherwise available feeds with incomplete repository details in this refresh.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? IncompleteRepositoryCohorts { get; set; }
    public string? Message { get; set; }
}

public static class ModelDiscoveryPolicyValues
{
    public const string EvaluationAsk = "ask";
    public const string EvaluationAlwaysEvaluateSuitable = "always_evaluate_suitable";
    public const string PromotionAskBeforeReplacing = "ask_before_replacing";
    public const string PromotionAutoPromoteClearlyBetter = "auto_promote_clearly_better";
    public const string PromotionNeverReplacePinnedOrManual = "never_replace_pinned_or_manual";
}

public sealed class ModelDiscoveryPolicySettings
{
    public int SchemaVersion { get; set; } = 1;
    public string EvaluationPolicy { get; set; } = ModelDiscoveryPolicyValues.EvaluationAsk;
    public string PromotionPolicy { get; set; } = ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing;
}

public sealed record ModelDiscoveryPolicyLoadResult(
    ModelDiscoveryPolicySettings Settings,
    string? WarningCode);

public enum ModelDiscoveryPromotionAction
{
    AskBeforeReplacing,
    AutoPromote,
    NeverReplace
}

public sealed record ModelDiscoveryPolicyAction(bool Enabled, string ReasonCode);

public sealed record ModelDiscoveryPolicyDecision(
    ModelDiscoveryPolicyAction Notify,
    ModelDiscoveryPolicyAction AutoEvaluate,
    ModelDiscoveryPromotionAction PromotionAction,
    string PromotionReasonCode)
{
    public bool AutoPromote => PromotionAction == ModelDiscoveryPromotionAction.AutoPromote;
    public bool NeverReplace => PromotionAction == ModelDiscoveryPromotionAction.NeverReplace;
}
