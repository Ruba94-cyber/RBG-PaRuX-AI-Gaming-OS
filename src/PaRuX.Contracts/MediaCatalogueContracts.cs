namespace PaRuX.Contracts;

/// <summary>Media catalogue as shown in the Model Hub (GET /api/v1/media/catalogue). Fit, size and tier are
/// planning data: fit is an estimate, tier is the catalogue's DECLARED quality tier and is never a measurement.</summary>
public sealed class MediaCatalogueResponse
{
    public int CatalogueVersion { get; set; }
    public string HardwareSummary { get; set; } = string.Empty;
    public List<MediaCatalogueCapabilityDto> Capabilities { get; set; } = new();
    /// <summary>Last successful Hugging Face discovery refresh (UTC), or null when discovery never succeeded on this PC.</summary>
    public DateTime? DiscoveryLastSuccessUtc { get; set; }
    /// <summary>Read-only cache status: never_refreshed, ok, stale_cached, refresh_required,
    /// newer_catalogue, offline_cached, offline_unavailable, failed_cached or unavailable.</summary>
    public string DiscoveryStatus { get; set; } = "never_refreshed";
}

public sealed class MediaCatalogueCapabilityDto
{
    /// <summary>image.generate, image.edit, video.generate, audio.music or audio.speak.</summary>
    public string CapabilityId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    /// <summary>What Automatic mode would use for this capability right now, and why.</summary>
    public string AutomaticExplanation { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? AutomaticNote { get; set; }
    public string? AutomaticFile { get; set; }
    public List<MediaCatalogueEntryDto> Entries { get; set; } = new();
}

public sealed record MediaWorkflowCompanionRequirement(string Role, string FileName, long? ListedBytes)
{
    public string? ModelFolder { get; init; }
    public MediaWorkflowCompanionSource? RecordedSource { get; init; }
}

public sealed record MediaWorkflowCompanionSource(string Repository, string PublisherPath, string Revision, string Sha256, string License);

public static class MediaWorkflowPreparationRules
{
    public const long MaximumFileBytes = 1024L * 1024 * 1024 * 1024;

    public static bool AllowsCompanionFolder(string? role, string? folder) => (role, folder) is
        ("text_encoder", "text_encoders") or ("vae", "vae") or ("diffusion_model", "diffusion_models");

    public static bool AllowsCheckpointFolder(string? folder) => folder is "diffusion_models" or "checkpoints";

    public static bool IsCanonicalSource(MediaWorkflowCompanionSource source, string fileName, long? bytes) =>
        bytes is > 0 and <= MaximumFileBytes && fileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
        && ModelLicenseReviewRules.IsConservativePermissiveSpdx(source.License)
        && source.Revision is { Length: 40 or 64 } && ModelRevisionIdentity.Normalize(source.Revision) == source.Revision
        && source.Sha256 is { Length: 64 } && source.Sha256.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
        && source.Repository is { Length: > 0 and <= 201 } && source.Repository.Split('/') is [var owner, var repo]
        && owner.Length <= 100 && repo.Length <= 100 && IsSegment(owner) && IsSegment(repo)
        && source.PublisherPath is { Length: > 0 and <= 300 } && source.PublisherPath.Split('/') is { Length: > 0 } segments
        && segments[^1] == fileName && segments.All(IsSegment);

    private static bool IsSegment(string segment) => segment.Length is > 0 and <= 200
        && char.IsAsciiLetterOrDigit(segment[0]) && !segment.Contains("..", StringComparison.Ordinal)
        && !segment.EndsWith(".", StringComparison.Ordinal)
        && segment.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');
}

public sealed record MediaWorkflowRequirements(string VariantId, string FamilyId, string CapabilityId, string Repository,
    string PublisherPath, string FileName, string Revision, long SizeBytes, string Sha256, string License,
    DateTime PublisherObservedUtc, string Input, string Output, IReadOnlyList<MediaWorkflowCompanionRequirement> Companions)
{
    public string? CheckpointFolder { get; init; }
}

/// <summary>Time-only half of discovery freshness. Does not certify a successful refresh or network access.</summary>
public static class MediaCatalogueObservation
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    public static bool IsCurrent(DateTime? observed, DateTime nowUtc) =>
        nowUtc.Kind == DateTimeKind.Utc && observed is { Kind: DateTimeKind.Utc } date
        && date != default && date <= nowUtc && nowUtc - date <= Window;
}

