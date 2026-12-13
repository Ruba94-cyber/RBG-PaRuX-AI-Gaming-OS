using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record ReviewedRuntimeInstall(string Backend, string Tag, string? Variant)
{
    internal static ReviewedRuntimeInstall? Capture(string backend, RuntimeBuildOption build) =>
        string.Equals(backend, build.Backend, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(build.Tag)
            ? new(backend, build.Tag, VariantOrNull(build.Variant)) : null;

    internal bool IsSameJob(RuntimeInstallStatus status, string expectedId) =>
        string.Equals(status.Id, expectedId, StringComparison.Ordinal) &&
        Guid.TryParseExact(expectedId, "N", out var jobId) && jobId != Guid.Empty &&
        string.Equals(status.Backend, Backend, StringComparison.Ordinal) &&
        string.Equals(status.Tag, Tag, StringComparison.Ordinal);

    internal string DescribeCompletion(string displayName, RuntimeInstallStatus completed, bool italian)
    {
        string L(string en, string it) => italian ? it : en;
        if (Backend == "media-comfyui")
        {
            string? actualVariant = VariantOrNull(completed.Variant);
            if ((Variant != null && !string.Equals(Variant, actualVariant, StringComparison.Ordinal))
                || (actualVariant != null && !IsLabel(actualVariant)))
                return Unconfirmed(italian);
            return displayName + L(" install completed: ", " installazione completata: ") + Tag
                + (actualVariant is null ? "" : " / " + actualVariant) + ".";
        }

        // For text, completion only attests that the candidate finished installing.
        // Core may explicitly keep an incumbent, or provide no activation evidence.
        string? active = completed.ActiveTag;
        string? decision = completed.PerformanceDecision;
        if (decision is ("accepted" or "first-install") && string.Equals(active, Tag, StringComparison.Ordinal))
            return displayName + L(" updated to ", " aggiornato a ") + Tag + ".";
        if (decision is ("rejected" or "deferred") && IsLabel(active) && !string.Equals(active, Tag, StringComparison.Ordinal))
            return displayName + L(" candidate installed: ", " candidato installato: ") + Tag
                + L(" · still active: ", " · ancora attiva: ") + active
                + (decision == "rejected" ? L(" · performance check rejected the candidate.", " · verifica prestazioni: candidato rifiutato.")
                    : L(" · performance check deferred.", " · verifica prestazioni rinviata."));

        return displayName + L(" candidate installed: ", " candidato installato: ") + Tag
            + L(" · activation not confirmed.", " · attivazione non confermata.");
    }

    internal static string Unconfirmed(bool italian) => italian
        ? "Esito dell’installazione non confermato. Controlla lo stato del runtime prima di riprovare."
        : "Install result not confirmed. Check runtime status before trying again.";

    private static string? VariantOrNull(string? variant) => string.IsNullOrEmpty(variant) ? null : variant;

    private static bool IsLabel(string? value)
    {
        if (value is not { Length: > 0 and <= 160 }) return false;
        foreach (char ch in value)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '_' or '+')) return false;
        return true;
    }
}
