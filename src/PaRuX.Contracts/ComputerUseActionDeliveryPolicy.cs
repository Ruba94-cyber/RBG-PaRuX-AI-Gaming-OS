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

    public static bool IsConsistent(uint mask, int attempted, int delivered)
        => attempted is > 0 and <= MaximumActionOrdinals
        && delivered >= 0 && delivered <= attempted
        && (mask >> attempted) == 0
        && BitOperations.PopCount(mask) == delivered;
}
