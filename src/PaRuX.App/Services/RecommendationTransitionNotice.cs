using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class RecommendationTransitionNotice
{
    internal static bool MatchesHttpOutcome(int status, CandidateRecommendationTransitionResponse? receipt)
    {
        if (receipt is not { ReasonCode.Length: > 0 and <= 128 }) return false;
        int expected = receipt.Outcome == "Committed" ? 200
            : receipt.Outcome == "FailedRuntimeStopped"
                || receipt.ReasonCode is ("gaming_active" or "server_stopping" or "store_unreadable" or "withdraw_policy_unavailable") ? 503
            : receipt.ReasonCode == "consent_required" ? 400 : 409;
        return status == expected && (receipt.Outcome, receipt.RuntimeRestored) is
            (("Committed" or "Refused"), null) or ("FailedRestored", true)
            or ("FailedRuntimeStopped", false or null);
    }

    internal static string Build(CandidateRecommendationTransitionResponse? receipt,
        CandidateRecommendationStatusResponse? observed, long reviewedGeneration, bool withdrawal,
        bool italian, Func<string, string> describeWithdrawalBlock)
    {
        if (receipt is { Outcome: "Committed", RuntimeRestored: null }
            && receipt.ReasonCode == (withdrawal ? "recommendation_withdrawn" : "committed")
            && reviewedGeneration >= 0 && receipt.Generation > reviewedGeneration
            && receipt.Generation - reviewedGeneration == (withdrawal ? 1 : 2))
            return withdrawal
                ? italian ? "Raccomandazione rimossa. Il modello in esecuzione e le tue scelte non sono cambiati."
                    : "Recommendation removed. The running model and your choices were not changed."
                : italian ? "Raccomandazione aggiornata." : "Recommendation updated.";

        if (receipt is { Outcome: "Refused", RuntimeRestored: null }
            && reviewedGeneration >= 0 && receipt.Generation == reviewedGeneration
            && IsDocumentedPreWriteRefusal(receipt.ReasonCode, withdrawal))
            return withdrawal ? describeWithdrawalBlock(receipt.ReasonCode) : CandidateReasonText.Explain(receipt.ReasonCode);

        if (receipt is { ReasonCode: { } reason } && !reason.EndsWith("_pending_abort_failed", StringComparison.Ordinal)
            && receipt is ({ Outcome: "FailedRestored", RuntimeRestored: true }
                or { Outcome: "FailedRuntimeStopped", RuntimeRestored: false or null }))
            return italian ? "La modifica non è stata completata. Controlla la raccomandazione e il modello in esecuzione."
                : "The change did not complete. Check the recommendation and the running model.";

        return (italian, observed is { Generation: >= 0 } ? observed.State : null) switch
        {
            (true, "Pending") => "Esito non confermato. C’è una modifica in sospeso; attendi che venga risolta prima di prendere un’altra decisione.",
            (false, "Pending") => "Outcome not confirmed. A change is pending; wait for it to settle before making another decision.",
            (true, "Active" or "Historical" or "None") => "Esito non confermato. Lo stato attuale è stato riletto, ma non conferma l’esito di questa richiesta.",
            (false, "Active" or "Historical" or "None") => "Outcome not confirmed. The current state was refreshed, but it does not confirm this request’s outcome.",
            (true, _) => "Esito non confermato. Lo stato attuale non è disponibile.",
            _ => "Outcome not confirmed. The current state is unavailable."
        };
    }

    // The coordinator also returns Refused after creating a durable Pending
    // record. Recognize only documented pre-write exits and the same review.
    private static bool IsDocumentedPreWriteRefusal(string? reason, bool withdrawal) =>
        reason is ("consent_required" or "transition_in_progress" or "pending_unreconciled")
        || (withdrawal
            ? reason is ("no_current_recommendation" or "withdraw_auto_enabled" or "withdraw_policy_unavailable")
            : reason is ("promotion_reviewed_pin_missing_or_invalid" or "promotion_reviewed_pin_changed"
                or "no_previous_winner" or "rollback_reviewed_previous_changed" or "policy_requires_current_quality_evidence"));
}
