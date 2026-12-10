using System;
using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class GoalResearchSavedCollectionPresenter
{
    internal readonly record struct Lines(string Heading, string? SavedTime);

    internal enum DraftStage { Extraction, Synthesis, Design }

    internal static string PresentDraftRoute(DraftStage stage, string? modelName, GoalResearchStageRouteView? route,
        bool usedStandardFallback, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (modelName is not { Length: > 0 and <= 255 } || modelName != modelName.Trim()
            || modelName[^1] == '.')
            return Text("Saved model not verified.", "Modello salvato non verificato.");
        foreach (char character in modelName)
            if (character is '/' or '\\' or ':' || char.IsControl(character)
                || char.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)
                return Text("Saved model not verified.", "Modello salvato non verificato.");

        string expected = stage switch
        {
            DraftStage.Extraction => "standard",
            DraftStage.Synthesis => "reasoning",
            DraftStage.Design => "coding",
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        string noRoute = Text(" · local routing details not verified", " · instradamento locale non verificato");
        if (route is null)
            return modelName + (usedStandardFallback
                ? Text(" · saved Standard fallback", " · ripiego Standard salvato")
                : string.Empty) + noRoute;
        string? backend = route.RuntimeBackend switch { "text-cuda" => "CUDA", "text-vulkan" => "Vulkan", _ => null };
        if (backend is null || route.RequestedRole != expected
            || route.ResolvedRole is not ("standard" or "reasoning" or "coding" or "fast")
            || usedStandardFallback && route.ResolvedRole != "standard")
            return modelName + noRoute;

        string summary = modelName + " · " + expected + " → " + route.ResolvedRole + " · "
            + Text("local runtime ", "runtime locale ") + backend;
        if (usedStandardFallback) summary += Text(" · Standard fallback", " · ripiego Standard");

        const string prefix = "ld1-sha256:";
        if (route.LaunchConfigurationFingerprint is { Length: 75 } scope
            && scope.StartsWith(prefix, StringComparison.Ordinal) && IsLowerHex(scope.AsSpan(prefix.Length)))
        {
            summary += Text(" · launch ID prefix ", " · prefisso ID di avvio ") + scope.Substring(prefix.Length, 12);
            if (route.VerifiedAtLaunchModelSha256 is { Length: 64 } sha && IsLowerHex(sha.AsSpan()))
                summary += Text(" · model SHA-256 prefix at launch ", " · prefisso SHA-256 del modello all’avvio ") + sha[..12];
        }
        return summary;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (char digit in value)
            if (digit is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }

    internal static Lines? Present(GoalResearchScheduleDetails details, bool italian, CultureInfo? format = null)
    {
        if (details.LastCollection is not { } saved) return null;

        Guid? latest = details.Overview.LastSettledRunId;
        string heading = latest is not { } exact || exact == Guid.Empty || saved.RunId == Guid.Empty
            ? (italian ? "Origine della raccolta di fonti salvata non verificata." : "Saved source collection origin unverified.")
            : exact == saved.RunId
                ? (italian ? "Fonti salvate dall’ultima esecuzione conclusa." : "Saved sources from the latest settled run.")
                : (italian ? "Fonti conservate da un’esecuzione precedente." : "Sources retained from a previous run.");

        string? time = saved.SavedUtc == default ? null
            : (italian ? "Raccolta salvata il: " : "Collection saved: ")
                + saved.SavedUtc.ToLocalTime().ToString("g", format ?? CultureInfo.CurrentCulture);
        return new(heading, time);
    }
}
