using System;

namespace PaRuX.Contracts;

internal static class KnowledgeIndexRunControl
{
    internal static bool CanShowStop(string state, Guid? revision) =>
        state is "running" or "paused" && revision is Guid exact && exact != Guid.Empty;

    internal static bool ShouldPoll(string state, Guid? revision, Guid? requestedStop) =>
        state == "running" || (state == "paused" && revision is Guid exact
            && exact != Guid.Empty && exact == requestedStop);

    // Evaluate while the retained folder run still owns its server-side reservation.
    internal static bool MatchesCurrent(Guid? expected, Guid retained) =>
        expected is null || (expected != Guid.Empty && expected == retained);
}
