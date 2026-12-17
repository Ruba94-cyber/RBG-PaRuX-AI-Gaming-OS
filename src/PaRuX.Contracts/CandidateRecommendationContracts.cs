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
    string? WithdrawBlockCode = null)
{
    public const string ExactReadbackProtocolV1 = "exact-active-publisher-pin-v1";

    // Optional on the additive status wire, including for old Core builds.
    // The marker is present even when no active recommendation exists.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExactReadbackProtocol { get; init; }

    /// <summary>Publisher identity from the admitted saved proof, not a new verification or a live runtime probe.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateUtilityReviewedPublisherPin? ActivePublisherPin { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateRecommendationRollbackTarget? PreviousTarget { get; init; }

    // Historical recommendations are not eligible to route, but still have a
    // saved disposition that the owner can explicitly remove.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateRecommendationWithdrawalTarget? HistoricalWithdrawalTarget { get; init; }
}

/// <summary>Saved destination of a possible rollback. This snapshot does not attest current runtime admissibility.</summary>
public sealed record CandidateRecommendationRollbackTarget(string CandidateKey, string ManagedFileName,
    string Revision, DateTime PromotedUtc, CandidateUtilityReviewedPublisherPin PublisherPin)
{
    public bool IsValid() =>
        CandidateKey is { Length: 64 } && CandidateKey.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
        && ManagedFileName is { Length: > 5 and <= 240 } && ManagedFileName.Trim() == ManagedFileName
        && ManagedFileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && !ManagedFileName.Any(ch => char.IsControl(ch) || char.IsSurrogate(ch)
            || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format
            || ch is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
        && ModelRevisionIdentity.IsValid(Revision) && PromotedUtc.Kind == DateTimeKind.Utc
        && PromotedUtc > DateTime.UnixEpoch && PublisherPin?.IsValid() == true;
}

/// <summary>Identity of a saved historical recommendation, not an active routing recommendation.</summary>
public sealed record CandidateRecommendationWithdrawalTarget(string CandidateKey, string ManagedFileName,
    string Revision, DateTime PromotedUtc);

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
public sealed record RollbackCandidateRecommendationRequest(long ExpectedGeneration, bool Confirmed)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReviewedConfirmed { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CandidateRecommendationRollbackTarget? ReviewedPrevious { get; init; }

    /// <summary>An older Core sees Confirmed=false, not permission to roll back without the reviewed target.</summary>
    public static RollbackCandidateRecommendationRequest ForReviewedPrevious(long expectedGeneration,
        CandidateRecommendationRollbackTarget previous) => new(expectedGeneration, Confirmed: false)
        { ReviewedConfirmed = true, ReviewedPrevious = previous };
}

/// <summary>
/// Typed outcome of a promote, rollback or withdrawal attempt. HTTP: 200 Committed; 409 stale/blocked/refused (including a failed
/// transition whose runtime was restored); 503 unavailable (Gaming, shutdown, unreadable state or policy, runtime left stopped).
/// </summary>
public sealed record CandidateRecommendationTransitionResponse(
    string Outcome, string ReasonCode, string Message, long Generation, bool? RuntimeRestored);
