using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Current host/runtime attestation for one text backend, in evidence-identity form.</summary>
internal sealed record CandidateLaunchHost(string Backend, string HardwareFingerprint, string RuntimeFingerprint,
    string BinaryFingerprint)
{
    // A boot-scoped observation for one review, never a proof/ledger field.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? AdapterObservation { get; init; }
}

internal static class CandidateLaunchHostAttestation
{
    /// <summary>
    /// Attests the hardware (hw2), runtime tag and runtime dependency bytes (rtv2) for
    /// <paramref name="backend"/>. Returns null when any part is unavailable: an identity that cannot
    /// distinguish a driver/OS/runtime change is never used as evidence or admission identity.
    /// Hashes runtime files (cached by file identity), never model files; not for the request hot path.
    /// </summary>
    internal static Task<CandidateLaunchHost?> CaptureAsync(string backend, string expectedExecutable,
        CancellationToken cancellationToken, GpuInventoryStatus? initialInventory = null, bool shortlistContinuity = false)
    {
        var inventory = new GpuInventoryService();
        return CaptureForSelectionAsync(backend, expectedExecutable,
            () => backend switch
            {
                "text-cuda" => LocalAiPaths.RuntimeCudaPath,
                "text-vulkan" => LocalAiPaths.RuntimeVulkanPath,
                _ => null
            },
            () =>
            {
                GpuInventoryStatus status = initialInventory ?? inventory.GetStatus();
                initialInventory = null;
                HostEvaluationFacts facts = HostEvaluationFacts.Current();
                return shortlistContinuity
                    ? EvaluationHardwareFingerprint.BuildForShortlist(status, facts, backend, requireDxgi: OperatingSystem.IsWindows())
                    : EvaluationHardwareFingerprint.Build(status, facts, backend);
            },
            RuntimeDependencyFingerprint.ComputeWithExecutableAsync, cancellationToken);
    }

    private sealed record RuntimeSelection(string Directory, string Executable, string BuildTag);

    internal static async Task<CandidateLaunchHost?> CaptureForSelectionAsync(string backend, string expectedExecutable,
        Func<string?> readSelectedDirectory, Func<EvaluationHardwareAttestation> readHardware,
        Func<string, string, CancellationToken, Task<string>> readDependencyManifest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (backend is not ("text-cuda" or "text-vulkan")) return null;
        try
        {
            RuntimeSelection? start = Observe(backend, readSelectedDirectory());
            if (start is null || !CandidateLaunchScope.SamePath(start.Executable, expectedExecutable)) return null;
            EvaluationHardwareAttestation hardware = readHardware();
            if (!hardware.Complete) return null;
            string dependencies = await readDependencyManifest(start.Directory, start.Executable, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // The manifest read may span an eGPU or driver change. A prior hardware
            // digest must not certify dependencies observed across that change.
            EvaluationHardwareAttestation afterHardware = readHardware();
            cancellationToken.ThrowIfCancellationRequested();
            if (!afterHardware.Complete || afterHardware.Fingerprint != hardware.Fingerprint
                || afterHardware.AdapterObservation != hardware.AdapterObservation) return null;
            RuntimeSelection? end = Observe(backend, readSelectedDirectory());
            if (end is null || !CandidateLaunchScope.SamePath(start.Executable, end.Executable)
                || start.BuildTag != end.BuildTag) return null;
            return new CandidateLaunchHost(backend, hardware.Fingerprint, backend + ":" + start.BuildTag,
                dependencies) { AdapterObservation = hardware.AdapterObservation };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // An unobservable/incomplete manifest or path is not a comparable host identity.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static RuntimeSelection? Observe(string backend, string? selectedDirectory)
    {
        if (string.IsNullOrWhiteSpace(selectedDirectory)) return null;
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedDirectory));
        string leaf = Path.GetFileName(directory);
        if (!LocalAiPaths.TryParseRuntimeFolder(backend, leaf, out string? tag, out string? toolkit)
            || tag is not { Length: > 0 and <= 64 } || tag.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            || LocalAiPaths.RuntimeFolderName(backend, tag, toolkit) != leaf)
            return null;
        return new RuntimeSelection(directory, Path.Combine(directory, LocalAiPaths.LlamaServerExecutable), tag);
    }
}

internal enum CandidateLaunchScopeOutcome
{
    Admissible,
    EvidenceEnvironmentUnavailable,
    EvaluationLaunchNotActual,
    QualityPerformanceLaunchMismatch,
    ActualLaunchUnavailable,
    LaunchModelMismatch,
    LaunchConfigurationMismatch,
    HostAttestationUnavailable,
    BackendMismatch,
    HardwareChanged,
    RuntimeChanged,
    RuntimeDependenciesChanged
}

internal sealed record CandidateLaunchScopeResult(CandidateLaunchScopeOutcome Outcome, string Reason,
    CandidateLaunchAdmission? Admission = null)
{
    internal bool Admissible => Outcome == CandidateLaunchScopeOutcome.Admissible && Admission is not null;
}

/// <summary>
/// The facts an admissible scope check established at one instant. Durable intent requires one, matched
/// against the proof and re-validated against a fresh in-memory fence read inside the store's CAS.
/// </summary>
internal sealed record CandidateLaunchAdmission(string ConfigurationFingerprint, string Backend,
    string HardwareFingerprint, string RuntimeFingerprint, string BinaryFingerprint, string ModelPath,
    DateTime CheckedUtc);

/// <summary>Actual-launch inputs for scope checks, separated so tests can supply exact facts.</summary>
internal interface ICandidateLaunchFenceSource
{
    /// <summary>Synchronous, in-memory: the verified live launch descriptor, or null.</summary>
    TextLaunchDescriptor? ReadVerifiedFence();
    Task<CandidateLaunchHost?> CaptureHostAsync(string backend, CancellationToken cancellationToken);
    /// <summary>The planned exact standard-role launch for a model file (planning only).</summary>
    Task<TextLaunchDescriptorResult> PlanAsync(string modelPath, CancellationToken cancellationToken);
    /// <summary>Synchronous: the live text process (PID + start time verified) serves exactly these model bytes.</summary>
    bool IsLiveExactModel(string modelPath, string expectedSha256);
}

/// <summary>One read-only shortlist identifies the incumbent's actual process publication,
/// not just an interchangeable descriptor. Other consumers retain their own lifecycle rules.</summary>
internal interface ICandidateShortlistLaunchFenceSource : ICandidateLaunchFenceSource
{
    TextLaunchBinding? ReadVerifiedLaunch();
    Task<CandidateLaunchHost?> CaptureHostForLaunchAsync(TextLaunchBinding expected, CancellationToken cancellationToken);
}

internal sealed class ProcessCandidateLaunchFenceSource : ICandidateShortlistLaunchFenceSource
{
    private readonly LocalAiProcessManager _process;

