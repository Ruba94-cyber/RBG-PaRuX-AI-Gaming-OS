using System;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The active saved recommendation shown in the existing owner withdrawal consent.</summary>
internal sealed record RecommendationWithdrawalReview(long Generation, string CandidateKey,
    string ManagedFileName, string Revision, DateTime PromotedUtc, bool Historical)
{
    internal static RecommendationWithdrawalReview? Capture(CandidateRecommendationStatusResponse? status)
    {
        if (status is not { Generation: >= 0, CanWithdraw: true, WithdrawBlockCode: null }) return null;
        return status switch
        {
            { State: "Active", ActiveCandidateKey: { } key, ActiveManagedFileName: { } name,
                ActiveRevision: { } revision, PromotedUtc: { } utc, HistoricalWithdrawalTarget: null }
                => CaptureTarget(status.Generation, key, name, revision, utc),
            { State: "Historical", ActiveCandidateKey: null, ActiveManagedFileName: null,
                ActiveRevision: null, PromotedUtc: null, HistoricalWithdrawalTarget: { } historical }
                => CaptureTarget(status.Generation, historical.CandidateKey, historical.ManagedFileName,
                    historical.Revision, historical.PromotedUtc, historical: true),
            _ => null
        };
    }

    private static RecommendationWithdrawalReview? CaptureTarget(long generation, string key,
        string name, string revision, DateTime utc, bool historical = false) =>
        key is { Length: 64 } && key.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
        && ModelRevisionIdentity.IsValid(revision) && utc.Kind == DateTimeKind.Utc && utc > DateTime.UnixEpoch
        && name is { Length: > 5 and <= 240 } && name == name.Trim() && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && !name.Any(ch => char.IsControl(ch) || char.IsSurrogate(ch)
            || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format
            || ch is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
        ? new(generation, key, name, revision, utc, historical) : null;

    internal bool MatchesAttestedStatus(CandidateRecommendationStatusResponse? status,
        WorkflowQueueIdentity reviewedPeer, WorkflowQueueIdentity? observedPeer) =>
        reviewedPeer == observedPeer && Capture(status) == this;
}
