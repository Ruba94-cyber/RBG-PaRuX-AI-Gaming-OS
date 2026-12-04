namespace PaRuX.Contracts;

/// <summary>
/// Desktop-owner read-only inventory of exact game-bound PaRuX ZIP receipts.
/// State is available, verified-empty, unknown, or gaming. Verified-empty is scoped to
/// PaRuX receipts, not third-party mods. None of these states attests game or loader activity.
/// </summary>
public sealed record GameModDropInCardInventoryDto(
    string State, IReadOnlyList<GameModDropInCardReceiptDto> Items);

/// <summary>Path-free point-in-time observation, not approval or a modification credential.</summary>
public sealed record GameModDropInCardReceiptDto(
    string ReceiptId, DateTime CreatedUtc, string State, string ArchiveState)
{
    /// <summary>
    /// Direct prerequisites only: none, verified, not-satisfied, or unknown.
    /// Null from older Core versions means the check is unavailable, not that no prerequisite is recorded.
    /// </summary>
    public string? DependencyState { get; init; }

    /// <summary>
    /// Entire recorded same-game prerequisite chain: none, verified, or unknown.
    /// Missing, stale, ambiguous, cyclic or incompletely observed links are
    /// unknown. Null means unavailable from an older Core. Not loader proof.
    /// </summary>
    public string? TransitiveDependencyState { get; init; }
}
