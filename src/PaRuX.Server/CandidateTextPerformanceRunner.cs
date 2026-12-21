using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record TextPerformanceCompletion(int PromptTokens, double PromptMilliseconds,
    int GeneratedTokens, double DecodeMilliseconds, double CompletionMilliseconds,
    double TimeToFirstTokenMilliseconds, string FinishReason = "stop")
{
    internal int? WholePromptTokens { get; init; }
    internal int? CachedPromptTokens { get; init; }
}

internal interface ITextPerformanceSession : IAsyncDisposable
{
    Task<TextPerformanceCompletion> MeasureAsync(CancellationToken cancellationToken);
    Task<TextPerformanceCompletion> MeasureAsync(CandidateColdPerformanceRecipe recipe, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("This transport does not support the cold performance recipe.");
}

internal interface ITextPerformanceRuntime
{
    Task<TextQualityRuntimeSpec?> ResolveAsync(CancellationToken cancellationToken);
    Task<ITextPerformanceSession> StartAsync(TextQualityRuntimeSpec spec, string modelPath,
        CancellationToken cancellationToken);

    // No fallback to ordinary private startup: a Cold request needs an exact-child transport.
    Task<ITextPerformanceSession> StartColdAsync(TextQualityRuntimeSpec spec, string modelPath,
        CancellationToken cancellationToken) => throw new CandidateColdChildTransport.Refusal();

    /// <summary>Explicit point-in-time evidence read, with the exact adapter stable through dependency hashing.</summary>
    Task<TextQualityRuntimeResolution> ResolveForVerifiedSpeedReadAsync(string modelPath, CancellationToken cancellationToken) =>
        Task.FromResult(new TextQualityRuntimeResolution(null, "verified_speed_scope_unavailable"));

    /// <summary>The actual AUTO launch for this exact model (see ITextQualityRuntime.ResolveForModelAsync).</summary>
    Task<TextQualityRuntimeResolution> ResolveForModelAsync(string modelPath, CancellationToken cancellationToken) =>
        Task.FromResult(new TextQualityRuntimeResolution(null, "actual_launch_unavailable"));
}

internal sealed record CandidateTextPerformanceRunResult(string Status, bool Committed,
    CandidatePerformanceEvidence? Evidence, string? LaunchRefusal = null, TextLaunchDescriptor? Launch = null)
{
    internal string? PowerRefusal { get; init; }
}

internal interface ICandidateTextPerformanceRunner
{
    Task<CandidateTextPerformanceRunResult> RunAsync(string candidateKey, string managedFileName,
        CancellationToken cancellationToken);
}

/// <summary>Measures the shared workload under the launch scope of the selected quality profile.</summary>
internal interface IProfiledCandidateTextPerformanceRunner : ICandidateTextPerformanceRunner
{
    Task<CandidateTextPerformanceRunResult> RunProfileAsync(string candidateKey, string managedFileName,
        string qualityProfileId, CancellationToken cancellationToken);

    Task<CandidateTextPerformanceRunResult> RunReviewedProfileAsync(string candidateKey, string managedFileName,
        string qualityProfileId, CandidateEvaluationReviewedPublisherPin pin, CancellationToken cancellationToken) =>
        Task.FromResult(new CandidateTextPerformanceRunResult("Unavailable", false, null));
}

internal sealed class LlamaCandidateTextPerformanceRuntime : ITextPerformanceRuntime
{
    private readonly ITextQualityRuntime _shared;

    public LlamaCandidateTextPerformanceRuntime() => _shared = new LlamaCandidateTextQualityRuntime();

    public LlamaCandidateTextPerformanceRuntime(ITextQualityRuntime shared) => _shared = shared;

    public async Task<TextQualityRuntimeSpec?> ResolveAsync(CancellationToken cancellationToken) =>
        ForPerformance(await _shared.ResolveAsync(cancellationToken).ConfigureAwait(false));

    public async Task<TextQualityRuntimeResolution> ResolveForModelAsync(string modelPath,
        CancellationToken cancellationToken)
    {
        TextQualityRuntimeResolution resolution = await _shared.ResolveForModelAsync(modelPath, cancellationToken)
            .ConfigureAwait(false);
        return resolution with { Spec = ForPerformance(resolution.Spec) };
    }

