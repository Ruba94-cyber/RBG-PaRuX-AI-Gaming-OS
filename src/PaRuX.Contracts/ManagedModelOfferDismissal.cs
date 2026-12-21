namespace PaRuX.Contracts;

/// <summary>Desktop-only permission to ask to dismiss one displayed model update. Never an install input.</summary>
public sealed record ManagedModelOfferDismissal(Guid ReviewId, string Repository, string FileName,
    string ProposedRevision, string ProposedSha256)
{
    public const string ReviewedListRoute = "/api/v1/updates?includeModelDismissalReview=true";
    public const string DismissRoute = "/api/v1/updates/models/dismiss-reviewed";
}

public sealed record ManagedModelOfferDismissalReview(ManagedModelOfferDismissal Scope, DateTime IssuedUtc, DateTime ExpiresUtc);
public sealed record ManagedModelOfferDismissalReceipt(ManagedModelOfferDismissal Scope, string State);
