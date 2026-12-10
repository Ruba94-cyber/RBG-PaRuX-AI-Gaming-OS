using System;
using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class GoalResearchSavedCollectionPresenter
{
    internal readonly record struct Lines(string Heading, string? SavedTime);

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
