using System.Diagnostics;
using System.Security;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record CandidateEvaluationStartResult(string Outcome, string? JobId);

/// <summary>One desktop Candidate evaluation at a time; sanitized summaries are durably bounded.</summary>
internal sealed class CandidateEvaluationJobService : IHostedService, IDisposable
{
    internal const int MaximumTerminalJobs = 32;
    internal static readonly TimeSpan TerminalRetention = TimeSpan.FromDays(7);
    private readonly ModelDiscoveryCatalogStore _catalog;
    private readonly CandidateEvidenceService _evidence;
    private readonly ICandidateTextQualityRunner _quality;
    private readonly ICandidateTextPerformanceRunner _performance;
    private readonly CancellationToken _stopping;
    private readonly Func<DateTime> _utcNow;
    private readonly CandidateEvaluationJobStore _summaryStore;
    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly Queue<string> _terminal = new();
    private readonly Dictionary<string, Job> _coldJobs = new(StringComparer.Ordinal);
    private readonly Queue<string> _coldTerminal = new();
    private readonly CandidateColdReceiptStore? _coldStore;
    private readonly CandidateTextPerformanceRunner? _coldRunner;
    private Job? _active;
    private bool _disposed;
    private bool _summaryStoreAvailable = true;
    internal Action? WaitingForCancellationCallbacksForTests { get; set; }

    private sealed class Job
    {
        internal required string Id;
        internal required string CandidateKey;
        internal required string ManagedFileName;
        internal required CancellationTokenSource Cancellation;
        internal required DateTime StartedUtc;
        internal Task? Task;
        internal Task<bool>? CancellationRequest;
        internal Timer? Deadline;
        internal CancellationTokenRegistration HostStopRegistration;
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Status = "Running";
        internal string Phase = "Quality";
        internal DateTime? CompletedUtc;
        internal string? QualityStatus;
        internal int? QualityPassCount;
        internal int? QualityExpectedCount;
        internal CandidateEvaluationReviewedPublisherPin? ReviewedPublisherPin;
        internal bool EvaluationOnly { get; init; }
        internal CandidateColdPublicationGate? ColdPublication { get; init; }
        internal CandidateColdReceipt? ColdReceipt;
        internal string? PerformanceStatus;
        internal int? Repetitions;
        internal long? GeneratedTokenCount;
        internal double? PromptTokensPerSecond;
        internal double? DecodeTokensPerSecond;
        internal double? CompletionMilliseconds;
        internal double? TimeToFirstTokenMilliseconds;
        internal string? Capability;
        internal string? QualitySuiteId;
        internal int? QualitySuiteVersion;
        internal string? QualityProfileId;
        internal int? QualityProfileVersion;
        internal string? QualityInvocationId;
        // An in-process observation key only. Persisted job summaries never recreate it.
        internal CandidateEvidenceService.RepetitionReceiptSeal? RepetitionSeal;
        internal string? PerformanceWorkloadId;
        internal int? PerformanceWorkloadVersion;
        internal string? Eligibility;
        internal string? ErrorCode;
        internal string? EvaluationLaunchFingerprint;
        internal List<string>? EvaluationLaunchArguments;
        internal List<string>? EvaluationLaunchEnvironmentNames;
        internal string? EvaluationLaunchRefusal;
        internal string? RequestParity;
        internal bool? CompletionLatencyIsLowerBound;
        internal List<string>? QualityFailedCaseIds;
    }

    private readonly Func<bool>? _isGamingActive;
    private readonly Func<bool?> _isOnBattery;
    internal const string OnBattery = "candidate_evaluation_on_battery";
    internal const string PowerUnknown = "candidate_evaluation_power_unknown";
    private readonly Func<string, string, CancellationToken, Task>? _onCompleted;

    internal CandidateEvaluationJobService(ModelDiscoveryCatalogStore catalog, CandidateEvidenceService evidence,
        ICandidateTextQualityRunner quality, ICandidateTextPerformanceRunner performance,
        CancellationToken stopping, Func<bool?> isOnBattery, Func<DateTime>? utcNow = null, CandidateEvaluationJobStore? summaryStore = null,
        Func<bool>? isGamingActive = null,
        Func<string, string, CancellationToken, Task>? onCompleted = null, CandidateColdReceiptStore? coldStore = null)
    {
        _catalog = catalog;
        _evidence = evidence;
        _quality = quality;
        _performance = performance;
        _stopping = stopping;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _summaryStore = summaryStore ?? new CandidateEvaluationJobStore();
        _isGamingActive = isGamingActive;
        _isOnBattery = isOnBattery ?? throw new ArgumentNullException(nameof(isOnBattery));
        _onCompleted = onCompleted;
        _coldStore = coldStore;
        _coldRunner = performance as CandidateTextPerformanceRunner;
        LoadAndRecoverSummaries();
    }

