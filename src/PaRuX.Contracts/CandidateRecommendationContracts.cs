namespace PaRuX.Contracts;

/// <summary>
/// Read-only status of the scoped recommendation (Chat / Standard / Balanced). Reading it never changes routing.
/// "CanPromote" only says nothing prevents a promotion attempt right now (no Pending, no manual pin, no Gaming);
/// a promotion additionally requires a positive evidence proof and an explicit confirmation.
/// "CanWithdraw" is only advisory; updating it requires an exact generation and explicit confirmation.
/// </summary>
public sealed record CandidateRecommendationStatusResponse(
    long Generation,
    string State,
    string? ActiveCandidateKey,
    string? ActiveManagedFileName,
    string? ActiveRevision,
    DateTime? PromotedUtc,
    bool PreviousAvailable,
    bool FallbackAvailable,
    string? ManualPinReason,
    string? ManualPinExplanation,
    bool GamingActive,
    bool CanPromote,
    bool CanRollback,
    string? LastAutomaticReasonCode = null,
    string? LastAutomaticOutcome = null,
    DateTime? LastAutomaticUtc = null,
    bool CanWithdraw = false,
    string? WithdrawBlockCode = null);

/// <summary>Remove the current recommendation from future routing without changing preferences or the runtime.</summary>
public sealed record WithdrawCandidateRecommendationRequest(long ExpectedGeneration, bool Confirmed);

/// <summary>Explicit, confirmed promotion of one exact managed Candidate over the live reference model.</summary>
public sealed record PromoteCandidateRecommendationRequest(
    string CandidateKey, string ManagedFileName, long ExpectedGeneration, bool Confirmed)
{
    public bool ReviewedConfirmed { get; init; }
    public CandidateUtilityReviewedPublisherPin? ReviewedPublisherPin { get; init; }

    /// <summary>Old Core sees Confirmed=false and must refuse; there is deliberately no downgrade to unpinned consent.</summary>
    public static PromoteCandidateRecommendationRequest ForReviewedFile(string candidateKey, string managedFileName,
        long expectedGeneration, CandidateUtilityReviewedPublisherPin pin) =>
        new(candidateKey, managedFileName, expectedGeneration, Confirmed: false)
        {
            ReviewedConfirmed = true,
            ReviewedPublisherPin = pin
        };
}

/// <summary>Explicit, confirmed return to the previously recommended winner.</summary>
public sealed record RollbackCandidateRecommendationRequest(long ExpectedGeneration, bool Confirmed);

/// <summary>
/// Typed outcome of a promote, rollback or withdrawal attempt. HTTP: 200 Committed; 409 stale/blocked/refused (including a failed
/// transition whose runtime was restored); 503 unavailable (Gaming, shutdown, unreadable state or policy, runtime left stopped).
/// </summary>
public sealed record CandidateRecommendationTransitionResponse(
    string Outcome, string ReasonCode, string Message, long Generation, bool? RuntimeRestored);
