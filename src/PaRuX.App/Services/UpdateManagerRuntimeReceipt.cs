using System;
using System.Collections.Generic;
using System.Linq;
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

internal sealed record ReviewedRuntimeRollback(string Backend, string Tag, string? Variant, string? CudaToolkit)
{
    internal static ReviewedRuntimeRollback? Capture(string backend, RuntimeBuildOption? build)
    {
        if (build is not { InstalledLocally: true } || build.Backend != backend || !IsLabel(build.Tag))
            return null;

        string? variant = string.IsNullOrEmpty(build.Variant) ? null : build.Variant;
        string? toolkit = string.IsNullOrEmpty(build.CudaToolkit) ? null : build.CudaToolkit;
        bool exact = backend switch
        {
            "text-cuda" => variant is null && IsLabel(toolkit),
            "text-vulkan" => variant is null && toolkit is null,
            "media-comfyui" => IsLabel(variant) && toolkit is null,
            _ => false
        };
        return exact ? new(backend, build.Tag, variant, toolkit) : null;
    }

    internal string Label => Tag + (Variant is null ? "" : " / " + Variant)
        + (CudaToolkit is null ? "" : " / CUDA " + CudaToolkit);

    internal static IReadOnlyList<ReviewedRuntimeRollback> Targets(string backend, IEnumerable<RuntimeBuildOption> installed) =>
        installed.Select(row => (Row: row, Target: Capture(backend, row)))
            .Where(item => item.Target is not null)
            .GroupBy(item => item.Target!)
            .Where(group => group.Count() == 1 && !group.Single().Row.IsActive)
            .Select(group => group.Key).ToList();

    internal bool IsObservedActive(IEnumerable<RuntimeBuildOption> observed)
    {
        // A current configured target is not a running or healthy process,
        // and a second observation alone cannot establish what caused it.
        RuntimeBuildOption[] rows = observed.ToArray();
        if (rows.Any(row => Capture(Backend, row) is null)) return false;
        var active = rows.Where(row => row.IsActive).Take(2).ToArray();
        return active is [var row] && Capture(Backend, row) == this
            && rows.Count(row => Capture(Backend, row) == this) == 1;
    }

    private static bool IsLabel(string? value) => value is { Length: > 0 and <= 160 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or '+');
}