    internal async Task<bool> StopForGamingAsync(CancellationToken ct, TimeSpan? maxWait = null)
    {
        Task<bool> callbacks;
        Task drained;
        lock (_gate)
        {
            if (_active is not { } active)
            {
                ct.ThrowIfCancellationRequested();
                return true;
            }
            // CancelAsync signals the token now but does not invoke runner callbacks on
            // this thread. Snapshot the exact active generation before dropping the gate.
            callbacks = RequestCancellationLocked(active);
            drained = active.Drained.Task;
        }

        try
        {
            await Task.WhenAll(callbacks, drained).WaitAsync(maxWait ?? TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await callbacks.ConfigureAwait(false);
        }
        catch (TimeoutException) { return false; }

    }

    // Every cancellation origin uses the same recorded dispatch. CancelAsync called
    // again on an already-signaled CTS would not await a previous callback dispatch.
    private static Task<bool> RequestCancellationLocked(Job job) =>
        job.CancellationRequest ??= ConfirmCancellationAsync(job.Cancellation.CancelAsync());

    private static async Task<bool> ConfirmCancellationAsync(Task requested)
    {
        try { await requested.ConfigureAwait(false); return true; }
        catch (Exception) { return false; }
    }

    private void RequestCancellationIfActive(Job job)
    {
        lock (_gate)
            if (ReferenceEquals(_active, job))
                _ = RequestCancellationLocked(job);
    }

    internal CandidateEvaluationStartResult TryStart(string candidateKey, string managedFileName,
        CancellationToken requestCancellation, string? qualityProfileId = null,
        CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin = null, bool evaluationOnly = false,
        bool coldDiagnostic = false)
    {
        requestCancellation.ThrowIfCancellationRequested();
        if (_isGamingActive?.Invoke() == true) return new("GamingActive", null);
        qualityProfileId ??= CandidateTextQualitySuite.ProfileId;
        if (!CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(qualityProfileId,
                out CandidateEvaluationProfileDefinition profile))
            return new("Invalid", null);
        if (coldDiagnostic && (!evaluationOnly || qualityProfileId != CandidateEvaluationScope.GeneralChatQualityProfileId
            || !ExactTextModelProof.IsEligibleManagedFileName(managedFileName) || !SupportsColdDiagnostic))
            return new("Invalid", null);
        bool needsReviewedPin = qualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId;
        if (needsReviewedPin ? reviewedPublisherPin?.IsValid() != true : evaluationOnly || reviewedPublisherPin is not null)
            return new("Invalid", null);
        if (!ModelDiscoveryIdentity.IsSafeKey(candidateKey)
            || !ModelDownloadProvenanceManifestStore.IsSafeFileName(managedFileName))
            return new("Invalid", null);
        lock (_gate)
        {
            if (_isGamingActive?.Invoke() == true) return new("GamingActive", null);
            if (PowerBlockReason() is string powerBlock) return new(powerBlock, null);
            if (!coldDiagnostic && !_summaryStoreAvailable) return new("StorageUnavailable", null);
            if (reviewedPublisherPin is null && !TryPruneHistoryForAdmission())
                return new("StorageUnavailable", null);
            if (_disposed || _stopping.IsCancellationRequested) return new("Stopping", null);
            if (_active is not null) return new("Busy", null);
            ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item =>
                item.Key == candidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
            if (candidate is null || candidate.RepoFilePath.Split('/')[^1] != managedFileName)
                return new("NotFound", null);
            if (_evidence.TryCaptureProvenanceSnapshot(candidateKey, managedFileName,
                out string? provenanceRejection, requireGeneralChatPipeline: needsReviewedPin) is null)
                return new(provenanceRejection ?? "ProvenanceUnavailable", null);
            if (reviewedPublisherPin is not null && !_evidence.IsReviewedEvaluationPublisherPinCurrent(
                candidateKey, managedFileName, reviewedPublisherPin))
                return new("ReviewedPinChanged", null);
            requestCancellation.ThrowIfCancellationRequested();
            if (!coldDiagnostic && reviewedPublisherPin is not null && !TryPruneHistoryForAdmission())
                return new("StorageUnavailable", null);
            var attemptId = Guid.NewGuid();
            string jobId = attemptId.ToString("N");
            if (_coldJobs.ContainsKey(jobId) || _jobs.ContainsKey(jobId))
                return new("StorageUnavailable", null);
            if (coldDiagnostic)
            {
                try
                {
                    if (_coldStore!.Read().Any(receipt => receipt.AttemptId == attemptId))
                        return new("StorageUnavailable", null);
                }
                catch (Exception ex) when (IsSummaryStoreFailure(ex)) { return new("StorageUnavailable", null); }
            }
            var cancellation = new CancellationTokenSource();
            long deadlineStarted = Stopwatch.GetTimestamp();
            TimeSpan deadline = coldDiagnostic ? TimeSpan.FromMinutes(7) : profile.Capability == CandidateGeneralChatQualitySuite.Capability
                ? TimeSpan.FromMinutes(45) : profile.QualityOnly ? TimeSpan.FromMinutes(12) : TimeSpan.FromMinutes(11);
            var job = new Job
            {
                Id = jobId, CandidateKey = candidateKey,
                ManagedFileName = managedFileName, Cancellation = cancellation, StartedUtc = _utcNow(),
                Capability = profile.Capability,
                Phase = coldDiagnostic ? "Performance" : "Quality",
                ColdPublication = coldDiagnostic ? new CandidateColdPublicationGate() : null,
                ReviewedPublisherPin = reviewedPublisherPin, EvaluationOnly = evaluationOnly,
                QualitySuiteId = profile.QualitySuiteId,
                QualitySuiteVersion = profile.QualitySuiteVersion,
                QualityProfileId = profile.QualityProfileId,
                QualityProfileVersion = profile.QualityProfileVersion,
                PerformanceWorkloadId = profile.QualityOnly ? null : profile.PerformanceWorkloadId,
                PerformanceWorkloadVersion = profile.QualityOnly ? null : profile.PerformanceWorkloadVersion
            };
            (coldDiagnostic ? _coldJobs : _jobs).Add(job.Id, job);
            _active = job;
            try { if (!coldDiagnostic) PersistLocked(); }
            catch (InvalidDataException)
            {
                _jobs.Remove(job.Id);
                _active = null;
                cancellation.Dispose();
                return new("StorageUnavailable", null);
            }
            // Arm the owned sources after admission (durable for ordinary jobs). An already
            // cancelled host token dispatches immediately, through the same gate.
            job.HostStopRegistration = _stopping.Register(() => RequestCancellationIfActive(job));
            TimeSpan remaining = deadline - Stopwatch.GetElapsedTime(deadlineStarted);
            if (remaining <= TimeSpan.Zero)
                _ = RequestCancellationLocked(job);
            else
                job.Deadline = new Timer(_ => RequestCancellationIfActive(job), null, remaining, Timeout.InfiniteTimeSpan);
            job.Task = Task.Run(() => ExecuteAsync(job), CancellationToken.None);
            return new("Accepted", job.Id);
        }
    }

    private bool TryPruneHistoryForAdmission()
    {
        try
        {
            if (Prune()) PersistLocked();
            return true;
        }
        catch (InvalidDataException) { return false; }
    }

    internal CandidateEvaluationJobStatus? Get(string id)
    {
        lock (_gate)
        {
            EnsureSummaryStoreAvailable();
            if (Prune()) PersistLocked();
            return _jobs.TryGetValue(id, out Job? job) ? Snapshot(job) : null;
        }
    }

    internal CandidateEvaluationJobStatus? GetWithObservedRepetitions(string id)
    {
        Job? reviewed;
        CandidateEvaluationJobStatus snapshot;
        CandidateEvidenceService.RepetitionReceiptSeal seal;
        lock (_gate)
        {
            EnsureSummaryStoreAvailable();
            if (Prune()) PersistLocked();
            if (!_jobs.TryGetValue(id, out reviewed)) return null;
            snapshot = Snapshot(reviewed);
            if (reviewed.RepetitionSeal is not { } exact || snapshot is not { Status: "Completed", Phase: "Done" })
                return snapshot;
            seal = exact;
        }
        // Never hold the Job gate while taking or reading the independent evidence gates.
        CandidateObservedRepetitions? observation = _evidence.ReadRecordedRepetitions(id, seal);
        lock (_gate)
        {
            EnsureSummaryStoreAvailable();
            if (Prune()) PersistLocked();
            if (!_jobs.TryGetValue(id, out Job? current) || !ReferenceEquals(current, reviewed)) return null;
            snapshot = Snapshot(current);
            if (ReferenceEquals(current.RepetitionSeal, seal) && observation?.Matches(snapshot) == true)
                snapshot.ObservedRepetitions = observation;
            return snapshot;
        }
    }

    internal List<CandidateEvaluationJobStatus> List()
    {
        lock (_gate)
        {
            EnsureSummaryStoreAvailable();
            if (Prune()) PersistLocked();
            return _jobs.Values.Select(Snapshot).OrderByDescending(status => status.StartedUtc).ToList();
        }
    }

    internal CandidateEvaluationJobStatus? Cancel(string id)
    {
        lock (_gate)
        {
            // History and stop authority are separate. A known active runner
            // must stop even if a preceding read/prune already marked its
            // ledger unavailable, or pruning/persisting fails in this call.
            if (_active is { ColdPublication: null } active && string.Equals(active.Id, id, StringComparison.Ordinal)
                && !active.Cancellation.IsCancellationRequested)
            {
                active.Status = "Cancelling";
                _ = RequestCancellationLocked(active);
                EnsureSummaryStoreAvailable();
                Prune();
                PersistLocked();
                return Snapshot(active);
            }

            EnsureSummaryStoreAvailable();
            if (Prune()) PersistLocked();
            return _jobs.TryGetValue(id, out Job? job) ? Snapshot(job) : null;
        }
    }

    internal bool SupportsColdDiagnostic => _coldRunner is not null && _coldStore is not null;

    internal bool ColdHistoryAllowed() => SupportsColdDiagnostic && !Volatile.Read(ref _disposed)
        && !_stopping.IsCancellationRequested && !CorporateMode.IsActive && _isGamingActive?.Invoke() != true;

    internal CandidateColdJobStatus? ObserveCold(Guid id, bool cancel)
    {
        if (!SupportsColdDiagnostic || id == Guid.Empty) return null;
        lock (_gate)
        {
            if (_coldJobs.TryGetValue(id.ToString("N"), out Job? job))
            {
                if (cancel && ReferenceEquals(_active, job) && !job.Cancellation.IsCancellationRequested)
                {
                    job.Status = "Cancelling";
                    // Existing cancellation signals the exact token immediately; its
                    // asynchronous callback marks the publication lock without waiting here.
                    _ = RequestCancellationLocked(job);
                }
                return new(job.Id, job.CandidateKey, job.Status, job.StartedUtc, job.CompletedUtc,
                    job.CompletedUtc is null ? null : job.ColdReceipt?.CacheOutcome,
                    job.CompletedUtc is null ? null : job.ColdReceipt?.Samples.Count, job.ErrorCode);
            }
        }
        // Restart recovers only exact terminal receipts. It never reconstructs or
        // dispatches unfinished work and never guesses past missing/pruned attempts.
        CandidateColdReceipt? receipt = _coldStore!.Read().SingleOrDefault(item => item.AttemptId == id);
        return receipt is null ? null : new(id.ToString("N"), receipt.Identity.CandidateKey, receipt.Status,
            null, receipt.RecordedUtc, receipt.CacheOutcome, receipt.Samples.Count, receipt.FailureReason);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? running;
        lock (_gate)
        {
            _disposed = true;
            if (_active is { } active) _ = RequestCancellationLocked(active);
            running = _active?.Task;
        }
        if (running is not null)
        {
            try { await running.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (_active is { } active) _ = RequestCancellationLocked(active);
        }
    }

    // Optional evaluation needs confirmed AC; absent or unreadable telemetry is not AC.
    private string? PowerBlockReason() => _isOnBattery() switch
    {
        false => null,
        true => OnBattery,
        null => PowerUnknown
    };

    private async Task ExecuteAsync(Job job)
    {
        string status = "Failed";
        string? errorCode = "internal_error";
        CancellationToken token = job.Cancellation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (StopForPower()) return;
            if (job.ColdPublication is { } coldPublication)
            {
                CandidateColdRunResult cold = await _coldRunner!.RunColdDiagnosticAsync(Guid.ParseExact(job.Id, "N"),
                    job.CandidateKey, job.ManagedFileName, job.ReviewedPublisherPin!, _coldStore!, token, coldPublication)
                    .ConfigureAwait(false);
                // A completed receipt is an immutable historical result, even
                // when a later Stop was signaled before copying terminal state.
                job.ColdReceipt = cold.Receipt;
                status = cold.Status;
                errorCode = cold.Status == "Completed" ? null
                    : cold.Receipt?.FailureReason ?? (cold.Status == "Cancelled" ? "cancelled" : "cold_diagnostic_unavailable");
                return;
            }
            CandidateTextQualityRunResult quality = job.QualityProfileId == CandidateTextQualitySuite.ProfileId
                ? await _quality.RunAsync(job.CandidateKey, job.ManagedFileName, token).ConfigureAwait(false)
                : _quality is IProfiledCandidateTextQualityRunner profiled
                    ? job.ReviewedPublisherPin is { } qualityPin
                        ? await profiled.RunReviewedProfileAsync(job.CandidateKey, job.ManagedFileName,
                            job.QualityProfileId!, qualityPin, token).ConfigureAwait(false)
                        : await profiled.RunProfileAsync(job.CandidateKey, job.ManagedFileName,
                            job.QualityProfileId!, token).ConfigureAwait(false)
                    : new CandidateTextQualityRunResult("Unavailable", false, null);
            lock (_gate)
            {
                job.QualityStatus = quality.Status;
                job.QualityInvocationId = quality.InvocationId;
                job.QualityPassCount = quality.Evidence?.PassCount;
                job.QualityExpectedCount = quality.Evidence?.ExpectedCaseCount;
                RecordLaunch(job, quality.Launch, quality.LaunchRefusal);
                job.QualityFailedCaseIds = quality.Evidence is null ? null
                    : quality.Evidence.Cases.Where(item => item.Outcome != "pass").Select(item => item.CaseId).Take(64).ToList();
                PersistLocked();
            }
            token.ThrowIfCancellationRequested();
            if (!QualityPassed(quality, job.QualityProfileId!))
            {
                status = quality.Status == "Unavailable" ? "Unavailable"
                    : quality.Status == "Cancelled" ? "Cancelled" : "Failed";
                errorCode = status == "Cancelled" ? "cancelled" : "quality_not_passed";
                return;
            }
            if (CandidateEvaluationScope.IsSpecialistDiagnosticCapability(job.Capability))
            {
                // A diagnostic never creates a performance sample, eligibility, or promotion intent.
                if (StopForPower()) return;
                status = "Completed";
                errorCode = null;
                return;
            }
            lock (_gate)
            {
                job.Phase = "Performance";
                PersistLocked();
            }
            token.ThrowIfCancellationRequested();
            if (StopForPower()) return;
            CandidateTextPerformanceRunResult performance = job.QualityProfileId != CandidateTextQualitySuite.ProfileId
                && _performance is IProfiledCandidateTextPerformanceRunner profiledPerformance
                    ? job.ReviewedPublisherPin is { } performancePin
                        ? await profiledPerformance.RunReviewedProfileAsync(job.CandidateKey, job.ManagedFileName,
                            job.QualityProfileId!, performancePin, token).ConfigureAwait(false)
                        : await profiledPerformance.RunProfileAsync(job.CandidateKey, job.ManagedFileName,
                            job.QualityProfileId!, token).ConfigureAwait(false)
                    : job.QualityProfileId != CandidateTextQualitySuite.ProfileId
                        ? new CandidateTextPerformanceRunResult("Unavailable", false, null, "actual_launch_unavailable")
                        : await _performance.RunAsync(job.CandidateKey, job.ManagedFileName, token).ConfigureAwait(false);
            lock (_gate)
            {
                job.PerformanceStatus = performance.Status;
                job.Repetitions = performance.Evidence?.Repetitions;
                job.GeneratedTokenCount = performance.Evidence?.TokenCount;
                job.PromptTokensPerSecond = Metric(performance.Evidence, CandidatePerformanceMetric.PromptTokensPerSecondId);
                job.DecodeTokensPerSecond = Metric(performance.Evidence, CandidatePerformanceMetric.DecodeTokensPerSecondId);
                job.CompletionMilliseconds = Metric(performance.Evidence, CandidatePerformanceMetric.CompletionMillisecondsId);
                job.TimeToFirstTokenMilliseconds = Metric(performance.Evidence, CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId);
                // A capped sample makes the completion time a lower bound; it is labelled as such and the
                // comparator already refuses to let it win (completion_latency_censored).
                job.CompletionLatencyIsLowerBound = performance.Evidence is { Samples.Count: > 0 } measured
                    ? measured.Samples.Any(sample => sample.FinishReason == "length") : null;
                if (performance.Launch is not null && job.EvaluationLaunchFingerprint is not null
                    && performance.Launch.Fingerprint != job.EvaluationLaunchFingerprint)
                    job.EvaluationLaunchRefusal = "quality_performance_launch_mismatch";
                else if (performance.Launch is not null || performance.LaunchRefusal is not null)
                    RecordLaunch(job, performance.Launch,
                        performance.LaunchRefusal ?? job.EvaluationLaunchRefusal);
                PersistLocked();
            }
            token.ThrowIfCancellationRequested();
            if (!PerformancePassed(performance))
            {
                status = performance.Status == "Unavailable" ? "Unavailable"
                    : performance.Status == "Cancelled" ? "Cancelled" : "Failed";
                errorCode = status == "Cancelled"
                    ? performance.PowerRefusal is OnBattery or PowerUnknown ? performance.PowerRefusal : "cancelled"
                    : "performance_not_completed";
                return;
            }
            lock (_gate)
            {
                job.Phase = "Eligibility";
                PersistLocked();
            }
            token.ThrowIfCancellationRequested();
            if (StopForPower()) return;
            string eligibility = await _evidence.CheckEligibilityAsync(job.CandidateKey,
                job.ManagedFileName, job.Capability!, job.QualitySuiteId!,
                job.QualitySuiteVersion!.Value,
                CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(job.QualityProfileId,
                    out CandidateEvaluationProfileDefinition selectedProfile)
                    ? selectedProfile.QualitySuiteSha256 : string.Empty,
                quality.Evidence!, performance.Evidence!, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (StopForPower()) return;
            var repetitionSeal = job.QualityProfileId == CandidateEvaluationScope.GeneralChatQualityProfileId
                && job.ReviewedPublisherPin is { } reviewedPin
                ? _evidence.TryCreateRepetitionSeal(job.CandidateKey, job.ManagedFileName, reviewedPin, quality, performance)
                : null;
            lock (_gate)
            {
                job.Eligibility = eligibility;
                job.RepetitionSeal = repetitionSeal;
                PersistLocked();
            }
            status = "Completed";
            errorCode = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            status = "Cancelled";
            errorCode = "cancelled";
        }
        catch (Exception)
        {
            // No exception text or raw model response can reach the public job summary.
            status = "Failed";
            errorCode = "internal_error";
        }
        finally
        {
            Task<bool>? pendingCallbacks;
            lock (_gate)
            {
                pendingCallbacks = job.CancellationRequest;
                if (pendingCallbacks is null)
                    FinishJobLocked();
            }

            if (pendingCallbacks is not null)
            {
                // Keep the same active slot and CTS until the owned cancellation
                // dispatch (from any origin) finishes, even if the runner already left.
                WaitingForCancellationCallbacksForTests?.Invoke();
                await pendingCallbacks.ConfigureAwait(false);
                lock (_gate) FinishJobLocked();
            }
            // The local runner outcome is provisional. Finalization may refuse
            // the terminal receipt and clear eligibility if history cannot save.
            if (pendingCallbacks is null && job.ColdPublication is null) NotifyCompleted(job);
        }

        void FinishJobLocked()
        {
            job.Status = status;
            job.Phase = "Done";
            job.ErrorCode = errorCode;
            job.CompletedUtc = _utcNow();
            if (job.ColdPublication is not null)
            {
                _coldTerminal.Enqueue(job.Id);
                while (_coldTerminal.Count > CandidateColdReceiptStore.MaximumReceipts)
                    _coldJobs.Remove(_coldTerminal.Dequeue());
            }
            else
            {
                _terminal.Enqueue(job.Id);
                Prune();
                try { PersistLocked(); }
                catch (Exception)
                {
                    job.Status = "Unavailable";
                    job.ErrorCode = "summary_persistence_failed";
                    job.Eligibility = null;
                }
            }

            // Checking for a pending request and retiring this exact instance both
            // happen under the same gate. No follower can reach the retired CTS.
            job.Deadline?.Dispose();
            job.HostStopRegistration.Unregister();
            job.Cancellation.Dispose();
            job.Drained.TrySetResult();
            _active = null;
        }

        bool StopForPower()
        {
            if (PowerBlockReason() is not string reason) return false;
            status = "Cancelled";
            errorCode = reason;
            return true;
        }
    }

    /// <summary>Only a fully completed evaluation of the scope that can be recommended (general chat) may reach the
    /// policy-driven promotion hook; evaluation-only, cancelled and other-scope runs never do.</summary>
    internal static bool ShouldNotifyCompleted(string status, string? capability, bool evaluationOnly = false) =>
        !evaluationOnly && status == "Completed" && capability == CandidateGeneralChatQualitySuite.Capability;

    private void NotifyCompleted(Job job)
    {
        if (_onCompleted is null || !ShouldNotifyCompleted(job.Status, job.Capability, job.EvaluationOnly) ||
            _stopping.IsCancellationRequested || _isGamingActive?.Invoke() == true) return;
        string key = job.CandidateKey, file = job.ManagedFileName;
        // Off the job task: stopping the service must not wait for a policy-driven model switch, which has its own
        // cancellation (the stopping token) and typed refusals.
        _ = Task.Run(async () =>
        {
            try
            {
                if (!_stopping.IsCancellationRequested && _isGamingActive?.Invoke() != true)
                    await _onCompleted(key, file, _stopping).ConfigureAwait(false);
            }
            catch (Exception) { /* the callback records its own typed outcome; nothing may escape here */ }
        }, CancellationToken.None);
    }

    private static void RecordLaunch(Job job, TextLaunchDescriptor? launch, string? refusal)
    {
        if (launch is not null)
        {
            job.EvaluationLaunchFingerprint = launch.Fingerprint;
            job.EvaluationLaunchArguments = launch.Arguments.ToList();
            job.EvaluationLaunchEnvironmentNames = launch.Environment.Select(entry => entry.Split('=')[0]).ToList();
            job.RequestParity = CandidateRequestParity.Version;
        }
        job.EvaluationLaunchRefusal = refusal is null ? null : CandidateEvaluationJobStore.SanitizeReason(refusal);
    }

    private static bool QualityPassed(CandidateTextQualityRunResult run, string profileId)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveQualityProfileId(profileId,
                out CandidateEvaluationProfileDefinition profile)) return false;
        CandidateQualityEvidence? e = run.Evidence;
        return run.Committed && run.Status == "Completed" && e is { RecordVersion: 3, Completed: true,
            ExecutionStatus: "Completed", Cancelled: false, Truncated: false, ExternalFallbackUsed: false }
            && Guid.TryParseExact(e.InvocationId, "N", out _)
            && profile.MatchesQuality(e)
            && e.Environment is not null && e.ExpectedCaseCount == profile.QualityExpectedCaseCount
            && e.FailCount + e.PassCount == e.ExpectedCaseCount && e.InconclusiveCount == 0
            && e.ErrorCount == 0 && e.Cases.Count == e.ExpectedCaseCount
            && e.Cases.Select(c => c.CaseId).SequenceEqual(profile.QualityCases.Select(c => c.Id))
            && e.Cases.Zip(profile.QualityCases).All(pair => !pair.First.Truncated
                && pair.First.FinishReason == pair.Second.ExpectedFinishReason)
            && QualityRunAboveProfileFloor(e, profile);
    }

