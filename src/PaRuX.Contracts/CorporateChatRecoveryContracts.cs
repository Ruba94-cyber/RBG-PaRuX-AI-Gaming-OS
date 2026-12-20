namespace PaRuX.Contracts;

public sealed record CorporateChatRecoveryReview(Guid ReviewId, string StarterName, long StarterBytes)
{
    internal bool IsDisplayable => ReviewId != Guid.Empty
        && CorporateModelImportPolicy.IsAcceptableModel(StarterName, StarterBytes)
        && StarterName == StarterName.Trim()
        && !StarterName.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*');
}
public sealed record ApplyCorporateChatRecoveryRequest(Guid ReviewId);
public sealed record CorporateChatRecoveryReceipt(Guid ReviewId, string StarterName, long StarterBytes);
