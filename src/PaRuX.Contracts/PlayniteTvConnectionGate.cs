namespace PaRuX.Contracts;

public enum PlayniteTvProbeTrigger
{
    ReadOnlyBaseline,
    ConnectionChanged,
    Removal
}

/// <summary>
/// Read-only connection evidence. The first valid observation for a stable selection is a baseline,
/// not a connection. Require two consecutive appearances of exactly one previously absent selected TV.
/// Keep pending confirmation only within one monotonic observation window. Every accepted or blocked transition
/// is consumed until two fresh consecutive absences; never polls or launches.
/// Call from one serialized desktop event stream only.
/// </summary>
public sealed class PlayniteTvConnectionGate
{
    internal static readonly TimeSpan ObservationWindow = TimeSpan.FromSeconds(8);
    private readonly TimeProvider _clock;
    private long? _lastObservationAt;
    private long? _appearanceAt;

    public PlayniteTvConnectionGate() : this(TimeProvider.System) { }

    internal PlayniteTvConnectionGate(TimeProvider clock) => _clock = clock;

    private HashSet<string>? _selection;
    private HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _missingOnce = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastKnownEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _lastUnidentifiedEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _possibleRelocationEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private PlayniteConnectedTvLaunchRequest? _candidate;
    private PlayniteConnectedTvLaunchRequest? _lastConfirmation;
    private readonly StringComparer _ids = StringComparer.OrdinalIgnoreCase;

    /// <summary>A removal in the same burst cannot consume an already pending connection
    /// check. Watcher initialization and explicit post-handoff reads never inherit it.</summary>
    public static bool CoalesceLaunchIntent(PlayniteTvProbeTrigger trigger, bool pendingConnection) =>
        trigger == PlayniteTvProbeTrigger.ConnectionChanged
        || (trigger == PlayniteTvProbeTrigger.Removal && pendingConnection);

    /// <summary>A qualifying appearance still needs a second matching observation; never a launch grant.</summary>
    public bool HasPendingFirstAppearance => _candidate != null;

    internal bool HasTvBaseline => _selection is not null;

    // An explicit read may supply the first baseline only. It never replaces
    // observed/consumed TVs and cannot confirm an appearance or request a launch.
    internal bool TryEstablishExplicitTvBaseline(IEnumerable<ConsoleTvEntry?> history, GamingDisplaySnapshotDto? snapshot)
    {
        if (HasTvBaseline || _candidate is not null
            || snapshot is not { Supported: true, InventoryIncomplete: false, Displays: { } displays }
            || displays.Any(display => display is null)) return false;

        var selected = ConsoleTvRegistry.Sanitize(history).Where(entry => entry.Selected).ToArray();
        if (selected.Length == 0 || selected.Any(entry => !IsStrongDisplayId(entry.StableId))) return false;
        GamingDisplayModeDto[] active = displays.Where(display => display.Width > 0 && display.Height > 0).ToArray();
        // An unknown active identity could otherwise create a falsely
        // disconnected first baseline for one of the selected TVs.
        if (active.Any(display => !IsStrongDisplayId(display.StableId))
            && selected.Any(entry => !active.Any(display => _ids.Equals(display.StableId, entry.StableId))))
            return false;

        Observe(true, selected, snapshot, canLaunch: false);
        return HasTvBaseline;
    }

    public static bool IsStrongDisplayId(string? id)
    {
        if (!ConsoleMonitorIdentity.ValidStableId(id)) return false;
        int separator = id!.IndexOf('-');
        return separator is > 0 and <= 16 && id.Length - separator == 13
            && id[..separator].All(char.IsAsciiLetterOrDigit)
            && id[(separator + 1)..].All(char.IsAsciiHexDigit);
    }

    public static bool Matches(GamingDisplaySnapshotDto? snapshot, PlayniteConnectedTvLaunchRequest request)
    {
        if (snapshot is not { Supported: true, InventoryIncomplete: false } || snapshot.Displays is null
            || !ConsoleDisplaySelectionPolicy.ValidDisplayId(request.DisplayId)
            || !IsStrongDisplayId(request.StableDisplayId)) return false;
        var comparer = StringComparer.OrdinalIgnoreCase;
        var activeEndpoints = new HashSet<string>(comparer);
        bool matched = false;
        int targetIdentities = 0;
        foreach (GamingDisplayModeDto display in snapshot.Displays)
        {
            if (display is null) return false;
            if (display.Width <= 0 || display.Height <= 0) continue;
            // Keep the final live check as conservative as the connection
            // witness: another duplicated endpoint makes the topology ambiguous.
            if (ConsoleDisplaySelectionPolicy.ValidDisplayId(display.DisplayId))
            {
                if (!activeEndpoints.Add(display.DisplayId)) return false;
            }
            else if (!IsStrongDisplayId(display.StableId))
                return false;
            if (!comparer.Equals(display.StableId, request.StableDisplayId)) continue;
            if (++targetIdentities > 1) return false;
            matched = comparer.Equals(display.DisplayId, request.DisplayId);
        }

        return matched;
    }