    private static bool QualityRunAboveProfileFloor(CandidateQualityEvidence evidence,
        CandidateEvaluationProfileDefinition profile)
    {
        if (profile.MinimumRunPassCount == 0) return evidence.PassCount == evidence.ExpectedCaseCount;
        Dictionary<string, CandidateQualityCaseResult> results = evidence.Cases.ToDictionary(item => item.CaseId,
            StringComparer.Ordinal);
        return evidence.PassCount >= profile.MinimumRunPassCount
            && profile.QualityCases.GroupBy(item => item.Category, StringComparer.Ordinal)
                .All(group => group.Count(item => results[item.Id].Outcome == "pass") >= profile.MinimumPassesPerCategory)
            && profile.QualityCases.Where(item => item.Critical).All(item => results[item.Id].Outcome == "pass");
    }

    private static bool PerformancePassed(CandidateTextPerformanceRunResult run)
    {
        CandidatePerformanceEvidence? e = run.Evidence;
        return run.Committed && run.Status == "Completed" && e is { RecordVersion: 3, Completed: true,
            ExecutionStatus: "Completed", Cancelled: false, Truncated: false, ExternalFallbackUsed: false }
            && e.Capability == CandidateTextQualitySuite.Capability
            && e.WorkloadId == CandidateTextPerformanceWorkload.Id
            && e.WorkloadVersion == CandidateTextPerformanceWorkload.Version
            && e.WorkloadSha256 == CandidateTextPerformanceWorkload.Sha256
            && e.ExpectedRepetitions == CandidateTextPerformanceWorkload.Repetitions
            && e.Repetitions == e.ExpectedRepetitions && e.Samples.Count == e.ExpectedRepetitions;
    }

