using System.Diagnostics;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

public sealed record HardwareFitEstimate(
    bool Compatible,
    double NeededMib,
    double AvailableMib,
    double? KvCacheMib = null,
    long? AssumedContextLength = null)
{
    internal string? CorporatePreflightFailure { get; init; }
}

/// <summary>
/// Authoritative role/model load boundary. A healthy already-resident text model is a lock-free
/// reuse path so concurrent chats keep continuous batching. A real model/runtime mutation is an
/// exclusive GPU writer: existing readers/direct llama slots drain, new readers are held back,
/// alternative residents are stopped, state is rechecked under the writer, and only then is the
/// physical runtime changed. This prevents routing from stopping a model under an admitted stream
/// without turning every ordinary routed request into a serialized operation.
/// </summary>
public sealed class RuntimeManagerService
{
    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;
    private static readonly TimeSpan TextTransitionDrainTimeout = TimeSpan.FromMinutes(10);
    private readonly LocalAiProcessManager _process;
    private readonly ISystemRamSnapshotProvider _ramSnapshotProvider;
    private readonly IGpuPerformanceTelemetrySnapshotProvider _gpuTelemetryProvider;

    private const double VramOverheadFactor = 1.20;
    private const double RuntimeReserveMib = 768;
    private const long DefaultLaunchContextLength = 32_768;
    private const string LaunchCacheType = "q8_0";

    public RuntimeManagerService(LocalAiProcessManager process)
        : this(process, new SystemRamSnapshotProvider(), CachedGpuPerformanceTelemetrySnapshotProvider.Shared)
    {
    }

    internal RuntimeManagerService(LocalAiProcessManager process, ISystemRamSnapshotProvider ramSnapshotProvider)
        : this(process, ramSnapshotProvider, CachedGpuPerformanceTelemetrySnapshotProvider.Shared)
    {
    }

    internal RuntimeManagerService(
        LocalAiProcessManager process,
        ISystemRamSnapshotProvider ramSnapshotProvider,
        IGpuPerformanceTelemetrySnapshotProvider gpuTelemetryProvider,
        Func<GpuInventoryStatus?>? inventoryProvider = null)
    {
        _process = process;
        _ramSnapshotProvider = ramSnapshotProvider;
        _gpuTelemetryProvider = gpuTelemetryProvider;
        _inventoryProvider = inventoryProvider;
    }

    private readonly Func<GpuInventoryStatus?>? _inventoryProvider;

    /// <summary>
    /// Live free dedicated VRAM for the status DTO. Null (unknown) unless the host has a discrete, eligible
    /// adapter whose free memory was actually measured; AMD/Intel telemetry that cannot be trusted is unknown,
    /// not 0, so a consumer never mistakes "no data" for "card full" (or the reverse).
    /// </summary>
    internal async Task<int?> ResolveVramFreeMibAsync(
        RuntimeManagerStatus status, long systemRamTotalBytes, CancellationToken ct) =>
        (await ResolveDedicatedVramAsync(status, systemRamTotalBytes, ct).ConfigureAwait(false)).FreeMib;