    internal ProcessCandidateLaunchFenceSource(LocalAiProcessManager process) => _process = process;

    public TextLaunchDescriptor? ReadVerifiedFence() => _process.GetVerifiedCurrentTextLaunchDescriptor();

    public TextLaunchBinding? ReadVerifiedLaunch() => _process.GetVerifiedCurrentTextLaunchBinding();

    public async Task<CandidateLaunchHost?> CaptureHostAsync(string backend, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TextLaunchBinding? before = ReadVerifiedLaunch();
        return before is not null && before.Descriptor?.Backend == backend
            ? await CaptureHostForCurrentBindingAsync(before, backend, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public Task<CandidateLaunchHost?> CaptureHostForLaunchAsync(TextLaunchBinding expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return expected.Descriptor?.Backend is { } backend && ReferenceEquals(expected, ReadVerifiedLaunch())
            ? CaptureHostForCurrentBindingAsync(expected, backend, cancellationToken, shortlistContinuity: true)
            : Task.FromResult<CandidateLaunchHost?>(null);
    }

    private async Task<CandidateLaunchHost?> CaptureHostForCurrentBindingAsync(TextLaunchBinding binding, string backend,
        CancellationToken cancellationToken, bool shortlistContinuity = false)
    {
        CandidateLaunchHost? host = await CandidateLaunchHostAttestation.CaptureAsync(backend,
            binding.Identity.ImagePath, cancellationToken, shortlistContinuity: shortlistContinuity).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return host is not null && ReferenceEquals(binding, ReadVerifiedLaunch()) ? host : null;
    }

    public bool IsLiveExactModel(string modelPath, string expectedSha256) =>
        _process.GetTextProcessId() is not null
        && _process.IsActiveTextModelIdentity(true, modelPath, _process.GetActiveTextModelPath(), expectedSha256);

    public Task<TextLaunchDescriptorResult> PlanAsync(string modelPath, CancellationToken cancellationToken) =>
        _process.PlanFreshExactTextLaunchAsync(modelPath,
            RuntimeManagerService.RoleDisplayLabel(CandidateGeneralChatQualitySuite.RouteRole), cancellationToken);
}

/// <summary>
/// The evaluator/AUTO equivalence rule: <b>exact equality only</b>. Evidence is admissible for an
/// actual launch only when its quality and performance runs were both measured under an ld1 launch
/// descriptor, those two descriptors are identical, the actual (or planned) launch has that same
/// descriptor, and the current host hardware, runtime tag and runtime dependency bytes equal the
/// evidence identity. No relaxed "close enough" rule exists: the historical fixed evaluator profile
/// (ctx 2048, one slot, reasoning off) is never equivalent to an AUTO launch, so evidence produced
/// under it disables recommendation admission and the ordinary ranker remains in charge.
/// Pressure, Gaming and STOP are deliberately not part of this static identity; they stay fresh
/// admission checks at the moment of a transition.
/// </summary>
internal static class CandidateLaunchScope
{
    internal static bool IsActualLaunchEvidence(string? qualityConfiguration, string? performanceConfiguration) =>
        TextLaunchDescriptor.IsActualLaunchFingerprint(qualityConfiguration)
        && string.Equals(qualityConfiguration, performanceConfiguration, StringComparison.Ordinal);

    /// <param name="expectedModelPath">The exact managed file the evidence belongs to. The descriptor's
    /// configuration fingerprint excludes the model, so the launch must also be serving this file;
    /// byte identity is a separate exact-identity check owned by the caller.</param>
    internal static CandidateLaunchScopeResult Check(CandidateProofEnvironment? quality,
        CandidateProofEnvironment? performance, TextLaunchDescriptor? launch, string? expectedModelPath,
        CandidateLaunchHost? host)
    {
        if (quality is null || performance is null)
            return Refuse(CandidateLaunchScopeOutcome.EvidenceEnvironmentUnavailable, "evidence_environment_unavailable");
        if (!TextLaunchDescriptor.IsActualLaunchFingerprint(quality.ConfigurationFingerprint)
            || !TextLaunchDescriptor.IsActualLaunchFingerprint(performance.ConfigurationFingerprint))
            return Refuse(CandidateLaunchScopeOutcome.EvaluationLaunchNotActual, "evaluation_launch_profile_not_actual");
        if (quality.ConfigurationFingerprint != performance.ConfigurationFingerprint)
            return Refuse(CandidateLaunchScopeOutcome.QualityPerformanceLaunchMismatch, "quality_performance_launch_mismatch");
        if (launch is null || launch.Version != TextLaunchDescriptor.CurrentVersion
            || !TextLaunchDescriptor.IsActualLaunchFingerprint(launch.Fingerprint))
            return Refuse(CandidateLaunchScopeOutcome.ActualLaunchUnavailable, "actual_launch_unavailable");
        if (!SamePath(launch.ModelPath, expectedModelPath))
            return Refuse(CandidateLaunchScopeOutcome.LaunchModelMismatch, "launch_model_mismatch");
        if (launch.Fingerprint != quality.ConfigurationFingerprint)
            return Refuse(CandidateLaunchScopeOutcome.LaunchConfigurationMismatch, "launch_configuration_mismatch");
        if (host is null)
            return Refuse(CandidateLaunchScopeOutcome.HostAttestationUnavailable, "host_attestation_unavailable");
        if (host.Backend != launch.Backend
            || !quality.RuntimeFingerprint.StartsWith(launch.Backend + ":", StringComparison.Ordinal)
            || !performance.RuntimeFingerprint.StartsWith(launch.Backend + ":", StringComparison.Ordinal))
            return Refuse(CandidateLaunchScopeOutcome.BackendMismatch, "backend_mismatch");
        if (quality.HardwareFingerprint != host.HardwareFingerprint
            || performance.HardwareFingerprint != host.HardwareFingerprint)
            return Refuse(CandidateLaunchScopeOutcome.HardwareChanged, "hardware_changed");
        if (quality.RuntimeFingerprint != host.RuntimeFingerprint
            || performance.RuntimeFingerprint != host.RuntimeFingerprint)
            return Refuse(CandidateLaunchScopeOutcome.RuntimeChanged, "runtime_changed");
        if (quality.BinaryFingerprint != host.BinaryFingerprint
            || performance.BinaryFingerprint != host.BinaryFingerprint)
            return Refuse(CandidateLaunchScopeOutcome.RuntimeDependenciesChanged, "runtime_dependencies_changed");
        return new CandidateLaunchScopeResult(CandidateLaunchScopeOutcome.Admissible, "admissible",
            new CandidateLaunchAdmission(launch.Fingerprint, launch.Backend, host.HardwareFingerprint,
                host.RuntimeFingerprint, host.BinaryFingerprint, launch.ModelPath, DateTime.UtcNow));
    }

    internal static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            // GetFullPath uses the host's native separators. Fold case only for Windows
            // spelling aliases; on Unix, a different case can name a different model file.
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static CandidateLaunchScopeResult Refuse(CandidateLaunchScopeOutcome outcome, string reason) =>
        new(outcome, reason);
}
