using PaRuX.Server.Orchestration.Gaming;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StreamingModeServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-stream-" + Guid.NewGuid().ToString("N"));
    private string JournalPath => Path.Combine(_dir, "display-journal.json");

    public StreamingModeServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class FakeHost : IStreamingHost
    {
        public SunshineProbe Probe = new(true, false);
        public bool HangStart, FailStop;
        public readonly List<string> Log = new();
        public SunshineProbe ProbeSunshine() => Probe;
        public async Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct)
        {
            Log.Add("start");
            if (HangStart) await Task.Delay(Timeout.Infinite, ct);
            return new OwnedProcessHandle(4242, DateTime.UtcNow);
        }
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle h, CancellationToken ct)
        {
            Log.Add("stop " + h.Pid);
            return Task.FromResult(!FailStop);
        }
    }

    private sealed class SettlingHost : IStreamingHost
    {
        public TaskCompletionSource<OwnedProcessHandle> Current { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts { get; private set; }
        public List<OwnedProcessHandle> StopAttempts { get; } = new();
        public bool StopConfirmed = true;
        public SunshineProbe ProbeSunshine() => new(true, false);
        public Task<OwnedProcessHandle> StartSunshineAsync(CancellationToken ct)
        {
            Starts++;
            return Current.Task; // Simulates a start that cannot complete promptly when the caller leaves.
        }
        public Task<bool> StopOwnedSunshineAsync(OwnedProcessHandle h, CancellationToken ct)
        {
            StopAttempts.Add(h);
            return Task.FromResult(StopConfirmed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsettled_admitted_start_blocks_a_successor_and_only_exact_late_handle_is_cleaned(bool cancel)
    {
        var host = new SettlingHost();
        var display = new FakeDisplay();
        var journal = new DisplayChangeJournal(JournalPath);
        var svc = new StreamingModeService(host, display, journal, TimeSpan.FromMilliseconds(cancel ? 5000 : 35));
        using var cts = new CancellationTokenSource();

        Task<StreamingStatus> started = svc.StartAsync(Req(), cts.Token);
        Assert.Equal(1, host.Starts);
        if (cancel) cts.Cancel();
        StreamingStatus abandoned = await started.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(StreamingState.Failed, abandoned.State);
        Assert.False(abandoned.SunshineOwnedByPaRuX);
        Assert.False(abandoned.DisplayRestorePending);
        Assert.Contains(abandoned.Steps, step => step.Name == "start" &&
            step.Outcome == (cancel ? StreamingStepOutcome.Cancelled : StreamingStepOutcome.TimedOut));
        var review = svc.ObserveRecovery();
        Assert.True(review.OwnedCleanupPending);
        Assert.True(review.CanStop);
        Assert.False(svc.RecoverAfterCrash().Clean);
        Assert.Empty(journal.Pending());
        Assert.Equal("off", display.Values["D1|Hdr"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync(Req(), CancellationToken.None));
        var awaitingHost = await svc.StopReviewedAsync(review.Revision);
        Assert.True(awaitingHost.OwnedCleanupPending);
        Assert.False(awaitingHost.DisplayRestorePending);
        Assert.False(awaitingHost.IsClear);
        Assert.Empty(host.StopAttempts);

        var firstHandoff = new OwnedProcessHandle(4242, DateTime.UnixEpoch);
        host.Current.SetResult(firstHandoff);
        Assert.Empty(host.StopAttempts); // No background stop was scheduled.
        Assert.False(svc.Status().SunshineOwnedByPaRuX); // Receipt is handed over only during exact rollback.
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StopReviewedAsync(review.Revision));

        host.StopConfirmed = false;
        var unconfirmed = await svc.StopReviewedAsync(awaitingHost.Revision);
        Assert.True(unconfirmed.OwnedCleanupPending);
        Assert.True(svc.Status().SunshineOwnedByPaRuX);
        Assert.Equal(firstHandoff, Assert.Single(host.StopAttempts));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync(Req(), CancellationToken.None));

        host.StopConfirmed = true;
        Assert.True((await svc.StopReviewedAsync(unconfirmed.Revision)).IsClear);
        Assert.Equal(new[] { firstHandoff, firstHandoff }, host.StopAttempts);
        var successor = new OwnedProcessHandle(firstHandoff.Pid, firstHandoff.StartedUtc.AddSeconds(3));
        host.Current = new TaskCompletionSource<OwnedProcessHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Current.SetResult(successor);
        Assert.Equal(StreamingState.Active, (await svc.StartAsync(Req(disp: false), CancellationToken.None)).State);
        Assert.Equal(2, host.Starts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StopReviewedAsync(unconfirmed.Revision));
        Assert.Equal(StreamingState.Idle, (await svc.StopAsync()).State);
        Assert.Equal(new[] { firstHandoff, firstHandoff, successor }, host.StopAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_start_without_a_handed_over_handle_never_guesses_a_cleanup_target(bool cancelledHost)
    {
        var host = new SettlingHost();
        var svc = new StreamingModeService(host, new FakeDisplay(), new DisplayChangeJournal(JournalPath), TimeSpan.FromMilliseconds(35));
        Assert.Equal(StreamingState.Failed, (await svc.StartAsync(Req(), CancellationToken.None)).State);
        var review = svc.ObserveRecovery();
        Assert.True(review.CanStop);
        if (cancelledHost) host.Current.SetCanceled();
        else host.Current.SetException(new IOException("fixture late host fault"));
        Assert.True((await svc.StopReviewedAsync(review.Revision)).IsClear);
        Assert.Empty(host.StopAttempts);
        Assert.False(svc.Status().DisplayRestorePending);
        Assert.Equal(1, host.Starts);
    }

    private sealed class FakeDisplay : IStreamingDisplayController
    {
        public readonly Dictionary<string, string> Values = new() { ["D1|Hdr"] = "off", ["D1|RefreshRate"] = "60" };
        public bool FailApply, FailRestore, MonitorGone, Hang;
        public Action? OnApply;
        public Action? BeforeApply, BeforeRestore;
        public bool MutateBeforeReject;
        public string? Read(string id, DisplayChangeKind k) => Values.TryGetValue(id + "|" + k, out string? v) ? v : null;
        public bool Apply(string id, DisplayChangeKind k, string v)
        {
            BeforeApply?.Invoke();
            if (Hang) Thread.Sleep(2000);
            if (FailApply)
            {
                if (MutateBeforeReject) Values[id + "|" + k] = v;
                return false;
            }
            Values[id + "|" + k] = v; OnApply?.Invoke(); return true;
        }
        public RestoreOutcome Restore(DisplayJournalEntry e)
        {
            BeforeRestore?.Invoke();
            if (MonitorGone) return RestoreOutcome.NotApplicable;
            if (FailRestore) return RestoreOutcome.Failed;
            Values[e.DisplayId + "|" + e.Kind] = e.PreviousValue;
            return RestoreOutcome.Restored;
        }
    }

    private (StreamingModeService svc, FakeHost host, FakeDisplay disp, DisplayChangeJournal journal) Make(int timeoutMs = 500)
    {
        var host = new FakeHost(); var disp = new FakeDisplay(); var journal = new DisplayChangeJournal(JournalPath);
        return (new StreamingModeService(host, disp, journal, TimeSpan.FromMilliseconds(timeoutMs)), host, disp, journal);
    }

    private static StreamingStartRequest Req(bool sun = true, bool disp = true, string kind = "Hdr") =>
        new(sun, new StreamingDisplayTarget("D1", Enum.Parse<DisplayChangeKind>(kind), kind == "Hdr" ? "on" : "120"), disp);

    [Fact]
    public async Task Start_WithConsent_StartsOwnedSunshine_ChangesDisplay_AndJournals()
    {
        var (svc, host, disp, journal) = Make();
        StreamingStatus s = await svc.StartAsync(Req(), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.True(s.SunshineOwnedByPaRuX);
        Assert.True(s.DisplayRestorePending);
        Assert.Equal("on", disp.Values["D1|Hdr"]);
        Assert.Single(journal.Pending());
        Assert.Equal("off", journal.Pending()[0].PreviousValue);
    }

    [Fact]
    public async Task Stop_RestoresDisplay_StopsOwnedSunshine_ClearsJournal()
    {
        var (svc, host, disp, journal) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        StreamingStatus s = await svc.StopAsync();
        Assert.Equal(StreamingState.Idle, s.State);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.Empty(journal.Pending());
        Assert.Contains("stop 4242", host.Log);
        Assert.False(s.SunshineOwnedByPaRuX);
    }

    [Fact]
    public async Task Start_WithoutSunshineConsent_FailsHonestly_AndStartsNothing()
    {
        var (svc, host, disp, _) = Make();
        StreamingStatus s = await svc.StartAsync(Req(sun: false), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Contains("consent", s.Message);
        Assert.DoesNotContain("start", host.Log);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
    }

    [Fact]
    public async Task Start_WithoutDisplayConsent_SkipsDisplay_ButStillActive()
    {
        var (svc, _, disp, journal) = Make();
        StreamingStatus s = await svc.StartAsync(Req(disp: false), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.Empty(journal.Pending());
        Assert.Contains(s.Steps, x => x.Name == "display" && x.Outcome == StreamingStepOutcome.Skipped);
    }

    [Fact]
    public async Task Start_SunshineNotInstalled_FailsAndNeverInstalls()
    {
        var (svc, host, _, _) = Make();
        host.Probe = new SunshineProbe(false, false);
        StreamingStatus s = await svc.StartAsync(Req(), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Contains("not installed", s.Message);
        Assert.Empty(host.Log);
    }

    [Fact]
    public async Task UserManagedRunningSunshine_IsNeverStopped()
    {
        var (svc, host, _, _) = Make();
        host.Probe = new SunshineProbe(true, true);
        StreamingStatus s = await svc.StartAsync(Req(sun: false), CancellationToken.None);
        Assert.Equal(StreamingState.Active, s.State);
        Assert.False(s.SunshineOwnedByPaRuX);
        await svc.StopAsync();
        Assert.Empty(host.Log); // neither started nor stopped
    }

    [Fact]
    public async Task Cancellation_DuringSunshineStart_RollsBack_AndLeavesNoJournal()
    {
        var (svc, host, disp, journal) = Make(5000);
        host.HangStart = true;
        using var cts = new CancellationTokenSource();
        Task<StreamingStatus> t = svc.StartAsync(Req(), cts.Token);
        cts.CancelAfter(50);
        StreamingStatus s = await t;
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Contains(s.Steps, x => x.Outcome == StreamingStepOutcome.Cancelled);
        Assert.Empty(journal.Pending());
        Assert.Equal("off", disp.Values["D1|Hdr"]);
    }

    [Fact]
    public async Task Cancellation_AlreadyCancelledToken_DoesNotChangeDisplay()
    {
        var (svc, _, disp, journal) = Make();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        StreamingStatus s = await svc.StartAsync(Req(), cts.Token);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Timeout_DuringSunshineStart_IsBounded_AndReportedAsTimedOut()
    {
        var (svc, host, _, _) = Make(100);
        host.HangStart = true;
        StreamingStatus s = await svc.StartAsync(Req(), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Contains(s.Steps, x => x.Outcome == StreamingStepOutcome.TimedOut);
    }

    [Fact]
    public async Task DisplayApplyTimeout_KeepsJournalUntilLateDriverCallCanBeUndone()
    {
        var (svc, host, disp, journal) = Make(150);
        using var release = new ManualResetEventSlim();
        using var applied = new ManualResetEventSlim();
        disp.BeforeApply = () => release.Wait(TimeSpan.FromSeconds(5));
        disp.OnApply = () => applied.Set();
        try
        {
            StreamingStatus s = await svc.StartAsync(Req(), CancellationToken.None);
            Assert.Equal(StreamingState.Failed, s.State);
            Assert.True(s.DisplayRestorePending);
            Assert.Single(journal.Pending());
            Assert.Contains("stop 4242", host.Log);
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync(Req(), default));
        }
        finally { release.Set(); }
        Assert.True(applied.Wait(TimeSpan.FromSeconds(5)));
        StreamingStatus stopped = await svc.StopAsync();
        if (stopped.DisplayRestorePending)
        {
            // The fake signal fires just before the Task returns; a retry must
            // not race that last instruction or falsely clear the journal.
            for (int i = 0; i < 50 && stopped.DisplayRestorePending; i++)
            {
                await Task.Delay(20);
                stopped = await svc.StopAsync();
            }
        }
        Assert.Equal(StreamingState.Idle, stopped.State);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Driver_rejection_after_mutation_still_restores_original_display_value()
    {
        var (svc, _, disp, journal) = Make();
        disp.FailApply = true;
        disp.MutateBeforeReject = true;
        StreamingStatus s = await svc.StartAsync(Req(), default);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task Restore_timeout_does_not_launch_a_second_concurrent_restore()
    {
        var (svc, _, disp, journal) = Make(100);
        await svc.StartAsync(Req(), default);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        disp.BeforeRestore = () => { Interlocked.Increment(ref calls); release.Wait(TimeSpan.FromSeconds(5)); };
        try
        {
            Assert.True((await svc.StopAsync()).DisplayRestorePending);
            Assert.True((await svc.StopAsync()).DisplayRestorePending);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Single(journal.Pending());
        }
        finally { release.Set(); }
        var final = await svc.StopAsync();
        Assert.Equal(StreamingState.Idle, final.State);
        Assert.Empty(journal.Pending());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("display")]
    [InlineData("stable-display")]
    [InlineData("values")]
    [InlineData("time")]
    [InlineData("time-kind")]
    public async Task Pending_restore_cannot_credit_same_id_with_changed_exact_receipt(string change)
    {
        var (svc, host, disp, journal) = Make(100);
        host.Probe = new(true, true);
        Assert.Equal(StreamingState.Active, (await svc.StartAsync(Req(sun: false), default)).State);
        DisplayJournalEntry original = Assert.Single(journal.Pending());
        DisplayJournalEntry replacement = change switch
        {
            "owner" => original with { Owner = "other-owner" },
            "display" => original with { DisplayId = "D2" },
            "stable-display" => original with { StableId = "another-tv" },
            "values" => original with { PreviousValue = "different-prior", AppliedValue = "different-applied" },
            "time" => original with { CreatedUtc = original.CreatedUtc.AddTicks(1) },
            "time-kind" => original with { CreatedUtc = DateTime.SpecifyKind(original.CreatedUtc, DateTimeKind.Unspecified) },
            _ => throw new InvalidOperationException()
        };
        using var started = new ManualResetEventSlim();
        using var unblock = new ManualResetEventSlim();
        int calls = 0;
        disp.BeforeRestore = () =>
        {
            Interlocked.Increment(ref calls);
            started.Set();
            unblock.Wait(TimeSpan.FromSeconds(5));
        };
        try
        {
            Assert.True((await svc.StopAsync()).DisplayRestorePending);
            Assert.True(started.Wait(TimeSpan.FromSeconds(1)));
            File.WriteAllText(JournalPath, System.Text.Json.JsonSerializer.Serialize(new[] { replacement }));
            var whileRunning = await svc.StopAsync();
            Assert.Equal(StreamingState.Failed, whileRunning.State);
            Assert.True(whileRunning.DisplayRestorePending);
            Assert.Equal(replacement, Assert.Single(journal.Pending()));
            Assert.Equal(1, calls);
        }
        finally { unblock.Set(); }

        var settled = await svc.StopAsync();
        Assert.Equal(StreamingState.Failed, settled.State);
        Assert.Equal(replacement, Assert.Single(journal.Pending()));
        Assert.Equal(1, calls);
        Assert.DoesNotContain(settled.Steps, step => step.Name == "restore" && step.Outcome == StreamingStepOutcome.Done);
    }

    [Fact]
    public async Task Receipt_replaced_during_native_restore_is_not_retired_after_the_call_returns()
    {
        var (svc, host, disp, journal) = Make();
        host.Probe = new(true, true);
        Assert.Equal(StreamingState.Active, (await svc.StartAsync(Req(sun: false), default)).State);
        var original = Assert.Single(journal.Pending());
        var replacement = original with { StableId = "different-tv" };
        disp.BeforeRestore = () => File.WriteAllText(JournalPath, System.Text.Json.JsonSerializer.Serialize(new[] { replacement }));
        var status = await svc.StopAsync();
        Assert.Equal(StreamingState.Failed, status.State);
        Assert.True(status.DisplayRestorePending);
        Assert.Equal(replacement, Assert.Single(journal.Pending()));
        Assert.DoesNotContain(status.Steps, step => step.Name == "restore" && step.Outcome == StreamingStepOutcome.Done);
    }

    [Fact]
    public void Exact_older_receipt_is_not_retired_over_a_new_same_owner_dependency()
    {
        var journal = new DisplayChangeJournal(JournalPath);
        var older = new DisplayJournalEntry("older", DisplayChangeKind.Hdr, "D1", "off", "on",
            DateTime.UtcNow, StreamingModeService.JournalOwner, "tv");
        var newer = older with { Id = "newer", CreatedUtc = older.CreatedUtc.AddTicks(1) };
        var foreign = newer with { Id = "foreign", Owner = "foreign-owner" };
        journal.Begin(older);
        journal.Begin(newer);
        journal.Begin(foreign);
        Assert.False(journal.CompleteNewestExact(older));
        Assert.True(journal.CompleteNewestExact(newer));
        Assert.Equal(new[] { older, foreign }, journal.Pending());
    }

    [Fact]
    public async Task DisplayApplyRejected_RollsBackSunshine_AndClearsJournal()
    {
        var (svc, host, disp, journal) = Make();
        disp.FailApply = true;
        StreamingStatus s = await svc.StartAsync(Req(), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Empty(journal.Pending());
        Assert.Contains("stop 4242", host.Log);
    }

    [Fact]
    public async Task UnreadableCurrentValue_ChangesNothing()
    {
        var (svc, _, disp, journal) = Make();
        StreamingStatus s = await svc.StartAsync(
            new StreamingStartRequest(true, new StreamingDisplayTarget("D9", DisplayChangeKind.Hdr, "on"), true), CancellationToken.None);
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.Empty(journal.Pending());
        Assert.False(disp.Values.ContainsKey("D9|Hdr"));
    }

    [Fact]
    public async Task Stop_WhenRestoreFails_KeepsJournal_ReportsFailed_AndBlocksNextStart()
    {
        var (svc, _, disp, journal) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        disp.FailRestore = true;
        StreamingStatus s = await svc.StopAsync();
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.True(s.DisplayRestorePending);
        Assert.Single(journal.Pending());
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync(Req(), CancellationToken.None));
    }

    [Fact]
    public async Task CrashRecovery_NewInstance_RestoresDisplayFromJournal()
    {
        var (svc, _, disp, _) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        // Simulated crash: the first service is abandoned without Stop; display is still changed.
        Assert.Equal("on", disp.Values["D1|Hdr"]);
        var svc2 = new StreamingModeService(new FakeHost(), disp, new DisplayChangeJournal(JournalPath), TimeSpan.FromMilliseconds(500));
        DisplayRecoveryReport r = svc2.RecoverAfterCrash();
        Assert.Equal(1, r.Restored);
        Assert.True(r.Clean);
        Assert.Equal("off", disp.Values["D1|Hdr"]);
        Assert.False(File.Exists(JournalPath));
    }

    [Fact]
    public async Task CrashRecovery_MonitorGone_DiscardsEntry()
    {
        var (svc, _, disp, journal) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        disp.MonitorGone = true;
        DisplayRecoveryReport r = new StreamingModeService(new FakeHost(), disp, journal, TimeSpan.FromSeconds(1)).RecoverAfterCrash();
        Assert.Equal(1, r.Discarded);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public async Task CrashRecovery_RestoreFails_KeepsEntryForRetry_ThenSucceeds()
    {
        var (svc, _, disp, journal) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        disp.FailRestore = true;
        var svc2 = new StreamingModeService(new FakeHost(), disp, journal, TimeSpan.FromSeconds(1));
        Assert.Equal(1, svc2.RecoverAfterCrash().Failed);
        Assert.Single(journal.Pending());
        disp.FailRestore = false;
        Assert.Equal(1, svc2.RecoverAfterCrash().Restored);
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public void Journal_CorruptFile_IsQuarantined_AndReported()
    {
        File.WriteAllText(JournalPath, "{ not json");
        var journal = new DisplayChangeJournal(JournalPath);
        DisplayRecoveryReport r = journal.RecoverAfterCrash(new FakeDisplay());
        Assert.True(r.JournalWasCorrupt);
        Assert.False(r.Clean);
        Assert.Contains(Directory.GetFiles(_dir), f => f.Contains(".corrupt-"));
    }

    [Fact]
    public void Journal_rejects_duplicate_and_invalid_entries_without_overwriting_restore_point()
    {
        var journal = new DisplayChangeJournal(JournalPath);
        var original = new DisplayJournalEntry("one", DisplayChangeKind.Hdr, "D1", "off", "on",
            DateTime.UtcNow, "streaming-mode", "tv-A");
        journal.Begin(original);
        Assert.Throws<InvalidOperationException>(() => journal.Begin(original));
        Assert.Throws<InvalidOperationException>(() => journal.Begin(original with { Id = "two", PreviousValue = new string('x', 513) }));
        Assert.Equal(original, Assert.Single(journal.Pending()));
        Assert.True(journal.CompleteNewestExact(original));
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public void Journal_Begin_IsBounded()
    {
        var journal = new DisplayChangeJournal(JournalPath);
        for (int i = 0; i < DisplayChangeJournal.MaxEntries; i++)
            journal.Begin(new DisplayJournalEntry("e" + i, DisplayChangeKind.Hdr, "D1", "off", "on", DateTime.UtcNow, "t"));
        Assert.Throws<InvalidOperationException>(() =>
            journal.Begin(new DisplayJournalEntry("x", DisplayChangeKind.Hdr, "D1", "off", "on", DateTime.UtcNow, "t")));
    }

    [Fact]
    public void Journal_Recovery_RestoresNewestFirst_AndOnlyOwnedEntries()
    {
        var journal = new DisplayChangeJournal(JournalPath);
        journal.Begin(new DisplayJournalEntry("a", DisplayChangeKind.Hdr, "D1", "off", "on", DateTime.UtcNow, "streaming-mode"));
        journal.Begin(new DisplayJournalEntry("b", DisplayChangeKind.RefreshRate, "D1", "60", "120", DateTime.UtcNow, "other"));
        journal.Begin(new DisplayJournalEntry("c", DisplayChangeKind.Resolution, "D1", "1080p", "4k", DateTime.UtcNow, "streaming-mode"));
        var order = new List<string>();
        journal.RecoverAfterCrash(new Recorder(order), "streaming-mode");
        Assert.Equal(new[] { "c", "a" }, order);
        Assert.Equal("b", Assert.Single(journal.Pending()).Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Journal_recovery_keeps_earlier_changes_pending_when_newer_restore_is_unconfirmed(bool throws)
    {
        const string owner = StreamingModeService.JournalOwner;
        var journal = new DisplayChangeJournal(JournalPath);
        var older = new DisplayJournalEntry("older", DisplayChangeKind.Hdr, "D1", "off", "on", DateTime.UnixEpoch, owner, "tv-A");
        var foreign = older with { Id = "foreign", Owner = "other" };
        var interrupted = older with { Id = "interrupted", PreviousValue = "on", AppliedValue = "off" };
        var latest = older with { Id = "latest" };
        foreach (var receipt in new[] { older, foreign, interrupted, latest }) journal.Begin(receipt);
        var restorer = new RecoveryBarrierRestorer(throws);

        DisplayRecoveryReport first = journal.RecoverAfterCrash(restorer, owner);
        Assert.Equal(1, first.Restored);
        Assert.Equal(1, first.Failed);
        Assert.False(first.Clean);
        Assert.Equal(new[] { "latest", "interrupted" }, restorer.Calls);
        Assert.Equal(new[] { older, foreign, interrupted }, journal.Pending());

        byte[] pending = File.ReadAllBytes(JournalPath);
        restorer.Calls.Clear();
        DisplayRecoveryReport stillBlocked = journal.RecoverAfterCrash(restorer, owner);
        Assert.Equal(0, stillBlocked.Restored);
        Assert.Equal(1, stillBlocked.Failed);
        Assert.Equal(new[] { "interrupted" }, restorer.Calls);
        Assert.Equal(pending, File.ReadAllBytes(JournalPath));

        restorer.Blocked = false;
        restorer.Calls.Clear();
        DisplayRecoveryReport retried = journal.RecoverAfterCrash(restorer, owner);
        Assert.True(retried.Clean);
        Assert.Equal(2, retried.Restored);
        Assert.Equal(new[] { "interrupted", "older" }, restorer.Calls);
        Assert.Equal(foreign, Assert.Single(journal.Pending()));
    }

    private sealed class RecoveryBarrierRestorer(bool throws) : IDisplayChangeRestorer
    {
        public bool Blocked = true;
        public List<string> Calls { get; } = new();
        public RestoreOutcome Restore(DisplayJournalEntry entry)
        {
            Calls.Add(entry.Id);
            if (!Blocked || entry.Id != "interrupted") return RestoreOutcome.Restored;
            if (throws) throw new IOException("fixture restore interrupted");
            return RestoreOutcome.Failed;
        }
    }

    private sealed class Recorder : IDisplayChangeRestorer
    {
        private readonly List<string> _log;
        public Recorder(List<string> log) => _log = log;
        public RestoreOutcome Restore(DisplayJournalEntry e) { _log.Add(e.Id); return RestoreOutcome.Restored; }
    }

    [Fact]
    public async Task DoubleStart_IsRejected_WhileActive()
    {
        var (svc, _, _, _) = Make();
        await svc.StartAsync(Req(), CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.StartAsync(Req(), CancellationToken.None));
    }

    [Fact]
    public async Task Stop_WhenSunshineStopFails_ReportsFailed_AndStillOwned()
    {
        var (svc, host, _, _) = Make();
        await svc.StartAsync(Req(disp: false), CancellationToken.None);
        host.FailStop = true;
        StreamingStatus s = await svc.StopAsync();
        Assert.Equal(StreamingState.Failed, s.State);
        Assert.True(s.SunshineOwnedByPaRuX);
    }
}
