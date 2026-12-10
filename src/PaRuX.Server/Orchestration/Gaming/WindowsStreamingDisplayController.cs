using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Streaming display adapter over the existing <see cref="IDisplayModeApi"/> (EnumDisplaySettings / ChangeDisplaySettingsEx).
/// Changes are session-temporary (never written to the monitor's saved defaults), driver-tested first, and limited to
/// monitors in the current topology. The journaled previous value is the complete previous mode, so a restore puts back
/// exactly what was there. HDR uses a separate Windows 11 24H2+ HDR-only
/// setter, with verified stable identity and a write-ahead restore point.
/// </summary>
internal sealed class WindowsStreamingDisplayController : IStreamingDisplayController
{
    private readonly IDisplayModeApi _api;
    private readonly GamingDisplayTopologyService _topology;
    private readonly Func<string, string?> _readHdr;
    private readonly Func<string, string, string, bool> _setHdr;

    public WindowsStreamingDisplayController(IDisplayModeApi api, GamingDisplayTopologyService topology,
        Func<string, string?>? readHdr = null, Func<string, string, string, bool>? setHdr = null)
    {
        _api = api; _topology = topology;
        _readHdr = readHdr ?? GamingHdrDisplayProbe.ReadTransactionalHdr;
        _setHdr = setHdr ?? GamingHdrDisplayProbe.TrySetTransactionalHdr;
    }

