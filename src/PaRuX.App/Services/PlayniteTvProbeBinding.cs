using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One nonrenewable TV observation scope. Only the exact watcher and ticket may carry its selection.</summary>
internal sealed class PlayniteTvProbeBinding(object watcher, CancellationTokenSource ticket, string normalizedSelection, object incarnation)
{
    internal bool IsCurrent(object? currentWatcher, CancellationTokenSource? currentTicket,
        string? armedSelection, string? liveSelection, object currentIncarnation) =>
        ReferenceEquals(watcher, currentWatcher) && ReferenceEquals(ticket, currentTicket)
        && !ticket.IsCancellationRequested && ReferenceEquals(incarnation, currentIncarnation)
        && string.Equals(normalizedSelection, armedSelection, StringComparison.Ordinal)
        && string.Equals(normalizedSelection, liveSelection, StringComparison.Ordinal);

    internal bool MayCarryStartupAbsence(PlayniteTvProbeTrigger trigger, bool hasBaseline,
        object? currentWatcher, CancellationTokenSource? currentTicket,
        string? armedSelection, string? liveSelection, object currentIncarnation,
        TimeSpan monotonicAge, TimeSpan wallAge) =>
        trigger == PlayniteTvProbeTrigger.ConnectionChanged && !hasBaseline &&
        IsCurrent(currentWatcher, currentTicket, armedSelection, liveSelection, currentIncarnation) &&
        PlayniteTvConnectionGate.IsStartupAbsenceFresh(monotonicAge, wallAge);
}

/// <summary>Read-only Launcher row. Its sample can never authorize a launch.</summary>
internal sealed class PlayniteLauncherTvObservation
{
    internal sealed record Selection(ConsoleTvEntry[] History, string? LegacyId, bool LegacyAssigned)
    {
        internal bool HasChoice => History.Any(e => e.Selected) || LegacyId is not null;

        internal bool SameAs(Selection other) =>
            string.Equals(LegacyId, other.LegacyId, StringComparison.OrdinalIgnoreCase)
            && LegacyAssigned == other.LegacyAssigned
            && History.Select(Key).SequenceEqual(other.History.Select(Key));

        private static (string Id, bool Selected, string? Code) Key(ConsoleTvEntry e) =>
            (e.StableId.ToUpperInvariant(), e.Selected, e.Selected ? e.MonitorCode?.ToUpperInvariant() : null);
    }

    internal sealed record Ticket(Selection Selection);
    private Selection? _selection;
    private Ticket? _pending;
    private string _state = "none";
    private SeenModes? _modes;

    // Project only display measurements: no names, endpoint IDs or stable identifiers.
    private sealed record SeenModes(int Count, int Width, int Height, int RefreshHz);

    internal string? ModeDetailForSelection(Selection selection, Func<string, string, string> t)
    {
        if (ForSelection(selection) != "connected" || _modes is not { } modes) return null;
        if (modes.Count > 1)
            return t($"{modes.Count} selected TVs in the Windows display list", $"{modes.Count} TV selezionate nell’elenco schermi di Windows");
        if (modes.Width is < 1 or > 32768 || modes.Height is < 1 or > 32768) return null;
        string resolution = $"{modes.Width} × {modes.Height}";
        if (modes.RefreshHz is > 0 and <= 1000) resolution += $" · {modes.RefreshHz} Hz";
        return t("Windows mode: ", "Modalità Windows: ") + resolution;
    }

    internal static Selection Capture(IEnumerable<ConsoleTvEntry?>? history, bool migrated, string? legacyId,
        IEnumerable<ConsoleDisplayAssignment>? roles)
    {
        var entries = ConsoleTvRegistry.Sanitize(history).OrderBy(e => e.StableId, StringComparer.OrdinalIgnoreCase).ToArray();
        if (migrated || entries.Any(e => e.Selected)) return new(entries, null, false);
        if (string.IsNullOrWhiteSpace(legacyId)) return new(entries, null, false);
        var matching = roles?.Where(r => r is not null
            && string.Equals(r.DisplayId, legacyId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return new(entries, legacyId, ConsoleDisplaySelectionPolicy.ValidDisplayId(legacyId)
            && matching is [{ Role: ConsoleDisplaySelectionPolicy.TvRole }]);
    }

    internal bool UpdateSelection(Selection selection)
    {
        if (_selection?.SameAs(selection) == true) return false;
        _selection = selection;
        _pending = null;
        _state = selection.HasChoice ? "unknown" : "none";
        _modes = null;
        return true;
    }

    internal string ForSelection(Selection selection) => _selection?.SameAs(selection) == true
        ? _state : selection.HasChoice ? "unknown" : "none";

    internal Ticket? BeginProbe() => _pending is null && _selection is { HasChoice: true } selection
        ? _pending = new(selection) : null;

    internal bool AbandonPendingProbe()
    {
        if (_pending is null) return false;
        _pending = null;
        return true;
    }

    internal void CompleteProbe(Ticket ticket, Selection live, GamingDisplaySnapshotDto? snapshot)
    {
        UpdateSelection(live);
        if (!ReferenceEquals(ticket, _pending)) return;

        string seen = "unknown";
        SeenModes? modes = null;
        if (snapshot is { Supported: true, InventoryIncomplete: false, Displays: not null }
            && !snapshot.Displays.Any(row => row is null))
        {
            if (ticket.Selection.LegacyId is { } id)
            {
                // Endpoint-only selections have no stable hardware identity to
                // disambiguate a reused Windows alias during enumeration.
                // Keep the legacy status as conservative as remembered TVs.
                var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (ticket.Selection.LegacyAssigned && snapshot.Displays
                    .Where(row => row.Width > 0 && row.Height > 0)
                    .All(row => ConsoleDisplaySelectionPolicy.ValidDisplayId(row.DisplayId)
                        && endpoints.Add(row.DisplayId)))
                {
                    var rows = snapshot.Displays.Where(row => string.Equals(row.DisplayId, id, StringComparison.OrdinalIgnoreCase))
                        .Take(2).ToArray();
                    seen = rows.Length == 0 ? "absent"
                        : rows is [{ Width: > 0, Height: > 0 }] ? "connected" : "unknown";
                    if (seen == "connected") modes = Measurements(rows);
                }
            }
            else
            {
                // Reuse the same ambiguity and remembered-TV matching rules as
                // startup, but only one already observed sample; no extra I/O.
                var rows = ConsoleStartupTvProbe.ReadSelectedTvModes(ticket.Selection.History, snapshot);
                seen = rows is null ? "unknown" : rows.Count > 0 ? "connected" : "absent";
                if (seen == "connected") modes = Measurements(rows!);
            }
        }

        if (!ReferenceEquals(ticket, _pending)) return;
        _pending = null;
        _state = seen;
        _modes = modes;

        static SeenModes Measurements(IReadOnlyList<GamingDisplayModeDto> rows) =>
            rows.Count == 1 ? new(1, rows[0].Width, rows[0].Height, rows[0].RefreshRateHz) : new(rows.Count, 0, 0, 0);
    }
}