public sealed class MediaCatalogueEntryDto
{
    public string VariantId { get; set; } = string.Empty;
    public string FamilyId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CapabilityId { get; set; } = string.Empty;
    /// <summary>standard or uncensored, as declared by the repository itself.</summary>
    public string Lane { get; set; } = "standard";
    public string Precision { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    /// <summary>exact_listing or derived_from_parameters.</summary>
    public string SizeBasis { get; set; } = string.Empty;
    public string License { get; set; } = string.Empty;
    /// <summary>Declared quality tier 1-5. Declared by the catalogue, not measured on this PC.</summary>
    public int DeclaredTier { get; set; }
    /// <summary>fits, offload, too_large or unknown.</summary>
    public string FitClass { get; set; } = "unknown";
    public string FitReason { get; set; } = string.Empty;
    public long EstimatedVramBytes { get; set; }
    /// <summary>Advisory classification for a discovered Standard offer against one observed managed package's
    /// dedicated adapter capacity: fits/offload/too_large, or unknown. Null retains the legacy catalogue policy.
    /// This is not current free VRAM, runtime compatibility, or a measurement.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ManagedComfyCapacityFit { get; set; }
    /// <summary>supported (PaRuX has a validated workflow) or resolver_only.</summary>
    public string Support { get; set; } = "resolver_only";
    public string SupportReason { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? SupportNote { get; set; }

    /// <summary>Input declared by the shipped video graph only; not local runtime, checkpoint or job evidence.
    /// Null when unavailable, blocked or not a supported video family.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? BundledVideoGraphAcceptsStartImage { get; set; }
    /// <summary>Embedded graph prerequisites for this exact public listing, not local runtime or installation evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MediaWorkflowRequirements? WorkflowRequirements { get; set; }
    public bool Installed { get; set; }
    public bool Downloadable { get; set; }
    public bool IsRecommended { get; set; }
    public bool UsedAutomatically { get; set; }
    public string Reason { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? ReasonNote { get; set; }
    public List<string> Evidence { get; set; } = new();
    /// <summary>True when the entry was discovered on Hugging Face rather than curated by PaRuX ("discovered, not curated").</summary>
    public bool Discovered { get; set; }
    /// <summary>Discovered entries only: the highest fit-then-popularity-then-recency runnable candidate for its capability and lane.</summary>
    public bool IsBestProposed { get; set; }
    public long Downloads { get; set; }
    public long Likes { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    /// <summary>Pinned commit the listing was read at (also baked into <see cref="DownloadUrl"/>).</summary>
    public string Revision { get; set; } = string.Empty;
    /// <summary>File SHA-256 exactly as listed by Hugging Face (empty when not listed).</summary>
    public string Sha256 { get; set; } = string.Empty;
    /// <summary>Honest provenance label, for example "discovered, not curated".</summary>
    public string SourceLabel { get; set; } = string.Empty;
    public string LaneEvidence { get; set; } = string.Empty;
}

/// <summary>GET /api/v1/media/discovery: the discovered (not curated) media candidates, per capability and lane.</summary>
public sealed class MediaDiscoveryResponse
{
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? LastSuccessUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public string Status { get; set; } = "never_refreshed";
    public string HardwareSummary { get; set; } = string.Empty;
    /// <summary>Each entry carries CapabilityId, Lane, IsBestProposed and Reason.</summary>
    public List<MediaCatalogueEntryDto> Candidates { get; set; } = new();
}

/// <summary>GET /api/v1/media/discovery/search: explicit read-only upstream Hugging Face search; persists metadata-only cache locally and never downloads.</summary>
public sealed class MediaDiscoverySearchResponse
{
    public string Status { get; set; } = "ok";
    public string Message { get; set; } = string.Empty;
    public List<MediaDiscoverySearchCandidateDto> Candidates { get; set; } = new();
}

public sealed class MediaDiscoverySearchCandidateDto
{
    public string Key { get; set; } = string.Empty;
    public string RepoId { get; set; } = string.Empty;
    public string Revision { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    /// <summary>Server-derived revision-pinned Hugging Face resolve URL; never accepted from the client.</summary>
    public string DownloadUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string Capability { get; set; } = string.Empty;
    public string Lane { get; set; } = "standard";
    public string? LaneEvidence { get; set; }
    public string RegistryFamilyId { get; set; } = string.Empty;
    public string Precision { get; set; } = "unknown";
    public double ParametersBillion { get; set; }
    public string License { get; set; } = string.Empty;
    public bool Downloadable { get; set; }
    public long Downloads { get; set; }
    public long Likes { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    /// <summary>Why PaRuX cannot run this file yet (format/loader not verified). Null when the family loader is supported.
    /// A blocked result is listed for information only and is never offered for download.</summary>
    public string? ExecutionBlockedReason { get; set; }

    /// <summary>Input declared by the shipped video graph only; not local runtime, checkpoint or job evidence.
    /// Null when unavailable, blocked or not a supported video family.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? BundledVideoGraphAcceptsStartImage { get; set; }
}

public static class MediaCatalogueActionPolicy
{
    public static bool CanInstallAutomatically(string? support, bool downloadable) =>
        downloadable && string.Equals(support, "supported", StringComparison.OrdinalIgnoreCase);
}

/// <summary>POST /api/v1/media/discovery/refresh outcome.</summary>
public sealed class MediaDiscoveryRefreshResultDto
{
    /// <summary>ok, cooldown, offline_cached, failed_cached, skipped_gaming or busy.</summary>
    public string Outcome { get; set; } = string.Empty;
    public int CandidateCount { get; set; }
    public int RepositoriesInspected { get; set; }
    public int RepositoriesRejected { get; set; }
    public string? ErrorCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public DateTime? NextRefreshUtc { get; set; }
}
