using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

/// <summary>The source ids the person asked PaRuX to keep up to date. Stored beside the knowledge settings.</summary>
public sealed class WatchedFolderStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();

    public WatchedFolderStore(string? path = null) => _path = path ?? PaRuXDataRoot.Combine("knowledge", "watched-folders.json");

    public IReadOnlySet<string> Get()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(_path)
                    ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path), Json)?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>()
                    : new HashSet<string>();
            }
            catch (Exception ex) when (ex is IOException or JsonException) { return new HashSet<string>(); }
        }
    }

    public void Set(string sourceId, bool watched)
    {
        lock (_gate)
        {
            HashSet<string> ids = Get().ToHashSet(StringComparer.Ordinal);
            if (!(watched ? ids.Add(sourceId) : ids.Remove(sourceId))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ids.OrderBy(i => i, StringComparer.Ordinal).ToList(), Json));
            File.Move(temp, _path, overwrite: true);
        }
    }
}

internal enum WatchedFolderStart { Started, Busy, Rejected }

/// <summary>
/// Keeps chosen folder sources up to date: after files in a watched folder change and stay quiet for a moment, the source
/// is re-indexed (incrementally: unchanged files are skipped by the index). The person turns it on per folder and can turn it
/// off any time. It never reads outside the folder, never runs while Gaming Mode is active (it retries after the game), and
/// a burst of changes becomes a single index run.
/// </summary>
public sealed class KnowledgeFolderWatcher : IDisposable
{
    private sealed class Entry : IDisposable
    {
        public required FileSystemWatcher Watcher;
        public required string Folder;
        public ITimer? Debounce;
        public object? Pending;
        public long LastChange;
        public long? Deferred;
        public bool Admitting;
        public void Dispose()
        {
            try { Watcher.Dispose(); }
            finally { Debounce?.Dispose(); }
        }
    }

    private readonly Func<string, WatchedFolderStart> _reindex;
    private readonly Func<bool> _gamingActive;
    private readonly TimeSpan _quiet;
    private readonly TimeSpan _gamingRetry;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly string _dataRoot;
    private readonly TimeProvider _time;
    private bool _disposed;

    public KnowledgeFolderWatcher(Action<string> reindex, Func<bool>? gamingActive = null, TimeSpan? quiet = null,
        TimeSpan? gamingRetry = null, string? dataRoot = null)
        : this(reindex, gamingActive, quiet, gamingRetry, dataRoot, TimeProvider.System) { }

    internal KnowledgeFolderWatcher(Action<string> reindex, Func<bool>? gamingActive, TimeSpan? quiet,
        TimeSpan? gamingRetry, string? dataRoot, TimeProvider clock)
        : this(id => { reindex(id); return WatchedFolderStart.Started; }, gamingActive, quiet, gamingRetry, dataRoot, clock) { }

    internal static KnowledgeFolderWatcher ForJobs(Func<string, WatchedFolderStart> tryStart) =>
        new(tryStart, null, null, null, null, TimeProvider.System);

    internal KnowledgeFolderWatcher(Func<string, WatchedFolderStart> reindex, Func<bool>? gamingActive, TimeSpan? quiet,
        TimeSpan? gamingRetry, string? dataRoot, TimeProvider clock)
    {
        _time = clock;
        _reindex = reindex;
        _gamingActive = gamingActive ?? GamingHardOffWatch.MarkerActive;
        _quiet = quiet ?? TimeSpan.FromSeconds(8);
        _gamingRetry = gamingRetry ?? TimeSpan.FromSeconds(30);
        _dataRoot = Path.GetFullPath(dataRoot ?? PaRuXDataRoot.Path).TrimEnd(Path.DirectorySeparatorChar);
    }

    public bool IsWatching(string sourceId) { lock (_gate) return _entries.ContainsKey(sourceId); }

    internal IReadOnlyList<WatchedFolderStatusDto> SnapshotConfiguredStatus(IReadOnlySet<string> configured)
    {
        lock (_gate)
            return configured.OrderBy(id => id, StringComparer.Ordinal)
                .Select(id => new WatchedFolderStatusDto(id, _entries.ContainsKey(id))).ToArray();
    }