    public static bool IsStartupAbsenceFresh(TimeSpan monotonicAge, TimeSpan wallAge) =>
        monotonicAge >= TimeSpan.Zero && monotonicAge < ObservationWindow &&
        wallAge >= TimeSpan.Zero && wallAge < ObservationWindow;

    /// <summary>Transfer a real startup absence into the initial watcher only.
    /// This supplies baseline evidence; it can neither confirm appearance nor launch.</summary>
    public bool TrySeedStartupAbsence(ConsoleStartupTvProbe.Result review, IEnumerable<ConsoleTvEntry?> selection,
        GamingDisplaySnapshotDto firstLiveSnapshot, TimeSpan monotonicAge, TimeSpan wallAge)
    {
        if (_selection is not null || !IsStartupAbsenceFresh(monotonicAge, wallAge) ||
            review is not { HasSelection: true, TvPresent: false, TvAbsenceConfirmed: true, ReviewedSimulation: ConsoleTvSimulation.Mode.Off })
            return false;
        var current = ConsoleTvRegistry.Sanitize(selection);
        if (!current.Any(e => e.Selected) || current.Any(e => e.Selected && !IsStrongDisplayId(e.StableId)) ||
            !review.MatchesTvSelection(current) || ConsoleStartupTvProbe.ReadSelectedTvPresence(current, review.Snapshot) != false ||
            ConsoleStartupTvProbe.ReadSelectedTvModes(current, firstLiveSnapshot) is not [{ } appeared] ||
            !current.Any(e => e.Selected && _ids.Equals(e.StableId, appeared.StableId)) ||
            !Matches(firstLiveSnapshot, new(appeared.DisplayId, appeared.StableId)))
            return false;
        Observe(true, current, review.Snapshot, canLaunch: false);
        return _selection is not null;
    }

    public void Reset()
    {
        _selection = null;
        _lastObservationAt = null;
        _present.Clear();
        _lastKnownEndpoints.Clear();
        _lastUnidentifiedEndpoints.Clear();
        _possibleRelocationEndpoints.Clear();
        ClearPending();
    }

    private void ClearPending()
    {
        _missingOnce.Clear();
        _candidate = null;
        _lastConfirmation = null;
        _appearanceAt = null;
    }

    private bool Expired(long previous, long now) =>
        now < previous || _clock.GetElapsedTime(previous, now) > ObservationWindow;

