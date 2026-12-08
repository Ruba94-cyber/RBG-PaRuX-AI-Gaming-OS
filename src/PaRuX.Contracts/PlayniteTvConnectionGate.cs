namespace PaRuX.Contracts;

/// <summary>
/// Read-only connection evidence. The first valid observation for a stable selection is a baseline,
/// not a connection. Require two consecutive appearances of exactly one previously absent selected TV.
/// Every accepted or blocked transition is consumed until a confirmed disconnect; never polls or launches.
/// Call from one serialized desktop event stream only.
/// </summary>
public sealed class PlayniteTvConnectionGate
{
    private HashSet<string>? _selection;
    private HashSet<string> _present = new(StringComparer.OrdinalIgnoreCase);
    private PlayniteConnectedTvLaunchRequest? _candidate;
    private readonly StringComparer _ids = StringComparer.OrdinalIgnoreCase;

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
        if (snapshot is not { Supported: true } || !ConsoleDisplaySelectionPolicy.ValidDisplayId(request.DisplayId)
            || !IsStrongDisplayId(request.StableDisplayId)) return false;
        var active = snapshot.Displays.Where(d => d.Width > 0 && d.Height > 0).ToArray();
        var exact = active.Where(d => StringComparer.OrdinalIgnoreCase.Equals(d.DisplayId, request.DisplayId)).ToArray();
        return exact.Length == 1 && StringComparer.OrdinalIgnoreCase.Equals(exact[0].StableId, request.StableDisplayId)
            && active.Count(d => StringComparer.OrdinalIgnoreCase.Equals(d.StableId, request.StableDisplayId)) == 1;
    }

    public void Reset()
    {
        _selection = null;
        _present.Clear();
        _candidate = null;
    }

    public PlayniteConnectedTvLaunchRequest? Observe(bool enabled, IEnumerable<ConsoleTvEntry?>? selected,
        GamingDisplaySnapshotDto? snapshot, bool canLaunch)
    {
        if (!enabled || snapshot is not { Supported: true } supported)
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

        GamingDisplayModeDto[] active = supported.Displays.Where(m => m.Width > 0 && m.Height > 0
            && ConsoleDisplaySelectionPolicy.ValidDisplayId(m.DisplayId)).ToArray();
        if (active.Length == 0 || active.GroupBy(m => m.DisplayId, _ids).Any(g => g.Count() != 1))
        {
            Reset();
            return null;
        }

        var selectedActive = active.Where(m => m.StableId != null && selection.Contains(m.StableId)).ToArray();
        if (selectedActive.GroupBy(m => m.StableId!, _ids).Any(g => g.Count() != 1))
        {
            Reset();
            return null;
        }
        var present = new HashSet<string>(selectedActive.Select(d => d.StableId!), _ids);
        if (_selection == null || !_selection.SetEquals(selection))
        {
            _selection = selection;
            _present = present;
            _candidate = null;
            return null;
        }

        GamingDisplayModeDto[] newDisplays = selectedActive.Where(d => !_present.Contains(d.StableId!)).ToArray();
        var candidate = _candidate;
        _candidate = null;
        _present = present;

        if (newDisplays.Length > 1 || (newDisplays.Length == 1 && candidate != null))
            return null;
        if (candidate != null)
        {
            if (canLaunch && selectedActive.Any(d => _ids.Equals(d.DisplayId, candidate.DisplayId)
                && _ids.Equals(d.StableId, candidate.StableDisplayId)))
                return candidate;
            return null;
        }
        if (canLaunch && newDisplays.Length == 1)
            _candidate = new(newDisplays[0].DisplayId, newDisplays[0].StableId);
        return null;
    }
}