    private static double? Metric(CandidatePerformanceEvidence? evidence, string name)
    {
        double? value = evidence?.Metrics.FirstOrDefault(metric => metric.Name == name)?.Value;
        return value is > 0 && double.IsFinite(value.Value) ? value : null;
    }

    private bool Prune()
    {
        bool changed = false;
        DateTime cutoff = _utcNow() - TerminalRetention;
        while (_terminal.Count > 0)
        {
            string oldest = _terminal.Peek();
            if (_terminal.Count <= MaximumTerminalJobs
                && _jobs.TryGetValue(oldest, out Job? oldestJob) && oldestJob.CompletedUtc > cutoff)
                break;
            _terminal.Dequeue();
            changed |= _jobs.Remove(oldest);
        }
        return changed;
    }

    private void LoadAndRecoverSummaries()
    {
        try
        {
            List<CandidateEvaluationJobStatus> persisted = _summaryStore.Load();
            bool changed = false;
            foreach (CandidateEvaluationJobStatus status in persisted.OrderBy(item => item.CompletedUtc ?? DateTime.MaxValue)
                .ThenBy(item => item.StartedUtc))
            {
                Job job = FromSnapshot(status);
                if (job.Status is "Queued" or "Running" or "Cancelling")
                {
                    job.Status = "Interrupted";
                    job.CompletedUtc = _utcNow();
                    job.ErrorCode = "core_restart_interrupted";
                    job.Eligibility = null;
                    changed = true;
                }
                _jobs.Add(job.Id, job);
                _terminal.Enqueue(job.Id);
            }
            changed |= Prune();
            if (changed) PersistLocked();
        }
        catch (Exception ex) when (IsSummaryStoreFailure(ex))
        {
            _jobs.Clear();
            _terminal.Clear();
            _summaryStoreAvailable = false;
        }
    }