    public async Task<TextQualityRuntimeResolution> ResolveForVerifiedSpeedReadAsync(string modelPath,
        CancellationToken cancellationToken)
    {
        // The read cannot fall back to the ordinary durable-hardware planner.
        if (_shared is not LlamaCandidateTextQualityRuntime exact)
            return new(null, "verified_speed_scope_unavailable");
        TextQualityRuntimeResolution resolution = await exact.ResolveForVerifiedSpeedReadAsync(modelPath, cancellationToken)
            .ConfigureAwait(false);
        return resolution with { Spec = ForPerformance(resolution.Spec) };
    }

    private static TextQualityRuntimeSpec? ForPerformance(TextQualityRuntimeSpec? spec)
    {
        if (spec is null) return null;
        CandidateEvaluationEnvironment e = spec.Environment;
        return spec with { Environment = new CandidateEvaluationEnvironment
        {
            HardwareFingerprint = e.HardwareFingerprint, RuntimeFingerprint = e.RuntimeFingerprint,
            BinaryFingerprint = e.BinaryFingerprint, ConfigurationFingerprint = e.ConfigurationFingerprint,
            WorkloadFingerprint = CandidateTextPerformanceWorkload.WorkloadFingerprint
        } };
    }

    public async Task<ITextPerformanceSession> StartAsync(TextQualityRuntimeSpec spec, string modelPath,
        CancellationToken cancellationToken) => await LlamaTextQualitySession.StartAsync(spec, modelPath,
            cancellationToken, "parux-performance-").ConfigureAwait(false);

    public async Task<ITextPerformanceSession> StartColdAsync(TextQualityRuntimeSpec spec, string modelPath,
        CancellationToken cancellationToken) => await LlamaTextQualitySession.StartAsync(spec, modelPath,
            cancellationToken, "parux-cold-performance-", requireColdChildPeer: true).ConfigureAwait(false);
}

/// <summary>Measures only the fixed local workload against the active managed Candidate bytes.</summary>
internal sealed class CandidateTextPerformanceRunner : IProfiledCandidateTextPerformanceRunner
{
    private readonly CandidateEvidenceService _evidence;
    private readonly ITextPerformanceRuntime _runtime;
    private readonly Func<bool> _gamingActive;
    private readonly Func<bool?> _isOnBattery;
    private readonly ModelDiscoveryCatalogStore _catalog;

    internal CandidateTextPerformanceRunner(CandidateEvidenceService evidence, ITextPerformanceRuntime runtime,
        Func<bool> gamingActive, ModelDiscoveryCatalogStore catalog, Func<bool?> isOnBattery)
    {
        _evidence = evidence;
        _runtime = runtime;
        _gamingActive = gamingActive;
        _catalog = catalog;
        _isOnBattery = isOnBattery;
    }

    public Task<CandidateTextPerformanceRunResult> RunAsync(string candidateKey, string managedFileName,
        CancellationToken cancellationToken) => RunProfileAsync(candidateKey, managedFileName,
            CandidateTextQualitySuite.ProfileId, cancellationToken);

    public Task<CandidateTextPerformanceRunResult> RunProfileAsync(string candidateKey, string managedFileName,
        string qualityProfileId, CancellationToken cancellationToken) =>
        RunSelectedProfileAsync(candidateKey, managedFileName, qualityProfileId, null, cancellationToken);

    public Task<CandidateTextPerformanceRunResult> RunReviewedProfileAsync(string candidateKey, string managedFileName,
        string qualityProfileId, CandidateEvaluationReviewedPublisherPin pin, CancellationToken cancellationToken) =>
        RunSelectedProfileAsync(candidateKey, managedFileName, qualityProfileId, pin, cancellationToken);