    internal async Task<(int? FreeMib, int? UsedMib, string? UsedSource)> ResolveDedicatedVramAsync(
        RuntimeManagerStatus status, long systemRamTotalBytes, CancellationToken ct,
        Action<RuntimeSelectedDedicatedHeadroom>? observeHeadroom = null,
        Func<GpuInventoryStatus>? readCurrentInventory = null)
    {
        if (readCurrentInventory is not null) ct.ThrowIfCancellationRequested();
        // These status callers already verify the selected adapter with a
        // fresh inventory after telemetry. Select against a fresh inventory
        // before telemetry too, not the routing cache's earlier topology.
        GpuInventoryStatus? inventory = readCurrentInventory is null
            ? _inventoryProvider?.Invoke() : readCurrentInventory();
        if (readCurrentInventory is not null &&
            inventory is not { Available: true, Error: null, Source: "dxgi" })
            return (null, null, null); // An incomplete current observation has no legacy replacement.
        RuntimeHardwareProfile hardware = RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(
            status, inventory, systemRamTotalBytes);
        if (!hardware.AcceleratorEligible
            || hardware.UsesSharedSystemMemoryAsPrimary
            || hardware.DedicatedVideoMemoryBytes <= 0)
            return (null, null, null); // no dedicated pool to measure

        GpuPerformanceTelemetrySnapshot? snapshot = await _gpuTelemetryProvider.GetSnapshotAsync(ct).ConfigureAwait(false);
        DateTime statusCheckedUtc = DateTime.UtcNow;
        long? freeBytes = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            hardware, snapshot, statusCheckedUtc, out long? usedBytes, out DateTime? adapterObservedUtc);
        if (observeHeadroom is not null
            && RuntimeSelectedDedicatedHeadroom.FromMetrics(hardware, freeBytes, usedBytes, adapterObservedUtc) is { } witness)
            observeHeadroom(witness);
        string? usedSource = usedBytes is null ? null : hardware.Vendor.ToLowerInvariant() switch
        {
            "nvidia" => "nvidia-device-telemetry",
            "amd" or "intel" => "windows-system-dedicated-usage",
            _ => null
        };
        return (ToFreeMib(freeBytes), usedSource is null ? null : ToFreeMib(usedBytes), usedSource);
    }

    internal static int? ToFreeMib(long? freeBytes) =>
        freeBytes is long bytes ? (int)Math.Min(int.MaxValue, bytes / (1024L * 1024)) : null;

    public async Task<RuntimeManagerStatus> GetStatusAsync(CancellationToken ct)
    {
        SystemRamSnapshot? ramSnapshot = TryGetSystemRamSnapshot();
        return await GetStatusAsync(ct, ramSnapshot).ConfigureAwait(false);
    }

    internal async Task<(RuntimeManagerStatus Status, RuntimeSelectedDedicatedHeadroom? Headroom)>
        GetStatusForHardwareEndpointAsync(CancellationToken ct, Func<GpuInventoryStatus> readCurrentInventory)
    {
        RuntimeSelectedDedicatedHeadroom? headroom = null;
        RuntimeManagerStatus status = await GetStatusAsync(ct, TryGetSystemRamSnapshot(),
            sample => headroom = sample, readCurrentInventory).ConfigureAwait(false);
        return (status, headroom);
    }

    internal async Task<RuntimeManagerStatus> GetStatusAsync(CancellationToken ct, SystemRamSnapshot? ramSnapshot,
        Action<RuntimeSelectedDedicatedHeadroom>? observeHeadroom = null,
        Func<GpuInventoryStatus>? readCurrentInventory = null)
    {
        // Corporate Lite never scans the GPU just to report status (low-power office machines); the optional
        // Vulkan offload is decided once per model start in LocalAiProcessManager, not here.
        int vramMib = CorporateMode.IsActive ? 0 : await _process.GetVramMibAsync(ct);
        int? textPid = _process.GetTextProcessId();
        int? mediaPid = _process.GetMediaProcessId();
        // The hermetic overhead benchmark hosts a managed-compatible listener in the current test
        // process instead of launching a second HTTP server. LocalRuntimeService already treats
        // that listener as owned; keep the status surface consistent so routing does not relaunch
        // the inert runtime on every request. Production Core never binds the managed text port,
        // so this branch is unreachable outside that in-process managed host shape.
        bool inProcessManaged = textPid == null
            && OperatingSystem.IsWindows()
            && ManagedListenerOwnership.IsOwnedByThisProcess(LocalAiPaths.TextPort);
        bool textResident = textPid != null || inProcessManaged;
        bool textHealthy = textResident && await _process.IsTextHealthyAsync(ct).ConfigureAwait(false);
        bool mediaHealthy = mediaPid != null && await _process.IsMediaHealthyAsync(ct).ConfigureAwait(false);

        var backends = new List<RuntimeBackendStatus>();
        if (CorporateMode.IsActive)
        {
            // Corporate reports exactly the backend it ships. Do not advertise
            // CUDA, Vulkan or ComfyUI slots that this edition cannot use.
            string cpuDir = LocalAiPaths.FindBundledCpuRuntime()
                ?? Path.Combine(LocalAiPaths.RuntimeRoot, "missing-cpu-runtime");
            backends.Add(DescribeLlamaBackend(
                "text-cpu", cpuDir, textPid, textHealthy, inProcessManaged));
            // The package may also carry the hash-pinned Vulkan engine (optional GPU offload with automatic CPU fallback).
            // It is reported only when physically present, so a CPU-only package or PARUX_CORPORATE_GPU=0 shows no GPU slot.
            if (File.Exists(Path.Combine(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.LlamaServerExecutable))
                && !CorporateGpuBackendPolicy.IsDisabledByEnvironment(
                    Environment.GetEnvironmentVariable(CorporateGpuBackendPolicy.DisableEnvironmentVariable)))
                backends.Add(DescribeLlamaBackend(
                    "text-vulkan", LocalAiPaths.RuntimeVulkanPath, textPid, textHealthy, inProcessManaged: false));
        }
        else
        {
            // Standard Portable ships an independent CPU inference engine. It
            // must be visible to onboarding and diagnostics even when this
            // Windows computer has no Vulkan ICD or a working GPU.
            if (PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null)
            {
                string cpuDir = LocalAiPaths.FindBundledCpuRuntime()
                    ?? Path.Combine(LocalAiPaths.RuntimeRoot, "missing-cpu-runtime");
                backends.Add(DescribeLlamaBackend(
                    "text-cpu", cpuDir, textPid, textHealthy, inProcessManaged));
            }
            backends.Add(DescribeLlamaBackend(
                "text-cuda", LocalAiPaths.RuntimeCudaPath, textPid, textHealthy, inProcessManaged));
            backends.Add(DescribeLlamaBackend(
                "text-vulkan", LocalAiPaths.RuntimeVulkanPath, textPid, textHealthy, inProcessManaged));
            backends.Add(new RuntimeBackendStatus
            {
                Backend = "media-comfyui",
                Installed = File.Exists(LocalAiPaths.ComfyPython) && File.Exists(LocalAiPaths.ComfyMain),
                Version = null,
                Running = mediaPid != null,
                Healthy = mediaHealthy,
                ProcessId = mediaPid
            });
        }

        GamingUnloadedText? gamingUnloaded = textResident ? null : _process.GetRememberedGamingUnload();
        string activeProfile = textResident ? _process.GetActiveProfileLabel() : string.Empty;
        string activeProjector = textResident ? _process.GetActiveVisionProjectorPath() : string.Empty;
        var result = new RuntimeManagerStatus
        {
            Backends = backends,
            CurrentManagedProviderEndpoint = LocalRuntimeService.CurrentManagedProviderEndpoint,
            GpuDetected = vramMib >= LocalAiProcessManager.HeavyGpuVramThresholdMib,
            VramTotalMib = vramMib,
            RamTotalBytes = ramSnapshot?.TotalBytesAsLong ?? 0,
            RamAvailableBytes = ramSnapshot?.IsValid == true ? (long)ramSnapshot.AvailableBytes : null,
            GamingActive = _process.GamingActive,
            GamingShutdownPending = _process.GamingShutdown.Pending,
            LastGamingShutdownFailure = _process.GamingShutdown.LastFailure,
            TextUnloadedForGaming = !textResident && gamingUnloaded is not null,
            TextReloadOnDemandModelPath = !textResident ? gamingUnloaded?.ModelPath : null,
            ActiveRole =textResident ? ReadActiveRoleRaw() : null,
            ActiveProfile = string.IsNullOrWhiteSpace(activeProfile) ? null : activeProfile,
            ActiveModelPath = textResident ? ReadActiveModelPathRaw() : null,
            ActiveVisionProjectorPath = string.IsNullOrWhiteSpace(activeProjector) ? null : activeProjector,
            ActiveHasVisionSupport = !string.IsNullOrWhiteSpace(activeProjector),
            LaunchPlanExplanation = _process.LastLaunchPlanExplanation,
            TextLaunchTrace = _process.LastTextLaunchTrace.ToList()
        };
        if (textResident && CorporateMode.IsActive
            && CorporateSmallModelFallback.CurrentFor(result.ActiveModelPath) is { } smallModelNotice)
        {
            result.CorporateMemoryFallbackNotice = smallModelNotice.English;
            result.CorporateMemoryFallbackNoticeIt = smallModelNotice.Italian;
        }
        if (textResident && CorporateMode.IsActive && _process.CorporateBusyAdmission)
        {
            result.CorporateMemoryBusyNotice = CorporateMemoryMessages.BusyEnglish;
            result.CorporateMemoryBusyNoticeIt = CorporateMemoryMessages.BusyItalian;
        }
        // Measure what the CURRENT Corporate profile allows without stealing
        // memory from Outlook/Teams or crediting PaRuX processes that are still
        // serving requests. This is a status observation, not the admission
        // verdict for a future model swap (which may reclaim PaRuX-owned RAM).
        if (CorporateMode.IsActive && ramSnapshot?.IsValid == true)
        {
            try
            {
                string? selected = result.ActiveModelPath ?? LocalAiPaths.GetRoleModelPathOrNull("standard");
                if (!string.IsNullOrWhiteSpace(selected) && File.Exists(selected))
                {
                    double limit = ExecutionProfileStore.Current.Get(selected)
                        .Effective.Budget.MaxSystemRamPercent;
                    if (double.IsFinite(limit))
                    {
                        result.CorporateSystemRamLimitPercent = limit;
                        result.CorporateAdmissibleBytes =
                            RuntimeMemoryBudget.CalculateCorporateAdmissibleBytes(ramSnapshot, limit);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or ArgumentException or NotSupportedException)
            {
                // Status must not fail because a saved model path/profile is unreadable.
            }
        }
        int? usedMib = null;
        string? usedSource = null;
        try { (result.VramFreeMib, usedMib, usedSource) = await ResolveDedicatedVramAsync(result, result.RamTotalBytes, ct, observeHeadroom, readCurrentInventory).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { result.VramFreeMib = null; } // a failed sample is unknown, never a guess
        // The same attested sample is useful before model load and after unload;
        // it is not a property of any text process or fitted model.
        if (usedMib is >= 0 and int measured && usedSource is not null)
            result.DedicatedVramUsage = new(measured, usedSource);
        if (textResident)
        {
            try
            {
                result.TextLoad = _process.ReadTextLoadReport(usedMib);
                result.TextLoad.VramUsedSource = usedSource;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { result.TextLoad = null; }
        }
        return result;
    }

    /// <summary>
    /// What the chat hot path needs to know about the text runtime: is a PaRuX text runtime resident and healthy, which
    /// model/role does it serve, and is a heavy GPU present. Same verdicts as <see cref="GetStatusAsync(CancellationToken)"/>
    /// ("some text-* backend is Running and Healthy", ActiveRole/ActiveModelPath read the same files, GpuDetected uses the
    /// same cached VRAM probe), without the work only the status page needs: no GPU telemetry sample (an nvidia-smi spawn
    /// whenever the 1 s cache expired), no per-backend executable/version reads, no media/ComfyUI probe, no load report.
    /// Measured on the RTX 5080 bench PC: a routed short chat called the full status four times, 60 ms median and
    /// 250 ms p90 before the first token (docs/validation/COMPETITOR_BENCH_2026-11-25.md).
    /// </summary>
    /// <param name="probeHealth">False skips the /health round trip for callers that only need residency and the active model;
    /// <see cref="TextRuntimeResidency.Healthy"/> is then always false and must not be read.</param>
    internal async Task<TextRuntimeResidency> GetTextResidencyAsync(CancellationToken ct, bool probeHealth = true)
    {
        int vramMib = CorporateMode.IsActive ? 0 : await _process.GetVramMibAsync(ct).ConfigureAwait(false);
        int? textPid = _process.GetTextProcessId();
        bool inProcessManaged = textPid == null
            && OperatingSystem.IsWindows()
            && ManagedListenerOwnership.IsOwnedByThisProcess(LocalAiPaths.TextPort);
        bool textResident = textPid != null || inProcessManaged;
        bool runningFromTextBackend = probeHealth && inProcessManaged
            || probeHealth && (textPid is int pid && TextBackendDirectories().Any(directory => ProcessRunsFromCached(pid, directory)));
        bool healthy = runningFromTextBackend && await _process.IsTextHealthyAsync(ct).ConfigureAwait(false);
        return new TextRuntimeResidency(
            textResident,
            healthy,
            textResident ? ReadActiveRoleRaw() : null,
            textResident ? ReadActiveModelPathRaw() : null,
            vramMib >= LocalAiProcessManager.HeavyGpuVramThresholdMib,
            _process.GamingActive);
    }

    /// <summary>The <see cref="RuntimeManagerStatus.GpuDetected"/> verdict alone (cached VRAM probe; Corporate never scans the GPU).</summary>
    internal async Task<bool> IsHeavyGpuDetectedAsync(CancellationToken ct) =>
        !CorporateMode.IsActive
        && await _process.GetVramMibAsync(ct).ConfigureAwait(false) >= LocalAiProcessManager.HeavyGpuVramThresholdMib;

    /// <summary>The text backend folders <see cref="GetStatusAsync(CancellationToken, SystemRamSnapshot?)"/> reports, in the same edition rules.</summary>
    private static IEnumerable<string> TextBackendDirectories()
    {
        if (CorporateMode.IsActive)
        {
            yield return LocalAiPaths.FindBundledCpuRuntime() ?? Path.Combine(LocalAiPaths.RuntimeRoot, "missing-cpu-runtime");
            yield return LocalAiPaths.RuntimeVulkanPath;
            yield break;
        }
        yield return LocalAiPaths.RuntimeCudaPath;
        yield return LocalAiPaths.RuntimeVulkanPath;
        if (PaRuXDataRoot.FindPortableDataRoot(AppContext.BaseDirectory) != null)
            yield return LocalAiPaths.FindBundledCpuRuntime() ?? Path.Combine(LocalAiPaths.RuntimeRoot, "missing-cpu-runtime");
    }

    // The executable of one process never changes, so its path is read once per (pid, start time) instead of enumerating
    // the process modules on every chat request. A reused PID has a different start time and is read again.
    private sealed record TextModuleCacheEntry(int Pid, long StartTicks, string? Path);
    private static TextModuleCacheEntry? _textModuleCache;

    private static bool ProcessRunsFromCached(int pid, string runtimePath)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            long start = process.StartTime.ToUniversalTime().Ticks;
            TextModuleCacheEntry? cached = Volatile.Read(ref _textModuleCache);
            string? modulePath;
            if (cached is not null && cached.Pid == pid && cached.StartTicks == start) modulePath = cached.Path;
            else
            {
                modulePath = process.MainModule?.FileName;
                if (modulePath != null) modulePath = Path.GetFullPath(modulePath);
                Volatile.Write(ref _textModuleCache, new TextModuleCacheEntry(pid, start, modulePath));
            }
            return modulePath != null && modulePath.StartsWith(Path.GetFullPath(runtimePath), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public async Task<RuntimeDiagnosticsReport> GetDiagnosticsAsync(CancellationToken ct)
    {
        var issues = new List<RuntimeDiagnosticIssue>();
        // A refusal from a different launch must not be joined to this status snapshot.
        TextLaunchBinding? observedLaunch = LocalAiProcessManager.ReadTextLaunchBinding();
        RuntimeManagerStatus status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (CorporateMode.IsActive)
        {
            // A CPU-only package must not warn that CUDA, Vulkan, ComfyUI,
            // Uncensored or its absent Gaming services need installing.
            RuntimeBackendStatus? cpu = status.Backends.FirstOrDefault(b => b.Backend == "text-cpu");
            if (cpu?.Installed != true)
                issues.Add(new RuntimeDiagnosticIssue
                {
                    Severity = "warning",
                    Message = "Bundled Corporate CPU runtime missing. Re-extract the signed portable package."
                });
            string model = LocalAiPaths.StandardModel;
            if (LocalAiPaths.CorporatePortableChatPinUnavailable())
                issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = LocalAiPaths.CorporatePortableChatPinRecovery });
            else if (!File.Exists(model))
                issues.Add(new RuntimeDiagnosticIssue
                {
                    Severity = "warning",
                    Message = "No local Corporate Chat GGUF is available. Import a model in Model Hub."
                });
            else
            {
                string? selected = LocalAiPaths.GetRoleOverride("standard");
                if (selected != null && !File.Exists(selected))
                    issues.Add(new RuntimeDiagnosticIssue
                    {
                        Severity = "info",
                        Message = "The saved Chat model is unavailable; PaRuX is using the bundled starter. Choose a replacement in Model Hub."
                    });
            }
            if (status.CorporateMemoryFallbackNotice is not null)
                issues.Add(new RuntimeDiagnosticIssue
                {
                    Severity = "info",
                    Message = status.CorporateMemoryFallbackNoticeIt + " / " + status.CorporateMemoryFallbackNotice
                });
            if (status.CorporateMemoryBusyNotice is not null)
                issues.Add(new RuntimeDiagnosticIssue
                {
                    Severity = "info",
                    Message = status.CorporateMemoryBusyNoticeIt + " / " + status.CorporateMemoryBusyNotice
                });
            return new RuntimeDiagnosticsReport { Issues = issues, CheckedUtc = DateTime.UtcNow };
        }

        RuntimeBackendStatus? cuda = status.Backends.FirstOrDefault(b => b.Backend == "text-cuda");
        RuntimeBackendStatus? vulkan = status.Backends.FirstOrDefault(b => b.Backend == "text-vulkan");
        RuntimeBackendStatus? media = status.Backends.FirstOrDefault(b => b.Backend == "media-comfyui");

        if (cuda is { Installed: true } && !status.GpuDetected)
            issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = "The CUDA text runtime is installed, but no NVIDIA GPU with at least 12GB VRAM was detected. Text generation will fall back to the small Vulkan model instead of the flagship profile." });
        if (cuda is { Installed: false } && vulkan is { Installed: false })
            issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = "No llama-server text runtime (CUDA or Vulkan) is installed at the expected path under " + LocalAiPaths.Root + "\\runtime\\. Text generation cannot start until one is." });
        if (media is { Installed: false })
            issues.Add(new RuntimeDiagnosticIssue { Severity = "info", Message = "ComfyUI is not installed; image/video/edit generation is unavailable until it is." });

        foreach (string role in LocalAiPaths.KnownTextRoles)
        {
            string? overridePath = LocalAiPaths.GetRoleOverride(role);
            if (overridePath != null && !File.Exists(overridePath))
                issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = $"Role \"{role}\" is assigned to {overridePath}, but that file no longer exists on disk." });
        }
        if (LocalAiPaths.GetRoleOverride("standard") == null && !File.Exists(LocalAiPaths.StandardModel))
            issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = "The built-in Standard model file is missing: " + LocalAiPaths.StandardModel });
        if (LocalAiPaths.GetRoleOverride("uncensored") == null && !File.Exists(LocalAiPaths.UncensoredModel))
            issues.Add(new RuntimeDiagnosticIssue { Severity = "warning", Message = "The built-in Uncensored model file is missing: " + LocalAiPaths.UncensoredModel });
        if (status.GamingActive)
            issues.Add(new RuntimeDiagnosticIssue { Severity = "info", Message = "Gaming Mode is currently active; all local AI loads are blocked until it ends." });
        if (status.ActiveModelPath is not null
            && LaunchDescriptorIssue(true, _process.ReadCurrentTextLaunchDescriptorRefusal(observedLaunch)) is { } descriptorIssue)
            issues.Add(descriptorIssue);

        return new RuntimeDiagnosticsReport { Issues = issues, CheckedUtc = DateTime.UtcNow };
    }

    /// <summary>
    /// A text launch whose argv/environment cannot be described exactly has no ld1 launch descriptor, so no
    /// evidence can be attributed to it and AUTO recommendation admission silently stays closed. This makes the
    /// bounded reason (never values) visible instead. CUDA/OMP/GPU launch-environment changes alter the
    /// descriptor and therefore invalidate previously collected evidence by design.
    /// </summary>
    internal static RuntimeDiagnosticIssue? LaunchDescriptorIssue(bool textResident, string? refusal) =>
        textResident && !string.IsNullOrEmpty(refusal)
            ? new RuntimeDiagnosticIssue
            {
                Severity = "info",
                Message = "The running text model has no exact launch descriptor. " + CandidateReasonText.Explain("launch_descriptor_" + refusal)
                    + " Automatic recommendation stays unavailable for it."
            }
            : null;

    public async Task<RuntimeLoadResult> LoadRoleAsync(
        string fileName, string role, bool persistRoleAssignment, CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        if (normalizedRole == null)
            return new RuntimeLoadResult { Success = false, Role = role, Message = "Unknown or unsupported role for a Managed Model Library load. Known text roles: " + string.Join(", ", LocalAiPaths.KnownTextRoles) + " (\"main\" is accepted as an alias for \"standard\")." };

        string path;
        try { path = ModelDownloadService.ResolveManagedModelPath(fileName); }
        catch (FileNotFoundException ex) { return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = ex.Message }; }
        catch (InvalidDataException ex) { return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = ex.Message }; }

        if (!LooksLikeValidGguf(path))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, ModelPath = path, Message = "That file is corrupt or not a valid GGUF file (missing the \"GGUF\" magic header)." };
        // Cheap capacity preflight only. The final check after the writer lease is acquired uses
        // live free VRAM; a static total here avoids rejecting a possible swap solely because the
        // currently resident model still occupies part of that device.
        RuntimeLoadResult? incompatible = await CheckHardwareCompatibilityQuickAsync(path, normalizedRole, ct).ConfigureAwait(false);
        if (incompatible != null) return incompatible;

        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-transition:assign:" + normalizedRole, ct).ConfigureAwait(false);
        return await LoadTextRoleCoreAsync(
            normalizedRole, path, persistRoleAssignment,
            useRequestedModelPath: true, transition: transition, ct: ct).ConfigureAwait(false);
    }

    public async Task<RuntimeLoadResult> EnsureRoleLoadedAsync(string role, CancellationToken ct)
    {
        string trimmedRole = (role ?? string.Empty).Trim().ToLowerInvariant();
        if (ModelRoleCatalog.MediaRoles.Contains(trimmedRole))
            return await EnsureMediaRoleLoadedAsync(trimmedRole, ct).ConfigureAwait(false);

        string? normalizedRole = LocalAiPaths.NormalizeTextRole(trimmedRole);
        if (normalizedRole == null)
            return new RuntimeLoadResult { Success = false, Role = trimmedRole, Message = "Unknown role. Known text roles: " + string.Join(", ", LocalAiPaths.KnownTextRoles) + "; media roles: " + string.Join(", ", ModelRoleCatalog.MediaRoles) + "." };

        string? portablePath = null;
        bool portablePin = normalizedRole == "standard" && LocalAiPaths.TryReadCorporatePortableChatPin(out portablePath);
        RuntimeLoadResult PortablePinUnavailable() =>
            new() { Success = false, Role = normalizedRole, Message = LocalAiPaths.CorporatePortableChatPinRecovery };
        if (portablePin && portablePath is null) return PortablePinUnavailable();
        string? path = portablePin ? portablePath : LocalAiPaths.GetRoleModelPathOrNull(normalizedRole);
        if (path == null || !File.Exists(path))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = path == null ? "No model is assigned to role \"" + normalizedRole + "\" yet." : "The model assigned to role \"" + normalizedRole + "\" is missing on disk: " + path };

        bool StillOwnsPortablePin() => !portablePin || (LocalAiPaths.TryReadCorporatePortableChatPin(out string? current)
            && string.Equals(current, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        Task<bool> IsSelectedRoleActiveAsync() => portablePin
            ? IsExactCandidateActiveAsync(normalizedRole, path, ct) : IsRoleActiveAsync(normalizedRole, ct);

        // Nothing was requested but the package default: it may be replaced by a smaller bundled model when memory is short.
        bool smallFallback = normalizedRole == "standard" && CorporateMode.IsActive
            && CorporateSmallModelFallback.IsUnassignedPackageDefault(path);
        if (smallFallback && await TryReuseRememberedSmallFallbackAsync(normalizedRole, path, ct).ConfigureAwait(false) is { } reused)
            return reused;

        if (await IsSelectedRoleActiveAsync().ConfigureAwait(false))
        {
            // A writer that queued just after the status sample gets priority. Waiting here and
            // rechecking prevents a same-model request from racing onto a resident that is already
            // scheduled to be replaced, while the no-writer common case returns immediately.
            await MediaExecutionCoordinator.Current.WaitForMediaAvailabilityAsync(ct).ConfigureAwait(false);
            if (!StillOwnsPortablePin()) return PortablePinUnavailable();
            if (await IsSelectedRoleActiveAsync().ConfigureAwait(false))
                return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = path, Message = "Already loaded (reused, no swap)." };
        }

        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-transition:role:" + normalizedRole, ct).ConfigureAwait(false);
        await PrepareExclusiveTextTransitionAsync(ct).ConfigureAwait(false);
        if (!StillOwnsPortablePin()) return PortablePinUnavailable();
        if (await IsSelectedRoleActiveAsync().ConfigureAwait(false))
            return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = path, Message = "Already loaded after transition wait (duplicate swap avoided)." };

        if (!StillOwnsPortablePin()) return PortablePinUnavailable();
        return await LoadTextRoleCoreAsync(
            normalizedRole, path, persistRoleAssignment: false, useRequestedModelPath: portablePin,
            transition: transition, ct: ct, allowSmallFallback: smallFallback).ConfigureAwait(false);
    }

    /// <summary>
    /// A remembered small-model fallback that is still serving is reused as is: the default model is looked at again only
    /// when free RAM grew significantly, so a busy PC does not stop and reload the small model on every request.
    /// </summary>
    private async Task<RuntimeLoadResult?> TryReuseRememberedSmallFallbackAsync(string role, string defaultPath, CancellationToken ct)
    {
        CorporateSmallModelFallback.Memory memory = CorporateSmallModelFallback.Memory.Shared;
        if (memory.Get(defaultPath) is not { } remembered) return null;
        RuntimeManagerStatus status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (status.ActiveModelPath is null || !PathsEqualLocal(status.ActiveModelPath, remembered.FallbackModelPath)) return null;
        if (!await _process.IsTextHealthyAsync(ct).ConfigureAwait(false)) return null;
        HardwareFitEstimate? fit = EstimateCorporateAutoFit(defaultPath, TryGetSystemRamSnapshot());
        double effectiveMib = fit?.AvailableMib ?? remembered.AvailableMib;
        bool fitsNow = fit?.Compatible == true && CorporateSmallModelFallback.Memory.GrewSignificantly(remembered, effectiveMib);
        if (!memory.ShouldKeepFallback(remembered, effectiveMib, fitsNow)) return null;
        CorporateFallbackNotice? notice = CorporateSmallModelFallback.CurrentFor(remembered.FallbackModelPath);
        return new RuntimeLoadResult
        {
            Success = true, Role = role, ModelPath = remembered.FallbackModelPath,
            Message = "Already loaded (reused, no swap)." + (notice is null ? string.Empty : " " + notice.Combined)
        };
    }

    /// <summary>
    /// The no-swap half of <see cref="EnsureExactCandidateLoadedAsync"/> for a caller that already decided on this exact model:
    /// returns the reuse result when that model is the healthy resident for the role (same checks, same wait for a running
    /// media job), otherwise null so the caller falls back to the full route. Never starts, stops or swaps anything.
    /// </summary>
    internal async Task<RuntimeLoadResult?> TryReuseActiveExactCandidateAsync(string role, string filePath, CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        if (normalizedRole == null || string.IsNullOrWhiteSpace(filePath)) return null;
        if (!await IsResidentHealthyExactAsync(normalizedRole, filePath, ct).ConfigureAwait(false)) return null;
        long waitStart = Stopwatch.GetTimestamp();
        await MediaExecutionCoordinator.Current.WaitForMediaAvailabilityAsync(ct).ConfigureAwait(false);
        // Only a wait that really parked behind a media job can have changed the resident; the common instant return needs no re-check.
        if (Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds > 2
            && !await IsResidentHealthyExactAsync(normalizedRole, filePath, ct).ConfigureAwait(false)) return null;
        return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = filePath, Message = "Already loaded (reused, no swap)." };
    }

    /// <summary>One residency read (health is memoised for a second): the model is resident, healthy, this exact file, under this role, and Gaming is off.</summary>
    private async Task<bool> IsResidentHealthyExactAsync(string normalizedRole, string filePath, CancellationToken ct)
    {
        // A display stamp can be stale after a same-size marker replacement.
        // Re-read bounded bytes for warm admission, including after a health wait.
        bool MatchesCurrentMarkers()
        {
            string? model = StampedTextFileCache.ReadCurrent(LocalAiPaths.ActiveModelPathFile);
            string? role = StampedTextFileCache.ReadCurrent(LocalAiPaths.ActiveRoleFile);
            return model is not null && PathsEqualLocal(model, filePath) &&
                string.Equals(role, normalizedRole, StringComparison.OrdinalIgnoreCase);
        }

        if (!_process.GamingActive && _process.GetTextProcessId() is not null)
        {
            if (!MatchesCurrentMarkers()) return false;
            if (await _process.IsTextHealthyAsync(ct).ConfigureAwait(false))
                return !_process.GamingActive && MatchesCurrentMarkers();
        }
        TextRuntimeResidency status = await GetTextResidencyAsync(ct).ConfigureAwait(false);
        return status.Resident && status.Healthy && !status.GamingActive && !_process.GamingActive && MatchesCurrentMarkers();
    }

    public async Task<RuntimeLoadResult> EnsureExactCandidateLoadedAsync(string role, string filePath, CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        if (normalizedRole == null)
            return new RuntimeLoadResult { Success = false, Role = role, Message = "Unknown or unsupported role for a candidate load: " + role + "." };
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "That candidate file no longer exists on disk: " + filePath };

        if (await IsExactCandidateActiveAsync(normalizedRole, filePath, ct).ConfigureAwait(false))
        {
            await MediaExecutionCoordinator.Current.WaitForMediaAvailabilityAsync(ct).ConfigureAwait(false);
            if (await IsExactCandidateActiveAsync(normalizedRole, filePath, ct).ConfigureAwait(false))
                return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = filePath, Message = "Already loaded (reused, no swap)." };
        }

        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-transition:candidate:" + normalizedRole, ct).ConfigureAwait(false);
        await PrepareExclusiveTextTransitionAsync(ct).ConfigureAwait(false);
        if (await IsExactCandidateActiveAsync(normalizedRole, filePath, ct).ConfigureAwait(false))
            return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = filePath, Message = "Already loaded after transition wait (duplicate swap avoided)." };

        return await StartArbitraryTextModelWithinLeaseAsync(
            transition,
            filePath,
            RoleDisplayLabel(normalizedRole),
            "Role: ",
            adapterPaths: null,
            role: normalizedRole,
            persistRoleAssignment: false,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Planning only: the versioned descriptor of the launch <see cref="EnsureFreshExactCandidateLoadedAsync"/>
    /// would perform now for this role and file (same label, prefix and planner). Takes no writer,
    /// starts nothing, and returns a refusal reason instead of an approximate descriptor.
    /// </summary>
    internal async Task<TextLaunchDescriptorResult> PlanExactCandidateLaunchAsync(string role, string filePath,
        CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        if (normalizedRole is null) return new TextLaunchDescriptorResult(null, "role_unsupported");
        return await _process.PlanFreshExactTextLaunchAsync(filePath, RoleDisplayLabel(normalizedRole), ct)
            .ConfigureAwait(false);
    }

    /// <summary>Fresh exact load for a user's scoped Force. The writer lock precedes every
    /// resident-slot check and the file lease spans hashing, process launch and health validation.</summary>
    internal async Task<RuntimeLoadResult> EnsureFreshExactCandidateLoadedAsync(
        string role, string filePath, string expectedSha256,
        Func<FileStream?> acquireManagedFileReadLease,
        Func<CancellationToken, Task<bool>> stillCurrent, CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        string? normalizedHash = ModelDiscoveryIdentity.NormalizeSha256(expectedSha256);
        if (normalizedRole is null || normalizedHash is null)
            return new RuntimeLoadResult { Success = false, Role = role, Message = "Invalid exact Candidate identity." };
        if (!ExactTextModelProof.IsEligibleAbsolutePath(filePath))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                Message = "Exact Candidate routing requires one standalone GGUF, not a split part, projector or auxiliary model." };
        expectedSha256 = normalizedHash;
        if (_process.GamingActive)
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "Gaming hard-off is active; exact Candidate routing is blocked." };

        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync("text-transition:scoped-force:" + normalizedRole, ct).ConfigureAwait(false);
        return await EnsureFreshExactCandidateLoadedHeldAsync(normalizedRole, filePath, expectedSha256,
            acquireManagedFileReadLease, stillCurrent, transition, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The same fresh exact load, for a caller that already holds the exclusive text-transition writer (a
    /// recommendation transition spans proof, Pending, load and commit under ONE writer, so it must not
    /// nest-acquire the non-reentrant media writer). Gaming is rechecked here before anything starts.
    /// </summary>
    internal async Task<RuntimeLoadResult> EnsureFreshExactCandidateLoadedHeldAsync(
        string role, string filePath, string expectedSha256,
        Func<FileStream?> acquireManagedFileReadLease,
        Func<CancellationToken, Task<bool>> stillCurrent, MediaExecutionCoordinator.Lease transition,
        CancellationToken ct)
    {
        string? normalizedRole = LocalAiPaths.NormalizeTextRole(role);
        string? normalizedHash = ModelDiscoveryIdentity.NormalizeSha256(expectedSha256);
        if (normalizedRole == null || normalizedHash is null)
            return new RuntimeLoadResult { Success = false, Role = role, Message = "Invalid exact Candidate identity." };
        if (!ExactTextModelProof.IsEligibleAbsolutePath(filePath))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                Message = "Exact Candidate routing requires one standalone GGUF, not a split part, projector or auxiliary model." };
        expectedSha256 = normalizedHash;
        bool needHeldIdentity = normalizedRole == "standard" && !CorporateMode.IsActive;
        if (_process.GamingActive)
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "Gaming hard-off is active; exact Candidate routing is blocked." };
        if (needHeldIdentity && !ExactCandidateFileCustody.IsEligibleLocalPath(filePath))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = ExactCandidateFileCustody.Changed };
        await using FileStream? nativeHeld = needHeldIdentity ? acquireManagedFileReadLease() : null;
        ExactCandidateFileId? heldId = nativeHeld is null ? null : ExactCandidateFileCustody.Read(nativeHeld, filePath);
        if (needHeldIdentity && (heldId is null || !await stillCurrent(ct).ConfigureAwait(false)
            || !MediaExecutionCoordinator.Current.IsCurrentMediaWriter(transition, "text-")))
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = ExactCandidateFileCustody.Changed };

        await PrepareExclusiveTextTransitionAsync(ct).ConfigureAwait(false);
        if (_process.GamingActive)
            return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "Gaming hard-off is active; exact Candidate routing is blocked." };
        TextLaunchBinding? ownedLaunch = null;
        try
        {
            bool residentAtExactPath = await IsExactCandidateActiveAsync(normalizedRole, filePath, ct).ConfigureAwait(false);
            if (residentAtExactPath && _process.IsActiveTextModelIdentity(
                    runtimeHealthy: true, filePath, _process.GetActiveTextModelPath(), expectedSha256))
            {
                using FileStream? conventionalResidentLease = needHeldIdentity ? null : acquireManagedFileReadLease();
                FileStream? residentFileLease = nativeHeld ?? conventionalResidentLease;
                if (residentFileLease is null)
                    return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                        Message = "The managed Candidate file is missing or unsafe; no model was substituted." };
                // This is the explicitly scoped exact-model path, not ordinary
                // heuristic routing. Reuse must not bless a replaced on-disk file.
                ExactCandidateFileId? residentId = heldId;
                bool residentCandidateCurrent = (!needHeldIdentity || residentId is not null)
                    && await MatchesExpectedHashAsync(residentFileLease, expectedSha256, ct).ConfigureAwait(false)
                    && await stillCurrent(ct).ConfigureAwait(false)
                    && await IsExactCandidateActiveAsync(normalizedRole, filePath, ct).ConfigureAwait(false)
                    && (!needHeldIdentity || (residentId is { } known && ExactCandidateFileCustody.MatchesCurrentFile(
                        residentFileLease, filePath, known, acquireManagedFileReadLease)))
                    && _process.IsActiveTextModelIdentity(runtimeHealthy: true, filePath, _process.GetActiveTextModelPath(),
                        expectedSha256, residentId);
                return residentCandidateCurrent
                    ? new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = filePath,
                        Message = "Exact Candidate reused, no swap, from a resident runtime with matching verified bytes." }
                    : new RuntimeLoadResult { Success = false, Role = normalizedRole,
                        Message = "Exact Candidate identity changed before reuse; no model was substituted." };
            }

            await using FileStream? conventionalLease = needHeldIdentity ? null : acquireManagedFileReadLease();
            FileStream? lease = nativeHeld ?? conventionalLease;
            if (lease is null)
                return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                    Message = "The managed Candidate file is missing or unsafe; no model was substituted." };
            async Task<bool> CurrentExactAdmission(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return !_process.GamingActive && !CorporateMode.IsActive && await stillCurrent(token).ConfigureAwait(false)
                    && !token.IsCancellationRequested && !_process.GamingActive
                    && MediaExecutionCoordinator.Current.IsCurrentMediaWriter(transition, "text-")
                    && (!needHeldIdentity || (heldId is { } known && ExactCandidateFileCustody.MatchesCurrentFile(
                        lease, filePath, known, acquireManagedFileReadLease)));
            }

            if (!await MatchesExpectedHashAsync(lease, expectedSha256, ct).ConfigureAwait(false)
                || !await stillCurrent(ct).ConfigureAwait(false))
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "Candidate bytes changed before exact load." };
            // This is the final load gate after coordinated/direct readers are drained. Use live
            // free VRAM here; the total-capacity estimate is only a preflight/ranking hint.
            HardwareFitEstimate? fit = await EstimateHardwareFitForAdmissionAsync(filePath, ct).ConfigureAwait(false);
            if (fit?.Compatible != true)
                return CreateHardwareCompatibilityFailure(filePath, normalizedRole, fit,
                    fit?.Compatible != true && _process.GetTextProcessId() != null)!;
            if (!MediaExecutionCoordinator.Current.IsCurrentMediaWriter(transition, "text-"))
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = "The exclusive text-runtime lease was lost before exact Candidate launch." };

            if (needHeldIdentity && !await CurrentExactAdmission(ct).ConfigureAwait(false))
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = ExactCandidateFileCustody.Changed };
            LocalAiProcessManager.RuntimeResult launched = await _process.StartFreshExactTextModelAsync(
                filePath, RoleDisplayLabel(normalizedRole), ct, needHeldIdentity ? CurrentExactAdmission : null).ConfigureAwait(false);
            if (!launched.Success)
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, Message = launched.Message };
            ownedLaunch = launched.OwnedTextLaunch;
            if (ownedLaunch is null)
                return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                    Message = "The new exact Candidate launch identity could not be verified. It may still be running; no unverified process was stopped." };

            bool stillOwnsLaunch = ReferenceEquals(ownedLaunch, _process.GetVerifiedCurrentTextLaunchBinding());
            bool sameBytes = stillOwnsLaunch && await MatchesExpectedHashAsync(lease, expectedSha256, ct).ConfigureAwait(false);
            // Inspect the active runtime without changing another launch's recorded role.
            TextRuntimeResidency? residency = sameBytes ? await GetTextResidencyAsync(ct).ConfigureAwait(false) : null;
            bool sameCandidate = residency is { Healthy: true, ActiveModelPath: { } path }
                && PathsEqualLocal(path, filePath)
                && await stillCurrent(ct).ConfigureAwait(false);
            using FileStream? currentManagedPath = sameCandidate
                && (!needHeldIdentity || ExactCandidateFileCustody.IsEligibleLocalPath(filePath)) ? acquireManagedFileReadLease() : null;
            ct.ThrowIfCancellationRequested();
            if (currentManagedPath is null
                || (needHeldIdentity && (heldId is not { } exactId || !ExactCandidateFileCustody.MatchesPair(
                    lease, currentManagedPath, filePath, exactId)
                    || !await stillCurrent(ct).ConfigureAwait(false)))
                || !MediaExecutionCoordinator.Current.IsCurrentMediaWriter(transition, "text-")
                || !_process.TryRecordExactTextModelIdentity(ownedLaunch, filePath, expectedSha256,
                    () => WriteActiveRole(normalizedRole), heldId))
            {
                if (!await _process.TryStopFailedScopedTextLaunchAsync(ownedLaunch).ConfigureAwait(false))
                    return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                        Message = "Exact Candidate verification failed; its original runtime could not be confirmed stopped. No replacement was targeted." };
                return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                    Message = "Exact Candidate bytes or loaded runtime changed during fresh load." };
            }
            return new RuntimeLoadResult { Success = true, Role = normalizedRole, ModelPath = filePath,
                Message = "Fresh exact Candidate load completed." };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (ownedLaunch is not null && !await _process.TryStopFailedScopedTextLaunchAsync(ownedLaunch).ConfigureAwait(false))
                Trace.TraceWarning("A fresh exact load failed, and its original text runtime could not be confirmed stopped.");
            return new RuntimeLoadResult { Success = false, Role = normalizedRole,
                Message = "Exact Candidate file or runtime is unavailable." };
        }
        catch
        {
            if (ownedLaunch is not null && !await _process.TryStopFailedScopedTextLaunchAsync(ownedLaunch).ConfigureAwait(false))
                Trace.TraceWarning("A fresh exact load failed, and its original text runtime could not be confirmed stopped.");
            throw;
        }
    }

    private static async Task<bool> MatchesExpectedHashAsync(FileStream lease, string expectedSha256, CancellationToken ct)
    {
        lease.Position = 0;
        byte[] hash = await SHA256.HashDataAsync(lease, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public RuntimeLoadResult Unload()
    {
        string? previousRole = ReadActiveRoleRaw();
        // A runtime that survives still holds VRAM, so the role stays recorded and the caller is told it did not stop.
        if (!_process.StopText())
            return new RuntimeLoadResult { Success = false, Message = "The text runtime did not stop and is still running.", Role = previousRole ?? string.Empty, ModelPath = null };
        ClearActiveRole();
        return new RuntimeLoadResult { Success = true, Message = "Stopped.", Role = previousRole ?? string.Empty, ModelPath = null };
    }

    public async Task<HardwareFitEstimate?> EstimateHardwareFitAsync(string path, CancellationToken ct)
    {
        long sizeBytes;
        try { sizeBytes = new FileInfo(path).Length; }
        catch { return null; }

        // This total-capacity hint is intentionally stable for Model Hub and
        // manual selections. Accept a GGUF on a CPU-only Corporate host if it
        // can potentially fit at either the normal 4K or the adaptive minimum
        // useful 2K context, then sample live RAM again at actual launch.
        if (PaRuX.Contracts.CorporateMode.IsActive)
        {
            SystemRamSnapshot? total = TryGetSystemRamSnapshot();
            if (total?.IsValid != true) return null;
            double pct = ExecutionProfileStore.Current.Get(path).Effective.Budget.MaxSystemRamPercent;
            Func<int, double> estimate = CpuFallbackAdmission.CreateContextEstimator(path);
            HardwareFitEstimate normal = CorporateFitPolicy.Estimate(
                estimate(CorporateCpuMemoryPlanner.NormalContextTokens), total.TotalBytesAsLong, pct);
            return normal.Compatible
                ? normal
                : CorporateFitPolicy.Estimate(
                    estimate(CorporateCpuMemoryPlanner.MinimumUsefulContextTokens),
                    total.TotalBytesAsLong, pct);
        }

        // Fast estimate used by SmartRouter ranking and as the cheap LoadRole preflight before it
        // acquires the writer. It is never a final admission decision: do not synchronously spawn
        // telemetry per candidate or treat this total-capacity estimate as proof a launch fits.
        RoutingFitObservation observation = await CaptureRoutingFitObservationAsync(ct).ConfigureAwait(false);
        if (!RoutingFitObservation.ModeAllows(observation, CorporateMode.IsActive)) return null;
        HardwareFitEstimate? estimated = EstimateRoutingFit(path, sizeBytes, BuildRoutingFitBudget(path, observation));
        return RoutingFitObservation.ModeAllows(observation, CorporateMode.IsActive) ? estimated : null;
    }

    internal async Task<RoutingFitObservation> CaptureRoutingFitObservationAsync(CancellationToken ct)
    {
        int nvidiaSmiMib = await _process.GetVramMibAsync(ct).ConfigureAwait(false);
        SystemRamSnapshot? ram = TryGetSystemRamSnapshot();
        GpuInventoryStatus inventory = _process.InventoryProbe();
        RuntimeHardwareProfile hardware = ResolveAdmissionHardwareProfile(inventory, nvidiaSmiMib, ram?.TotalBytesAsLong ?? 0);
        return RoutingFitObservation.Capture(hardware, ram, inventory);
    }

    internal RoutingFitBudget BuildRoutingFitBudget(string path, RoutingFitObservation observation) =>
        observation.WithRamBudget(GetCurrentSystemRamBudgetBytes(path, observation.Ram));

    internal static HardwareFitEstimate? EstimateRoutingFit(string path, long sizeBytes, RoutingFitBudget budget) =>
        budget.CanEstimate ? BuildHardwareFitEstimate(path, sizeBytes, budget.CapacityMib) : null;

    /// <summary>
    /// A single live OS RAM sample for one Corporate AUTO routing pass. This never reads
    /// per-model GPU telemetry and does not mutate profiles, roles or external processes.
    /// </summary>
    internal SystemRamSnapshot? SampleCorporateAutoRam() => TryGetSystemRamSnapshot();

    /// <summary>
    /// Corporate AUTO scores candidates against present CPU launch headroom, not just
    /// installed RAM. The stable EstimateHardwareFitAsync capacity hint stays unchanged
    /// for Model Hub/manual preflight. The process manager still checks live RAM again
    /// immediately before spawning llama-server, protecting against changing workloads.
    /// </summary>
    internal HardwareFitEstimate? EstimateCorporateAutoFit(string path, SystemRamSnapshot? snapshot)
    {
        if (snapshot?.IsValid != true) return null;
        try
        {
            double profileLimit = ExecutionProfileStore.Current.Get(path).Effective.Budget.MaxSystemRamPercent;
            CorporateCpuMemoryPlanner.Plan adaptive = CorporateCpuMemoryPlanner.ForModel(
                path, snapshot, profileLimit, GetReclaimableTextWorkingSetBytes());
            // AUTO scores the model using the same bounded 4K/3K/2K choice
            // used immediately before the real CPU launch. The caller still
            // reruns this after stopping PaRuX-owned outgoing text.
            return CorporateCpuMemoryPlanner.ToPreflightEstimate(adaptive, snapshot, profileLimit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<HardwareFitEstimate?> EstimateHardwareFitForAdmissionAsync(string path, CancellationToken ct)
    {
        // The Corporate package uses the bundled CPU llama-server with an adaptive
        // context. Never evaluate its final gate with the 32K GPU context estimator.
        // This sample occurs after the text-transition writer is acquired; the process
        // manager independently rechecks RAM after the old model has stopped.
        if (CorporateMode.IsActive)
            return EstimateCorporateAutoFit(path, TryGetSystemRamSnapshot());

        long sizeBytes;
        try { sizeBytes = new FileInfo(path).Length; }
        catch { return null; }

        SystemRamSnapshot? ramSnapshot = TryGetSystemRamSnapshot();
        GpuInventoryStatus inventory = _process.InventoryProbe();
        int nvidiaSmiMib = await _process.GetVramMibAsync(ct).ConfigureAwait(false);
        RuntimeHardwareProfile hardware = ResolveAdmissionHardwareProfile(
            inventory, nvidiaSmiMib, ramSnapshot?.TotalBytesAsLong ?? 0);
        return await EstimateHardwareFitForAdmissionAsync(path, hardware, ramSnapshot, ct).ConfigureAwait(false);
    }

    internal static RuntimeManagerStatus BuildAdmissionHardwareStatus(int vramMib, long ramTotalBytes)
    {
        return new RuntimeManagerStatus
        {
            VramTotalMib = Math.Max(0, vramMib),
            RamTotalBytes = Math.Max(0, ramTotalBytes),
            Backends = new List<RuntimeBackendStatus>
            {
                new()
                {
                    Backend = "text-cuda",
                    Installed = File.Exists(Path.Combine(LocalAiPaths.RuntimeCudaPath, LocalAiPaths.LlamaServerExecutable))
                },
                new()
                {
                    Backend = "text-vulkan",
                    Installed = File.Exists(Path.Combine(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.LlamaServerExecutable))
                }
            }
        };
    }

    internal static RuntimeHardwareProfile ResolveAdmissionHardwareProfile(
        GpuInventoryStatus inventory, int nvidiaSmiMib, long systemRamBytes)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        TextLaunchTier tier = TextLaunchTierSelector.Select(inventory, nvidiaSmiMib);
        int tierVramMib = (int)Math.Clamp(tier.VramMib, 0, int.MaxValue);
        RuntimeManagerStatus status = BuildAdmissionHardwareStatus(tierVramMib, systemRamBytes);
        return RuntimeHardwareProfileResolver.Resolve(status, inventory, systemRamBytes, tier);
    }

    internal async Task<HardwareFitEstimate?> EstimateHardwareFitForAdmissionAsync(
        string path,
        RuntimeHardwareProfile hardware,
        SystemRamSnapshot? ramSnapshot,
        CancellationToken ct)
    {
        long sizeBytes;
        try { sizeBytes = new FileInfo(path).Length; }
        catch { return null; }

        GpuPerformanceTelemetrySnapshot? gpuSnapshot = null;
        if (hardware.AcceleratorEligible
            && !hardware.UsesSharedSystemMemoryAsPrimary
            && (string.Equals(hardware.Vendor, "nvidia", StringComparison.OrdinalIgnoreCase)
                || string.Equals(hardware.Vendor, "nvidia-legacy", StringComparison.OrdinalIgnoreCase)))
        {
            gpuSnapshot = await _gpuTelemetryProvider.GetSnapshotAsync(ct).ConfigureAwait(false);
        }

        return EstimateHardwareFitFromSnapshot(path, sizeBytes, hardware, ramSnapshot, gpuSnapshot, DateTime.UtcNow);
    }

    internal HardwareFitEstimate? EstimateHardwareFitFromSnapshot(
        string path,
        RuntimeHardwareProfile hardware,
        SystemRamSnapshot? ramSnapshot,
        GpuPerformanceTelemetrySnapshot? gpuSnapshot,
        DateTime nowUtc)
    {
        long sizeBytes;
        try { sizeBytes = new FileInfo(path).Length; }
        catch { return null; }

        return EstimateHardwareFitFromSnapshot(path, sizeBytes, hardware, ramSnapshot, gpuSnapshot, nowUtc);
    }

    private HardwareFitEstimate? EstimateHardwareFitFromSnapshot(
        string path,
        long sizeBytes,
        RuntimeHardwareProfile hardware,
        SystemRamSnapshot? ramSnapshot,
        GpuPerformanceTelemetrySnapshot? gpuSnapshot,
        DateTime nowUtc)
    {

        long availableRamBytes = GetCurrentSystemRamBudgetBytes(path, ramSnapshot);
        long availableGpuBytes = RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(hardware, gpuSnapshot, nowUtc);
        if (hardware.UsesSharedSystemMemoryAsPrimary)
        {
            availableRamBytes = Math.Min(availableRamBytes, hardware.SharedSystemMemoryLimitBytes);
            availableRamBytes = Math.Min(availableRamBytes, hardware.UsableSystemRamBytes);
        }
        double availableMib = (availableGpuBytes + availableRamBytes) / 1024d / 1024d;
        if (ramSnapshot?.IsValid != true && availableGpuBytes <= 0) return null;

        return BuildHardwareFitEstimate(path, sizeBytes, availableMib);
    }

    /// <summary>Smallest window the fit estimate will consider when it mirrors the launch planner's reduction ladder.</summary>
    private const long ReducedContextFloorTokens = 4096;

    private static HardwareFitEstimate BuildHardwareFitEstimate(string path, long sizeBytes, double availableMib)
    {
        GgufModelInfo model = GgufMetadataReader.Read(path);
        long contextLength = ResolveLaunchContextLength(model);
        string cacheType = ResolveLaunchCacheType(path);
        long? kvBytes = contextLength > 0 ? KvCacheSizeEstimator.Estimate(model, contextLength, cacheType, cacheType) : null;
        double weightsMib = sizeBytes / 1024.0 / 1024.0;
        double? kvMib = kvBytes.HasValue ? kvBytes.Value / 1024.0 / 1024.0 : null;
        double neededMib = kvMib.HasValue
            ? weightsMib + kvMib.Value + RuntimeReserveMib
            : weightsMib * VramOverheadFactor;
        // The launch planner lowers the context window (halving, never a user-chosen one) before it gives up, so a model is
        // admissible when ANY window of that ladder fits, not only the full one. Judging only the full window refused a
        // 4B model on a 16 GB PC (needs 5.6 GiB at 32K, 3.5 GiB available) that the launch itself would have started at 8K.
        if (neededMib > availableMib && kvBytes.HasValue && ContextPreferenceStore.Get(path) is not { ContextLength: > 0 })
        {
            long reducedContext = contextLength;
            for (int step = 0; step < 3; step++)
            {
                reducedContext = reducedContext / 2 / 1024 * 1024;
                if (reducedContext < ReducedContextFloorTokens) break;
                long? reducedKv = KvCacheSizeEstimator.Estimate(model, reducedContext, cacheType, cacheType);
                if (reducedKv is not { } rkv) break;
                double reducedKvMib = rkv / 1024.0 / 1024.0;
                double reducedNeeded = weightsMib + reducedKvMib + RuntimeReserveMib;
                if (reducedNeeded <= availableMib)
                    return new HardwareFitEstimate(true, reducedNeeded, availableMib, reducedKvMib, reducedContext);
            }
        }
        return new HardwareFitEstimate(neededMib <= availableMib, neededMib, availableMib, kvMib, kvMib.HasValue ? contextLength : null);
    }

    internal static double EstimateAdmissionMemoryMib(int dedicatedVramMib, long totalRamBytes,
        double? usedRamPercent, double budgetPercent, long reclaimableBytes = 0)
    {
        double totalMib = totalRamBytes / 1024d / 1024d;
        double headroom = usedRamPercent.HasValue
            ? totalMib * (budgetPercent - usedRamPercent.Value) / 100d + Math.Max(0, reclaimableBytes) / 1024d / 1024d
            : totalMib * budgetPercent / 100d;
        return Math.Max(0, dedicatedVramMib) + Math.Clamp(headroom, 0, totalMib * budgetPercent / 100d);
    }

    internal long GetCurrentSystemRamBudgetBytes(string modelPath, SystemRamSnapshot? snapshot)
    {
        double maxSystemRamPercent = ExecutionProfileStore.Current.Get(modelPath)
            .Effective.Budget.MaxSystemRamPercent;
        // Corporate admits by commit headroom and a physical working floor, not by the free-memory counter alone
        // (which excludes trimmable working sets of idle applications); strict profile ceilings are still honored.
        if (CorporateMode.IsActive)
            return RuntimeMemoryBudget.CalculateCorporateAdmissibleBytes(
                snapshot, maxSystemRamPercent, GetReclaimableTextWorkingSetBytes());
        return RuntimeMemoryBudget.CalculateAvailableSystemRamBytes(
            snapshot, maxSystemRamPercent, GetReclaimableTextWorkingSetBytes());
    }

    /// <summary>
    /// The only managed entry point for arbitrary model swaps. It verifies the caller's actual
    /// exclusive lease, drains coordinated readers, direct llama slots and alternative engines,
    /// then samples fit immediately before the process manager is asked to replace its resident.
    /// </summary>
    internal async Task<RuntimeLoadResult> StartArbitraryTextModelWithinLeaseAsync(
        MediaExecutionCoordinator.Lease? transition,
        string path,
        string label,
        string profilePrefix,
        IReadOnlyList<string>? adapterPaths,
        string? role,
        bool persistRoleAssignment,
        CancellationToken ct)
    {
        RuntimeLoadResult? incompatible = await PrepareAndCheckTextModelStartAsync(
            transition, path, role ?? label, ct).ConfigureAwait(false);
        if (incompatible != null) return incompatible;

        if (persistRoleAssignment && role != null)
        {
            // persistRoleAssignment is true only for an explicit "make this the model for the role from now on"
            // request, so it is a user choice (origin: user) and will pin automatic recommendation.
            try { LocalAiPaths.SetRoleOverride(role, path); }
            catch (ManualSelectionGateBusyException ex)
            {
                return new RuntimeLoadResult { Success = false, Role = role, ModelPath = path, Message = ex.Code };
            }
            catch (InvalidDataException ex)
            {
                return new RuntimeLoadResult { Success = false, Role = role, ModelPath = path, Message = ex.Message };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new RuntimeLoadResult { Success = false, Role = role, ModelPath = path,
                    Message = "The role assignment could not be saved (" + ex.GetType().Name + "); the model was not loaded and your previous assignment is unchanged." };
            }
        }

        LocalAiProcessManager.RuntimeResult result = await _process.StartArbitraryTextModelAsync(
            path, label, profilePrefix, adapterPaths, ct).ConfigureAwait(false);
        if (result.Success && role != null) WriteActiveRole(role);
        return new RuntimeLoadResult
        {
            Success = result.Success,
            Message = result.Message,
            Role = role ?? label,
            ModelPath = path
        };
    }

    private long GetReclaimableTextWorkingSetBytes()
    {
        try
        {
            if (_process.GetTextProcessId() is not int pid) return 0;
            using Process resident = Process.GetProcessById(pid);
            return Math.Max(0, ProcessWorkingSet.Read(resident));
        }
        catch { return 0; }
    }

    private async Task<RuntimeLoadResult> LoadTextRoleCoreAsync(
        string normalizedRole,
        string path,
        bool persistRoleAssignment,
        bool useRequestedModelPath,
        MediaExecutionCoordinator.Lease transition,
        CancellationToken ct,
        bool allowSmallFallback = false)
    {
        string? adapterPath = LocalAiPaths.GetRoleAdapter(normalizedRole);
        if (adapterPath != null || normalizedRole is not ("standard" or "uncensored"))
        {
            return await StartArbitraryTextModelWithinLeaseAsync(
                transition,
                path,
                RoleDisplayLabel(normalizedRole),
                "Role: ",
                adapterPath == null ? null : new[] { adapterPath },
                normalizedRole,
                persistRoleAssignment,
                ct).ConfigureAwait(false);
        }

        // EnsureRoleLoaded follows the active profile's normal hardware fallback (the small model
        // on hosts without a heavy GPU). An explicit Managed Model Library load instead pins the
        // user's requested GGUF, regardless of whether that assignment is persisted.
        string launchPath = CorporateMode.IsActive || useRequestedModelPath || await _process.HasHeavyGpuAsync(ct).ConfigureAwait(false)
            ? path
            : LocalAiPaths.SmallModel;

        // Built-in Standard/Uncensored launch through the profile action, but use the same lease,
        // direct-slot drain and current-resource admission boundary as arbitrary model swaps.
        RuntimeLoadResult? incompatible = await PrepareAndCheckTextModelStartAsync(
            transition, launchPath, normalizedRole, ct).ConfigureAwait(false);
        if (CheckTextRoleLease(transition, launchPath, normalizedRole, ct) is { } admissionLost)
            return admissionLost;
        CorporateFallbackNotice? smallNotice = null;
        double fallbackAvailableMib = 0;
        if (incompatible != null && allowSmallFallback && normalizedRole == "standard" && !persistRoleAssignment)
        {
            // The package default does not fit the memory available now and nobody asked for it by name: try the smaller bundled
            // models the manifest lists (bounded, largest first), each through the same admission as any other model.
            string defaultPath = launchPath;
            IReadOnlyList<string> alternates = await CorporateSmallModelFallback.ResolveForCurrentPackageAsync(
                defaultPath, p => File.Exists(p) && LooksLikeValidGguf(p), ct).ConfigureAwait(false);
            if (CheckTextRoleLease(transition, defaultPath, normalizedRole, ct) is { } resolutionLost)
                return resolutionLost;
            CorporateSmallModelFallback.Selection chosen = await CorporateSmallModelFallback.ChooseAsync(alternates,
                async alt => CheckTextRoleLease(transition, alt, normalizedRole, ct) is null &&
                    await CheckHardwareCompatibilityAsync(alt, normalizedRole, ct).ConfigureAwait(false) is null, ct)
                .ConfigureAwait(false);
            if (CheckTextRoleLease(transition, defaultPath, normalizedRole, ct) is { } choiceLost)
                return choiceLost;
            if (chosen.ModelPath is null)
            {
                CorporateSmallModelFallback.Memory.Shared.Forget();
                CorporateSmallModelFallback.ClearPublished();
                return chosen.Tried.Count == 0 ? incompatible
                    : new RuntimeLoadResult
                    {
                        Success = false, Role = incompatible.Role, ModelPath = incompatible.ModelPath,
                        Message = CorporateSmallModelFallback.AppendNoSmallModelFits(incompatible.Message, chosen.Tried)
                    };
            }
            HardwareFitEstimate? defaultFit = await EstimateHardwareFitForAdmissionAsync(defaultPath, ct).ConfigureAwait(false);
            smallNotice = CorporateSmallModelFallback.BuildNotice(defaultPath, chosen.ModelPath,
                defaultFit?.NeededMib ?? 0, defaultFit?.AvailableMib ?? 0);
            fallbackAvailableMib = defaultFit?.AvailableMib ?? 0;
            launchPath = chosen.ModelPath;
            incompatible = null;
        }
        if (incompatible != null) return incompatible;
        if (CheckTextRoleLease(transition, launchPath, normalizedRole, ct) is { } launchLost)
            return launchLost;
        if (persistRoleAssignment)
        {
            try { LocalAiPaths.SetRoleOverride(normalizedRole, path); }
            catch (ManualSelectionGateBusyException ex)
            {
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, ModelPath = path, Message = ex.Code };
            }
            catch (InvalidDataException ex)
            {
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, ModelPath = path, Message = ex.Message };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new RuntimeLoadResult { Success = false, Role = normalizedRole, ModelPath = path,
                    Message = "The role assignment could not be saved (" + ex.GetType().Name + "); the model was not loaded and your previous assignment is unchanged." };
            }
        }
        if (CheckTextRoleLease(transition, launchPath, normalizedRole, ct) is { } dispatchLost)
            return dispatchLost;
        LocalAiProcessManager.RuntimeResult result = await _process.RunActionAsync(
            normalizedRole == "standard" ? "Standard" : "Uncensored",
            ct, modelPathOverride: launchPath).ConfigureAwait(false);
        if (result.Success) WriteActiveRole(normalizedRole);
        if (smallNotice is not null)
        {
            if (!result.Success)
            {
                CorporateSmallModelFallback.Memory.Shared.Forget();
                CorporateSmallModelFallback.ClearPublished();
            }
            else if (CorporateSmallModelFallback.CommitReadyLaunch(smallNotice, fallbackAvailableMib, result.Success, ct)
                && !result.Message.Contains(smallNotice.English, StringComparison.Ordinal))
                result = new LocalAiProcessManager.RuntimeResult(true, result.Message + " " + smallNotice.Combined);
        }
        return new RuntimeLoadResult { Success = result.Success, Message = result.Message, Role = normalizedRole, ModelPath = launchPath };
    }

    private static RuntimeLoadResult? CheckTextRoleLease(MediaExecutionCoordinator.Lease transition,
        string path, string role, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return MediaExecutionCoordinator.Current.IsCurrentMediaWriter(transition, "text-")
            ? null
            : new RuntimeLoadResult
            {
                Success = false,
                Role = role,
                ModelPath = path,
                Message = "The exclusive text-runtime lease is no longer active. No model was started."
            };
    }

    private async Task<RuntimeLoadResult?> PrepareAndCheckTextModelStartAsync(
        MediaExecutionCoordinator.Lease? transition,
        string path,
        string role,
        CancellationToken ct)
    {
        MediaExecutionCoordinator coordinator = MediaExecutionCoordinator.Current;
        if (!coordinator.IsCurrentMediaWriter(transition, "text-"))
        {
            return new RuntimeLoadResult
            {
                Success = false,
                Role = role,
                ModelPath = path,
                Message = "Model admission requires this caller's active exclusive text-runtime lease."
            };
        }

        await PrepareExclusiveTextTransitionAsync(ct).ConfigureAwait(false);
        if (!coordinator.IsCurrentMediaWriter(transition, "text-"))
        {
            return new RuntimeLoadResult
            {
                Success = false,
                Role = role,
                ModelPath = path,
                Message = "The exclusive text-runtime lease was lost before model admission."
            };
        }

        // This is the exclusive load preflight. A measured Corporate refusal here can prevent the final
        // launcher from ever reaching its own recovery pass; give this same model one safe reread first.
        return await CheckHardwareCompatibilityAsync(path, role, ct, allowCorporatePreflightReclaim: true).ConfigureAwait(false);
    }

    private async Task PrepareExclusiveTextTransitionAsync(CancellationToken ct)
    {
        MediaExecutionCoordinator.Status scheduling = MediaExecutionCoordinator.Current.Snapshot();
        int externalReaders = scheduling.ActiveTextReaders - MediaExecutionCoordinator.ContextOwnedReaders;
        if (scheduling.ActiveOwner == null || externalReaders != 0)
            throw new InvalidOperationException("Text model transition requires an exclusive GPU writer with all coordinated readers drained.");

        await _process.WaitForIdleAsync(ct).ConfigureAwait(false);
        LocalInferenceEngineCoordinator? alternative = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (alternative != null)
        {
            await alternative.WaitForAlternativeEnginesIdleAsync(ct).ConfigureAwait(false);
            await alternative.StopAlternativeEnginesAsync(ct).ConfigureAwait(false);
        }
        // Protect local/LAN clients that speak to llama-server directly and therefore do not own
        // a PaRuX reader lease. Unknown slot state is a hard failure, never permission to stop.
        await TextInferenceQuiescence.WaitForIdleAsync(TextTransitionDrainTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The active role label alone is not proof that the role's assigned model is resident: an
    /// exact candidate load (or a reassignment of the role) leaves the label in place while a
    /// different file serves. Reusing it would answer with the wrong model and report the assigned
    /// path. When the resident path is known it must equal the assignment.
    /// </summary>
    internal static bool ActiveRoleResidentMatchesAssignment(
        string? activeRole, string? activeModelPath, string normalizedRole, string? assignedPath, bool healthyTextBackend)
    {
        if (!healthyTextBackend || activeRole == null
            || !string.Equals(activeRole, normalizedRole, StringComparison.OrdinalIgnoreCase))
            return false;
        return activeModelPath == null || assignedPath == null || PathsEqualLocal(activeModelPath, assignedPath);
    }

    private async Task<bool> IsRoleActiveAsync(string normalizedRole, CancellationToken ct)
    {
        TextRuntimeResidency status = await GetTextResidencyAsync(ct).ConfigureAwait(false);
        string? assignedPath = LocalAiPaths.GetRoleModelPathOrNull(normalizedRole);
        bool healthyText = status.Healthy;
        if (ActiveRoleResidentMatchesAssignment(status.ActiveRole, status.ActiveModelPath, normalizedRole, assignedPath, healthyText))
            return true;

        if (assignedPath != null && status.ActiveModelPath != null
            && PathsEqualLocal(status.ActiveModelPath, assignedPath)
            && status.Healthy)
        {
            WriteActiveRole(normalizedRole);
            return true;
        }
        return false;
    }

    private async Task<bool> IsExactCandidateActiveAsync(string normalizedRole, string filePath, CancellationToken ct)
    {
        TextRuntimeResidency status = await GetTextResidencyAsync(ct).ConfigureAwait(false);
        if (status.ActiveModelPath != null
            && PathsEqualLocal(status.ActiveModelPath, filePath)
            && status.Healthy)
        {
            if (status.ActiveRole == null || !string.Equals(status.ActiveRole, normalizedRole, StringComparison.OrdinalIgnoreCase))
            {
                WriteActiveRole(normalizedRole);
            }
            return true;
        }
        return false;
    }

    private async Task<RuntimeLoadResult> EnsureMediaRoleLoadedAsync(string role, CancellationToken ct)
    {
        if (!MediaRoleToCheckpointType.TryGetValue(role, out string? checkpointType))
            return new RuntimeLoadResult { Success = false, Role = role, Message = "Unknown media role." };
        // The checkpoint the next job will load (override or template default), not the first file alphabetically.
        string checkpointFile = MediaCheckpointResolution.Resolve(checkpointType).File;
        if (await _process.IsMediaHealthyAsync(ct).ConfigureAwait(false))
            return new RuntimeLoadResult { Success = true, Role = role, ModelPath = checkpointFile, Message = "Already loaded (reused, no swap)." };

        await using MediaExecutionCoordinator.Lease transition = await MediaExecutionCoordinator.Current
            .AcquireAsync(MediaIdleReleaseService.MediaRoleTransitionPrefix + role, ct).ConfigureAwait(false);
        await _process.WaitForIdleAsync(ct).ConfigureAwait(false);
        LocalInferenceEngineCoordinator? alternative = LocalInferenceEngineSharedServices.TryGetCoordinator();
        if (alternative != null)
        {
            await alternative.WaitForAlternativeEnginesIdleAsync(ct).ConfigureAwait(false);
            await alternative.StopAlternativeEnginesAsync(ct).ConfigureAwait(false);
        }
        await TextInferenceQuiescence.WaitForIdleAsync(TextTransitionDrainTimeout, ct).ConfigureAwait(false);
        if (await _process.IsMediaHealthyAsync(ct).ConfigureAwait(false))
            return new RuntimeLoadResult { Success = true, Role = role, ModelPath = checkpointFile, Message = "Already loaded after transition wait." };
        ClearActiveRole();
        LocalAiProcessManager.RuntimeResult result = await _process.StartMediaAsync(ct, explicitOwnerStart: false,
            attestedReplacement: MediaExecutionCoordinator.Current.ObserveOwnedMediaReplacement(transition)).ConfigureAwait(false);
        return new RuntimeLoadResult { Success = result.Success, Role = role, ModelPath = checkpointFile, Message = result.Message };
    }

    internal async Task<RuntimeLoadResult?> CheckHardwareCompatibilityAsync(string path, string role, CancellationToken ct,
        bool allowCorporatePreflightReclaim = false)
    {
        HardwareFitEstimate? fit = await EstimateHardwareFitForAdmissionAsync(path, ct).ConfigureAwait(false);
        if (allowCorporatePreflightReclaim && CorporateMode.IsActive)
        {
            fit = await CorporateMemoryPreflightRecovery.RetryOnceAsync(fit,
                static () => Knowledge.KnowledgeContextProvider.Current?.ReleaseIdleRetrievalModelsForMemoryPressure() ?? 0,
                token => EstimateHardwareFitForAdmissionAsync(path, token), ct).ConfigureAwait(false);
        }
        bool resident = _process.GetTextProcessId() != null;
        if (fit is { Compatible: false } && resident && !CorporateMode.IsActive)
            fit = ApplyResidentCredit(fit, await ResolveAdmissionHardwareAsync(ct).ConfigureAwait(false),
                path, _process.GetActiveTextModelPath());
        return CreateHardwareCompatibilityFailure(path, role, fit, fit?.Compatible != true && resident);
    }

    private async Task<RuntimeHardwareProfile> ResolveAdmissionHardwareAsync(CancellationToken ct)
    {
        SystemRamSnapshot? ramSnapshot = TryGetSystemRamSnapshot();
        int vramMib = await _process.GetVramMibAsync(ct).ConfigureAwait(false);
        RuntimeManagerStatus hardwareStatus = BuildAdmissionHardwareStatus(vramMib, ramSnapshot?.TotalBytesAsLong ?? 0);
        return RuntimeHardwareProfileResolver.Resolve(hardwareStatus, ramSnapshot?.TotalBytesAsLong ?? 0);
    }

    /// <summary>
    /// Credits the resident footprint only when its weights sit in dedicated accelerator memory, the one case
    /// where the live free-VRAM reading leaves them out. Weights in system RAM (CPU-only hosts, or a
    /// shared-memory iGPU as primary) are already handed back to the RAM budget through its resident
    /// working-set term, so crediting their footprint as well counted the same bytes twice.
    /// </summary>
    internal static HardwareFitEstimate ApplyResidentCredit(
        HardwareFitEstimate fit, RuntimeHardwareProfile hardware, string requestedPath, string? residentPath) =>
        ResidentWeightsOccupyAccelerator(hardware) ? CreditResidentTextModel(fit, requestedPath, residentPath) : fit;

    internal static bool ResidentWeightsOccupyAccelerator(RuntimeHardwareProfile hardware) =>
        hardware.AcceleratorEligible && !hardware.UsesSharedSystemMemoryAsPrimary;

    /// <summary>
    /// Live free VRAM is measured while PaRuX's own resident text model is still loaded, yet every
    /// text launch path stops that llama-server before starting the next one. Counting its memory
    /// as unavailable refused every swap between two large models (live: a Workflow planner task
    /// failed "needs 15.2 GB, only 12.5 GB available" while PaRuX's own 27B held the rest). Credit
    /// the resident model's footprint, estimated exactly as its own admission was, back to the
    /// budget; other processes' allocations stay excluded.
    /// </summary>
    internal static HardwareFitEstimate CreditResidentTextModel(HardwareFitEstimate fit, string requestedPath, string? residentPath)
    {
        if (string.IsNullOrWhiteSpace(residentPath) || !File.Exists(residentPath)) return fit;
        try
        {
            if (string.Equals(Path.GetFullPath(residentPath), Path.GetFullPath(requestedPath), StringComparison.OrdinalIgnoreCase))
                return fit;
            HardwareFitEstimate residentFootprint = BuildHardwareFitEstimate(residentPath, new FileInfo(residentPath).Length, 0);
            double available = fit.AvailableMib + residentFootprint.NeededMib;
            return fit with { AvailableMib = available, Compatible = fit.NeededMib <= available };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return fit;
        }
    }

    internal async Task<RuntimeLoadResult?> CheckHardwareCompatibilityQuickAsync(string path, string role, CancellationToken ct)
    {
        HardwareFitEstimate? fit = await EstimateHardwareFitAsync(path, ct).ConfigureAwait(false);
        return CreateHardwareCompatibilityFailure(path, role, fit,
            fit?.Compatible != true && _process.GetTextProcessId() != null);
    }

    private static RuntimeLoadResult? CreateHardwareCompatibilityFailure(
        string path, string role, HardwareFitEstimate? fit, bool residentTextRuntime)
    {
        if (fit?.Compatible == true) return null;
        if (CorporateMode.IsActive)
        {
            return new RuntimeLoadResult
            {
                Success = false,
                Role = role,
                ModelPath = path,
                Message = CorporateMemoryMessages.PreflightFailure(fit)
            };
        }
        if (fit == null)
            return new RuntimeLoadResult
            {
                Success = false,
                Role = role,
                ModelPath = path,
                Message = "Current RAM/VRAM capacity could not be measured; model load was refused."
                    + (residentTextRuntime ? " Stop the active text model in Runtime Manager and retry if this is a model swap." : string.Empty)
            };
        string swapGuidance = residentTextRuntime
            ? " PaRuX keeps the running model loaded because it cannot safely distinguish its VRAM from allocations made by other GPU processes. Stop the active model in Runtime Manager and retry to check the freed capacity."
            : string.Empty;
        return new RuntimeLoadResult
        {
            Success = false,
            Role = role,
            ModelPath = path,
            Message = string.Format(Inv, "This model needs an estimated {0:F1} GB but this machine has only ", fit.NeededMib / 1024d)
                + string.Format(Inv, "{0:F1} GB of VRAM+RAM available - incompatible with this hardware.", fit.AvailableMib / 1024d)
                + (fit.KvCacheMib.HasValue
                    ? string.Format(Inv, " That includes {0:F1} GB of KV cache at {1:N0} tokens of context.", fit.KvCacheMib.Value / 1024d, fit.AssumedContextLength)
                    : string.Empty)
                + swapGuidance
        };
    }

    private static RuntimeBackendStatus DescribeLlamaBackend(
        string name, string runtimePath, int? textPid, bool textHealthy, bool inProcessManaged = false)
    {
        string exe = Path.Combine(runtimePath, LocalAiPaths.LlamaServerExecutable);
        bool running = inProcessManaged || textPid != null && ProcessRunsFrom(textPid.Value, runtimePath);
        return new RuntimeBackendStatus { Backend = name, Installed = File.Exists(exe), Version = TryGetFileVersion(exe), Running = running, Healthy = running && textHealthy, ProcessId = running ? textPid : null };
    }

    private static bool ProcessRunsFrom(int pid, string runtimePath)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            string? modulePath = process.MainModule?.FileName;
            return modulePath != null && Path.GetFullPath(modulePath).StartsWith(Path.GetFullPath(runtimePath), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string? TryGetFileVersion(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return null;
            string? version = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch { return null; }
    }

    private SystemRamSnapshot? TryGetSystemRamSnapshot()
    {
        try { return _ramSnapshotProvider.TryGetSnapshot(); }
        catch { return null; }
    }

    private static bool LooksLikeValidGguf(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            if (stream.Length < 4) return false;
            Span<byte> header = stackalloc byte[4];
            int read = stream.Read(header);
            return read == 4 && header[0] == 'G' && header[1] == 'G' && header[2] == 'U' && header[3] == 'F';
        }
        catch { return false; }
    }

    internal static string RoleDisplayLabel(string role) => role.Length == 0 ? role : char.ToUpperInvariant(role[0]) + role[1..];

    private static string ResolveLaunchCacheType(string modelPath)
    {
        ContextPreferenceStore.ContextPreference? preference = ContextPreferenceStore.Get(modelPath);
        return preference != null && !string.IsNullOrWhiteSpace(preference.CacheType) ? preference.CacheType : LaunchCacheType;
    }

    private static long ResolveLaunchContextLength(GgufModelInfo model)
    {
        ContextPreferenceStore.ContextPreference? preference = ContextPreferenceStore.Get(model.FilePath ?? string.Empty);
        if (preference != null && preference.ContextLength > 0) return preference.ContextLength;
        long declared = model.ContextLength ?? 0;
        return declared <= 0 ? 0 : Math.Min(declared, DefaultLaunchContextLength);
    }

    // Read on every chat turn by the warm-route check; a stat replaces the open/read/close while the file is unchanged.
    private static readonly StampedTextFileCache ActiveRoleCache = new();
    private static readonly StampedTextFileCache ActiveModelPathCache = new();

    private static string? ReadActiveRoleRaw() => ActiveRoleCache.Read(LocalAiPaths.ActiveRoleFile);

    private static string? ReadActiveModelPathRaw() => ActiveModelPathCache.Read(LocalAiPaths.ActiveModelPathFile);

    private static void WriteActiveRole(string role)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalAiPaths.ActiveRoleFile)!);
        File.WriteAllText(LocalAiPaths.ActiveRoleFile, role);
    }

    private static void ClearActiveRole()
    {
        try { File.Delete(LocalAiPaths.ActiveRoleFile); } catch { }
        try { File.Delete(LocalAiPaths.ActiveModelPathFile); } catch { }
    }

    private static bool PathsEqualLocal(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static readonly Dictionary<string, string> MediaRoleToCheckpointType = new()
    {
        ["image"] = "image",
        ["image_edit"] = "edit",
        ["video"] = "video"
    };
}

/// <summary>Hot-path view of the managed text runtime (see RuntimeManagerService.GetTextResidencyAsync).</summary>
internal sealed record TextRuntimeResidency(
    bool Resident, bool Healthy, string? ActiveRole, string? ActiveModelPath, bool GpuDetected, bool GamingActive);