    private static Job FromSnapshot(CandidateEvaluationJobStatus status) => new()
    {
        Id = status.JobId,
        CandidateKey = status.CandidateKey,
        ManagedFileName = string.Empty,
        Cancellation = new CancellationTokenSource(),
        StartedUtc = status.StartedUtc,
        Status = status.Status,
        Phase = status.Phase,
        CompletedUtc = status.CompletedUtc,
        QualityStatus = status.QualityStatus,
        QualityPassCount = status.QualityPassCount,
        QualityExpectedCount = status.QualityExpectedCount,
        PerformanceStatus = status.PerformanceStatus,
        Repetitions = status.Repetitions,
        GeneratedTokenCount = status.GeneratedTokenCount,
        PromptTokensPerSecond = status.PromptTokensPerSecond,
        DecodeTokensPerSecond = status.DecodeTokensPerSecond,
        CompletionMilliseconds = status.CompletionMilliseconds,
        TimeToFirstTokenMilliseconds = status.TimeToFirstTokenMilliseconds,
        Capability = status.Capability,
        QualitySuiteId = status.QualitySuiteId,
        QualitySuiteVersion = status.QualitySuiteVersion,
        QualityProfileId = status.QualityProfileId,
        QualityProfileVersion = status.QualityProfileVersion,
        QualityInvocationId = status.QualityInvocationId,
        PerformanceWorkloadId = status.PerformanceWorkloadId,
        PerformanceWorkloadVersion = status.PerformanceWorkloadVersion,
        Eligibility = status.Eligibility,
        ErrorCode = status.ErrorCode,
        EvaluationLaunchFingerprint = status.EvaluationLaunchFingerprint,
        EvaluationLaunchArguments = status.EvaluationLaunchArguments?.ToList(),
        EvaluationLaunchEnvironmentNames = status.EvaluationLaunchEnvironmentNames?.ToList(),
        EvaluationLaunchRefusal = status.EvaluationLaunchRefusal,
        RequestParity = status.RequestParity,
        CompletionLatencyIsLowerBound = status.CompletionLatencyIsLowerBound,
        QualityFailedCaseIds = status.QualityFailedCaseIds?.ToList()
    };