    /// <summary>What a refused <see cref="Watch"/> was refused for, so the caller can ask for consent instead of failing.</summary>
    public SensitiveVerdict LastRefusal { get; private set; } = SensitiveVerdict.Allowed;

    /// <summary>
    /// Starts watching. False when the folder is missing, blocked as sensitive, inside PaRuX's own data, or broad/risky
    /// (a whole drive or profile, application data) without <paramref name="consentBroad"/>.
    /// </summary>
    public bool Watch(string sourceId, string folder, bool consentBroad = false)
    {
        LastRefusal = SensitiveVerdict.Allowed;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (IsInsideDataRoot(full)) { LastRefusal = SensitiveVerdict.Blocked; return false; }
        SensitiveVerdict verdict = SensitivePathPolicy.EvaluateFolder(full).Verdict;
        if (verdict == SensitiveVerdict.Blocked || (verdict == SensitiveVerdict.NeedsConsent && !consentBroad))
        {
            LastRefusal = verdict;
            return false;
        }
        lock (_gate)
        {
            if (_disposed) return false;
            // A repeated enable of the exact approved path must not drop an
            // already queued change or a deferred follow-up. A failed listener
            // is removed separately, so a retry still creates a fresh one.
            if (_entries.TryGetValue(sourceId, out Entry? current) &&
                string.Equals(current.Folder, full, StringComparison.Ordinal))
                return true;
            Unwatch(sourceId);
            var watcher = new FileSystemWatcher(full)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };
            var entry = new Entry { Watcher = watcher, Folder = full };
            try
            {
                entry.Debounce = _time.CreateTimer(_ => Fire(sourceId, entry), null,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                void Touch(object? s, FileSystemEventArgs e) => Changed(sourceId, entry, e.FullPath);
                // A folder changed event only reports a descendant change, which already has an event.
                watcher.Changed += (s, e) => { if (!Directory.Exists(e.FullPath)) Touch(s, e); };
                watcher.Created += Touch;
                watcher.Deleted += Touch;
                watcher.Renamed += (s, e) => Renamed(sourceId, entry, e.OldFullPath, e.FullPath);
                watcher.Error += (s, e) => WatchError(sourceId, entry, e.GetException());
                _entries.Add(sourceId, entry);
                watcher.EnableRaisingEvents = true;
                return true;
            }
            catch
            {
                _entries.Remove(sourceId);
                entry.Dispose();
                throw;
            }
        }
    }

    internal (int restored, int unavailable) RestoreConfigured(IEnumerable<RagSourceDto> sources, IReadOnlySet<string> ids)
    {
        int restored = 0, unavailable = 0;
        foreach (var source in sources)
        {
            if (!ids.Contains(source.Id)) continue;
            try
            {
                if (Watch(source.Id, source.FolderPath, consentBroad: true)) restored++;
                else unavailable++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive can disappear or deny access between discovery and native watcher activation.
                // Preserve the saved choice and continue restoring independent folders.
                unavailable++;
            }
        }
        return (restored, unavailable);
    }

    public void Unwatch(string sourceId)
    {
        lock (_gate)
        {
            if (_entries.Remove(sourceId, out Entry? entry)) entry.Dispose();
        }
    }

