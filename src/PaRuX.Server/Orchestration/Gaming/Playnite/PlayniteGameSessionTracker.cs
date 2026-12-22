using System.Text.RegularExpressions;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Playnite;

/// <summary>One row of a process snapshot (cheap: id, parent id, image name).</summary>
internal sealed record ProcEntry(int Pid, int ParentPid, string Name);

/// <summary>Details looked up only for the few processes the tracker has to judge.</summary>
internal sealed record ProcDetail(DateTime StartUtc, string? Path, bool HasWindow);

internal enum PlayniteTrackerEvent { None, Start, End }

internal sealed record TrackedProcess(int Pid, DateTime StartUtc, string Name, string? Path)
{
    internal (int Pid, DateTime StartUtc)? OwnedRoot { get; init; }
    internal string? ObservedControllerRootPath { get; init; }
    internal string? FirstControllerImagePath { get; init; }
}

internal sealed record PlayniteTrackerResult(
    PlayniteTrackerEvent Event,
    bool GameActive,
    bool PlayniteAlive,
    IReadOnlyList<TrackedProcess> Game,
    TrackedProcess? Primary)
{
    internal TrackedProcess? ControllerCandidate { get; init; }
    internal bool RestoreEvidenceIncomplete { get; init; }
}

/// <summary>
/// The game-session signal as a pure state machine over process snapshots. It OBSERVES only: it holds no handle, never terminates,
/// suspends or changes any process, and returns a verdict that the caller turns into an orchestrator transition.
///
/// What counts as "the game": descendants (any depth, so nested launchers and wrapper scripts work) of a Playnite process, plus
/// the windowed non-helper children of a known store launcher (a Steam/Epic/GOG game is started by the launcher, not by Playnite).
/// Once a process is tracked it stays tracked until it exits, so closing Playnite while the game runs does not end the session
/// and a child exiting before its parent does not either. The session starts only after the game has been seen for
/// <see cref="StartDebounce"/> (a stub that dies at once never yields the GPU) and ends only after nothing has been alive for
/// <see cref="EndGrace"/> (a launcher stub handing over to the real game is one session, a crash dialog is not a game).
/// Process ids are reused by Windows, so every tracked process is identified by id AND start time.
/// </summary>
internal sealed class PlayniteGameSessionTracker
{
    public static readonly TimeSpan DefaultStartDebounce = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan DefaultEndGrace = TimeSpan.FromSeconds(8);
    internal const int MaxTracked = 128;
    private static readonly TimeSpan WindowlessAdoptionLimit = TimeSpan.FromMinutes(2);

    internal static readonly HashSet<string> PlayniteNames = new(StringComparer.OrdinalIgnoreCase)
    { "Playnite.DesktopApp", "Playnite.FullscreenApp" };

