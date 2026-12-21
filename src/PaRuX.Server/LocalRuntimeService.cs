namespace PaRuX.Server;

/// <summary>
/// Owns the PaRuX-managed local AI runtime lifecycle for text and media. Alternative PaRuX text
/// engines join the same lifecycle through the process-wide LocalInferenceEngineCoordinator so
/// runtime transitions release the prior GPU resident before another PaRuX backend starts.
///
/// GPU transitions are coordinated with MediaExecutionCoordinator: shared leases are only for
/// inference against a stable resident; media, explicit model swaps and restores are exclusive GPU
/// writers. A queued writer blocks new inference but lets already-admitted responses drain first.
/// </summary>
public sealed class LocalRuntimeService
{
    public const string ManagedProviderEndpoint = "http://127.0.0.1:1234";
    public static string CurrentManagedProviderEndpoint => "http://127.0.0.1:" + LocalAiPaths.TextPort;
    private static int ManagedProviderPort => LocalAiPaths.TextPort;

    private readonly IHostEnvironment _environment;
    private readonly LocalAiProcessManager _process;
    private readonly object _gamingGate = new();
    private CancellationTokenSource _gamingCancellation = new();

    public LocalRuntimeService(
        IHostEnvironment environment,
        LocalAiProcessManager process,
        ExternalTextProviderService externalProvider)
    {
        _environment = environment;
        _process = process;

        // Child llama-server processes inherit Core's environment. Pin slots monitoring on instead
        // of relying on a llama.cpp default that changed across releases. It stays loopback-only in
        // PaRuX and is used solely to prove quiescence before an exclusive GPU residency change.
        Environment.SetEnvironmentVariable("LLAMA_ARG_ENDPOINT_SLOTS", "1");
    }

    public string ProviderEndpoint => CurrentManagedProviderEndpoint;

