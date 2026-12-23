namespace PaRuX.Contracts;

/// <summary>Observable state of the guided media setup, returned to Create and to the web/phone clients.</summary>
public sealed class MediaSetupStatus
{
    public string State { get; set; } = "idle";        // idle | running | completed | failed | cancelled | blocked
    public bool Ready { get; set; }
    /// <summary>Local inventory appears complete; this does not prove file integrity.</summary>
    public bool InventoryReady { get; set; }
    /// <summary>This Core understands the exact Windows local depth pack import. No path or download grant.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalDepthPackImportAvailable { get; set; }
    /// <summary>The fixed managed Cutout destination is observed missing and local import is supported.
    /// No source path, installation/launch authority, or proof of a copied file.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalCutoutModelImportAvailable { get; set; }
    /// <summary>One pinned local music file is available for an explicit offline check, even before runtime setup.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalMusicCheckpointVerificationAvailable { get; set; }
    /// <summary>Point-in-time check of the music file only; it does not attest runtime installation or successful inference.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LocalMusicCheckpointVerifiedUtc { get; set; }
    /// <summary>Opaque Core-session identity of the current verified managed music checkpoint.
    /// No path, digest or execution authority; useful only with an owner-reviewed generation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LocalMusicCheckpointReviewId { get; set; }

    /// <summary>Point-in-time companion check in this Core session, not a continuous integrity guarantee.</summary>
    public DateTime? CompanionsVerifiedUtc { get; set; }
    public string? CurrentStepId { get; set; }
    public string Message { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? MessageNote { get; set; }
    public string? Error { get; set; }
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    /// <summary>Exact checkpoint consent token for the opt-in guided discovery flow.</summary>
    public string? CheckpointOffer { get; set; }
    public string? CheckpointOfferName { get; set; }
    public string? CheckpointOfferSource { get; set; }
    /// <summary>Recorded publisher details for the exact current guided offer; not an integrity or hardware proof.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MediaSetupCheckpointReview? CheckpointReview { get; set; }
    public DateTime? DiscoveryLastSuccessUtc { get; set; }
    /// <summary>Historical display only; never used as a consent or download identifier.</summary>
    public string? HistoricalCheckpointName { get; set; }
    /// <summary>Timestamp of that particular retained row, not the most recent catalogue refresh.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? HistoricalCheckpointObservedUtc { get; set; }
    public List<MediaSetupStepDto> Steps { get; set; } = new();
}

public sealed record MediaSetupCheckpointReview(string Offer, string Type, string FileName, string Repository,
    string Revision, long SizeBytes, string Sha256, string PublisherLicense, string Source)
{
    /// <summary>Optional exact remote file path reviewed for guided music, not a URL or local destination.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PublisherFilePath { get; init; }

    /// <summary>Exact publisher-relative path for a visual discovery pin. Older clients may ignore this display field.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VisualPublisherFilePath { get; init; }
}

public sealed class MediaSetupStepDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;   // done | pending | blocked
    public long SizeBytes { get; set; }
    public string Detail { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public UiNote? DetailNote { get; set; }
    /// <summary>Publisher's licence for what this step downloads (SPDX-style), shown before anything downloads.</summary>
    public string License { get; set; } = string.Empty;
}

/// <summary>Point-in-time inspection of the template registered for this installed file name. Not evidence of the
/// checkpoint bytes, current routing or submitted graph, compatibility, worker identity, network isolation or execution.</summary>
public sealed record InstalledMediaTemplateObservation(string Type, string FileName, string TemplateSha256,
    long TemplateBytes);