    /// <summary>Store launchers whose windowed, non-helper children are games started on behalf of Playnite.</summary>
    internal static readonly HashSet<string> LauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "EpicGamesLauncher", "GalaxyClient", "EADesktop", "EALauncher", "upc", "UbisoftConnect", "Battle.net",
        "Origin", "itch", "Amazon Games", "Playnite.DesktopApp", "Playnite.FullscreenApp"
    };

    /// <summary>Helpers that are part of Playnite or of the OS, never "the game" (they must not hold a session open).</summary>
    private static readonly Regex HelperName = new(
        @"^(playnite(?!\.(desktopapp|fullscreenapp)$).*|cefsharp\..*|conhost|werfault.*|dllhost|crashpad_handler|crashreporter|" +
        @"steamwebhelper|steamservice|steamerrorreporter|gameoverlayui|epicwebhelper|eosoverlayrenderer.*|eacefsubprocess|" +
        @"unitycrashhandler\d*|ubisoftextension.*|galaxyclientservice|galaxycommunication|vc_redist.*|dxsetup|dotnetfx.*|" +
        @".*(webhelper|crashhandler|crashreport|updater|installer|uninstall).*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly TimeSpan _startDebounce;
    private readonly TimeSpan _endGrace;
    private readonly int _selfPid;
    private readonly Dictionary<int, TrackedProcess> _tracked = new();
    private readonly Dictionary<int, DateTime> _agedWindowless = new();
    private ((int Pid, DateTime StartUtc) Identity, TimeSpan Since)? _startCandidate;
    private TimeSpan? _endingSince;
    private TimeSpan? _lastObservation;
    private bool _active;

    public PlayniteGameSessionTracker(int selfPid, TimeSpan? startDebounce = null, TimeSpan? endGrace = null)
    {
        _selfPid = selfPid;
        _startDebounce = startDebounce ?? DefaultStartDebounce;
        _endGrace = endGrace ?? DefaultEndGrace;
    }

    public bool GameActive => _active;

    internal static string BaseName(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    internal static bool IsHelper(string name) => HelperName.IsMatch(BaseName(name));

    private static string? ReadControllerImagePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return null; }
    }

    private static bool SameControllerImagePath(string? pinned, string? observed) =>
        pinned is not null && observed is not null &&
        string.Equals(pinned, observed, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <param name="observationTime">Elapsed time from a single monotonic clock for this tracker.</param>
    /// <param name="installFolder">When known, only Playnite executables from this folder count as Playnite.</param>
    public PlayniteTrackerResult Sample(IReadOnlyList<ProcEntry> table, DateTime nowUtc, TimeSpan observationTime, Func<int, ProcDetail?> identify,
        string? installFolder = null, (int Pid, DateTime StartUtc)? ownedPlaynite = null, DateTime? captureStartedUtc = null)
    {
        // The watcher normally samples candidate/active sessions every second.
        // Tolerate a delayed poll within one configured
        // transition window plus a tick, but never credit a stall or suspend
        // across a complete window as continuous entry/exit evidence.
        TimeSpan pendingWindow = _active ? _endGrace : _startDebounce;
        if (_lastObservation is { } prior &&
            (observationTime < prior || observationTime - prior - PlayniteWatchCadence.Fast > pendingWindow))
            InterruptObservation();
        _lastObservation = observationTime;

        var byPid = new Dictionary<int, ProcEntry>();
        foreach (ProcEntry e in table) byPid[e.Pid] = e;

        // A PID or name can survive between snapshots while the process does not.
        // Cache details and PID-only refusals only within this snapshot.
        foreach (int missing in _agedWindowless.Keys.Where(pid => !byPid.ContainsKey(pid)).ToArray())
            _agedWindowless.Remove(missing);
        var details = new Dictionary<int, ProcDetail?>();
        var rejected = new HashSet<int>();
        var confirmed = new HashSet<int>();
        ProcDetail? Detail(int pid)
        {
            if (!details.TryGetValue(pid, out ProcDetail? detail))
            {
                detail = identify(pid);
                // The static PID/parent/name row and this later process query
                // do not share a handle. A creation after capture began cannot
                // prove that it owned the observed row; keep it unknown until
                // a fresh snapshot. Use the start rather than the end of the
                // capture so time spent enumerating cannot bridge two processes.
                if (detail is not null && captureStartedUtc is { } began && detail.StartUtc > began)
                    detail = null;
                details[pid] = detail;
            }
            return detail;
        }

        foreach (var (pid, old) in _tracked.ToArray())
        {
            if (!byPid.TryGetValue(pid, out ProcEntry? live) ||
                !string.Equals(BaseName(live.Name), old.Name, StringComparison.OrdinalIgnoreCase))
            {
                _tracked.Remove(pid);
                continue;
            }

            var detail = Detail(pid);
            if (detail is null) continue; // An observation gap cannot prove exit.
            if (detail.StartUtc != old.StartUtc)
            {
                _tracked.Remove(pid);
                continue;
            }
            // The first qualified observation belongs to this generation. A
            // later unreadable or contradictory value cannot replace it.
            if (old.OwnedRoot is not null && old.FirstControllerImagePath is null &&
                ReadControllerImagePath(detail.Path) is { } firstPath)
                _tracked[pid] = old with { FirstControllerImagePath = firstPath };
            confirmed.Add(pid);
        }

        // Playnite roots (identity checked against the located installation when we know it).
        bool restoreEvidenceIncomplete = false;
        var roots = new Dictionary<int, DateTime>();
        foreach (ProcEntry e in table)
        {
            if (!PlayniteNames.Contains(BaseName(e.Name))) continue;
            ProcDetail? d = Detail(e.Pid);
            if (d is null || d.StartUtc == default)
            {
                restoreEvidenceIncomplete = true;
                if (d is null) continue;
            }
            if (installFolder is not null)
            {
                if (d.Path is null) restoreEvidenceIncomplete = true;
                else if (!PlayniteLocator.IsInFolder(d.Path, installFolder)) continue;
            }
            roots[e.Pid] = d.StartUtc;
        }

        // Expand to a fixed point: the table is unordered, so a grandchild can precede its parent.
        bool unresolvedOwnedControllerWindow = false;
        // Without a current root or a revalidated tracked parent no row can
        // seed expansion, including the store-launcher fallback. Keep any
        // unreadable tracked generation for the normal exit grace below.
        bool grew = roots.Count > 0 || confirmed.Count > 0;
        while (grew && _tracked.Count < MaxTracked)
        {
            grew = false;
            foreach (ProcEntry e in table)
            {
                if (_tracked.ContainsKey(e.Pid) || rejected.Contains(e.Pid) || e.Pid == _selfPid || e.Pid <= 4) continue;
                string name = BaseName(e.Name);
                bool parentIsRoot = roots.ContainsKey(e.ParentPid);
                bool parentTracked = _tracked.TryGetValue(e.ParentPid, out TrackedProcess? parentProc) && confirmed.Contains(e.ParentPid);
                bool parentIsLauncher = byPid.TryGetValue(e.ParentPid, out ProcEntry? parentEntry) &&
                    LauncherNames.Contains(BaseName(parentEntry.Name)) && !PlayniteNames.Contains(BaseName(parentEntry.Name));
                if (!parentIsRoot && !parentTracked && !(parentIsLauncher && roots.Count > 0)) continue;
                if (PlayniteNames.Contains(name)) continue;   // Playnite switching its own mode is not a game
                if (QuickResumePolicy.IsProtected(name) || name.StartsWith("PaRuX", StringComparison.OrdinalIgnoreCase)) { rejected.Add(e.Pid); continue; }
                if (IsHelper(name)) { rejected.Add(e.Pid); continue; }

                // Infer only the parent's ownership before reading child details. An exact owned
                // parent makes a first unreadable child a possible competing window, not a game.
                (int Pid, DateTime StartUtc)? ownedRoot = null;
                if (parentTracked && !LauncherNames.Contains(parentProc!.Name))
                    ownedRoot = parentProc.OwnedRoot;
                else if (parentIsRoot && ownedPlaynite is { } own &&
                    own == (e.ParentPid, roots[e.ParentPid]) && installFolder is not null &&
                    Detail(e.ParentPid)?.Path is { } parentPath && PlayniteLocator.IsInFolder(parentPath, installFolder))
                    ownedRoot = own;

                ProcDetail? d = Detail(e.Pid);
                if (d is null)
                {
                    restoreEvidenceIncomplete = true;
                    if (ownedPlaynite is { } exactOwner && ownedRoot == exactOwner && !LauncherNames.Contains(name))
                        unresolvedOwnedControllerWindow = true;
                    continue; // never track an unreadable child; judge it again on the next sample
                }
                DateTime? parentStart = parentIsRoot ? roots[e.ParentPid]
                    : parentTracked ? parentProc!.StartUtc : Detail(e.ParentPid)?.StartUtc;
                // A launcher may be briefly unreadable. Do not invent its start
                // time or reject the child permanently; retry on the next sample.
                if (parentStart is not { } knownParentStart)
                {
                    restoreEvidenceIncomplete = true;
                    continue;
                }
                if (d.StartUtc == default || knownParentStart == default) restoreEvidenceIncomplete = true;
                // Started before its "parent": that id was reused, so this is not a child.
                if (knownParentStart - d.StartUtc > TimeSpan.FromSeconds(2)) { rejected.Add(e.Pid); continue; }

                if (parentIsLauncher && !parentIsRoot && !parentTracked)
                {
                    // A store launcher's own children are games only when they look like one: a real window, and the game must not
                    // predate the Playnite session it is attributed to. Windowless leftovers are re-judged while young, then ignored.
                    DateTime oldestRoot = roots.Values.Min();
                    if (d.StartUtc < oldestRoot) { rejected.Add(e.Pid); continue; }
                    if (_agedWindowless.TryGetValue(e.Pid, out DateTime ignoredStart))
                    {
                        if (ignoredStart == d.StartUtc) { rejected.Add(e.Pid); continue; }
                        _agedWindowless.Remove(e.Pid);
                    }
                    if (!d.HasWindow)
                    {
                        if (nowUtc - d.StartUtc > WindowlessAdoptionLimit)
                        {
                            _agedWindowless[e.Pid] = d.StartUtc;
                            rejected.Add(e.Pid);
                        }
                        else restoreEvidenceIncomplete = true;
                        continue;
                    }
                }
                // A store's child can hold the ordinary Gaming signal, but cannot select an
                // owner-armed pad profile without proven ancestry under our actual Playnite instance.
                if (d.StartUtc < knownParentStart) ownedRoot = null;
                _tracked[e.Pid] = new TrackedProcess(e.Pid, d.StartUtc, name, d.Path)
                {
                    OwnedRoot = ownedRoot,
                    FirstControllerImagePath = ownedRoot is not null ? ReadControllerImagePath(d.Path) : null
                };
                confirmed.Add(e.Pid);
                grew = true;
                if (_tracked.Count >= MaxTracked) break;
            }
        }

        List<TrackedProcess> game = _tracked.Values.OrderBy(t => t.StartUtc).ThenBy(t => t.Pid).ToList();
        var primary = game.FirstOrDefault(process => confirmed.Contains(process.Pid));
        bool anyGame = game.Count > 0;
        PlayniteTrackerEvent ev = PlayniteTrackerEvent.None;

        if (!_active)
        {
            if (primary is not null)
            {
                // An overlapping, already observed process cannot borrow the previous
                // primary's debounce when that generation stops being observable.
                var identity = (primary.Pid, primary.StartUtc);
                if (_startCandidate is not { } candidate || candidate.Identity != identity)
                    _startCandidate = (identity, observationTime);
                if (observationTime - _startCandidate.Value.Since >= _startDebounce)
                {
                    _active = true;
                    _startCandidate = null;
                    _endingSince = null;
                    ev = PlayniteTrackerEvent.Start;
                }
            }
            else _startCandidate = null;
        }
        else
        {
            // A plausible successor missing process details is not an empty
            // observation. Do not spend exit grace on uncertainty or count
            // it retroactively once the first genuinely empty sample arrives.
            if (anyGame || restoreEvidenceIncomplete) _endingSince = null;
            else
            {
                _endingSince ??= observationTime;
                if (observationTime - _endingSince.Value >= _endGrace)
                {
                    _active = false; _endingSince = null; _startCandidate = null; ev = PlayniteTrackerEvent.End;
                    _tracked.Clear();
                }
            }
        }

        TrackedProcess? controllerCandidate = null;
        // The fixed-point scan stops at the tracking cap, so later rows cannot
        // prove a unique controller candidate even if all tracked rows were readable.
        // Tracked children can outlive their Playnite parent. That preserves Gaming,
        // but historical ancestry alone cannot establish that the exact owned root
        // is still observable in the selected installation for controller authority.
        if (_active && _tracked.Count < MaxTracked && !unresolvedOwnedControllerWindow &&
            ownedPlaynite is { } owner && roots.TryGetValue(owner.Pid, out DateTime observedRootStart) &&
            observedRootStart == owner.StartUtc && installFolder is not null &&
            Detail(owner.Pid)?.Path is { Length: > 0 } observedRootPath &&
            PlayniteLocator.IsInFolder(observedRootPath, installFolder))
        {
            // A second plausible window is ambiguity, not permission to guess a game.
            foreach (TrackedProcess process in game)
            {
                if (process.OwnedRoot != owner) continue;
                // Unreadable tracked processes still belong to this session until
                // exit is proved. Missing identity or image path does not prove
                // that the remaining visible window is the only eligible one.
                if (!confirmed.Contains(process.Pid) || Detail(process.Pid) is not { } detail)
                {
                    controllerCandidate = null;
                    break;
                }
                if (!detail.HasWindow) continue;
                if (controllerCandidate is not null || detail.Path is not { Length: > 0 } path ||
                    !SameControllerImagePath(process.FirstControllerImagePath, ReadControllerImagePath(path)))
                {
                    controllerCandidate = null;
                    break;
                }
                controllerCandidate = process with { Path = path, ObservedControllerRootPath = observedRootPath };
            }
        }
        return new PlayniteTrackerResult(ev, _active, roots.Count > 0, game, primary)
        {
            ControllerCandidate = controllerCandidate,
            RestoreEvidenceIncomplete = restoreEvidenceIncomplete
        };
    }

    /// <summary>One read-only veto after the watcher has already observed an
    /// empty game cohort. Inspect using the same classification, without
    /// advancing live debounces, controller state, or process ownership.</summary>
    internal bool ConfirmRestoreIdle(IReadOnlyList<ProcEntry> table, DateTime nowUtc, TimeSpan observationTime,
        Func<int, ProcDetail?> identify, string? installFolder, (int Pid, DateTime StartUtc)? ownedPlaynite, DateTime? captureStartedUtc = null)
    {
        if (_tracked.Count != 0 || _active || table.Count is < 1 or > 32_768) return false;
        var seen = new HashSet<int>();
        foreach (ProcEntry entry in table)
            if (entry is null || entry.Pid < 0 || entry.ParentPid < 0 || string.IsNullOrWhiteSpace(entry.Name)
                || !seen.Add(entry.Pid)) return false;
        var detached = new PlayniteGameSessionTracker(_selfPid, _startDebounce, _endGrace);
        foreach (var entry in _agedWindowless) detached._agedWindowless.Add(entry.Key, entry.Value);
        PlayniteTrackerResult sample = detached.Sample(table, nowUtc, observationTime, identify, installFolder, ownedPlaynite, captureStartedUtc);
        return !sample.RestoreEvidenceIncomplete && sample.Game.Count == 0;
    }

    /// <summary>Keep the last known session; an observation gap cannot complete either debounce.</summary>
    internal void InterruptObservation()
    {
        _lastObservation = null;
        _startCandidate = null;
        _endingSince = null;
    }

    /// <summary>Forget everything (integration switched off or Playnite skipped).</summary>
    public void Reset()
    {
        _tracked.Clear(); _agedWindowless.Clear();
        InterruptObservation(); _active = false;
    }
}
