using System.Text.RegularExpressions;

namespace PaRuX.Intelligence;

/// <summary>Recognises a Mixture-of-Experts repository from the publisher's own naming, for any model that appears tomorrow.</summary>
public static class MixtureOfExpertsNaming
{
    private static readonly Regex ActiveParamsName = new(
        @"(^|[-_/ ])A\d+(\.\d+)?B([-_. ]|$)|moe", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True for repositories that name their active parameters ("35B-A3B", "26B-A4B") or say MoE.</summary>
    public static bool LooksLike(string? repoId) => !string.IsNullOrWhiteSpace(repoId) && ActiveParamsName.IsMatch(repoId);
}
