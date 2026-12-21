using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Deterministic queued-callback scenarios; real filesystem delivery has separate smoke tests.</summary>
public sealed class KnowledgeFolderWatcherDebounceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-watch-deadline-");
    private readonly ManualClock _clock = new();
    private readonly List<string> _calls = [];

    [Fact]
    public void A_queued_callback_cannot_consume_a_newer_quiet_window_and_two_bursts_run_once_each()
    {
        using var watcher = NewWatcher();
        var (change, timer) = Watch(watcher);
        change("first.txt");
        _clock.Advance(80);
        change("newest.txt");
        _clock.Advance(20); // old callback was queued for t=100
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(80), timer.DueIn);
        _clock.Advance(79);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        _clock.Advance(1);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(new[] { "source" }, _calls);

        _clock.Advance(200);
        change("next-burst.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(new[] { "source", "source" }, _calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Enabling_the_same_folder_keeps_pending_work_including_a_busy_retry(bool busy)
    {
        int attempts = 0;
        using var watcher = NewAcknowledgedWatcher(_ =>
            ++attempts == 1 && busy ? WatchedFolderStart.Busy : WatchedFolderStart.Started);
        var (change, timer) = Watch(watcher);
        change("pending.txt");
        _clock.Advance(100);
        if (busy)
        {
            timer.DeliverQueued();
            Assert.Equal(1, attempts);
        }

        string sameFolder = Path.Combine(_root.FullName, "source-folder") + Path.DirectorySeparatorChar;
        Assert.True(watcher.Watch("source", sameFolder, consentBroad: true));
        Assert.False(timer.WasDisposed);
        Assert.Single(_clock.Timers);

        if (busy) _clock.Advance(300);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(busy ? 2 : 1, attempts);
    }

    [Fact]
    public void Old_filesystem_and_timer_callbacks_cannot_modify_a_replacement_with_the_same_source_id()
    {
        using var watcher = NewWatcher();
        var (oldChange, oldTimer) = Watch(watcher);
        oldChange("old.txt");
        var (freshChange, freshTimer) = Watch(watcher, "replacement-folder");
        Assert.True(oldTimer.WasDisposed);
        int freshChanges = freshTimer.ScheduleCount;
        oldChange("late-old.txt");
        oldTimer.DeliverQueued();
        Assert.Equal(freshChanges, freshTimer.ScheduleCount);

        freshChange("new.txt");
        _clock.Advance(100);
        oldTimer.DeliverQueued();
        Assert.Empty(_calls);
        freshTimer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_gaming_retry_cannot_shorten_the_latest_fresh_quiet_interval()
    {
        bool gaming = true;
        using var watcher = NewWatcher(() => gaming);
        var (change, timer) = Watch(watcher);
        change("first.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);

        _clock.Advance(260);
        change("newest.txt"); // quiet ends at t=460, original Gaming retry was t=400.
        gaming = false;
        _clock.Advance(40);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(60), timer.DueIn);
        _clock.Advance(60);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_failed_gaming_probe_defers_without_losing_the_pending_burst()
    {
        bool probeUnavailable = true;
        using var watcher = NewWatcher(() => probeUnavailable
            ? throw new InvalidOperationException("inert unavailable mode fixture")
            : false);
        var (change, timer) = Watch(watcher);
        change("pending.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);
        probeUnavailable = false;
        _clock.Advance(300);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Gaming_probe_cannot_claim_an_event_that_arrived_during_the_probe()
    {
        Action? duringProbe = null;
        using var watcher = NewWatcher(() => { var action = duringProbe; duringProbe = null; action?.Invoke(); return false; });
        var (change, timer) = Watch(watcher);
        duringProbe = () => change("new-during-probe.txt");
        change("old.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(100), timer.DueIn);
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Gaming_probe_cannot_claim_a_replacement_registration()
    {
        Action? duringProbe = null;
        using var watcher = NewWatcher(() => { var action = duringProbe; duringProbe = null; action?.Invoke(); return false; });
        var (change, timer) = Watch(watcher);
        duringProbe = () => Watch(watcher, "replacement-folder").Change("replacement.txt");
        change("old.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.True(timer.WasDisposed);
        _clock.Advance(100);
        _clock.Timers[^1].DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void A_busy_source_keeps_the_change_pending_until_a_follow_up_scan_is_admitted()
    {
        bool busy = true;
        int attempts = 0;
        using var watcher = NewAcknowledgedWatcher(id =>
        {
            attempts++;
            if (busy) return WatchedFolderStart.Busy;
            _calls.Add(id);
            return WatchedFolderStart.Started;
        });
        var (change, timer) = Watch(watcher);
        change("actually-changed.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(1, attempts);
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);

        busy = false;
        _clock.Advance(300);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(2, attempts);
        Assert.Single(_calls);
    }

    [Fact]
    public void Busy_replies_cannot_restart_a_replaced_or_unwatched_registration()
    {
        int attempts = 0;
        Action? watcherAction = null;
        using var watcher = NewAcknowledgedWatcher(_ =>
        {
            attempts++;
            watcherAction?.Invoke();
            return WatchedFolderStart.Busy;
        });
        var (change, timer) = Watch(watcher);
        watcherAction = () => watcher.Unwatch("source");
        change("changed.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.True(timer.WasDisposed);
        timer.DeliverQueued();
        Assert.Equal(1, attempts);

        var (freshChange, freshTimer) = Watch(watcher);
        watcherAction = null;
        _clock.Advance(300);
        freshTimer.DeliverQueued();
        Assert.Equal(1, attempts);
        freshChange("later.txt");
        _clock.Advance(100);
        freshTimer.DeliverQueued();
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void A_new_event_during_admission_keeps_its_own_follow_up()
    {
        Action? duringAdmission = null;
        int callsBeforeFirstAdmissionReturned = 0;
        using var watcher = NewAcknowledgedWatcher(id =>
        {
            _calls.Add(id);
            var changeNow = duringAdmission;
            duringAdmission = null;
            changeNow?.Invoke();
            return WatchedFolderStart.Started;
        });
        var (change, timer) = Watch(watcher);
        duringAdmission = () =>
        {
            change("new-while-starting.txt");
            _clock.Advance(100);
            timer.DeliverQueued();
            callsBeforeFirstAdmissionReturned = _calls.Count;
        };
        change("first.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Equal(1, callsBeforeFirstAdmissionReturned);
        Assert.Equal(new[] { "source", "source" }, _calls);
    }

    [Fact]
    public void A_permanent_refusal_does_not_poll_until_another_change()
    {
        int attempts = 0;
        using var watcher = NewAcknowledgedWatcher(_ => { attempts++; return WatchedFolderStart.Rejected; });
        var (change, timer) = Watch(watcher);
        change("changed.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        _clock.Advance(1000);
        timer.DeliverQueued();
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transient_io_admission_gets_one_delayed_retry_per_burst(bool stillUnavailable)
    {
        int attempts = 0;
        using var watcher = NewAcknowledgedWatcher(_ =>
        {
            attempts++;
            if (attempts == 1 || (attempts == 2 && stillUnavailable)) throw new IOException("fixture read unavailable");
            return WatchedFolderStart.Started;
        });
        var (change, timer) = Watch(watcher);
        change("first.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Equal(1, attempts);
        _clock.Advance(299);
        timer.DeliverQueued();
        Assert.Equal(1, attempts);
        _clock.Advance(1);
        timer.DeliverQueued();
        Assert.Equal(2, attempts);
        _clock.Advance(1000);
        timer.DeliverQueued();
        Assert.Equal(2, attempts);
        change("second.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Failure_from_old_admission_does_not_delay_a_new_burst()
    {
        Action<string>? changeDuring = null;
        int attempts = 0;
        using var watcher = NewAcknowledgedWatcher(_ =>
        {
            if (++attempts == 1)
            {
                changeDuring!("fresh.txt");
                throw new IOException("fixture read unavailable");
            }
            return WatchedFolderStart.Started;
        });
        var (change, timer) = Watch(watcher);
        changeDuring = change;
        change("first.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_directory_with_a_scratch_like_name_can_change_the_index(bool rename)
    {
        using var watcher = NewWatcher();
        string folder = _root.CreateSubdirectory("source-folder").FullName;
        string old = rename ? Path.Combine(folder, "old.tmp") : Path.Combine(_root.FullName, "incoming");
        string added = Path.Combine(folder, "~$research");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "notes.txt"), "A document inside the folder.");
        // Move before registering: a live FileSystemWatcher would deliver its own asynchronous
        // event between the manual clock advance and timer delivery and re-arm the debounce.
        Directory.Move(old, added);
        var (_, timer) = Watch(watcher);

        // Exercise the directory notification channel, without OS timing races.
        if (rename) watcher.CaptureDirectoryRenameCallbackForTests("source")(old, added);
        else watcher.CaptureDirectoryChangeCallbackForTests("source")(added);
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Scratch_files_and_internal_data_directory_creation_are_still_ignored()
    {
        using var watcher = NewWatcher();
        var (_, timer) = Watch(watcher);
        var created = watcher.CaptureCreateCallbackForTests("source");
        var rename = watcher.CaptureRenameCallbackForTests("source");
        string folder = Path.Combine(_root.FullName, "source-folder");
        string scratch = Path.Combine(folder, "editor.tmp");
        File.WriteAllText(scratch, "Inert scratch file.");
        created(scratch);
        string internalDirectory = _root.CreateSubdirectory("app-data/cache").FullName;
        watcher.CaptureDirectoryChangeCallbackForTests("source")(internalDirectory);
        rename(Path.Combine(folder, "old.tmp"), scratch);
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Missing_scratch_directory_can_reconcile_the_index_without_treating_scratch_files_as_folders(bool rename)
    {
        using var watcher = NewWatcher();
        var (mixed, timer) = Watch(watcher);
        string folder = Path.Combine(_root.FullName, "source-folder");
        string gone = Path.Combine(folder, "archived.TmP");
        Assert.False(Directory.Exists(gone));
        int scheduled = timer.ScheduleCount;
        mixed("archived.TmP");
        Assert.Equal(scheduled, timer.ScheduleCount);
        if (rename)
            watcher.CaptureDirectoryRenameCallbackForTests("source")(gone,
                Path.Combine(_root.FullName, "app-data", "~$handoff"));
        else watcher.CaptureDirectoryChangeCallbackForTests("source")(gone);

        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Old_scratch_directory_callbacks_cannot_queue_work_for_a_replacement()
    {
        using var watcher = NewWatcher();
        Watch(watcher);
        var stale = watcher.CaptureDirectoryChangeCallbackForTests("source");
        var (_, timer) = Watch(watcher, "replacement");
        int scheduled = timer.ScheduleCount;
        stale(Path.Combine(_root.FullName, "source-folder", "gone.tmp"));
        watcher.CaptureDirectoryChangeCallbackForTests("source")(
            Path.Combine(_root.FullName, "app-data", "internal.tmp"));
        Assert.Equal(scheduled, timer.ScheduleCount);
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
    }

    [Fact]
    public void Rename_into_an_ignored_name_reconciles_the_original_document_once()
    {
        using var watcher = NewWatcher();
        var (_, timer) = Watch(watcher);
        var rename = watcher.CaptureRenameCallbackForTests("source");
        var folder = Path.Combine(_root.FullName, "source-folder");
        rename(Path.Combine(folder, "manual.txt"), Path.Combine(folder, "~$manual.txt"));
        _clock.Advance(100);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public void Renames_schedule_once_only_if_at_least_one_side_can_change_the_index()
    {
        using var watcher = NewWatcher();
        Assert.True(watcher.Watch("source", _root.FullName, consentBroad: true));
        var timer = _clock.Timers[^1];
        var rename = watcher.CaptureRenameCallbackForTests("source");
        string Root(string name) => Path.Combine(_root.FullName, name);
        string Data(string name) => Path.Combine(_root.FullName, "app-data", name);
        int before = timer.ScheduleCount;
        rename(Data("old.db"), Data("new.db"));
        rename(Root("cache.tmp"), Root("~$cache.txt"));
        Assert.Equal(before, timer.ScheduleCount);
        rename(Root("leaving.txt"), Data("incoming.txt"));
        rename(Data("export.txt"), Root("arrived.txt"));
        rename(Root("old.txt"), Root("new.txt"));
        Assert.Equal(before + 3, timer.ScheduleCount);
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Fact]
    public async Task A_real_file_rename_to_an_office_lock_name_notifies_the_watcher()
    {
        var folder = _root.CreateSubdirectory("live-source").FullName;
        string original = Path.Combine(folder, "tracked.txt");
        string ignored = Path.Combine(folder, "~$tracked.txt");
        File.WriteAllText(original, "local fixture");
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new KnowledgeFolderWatcher(id => { started.TrySetResult(id); },
            () => false, TimeSpan.FromMilliseconds(20), dataRoot: Path.Combine(_root.FullName, "app-data"));
        Assert.True(watcher.Watch("source", folder, consentBroad: true));
        File.Move(original, ignored);
        Assert.Equal("source", await started.Task.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Theory]
    [InlineData("documents.tmp")]
    [InlineData("~$documents")]
    public void Buffer_overflow_recovers_even_when_the_approved_root_looks_like_an_ignored_file(string folderName)
    {
        bool gaming = true;
        using var watcher = NewWatcher(() => gaming);
        string folder = _root.CreateSubdirectory(folderName).FullName;
        Assert.True(watcher.Watch("source", folder, consentBroad: true));
        var error = watcher.CaptureWatchErrorCallbackForTests("source");
        var timer = _clock.Timers[^1];
        error(new InternalBufferOverflowException("inert overflow observation"));
        error(new InternalBufferOverflowException("same quiet window"));
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);
        Assert.Equal(TimeSpan.FromMilliseconds(300), timer.DueIn);

        gaming = false;
        _clock.Advance(300);
        timer.DeliverQueued();
        timer.DeliverQueued();
        Assert.Single(_calls);
        Assert.True(watcher.IsWatching("source"));
    }

    [Fact]
    public void An_unavailable_listener_retires_only_its_registration_without_starting_a_scan()
    {
        using var watcher = NewWatcher();
        var (change, timer) = Watch(watcher);
        var preferences = new WatchedFolderStore(Path.Combine(_root.FullName, "watched.json"));
        preferences.Set("source", true);
        var failed = watcher.CaptureWatchErrorCallbackForTests("source");
        change("pending.txt");

        failed(new IOException("inert listener unavailable"));
        Assert.False(watcher.IsWatching("source"));
        Assert.True(timer.WasDisposed);
        Assert.Contains("source", preferences.Get());
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Empty(_calls);

        var (freshChange, freshTimer) = Watch(watcher);
        failed(new IOException("stale callback from the previous registration"));
        Assert.True(watcher.IsWatching("source"));
        freshChange("later.txt");
        _clock.Advance(100);
        freshTimer.DeliverQueued();
        Assert.Single(_calls);
    }

    [Theory]
    [InlineData("{ broken json")]
    [InlineData("null")]
    [InlineData("[null]")]
    public void An_unavailable_preferences_file_is_not_empty_and_cannot_be_overwritten(string contents)
    {
        string path = Path.Combine(_root.FullName, "watched.json");
        File.WriteAllText(path, contents);
        var preferences = new WatchedFolderStore(path);

        Assert.ThrowsAny<IOException>(() => preferences.Get());
        Assert.ThrowsAny<IOException>(() => preferences.Set("new-source", true));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public void Missing_preferences_are_empty_but_an_occupied_path_is_unavailable()
    {
        string path = Path.Combine(_root.FullName, "watched.json");
        var preferences = new WatchedFolderStore(path);
        Assert.Empty(preferences.Get());
        Directory.CreateDirectory(path);

        Assert.ThrowsAny<IOException>(() => preferences.Get());
        Assert.ThrowsAny<IOException>(() => preferences.Set("new-source", true));
        Assert.True(Directory.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Denied_preference_update_never_changes_the_runtime_when_saved_state_is_unreadable(bool enabling)
    {
        string path = Path.Combine(_root.FullName, "watched.json");
        File.WriteAllText(path, "old unreadable state");
        var preferences = new WatchedFolderStore(path);
        using var watcher = NewWatcher();
        Watch(watcher);

        Assert.Throws<WatchedFolderSettingsUnavailableException>(() => preferences.Apply("source", enabling,
            () => watcher.IsWatching("source"), () => throw new InvalidOperationException("must not enable"),
            () => watcher.Unwatch("source")));

        Assert.True(watcher.IsWatching("source"));
        Assert.Equal("old unreadable state", File.ReadAllText(path));
        preferences.ForgetRemovedSource("source");
        Assert.Equal("old unreadable state", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_preference_write_retires_only_a_new_listener(bool wasActive)
    {
        string path = Path.Combine(_root.FullName, "watched.json");
        var preferences = new WatchedFolderStore(path);
        using var watcher = NewWatcher();
        if (wasActive) Watch(watcher);

        Assert.Throws<WatchedFolderSettingsUnavailableException>(() => preferences.Apply("source", true,
            () => watcher.IsWatching("source"), () =>
            {
                Directory.CreateDirectory(path); // Occupy destination after preference preflight.
                Watch(watcher);
                return true;
            }, () => watcher.Unwatch("source")));

        Assert.Equal(wasActive, watcher.IsWatching("source"));
        Assert.True(Directory.Exists(path));
        Assert.Empty(Directory.GetFiles(_root.FullName, "watched.json.*.tmp"));
    }

    [Fact]
    public void Oversized_preferences_are_preserved()
    {
        string path = Path.Combine(_root.FullName, "watched.json");
        File.WriteAllText(path, new string(' ', 1024 * 1024 + 1));
        var preferences = new WatchedFolderStore(path);
        Assert.Throws<WatchedFolderSettingsUnavailableException>(() => preferences.Get());
        Assert.Throws<WatchedFolderSettingsUnavailableException>(() => preferences.Set("source", true));
        Assert.Equal(1024 * 1024 + 1L, new FileInfo(path).Length);
    }

    [Fact]
    public void Runtime_status_keeps_saved_preference_separate_from_active_registration()
    {
        using var watcher = NewWatcher();
        string folder = _root.CreateSubdirectory("status-source").FullName;
        var preferences = new WatchedFolderStore(Path.Combine(_root.FullName, "watched.json"));
        preferences.Set("lost", true);
        preferences.Set("active", true);
        Assert.True(watcher.Watch("lost", folder, consentBroad: true));
        Assert.True(watcher.Watch("active", folder, consentBroad: true));
        Assert.True(watcher.Watch("not-configured", folder, consentBroad: true));
        watcher.CaptureWatchErrorCallbackForTests("lost")(new IOException("inert listener unavailable"));

        var statuses = watcher.SnapshotConfiguredStatus(preferences.Get());

        Assert.Equal(new[]
        {
            new PaRuX.Contracts.WatchedFolderStatusDto("active", true),
            new PaRuX.Contracts.WatchedFolderStatusDto("lost", false)
        }, statuses);
        Assert.Equal(new[] { "active", "lost" }, preferences.Get().OrderBy(id => id));
        Assert.Empty(_calls);

        Assert.True(watcher.Watch("lost", folder, consentBroad: true));
        Assert.True(watcher.SnapshotConfiguredStatus(preferences.Get()).All(status => status.Active == true));
        Assert.False(statuses[1].Active == true);
    }

    [Fact]
    public void An_unavailable_watcher_at_startup_does_not_stop_later_configured_sources()
    {
        using var watcher = NewWatcher();
        string folder = _root.CreateSubdirectory("restored-folder").FullName;
        var preferences = new WatchedFolderStore(Path.Combine(_root.FullName, "watched.json"));
        preferences.Set("unavailable", true);
        preferences.Set("healthy", true);
        var ids = preferences.Get();
        _clock.NextTimerFailure = new IOException("fixture backend unavailable");
        var result = watcher.RestoreConfigured(
            [new() { Id = "unavailable", FolderPath = folder },
             new() { Id = "healthy", FolderPath = folder },
             new() { Id = "never-authorized", FolderPath = folder }], ids);

        Assert.Equal((1, 1), result);
        Assert.False(watcher.IsWatching("unavailable"));
        Assert.False(watcher.IsWatching("never-authorized"));
        Assert.True(watcher.IsWatching("healthy"));
        Assert.Equal(new[] { "healthy", "unavailable" }, preferences.Get().OrderBy(id => id));
    }

    [Fact]
    public void A_missing_folder_during_restore_does_not_register_an_unrelated_folder()
    {
        using var watcher = NewWatcher();
        string present = _root.CreateSubdirectory("present").FullName;
        var ids = new HashSet<string>(StringComparer.Ordinal) { "missing" };
        var result = watcher.RestoreConfigured(
            [new() { Id = "missing", FolderPath = Path.Combine(_root.FullName, "not-present") },
             new() { Id = "other", FolderPath = present }], ids);
        Assert.Equal((0, 1), result);
        Assert.False(watcher.IsWatching("missing"));
        Assert.False(watcher.IsWatching("other"));
    }

    [Fact]
    public void Restore_does_not_hide_unexpected_programming_failures()
    {
        using var watcher = NewWatcher();
        string folder = _root.CreateSubdirectory("present").FullName;
        _clock.NextTimerFailure = new InvalidOperationException("fixture non-filesystem failure");
        var ids = new HashSet<string>(StringComparer.Ordinal) { "configured" };
        Assert.Throws<InvalidOperationException>(() =>
            watcher.RestoreConfigured([new() { Id = "configured", FolderPath = folder }], ids));
        Assert.False(watcher.IsWatching("configured"));
    }

    [Fact]
    public void Scoped_file_hints_are_bounded_exact_snapshot_evidence_and_not_directory_or_scratch_inputs()
    {
        string folder = _root.CreateSubdirectory("scoped").FullName;
        string registration = new('a', 64);
        var binding = new WatchedFolderFileHints.Binding("source", folder, registration, 7);
        IReadOnlySet<string>? observed = null;
        WatchedFolderFileHints? retired = null;
        using var watcher = new KnowledgeFolderWatcher((id, hint) =>
        {
            retired = Assert.IsType<WatchedFolderFileHints>(hint);
            Assert.Equal(WatchedFolderStart.Rejected, retired.Admit("other", folder, registration, 7, _ => throw new Exception()));
            Assert.Equal(WatchedFolderStart.Started, retired.Admit(id, folder, registration, 8, paths =>
            { Assert.Null(paths); return WatchedFolderStart.Started; }));
            Assert.Equal(WatchedFolderStart.Rejected, retired.Admit(id, folder + "-elsewhere", registration, 7, _ => throw new Exception()));
            return retired.Admit(id, folder, registration, 7, paths =>
            { observed = Assert.IsAssignableFrom<IReadOnlySet<string>>(paths); return WatchedFolderStart.Started; });
        }, () => false, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300),
            Path.Combine(_root.FullName, "app-data"), _clock);
        Assert.True(watcher.Watch("source", folder, true, out _, binding));
        var change = watcher.CaptureChangeCallbackForTests("source");
        var rename = watcher.CaptureRenameCallbackForTests("source");
        string first = Path.Combine(folder, "first.txt"), second = Path.Combine(folder, "second.txt");
        rename(first, second);
        change(first);
        change(Path.Combine(folder, "editor.tmp"));
        change(Path.Combine(folder + "-unrelated", "outside.txt"));
        watcher.CaptureDirectoryChangeCallbackForTests("source")(Path.Combine(folder, "discovered directory"));
        watcher.CaptureWatchErrorCallbackForTests("source")(new InternalBufferOverflowException());
        for (int i = 0; i < 80; i++) change(Path.Combine(folder, $"other-{i}.txt"));
        _clock.Advance(100);
        _clock.Timers[^1].DeliverQueued();
        Assert.Equal(64, observed!.Count);
        Assert.Contains(first, observed);
        Assert.Contains(second, observed);
        Assert.DoesNotContain(Path.Combine(folder, "editor.tmp"), observed);
        Assert.DoesNotContain(Path.Combine(folder + "-unrelated", "outside.txt"), observed);
        Assert.DoesNotContain(Path.Combine(folder, "discovered directory"), observed);
        Assert.DoesNotContain(Path.Combine(folder, "other-79.txt"), observed);
        Assert.Equal(WatchedFolderStart.Rejected, retired!.Admit("source", folder, registration, 7, _ => throw new Exception()));
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("superseded")]
    [InlineData("replacement")]
    public void Scoped_hints_are_kept_for_busy_but_retired_before_a_replaced_or_newer_burst_can_queue(string scenario)
    {
        string folder = _root.CreateSubdirectory("scoped").FullName;
        string registration = new('a', 64);
        var binding = new WatchedFolderFileHints.Binding("source", folder, registration, 7);
        int observed = 0;
        var rounds = new List<IReadOnlySet<string>>();
        KnowledgeFolderWatcher? scope = null;
        Action<string>? change = null;
        using var watcher = new KnowledgeFolderWatcher((id, hint) =>
        {
            observed++;
            var ticket = Assert.IsType<WatchedFolderFileHints>(hint);
            bool first = observed == 1;
            if (first && scenario == "superseded") change!(Path.Combine(folder, "second.txt"));
            if (first && scenario == "replacement")
                Assert.True(scope!.Watch("source", folder, true, out _, binding with { ResetGeneration = 8 }));
            var outcome = ticket.Admit(id, folder, registration, 7, paths =>
            {
                rounds.Add(Assert.IsAssignableFrom<IReadOnlySet<string>>(paths));
                return first && scenario == "busy" ? WatchedFolderStart.Busy : WatchedFolderStart.Started;
            });
            if (first && scenario != "busy") Assert.Equal(WatchedFolderStart.Rejected, outcome);
            return outcome;
        }, () => false, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300),
            Path.Combine(_root.FullName, "app-data"), _clock);
        scope = watcher;
        Assert.True(watcher.Watch("source", folder, true, out _, binding));
        change = watcher.CaptureChangeCallbackForTests("source");
        var timer = _clock.Timers[^1];
        string first = Path.Combine(folder, "first.txt"), second = Path.Combine(folder, "second.txt");
        change(first);
        _clock.Advance(100);
        timer.DeliverQueued();
        if (scenario == "replacement")
        {
            _clock.Advance(300);
            timer.DeliverQueued();
            Assert.Equal(1, observed);
            Assert.Empty(rounds);
            return;
        }
        if (scenario == "busy") change(second);
        _clock.Advance(300);
        timer.DeliverQueued();
        Assert.Equal(2, observed);
        Assert.Equal(scenario == "busy" ? 2 : 1, rounds.Count);
        Assert.Equal(new[] { first, second }, rounds[^1].Order(StringComparer.Ordinal));
        if (scenario == "busy") Assert.Equal(first, Assert.Single(rounds[0]));
    }

    private KnowledgeFolderWatcher NewAcknowledgedWatcher(Func<string, WatchedFolderStart> start) =>
        new(start, () => false, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300),
            Path.Combine(_root.FullName, "app-data"), _clock);

    [Fact]
    public void Failure_during_setup_never_leaves_a_live_registration()
    {
        using var watcher = NewWatcher();
        _clock.FailNewTimer = true;
        Assert.Throws<InvalidOperationException>(() => Watch(watcher));
        Assert.False(watcher.IsWatching("source"));
        _clock.FailNewTimer = false;
        var (change, timer) = Watch(watcher);
        change("recovered.txt");
        _clock.Advance(100);
        timer.DeliverQueued();
        Assert.Single(_calls);
    }

    private KnowledgeFolderWatcher NewWatcher(Func<bool>? gaming = null) =>
        new(_calls.Add, gaming ?? (() => false), TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(300), Path.Combine(_root.FullName, "app-data"), _clock);

    private (Action<string> Change, ManualTimer Timer) Watch(KnowledgeFolderWatcher watcher, string folderName = "source-folder")
    {
        var folder = _root.CreateSubdirectory(folderName).FullName;
        Assert.True(watcher.Watch("source", folder, consentBroad: true));
        var callback = watcher.CaptureChangeCallbackForTests("source");
        return (path => callback(Path.Combine(folder, path)), _clock.Timers[^1]);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public List<ManualTimer> Timers { get; } = [];
        public bool FailNewTimer;
        public Exception? NextTimerFailure;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int milliseconds) => _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (NextTimerFailure is { } failure)
            {
                NextTimerFailure = null;
                throw failure;
            }
            if (FailNewTimer) throw new InvalidOperationException("fixture timer setup failed");
            var timer = new ManualTimer(callback, state);
            Timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool WasDisposed;
        public int ScheduleCount;
        public TimeSpan DueIn;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.False(WasDisposed);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            ScheduleCount++;
            DueIn = dueTime;
            return true;
        }

        // Simulate a callback already queued by the timer thread, even when
        // Change or Dispose happened before that callback got to execute.
        public void DeliverQueued() => callback(state);
        public void Dispose() => WasDisposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