    private async Task<CandidateTextPerformanceRunResult> RunSelectedProfileAsync(string candidateKey, string managedFileName,
        string qualityProfileId, CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin,
        CancellationToken cancellationToken)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(qualityProfileId,
                out CandidateEvaluationProfileDefinition profile) || profile.QualityOnly)
            return new("Unavailable", false, null);
        string? launchRefusal = null;
        TextLaunchDescriptor? launch = null;
        CandidateTextPerformanceRunResult result = await RunCoreAsync(candidateKey, managedFileName, profile,
            reason => launchRefusal = reason, descriptor => launch = descriptor, cancellationToken, reviewedPublisherPin).ConfigureAwait(false);
        return result with { LaunchRefusal = launchRefusal, Launch = launch };
    }

    internal async Task<CandidateColdRunResult> RunColdDiagnosticAsync(Guid attemptId, string candidateKey,
        string managedFileName, CandidateEvaluationReviewedPublisherPin pin, CandidateColdReceiptStore store,
        CancellationToken cancellationToken, CandidateColdPublicationGate? attemptPublication = null)
    {
        if (attemptId == Guid.Empty || pin?.IsValid() != true
            || !ExactTextModelProof.IsEligibleManagedFileName(managedFileName)
            || !CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(CandidateEvaluationScope.GeneralChatQualityProfileId,
                out CandidateEvaluationProfileDefinition profile))
            return new("Unavailable", false, null);
        CandidateColdPerformanceRecipe recipe = CandidateColdPerformanceRecipe.V1;
        var publication = attemptPublication ?? new CandidateColdPublicationGate();
        using var stopRegistration = cancellationToken.UnsafeRegister(
            static state => ((CandidateColdPublicationGate)state!).RequestStop(), publication);
        CandidateColdReceipt? receipt = null;
        var result = await RunCoreAsync(candidateKey, managedFileName, profile, _ => { }, _ => { },
            cancellationToken, pin, recipe, async (record, ct, stop) =>
            {
                // This writer cannot reach the ordinary measured evidence ledger.
                CandidateColdReceipt draft = CandidateColdReceipt.Create(attemptId, record, recipe);
                bool saved = await _evidence.TryCommitColdReceiptAsync(draft, store, ct, stop, publication).ConfigureAwait(false);
                if (saved) receipt = draft;
                return saved;
            }, publication).ConfigureAwait(false);
        return new(!result.Committed && result.Status == "Completed" ? "Unavailable" : result.Status,
            result.Committed, receipt);
    }

    private async Task<CandidateTextPerformanceRunResult> RunCoreAsync(string candidateKey, string managedFileName,
        CandidateEvaluationProfileDefinition profile, Action<string> refuse, Action<TextLaunchDescriptor?> launched,
        CancellationToken cancellationToken, CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin,
        CandidateColdPerformanceRecipe? coldRecipe = null,
        Func<CandidatePerformanceEvidence, CancellationToken, Func<bool>?, Task<bool>>? coldWriter = null,
        CandidateColdPublicationGate? coldPublication = null)
    {
        if (cancellationToken.IsCancellationRequested) return new("Cancelled", false, null);
        CandidateEvidenceIdentity? identity;
        try
        {
            identity = await _evidence.TryCaptureSnapshotAsync(candidateKey,
                managedFileName, cancellationToken, reviewedPublisherPin).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new("Cancelled", false, null);
        }
        if (identity is null) return new("Unavailable", false, null);
        var record = new CandidatePerformanceEvidence
        {
            RecordVersion = 3, Identity = identity, Capability = CandidateTextQualitySuite.Capability,
            WorkloadId = coldRecipe is null ? CandidateTextPerformanceWorkload.Id : CandidateColdPerformanceRecipe.Id,
            WorkloadVersion = coldRecipe is null ? CandidateTextPerformanceWorkload.Version : CandidateColdPerformanceRecipe.Version,
            WorkloadSha256 = coldRecipe?.Sha256 ?? CandidateTextPerformanceWorkload.Sha256,
            ExpectedRepetitions = CandidateTextPerformanceWorkload.Repetitions,
            ExecutionStatus = "Unavailable"
        };
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runCts.CancelAfter(TimeSpan.FromMinutes(5));
        using var monitorCts = new CancellationTokenSource();
        Task monitor = MonitorGamingAsync(runCts, monitorCts.Token);
        EvaluationPowerFence? power = null;
        try
        {
            // Only the existing exact, publisher-reviewed, Standard General
            // Chat measurement receives AC sampling. Cold and legacy evidence
            // are separate; an advanced lane cannot turn into Standard mid-run.
            if (!_gamingActive() && coldRecipe is null && reviewedPublisherPin is not null && profile.ActualLaunchScope
                && profile.Capability == CandidateGeneralChatQualitySuite.Capability)
                power = new(_isOnBattery, () => CandidateStandardMeasuredScope.Includes(_catalog, identity));
            if (power?.Lost() == true) return power.Withheld();
            if (_gamingActive()) return await CommitAsync(record, "Unavailable", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            string modelPath = Path.GetFullPath(Path.Combine(_evidence.ModelsDirectory, identity.ManagedFileName));
            if (CandidateRequestParity.CheckLive(CandidateTextPerformanceWorkload.Prompt, modelPath) is { } parityRefusal)
            {
                refuse(parityRefusal);
                return await CommitAsync(record, "Unavailable", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            }
            (TextQualityRuntimeSpec? spec, string? specRefusal) = await ResolveSpecAsync(profile, modelPath, runCts.Token)
                .ConfigureAwait(false);
            if (spec is null || !CandidateEvidenceStore.ValidEnvironment(spec.Environment)
                || spec.Environment.WorkloadFingerprint != CandidateTextPerformanceWorkload.WorkloadFingerprint
                || profile.ActualLaunchScope != (spec.Launch is not null))
            {
                refuse(specRefusal ?? "evaluation_environment_unavailable");
                return await CommitAsync(record, "Unavailable", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            }
            record.Environment = coldRecipe?.BindEnvironment(spec.Environment) ?? spec.Environment;
            launched(spec.Launch?.Descriptor);
            await using var lease = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            string lockedHash = Convert.ToHexString(await SHA256.HashDataAsync(lease, runCts.Token)
                .ConfigureAwait(false)).ToLowerInvariant();
            if (lockedHash != identity.LocalSha256)
            {
                record.FailureReason = "model_hash_mismatch";
                return await CommitAsync(record, "Failed", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            }
            if (power?.Lost() == true) return power.Withheld();
            if (!_evidence.TryBeginEvaluation(identity,
                () => coldRecipe is null ? _runtime.StartAsync(spec, modelPath, runCts.Token)
                    : _runtime.StartColdAsync(spec, modelPath, runCts.Token),
                out Task<ITextPerformanceSession>? startTask, reviewedPublisherPin) || startTask is null)
                return await CommitAsync(record, "Unavailable", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            await using (ITextPerformanceSession session = await startTask.ConfigureAwait(false))
            {
                for (int repetition = 1; repetition <= CandidateTextPerformanceWorkload.Repetitions; repetition++)
                {
                    runCts.Token.ThrowIfCancellationRequested();
                    if (_gamingActive()) throw new OperationCanceledException(runCts.Token);
                    if (power?.Lost() == true) return power.Withheld();
                    using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
                    requestCts.CancelAfter(TimeSpan.FromSeconds(60));
                    TextPerformanceCompletion measured = await (coldRecipe is null ? session.MeasureAsync(requestCts.Token)
                        : session.MeasureAsync(coldRecipe, requestCts.Token)).ConfigureAwait(false);
                    if (power?.Lost() == true) return power.Withheld();
                    if (!Valid(measured))
                        throw PerformanceStreamException.Create("measurement_invalid", "Invalid performance measurement.");
                    record.Samples.Add(new CandidatePerformanceSample
                    {
                        Repetition = repetition, Outcome = "pass", FinishReason = measured.FinishReason,
                        PromptTokens = measured.PromptTokens, PromptMilliseconds = measured.PromptMilliseconds,
                        WholePromptTokens = measured.WholePromptTokens, CachedPromptTokens = measured.CachedPromptTokens,
                        GeneratedTokens = measured.GeneratedTokens, DecodeMilliseconds = measured.DecodeMilliseconds,
                        CompletionMilliseconds = measured.CompletionMilliseconds,
                        TimeToFirstTokenMilliseconds = measured.TimeToFirstTokenMilliseconds
                    });
                }
            }
            TextQualityRuntimeSpec? after = (await ResolveSpecAsync(profile, modelPath, runCts.Token).ConfigureAwait(false)).Spec;
            if (after is null || after.Executable != spec.Executable || after.Backend != spec.Backend
                || !SameEnvironment(after.Environment, spec.Environment))
            {
                record.FailureReason = "runtime_changed";
                return await CommitAsync(record, "Failed", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
            }
            int promptTokens = record.Samples.Sum(s => s.PromptTokens);
            int generatedTokens = record.Samples.Sum(s => s.GeneratedTokens);
            double promptMs = record.Samples.Sum(s => s.PromptMilliseconds);
            double decodeMs = record.Samples.Sum(s => s.DecodeMilliseconds);
            record.Repetitions = record.Samples.Count;
            record.TokenCount = generatedTokens;
            record.Metrics = new List<CandidateMeasuredMetric>
            {
                new() { Name = CandidatePerformanceMetric.PromptTokensPerSecondId, Unit = CandidatePerformanceMetric.TokensPerSecondUnit, Value = 1000d * promptTokens / promptMs },
                new() { Name = CandidatePerformanceMetric.DecodeTokensPerSecondId, Unit = CandidatePerformanceMetric.TokensPerSecondUnit, Value = 1000d * generatedTokens / decodeMs },
                new() { Name = CandidatePerformanceMetric.CompletionMillisecondsId, Unit = CandidatePerformanceMetric.MillisecondsUnit, Value = record.Samples.Average(s => s.CompletionMilliseconds) },
                new() { Name = CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId, Unit = CandidatePerformanceMetric.MillisecondsUnit, Value = record.Samples.Average(s => s.TimeToFirstTokenMilliseconds) }
            };
            return await CommitAsync(record, "Completed", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!runCts.IsCancellationRequested)
        {
            record.FailureReason = "request_timeout";
            return await CommitAsync(record, "Failed", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await CommitAsync(record, "Cancelled", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or HttpRequestException or TimeoutException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            record.FailureReason = FailureCode(ex);
            return await CommitAsync(record, "Failed", runCts.Token, coldWriter, coldPublication, power).ConfigureAwait(false);
        }
        finally
        {
            monitorCts.Cancel();
            try { await monitor.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Bounded, fixed-vocabulary reason; never exception text, which could carry paths or model output.</summary>
    internal static string FailureCode(Exception ex) => CandidateColdChildTransport.IsRefusal(ex)
        ? "cold_child_peer_unverified" : PerformanceStreamException.CodeOf(ex) is { } code ? code : ex switch
    {
        System.ComponentModel.Win32Exception => "runtime_start_failed",
        JsonException => "stream_malformed",
        InvalidDataException => "stream_invalid",
        HttpRequestException => "runtime_http_failed",
        TimeoutException => "request_timeout",
        IOException => "runtime_io_failed",
        _ => "runtime_failed"
    };

    private async Task<(TextQualityRuntimeSpec? Spec, string? Refusal)> ResolveSpecAsync(
        CandidateEvaluationProfileDefinition profile, string modelPath, CancellationToken cancellationToken)
    {
        if (!profile.ActualLaunchScope)
            return (await _runtime.ResolveAsync(cancellationToken).ConfigureAwait(false), null);
        TextQualityRuntimeResolution resolution = await _runtime.ResolveForModelAsync(modelPath, cancellationToken)
            .ConfigureAwait(false);
        return (resolution.Spec, resolution.Refusal);
    }

    internal static bool Valid(TextPerformanceCompletion m) => m.PromptTokens is > 0 and <= 2048
        && CandidatePerformanceStreamParser.CoherentPromptObservation(m.PromptTokens, m.WholePromptTokens, m.CachedPromptTokens)
        && m.GeneratedTokens > 0 && m.GeneratedTokens <= CandidateTextPerformanceWorkload.MaximumGeneratedTokens
        && (m.FinishReason == "stop" || (m.FinishReason == "length"
            && m.GeneratedTokens == CandidateTextPerformanceWorkload.MaximumGeneratedTokens))
        && double.IsFinite(m.PromptMilliseconds) && m.PromptMilliseconds > 0
        && double.IsFinite(m.DecodeMilliseconds) && m.DecodeMilliseconds > 0
        && double.IsFinite(m.CompletionMilliseconds) && m.CompletionMilliseconds > 0
        && double.IsFinite(m.TimeToFirstTokenMilliseconds) && m.TimeToFirstTokenMilliseconds > 0
        && m.TimeToFirstTokenMilliseconds <= m.CompletionMilliseconds;

    private async Task MonitorGamingAsync(CancellationTokenSource runCts, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested && !runCts.IsCancellationRequested)
        {
            if (_gamingActive()) { runCts.Cancel(); break; }
            await Task.Delay(250, stop).ConfigureAwait(false);
        }
    }

    private static bool SameEnvironment(CandidateEvaluationEnvironment a, CandidateEvaluationEnvironment b) =>
        a.HardwareFingerprint == b.HardwareFingerprint && a.RuntimeFingerprint == b.RuntimeFingerprint
        && a.BinaryFingerprint == b.BinaryFingerprint && a.ConfigurationFingerprint == b.ConfigurationFingerprint
        && a.WorkloadFingerprint == b.WorkloadFingerprint;

    private sealed class EvaluationPowerFence(Func<bool?> isOnBattery, Func<bool> isStandard)
    {
        private readonly bool _standardAtStart = isStandard();
        private string? _refusal;
        internal bool Refused => _refusal is not null;
        internal bool ScopeRetired { get; private set; }

        internal bool Lost()
        {
            if (!_standardAtStart) return false;
            if (_refusal is not null) return true;
            bool? battery;
            try { battery = isOnBattery(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            { battery = null; }
            _refusal = battery switch
            {
                false => null,
                true => CandidateEvaluationJobService.OnBattery,
                null => CandidateEvaluationJobService.PowerUnknown
            };
            return _refusal is not null;
        }

        internal bool BlockPositivePublication()
        {
            if (ScopeRetired || Refused) return true;
            ScopeRetired = isStandard() != _standardAtStart;
            // Keep the AC observation last inside the existing ledger fence.
            return ScopeRetired || Lost();
        }

        internal CandidateTextPerformanceRunResult Withheld() => new("Cancelled", false, null) { PowerRefusal = _refusal };
    }

    private async Task<CandidateTextPerformanceRunResult> CommitAsync(CandidatePerformanceEvidence record,
        string status, CancellationToken runToken,
        Func<CandidatePerformanceEvidence, CancellationToken, Func<bool>?, Task<bool>>? coldWriter,
        CandidateColdPublicationGate? coldPublication, EvaluationPowerFence? power)
    {
        Task<bool> WriteAsync(CancellationToken token, Func<bool>? stop = null) =>
            coldWriter is null ? _evidence.TryCommitPerformanceAsync(record, token, stop) : coldWriter(record, token, stop);
        bool gamingObserved = false;
        bool GamingObserved() => gamingObserved |= _gamingActive();
        bool PowerOrGamingObserved() => GamingObserved() || power?.Lost() == true;
        bool StopPositivePublication() => GamingObserved() || power?.BlockPositivePublication() == true;
        bool StopObserved() => runToken.IsCancellationRequested || coldPublication?.StopRequested == true || PowerOrGamingObserved();
        void SetStatus(string value)
        {
            record.ExecutionStatus = value;
            record.Completed = value == "Completed";
            record.Cancelled = value == "Cancelled";
        }

        if (power?.Lost() == true) return power.Withheld();
        if (status == "Completed" && StopObserved()) status = "Cancelled";
        if (power?.Refused == true) return power.Withheld();
        SetStatus(status);
        record.Repetitions = record.Samples.Count;
        record.TokenCount = record.Samples.Sum(s => (long)s.GeneratedTokens);
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var positiveCts = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        positiveCts.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken commitToken = record.Completed ? positiveCts.Token : timeoutCts.Token;
        try
        {
            if (record.Completed && StopObserved())
                return await RetainLateCancellationAsync().ConfigureAwait(false);
            bool committed = await WriteAsync(commitToken,
                record.Completed ? (coldPublication is null ? StopPositivePublication : StopObserved) : null).ConfigureAwait(false);
            if (!committed && power?.Refused == true) return power.Withheld();
            if (!committed && power?.ScopeRetired == true) return new("Unavailable", false, null);
            if (!committed && record.Completed && StopObserved())
                return await RetainLateCancellationAsync().ConfigureAwait(false);
            return new(status, committed, record);
        }
        catch (OperationCanceledException) when (record.Completed)
        {
            if (StopObserved())
                return await RetainLateCancellationAsync().ConfigureAwait(false);
            SetStatus("Cancelled"); // An internal commit deadline alone is not a recorded interruption.
            return new("Cancelled", false, record);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or OperationCanceledException)
        {
            return new(status, false, record);
        }

        async Task<CandidateTextPerformanceRunResult> RetainLateCancellationAsync()
        {
            if (power?.Refused == true) return power.Withheld();
            // The positive write was refused before replacement. Make only one
            // bounded non-positive write for these exact observations, without
            // retrying the workload or supplying a fresh positive sample.
            SetStatus("Cancelled");
            try
            {
                bool saved = await WriteAsync(timeoutCts.Token).ConfigureAwait(false);
                return new("Cancelled", saved, record);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                or OperationCanceledException)
            {
                return new("Cancelled", false, record);
            }
        }
    }
}