    /// <summary>
    /// Whether the managed endpoint is really PaRuX's own runtime rather than whatever else claimed
    /// the port. This property is a prompt-egress boundary, so Windows ownership is revalidated from
    /// the TCP owner table on every call instead of trusting LocalAiProcessManager's short health
    /// cache. A cached positive result can become unsafe if the managed child exits and another
    /// process claims/reuses the port before the TTL expires.
    ///
    /// A host serving the runtime port from inside Core's own process counts as owned, because it
    /// is: Core never binds that port in production, and the overhead benchmarks legitimately do.
    /// On non-Windows hosts the legacy process-owned check remains the compatibility path because
    /// the Windows TCP-owner API is unavailable there; the shipped Windows reference path is
    /// fail-closed and fresh.
    /// </summary>
    public bool ManagedRuntimeOwned
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return UsesExternalProvider || _process.IsManagedTextRuntimeOwned();
            if (ManagedListenerOwnership.IsOwnedByThisProcess(ManagedProviderPort)) return true;
            int? pid = LocalAiProcessManager.GetVerifiedTextLaunchProcessId();
            return pid.HasValue && ManagedListenerOwnership.IsStrictlyOwnedBy(ManagedProviderPort, pid.Value);
        }
    }

    public bool UsesExternalProvider => false;
    public bool GamingMode => !_environment.IsEnvironment("Testing") && _process.GamingActive;

    /// <summary>The Gaming Mode shutdown retry state, shared with the runtime status.</summary>
    internal GamingShutdownRetry GamingShutdown => _process.GamingShutdown;

    /// <summary>Registry of on-demand AI child groups the Gaming guard stops and reopens (see <see cref="GamingHardOffRegistry"/>).</summary>
    internal GamingHardOffRegistry HardOff => _process.HardOff;

    /// <summary>PIDs of PaRuX-owned text/media inference processes alive right now (PID-file resolved, never a name scan).</summary>
    internal IReadOnlyList<int> OwnedInferenceProcessIds()
    {
        var alive = new List<int>();
        if (_process.GetTextProcessId() is int text) alive.Add(text);
        if (_process.GetMediaProcessId() is int media) alive.Add(media);
        return alive;
    }

    /// <summary>
    /// Shared inference lease for an operation that uses the currently stable text resident without
    /// replacing it. Multiple callers may coexist; an already-queued exclusive GPU transition blocks
    /// new readers. Keep the lease until the provider response/stream has completely finished.
    /// </summary>
    public ValueTask<MediaExecutionCoordinator.Lease> AcquireTextInferenceAsync(
        string owner,
        CancellationToken cancellationToken) =>
        MediaExecutionCoordinator.Current.AcquireTextAsync(owner, cancellationToken);

    // Lock-free admission read for services that already hold their own gate.
    // Reading cancellation state does not register callbacks or touch a token handle.
    internal bool IsGamingEpochClosed => Volatile.Read(ref _gamingCancellation).IsCancellationRequested;

    // A read-only observation may outlive the epoch. Checking the captured source's flag
    // remains safe after disposal and does not take the Gaming lock or register callbacks.
    internal Func<bool> CaptureGamingEpochRetirement()
    {
        CancellationTokenSource epoch = Volatile.Read(ref _gamingCancellation);
        return () => epoch.IsCancellationRequested;
    }

    public CancellationToken GamingCancellationToken
    {
        get { lock (_gamingGate) return _gamingCancellation.Token; }
    }

    /// <summary>
    /// Runs on every Gaming transition. A game starting or exiting changes the GPU's free memory
    /// immediately, so the cached free-VRAM sample is dropped and the next tuning, admission or launch
    /// decision measures again. Replaced in tests; defaults to the process-wide telemetry cache.
    /// </summary>
    internal Action InvalidateGpuSamples { get; set; } = CachedGpuPerformanceTelemetrySnapshotProvider.InvalidateShared;

    public void SetGamingState(bool active) => _ = SetGamingStateAndCaptureEpoch(active);

    internal CancellationToken SetGamingStateAndCaptureEpoch(bool active)
    {
        CancellationToken epoch;
        lock (_gamingGate)
        {
            if (active)
            {
                if (!_gamingCancellation.IsCancellationRequested) _gamingCancellation.Cancel();
            }
            else if (_gamingCancellation.IsCancellationRequested)
            {
                _gamingCancellation.Dispose();
                _gamingCancellation = new CancellationTokenSource();
            }
            epoch = _gamingCancellation.Token;
        }
        InvalidateGpuSamples();
        return epoch;
    }

    /// <summary>
    /// The counterpart of ForceGamingShutdownAsync: removes the persisted game marker so local AI
    /// may start again. The workload orchestrator's Return to AI never did this, so after one use
    /// of Settings > Enter Gaming every AI request stayed refused, even across restarts.
    /// </summary>
    /// <returns>False when shutdown or release of the existing marker could not be confirmed.</returns>
    public async Task<bool> EndGamingAsync(CancellationToken cancellationToken)
    {
        var result = await _process.RunActionAsync("GameStop", cancellationToken).ConfigureAwait(false);
        // The marker is gone before the guard's next tick notices; a launch that follows immediately
        // must not read a free-VRAM sample taken while the game still held the card.
        InvalidateGpuSamples();
        if (!result.Success)
            System.Diagnostics.Trace.TraceWarning("Leaving Gaming Mode: " + result.Message);
        // The workflow owner schedules any detached recovery only after its
        // job registry and runtime epoch have both reopened.
        return result.Success;
    }

    /// <summary>
    /// PERF-003c. Leaving Gaming never loads a heavy model by itself: the next request reloads lazily. The one exception is the
    /// pre-existing always-on Local AI mode (ON), which asks for a resident model. Bounded by the same six-minute limit as a
    /// request-driven start, and a game that starts meanwhile stops the load inside the process manager.
    /// </summary>
    internal void ScheduleEagerRestoreAfterGaming(CancellationToken desktopEpoch)
    {
        Func<bool>? stillOwned = GamingRestorePolicy.CaptureEagerRestore(desktopEpoch,
            _process.GetMode, () => _process.GamingActive, _process.GetRememberedGamingUnload);
        if (stillOwned is null) return;
        _ = Task.Run(async () =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(desktopEpoch);
            limit.CancelAfter(EnsureReadyTimeout);
            try
            {
                if (!stillOwned()) return;
                RuntimeResult restored = await RunActionCoreAsync("Ensure", limit.Token, stillOwned).ConfigureAwait(false);
                if (!restored.Success) System.Diagnostics.Trace.TraceWarning("Reloading the model after Gaming: " + restored.Message);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Reloading the model after Gaming failed: " + ex.GetType().Name); }
        });
    }

    /// <returns>True only when every local AI runtime stopped. False means one is still holding resources, so the
    /// caller has to retry; the result is never discarded.</returns>
    public async Task<bool> ForceGamingShutdownAsync(CancellationToken cancellationToken)
    {
        // The marker is written first (it also stops the managed text/media children) so nothing can restart while
        // releasing. Every step is attempted even if another fails, and a step that did not release its resource is
        // reported as not stopped: an alternative-engine failure must not skip the marker, and reporting Gaming Mode
        // as handled while a resident still holds VRAM the game needs would be a fake success.
        var failures = new List<string>();
        try
        {
            var marker = await _process.RunActionAsync("GameStart", cancellationToken).ConfigureAwait(false);
            if (!marker.Success) failures.Add(marker.Message);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { failures.Add("local runtime stop failed: " + ex.Message); }

        try { await StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { failures.Add("alternative engine stop failed: " + ex.Message); }

        // The AI's own VRAM was just released (or an attempt was made): drop any sample that still shows it.
        InvalidateGpuSamples();
        if (failures.Count == 0) return true;
        System.Diagnostics.Trace.TraceWarning("Gaming hard-off did not release every local AI resource: " + string.Join("; ", failures));
        return false;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (coordinator != null
            && await coordinator.GetActiveAlternativeStatusAsync(cancellationToken).ConfigureAwait(false) is { Healthy: true })
            return true;

        // Only the recorded Windows managed child has this exact launch record.
        // Leave alternative engines and compatibility reporting on their existing paths.
        if (OperatingSystem.IsWindows() && LocalAiProcessManager.ReadTextLaunchBinding() is { } launch)
        {
            return await ManagedRuntimeStatusObservation.ObserveAsync(launch, ManagedProviderPort,
                LocalAiProcessManager.ReadTextLaunchBinding, static () => ManagedProviderPort,
                static (binding, port) => binding.VerifyStillCurrent(LocalAiProcessManager.ReadTextLaunchBinding)
                    && ManagedListenerOwnership.IsStrictlyOwnedBy(port, binding.Identity.ProcessId),
                _process.IsTextHealthyAsync, cancellationToken).ConfigureAwait(false);
        }
        return await _process.IsTextHealthyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static readonly TimeSpan EnsureReadyTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan MediaTextDrainTimeout = TimeSpan.FromMinutes(10);

    public async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        // A GPU writer that is already queued must not be starved by a new model load. If a writer
        // arrives while this cold load is in progress, the post-start check waits for that writer to
        // finish and then repairs/revalidates text before returning to the caller.
        while (true)
        {
            await MediaExecutionCoordinator.Current
                .WaitForMediaAvailabilityAsync(cancellationToken).ConfigureAwait(false);
            if (GamingMode) throw new InvalidOperationException("Gaming Mode is active, so local AI is unavailable.");

            // Routing may have just loaded a non-default role for this very request. Readiness
            // means that PaRuX owns a healthy resident; calling the plain "Ensure" action here
            // would replace that routed model with Standard before inference begins. In particular,
            // every coding-agent step used to alternate coding -> Standard in the same chat call.
            if (await _process.IsTextHealthyAsync(cancellationToken).ConfigureAwait(false))
            {
                MediaExecutionCoordinator.Status residentScheduling = MediaExecutionCoordinator.Current.Snapshot();
                if (residentScheduling.ActiveOwner == null && residentScheduling.Waiting == 0)
                {
                    _process.ScheduleStartupCachePrewarm();
                    return;
                }

                await MediaExecutionCoordinator.Current
                    .WaitForMediaAvailabilityAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Only a genuinely cold or unhealthy resident needs admission and a default-model
            // start. A writer transition gets priority and forces the loop to recheck afterward.
            await EnforceExecutionResourceAdmissionAsync(cancellationToken).ConfigureAwait(false);

            LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
            if (coordinator != null)
            {
                await coordinator.WaitForAlternativeEnginesIdleAsync(cancellationToken).ConfigureAwait(false);
                await coordinator.StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
            }

            Task<LocalAiProcessManager.RuntimeResult> start = _process.RunActionAsync("Ensure", cancellationToken);
            LocalAiProcessManager.RuntimeResult result;
            try
            {
                result = await start.WaitAsync(EnsureReadyTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException("The PaRuX local model did not become ready within six minutes.");
            }
            if (!result.Success) throw new InvalidOperationException(result.Message);

            MediaExecutionCoordinator.Status scheduling = MediaExecutionCoordinator.Current.Snapshot();
            if (scheduling.ActiveOwner == null && scheduling.Waiting == 0)
            {
                _process.ScheduleStartupCachePrewarm();
                return;
            }

            await MediaExecutionCoordinator.Current
                .WaitForMediaAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Restores the user's default text profile as an exclusive GPU transition. This is used by
    /// media debounce/race cleanup and temporary-model features. Merely waiting for "no media" is
    /// insufficient: a Model Compare/Group Chat or ordinary chat may be actively using another
    /// resident. The exclusive lease drains those responses and prevents new ones from entering
    /// until the default model is safely restored.
    /// </summary>
    public async Task<RuntimeResult> RestoreDefaultTextExclusivelyAsync(CancellationToken cancellationToken)
    {
        await using MediaExecutionCoordinator.Lease exclusive = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-exclusive:restore-default", cancellationToken).ConfigureAwait(false);
        if (GamingMode)
            return new RuntimeResult(false, "Gaming Mode is active, so the default text model will not be restored yet.");

        await _process.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
        LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (coordinator != null)
        {
            await coordinator.WaitForAlternativeEnginesIdleAsync(cancellationToken).ConfigureAwait(false);
            await coordinator.StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
        }

        // Also respect a loopback client that bypassed PaRuX's HTTP surfaces and talked directly to
        // llama-server. The same fail-closed slot evidence used for media takeover applies here.
        await TextInferenceQuiescence.WaitForIdleAsync(
            MediaTextDrainTimeout, cancellationToken).ConfigureAwait(false);

        LocalAiProcessManager.RuntimeResult result = await _process
            .RestoreTextProfileAsync(cancellationToken).ConfigureAwait(false);
        return new RuntimeResult(result.Success, result.Message);
    }

    /// <summary>
    /// Stops the resident text model to free GPU/RAM without changing the Local AI mode, so the next request reloads
    /// it on demand. Takes the exclusive GPU lease (waits for admitted text work to finish) and is refused during Gaming.
    /// </summary>
    public async Task<RuntimeResult> UnloadTextExclusivelyAsync(CancellationToken cancellationToken)
    {
        await using MediaExecutionCoordinator.Lease exclusive = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-exclusive:unload", cancellationToken).ConfigureAwait(false);
        if (GamingMode)
            return new RuntimeResult(false, "Gaming Mode is active.");

        await _process.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);
        LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (coordinator != null)
        {
            await coordinator.WaitForAlternativeEnginesIdleAsync(cancellationToken).ConfigureAwait(false);
            await coordinator.StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
        }
        await TextInferenceQuiescence.WaitForIdleAsync(MediaTextDrainTimeout, cancellationToken).ConfigureAwait(false);

        bool stopped = _process.StopText();
        InvalidateGpuSamples();
        return new RuntimeResult(stopped, stopped ? "Unloaded." : "The model could not be stopped.");
    }

    /// <summary>
    /// Called only after the caller owns MediaExecutionCoordinator's exclusive GPU lease. It drains
    /// admitted text work, then stops alternative residents. The normal llama.cpp resident is left
    /// alive until the media runtime's existing transition code stops it; this method proves doing
    /// so is safe rather than racing an active response.
    /// </summary>
    public async Task PrepareForExclusiveMediaAsync(CancellationToken cancellationToken)
    {
        MediaExecutionCoordinator.Status scheduling = MediaExecutionCoordinator.Current.Snapshot();
        if (scheduling.ActiveOwner == null)
            throw new InvalidOperationException("Exclusive media preparation requires an active GPU execution lease.");
        if (scheduling.ActiveTextReaders != 0)
            throw new InvalidOperationException("Exclusive GPU lease was acquired while text readers were still active.");
        if (GamingMode) throw new InvalidOperationException("Gaming Mode is active, so media execution is unavailable.");

        await _process.WaitForIdleAsync(cancellationToken).ConfigureAwait(false);

        LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (coordinator != null)
        {
            await coordinator.WaitForAlternativeEnginesIdleAsync(cancellationToken).ConfigureAwait(false);
            await coordinator.StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
        }

        await TextInferenceQuiescence.WaitForIdleAsync(
            MediaTextDrainTimeout, cancellationToken).ConfigureAwait(false);
        if (GamingMode) throw new InvalidOperationException("Gaming Mode became active while media execution was waiting for text to drain.");
    }

    /// <summary>
    /// For a GPU training child: after <see cref="PrepareForExclusiveMediaAsync"/>, also stops the resident text model and the media
    /// runtime so the trainer gets the whole card. Both restart lazily on the next request. Caller owns the exclusive GPU lease.
    /// </summary>
    internal async Task PrepareForExclusiveTrainingAsync(CancellationToken cancellationToken)
    {
        await PrepareForExclusiveMediaAsync(cancellationToken).ConfigureAwait(false);
        _process.StopText();
        _process.StopMedia();
        InvalidateGpuSamples();
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }

    private const long MediaCachedWeightsEvictThresholdBytes = 1_500_000_000L;
    private const long MediaStaleProcessRestartThresholdBytes = 2_500_000_000L;
    private static readonly TimeSpan MediaCacheEvictionSettleDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Starts the media assistant and ComfyUI before admission so the guard measures the actual
    /// post-transition process working sets instead of crediting the outgoing text model while
    /// ignoring the incoming media runtime. Call only after <see cref="PrepareForExclusiveMediaAsync"/>
    /// has drained active text readers and the caller owns the exclusive media lease.
    /// </summary>
    internal async Task PrepareMediaRuntimeForAdmissionAsync(CancellationToken cancellationToken,
        StandardVideoPreflightLease? standardPreflight = null)
    {
        MediaExecutionCoordinator.Status scheduling = MediaExecutionCoordinator.Current.Snapshot();
        if (scheduling.ActiveOwner == null || scheduling.ActiveTextReaders != 0)
            throw new InvalidOperationException("Starting the media runtime for admission requires the exclusive GPU lease.");
        if (GamingMode) throw new InvalidOperationException("Gaming Mode is active, so media generation is unavailable.");

        PaRuX.Contracts.ModelExecutionProfile profile = ExecutionProfileStore.Current.Get().Effective;
        await StartMediaRuntimeAfterPreflightAsync(
            () => ExecutionResourceGuard.CheckCurrentAsync(
                profile,
                enforceCurrentVram: false,
                cancellationToken,
                enforceCurrentSystemRam: false),
            // Fast failure: if the machine is over its RAM budget even after PaRuX's own outgoing
            // text resident exits, loading ComfyUI cannot fit either. Refuse now instead of after
            // minutes of runtime startup. The outgoing text model is discounted, never counted.
            // If a pre-warmed/stale ComfyUI process is holding cached weights in RAM, free its
            // cache (or stop the stale process) before admitting or refusing.
            () => EvaluateRamWithMediaCacheEvictionAsync(
                () => ExecutionResourceGuard.CheckCurrentAsync(
                    profile,
                    enforceCurrentVram: false,
                    cancellationToken,
                    _process.GetTextWorkingSetBytes()),
                _process.GetMediaWorkingSetBytes,
                _process.TryFreeMediaCachedModelsAsync,
                _ => Task.FromResult(_process.StopMedia()),
                cancellationToken),
            () => standardPreflight is null ? _process.StartMediaAsync(cancellationToken)
                : _process.StartMediaAsync(cancellationToken, explicitOwnerStart: false, standardPreflight: standardPreflight))
            .ConfigureAwait(false);
    }

    internal static async Task<ExecutionResourceDecision> EvaluateRamWithMediaCacheEvictionAsync(
        Func<Task<ExecutionResourceDecision>> checkRam,
        Func<long> getMediaWorkingSetBytes,
        Func<CancellationToken, Task<bool>> tryFreeMediaCachedModels,
        Func<CancellationToken, Task<bool>> evictStaleMediaRuntime,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? settleDelay = null)
    {
        ExecutionResourceDecision decision = await checkRam().ConfigureAwait(false);
        if (decision.Allowed || !decision.IsRamOnlyRefusal || getMediaWorkingSetBytes() <= MediaCachedWeightsEvictThresholdBytes)
            return decision;

        await tryFreeMediaCachedModels(cancellationToken).ConfigureAwait(false);
        await (settleDelay != null
            ? settleDelay(cancellationToken)
            : Task.Delay(MediaCacheEvictionSettleDelay, cancellationToken)).ConfigureAwait(false);

        decision = await checkRam().ConfigureAwait(false);
        if (decision.Allowed || !decision.IsRamOnlyRefusal || getMediaWorkingSetBytes() <= MediaStaleProcessRestartThresholdBytes)
            return decision;

        if (!await evictStaleMediaRuntime(cancellationToken).ConfigureAwait(false))
            return decision;

        return await checkRam().ConfigureAwait(false);
    }

    internal static async Task StartMediaRuntimeAfterPreflightAsync(
        Func<Task<ExecutionResourceDecision>> thermalCheck,
        Func<Task<ExecutionResourceDecision>> outgoingTextDiscountedRamCheck,
        Func<Task<LocalAiProcessManager.RuntimeResult>> startMedia)
    {
        ExecutionResourceDecision thermalAdmission = await thermalCheck().ConfigureAwait(false);
        if (!thermalAdmission.Allowed) throw new InvalidOperationException(thermalAdmission.Message);
        ExecutionResourceDecision ramPreflight = await outgoingTextDiscountedRamCheck().ConfigureAwait(false);
        if (!ramPreflight.Allowed) throw new InvalidOperationException(ramPreflight.Message);

        LocalAiProcessManager.RuntimeResult started = await startMedia().ConfigureAwait(false);
        if (!started.Success)
            throw new InvalidOperationException("Generation did not start: the local media-assistant runtime is missing or failed to start ("
                + started.Message + "). Open Runtime Manager to repair or reinstall it, then try again. No media was generated.");
    }

    /// <summary>
    /// Checks resources only after the media transition is live. No resident RAM is subtracted:
    /// this includes the media assistant even when it was already warm and reused.
    /// </summary>
    internal Task<ExecutionResourceDecision> CheckMediaWorkloadAdmissionAsync(CancellationToken cancellationToken)
    {
        PaRuX.Contracts.ModelExecutionProfile profile = ExecutionProfileStore.Current.Get().Effective;
        return EvaluateRamWithMediaCacheEvictionAsync(
            () => ExecutionResourceGuard.CheckCurrentAsync(profile, enforceCurrentVram: false, cancellationToken),
            _process.GetMediaWorkingSetBytes,
            _process.TryFreeMediaCachedModelsAsync,
            async ct =>
            {
                if (!_process.StopMedia()) return false;
                LocalAiProcessManager.RuntimeResult restarted = await _process.StartMediaAsync(ct).ConfigureAwait(false);
                if (!restarted.Success)
                    throw new InvalidOperationException("Generation did not start: the local media-assistant runtime is missing or failed to start ("
                        + restarted.Message + "). Open Runtime Manager to repair or reinstall it, then try again. No media was generated.");
                return true;
            },
            cancellationToken);
    }

    public Task<RuntimeResult> RunActionAsync(string action, CancellationToken cancellationToken) =>
        RunActionCoreAsync(action, cancellationToken, null);

    private async Task<RuntimeResult> RunActionCoreAsync(string action, CancellationToken cancellationToken,
        Func<bool>? eagerRestoreStillOwned)
    {
        RuntimeResult NoEagerRestore() => new(true, LocalAiProcessManager.SkippedEagerGamingRestore().Message);
        if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();
        if (!new[] { "Ensure", "Warmup", "Auto", "On", "Off", "Standard", "Uncensored", "MediaStart", "MediaStop", "GameStart", "GameStop" }
                .Contains(action, StringComparer.OrdinalIgnoreCase))
            return new RuntimeResult(false, "Unsupported runtime action.");

        string normalized = action.Trim().ToLowerInvariant();
        if (normalized == "warmup")
        {
            // Corporate loads the model lazily on the first chat request (Ensure); the automatic
            // startup warm-up must not map a multi-GB GGUF on every launch.
            if (ShouldDeferAutomaticWarmup(CorporateProbeForTests()))
                return new RuntimeResult(true, "Automatic warm-up skipped: Corporate loads the model on first use.");
            // Unlike an explicit Ensure, startup may quietly skip an unconfigured install.
            // Check before resource admission or stopping another inference engine.
            if (ShouldPreflightAutomaticWarmup(_process.GetMode(), _process.GamingActive)
                && await _process.ShouldSkipAutomaticWarmupAsync(cancellationToken).ConfigureAwait(false))
                return new RuntimeResult(true, "Automatic warm-up skipped: no model configured.");
            action = "Ensure";
            normalized = "ensure";
        }
        if (IsTextStartAction(normalized))
            await MediaExecutionCoordinator.Current.WaitForMediaAvailabilityAsync(cancellationToken).ConfigureAwait(false);

        bool canReuseHealthyResident = normalized is "ensure" or "auto"
            && await _process.IsTextHealthyAsync(cancellationToken).ConfigureAwait(false);
        if (RequiresResourceAdmission(action) && !canReuseHealthyResident)
        {
            try
            {
                // A profile/media transition replaces the managed text resident. Count the
                // machine as it will look after that process exits, otherwise the old 27B model
                // rejects its own replacement for high RAM before PaRuX gets a chance to stop it.
                // Only the measured working set of PaRuX's tracked llama-server is discounted;
                // memory owned by every other application remains subject to the guardrail.
                await EnforceExecutionResourceAdmissionAsync(
                    cancellationToken,
                    _process.GetTextWorkingSetBytes()).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) { return new RuntimeResult(false, ex.Message); }
        }

        if (normalized == "mediastart")
        {
            Func<bool> gamingEpochRetired = CaptureGamingEpochRetirement();
            await using MediaExecutionCoordinator.Lease lease = await MediaExecutionCoordinator.Current
                .AcquireAsync(MediaIdleReleaseService.ExplicitMediaStartWriter, cancellationToken).ConfigureAwait(false);
            try { await PrepareForExclusiveMediaAsync(cancellationToken).ConfigureAwait(false); }
            catch (TextRuntimeStateUnavailableException) { throw; } // typed 503 at the HTTP edge, not an untyped 409
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                return new RuntimeResult(false, ex.Message);
            }
            await StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
            LocalAiProcessManager.RuntimeResult mediaResult = await _process.RunActionAsync(action, cancellationToken,
                modelPathOverride: null, forceRestart: false,
                attestedReplacement: MediaExecutionCoordinator.Current.ObserveOwnedMediaReplacement(lease)).ConfigureAwait(false);
            if (mediaResult is { Success: true, ExplicitMediaIdleStillOwned: { } observed })
            {
                bool SameStart() => !gamingEpochRetired() && !GamingMode && observed();
                if (SameStart())
                    MediaExecutionCoordinator.Current.MarkExplicitMediaStartCompleted(lease, SameStart, cancellationToken);
            }
            return new RuntimeResult(mediaResult.Success, mediaResult.Message);
        }

        if (IsTextStartAction(normalized))
        {
            if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();
            LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
            if (coordinator != null)
            {
                await coordinator.WaitForAlternativeEnginesIdleAsync(cancellationToken).ConfigureAwait(false);
                if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();
                await coordinator.StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await StopAlternativeEnginesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (eagerRestoreStillOwned?.Invoke() == false) return NoEagerRestore();
        LocalAiProcessManager.RuntimeResult result = eagerRestoreStillOwned is null
            ? await _process.RunActionAsync(action, cancellationToken).ConfigureAwait(false)
            : await _process.StartReviewedGamingRestoreAsync(cancellationToken, eagerRestoreStillOwned).ConfigureAwait(false);
        if (result.Success && normalized == "ensure" &&
            (eagerRestoreStillOwned is null || result != LocalAiProcessManager.SkippedEagerGamingRestore()))
            _process.ScheduleStartupCachePrewarm();
        // The marker changed; the request-refusing cancellation must follow it now, not at the guard's next poll,
        // or the first request after GameStop is refused as "Gaming Mode activated" while status says it is off.
        if (result.Success && normalized == "gamestop")
            ScheduleEagerRestoreAfterGaming(SetGamingStateAndCaptureEpoch(false));
        else if (result.Success && normalized == "gamestart") SetGamingState(true);
        return new RuntimeResult(result.Success, result.Message);
    }

    /// <summary>Test seam for the Corporate probe (defaults to the real mode detection).</summary>
    internal Func<bool> CorporateProbeForTests { get; set; } = () => PaRuX.Contracts.CorporateMode.IsActive;

    /// <summary>Corporate defers model loading to the first chat request; other editions keep warm-up.</summary>
    internal static bool ShouldDeferAutomaticWarmup(bool corporate) => corporate;

    internal static bool ShouldPreflightAutomaticWarmup(string mode, bool gamingActive) =>
        mode != "OFF" && !gamingActive;

    internal static bool RequiresResourceAdmission(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "ensure" or "auto" or "on" or "standard" or "uncensored" or "mediastart" => true,
        _ => false
    };

    internal static bool IsTextStartAction(string? action) => (action ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "ensure" or "auto" or "on" or "standard" or "uncensored" => true,
        _ => false
    };

    private static async Task EnforceExecutionResourceAdmissionAsync(
        CancellationToken cancellationToken,
        long reclaimableSystemRamBytes = 0)
    {
        PaRuX.Contracts.ModelExecutionProfile profile = ExecutionProfileStore.Current.Get().Effective;
        ExecutionResourceDecision decision = await ExecutionResourceGuard.CheckCurrentAsync(
            profile,
            enforceCurrentVram: false,
            cancellationToken,
            reclaimableSystemRamBytes,
            enforceCurrentSystemRam: EnforcesGenericSystemRamPercent(PaRuX.Contracts.CorporateMode.IsActive)).ConfigureAwait(false);
        if (!decision.Allowed) throw new InvalidOperationException(decision.Message);
    }

    /// <summary>
    /// Corporate Lite decides memory per model (weights + KV cache + a dynamic reserve, see CorporateCpuMemoryPlanner and
    /// CpuFallbackAdmission) and falls back to the very small bundled model when the main one does not fit. A flat "system RAM
    /// above N percent" gate in front of that refuses every model, including the 0.6B one that fits, as soon as another
    /// application holds the memory on a PC with a lot of RAM (measured: 25.8 GB machine, 3.3 GB free = 87.2 percent > 86).
    /// Thermal limits still apply; only the percent gate is left to the model-aware planner.
    /// </summary>
    internal static bool EnforcesGenericSystemRamPercent(bool corporateActive) => !corporateActive;

    private static Task StopAlternativeEnginesAsync(CancellationToken cancellationToken)
    {
        LocalInferenceEngineCoordinator? coordinator = LocalInferenceEngineSharedServices.TryGetCoordinator();
        return coordinator?.StopAlternativeEnginesAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public sealed record RuntimeResult(bool Success, string Message);
}
