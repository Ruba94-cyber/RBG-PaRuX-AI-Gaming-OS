using System;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Exact saved previous target shown before the owner's existing rollback consent.</summary>
internal sealed record RecommendationRollbackReview(long Generation, string ActiveCandidateKey,
    CandidateRecommendationRollbackTarget Previous)
{
    internal static RecommendationRollbackReview? Capture(CandidateRecommendationStatusResponse? status) =>
        status is { State: "Active", Generation: >= 0, GamingActive: false, ManualPinReason: null,
            PreviousAvailable: true, CanRollback: true, ActiveCandidateKey.Length: 64, PreviousTarget: { } previous }
        && status.ActiveCandidateKey.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
        && previous.IsValid() && previous.CandidateKey != status.ActiveCandidateKey
        ? new(status.Generation, status.ActiveCandidateKey, previous) : null;

    internal bool MatchesAttestedStatus(CandidateRecommendationStatusResponse? currentStatus,
        WorkflowQueueIdentity reviewedPeer, WorkflowQueueIdentity? observedPeer) =>
        reviewedPeer == observedPeer && Capture(currentStatus) == this;

    internal string Describe(bool italian) =>
        (italian ? "Torna a: " : "Return to: ") + Previous.ManagedFileName
        + (italian ? "\nRevisione: " : "\nRevision: ") + Previous.Revision
        + (italian ? "\nRaccomandazione salvata: " : "\nSaved recommendation: ")
        + Previous.PromotedUtc.ToLocalTime().ToString("g", italian ? CultureInfo.GetCultureInfo("it-IT") : CultureInfo.InvariantCulture);
}
