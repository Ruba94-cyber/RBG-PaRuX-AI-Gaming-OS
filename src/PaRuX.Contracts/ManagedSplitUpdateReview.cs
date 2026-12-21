namespace PaRuX.Contracts;

/// <summary>Owner-visible installed set identity; never a download or install request.</summary>
public sealed record ManagedSplitUpdateReviewRequest(string FileName, string RepoId, string InstalledRevision,
    string FirstPartSha256, string InstalledLicense, long InstalledTotalBytes, int PartCount, string InstalledSetFingerprint);

/// <summary>Point-in-time comparison only. No installation job or reusable consent is issued.</summary>
public sealed record ManagedSplitUpdateReview(ManagedSplitUpdateReviewRequest Reviewed, string Status,
    string? PublisherRevision = null, string? PublisherLicense = null, long? PublisherTotalBytes = null,
    int? ChangedParts = null);

/// <summary>One read-only observation of local shards against their existing recorded pins, not publisher or runtime evidence.</summary>
public sealed record ManagedSplitLocalReview(ManagedSplitUpdateReviewRequest Reviewed, string Status,
    DateTimeOffset? VerifiedUtc = null)
{
    public const long MaximumReviewBytes = 32L << 30;
}
