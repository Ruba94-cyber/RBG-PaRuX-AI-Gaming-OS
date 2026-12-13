using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>One nonrenewable TV observation scope. Only the exact watcher and ticket may carry its selection.</summary>
internal sealed class PlayniteTvProbeBinding(object watcher, CancellationTokenSource ticket, string normalizedSelection)
{
    internal bool IsCurrent(object? currentWatcher, CancellationTokenSource? currentTicket,
        string? armedSelection, string? liveSelection) =>
        ReferenceEquals(watcher, currentWatcher) && ReferenceEquals(ticket, currentTicket)
        && !ticket.IsCancellationRequested
        && string.Equals(normalizedSelection, armedSelection, StringComparison.Ordinal)
        && string.Equals(normalizedSelection, liveSelection, StringComparison.Ordinal);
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
        return true;
    }

    internal string ForSelection(Selection selection) => _selection?.SameAs(selection) == true
        ? _state : selection.HasChoice ? "unknown" : "none";

    internal Ticket? BeginProbe() => _pending is null && _selection is { HasChoice: true } selection
        ? _pending = new(selection) : null;

    internal void CompleteProbe(Ticket ticket, Selection live, GamingDisplaySnapshotDto? snapshot)
    {
        UpdateSelection(live);
        if (!ReferenceEquals(ticket, _pending)) return;

        string seen = "unknown";
        if (snapshot is { Supported: true, InventoryIncomplete: false, Displays: not null }
            && !snapshot.Displays.Any(row => row is null))
        {
            if (ticket.Selection.LegacyId is { } id)
            {
                if (ticket.Selection.LegacyAssigned)
                {
                    var rows = snapshot.Displays.Where(row => string.Equals(row.DisplayId, id, StringComparison.OrdinalIgnoreCase))
                        .Take(2).ToArray();
                    seen = rows.Length == 0 ? "absent"
                        : rows is [{ Width: > 0, Height: > 0 }] ? "connected" : "unknown";
                }
            }
            else
            {
                // Reuse the same ambiguity and remembered-TV matching rules as
                // startup, but only one already observed sample; no extra I/O.
                seen = ConsoleStartupTvProbe.ReadSelectedTvPresence(ticket.Selection.History, snapshot) switch
                {
                    true => "connected",
                    false => "absent",
                    _ => "unknown"
                };
            }
        }

        if (!ReferenceEquals(ticket, _pending)) return;
        _pending = null;
        _state = seen;
    }
}