    public string? Read(string displayId, DisplayChangeKind kind)
    {
        try
        {
            if (kind == DisplayChangeKind.Hdr)
            {
                var snapshot = _topology.SnapshotForMutation();
                string? stable = snapshot.Displays.FirstOrDefault(d =>
                    string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase))?.StableId;
                if (!string.Equals(ResolveStableMonitor(snapshot, stable), displayId, StringComparison.OrdinalIgnoreCase) || stable is null)
                    return null;
                return ReadHdrAfterIdentityCheck(displayId, stable);
            }
            if (kind is not (DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate) || !InTopology(displayId)) return null;
            DisplayModeEntry? current = _api.Current(displayId);
            return current is null ? null : Encode(current);
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return null; }
    }

    public bool Apply(string displayId, DisplayChangeKind kind, string value) =>
        ApplyMode(displayId, kind, value, entry: null);

    private bool ApplyMode(string displayId, DisplayChangeKind kind, string value, DisplayJournalEntry? entry)
    {
        if (kind is not (DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate)) return false;
        DisplayModeEntry? previous = entry is null ? null : Decode(entry.PreviousValue);
        if (entry is not null && previous is null) return false;

        bool MonitorCurrent() => entry?.StableId is { } stable
            ? string.Equals(ResolveStableMonitor(stable), displayId, StringComparison.OrdinalIgnoreCase)
            : InTopology(displayId, strict: entry is not null);
        try
        {
            if (!MonitorCurrent()) return false;
            DisplayModeEntry? current = _api.Current(displayId);
            if (current is null || (previous is not null && current != previous)) return false;
            DisplayModeEntry? target = ResolveTarget(current, _api.Supported(displayId), kind, value);
            if (target is null) return false;
            if (SameMode(target, current)) return entry is null || MonitorCurrent();
            if (!_api.Test(displayId, target)) return false;
            // Testing a mode crosses the same driver boundary as applying it.
            // A stable identity or the journal's previous mode may have changed.
            if (entry is not null && (_api.Current(displayId) != current || !MonitorCurrent())) return false;
            if (!_api.ApplyTemporary(displayId, target)) return false;
            DisplayModeEntry? readback = _api.Current(displayId);
            return readback is not null && SameMode(readback, target) && (entry is null || MonitorCurrent());
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return false; }
    }

    public bool ApplyJournaled(DisplayJournalEntry entry)
    {
        if (entry.Kind != DisplayChangeKind.Hdr)
            return string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal)
                && ApplyMode(entry.DisplayId, entry.Kind, entry.AppliedValue, entry);
        if (entry.PreviousValue is not ("on" or "off") || entry.AppliedValue is not ("on" or "off") ||
            !string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal)) return false;
        try
        {
            if (entry.StableId is not { } stable || ResolveStableMonitor(stable) is not { } id
                || !string.Equals(id, entry.DisplayId, StringComparison.OrdinalIgnoreCase)
                || ReadHdrAfterIdentityCheck(id, stable) != entry.PreviousValue) return false;
            return _setHdr(id, entry.PreviousValue, entry.AppliedValue) &&
                ReadHdrForMonitor(id, stable) == entry.AppliedValue;
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return false; }
    }

    private string? ReadHdrForMonitor(string displayId, string stableId)
    {
        if (!string.Equals(ResolveStableMonitor(stableId), displayId, StringComparison.OrdinalIgnoreCase)) return null;
        return ReadHdrAfterIdentityCheck(displayId, stableId);
    }

    // Only call after a complete identity check. The HDR read is another
    // native observation; topology can change before it returns.
    private string? ReadHdrAfterIdentityCheck(string displayId, string stableId)
    {
        string? value = _readHdr(displayId);
        return (value is "on" or "off") &&
            string.Equals(ResolveStableMonitor(stableId), displayId, StringComparison.OrdinalIgnoreCase) ? value : null;
    }

    private string? ResolveStableMonitor(string? stableId) => ResolveStableMonitor(_topology.SnapshotForMutation(), stableId);

    private static string? ResolveStableMonitor(GamingDisplaySnapshotDto snapshot, string? stableId)
    {
        if (string.IsNullOrWhiteSpace(stableId) || !snapshot.Supported) return null;
        var matches = snapshot.Displays.Where(d => string.Equals(d.StableId, stableId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && snapshot.Displays.Count(d =>
            string.Equals(d.DisplayId, matches[0].DisplayId, StringComparison.OrdinalIgnoreCase)) == 1
            ? matches[0].DisplayId : null;
    }

    private RestoreOutcome RestoreHdr(DisplayJournalEntry entry)
    {
        if (entry.PreviousValue is not ("on" or "off") || entry.AppliedValue is not ("on" or "off") ||
            !string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal))
            return RestoreOutcome.Failed;
        try
        {
            if (entry.StableId is not { } stable || ResolveStableMonitor(stable) is not { } id)
                return RestoreOutcome.Failed;
            string? current = ReadHdrAfterIdentityCheck(id, stable);
            if (current == entry.PreviousValue) return RestoreOutcome.Restored;
            if (current != entry.AppliedValue) return RestoreOutcome.Failed;
            return _setHdr(id, current, entry.PreviousValue) &&
                ReadHdrForMonitor(id, stable) == entry.PreviousValue ? RestoreOutcome.Restored : RestoreOutcome.Failed;
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return RestoreOutcome.Failed; }
    }

    public RestoreOutcome Restore(DisplayJournalEntry entry)
    {
        if (entry.Kind == DisplayChangeKind.Hdr) return RestoreHdr(entry);
        if (entry.Kind is not (DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate)) return RestoreOutcome.Failed;
        DisplayModeEntry? previous = Decode(entry.PreviousValue);
        if (previous is null) return RestoreOutcome.Failed;
        try
        {
            GamingDisplaySnapshotDto snapshot = _topology.SnapshotForMutation();
            if (!snapshot.Supported || snapshot.Displays.Count == 0) return RestoreOutcome.Failed; // unreadable: keep the restore point
            string displayId = entry.DisplayId;
            if (!string.IsNullOrWhiteSpace(entry.StableId))
            {
                // A Windows display name can be reassigned to a different TV after
                // a port change/reboot. Only the original unique identity may be restored.
                if (ResolveStableMonitor(snapshot, entry.StableId) is not { } exact)
                    return RestoreOutcome.Failed; // retain for reconnect
                displayId = exact;
            }
            else if (!snapshot.Displays.Any(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase)))
                return RestoreOutcome.NotApplicable; // legacy name-only record
            bool MonitorCurrent() => string.IsNullOrWhiteSpace(entry.StableId)
                ? InTopology(displayId, strict: true)
                : string.Equals(ResolveStableMonitor(entry.StableId), displayId, StringComparison.OrdinalIgnoreCase);
            DisplayModeEntry? current = _api.Current(displayId);
            if (current is not null && SameMode(current, previous))
                return MonitorCurrent() ? RestoreOutcome.Restored : RestoreOutcome.Failed;
            bool streamingOwned = string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal);
            IReadOnlyList<DisplayModeEntry> supported = _api.Supported(displayId);
            if (streamingOwned && (current is null
                || ResolveTarget(previous, supported, entry.Kind, entry.AppliedValue) != current))
                return RestoreOutcome.Failed;
            bool listed = supported.Any(m => m.Width == previous.Width && m.Height == previous.Height
                && m.RefreshRateHz == previous.RefreshRateHz && m.BitsPerPixel == previous.BitsPerPixel);
            if (!listed || !_api.Test(displayId, previous)) return RestoreOutcome.Failed;
            if (streamingOwned && _api.Current(displayId) != current) return RestoreOutcome.Failed;
            if (!MonitorCurrent() || !_api.ApplyTemporary(displayId, previous)) return RestoreOutcome.Failed;
            DisplayModeEntry? readback = _api.Current(displayId);
            return readback is not null && SameMode(readback, previous) && MonitorCurrent()
                ? RestoreOutcome.Restored : RestoreOutcome.Failed;
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return RestoreOutcome.Failed; }
    }

    /// <summary>Resolution value "WxH" keeps the current refresh rate when listed (else the highest listed); RefreshRate value "N" keeps the resolution.</summary>
    internal static DisplayModeEntry? ResolveTarget(DisplayModeEntry current, IReadOnlyList<DisplayModeEntry> supported, DisplayChangeKind kind, string value)
    {
        int width = current.Width, height = current.Height, hz = current.RefreshRateHz;
        if (kind == DisplayChangeKind.Resolution)
        {
            string[] parts = (value ?? string.Empty).Split('x', 'X');
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out width)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out height)) return null;
        }
        else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out hz)) return null;
        if (width <= 0 || height <= 0 || hz < 24) return null;

        IEnumerable<DisplayModeEntry> sameSize = supported.Where(m => m.Width == width && m.Height == height);
        DisplayModeEntry? chosen = kind == DisplayChangeKind.RefreshRate
            ? sameSize.Where(m => m.RefreshRateHz == hz)
                .OrderByDescending(m => m.BitsPerPixel == current.BitsPerPixel).ThenByDescending(m => m.BitsPerPixel).FirstOrDefault()
            : sameSize.Where(m => m.RefreshRateHz >= 24)
                .OrderByDescending(m => m.RefreshRateHz == current.RefreshRateHz).ThenByDescending(m => m.RefreshRateHz)
                .ThenByDescending(m => m.BitsPerPixel == current.BitsPerPixel).ThenByDescending(m => m.BitsPerPixel).FirstOrDefault();
        return chosen is null ? null : chosen with { X = current.X, Y = current.Y };
    }

    internal static string Encode(DisplayModeEntry m) => string.Join(',',
        m.Width.ToString(CultureInfo.InvariantCulture), m.Height.ToString(CultureInfo.InvariantCulture),
        m.RefreshRateHz.ToString(CultureInfo.InvariantCulture), m.BitsPerPixel.ToString(CultureInfo.InvariantCulture),
        m.X.ToString(CultureInfo.InvariantCulture), m.Y.ToString(CultureInfo.InvariantCulture));

    internal static DisplayModeEntry? Decode(string? token)
    {
        string[] p = (token ?? string.Empty).Split(',');
        if (p.Length != 6) return null;
        var v = new int[6];
        for (int i = 0; i < 6; i++)
            if (!int.TryParse(p[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out v[i])) return null;
        return v[0] > 0 && v[1] > 0 && v[2] >= 24 && v[3] > 0 ? new DisplayModeEntry(v[0], v[1], v[2], v[3], v[4], v[5]) : null;
    }

    private static bool SameMode(DisplayModeEntry a, DisplayModeEntry b) =>
        a.Width == b.Width && a.Height == b.Height && a.RefreshRateHz == b.RefreshRateHz && a.BitsPerPixel == b.BitsPerPixel;

    private bool InTopology(string displayId, bool strict = false)
    {
        GamingDisplaySnapshotDto s = strict ? _topology.SnapshotForMutation() : _topology.Snapshot();
        return s.Supported && s.Displays.Any(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsApiFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException;
}
