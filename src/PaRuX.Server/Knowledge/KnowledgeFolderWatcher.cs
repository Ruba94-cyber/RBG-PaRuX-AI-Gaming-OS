using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Knowledge;

internal sealed class WatchedFolderSettingsUnavailableException() :
    IOException("Saved folder monitoring preferences are unavailable.");

/// <summary>The source ids the person asked PaRuX to keep up to date. Stored beside the knowledge settings.</summary>
public sealed class WatchedFolderStore
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 4 };
    private readonly string _path;
    private readonly object _gate = new();

    public WatchedFolderStore(string? path = null) =>
        _path = Path.GetFullPath(path ?? PaRuXDataRoot.Combine("knowledge", "watched-folders.json"));

    public IReadOnlySet<string> Get()
    {
        lock (_gate) return Read();
    }

    private HashSet<string> Read()
    {
        try
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(_path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            { return new(StringComparer.Ordinal); }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new WatchedFolderSettingsUnavailableException();
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length is <= 0 or > MaxBytes) throw new WatchedFolderSettingsUnavailableException();
            byte[] bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new WatchedFolderSettingsUnavailableException();
            ReadOnlySpan<byte> data = bytes;
            if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
            var ids = JsonSerializer.Deserialize<List<string>>(data, Json);
            if (ids is null || ids.Any(string.IsNullOrWhiteSpace))
                throw new WatchedFolderSettingsUnavailableException();
            return ids.ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new WatchedFolderSettingsUnavailableException(); }
    }

    public void Set(string sourceId, bool watched)
    {
        lock (_gate) SaveIfChanged(Read(), sourceId, watched);
    }

    internal bool Apply(string sourceId, bool watched, Func<bool> isActive, Func<bool> enable, Action disable)
    {
        lock (_gate)
        {
            var ids = Read(); // Never change a listener if saved choices cannot be read.
            if (!watched)
            {
                SaveIfChanged(ids, sourceId, false);
                disable();
                return true;
            }

            bool wasActive = isActive();
            if (!enable()) return false;
            try { SaveIfChanged(ids, sourceId, true); }
            catch (WatchedFolderSettingsUnavailableException)
            {
                if (!wasActive) disable();
                throw;
            }
            return true;
        }
    }

    internal void ForgetRemovedSource(string sourceId)
    {
        // Source removal is independent from preferences. Keep unavailable bytes
        // intact; its old ID is ignored at startup because the source is gone.
        try { Set(sourceId, false); }
        catch (WatchedFolderSettingsUnavailableException) { }
    }

    private void SaveIfChanged(HashSet<string> ids, string sourceId, bool watched)
    {
        if (!(watched ? ids.Add(sourceId) : ids.Remove(sourceId))) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(ids.OrderBy(i => i, StringComparer.Ordinal).ToList(), Json);
        if (bytes.Length > MaxBytes) throw new WatchedFolderSettingsUnavailableException();
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            created = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new WatchedFolderSettingsUnavailableException(); }
        finally
        {
            if (created)
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
        public FileSystemWatcher? DirectoryWatcher;
        public required string Folder;
        public ITimer? Debounce;
        public WatchedFolderFileHints.Binding? Binding;
        public readonly HashSet<string> PendingFiles = new(StringComparer.Ordinal);
        public object? Pending;
        public long LastChange;
        public long? Deferred;
        public bool Admitting;
        public bool RetriedIoAdmission;
        public void Dispose()
        {
            try { Watcher.Dispose(); }
            finally
            {
                try { DirectoryWatcher?.Dispose(); }
                finally { Debounce?.Dispose(); }
            }
        }
    }

    private readonly Func<string, WatchedFolderFileHints?, WatchedFolderStart> _reindex;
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

    internal static KnowledgeFolderWatcher ForScopedJobs(Func<string, WatchedFolderFileHints?, WatchedFolderStart> tryStart) =>
        new(tryStart, null, null, null, null, TimeProvider.System);

    internal KnowledgeFolderWatcher(Func<string, WatchedFolderStart> reindex, Func<bool>? gamingActive, TimeSpan? quiet,
        TimeSpan? gamingRetry, string? dataRoot, TimeProvider clock)
        : this((id, _) => reindex(id), gamingActive, quiet, gamingRetry, dataRoot, clock) { }

    internal KnowledgeFolderWatcher(Func<string, WatchedFolderFileHints?, WatchedFolderStart> reindex,
        Func<bool>? gamingActive, TimeSpan? quiet, TimeSpan? gamingRetry, string? dataRoot, TimeProvider clock)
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

    /// <summary>
    /// Starts watching. False when the folder is missing, blocked as sensitive, inside PaRuX's own data, or broad/risky
    /// (a whole drive or profile, application data) without <paramref name="consentBroad"/>.
    /// </summary>
    public bool Watch(string sourceId, string folder, bool consentBroad = false) =>
        Watch(sourceId, folder, consentBroad, out _);

    internal bool WatchRegistered(RagStore store, RagSourceDto source, bool consentBroad, out SensitiveVerdict refusal) =>
        Watch(source.Id, source.FolderPath, consentBroad, out refusal, WatchedFolderFileHints.Capture(store, source));

    internal bool Watch(string sourceId, string folder, bool consentBroad, out SensitiveVerdict refusal,
        WatchedFolderFileHints.Binding? binding = null)
    {
        refusal = SensitiveVerdict.Allowed;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (IsInsideDataRoot(full)) { refusal = SensitiveVerdict.Blocked; return false; }
        SensitiveVerdict verdict = SensitivePathPolicy.EvaluateFolder(full).Verdict;
        if (verdict == SensitiveVerdict.Blocked || (verdict == SensitiveVerdict.NeedsConsent && !consentBroad))
        {
            refusal = verdict;
            return false;
        }
        lock (_gate)
        {
            if (_disposed) return false;
            // A repeated enable of the exact approved path must not drop an
            // already queued change or a deferred follow-up. A failed listener
            // is removed separately, so a retry still creates a fresh one.
            if (_entries.TryGetValue(sourceId, out Entry? current) &&
                string.Equals(current.Folder, full, StringComparison.Ordinal)
                && (binding is null || current.Binding == binding))
                return true;
            Unwatch(sourceId);
            var watcher = new FileSystemWatcher(full)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };
            var entry = new Entry { Watcher = watcher, Folder = full,
                Binding = binding is { } exact && exact.SourceId == sourceId && exact.Folder == full ? exact : null };
            try
            {
                // A Deleted event exposes only a path: once a scratch-named folder is gone,
                // Directory.Exists cannot distinguish it from an ignored scratch file. A small
                // directory-name-only channel provides that distinction without a scan or inventory.
                entry.DirectoryWatcher = new FileSystemWatcher(full)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName,
                    InternalBufferSize = 4096
                };
                entry.DirectoryWatcher.Created += (_, e) => DirectoryChanged(sourceId, entry, e.FullPath);
                entry.DirectoryWatcher.Deleted += (_, e) => DirectoryChanged(sourceId, entry, e.FullPath);
                entry.DirectoryWatcher.Renamed += (_, e) => DirectoryRenamed(sourceId, entry, e.OldFullPath, e.FullPath);
                entry.DirectoryWatcher.Error += (_, e) => WatchError(sourceId, entry, e.GetException());
                entry.Debounce = _time.CreateTimer(_ => Fire(sourceId, entry), null,
                    Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                void Touch(object? s, FileSystemEventArgs e) => Changed(sourceId, entry, e.FullPath);
                // A directory last-write event can just mirror a descendant's event.
                watcher.Changed += (_, e) =>
                {
                    if (IsRelevant(e.FullPath) && !Directory.Exists(e.FullPath))
                        ScheduleChange(sourceId, entry, e.FullPath);
                };
                watcher.Created += Touch;
                watcher.Deleted += Touch;
                watcher.Renamed += (s, e) => Renamed(sourceId, entry, e.OldFullPath, e.FullPath);
                watcher.Error += (s, e) => WatchError(sourceId, entry, e.GetException());
                _entries.Add(sourceId, entry);
                watcher.EnableRaisingEvents = true;
                entry.DirectoryWatcher.EnableRaisingEvents = true;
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

    internal (int restored, int unavailable) RestoreConfigured(IEnumerable<RagSourceDto> sources, IReadOnlySet<string> ids,
        RagStore? store = null)
    {
        int restored = 0, unavailable = 0;
        foreach (var source in sources)
        {
            if (!ids.Contains(source.Id)) continue;
            try
            {
                bool watching = store is null
                    ? Watch(source.Id, source.FolderPath, consentBroad: true)
                    : WatchRegistered(store, source, consentBroad: true, out _);
                if (watching) restored++;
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
        string? before = IsRelevant(oldPath) ? oldPath : null;
        string? after = IsRelevant(newPath) ? newPath : null;
        if (before is not null || after is not null) ScheduleChange(sourceId, entry, before, after);
    }

    private void Changed(string sourceId, Entry entry, string path)
    {
        if (IsRelevant(path)) ScheduleChange(sourceId, entry, path);
    }

    private bool IsRelevant(string path)
    {
        // A watched parent of the data folder would otherwise re-index on PaRuX's own writes.
        if (IsInsideDataRoot(path)) return false;
        return !IsScratchName(path);
    }

    private static bool IsScratchName(string path)
    {
        string name = Path.GetFileName(path);
        return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~$", StringComparison.Ordinal);
    }

    private void DirectoryChanged(string sourceId, Entry entry, string path)
    {
        if (!IsInsideDataRoot(path)) ScheduleChange(sourceId, entry);
    }

    private void DirectoryRenamed(string sourceId, Entry entry, string oldPath, string newPath)
    {
        if (!IsInsideDataRoot(oldPath) || !IsInsideDataRoot(newPath)) ScheduleChange(sourceId, entry);
    }

    private void ScheduleChange(string sourceId, Entry entry, string? first = null, string? second = null)
    {
        lock (_gate)
        {
            if (!IsCurrent(sourceId, entry)) return;
            if (entry.Binding is { } exact)
            {
                Remember(first, exact.Folder);
                Remember(second, exact.Folder);
            }
            entry.Pending = new();
            entry.RetriedIoAdmission = false;
            entry.LastChange = _time.GetTimestamp();
            Arm(entry, Remaining(entry));
        }

        void Remember(string? path, string folder)
        {
            // The first bounded set of exact events is best-effort. Unbound,
            // overflowed or structural evidence still uses the normal walk.
            if (path is not null && entry.PendingFiles.Count < WatchedFolderFileHints.MaximumPaths
                && WatchedFolderFileHints.ExactDescendant(folder, path) is { } full)
                entry.PendingFiles.Add(full);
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

    internal Action<string> CaptureCreateCallbackForTests(string sourceId)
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

    internal Action<string> CaptureDirectoryChangeCallbackForTests(string sourceId)
    {
        lock (_gate)
        {
            Entry entry = _entries[sourceId];
            return path => DirectoryChanged(sourceId, entry, path);
        }
    }

    internal Action<string, string> CaptureDirectoryRenameCallbackForTests(string sourceId)
    {
        lock (_gate)
        {
            Entry entry = _entries[sourceId];
            return (oldPath, newPath) => DirectoryRenamed(sourceId, entry, oldPath, newPath);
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
        WatchedFolderFileHints? hints = null;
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
            if (entry.Binding is { } binding)
                hints = new(binding, entry.PendingFiles, AdmitCurrentBurst);
        }
        WatchedFolderStart outcome = WatchedFolderStart.Rejected;
        bool admissionIoFailed = false;
        try { outcome = _reindex(sourceId, hints); }
        catch (IOException) { admissionIoFailed = true; }
        catch (Exception) { /* a failed start must never kill the timer thread */ }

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
            else if (ReferenceEquals(entry.Pending, burst))
            {
                if (admissionIoFailed && !entry.RetriedIoAdmission)
                {
                    // A temporarily unreadable manifest or share must not lose the
                    // change. Retry once, on the ordinary gaming-aware timer.
                    entry.RetriedIoAdmission = true;
                    entry.Deferred = _time.GetTimestamp();
                }
                else
                {
                    entry.Pending = null;
                    entry.PendingFiles.Clear();
                }
            }
            // Do not erase an event delivered while the admission ran, and
            // restore its timer if a queued callback found us still admitting.
            if (entry.Pending != null) Arm(entry, Remaining(entry));
        }

        WatchedFolderStart AdmitCurrentBurst(Func<WatchedFolderStart> admit)
        {
            lock (_gate)
                return IsCurrent(sourceId, entry) && entry.Admitting && ReferenceEquals(entry.Pending, burst)
                    ? admit() : WatchedFolderStart.Rejected;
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
