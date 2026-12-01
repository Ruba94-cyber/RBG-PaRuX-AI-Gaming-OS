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
            if (!InTopology(displayId)) return null;
            if (kind == DisplayChangeKind.Hdr)
            {
                var snapshot = _topology.Snapshot();
                var matches = snapshot.Displays.Where(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (!snapshot.Supported || matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].StableId) ||
                    !string.Equals(ResolveStableMonitor(matches[0].StableId), displayId, StringComparison.OrdinalIgnoreCase)) return null;
                return _readHdr(displayId);
            }
            if (kind is not (DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate)) return null;
            DisplayModeEntry? current = _api.Current(displayId);
            return current is null ? null : Encode(current);
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return null; }
    }

    public bool Apply(string displayId, DisplayChangeKind kind, string value)
    {
        if (kind is not (DisplayChangeKind.Resolution or DisplayChangeKind.RefreshRate)) return false;
        try
        {
            if (!InTopology(displayId)) return false;
            DisplayModeEntry? current = _api.Current(displayId);
            if (current is null) return false;
            DisplayModeEntry? target = ResolveTarget(current, _api.Supported(displayId), kind, value);
            if (target is null) return false;
            if (SameMode(target, current)) return true;
            if (!_api.Test(displayId, target)) return false;
            if (!_api.ApplyTemporary(displayId, target)) return false;
            DisplayModeEntry? readback = _api.Current(displayId);
            return readback is not null && SameMode(readback, target);
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return false; }
    }

    public bool ApplyJournaled(DisplayJournalEntry entry)
    {
        if (entry.Kind != DisplayChangeKind.Hdr) return Apply(entry.DisplayId, entry.Kind, entry.AppliedValue);
        if (entry.PreviousValue is not ("on" or "off") || entry.AppliedValue is not ("on" or "off") ||
            !string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal)) return false;
        try
        {
            string? id = ResolveStableMonitor(entry.StableId);
            if (id is null || !string.Equals(id, entry.DisplayId, StringComparison.OrdinalIgnoreCase)) return false;
            if (_readHdr(id) != entry.PreviousValue ||
                !string.Equals(ResolveStableMonitor(entry.StableId), id, StringComparison.OrdinalIgnoreCase)) return false;
            return _setHdr(id, entry.PreviousValue, entry.AppliedValue) &&
                string.Equals(ResolveStableMonitor(entry.StableId), id, StringComparison.OrdinalIgnoreCase) &&
                _readHdr(id) == entry.AppliedValue;
        }
        catch (Exception ex) when (IsApiFailure(ex)) { return false; }
    }

    private string? ResolveStableMonitor(string? stableId)
    {
        if (string.IsNullOrWhiteSpace(stableId)) return null;
        GamingDisplaySnapshotDto snapshot = _topology.Snapshot();
        if (!snapshot.Supported) return null;
        var matches = snapshot.Displays.Where(d => string.Equals(d.StableId, stableId, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0].DisplayId : null;
    }

    private RestoreOutcome RestoreHdr(DisplayJournalEntry entry)
    {
        if (entry.PreviousValue is not ("on" or "off") || entry.AppliedValue is not ("on" or "off") ||
            !string.Equals(entry.Owner, StreamingModeService.JournalOwner, StringComparison.Ordinal))
            return RestoreOutcome.Failed;
        try
        {
            string? id = ResolveStableMonitor(entry.StableId);
            if (id is null) return RestoreOutcome.Failed;
            string? current = _readHdr(id);
            if (current == entry.PreviousValue)
                return string.Equals(ResolveStableMonitor(entry.StableId), id, StringComparison.OrdinalIgnoreCase)
                    ? RestoreOutcome.Restored : RestoreOutcome.Failed;
            if (current != entry.AppliedValue ||
                !string.Equals(ResolveStableMonitor(entry.StableId), id, StringComparison.OrdinalIgnoreCase))
                return RestoreOutcome.Failed;
            return _setHdr(id, current, entry.PreviousValue) &&
                string.Equals(ResolveStableMonitor(entry.StableId), id, StringComparison.OrdinalIgnoreCase) &&
                _readHdr(id) == entry.PreviousValue ? RestoreOutcome.Restored : RestoreOutcome.Failed;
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
            GamingDisplaySnapshotDto snapshot = _topology.Snapshot();
            if (!snapshot.Supported || snapshot.Displays.Count == 0) return RestoreOutcome.Failed; // unreadable: keep the restore point
            string displayId = entry.DisplayId;
            if (!string.IsNullOrWhiteSpace(entry.StableId))
            {
                // A Windows display name can be reassigned to a different TV after
                // a port change/reboot. Only the original unique identity may be restored.
                var matches = snapshot.Displays.Where(d => string.Equals(d.StableId, entry.StableId,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) return RestoreOutcome.Failed; // retain for reconnect
                displayId = matches[0].DisplayId;
            }
            else if (!snapshot.Displays.Any(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase)))
                return RestoreOutcome.NotApplicable; // legacy name-only record
            DisplayModeEntry? current = _api.Current(displayId);
            if (current is not null && SameMode(current, previous)) return RestoreOutcome.Restored;
            bool listed = _api.Supported(displayId).Any(m => m.Width == previous.Width && m.Height == previous.Height
                && m.RefreshRateHz == previous.RefreshRateHz && m.BitsPerPixel == previous.BitsPerPixel);
            if (!listed || !_api.Test(displayId, previous)) return RestoreOutcome.Failed;
            if (!string.IsNullOrWhiteSpace(entry.StableId))
            {
                GamingDisplaySnapshotDto recheck = _topology.Snapshot();
                var verified = recheck.Displays.Where(d => string.Equals(d.StableId, entry.StableId,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
                if (!recheck.Supported || verified.Length != 1 ||
                    !string.Equals(verified[0].DisplayId, displayId, StringComparison.OrdinalIgnoreCase))
                    return RestoreOutcome.Failed;
            }
            if (!_api.ApplyTemporary(displayId, previous)) return RestoreOutcome.Failed;
            DisplayModeEntry? readback = _api.Current(displayId);
            return readback is not null && SameMode(readback, previous) ? RestoreOutcome.Restored : RestoreOutcome.Failed;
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

    private bool InTopology(string displayId)
    {
        GamingDisplaySnapshotDto s = _topology.Snapshot();
        return s.Supported && s.Displays.Any(d => string.Equals(d.DisplayId, displayId, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsApiFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException;
}