    public PlayniteConnectedTvLaunchRequest? Observe(bool enabled, IEnumerable<ConsoleTvEntry?>? selected,
        GamingDisplaySnapshotDto? snapshot, bool canLaunch,
        PlayniteConnectedTvLaunchRequest? confirmFirstRead = null)
    {
        if (!enabled)
        {
            Reset();
            return null;
        }
        var selection = new HashSet<string>(ConsoleTvRegistry.Sanitize(selected)
            .Where(item => item.Selected && IsStrongDisplayId(item.StableId))
            .Select(item => item.StableId), _ids);
        if (selection.Count == 0)
        {
            Reset();
            return null;
        }

        if (_selection != null && !_selection.SetEquals(selection)) Reset();
        long now = _clock.GetTimestamp();
        if (_lastObservationAt is { } previous && Expired(previous, now))
            ClearPending(); // Keep consumed TVs and their last known endpoints.
        _lastObservationAt = now;
        if (_appearanceAt is { } firstAppearance && Expired(firstAppearance, now))
        {
            _candidate = null;
            _lastConfirmation = null;
            _appearanceAt = null;
        }
        PlayniteConnectedTvLaunchRequest? priorConfirmation = _lastConfirmation;
        _lastConfirmation = null;
        if (_candidate is null) _appearanceAt = null;

        if (snapshot is not { Supported: true, InventoryIncomplete: false } supported
            || supported.Displays is null || supported.Displays.Any(display => display is null))
        {
            // Unknown topology cancels pending witnesses, not the history of which TVs
            // were consumed. Otherwise one absence after an error could masquerade as
            // a new baseline and re-arm an already-present TV.
            ClearPending();
            return null;
        }

        var positiveSize = supported.Displays.Where(m => m.Width > 0 && m.Height > 0);
        // An active row without an endpoint might be the selected TV. Only
        // a strong, unrelated identity rules that out; otherwise this sample
        // cannot confirm either physical absence or a connection witness.
        if (positiveSize.Any(m => !ConsoleDisplaySelectionPolicy.ValidDisplayId(m.DisplayId)
            && (!IsStrongDisplayId(m.StableId) || selection.Contains(m.StableId!))))
        {
            ClearPending();
            return null;
        }
        GamingDisplayModeDto[] active = positiveSize.Where(m =>
            ConsoleDisplaySelectionPolicy.ValidDisplayId(m.DisplayId)).ToArray();
        var activeEndpoints = active.Select(m => m.DisplayId).ToHashSet(_ids);
        if (activeEndpoints.Count == 0 || activeEndpoints.Count != active.Length)
        {
            ClearPending();
            return null;
        }

        var selectedActive = active.Where(m => m.StableId != null && selection.Contains(m.StableId)).ToArray();
        if (selectedActive.GroupBy(m => m.StableId!, _ids).Any(g => g.Count() != 1))
        {
            ClearPending();
            return null;
        }
        var present = new HashSet<string>(selectedActive.Select(d => d.StableId!), _ids);
        foreach (GamingDisplayModeDto display in selectedActive)
            _lastKnownEndpoints[display.StableId!] = display.DisplayId;
        var unidentifiedEndpoints = active.Where(display => !IsStrongDisplayId(display.StableId))
            .Select(display => display.DisplayId).ToHashSet(_ids);
        var previousUnidentified = _lastUnidentifiedEndpoints;
        _lastUnidentifiedEndpoints = unidentifiedEndpoints;
        if (_selection == null)
        {
            _selection = selection;
            _present = present;
            _missingOnce.Clear();
            _candidate = null;
            return null;
        }

        GamingDisplayModeDto[] newDisplays = selectedActive.Where(d => !_present.Contains(d.StableId!)).ToArray();
        var candidate = _candidate;
        _candidate = null;
        // A single missing display can be a transient topology re-enumeration (e.g. fullscreen
        // or a display mode change). Do not re-arm an already consumed TV on that observation.
        // An active last-known endpoint without its hardware identity is not
        // evidence of physical removal. It interrupts consecutive absences.
        var missing = _present.Where(id => !present.Contains(id)).ToHashSet(_ids);
        if (missing.Count == 0)
            _possibleRelocationEndpoints.Clear();
        else
        {
            // A new unreadable endpoint appearing as a consumed TV vanishes
            // can be that TV during re-enumeration. Carry the ambiguity until
            // the endpoint is gone, identified, or the consumed TVs are seen
            // again. An unchanged unrelated companion does not block rearming.
            _possibleRelocationEndpoints.IntersectWith(unidentifiedEndpoints);
            _possibleRelocationEndpoints.UnionWith(unidentifiedEndpoints.Where(endpoint =>
                !previousUnidentified.Contains(endpoint)));
            if (_possibleRelocationEndpoints.Count != 0)
                missing.Clear();
            else
                missing.RemoveWhere(id => _lastKnownEndpoints.TryGetValue(id, out string? endpoint)
                    && unidentifiedEndpoints.Contains(endpoint));
        }
        foreach (string id in missing.Where(id => _missingOnce.Contains(id)))
        {
            _present.Remove(id);
            _lastKnownEndpoints.Remove(id);
        }
        _present.UnionWith(present);
        _missingOnce = missing;

        // The first read may complete a witness started in a previous burst.
        // Confirm it only on an unambiguous second read of this exact observation.
        // In particular, a different selected TV appearing now must not cause
        // Desktop to launch using the result it received before seeing that TV.
        // The unidentified endpoint may disappear a sample after the selected
        // identity first appears. Require the relocation ambiguity check at
        // every observation that qualifies the same appearance.
        bool unidentifiedEndpointsStillPresent = previousUnidentified.IsSubsetOf(activeEndpoints);
        if (confirmFirstRead is not null)
            return canLaunch && unidentifiedEndpointsStillPresent
                && ReferenceEquals(confirmFirstRead, priorConfirmation) && newDisplays.Length == 0
                && Matches(snapshot, confirmFirstRead) ? confirmFirstRead : null;

        if (newDisplays.Length > 1 || (newDisplays.Length == 1 && candidate != null))
            return null;
        if (candidate != null)
        {
            if (canLaunch && unidentifiedEndpointsStillPresent && selectedActive.Any(d => _ids.Equals(d.DisplayId, candidate.DisplayId)
                && _ids.Equals(d.StableId, candidate.StableDisplayId)))
                return _lastConfirmation = candidate;
            return null;
        }
        // A newly readable identity at the same endpoint, or a strong identity
        // appearing as a prior unidentified endpoint disappears, may be the
        // same screen re-enumerating. Consume the ambiguous arrival as present.
        if (canLaunch && newDisplays.Length == 1
            && !previousUnidentified.Contains(newDisplays[0].DisplayId)
            && unidentifiedEndpointsStillPresent)
        {
            _candidate = new(newDisplays[0].DisplayId, newDisplays[0].StableId);
            _appearanceAt = now;
        }
        return null;
    }
}