    private void EnsureSummaryStoreAvailable()
    {
        if (!_summaryStoreAvailable)
            throw new InvalidDataException("Candidate evaluation history is unavailable; existing data was preserved.");
    }

    private void PersistLocked()
    {
        EnsureSummaryStoreAvailable();
        try { _summaryStore.Save(_jobs.Values.Select(Snapshot).ToList()); }
        catch (Exception ex) when (IsSummaryStoreFailure(ex))
        {
            _summaryStoreAvailable = false;
            throw new InvalidDataException("Candidate evaluation history could not be persisted; existing data was preserved.", ex);
        }
    }

    private static bool IsSummaryStoreFailure(Exception exception) => exception is InvalidDataException
        or IOException or UnauthorizedAccessException or SecurityException or JsonException or NotSupportedException;

    private static CandidateEvaluationJobStatus Snapshot(Job job) => new()
    {
        JobId = job.Id, CandidateKey = job.CandidateKey, Status = job.Status, Phase = job.Phase,
        StartedUtc = job.StartedUtc, CompletedUtc = job.CompletedUtc,
        QualityStatus = job.QualityStatus, QualityPassCount = job.QualityPassCount,
        QualityExpectedCount = job.QualityExpectedCount, PerformanceStatus = job.PerformanceStatus,
        Repetitions = job.Repetitions, GeneratedTokenCount = job.GeneratedTokenCount,
        PromptTokensPerSecond = job.PromptTokensPerSecond, DecodeTokensPerSecond = job.DecodeTokensPerSecond,
        CompletionMilliseconds = job.CompletionMilliseconds,
        TimeToFirstTokenMilliseconds = job.TimeToFirstTokenMilliseconds,
        Capability = job.Capability, QualitySuiteId = job.QualitySuiteId,
        QualitySuiteVersion = job.QualitySuiteVersion, QualityProfileId = job.QualityProfileId,
        QualityProfileVersion = job.QualityProfileVersion, QualityInvocationId = job.QualityInvocationId,
        PerformanceWorkloadId = job.PerformanceWorkloadId,
        PerformanceWorkloadVersion = job.PerformanceWorkloadVersion, Eligibility = job.Eligibility,
        ErrorCode = job.ErrorCode,
        EvaluationLaunchFingerprint = job.EvaluationLaunchFingerprint,
        EvaluationLaunchArguments = job.EvaluationLaunchArguments?.ToList(),
        EvaluationLaunchEnvironmentNames = job.EvaluationLaunchEnvironmentNames?.ToList(),
        EvaluationLaunchRefusal = job.EvaluationLaunchRefusal,
        RequestParity = job.RequestParity,
        CompletionLatencyIsLowerBound = job.CompletionLatencyIsLowerBound,
        QualityFailedCaseIds = job.QualityFailedCaseIds?.ToList()
    };
}
