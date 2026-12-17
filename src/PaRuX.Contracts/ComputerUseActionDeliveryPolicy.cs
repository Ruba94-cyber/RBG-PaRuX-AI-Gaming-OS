using System.Numerics;

namespace PaRuX.Contracts;

/// <summary>Redacted executor dispatch evidence. The first recognized action is bit 0.
/// A set bit means the executor recorded dispatch, not that the desired effect or goal
/// was observed. This carries no action content and has no authorization effect.</summary>
public static class ComputerUseActionDeliveryPolicy
{
    public const int MaximumActionOrdinals = 15;

    internal const string ActionAttestationsField = "guiActionAttestations";

    // Optional evidence can be absent, but a case variant is not absence.
    // Unknown unrelated envelope fields remain outside this check.
    internal static bool IsCanonicalEnvelopeField(string fieldName) =>
        !string.Equals(fieldName, ActionAttestationsField, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fieldName, ActionAttestationsField, StringComparison.Ordinal);

    // Match Core's preflight for a summary claiming it is ready. Some
    // historical unsigned summaries omit the step count; they remain readable
    // but no contradiction may be ignored when the field is present.
    internal static bool HasConsistentReadySummary(int attempted, int? steps, int passedAssertions,
        int readbackChecks, bool requiresGuiTest, bool finalReadbackVerified) =>
        attempted > 0 && (steps is null || attempted <= steps)
        && passedAssertions <= attempted && readbackChecks <= attempted
        && (requiresGuiTest || !finalReadbackVerified);

    // One successful readback may cover several controls. A positive final
    // observation still requires at least one successful recorded check.
    internal static bool HasConsistentFinalReadbackObservation(
        bool finalReadbackVerified, int distinctControls, int distinctWindows, int checks, int failures) =>
        (!finalReadbackVerified && distinctControls == 0 && distinctWindows == 0) || failures < checks;

    public static bool IsConsistent(uint mask, int attempted, int delivered)
        => attempted is > 0 and <= MaximumActionOrdinals
        && delivered >= 0 && delivered <= attempted
        && (mask >> attempted) == 0
        && BitOperations.PopCount(mask) == delivered;
}