    private bool IsInsideDataRoot(string path)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(full, _dataRoot, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(_dataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
    }

    private void WatchError(string sourceId, Entry entry, Exception error)
    {
        if (error is InternalBufferOverflowException)
        {
            // The loss covers the registration, not a particular path. A root
            // named like an editor scratch file still contains indexable files.
            ScheduleChange(sourceId, entry);
            return;
        }

        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry)) return;
            _entries.Remove(sourceId);
        }

        // A listener which cannot continue is not evidence that the files changed.
        // Leave the saved opt-in alone; normal explicit re-enable or startup can
        // restore it. Detach first, so queued callbacks cannot affect replacements.
        entry.Dispose();
    }

    private void Renamed(string sourceId, Entry entry, string oldPath, string newPath)
    {
        // Moving an indexed name into an ignored name is also a removal from the index.
        // Let either side schedule one scan, without making internal-to-internal renames visible.
        if (IsRelevant(newPath) || IsRelevant(oldPath)) ScheduleChange(sourceId, entry);
    }

    private void Changed(string sourceId, Entry entry, string path)
    {
        if (IsRelevant(path)) ScheduleChange(sourceId, entry);
    }

    private bool IsRelevant(string path)
    {
        // A watched parent of the data folder would otherwise re-index on PaRuX's own writes.
        if (IsInsideDataRoot(path)) return false;
        string name = Path.GetFileName(path);
        return !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("~$", StringComparison.Ordinal);
    }

    private void ScheduleChange(string sourceId, Entry entry)
    {
        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry)) return;
            entry.Pending = new();
            entry.LastChange = _time.GetTimestamp();
            Arm(entry, Remaining(entry));
        }
    }

    // Same production Changed admission with the registration captured, so tests can
    // force delivery of explicitly stale callbacks without depending on filesystem timing.
    internal Action<string> CaptureChangeCallbackForTests(string sourceId)
    {
        lock (_gate)
        {
            Entry entry = _entries[sourceId];
            return path => Changed(sourceId, entry, path);
        }
    }

    internal Action<string, string> CaptureRenameCallbackForTests(string sourceId)
    {
        lock (_gate)
        {
            Entry entry = _entries[sourceId];
            return (oldPath, newPath) => Renamed(sourceId, entry, oldPath, newPath);
        }
    }

    internal Action<Exception> CaptureWatchErrorCallbackForTests(string sourceId)
    {
        lock (_gate)
        {
            Entry entry = _entries[sourceId];
            return error => WatchError(sourceId, entry, error);
        }
    }

    // All Entry fields and decisions below belong to _gate.
    private bool IsCurrent(string sourceId, Entry entry) =>
        !_disposed && _entries.TryGetValue(sourceId, out var current) && ReferenceEquals(current, entry);

    private TimeSpan Remaining(Entry entry)
    {
        long now = _time.GetTimestamp();
        var quiet = _quiet - _time.GetElapsedTime(entry.LastChange, now);
        if (entry.Deferred is not { } deferred) return quiet;
        var retry = _gamingRetry - _time.GetElapsedTime(deferred, now);
        return retry > quiet ? retry : quiet;
    }

    private static void Arm(Entry entry, TimeSpan remaining)
    {
        // System timers round down to milliseconds. Avoid a busy near-deadline loop
        // without changing when quiet is considered complete.
        var delay = remaining > TimeSpan.Zero && remaining < TimeSpan.FromMilliseconds(1)
            ? TimeSpan.FromMilliseconds(1)
            : remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
        entry.Debounce!.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Fire(string sourceId, Entry entry)
    {
        object burst;
        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry) || entry.Admitting || entry.Pending is not { } pending) return;
            var remaining = Remaining(entry);
            if (remaining > TimeSpan.Zero) { Arm(entry, remaining); return; }
            burst = pending;
        }

        bool gaming;
        try { gaming = _gamingActive(); }
        catch (Exception) { gaming = true; } // A failed probe may defer work; it must not kill the timer thread.
        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry) || entry.Admitting || !ReferenceEquals(entry.Pending, burst)) return;
            var remaining = Remaining(entry);
            if (remaining > TimeSpan.Zero) { Arm(entry, remaining); return; }
            if (gaming)
            {
                entry.Deferred = _time.GetTimestamp();
                Arm(entry, Remaining(entry));
                return;
            }
            entry.Admitting = true; // One admission probe per registration; execution stays outside the gate.
            entry.Deferred = null;
        }
        WatchedFolderStart outcome = WatchedFolderStart.Rejected;
        try { outcome = _reindex(sourceId); }
        catch (Exception) { /* the next change retries; a failed start must never kill the timer thread */ }

        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry)) return;
            entry.Admitting = false;
            if (outcome == WatchedFolderStart.Busy)
            {
                // A running scan may already have passed the changed file.
                // Keep the burst until a fresh scan is admitted.
                entry.Deferred = _time.GetTimestamp();
            }
            else if (ReferenceEquals(entry.Pending, burst)) entry.Pending = null;
            // Do not erase an event delivered while the admission ran, and
            // restore its timer if a queued callback found us still admitting.
            if (entry.Pending != null) Arm(entry, Remaining(entry));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (Entry e in _entries.Values) e.Dispose();
            _entries.Clear();
        }
    }
}
