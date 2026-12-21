using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaIdleReleaseServiceTests
{
    private sealed class Rig
    {
        public readonly MediaExecutionCoordinator Coordinator = new();
        public readonly List<TaskCompletionSource> Delays = new();
        public readonly List<TimeSpan> Durations = new();
        public int FreeCalls;
        public int AssistantCalls;
        public bool? AssistantResult;
        public bool Gaming;
        public Func<bool> FreeResult = () => true;
        public Func<Task<bool>>? FreeAsync;
        public Func<bool?>? ReleaseAssistant;
        public Func<CancellationToken, Func<bool>?, Task<bool?>>? ReleaseAssistantAsync;
        public Func<MediaIdleReleaseService.AssistantReleaseAttempt>? AssistantAttempt;
        public Func<bool>? FreeScope;
        public bool AssistantScopeAtProbe;
        public Action? OnAcquiredMaintenance;
        public readonly MediaIdleReleaseService Service;

        public Rig(Func<DateTime>? utcNow = null, Func<Func<bool>>? captureEpoch = null,
            Func<Func<bool>?>? captureDrain = null, Func<CancellationToken>? captureGamingCancellation = null,
            Func<Task, CancellationToken, Task>? waitDelay = null)
        {
            Service = new MediaIdleReleaseService(new MediaIdleReleaseService.Hooks(
                () => Gaming,
                (_, scope) => { FreeScope = scope; Interlocked.Increment(ref FreeCalls); return FreeAsync?.Invoke() ?? Task.FromResult(FreeResult()); },
                async (ct, scope) =>
                {
                    AssistantScopeAtProbe = scope?.Invoke() != false;
                    Interlocked.Increment(ref AssistantCalls);
                    if (AssistantAttempt is { } attempt) return attempt();
                    return new(ReleaseAssistantAsync is { } asyncRelease ? await asyncRelease(ct, scope)
                        : ReleaseAssistant is { } release ? release() : AssistantResult);
                },
                transition =>
                {
                    var admission = Coordinator.TryAcquireIdleRelease(transition);
                    if (admission.Lease is not null) OnAcquiredMaintenance?.Invoke();
                    return admission;
                },
                (delay, ct) =>
                {
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (Delays)
                    {
                        Durations.Add(delay);
                        Delays.Add(tcs);
                    }
                    return waitDelay is null ? tcs.Task.WaitAsync(ct) : waitDelay(tcs.Task, ct);
                },
                utcNow ?? (() => DateTime.UtcNow),
                MediaIdleReleaseService.IdleExpiry, captureEpoch, Coordinator.ReadExplicitMediaStartProof,
                captureDrain is null ? null : Coordinator.ReadPassiveAssistantDrainProof,
                CaptureGamingCancellation: captureGamingCancellation));
            if (captureDrain is not null) Coordinator.RegisterPassiveAssistantDrainCapture(captureDrain);
            Coordinator.MediaLeaseChanged += Service.OnLeaseChanged;
        }

        public async Task<TaskCompletionSource> WaitForDelayAsync(int index)
        {
            for (int i = 0; i < 400; i++)
            {
                lock (Delays) if (Delays.Count > index) return Delays[index];
                await Task.Delay(5);
            }
            throw new TimeoutException("The idle timer was not armed.");
        }
    }

    [Theory]
    [InlineData("none", 1)]
    [InlineData("queued", 0)]
    [InlineData("cancelled", 0)]
    public async Task Foreground_arrival_during_acknowledged_cache_release_retires_only_the_assistant_phase(
        string scenario, int expectedAssistantProbes)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledge = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig { AssistantResult = true, FreeAsync = () => { entered.SetResult(); return acknowledge.Task; } };
        using var request = new CancellationTokenSource();
        Task<MediaExecutionCoordinator.Lease>? writer = null;
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            (await rig.WaitForDelayAsync(0)).SetResult();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (scenario != "none")
            {
                writer = rig.Coordinator.AcquireAsync("runtime-action:foreground-fixture", request.Token).AsTask();
                Assert.False(writer.IsCompleted);
                if (scenario == "cancelled")
                {
                    request.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await writer; });
                }
            }

            acknowledge.SetResult(true);
            await rig.Service.WhenIdleForTests().WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, rig.FreeCalls);
            Assert.True(rig.Service.Snapshot().CachedModelsReleased);
            Assert.Equal(expectedAssistantProbes, rig.AssistantCalls);
            Assert.Equal(expectedAssistantProbes == 1 ? true : null, rig.Service.Snapshot().AssistantUnloaded);
            Assert.Equal(expectedAssistantProbes == 1 ? "released" : "partially-released", rig.Service.Snapshot().State);
            if (scenario == "queued") using (await writer!.WaitAsync(TimeSpan.FromSeconds(4))) { }
        }
        finally { request.Cancel(); acknowledge.TrySetResult(false); rig.Service.CancelPending(); }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task Foreground_queued_at_final_retained_handle_observation_cannot_authorize_assistant_stop(
        bool demand, int expectedStops)
    {
        var rig = new Rig();
        using var request = new CancellationTokenSource();
        Task<MediaExecutionCoordinator.Lease>? writer = null;
        int stops = 0;
        rig.ReleaseAssistantAsync = async (ct, scope) =>
            await PassiveMediaAssistantRelease.TryStopAsync(() => scope?.Invoke() != false,
                _ => Task.CompletedTask, finalFence =>
                {
                    if (demand)
                        writer = rig.Coordinator.AcquireAsync("runtime-action:foreground-at-handle", request.Token).AsTask();
                    if (!finalFence()) return false;
                    stops++;
                    return true;
                }, ct, ct);
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            (await rig.WaitForDelayAsync(0)).SetResult();
            await rig.Service.WhenIdleForTests().WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, rig.FreeCalls);
            Assert.Equal(1, rig.AssistantCalls);
            Assert.Equal(expectedStops, stops);
            Assert.True(rig.Service.Snapshot().CachedModelsReleased);
            Assert.Equal(!demand, rig.Service.Snapshot().AssistantUnloaded);
            if (demand) using (await writer!.WaitAsync(TimeSpan.FromSeconds(4))) { }
        }
        finally { request.Cancel(); rig.Service.CancelPending(); }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_new_writer_during_the_probe_retry_delay_cannot_revalidate_the_previous_idle_cycle(
        bool demand, int expectedRetries)
    {
        var rig = new Rig();
        int retries = 0;
        rig.AssistantAttempt = () => MediaIdleReleaseService.AssistantReleaseAttempt.BusyBeforeProbe(_ =>
        {
            retries++;
            return Task.FromResult(new MediaIdleReleaseService.AssistantReleaseAttempt(true));
        });
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            (await rig.WaitForDelayAsync(0)).SetResult();
            var retryDelay = await rig.WaitForDelayAsync(1);
            // This writer is not another tracked media job. The previous timer
            // remains present, but its original assistant admission is retired.
            if (demand) using (await rig.Coordinator.AcquireAsync("runtime-action:foreground-during-retry", default)) { }
            retryDelay.SetResult();
            await rig.Service.WhenIdleForTests().WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(1, rig.FreeCalls);
            Assert.Equal(1, rig.AssistantCalls);
            Assert.Equal(expectedRetries, retries);
            Assert.True(rig.Service.Snapshot().CachedModelsReleased);
        }
        finally { rig.Service.CancelPending(); }
    }

    private sealed record ProcessObservation(int Pid, long StartUtcTicks);

    [Theory]
    [InlineData(-1, 5, true, false)]
    [InlineData(0, 5, true, false)]
    [InlineData(1, 1, true, true)]
    [InlineData(1, 5, true, true)]
    [InlineData(1, 5, false, false)]
    [InlineData(6, 5, true, false)]
    [InlineData(1, -1, true, false)]
    public void Unreadable_prior_identity_requires_new_owned_process_within_exact_utc_window(
        int start, int observed, bool owned, bool expected)
    {
        var dispatch = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var after = new ProcessObservation(42, dispatch.AddTicks(start).Ticks);
        Assert.Equal(expected, MediaIdleReleaseService.HasNewOwnedRuntime<ProcessObservation>(
            null, after, p => (p.Pid, p.StartUtcTicks), _ => owned, dispatch, () => dispatch.AddTicks(observed)));
        Assert.False(MediaIdleReleaseService.HasNewOwnedRuntime<ProcessObservation>(
            null, after, p => (p.Pid, p.StartUtcTicks), _ => owned, DateTime.SpecifyKind(dispatch, DateTimeKind.Unspecified),
            () => dispatch.AddTicks(observed)));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public async Task Prior_idle_release_cannot_touch_a_proven_replacement_but_no_op_does_not_retire(
        bool explicitStart, bool identityChanged, bool ownsReplacement)
    {
        var rig = new Rig();
        long ended = 0;
        MediaExecutionCoordinator.IdleReleaseAdmission? beforeObserver = null;
        rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
        rig.Coordinator.MediaLeaseChanged += (name, acquired, transition) =>
        {
            if (name == "media:image" && !acquired) ended = transition;
            if (name == MediaIdleReleaseService.OwnedMediaRuntimeReplaced)
                beforeObserver = rig.Coordinator.TryAcquireIdleRelease(ended).Outcome;
        };
        rig.Coordinator.MediaLeaseChanged += rig.Service.OnLeaseChanged;
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        TaskCompletionSource fire = await rig.WaitForDelayAsync(0);
        long previous = ended;
        string owner = explicitStart ? MediaIdleReleaseService.ExplicitMediaStartWriter :
            MediaIdleReleaseService.MediaRoleTransitionPrefix + "image";
        await using (var writer = await rig.Coordinator.AcquireAsync(owner, default))
        {
            Action? replacement = rig.Coordinator.ObserveOwnedMediaReplacement(writer);
            Assert.NotNull(replacement);
            Assert.Equal(MediaExecutionCoordinator.IdleReleaseAdmission.Busy,
                rig.Coordinator.TryAcquireIdleRelease(previous).Outcome);
            if (MediaIdleReleaseService.HasNewOwnedRuntime("old", identityChanged ? "new" : "old",
                identity => (identity == "old" ? 1 : 2, 10), _ => ownsReplacement, default, () => default))
                replacement!();
        }

        fire.TrySetResult();
        await rig.Service.WhenIdleForTests();
        if (identityChanged && ownsReplacement)
        {
            Assert.Equal(MediaExecutionCoordinator.IdleReleaseAdmission.Superseded, beforeObserver);
            Assert.Equal(0, rig.FreeCalls);
            Assert.Equal(0, rig.AssistantCalls);
            Assert.Equal("not-released", rig.Service.Snapshot().State);
            Assert.Equal("runtime-replaced", rig.Service.Snapshot().NotAttemptedReason);
            Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        }
        else
        {
            Assert.Null(beforeObserver);
            Assert.Equal(1, rig.FreeCalls);
            Assert.Equal(1, rig.AssistantCalls);
        }
    }

    [Fact]
    public async Task Exact_explicit_completion_overrides_invalidation_and_newer_jobs_ignore_late_replacement()
    {
        var rig = new Rig();
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        TaskCompletionSource oldDelay = await rig.WaitForDelayAsync(0);
        Action stale;
        await using (var writer = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
        {
            stale = rig.Coordinator.ObserveOwnedMediaReplacement(writer)!;
            stale();
            rig.Coordinator.MarkExplicitMediaStartCompleted(writer, () => true, default);
        }
        TaskCompletionSource renewed = await rig.WaitForDelayAsync(1);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        oldDelay.TrySetResult();
        renewed.TrySetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);

        await using (await rig.Coordinator.AcquireAsync("media:image", default))
            stale();
        TaskCompletionSource newer = await rig.WaitForDelayAsync(2);
        newer.TrySetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(2, rig.FreeCalls);
    }

    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    public void Only_the_still_current_owned_listener_can_acknowledge_cache_release(
        bool success, bool currentBefore, bool ownsPort, bool currentAfter, bool expected)
    {
        int currentReads = 0;
        Assert.Equal(expected, MediaIdleReleaseService.ConfirmCacheRequest(
            success, () => ++currentReads == 1 ? currentBefore : currentAfter,
            () => ownsPort, default, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Expiry_during_listener_validation_is_unconfirmed_or_propagates_owner_cancellation(bool ownerCancels)
    {
        using var cts = new CancellationTokenSource();
        bool Validate() => MediaIdleReleaseService.ConfirmCacheRequest(true, () => true,
            () => { cts.Cancel(); return true; }, ownerCancels ? cts.Token : default, cts.Token);
        if (ownerCancels) Assert.ThrowsAny<OperationCanceledException>(() => { Validate(); });
        else Assert.False(Validate());
    }

    [Fact]
    public async Task Observation_does_not_splice_cycles_even_when_the_clock_is_unchanged()
    {
        var rig = new Rig(() => DateTime.UnixEpoch) { AssistantResult = true };
        var initial = rig.Service.Snapshot();
        Assert.NotEqual(Guid.Empty, initial.ObservationScope);
        Assert.NotEqual(initial.ObservationScope, new Rig().Service.Snapshot().ObservationScope);
        Assert.Null(initial.Cycle);

        var first = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        var busy = rig.Service.Snapshot();
        Assert.True(busy.Cycle > 0);
        first.Dispose();
        Assert.Equal(busy.Cycle, rig.Service.Snapshot().Cycle);

        await rig.WaitForDelayAsync(0);
        using var second = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        var next = rig.Service.Snapshot();
        Assert.Equal(initial.ObservationScope, next.ObservationScope);
        Assert.True(next.Cycle > busy.Cycle);
        second.Dispose();
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        var released = rig.Service.Snapshot();
        Assert.Equal("released", released.State);
        Assert.Equal(next.Cycle, released.Cycle);
        Assert.Equal(next.ObservationScope, released.ObservationScope);
    }

    [Theory]
    [InlineData("confirmed", "released", true)]
    [InlineData("unconfirmed", "partially-released", false)]
    [InlineData("cache-refused", "partially-released", true)]
    [InlineData("gaming-retired", "skipped", false)]
    public async Task Exact_exit_receipt_is_published_only_for_a_current_confirmed_root_exit(
        string scenario, string state, bool expectExit)
    {
        bool retired = false;
        var root = new MediaIdleReleaseService.AssistantRootIdentity(431, DateTime.UnixEpoch.Ticks);
        var rig = new Rig(captureEpoch: () => () => retired)
        {
            FreeResult = () => scenario != "cache-refused",
            AssistantAttempt = () => new(scenario != "unconfirmed", Exited: root)
        };
        var lease = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        var busy = rig.Service.ObserveAssistant(() => root);
        Assert.Equal(root, busy.ObservedAssistant);
        Assert.Equal(1, busy.AssistantObservationVersion);
        Assert.Null(rig.Service.Snapshot().ObservedAssistant);
        Assert.Null(rig.Service.Snapshot().AssistantObservationVersion);
        lease.Dispose();
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        if (scenario == "gaming-retired") retired = true;
        var terminal = rig.Service.ObserveAssistant(() => throw new InvalidOperationException("never probe a terminal receipt"));
        Assert.Equal(state, terminal.State);
        Assert.Equal(expectExit ? root : null, terminal.ExitedAssistant);
        Assert.Null(terminal.ObservedAssistant);
    }

    [Fact]
    public async Task A_new_cycle_during_assistant_query_cannot_inherit_the_old_live_observation()
    {
        var root = new MediaIdleReleaseService.AssistantRootIdentity(431, DateTime.UnixEpoch.Ticks);
        var rig = new Rig();
        var lease = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        Assert.Null(rig.Service.ObserveAssistant(() => throw new IOException("inert liveness refusal")).ObservedAssistant);
        var observation = rig.Service.ObserveAssistant(() =>
        {
            rig.Service.OnLeaseChanged("media:image", acquired: true, transition: 100);
            return root;
        });
        Assert.Equal(100, observation.Cycle);
        Assert.Null(observation.ObservedAssistant);
        lease.Dispose();
    }

    [Theory]
    [InlineData("media:image", "media:image", true)]
    [InlineData("media:video", "media:video", false)]
    [InlineData("music-generate", "music-generate", false)]
    [InlineData("media:image", "media:video", null)]
    public async Task Image_evidence_requires_a_matched_exact_image_owner(string started, string ended, bool? isImage)
    {
        var rig = new Rig { AssistantResult = true };
        Assert.Null(rig.Service.Snapshot().ImageCycle);
        rig.Service.OnLeaseChanged(started, acquired: true, transition: 1);
        Assert.Equal(started == "media:image", rig.Service.Snapshot().ImageCycle);
        rig.Service.OnLeaseChanged(ended, acquired: false, transition: 2);
        Assert.Equal(isImage, rig.Service.Snapshot().ImageCycle);
        if (isImage is null) Assert.Null(rig.Service.Snapshot().Cycle);
        rig.Service.CancelPending();
        await rig.Service.WhenIdleForTests();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Faulty_observer_cannot_suppress_an_idle_transition_or_later_observers(bool throwOnAcquire)
    {
        var rig = new Rig { AssistantResult = true };
        var transitions = new List<(string Owner, bool Acquired, long Sequence)>();
        rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
        rig.Coordinator.MediaLeaseChanged += (_, acquired, _) =>
        {
            if (acquired == throwOnAcquire) throw new InvalidOperationException("Failed observation.");
        };
        rig.Coordinator.MediaLeaseChanged += rig.Service.OnLeaseChanged;
        rig.Coordinator.MediaLeaseChanged += (owner, acquired, sequence) => transitions.Add((owner, acquired, sequence));

        using var lease = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        var busy = rig.Service.Snapshot();
        lease.Dispose();
        try
        {
            Assert.Equal("busy", busy.State);
            Assert.Equal("armed", rig.Service.Snapshot().State);
            Assert.Collection(transitions,
                start => Assert.Equal(("media:image", true, busy.Cycle!.Value), start),
                end => Assert.Equal(("media:image", false, busy.Cycle!.Value + 1), end));
            (await rig.WaitForDelayAsync(0)).SetResult();
            await rig.Service.WhenIdleForTests();
            var released = rig.Service.Snapshot();
            Assert.Equal("released", released.State);
            Assert.Equal(busy.Cycle, released.Cycle);
            Assert.True(released.ImageCycle);
        }
        finally
        {
            rig.Service.CancelPending();
            await rig.Service.WhenIdleForTests();
        }
    }

    [Fact]
    public async Task Exact_image_evidence_flows_to_the_terminal_receipt()
    {
        var rig = new Rig { AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        Assert.True(rig.Service.Snapshot().ImageCycle);
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal("released", rig.Service.Snapshot().State);
        Assert.True(rig.Service.Snapshot().ImageCycle);
    }

    [Fact]
    public void The_initial_owner_observation_serializes_the_scope_and_nullable_cycle()
    {
        var status = new Rig().Service.Snapshot();
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        };
        using var document = System.Text.Json.JsonSerializer.SerializeToDocument(status, options);
        Assert.Equal(status.ObservationScope, document.RootElement.GetProperty("observationScope").GetGuid());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, document.RootElement.GetProperty("cycle").ValueKind);
    }

    [Fact]
    public async Task A_missing_start_callback_cannot_borrow_the_previous_cycle()
    {
        var rig = new Rig();
        rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
        // A dropped end and then a dropped start may still permit normal maintenance
        // admission. Neither should certify that the old busy status is its origin.
        rig.Service.OnLeaseChanged("media:image", true, 1);
        rig.Service.OnLeaseChanged("media:video", false, 4);
        rig.Service.OnLeaseChanged("media:video", true, 3);

        Assert.Equal("armed", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().Cycle);
        rig.Service.CancelPending();
        await rig.Service.WhenIdleForTests();
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("missing-at-drain", false)]
    [InlineData("same-process-fields-replaced-reference", false)]
    [InlineData("replacement-before-release-observer", false)]
    [InlineData("lifecycle-changed-with-same-reference", false)]
    [InlineData("port-changed-with-same-reference", false)]
    [InlineData("changed-during-comfy-release", false)]
    public async Task The_ten_minute_cooldown_can_retire_only_the_helper_captured_for_the_exact_writer_drain(
        string scenario, bool eligible)
    {
        ProcessObservation? launch = scenario == "missing-at-drain" ? null : new(42, 17);
        long lifecycle = 10;
        int port = 1234;
        var rig = new Rig(captureDrain: () => MediaIdleReleaseService.CaptureManagedAssistantDrain(
            () => launch, () => lifecycle, () => port));
        rig.ReleaseAssistantAsync = (_, scope) => Task.FromResult<bool?>(scope?.Invoke() == true);
        if (scenario == "replacement-before-release-observer")
        {
            rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
            rig.Coordinator.MediaLeaseChanged += (owner, acquired, _) =>
            {
                if (owner == "media:image" && !acquired) launch = new(42, 17);
            };
            rig.Coordinator.MediaLeaseChanged += rig.Service.OnLeaseChanged;
        }
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        var cooldown = await rig.WaitForDelayAsync(0);
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, Assert.Single(rig.Durations));
        switch (scenario)
        {
            case "missing-at-drain":
            case "same-process-fields-replaced-reference": launch = new(42, 17); break;
            case "lifecycle-changed-with-same-reference": lifecycle += 2; break;
            case "port-changed-with-same-reference": port++; break;
            case "changed-during-comfy-release": rig.FreeResult = () => { launch = new(42, 17); return true; }; break;
        }
        if (scenario != "changed-during-comfy-release")
        {
            var observation = rig.Service.ObserveAssistant(() => new(42, 17));
            Assert.Equal(eligible, observation.ObservedAssistant is not null);
        }
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        cooldown.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(eligible ? 1 : 0, rig.AssistantCalls);
        var terminal = rig.Service.Snapshot();
        Assert.True(terminal.CachedModelsReleased);
        if (eligible) Assert.True(terminal.AssistantUnloaded);
        else
        {
            Assert.Null(terminal.AssistantUnloaded);
            Assert.Contains("No assistant from the exact completed media job", terminal.Message);
            Assert.Null(terminal.ExitedAssistant);
        }
    }

    [Fact]
    public async Task A_new_helper_during_slot_deferral_never_inherits_a_retry_or_repeats_comfy_cleanup()
    {
        var launch = new ProcessObservation(42, 17);
        var rig = new Rig(captureDrain: () => MediaIdleReleaseService.CaptureManagedAssistantDrain(
            () => launch, () => 1L, () => 1234));
        int retries = 0;
        rig.AssistantAttempt = () => MediaIdleReleaseService.AssistantReleaseAttempt.BusySlotsBeforeStop(_ =>
        {
            retries++;
            return Task.FromResult(new MediaIdleReleaseService.AssistantReleaseAttempt(true));
        });
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        (await rig.WaitForDelayAsync(0)).SetResult();
        var retry = await rig.WaitForDelayAsync(1);
        launch = new(42, 17);
        retry.SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(0, retries);
        Assert.Null(rig.Service.Snapshot().ExitedAssistant);
    }

    [Fact]
    public async Task The_drained_scope_is_rechecked_after_the_assistant_probe_waits_before_committing()
    {
        var launch = new ProcessObservation(42, 17);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int commits = 0;
        var rig = new Rig(captureDrain: () => MediaIdleReleaseService.CaptureManagedAssistantDrain(
            () => launch, () => 1L, () => 1234));
        rig.ReleaseAssistantAsync = async (ct, scope) =>
        {
            var outcome = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(
                () => scope?.Invoke() == true,
                async probeToken =>
                {
                    entered.TrySetResult();
                    await finishProbe.Task.WaitAsync(probeToken);
                    return PassiveMediaAssistantRelease.Observation.Idle;
                },
                canCommit =>
                {
                    if (!canCommit()) return false;
                    commits++;
                    return true;
                }, ct, ct);
            return outcome == PassiveMediaAssistantRelease.StopOutcome.Exited;
        };
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        (await rig.WaitForDelayAsync(0)).SetResult();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        launch = new(42, 17);
        finishProbe.SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(0, commits);
        Assert.False(rig.Service.Snapshot().AssistantUnloaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verified_explicit_renewal_uses_only_the_new_dedicated_helper_not_a_generic_matching_alias(bool dedicated)
    {
        var launch = new ProcessObservation(42, 17);
        long lifecycle = 10;
        bool provenance = true;
        var rig = new Rig(captureDrain: () => MediaIdleReleaseService.CaptureManagedAssistantDrain(
            () => provenance ? launch : null, () => lifecycle, () => 1234));
        rig.ReleaseAssistantAsync = (_, scope) => Task.FromResult<bool?>(scope?.Invoke() == true);
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        var previousTimer = await rig.WaitForDelayAsync(0);
        using (var owner = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
        {
            launch = new(42, 17);
            lifecycle++;
            provenance = dedicated;
            var exact = launch;
            rig.Coordinator.MarkExplicitMediaStartCompleted(owner, () => ReferenceEquals(launch, exact), default);
        }
        var renewedTimer = await rig.WaitForDelayAsync(1);
        previousTimer.TrySetResult();
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        renewedTimer.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(dedicated ? 1 : 0, rig.AssistantCalls);
        Assert.Equal(dedicated ? true : (bool?)null, rig.Service.Snapshot().AssistantUnloaded);
    }

    [Fact]
    public void The_production_manager_samples_only_managed_launch_state_and_rechecks_at_native_admission()
    {
        const string relative = "src/PaRuX.Server/LocalAiProcessManager.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int capture = source.IndexOf("internal Func<bool>? CapturePassiveAssistantDrain()", StringComparison.Ordinal);
        int observe = source.IndexOf("internal MediaIdleReleaseService.AssistantRootIdentity? ObserveOwnedMediaAssistantRoot()", StringComparison.Ordinal);
        Assert.True(capture >= 0 && observe > capture);
        Assert.Contains("CaptureManagedAssistantDrain(", source[capture..observe]);
        Assert.Contains("ReadTextLaunchBinding() is { IsOwnedMediaAssistantLaunch: true, Descriptor: not null }", source[capture..observe]);
        Assert.Contains("() => TextLifecycleVersion, () => TextPort);", source[capture..observe]);
        Assert.Equal(1, source.Split("mediaAssistantLaunch: true", StringSplitOptions.None).Length - 1);
        Assert.Contains("mediaAssistantLaunch && profileToRecord == MediaAssistantProfileLabel", source);
        Assert.DoesNotContain("GetVerifiedCurrent", source[capture..observe]);
        int attempt = source.IndexOf("internal Task<MediaIdleReleaseService.AssistantReleaseAttempt> AttemptIdleMediaAssistantReleaseAsync(", observe, StringComparison.Ordinal);
        int stop = source.IndexOf("private bool TryStopObservedAssistant", attempt, StringComparison.Ordinal);
        Assert.Contains("&& explicitScope?.Invoke() != false;", source[attempt..stop]);
        Assert.Contains("expected is { IsOwnedMediaAssistantLaunch: true }", source[attempt..stop]);
        Assert.Contains("canCommit => TryStopObservedAssistant(launch, canCommit)", source[attempt..stop]);
    }

    [Fact]
    public async Task Idle_timer_fires_after_a_job_and_frees_exactly_once()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:video", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        MediaIdleReleaseService.IdleReleaseStatus observation = rig.Service.Snapshot();
        Assert.Equal("partially-released", observation.State);
        Assert.True(observation.CachedModelsReleased);
        Assert.Contains("memory recovery is not measured", observation.Message);
        Assert.Null(observation.AssistantUnloaded); // No stop result proves neither absence nor unload.
        Assert.Contains("No media assistant stop was confirmed", observation.Message);
        Assert.DoesNotContain("was resident", observation.Message);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task A_new_job_before_expiry_resets_the_timer_without_freeing()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        TaskCompletionSource first = await rig.WaitForDelayAsync(0);

        MediaExecutionCoordinator.Lease second = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        Assert.Equal("busy", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        Assert.Null(rig.Service.Snapshot().AssistantUnloaded);
        first.TrySetResult(); // the superseded timer must not free even if its delay had completed
        await rig.Service.WhenIdleForTests();
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);

        second.Dispose();
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
    }

    [Fact]
    public async Task Exact_explicit_start_replaces_an_older_idle_window_without_image_acceptance()
    {
        var rig = new Rig { AssistantResult = true };
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            Task firstCycle = rig.Service.WhenIdleForTests();
            TaskCompletionSource early = await rig.WaitForDelayAsync(0);
            Func<bool> stillOwned = () => true;
            using (var start = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
            {
                rig.Coordinator.MarkExplicitMediaStartCompleted(start, stillOwned, default);
            }

            var fresh = rig.Service.Snapshot();
            Assert.Equal("armed", fresh.State);
            Assert.Null(fresh.Cycle);
            Assert.Null(fresh.ImageCycle);
            early.TrySetResult();
            await firstCycle;
            Assert.Equal(0, rig.FreeCalls);
            Assert.Equal(0, rig.AssistantCalls);

            TaskCompletionSource fullDelay = await rig.WaitForDelayAsync(1);
            Assert.Equal(MediaIdleReleaseService.IdleExpiry, rig.Durations[1]);
            fullDelay.SetResult();
            await rig.Service.WhenIdleForTests();
            Assert.Equal("released", rig.Service.Snapshot().State);
            Assert.Same(stillOwned, rig.FreeScope);
            Assert.True(rig.AssistantScopeAtProbe);
            Assert.Equal(1, rig.FreeCalls);
            Assert.Equal(1, rig.AssistantCalls);
        }
        finally { rig.Service.CancelPending(); }
    }

    [Fact]
    public async Task New_generation_supersedes_the_explicit_window_and_restores_ordinary_ownership()
    {
        var rig = new Rig { AssistantResult = true };
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            await rig.WaitForDelayAsync(0);
            using (var start = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
                rig.Coordinator.MarkExplicitMediaStartCompleted(start, () => true, default);
            Assert.Null(rig.Service.Snapshot().Cycle);
            Task adopted = rig.Service.WhenIdleForTests();
            TaskCompletionSource earlier = await rig.WaitForDelayAsync(1);

            (await rig.Coordinator.AcquireAsync("media:video", default)).Dispose();
            TaskCompletionSource latest = await rig.WaitForDelayAsync(2);
            earlier.TrySetResult();
            await adopted;
            Assert.Equal(0, rig.FreeCalls);
            Assert.Equal(0, rig.AssistantCalls);
            latest.SetResult();
            await rig.Service.WhenIdleForTests();
            Assert.Equal("released", rig.Service.Snapshot().State);
            Assert.False(rig.Service.Snapshot().ImageCycle);
            Assert.Null(rig.FreeScope);
            Assert.True(rig.AssistantScopeAtProbe);
        }
        finally { rig.Service.CancelPending(); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Canceled_or_foreign_or_unmarked_start_never_resets_the_existing_media_window(bool foreign, bool canceled)
    {
        var rig = new Rig { AssistantResult = true };
        using var request = new CancellationTokenSource();
        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        var original = rig.Service.Snapshot();
        var delay = await rig.WaitForDelayAsync(0);
        string owner = foreign ? "maintenance:unrelated" : MediaIdleReleaseService.ExplicitMediaStartWriter;
        using (var start = await rig.Coordinator.AcquireAsync(owner, default))
        {
            if (canceled) request.Cancel();
            if (foreign || canceled)
                rig.Coordinator.MarkExplicitMediaStartCompleted(start, () => true, request.Token);
        }

        Assert.Equal(original, rig.Service.Snapshot());
        delay.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal("released", rig.Service.Snapshot().State);
        Assert.Equal(original.Cycle, rig.Service.Snapshot().Cycle);
        Assert.Null(rig.FreeScope);
        Assert.Single(rig.Durations);
    }

    [Fact]
    public async Task Explicit_start_without_a_pending_generation_timer_does_not_create_new_stop_authority()
    {
        var rig = new Rig();
        using (var start = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
            rig.Coordinator.MarkExplicitMediaStartCompleted(start, () => true, default);
        Assert.Equal("idle", rig.Service.Snapshot().State);
        Assert.True(rig.Service.WhenIdleForTests().IsCompleted);
        Assert.Empty(rig.Durations);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
    }

    [Fact]
    public async Task Quiescent_explicit_start_has_its_own_transition_even_if_the_wall_clock_repeats()
    {
        var rig = new Rig(() => DateTime.UnixEpoch);
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        const string field = "explicitIdleStartTransition";
        System.Text.Json.JsonElement Wire() => System.Text.Json.JsonSerializer.SerializeToElement(rig.Service.Snapshot(), web);
        Assert.False(Wire().TryGetProperty(field, out _));

        async Task<long> ObserveExplicitStart()
        {
            using (var start = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
                rig.Coordinator.MarkExplicitMediaStartCompleted(start, () => true, default);
            var view = rig.Service.Snapshot();
            Assert.Equal("idle", view.State);
            Assert.Equal(DateTime.UnixEpoch, view.AtUtc);
            Assert.Null(view.Cycle);
            Assert.Null(view.ImageCycle);
            Assert.Null(view.AssistantUnloaded);
            Assert.Null(view.CachedModelsReleased);
            long transition = Wire().GetProperty(field).GetInt64();
            Assert.True(transition > 0);
            return transition;
        }

        long first = await ObserveExplicitStart();
        long second = await ObserveExplicitStart();
        Assert.True(second > first);
        Assert.Empty(rig.Durations);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);

        using (var image = await rig.Coordinator.AcquireAsync("media:image", default))
            Assert.False(Wire().TryGetProperty(field, out _));
        try { Assert.False(Wire().TryGetProperty(field, out _)); }
        finally { rig.Service.CancelPending(); }
    }

    [Fact]
    public void Timestamp_without_the_exact_coordinator_proof_is_not_an_explicit_idle_baseline_receipt()
    {
        var rig = new Rig(() => DateTime.UnixEpoch);
        rig.Service.OnLeaseChanged(MediaIdleReleaseService.ExplicitMediaStartCompleted, acquired: false, transition: 100);
        var status = rig.Service.Snapshot();
        Assert.Equal("idle", status.State);
        Assert.Equal(DateTime.UnixEpoch, status.AtUtc);
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        Assert.False(System.Text.Json.JsonSerializer.SerializeToElement(status, web)
            .TryGetProperty("explicitIdleStartTransition", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retired_explicit_scope_cannot_cleanup_a_replacement(bool changedAfterCache)
    {
        var rig = new Rig { AssistantResult = true };
        bool observed = true;
        try
        {
            (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
            await rig.WaitForDelayAsync(0);
            using (var start = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default))
                rig.Coordinator.MarkExplicitMediaStartCompleted(start, () => observed, default);
            Assert.Null(rig.Service.Snapshot().Cycle);
            if (changedAfterCache) rig.FreeResult = () => { observed = false; return true; };
            else observed = false;
            (await rig.WaitForDelayAsync(1)).SetResult();
            await rig.Service.WhenIdleForTests();
            var latest = rig.Service.Snapshot();
            Assert.Equal("skipped", latest.State);
            Assert.Equal(changedAfterCache ? true : null, latest.CachedModelsReleased);
            Assert.Null(latest.AssistantUnloaded);
            Assert.Equal(changedAfterCache ? 1 : 0, rig.FreeCalls);
            Assert.Equal(0, rig.AssistantCalls);
        }
        finally { rig.Service.CancelPending(); }
    }

    [Fact]
    public void Start_proof_requires_same_media_value_same_assistant_launch_and_current_ownership()
    {
        var media = new ObservedMedia(5, 50);
        object assistant = new();
        bool current = true, mediaListener = true, assistantListener = true;
        Func<bool>? Capture() => MediaIdleReleaseService.CaptureExplicitStartOwnership(
            () => current, () => media, () => assistant, _ => mediaListener, _ => assistantListener);
        var first = Capture();
        Assert.NotNull(first);
        Assert.True(first());
        media = new ObservedMedia(5, 50); // A reread of the same process record is still exact.
        Assert.True(first());
        assistant = new object(); // A different launch object is not the observed assistant.
        Assert.False(first());
        var second = Capture();
        Assert.NotNull(second);
        mediaListener = false;
        Assert.False(second());
        Assert.Null(Capture());
        mediaListener = true;
        assistantListener = false;
        Assert.Null(Capture());
        assistantListener = true;
        media = new ObservedMedia(5, 51);
        Assert.False(second()); // Reused PID, different start.
        var third = Capture();
        Assert.NotNull(third);
        current = false; // The operation/Gaming epoch retired even if process fields match.
        Assert.False(third());
    }

    private sealed record ObservedMedia(int ProcessId, long Start);

    [Fact]
    public async Task Delayed_same_owner_release_cannot_arm_the_timer_for_a_new_running_job()
    {
        var rig = new Rig();
        rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
        var transitions = new List<(string Owner, bool Acquired, long Sequence)>();
        rig.Coordinator.MediaLeaseChanged += (owner, acquired, sequence) => transitions.Add((owner, acquired, sequence));
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        using var active = await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None);
        void Deliver(int index)
        {
            var evt = transitions[index];
            rig.Service.OnLeaseChanged(evt.Owner, evt.Acquired, evt.Sequence);
        }
        Deliver(2);
        Deliver(1);

        Assert.Equal("busy", rig.Service.Snapshot().State);
        Assert.True(rig.Service.WhenIdleForTests().IsCompleted);
        Assert.Equal(0, rig.FreeCalls);

        active.Dispose();
        Deliver(3);
        Deliver(2);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Theory]
    [InlineData(true, true, "released")]
    [InlineData(true, false, "partially-released")]
    [InlineData(true, null, "partially-released")]
    [InlineData(false, true, "partially-released")]
    [InlineData(false, false, "not-released")]
    [InlineData(false, null, "not-released")]
    public async Task One_music_idle_timer_reports_both_outcomes(bool cache, bool? assistant, string state)
    {
        var rig = new Rig { FreeResult = () => cache, AssistantResult = assistant };
        (await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.MusicJobOwner, CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(state, rig.Service.Snapshot().State);
        Assert.Equal(cache, rig.Service.Snapshot().CachedModelsReleased);
        Assert.Equal(assistant, rig.Service.Snapshot().AssistantUnloaded);
        Assert.Contains(assistant switch
        {
            true => "verified media assistant process exited; memory recovery is not measured",
            false => "assistant could not be safely unloaded",
            null => "No media assistant stop was confirmed"
        }, rig.Service.Snapshot().Message);
    }

    [Theory]
    [InlineData("settled", 1, "released")]
    [InlineData("failed", 1, "partially-released")]
    [InlineData("gaming-epoch", 0, "skipped")]
    [InlineData("canceled", 0, "armed")]
    [InlineData("replacement", 1, "partially-released")]
    [InlineData("exhausted", MediaIdleReleaseService.BusyRetryCount, "partially-released")]
    public async Task Busy_process_gate_retries_only_the_retained_assistant_and_releases_maintenance(
        string outcome, int expectedResumes, string state)
    {
        bool retired = false;
        var rig = new Rig(captureEpoch: () => () => retired);
        int resumes = 0;
        var original = new object();
        object current = original;
        Task<MediaIdleReleaseService.AssistantReleaseAttempt> Resume(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            resumes++;
            Assert.Equal("media-idle:release", rig.Coordinator.Snapshot().ActiveOwner);
            return Task.FromResult(outcome == "exhausted"
                ? MediaIdleReleaseService.AssistantReleaseAttempt.BusyBeforeProbe(Resume)
                : new MediaIdleReleaseService.AssistantReleaseAttempt(
                    ReferenceEquals(original, current) ? outcome == "settled" : null));
        }
        rig.AssistantAttempt = () => MediaIdleReleaseService.AssistantReleaseAttempt.BusyBeforeProbe(Resume);
        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        (await rig.WaitForDelayAsync(0)).SetResult();
        for (int i = 1; i <= (outcome == "exhausted" ? MediaIdleReleaseService.BusyRetryCount : 1); i++)
        {
            var delayed = await rig.WaitForDelayAsync(i);
            // A foreground reader can enter between attempts. No queued maintenance.
            using (var reader = await rig.Coordinator.AcquireTextAsync("foreground", default)) { }
            if (outcome == "gaming-epoch") retired = true;
            if (outcome == "replacement") current = new object();
            if (outcome == "canceled") rig.Service.CancelPending();
            delayed.SetResult();
        }
        await rig.Service.WhenIdleForTests();
        Assert.Equal(expectedResumes, resumes);
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal(state, rig.Service.Snapshot().State);
    }

    [Theory]
    [InlineData("drained", 1, 1, "released")]
    [InlineData("unavailable", 1, 0, "partially-released")]
    [InlineData("stop-failed", 1, 1, "partially-released")]
    [InlineData("replacement", 0, 0, "partially-released")]
    [InlineData("gaming", 0, 0, "skipped")]
    [InlineData("cancelled", 0, 0, "armed")]
    [InlineData("exhausted", MediaIdleReleaseService.BusyRetryCount, 0, "partially-released")]
    public async Task Positive_busy_slots_defer_only_the_same_assistant_with_one_cache_release(
        string outcome, int resumedProbes, int expectedStops, string state)
    {
        bool retired = false, current = true;
        int probes = 0, stops = 0;
        var rig = new Rig(captureEpoch: () => () => retired);
        async Task<MediaIdleReleaseService.AssistantReleaseAttempt> Resume(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!current) return new(null);
            Assert.Equal("media-idle:release", rig.Coordinator.Snapshot().ActiveOwner);
            probes++;
            var observe = outcome switch
            {
                "exhausted" => PassiveMediaAssistantRelease.Observation.Busy,
                "unavailable" => PassiveMediaAssistantRelease.Observation.Unavailable,
                _ => PassiveMediaAssistantRelease.Observation.Idle
            };
            var result = await PassiveMediaAssistantRelease.ObserveAndTryStopAsync(
                () => current,
                _ => Task.FromResult(observe),
                fence => { Assert.True(fence()); stops++; return outcome == "drained"; },
                token, default);
            return result == PassiveMediaAssistantRelease.StopOutcome.DeferredBusy
                ? MediaIdleReleaseService.AssistantReleaseAttempt.BusySlotsBeforeStop(Resume)
                : new(result == PassiveMediaAssistantRelease.StopOutcome.Exited);
        }
        rig.AssistantAttempt = () => MediaIdleReleaseService.AssistantReleaseAttempt.BusySlotsBeforeStop(Resume);
        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        (await rig.WaitForDelayAsync(0)).SetResult();
        for (int i = 1; i <= (outcome == "exhausted" ? MediaIdleReleaseService.BusyRetryCount : 1); i++)
        {
            var delay = await rig.WaitForDelayAsync(i);
            using (var reader = await rig.Coordinator.AcquireTextAsync("foreground", default)) { }
            if (outcome == "replacement") current = false;
            if (outcome == "gaming") retired = true;
            if (outcome == "cancelled") rig.Service.CancelPending();
            delay.SetResult();
        }
        await rig.Service.WhenIdleForTests();
        Assert.Equal((resumedProbes, expectedStops, 1, 1, state),
            (probes, stops, rig.FreeCalls, rig.AssistantCalls, rig.Service.Snapshot().State));
        if (outcome == "exhausted")
            Assert.Contains("still reported occupied text slots", rig.Service.Snapshot().Message);
    }

    [Fact]
    public async Task Busy_idle_release_does_not_queue_a_writer_or_delay_new_text()
    {
        var rig = new Rig { AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        using var first = await rig.Coordinator.AcquireTextAsync("chat:first", CancellationToken.None);
        (await rig.WaitForDelayAsync(0)).SetResult();
        var retry = await rig.WaitForDelayAsync(1);

        Assert.Equal(MediaIdleReleaseService.IdleExpiry, rig.Durations[0]);
        Assert.Equal(MediaIdleReleaseService.BusyRetryDelay, rig.Durations[1]);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        Assert.Equal(0, rig.Coordinator.Snapshot().Waiting);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var second = await rig.Coordinator.AcquireTextAsync("chat:second", timeout.Token);
        first.Dispose();
        second.Dispose();
        retry.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Equal("released", rig.Service.Snapshot().State);
    }

    [Fact]
    public async Task Persistently_busy_idle_release_stops_without_a_release_result()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        using var reader = await rig.Coordinator.AcquireTextAsync("chat", CancellationToken.None);
        DateTime? armedAt = rig.Service.Snapshot().AtUtc;

        for (int i = 0; i <= MediaIdleReleaseService.BusyRetryCount; i++)
        {
            var delay = await rig.WaitForDelayAsync(i);
            Assert.Equal(armedAt, rig.Service.Snapshot().AtUtc);
            delay.SetResult();
        }

        await rig.Service.WhenIdleForTests();
        Assert.Equal(MediaIdleReleaseService.BusyRetryCount + 1, rig.Delays.Count);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("not-released", status.State);
        Assert.Equal("gpu-busy", rig.Service.Snapshot().NotAttemptedReason);
        Assert.Null(status.CachedModelsReleased);
        Assert.Null(status.AssistantUnloaded);
    }

    [Theory]
    [InlineData("initial", 0, null)]
    [InlineData("admission-retry", 0, null)]
    [InlineData("assistant-retry", 1, true)]
    public async Task Gaming_epoch_cancels_the_exact_wait_without_elapsed_time_or_repeating_cleanup(
        string phase, int expectedFree, bool? cache)
    {
        using var oldEpoch = new CancellationTokenSource();
        using var desktopEpoch = new CancellationTokenSource();
        CancellationToken epoch = oldEpoch.Token;
        var rig = new Rig(captureGamingCancellation: () => epoch) { AssistantResult = true };
        int retries = 0;
        if (phase == "assistant-retry")
            rig.AssistantAttempt = () => MediaIdleReleaseService.AssistantReleaseAttempt.BusySlotsBeforeStop(_ =>
            {
                retries++;
                return Task.FromResult(new MediaIdleReleaseService.AssistantReleaseAttempt(true));
            });
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        long? cycle = rig.Service.Snapshot().Cycle;
        Task retired = rig.Service.WhenIdleForTests();
        using var reader = phase == "admission-retry"
            ? await rig.Coordinator.AcquireTextAsync("chat", default) : null;
        var originalDelay = await rig.WaitForDelayAsync(0);
        if (phase != "initial") originalDelay.SetResult();
        var interrupted = await rig.WaitForDelayAsync(phase == "initial" ? 0 : 1);

        rig.Gaming = true;
        oldEpoch.Cancel();
        epoch = desktopEpoch.Token;
        rig.Gaming = false;
        Assert.Equal("skipped", rig.Service.Snapshot().State);
        await retired.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(interrupted.Task.IsCompleted);
        var status = rig.Service.Snapshot();
        Assert.Equal("skipped", status.State);
        Assert.Equal(cycle, status.Cycle);
        Assert.Equal(cache, status.CachedModelsReleased);
        Assert.Null(status.AssistantUnloaded);
        Assert.Equal(expectedFree, rig.FreeCalls);
        Assert.Equal(expectedFree, rig.AssistantCalls);
        Assert.Equal(0, retries);
    }

    [Fact]
    public async Task An_old_gaming_cancellation_continuation_cannot_retire_a_new_media_timer()
    {
        using var firstEpoch = new CancellationTokenSource();
        using var desktopEpoch = new CancellationTokenSource();
        CancellationToken epoch = firstEpoch.Token;
        var observedCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreContinuation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task HoldCancellation(Task delay, CancellationToken token)
        {
            try { await delay.WaitAsync(token); }
            catch (OperationCanceledException)
            {
                observedCancellation.TrySetResult();
                await restoreContinuation.Task;
                throw;
            }
        }
        var rig = new Rig(captureGamingCancellation: () => epoch, waitDelay: HoldCancellation) { AssistantResult = true };
        await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
        var retired = rig.Service.WhenIdleForTests();
        var oldDelay = await rig.WaitForDelayAsync(0);
        firstEpoch.Cancel();
        epoch = desktopEpoch.Token;
        try
        {
            await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("skipped", rig.Service.Snapshot().State);
            await using (await rig.Coordinator.AcquireAsync("media:image", default)) { }
            var successor = rig.Service.Snapshot();
            var successorDelay = await rig.WaitForDelayAsync(1);
            restoreContinuation.TrySetResult();
            await retired.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(successor, rig.Service.Snapshot());
            Assert.Equal("armed", successor.State);
            Assert.False(oldDelay.Task.IsCompleted);
            Assert.Equal(0, rig.FreeCalls);
            Assert.Equal(0, rig.AssistantCalls);
            successorDelay.SetResult();
            await rig.Service.WhenIdleForTests().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("released", rig.Service.Snapshot().State);
            Assert.Equal(successor.Cycle, rig.Service.Snapshot().Cycle);
            Assert.Equal(1, rig.FreeCalls);
            Assert.Equal(1, rig.AssistantCalls);
        }
        finally { restoreContinuation.TrySetResult(); }
    }

    [Fact]
    public async Task Gaming_during_the_busy_retry_does_not_attempt_either_release()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        using var reader = await rig.Coordinator.AcquireTextAsync("chat", CancellationToken.None);
        (await rig.WaitForDelayAsync(0)).SetResult();
        var retry = await rig.WaitForDelayAsync(1);

        rig.Gaming = true;
        reader.Dispose();
        retry.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.Equal("skipped", rig.Service.Snapshot().State);
    }

    [Fact]
    public async Task New_completed_work_invalidates_old_expiry_even_before_observers_receive_it()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        var oldExpiry = await rig.WaitForDelayAsync(0);
        rig.Coordinator.MediaLeaseChanged -= rig.Service.OnLeaseChanged;
        var transitions = new List<(string Owner, bool Acquired, long Sequence)>();
        rig.Coordinator.MediaLeaseChanged += (owner, acquired, sequence) => transitions.Add((owner, acquired, sequence));
        (await rig.Coordinator.AcquireAsync("media:video", CancellationToken.None)).Dispose();

        oldExpiry.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal("not-released", rig.Service.Snapshot().State);
        Assert.Equal("superseded", rig.Service.Snapshot().NotAttemptedReason);
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);

        foreach (var evt in transitions.ToArray())
            rig.Service.OnLeaseChanged(evt.Owner, evt.Acquired, evt.Sequence);
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Fact]
    public async Task Quarantined_writer_refuses_release_without_retry_or_evidence()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        using var writer = await rig.Coordinator.AcquireAsync("runtime:quarantined", CancellationToken.None);
        rig.Coordinator.QuarantineMediaWriter(writer);
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Single(rig.Delays);
        Assert.Equal("not-released", rig.Service.Snapshot().State);
        Assert.Equal("worker-quarantined", rig.Service.Snapshot().NotAttemptedReason);
        Assert.Null(rig.Service.Snapshot().AssistantUnloaded);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.True(rig.Coordinator.RecoverQuarantinedMediaWriter(writer));
    }

    [Fact]
    public async Task Gaming_mode_skips_the_release()
    {
        var rig = new Rig { Gaming = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.Equal("skipped", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().CachedModelsReleased);
        Assert.Null(rig.Service.Snapshot().AssistantUnloaded);
    }

    [Fact]
    public async Task A_refused_free_is_reported_as_not_released_and_not_retried()
    {
        var rig = new Rig { FreeResult = () => false };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        await Task.Delay(50);

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal("not-released", rig.Service.Snapshot().State);
        Assert.Null(rig.Service.Snapshot().NotAttemptedReason);
        Assert.Single(rig.Delays);
    }

    [Fact]
    public async Task A_free_that_throws_is_reported_as_failed_once()
    {
        var rig = new Rig { FreeResult = () => throw new InvalidOperationException("boom") };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal("failed", rig.Service.Snapshot().State);
        Assert.Contains(nameof(InvalidOperationException), rig.Service.Snapshot().Message);
    }

    [Fact]
    public async Task A_cache_failure_does_not_prevent_releasing_the_dedicated_assistant()
    {
        var rig = new Rig { FreeResult = () => throw new InvalidOperationException(), AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("partially-released", status.State);
        Assert.False(status.CachedModelsReleased);
        Assert.True(status.AssistantUnloaded);
    }

    [Fact]
    public async Task A_failed_assistant_release_keeps_the_confirmed_cache_result_visible()
    {
        var rig = new Rig { ReleaseAssistant = () => throw new InvalidOperationException() };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        var status = rig.Service.Snapshot();
        Assert.Equal("partially-released", status.State);
        Assert.True(status.CachedModelsReleased);
        Assert.False(status.AssistantUnloaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_local_cancellation_keeps_the_other_cleanup_result(bool cacheCancelled)
    {
        static OperationCanceledException LocalCancellation() => new(new CancellationToken(canceled: true));
        var rig = new Rig
        {
            FreeResult = () => cacheCancelled ? throw LocalCancellation() : true,
            ReleaseAssistant = () => cacheCancelled ? true : throw LocalCancellation()
        };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("partially-released", status.State);
        Assert.Equal(!cacheCancelled, status.CachedModelsReleased);
        Assert.Equal(cacheCancelled, status.AssistantUnloaded);
        Assert.Contains(nameof(OperationCanceledException), status.Message);
        Assert.Single(rig.Delays);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task Gaming_starting_during_cache_release_stops_the_idle_timer_before_the_assistant()
    {
        var rig = new Rig();
        rig.FreeResult = () => { rig.Gaming = true; return true; };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("skipped", status.State);
        Assert.True(status.CachedModelsReleased);
        Assert.Null(status.AssistantUnloaded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_gaming_epoch_retired_during_exact_assistant_observation_cannot_commit_after_reopening(
        bool explicitStart, bool retireAtFinalObservation)
    {
        bool retired = false;
        var rig = new Rig(captureEpoch: () => () => retired);
        void SimulateGamingRoundTrip()
        {
            rig.Gaming = true;
            retired = true;
            rig.Gaming = false;
        }
        var idleProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishIdleProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int stops = 0;
        rig.ReleaseAssistantAsync = async (ct, scope) =>
            await PassiveMediaAssistantRelease.TryStopAsync(
                () => !rig.Gaming && scope?.Invoke() != false,
                async cancel =>
                {
                    idleProbeStarted.SetResult();
                    await finishIdleProbe.Task.WaitAsync(cancel);
                },
                canCommit =>
                {
                    if (retireAtFinalObservation) SimulateGamingRoundTrip();
                    if (!canCommit()) return false;
                    Interlocked.Increment(ref stops);
                    return true;
                }, ct, ct);

        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        int delayIndex = 0;
        if (explicitStart)
        {
            await rig.WaitForDelayAsync(delayIndex++);
            using var lease = await rig.Coordinator.AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, default);
            rig.Coordinator.MarkExplicitMediaStartCompleted(lease, () => true, default);
        }

        try
        {
            (await rig.WaitForDelayAsync(delayIndex)).SetResult();
            await idleProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!retireAtFinalObservation) SimulateGamingRoundTrip();
            finishIdleProbe.SetResult();
            await rig.Service.WhenIdleForTests();

            Assert.Equal(0, stops);
            var status = rig.Service.Snapshot();
            Assert.Equal("skipped", status.State);
            Assert.True(status.CachedModelsReleased);
            Assert.False(status.AssistantUnloaded);
        }
        finally
        {
            finishIdleProbe.TrySetResult();
            rig.Service.CancelPending();
        }
    }

    [Fact]
    public async Task A_gaming_epoch_retired_inside_cache_peer_observation_cannot_confirm_that_acknowledgement()
    {
        bool retired = false;
        var rig = new Rig(captureEpoch: () => () => retired);
        rig.FreeResult = () => MediaIdleReleaseService.ConfirmCacheRequest(
            true, () => !rig.Gaming && rig.FreeScope?.Invoke() != false,
            () =>
            {
                rig.Gaming = true;
                retired = true;
                rig.Gaming = false;
                return true;
            },
            default, default);

        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.AssistantCalls);
        var status = rig.Service.Snapshot();
        Assert.Equal("skipped", status.State);
        Assert.False(status.CachedModelsReleased);
        Assert.Null(status.AssistantUnloaded);
    }

    [Fact]
    public async Task Gaming_active_after_positive_acknowledgements_cannot_certify_passive_release()
    {
        var rig = new Rig();
        rig.ReleaseAssistant = () => { rig.Gaming = true; return true; };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        var armed = rig.Service.Snapshot();
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        var status = rig.Service.Snapshot();
        Assert.Equal("skipped", status.State);
        Assert.True(status.CachedModelsReleased);
        Assert.True(status.AssistantUnloaded);
        Assert.Contains("do not establish passive memory recovery", status.Message);
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Contains("no unload or memory recovery has been confirmed", armed.Message);
    }

    [Theory]
    [InlineData("refused", false)]
    [InlineData("unconfirmed", false)]
    [InlineData("failed", false)]
    [InlineData("failed", true)]
    public async Task A_retired_assistant_phase_preserves_raw_observations_without_certifying_a_passive_failure(
        string outcome, bool cacheAcknowledged)
    {
        bool retired = false;
        Func<bool> current = () => retired;
        var enteredAssistant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var assistant = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig(captureEpoch: () => current) { FreeResult = () => cacheAcknowledged };
        rig.ReleaseAssistantAsync = (_, _) => { enteredAssistant.SetResult(); return assistant.Task; };

        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        var armed = rig.Service.Snapshot();
        (await rig.WaitForDelayAsync(0)).SetResult();
        await enteredAssistant.Task.WaitAsync(TimeSpan.FromSeconds(2));

        rig.Gaming = true;
        retired = true;
        rig.Gaming = false;
        current = () => false; // The new Desktop epoch does not restore the old cycle.
        if (outcome == "failed") assistant.SetException(new InvalidOperationException("fixture"));
        else assistant.SetResult(outcome == "refused" ? false : null);
        await rig.Service.WhenIdleForTests();

        var settled = rig.Service.Snapshot();
        Assert.Equal("skipped", settled.State);
        Assert.Contains("interrupted passive-release observation", settled.Message);
        Assert.Equal(cacheAcknowledged, settled.CachedModelsReleased);
        Assert.Equal(outcome == "unconfirmed" ? (bool?)null : false, settled.AssistantUnloaded);
        Assert.Equal(armed.Cycle, settled.Cycle);
        Assert.Equal(armed.ObservationScope, settled.ObservationScope);
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task A_faulting_timer_after_epoch_retirement_cannot_be_reported_as_passive_failure()
    {
        bool retired = false;
        var rig = new Rig(captureEpoch: () => () => retired);
        (await rig.Coordinator.AcquireAsync("media:image", default)).Dispose();
        TaskCompletionSource delay = await rig.WaitForDelayAsync(0);

        retired = true;
        delay.SetException(new InvalidOperationException("fixture"));
        await rig.Service.WhenIdleForTests();

        var settled = rig.Service.Snapshot();
        Assert.Equal("skipped", settled.State);
        Assert.Contains("interrupted passive-release observation", settled.Message);
        Assert.Null(settled.CachedModelsReleased);
        Assert.Null(settled.AssistantUnloaded);
        Assert.Equal(0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_gaming_epoch_change_cannot_be_hidden_by_reopening_before_observation(bool beforeRelease)
    {
        bool retired = false;
        Func<bool> capturedEpoch = () => retired;
        var rig = new Rig(captureEpoch: () => capturedEpoch) { AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        var armed = rig.Service.Snapshot();
        if (beforeRelease) RetireAndReopen();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        if (!beforeRelease)
        {
            Assert.Equal("released", rig.Service.Snapshot().State);
            RetireAndReopen();
        }
        var interrupted = rig.Service.Snapshot();
        Assert.Equal("skipped", interrupted.State);
        Assert.Equal(armed.Cycle, interrupted.Cycle);
        Assert.Equal(armed.ObservationScope, interrupted.ObservationScope);
        Assert.Equal(beforeRelease ? null : (bool?)true, interrupted.CachedModelsReleased);
        Assert.Equal(beforeRelease ? null : (bool?)true, interrupted.AssistantUnloaded);
        Assert.Equal(beforeRelease ? 0 : 1, rig.FreeCalls);
        Assert.Equal(beforeRelease ? 0 : 1, rig.AssistantCalls);

        // A later uninterrupted cycle takes its own fresh observation epoch.
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        (await rig.WaitForDelayAsync(1)).SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal("released", rig.Service.Snapshot().State);

        void RetireAndReopen()
        {
            retired = true;
            capturedEpoch = () => false;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopening_after_gaming_does_not_admit_a_new_cleanup_phase(bool duringCache)
    {
        bool retired = false;
        Func<bool> capturedEpoch = () => retired;
        var rig = new Rig(captureEpoch: () => capturedEpoch) { AssistantResult = true };
        if (duringCache)
            rig.FreeResult = () => { RetireAndReopen(); return true; };
        else
            rig.OnAcquiredMaintenance = RetireAndReopen;

        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();
        var result = rig.Service.Snapshot();

        Assert.Equal("skipped", result.State);
        Assert.Equal(duringCache ? (bool?)true : null, result.CachedModelsReleased);
        Assert.Null(result.AssistantUnloaded);
        Assert.Equal(duringCache ? 1 : 0, rig.FreeCalls);
        Assert.Equal(0, rig.AssistantCalls);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);

        void RetireAndReopen()
        {
            retired = true;
            capturedEpoch = () => false;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_a_timer_in_cache_release_does_not_start_assistant_cleanup(bool throws)
    {
        var rig = new Rig();
        rig.FreeResult = () =>
        {
            rig.Service.CancelPending();
            if (throws) throw new OperationCanceledException();
            return true;
        };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();

        (await rig.WaitForDelayAsync(0)).SetResult();
        await rig.Service.WhenIdleForTests();

        Assert.Equal(0, rig.AssistantCalls);
        Assert.Null(rig.Coordinator.Snapshot().ActiveOwner);
    }

    [Fact]
    public async Task An_image_engine_race_restarts_idle_release_without_certifying_a_single_image_cycle()
    {
        var rig = new Rig { AssistantResult = true };
        (await rig.Coordinator.AcquireAsync("media:image", CancellationToken.None)).Dispose();
        TaskCompletionSource previous = await rig.WaitForDelayAsync(0);
        await using (await rig.Coordinator.AcquireAsync("engine-race:image", CancellationToken.None))
        {
            Assert.Equal("busy", rig.Service.Snapshot().State);
            Assert.False(rig.Service.Snapshot().ImageCycle);
            previous.TrySetResult();
            Assert.Equal(0, rig.FreeCalls);
        }

        TaskCompletionSource latest = await rig.WaitForDelayAsync(1);
        Assert.Equal(MediaIdleReleaseService.IdleExpiry, rig.Durations[1]);
        Assert.Equal("armed", rig.Service.Snapshot().State);
        latest.SetResult();
        await rig.Service.WhenIdleForTests();
        Assert.Equal("released", rig.Service.Snapshot().State);
        Assert.False(rig.Service.Snapshot().ImageCycle);
        Assert.Equal(1, rig.FreeCalls);
        Assert.Equal(1, rig.AssistantCalls);
    }

    [Fact]
    public async Task The_release_lease_and_text_leases_do_not_arm_or_cancel_the_timer()
    {
        var rig = new Rig();
        (await rig.Coordinator.AcquireTextAsync("chat", CancellationToken.None)).Dispose();
        (await rig.Coordinator.AcquireAsync("media-idle:release", CancellationToken.None)).Dispose();
        Assert.Empty(rig.Delays);
        Assert.Equal("idle", rig.Service.Snapshot().State);
    }
}
