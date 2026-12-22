using System.Security.Cryptography;
using System.Collections.Immutable;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Conservative observed pass-rate inputs for a single exact Candidate/suite/profile/environment cohort.
/// This is evidence accounting only; it grants no recommendation, route, or promotion authority.</summary>
internal sealed record CandidateQualityReliabilityCohort(
    string EstimatorId,
    int AttemptCount,
    int SuccessfulRunCount,
    int? ReliabilityBasisPoints,
    bool AccountingComplete,
    bool MeetsMinimumRunCount,
    CandidateEvidenceIdentity? Identity = null,
    CandidateEvaluationEnvironment? Environment = null,
    int QualityPassRateFloorBasisPoints = 0);

/// <summary>Test seam for observing the actual resident text model. Production implementation below
/// delegates exact byte/PID/start-time validation to LocalAiProcessManager; configured role paths
/// are deliberately not part of this contract.</summary>
internal interface IActiveTextModelIdentitySource
{
    Task<(bool Healthy, string? ActivePath)> ReadAsync(CancellationToken cancellationToken);
    bool IsSameLiveModel(string activePath, string expectedSha256, bool healthy);
}

internal sealed class ActiveTextModelIdentitySource(LocalAiProcessManager process, RuntimeManagerService runtime)
    : IActiveTextModelIdentitySource
{
    public async Task<(bool Healthy, string? ActivePath)> ReadAsync(CancellationToken cancellationToken)
    {
        RuntimeManagerStatus status = await runtime.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        bool healthy = status.Backends.Any(backend => backend.Backend.StartsWith("text-", StringComparison.Ordinal)
            && backend.Healthy);
        return (healthy, status.ActiveModelPath);
    }

    public bool IsSameLiveModel(string activePath, string expectedSha256, bool healthy) =>
        process.IsActiveTextModelIdentity(healthy, activePath, process.GetActiveTextModelPath(), expectedSha256);
}

/// <summary>Owns the non-sharing lease that pins the managed file to the captured identity.</summary>
internal sealed class CandidateEvidenceIdentityReadLease(CandidateEvidenceIdentity identity, FileStream stream)
    : IDisposable
{
    private readonly FileStream _stream = stream;
    internal CandidateEvidenceIdentity Identity { get; } = identity;
    public void Dispose() => _stream.Dispose();
}

/// <summary>A fixed local workload observation, not a quality score or permission to activate a model.</summary>
internal sealed record CandidateDecodeSpeedObservation(string CandidateKey,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double? DecodeTokensPerSecond, DateTime RecordedUtc, string WorkloadId, int WorkloadVersion, string ManagedFileName,
    CandidateUtilityReviewedPublisherPin ReviewedPublisherPin, DateTime VerifiedUtc)
{
    internal string Status => DecodeTokensPerSecond.HasValue ? "measured" : "censored";
}

/// <summary>Internal producer boundary and fail-closed policy for Candidate evidence.</summary>
internal sealed partial class CandidateEvidenceService
{
    private readonly ModelDiscoveryCatalogStore _catalog;
    private readonly CandidateEvidenceStore _ledger;
    private readonly string _modelsDirectory;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<long> _readRoutingRevision;
    internal string ModelsDirectory => _modelsDirectory;

    internal CandidateEvidenceService(ModelDiscoveryCatalogStore catalog, CandidateEvidenceStore ledger,
        string modelsDirectory, Func<DateTime>? utcNow = null, Func<long>? readRoutingRevision = null)
    {
        _catalog = catalog;
        _ledger = ledger;
        _modelsDirectory = modelsDirectory;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _readRoutingRevision = readRoutingRevision ?? (() => ExecutionProfileStore.Current.RoutingRevision);
    }

    /// <summary>Evaluation producer calls this before starting work; null means identity is unknown or changed.</summary>
    internal async Task<CandidateEvidenceIdentity?> TryCaptureSnapshotAsync(
        string candidateKey, string managedFileName, CancellationToken cancellationToken,
        CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin = null)
    {
        CandidateEvidenceIdentity? identity = TryCaptureProvenanceSnapshot(candidateKey, managedFileName, out _,
            requireGeneralChatPipeline: reviewedPublisherPin is not null);
        if (identity is null || (reviewedPublisherPin is not null
            && !reviewedPublisherPin.Matches(identity.Revision, identity.LocalSha256, identity.SizeBytes))) return null;
        string? actual = await TryHashManagedFileAsync(managedFileName, identity.SizeBytes, cancellationToken)
            .ConfigureAwait(false);
        return actual == identity.LocalSha256 ? identity : null;
    }

    /// <summary>Captures a Candidate's exact bytes and keeps the non-sharing read lease alive
    /// while callers consume evidence tied to that identity.</summary>
    internal async Task<CandidateEvidenceIdentityReadLease?> TryCaptureSnapshotReadLeaseAsync(
        string candidateKey, string managedFileName, CancellationToken cancellationToken,
        bool requireOrdinaryReviewedPath = false)
    {
        CandidateEvidenceIdentity? identity = TryCaptureProvenanceSnapshot(candidateKey, managedFileName);
        if (identity is null) return null;
        FileStream? stream = TryOpenManagedFileReadLease(managedFileName, identity.SizeBytes, requireOrdinaryReviewedPath);
        if (stream is null) return null;
        try
        {
            string digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)
                .ConfigureAwait(false)).ToLowerInvariant();
            if (digest != identity.LocalSha256 || stream.Length != identity.SizeBytes
                || !(requireOrdinaryReviewedPath
                    ? IsOrdinaryReviewedManagedFilePath(managedFileName, identity.SizeBytes)
                    : IsManagedFilePathCurrent(managedFileName, identity.SizeBytes))
                || !IsProvenanceSnapshotCurrent(identity))
                return null;
            var snapshot = new CandidateEvidenceIdentityReadLease(identity, stream);
            stream = null;
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>Read-only comparison against the current exact planned launch for one managed
    /// single-file Candidate. This never launches the runtime or evaluates quality.</summary>
    internal async Task<CandidateDecodeSpeedObservation?> TryReadVerifiedDecodeSpeedAsync(
        string candidateKey, string managedFileName, string reviewedPublisherSha256, long reviewedPublisherSizeBytes,
        ITextPerformanceRuntime runtime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSingleSpeedModelFile(managedFileName)) return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        CancellationToken ct = budget.Token;
        try
        {
            CandidateEvidenceIdentity? expected = TryCaptureProvenanceSnapshot(candidateKey, managedFileName,
                out _, requireGeneralChatPipeline: true);
            // The revision-derived key does not identify publisher bytes. The exact pin
            // reviewed by Desktop must still match before hashing or planning this model.
            if (expected is null || expected.LocalSha256 != reviewedPublisherSha256
                || expected.SizeBytes != reviewedPublisherSizeBytes || !HasVerifiedPublisherPin(expected))
                return null;

            CandidateEvaluationProfileDefinition profile = CandidateEvaluationProfileCatalog.GeneralChat;
            bool IsCurrentWorkload(CandidatePerformanceEvidence item) => item.RecordVersion == 3
                && SameIdentity(item.Identity, expected) && profile.MatchesPerformance(item);

            // Avoid hashing model files when there is no usable observation.
            CandidateEvidenceLedger available = _ledger.Load();
            if (CandidateEvidenceStore.PerformanceByteAccountingWasBounded(available)
                || !available.Performance.Any(IsCurrentWorkload)) return null;

            using CandidateEvidenceIdentityReadLease? lease = await TryCaptureSnapshotReadLeaseAsync(
                candidateKey, managedFileName, ct, requireOrdinaryReviewedPath: true).ConfigureAwait(false);
            if (lease is null || !SameIdentity(lease.Identity, expected)
                || !IsOrdinaryReviewedManagedFilePath(managedFileName, expected.SizeBytes)) return null;

            string modelPath = Path.GetFullPath(Path.Combine(_modelsDirectory, managedFileName));
            long routingRevision = _readRoutingRevision();
            TextQualityRuntimeResolution planned = await runtime.ResolveForVerifiedSpeedReadAsync(modelPath, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            TextQualityRuntimeSpec? spec = planned.Spec;
            if (routingRevision != _readRoutingRevision() || planned.Refusal is not null || spec is null || spec.Launch is not { } launch
                || !CandidateEvidenceStore.ValidEnvironment(spec.Environment)
                || spec.Environment.WorkloadFingerprint != profile.PerformanceWorkloadFingerprint
                || !HasCanonicalDigest(spec.Environment.HardwareFingerprint, EvaluationHardwareFingerprint.CurrentPrefix)
                || !HasCanonicalDigest(spec.Environment.BinaryFingerprint, RuntimeDependencyFingerprint.Prefix)
                || spec.Backend is not ("text-cuda" or "text-vulkan")
                || launch.Descriptor.Version != TextLaunchDescriptor.CurrentVersion
                || !TextLaunchDescriptor.IsActualLaunchFingerprint(launch.Descriptor.Fingerprint)
                || launch.Descriptor.Fingerprint != spec.Environment.ConfigurationFingerprint
                || launch.Descriptor.Backend != spec.Backend
                || !spec.Environment.RuntimeFingerprint.StartsWith(spec.Backend + ":", StringComparison.Ordinal)
                || !CandidateLaunchScope.SamePath(launch.Descriptor.ModelPath, modelPath)
                || !CandidateLaunchScope.SamePath(launch.ModelPath, modelPath))
                return null;

            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsOrdinaryReviewedManagedFilePath(managedFileName, expected.SizeBytes)
                    || !IsProvenanceSnapshotCurrent(expected, requireGeneralChatPipeline: true)
                    || !HasVerifiedPublisherPin(expected))
                    return null;

                // Choose the latest attempt inside the final locked observation so an already
                // committed failed or ambiguous result cannot be dropped in favor of a prior pass.
                return CandidateEvidenceStore.WithGate<CandidateDecodeSpeedObservation?>(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    DateTime observed = _utcNow();
                    CandidateEvidenceLedger ledger = _ledger.Load();
                    if (CandidateEvidenceStore.PerformanceByteAccountingWasBounded(ledger)) return null;
                    var exactScope = ledger.Performance.Where(item =>
                        IsCurrentWorkload(item) && SameEnvironment(item.Environment, spec.Environment)).ToArray();
                    // A saved speed is only advisory for the launch configuration observed
                    // in this request, not for a newer local execution-profile revision.
                    return routingRevision == _readRoutingRevision()
                        && IsOrdinaryReviewedManagedFilePath(managedFileName, expected.SizeBytes)
                        ? ProjectVerifiedDecodeSpeed(exactScope, lease.Identity, observed, ledger)
                        : null;
                });
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    // Already scoped to the exact admitted publisher bytes and planned launch environment.
    // Select first, then classify: a newer cap-hit must never uncover an older successful speed.
    internal static CandidateDecodeSpeedObservation? ProjectVerifiedDecodeSpeed(
        IReadOnlyCollection<CandidatePerformanceEvidence> exactScope, CandidateEvidenceIdentity identity, DateTime observed,
        CandidateEvidenceLedger? retainedLedger = null)
    {
        CandidatePerformanceEvidence? latest = LatestUnique(exactScope, item => item.RecordedUtc);
        if (latest is null || !PerformanceComplete(latest) || observed.Kind != DateTimeKind.Utc
            || latest.RecordedUtc.Kind != DateTimeKind.Utc || latest.RecordedUtc <= DateTime.UnixEpoch || latest.RecordedUtc > observed
            || latest.Samples.Any(sample => sample.FinishReason is not ("stop" or "length"))) return null;

        // Count retention keeps the newest rows, but may split a timestamp tie.
        // An exact row at the retained boundary could have a discarded peer at
        // the same timestamp. A strictly newer row is not affected by that cut.
        if (retainedLedger is not null && retainedLedger.Performance.Count >= CandidateEvidenceStore.MaximumRecordsPerKind
            && latest.RecordedUtc <= retainedLedger.Performance.Min(item => item.RecordedUtc)) return null;

        CandidateMeasuredMetric? decode = latest.Metrics.SingleOrDefault(item =>
            item.Name == CandidatePerformanceMetric.DecodeTokensPerSecondId
            && item.Unit == CandidatePerformanceMetric.TokensPerSecondUnit);
        if (decode is null || !double.IsFinite(decode.Value) || decode.Value <= 0) return null;
        // The ledger validates the serialized aggregate within a numeric tolerance.
        // Show the weighted rate from the same admitted repetitions, not that tolerated drift.
        if (latest.Samples.Any(sample => sample.GeneratedTokens <= 0
            || !double.IsFinite(sample.DecodeMilliseconds) || sample.DecodeMilliseconds <= 0)) return null;
        double decodeMilliseconds = latest.Samples.Sum(sample => sample.DecodeMilliseconds);
        if (!double.IsFinite(decodeMilliseconds)) return null;
        double rate = 1000d * latest.Samples.Sum(sample => (long)sample.GeneratedTokens) / decodeMilliseconds;
        if (!double.IsFinite(rate) || rate <= 0) return null;
        bool censored = latest.Samples.Any(sample => sample.FinishReason == "length");
        return new(identity.CandidateKey, censored ? null : rate,
            latest.RecordedUtc, latest.WorkloadId, latest.WorkloadVersion,
            identity.ManagedFileName, new(identity.LocalSha256, identity.SizeBytes), observed);
    }

    private static bool IsSingleSpeedModelFile(string name) => ExactTextModelProof.IsEligibleManagedFileName(name);

    private static bool HasCanonicalDigest(string fingerprint, string prefix) =>
        fingerprint.StartsWith(prefix, StringComparison.Ordinal)
        && fingerprint.Length == prefix.Length + 64
        && ModelDiscoveryIdentity.NormalizeSha256(fingerprint[prefix.Length..]) == fingerprint[prefix.Length..];

    private bool HasVerifiedPublisherPin(CandidateEvidenceIdentity identity)
    {
        ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item =>
            item.Key == identity.CandidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
        ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(
            _modelsDirectory, identity.ManagedFileName);
        return identity.SizeBytes > 0 && candidate is not null
            && candidate.DeclaredSizeBytes == identity.SizeBytes && candidate.DeclaredSha256 == identity.LocalSha256
            && provenance is not null && provenance.IntegrityStatus == "verified"
            && provenance.SizeBytes == identity.SizeBytes && provenance.ExpectedSha256 == identity.LocalSha256
            && provenance.ComputedSha256 == identity.LocalSha256
            && provenance.RepoId == identity.RepoId && provenance.Revision == identity.Revision
            && provenance.RepoFilePath == identity.RepoFilePath && provenance.PinnedSourceUrl == identity.PinnedSourceUrl;
    }

    /// <summary>Returns the current Candidate/provenance identity without rereading a multi-GB
    /// artifact. Exact Force may use this only when the process manager also proves that the
    /// healthy resident runtime was freshly loaded from the same SHA-256. A nonresident load must
    /// still hash the file under a read lease before launching.</summary>
    internal CandidateEvidenceIdentity? TryCaptureProvenanceSnapshot(string candidateKey, string managedFileName)
        => TryCaptureProvenanceSnapshot(candidateKey, managedFileName, out _);

    internal CandidateEvidenceIdentity? TryCaptureProvenanceSnapshot(
        string candidateKey, string managedFileName, out string? rejectionCode,
        bool requireGeneralChatPipeline = false)
    {
        rejectionCode = "ProvenanceUnavailable";
        if (!ModelDiscoveryIdentity.IsSafeKey(candidateKey)
            || !ModelDownloadProvenanceManifestStore.IsSafeFileName(managedFileName))
        {
            rejectionCode = "Invalid";
            return null;
        }
        try
        {
            ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item =>
                item.Key == candidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
            if (candidate is null || candidate.RepoFilePath is null
                || candidate.RepoFilePath.Split('/')[^1] != managedFileName)
            {
                rejectionCode = "NotFound";
                return null;
            }
            if (requireGeneralChatPipeline && !GeneralChatPublisherPipeline.AllowsGeneralChat(candidate.DeclaredPipelineTag))
            {
                rejectionCode = GeneralChatPublisherPipeline.EvaluationRefusal;
                return null;
            }
            ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(_modelsDirectory, managedFileName);
            if (provenance is null || provenance.Revision is null || provenance.RepoFilePath is null
                || provenance.PinnedSourceUrl is null || provenance.ComputedSha256 is null
                || provenance.SizeBytes < 0
                || candidate.RepoId != provenance.RepoId || candidate.Revision != provenance.Revision
                || candidate.RepoFilePath != provenance.RepoFilePath
                || candidate.PinnedUrl != provenance.PinnedSourceUrl
                || ModelDiscoveryIdentity.NormalizeSha256(provenance.ComputedSha256) != provenance.ComputedSha256)
                return null;

            string? licenseRejection = CandidateLicenseEvidenceRejection(candidate, provenance);
            if (licenseRejection is not null)
            {
                rejectionCode = licenseRejection;
                return null;
            }

            var identity = new CandidateEvidenceIdentity
            {
                Provider = candidate.Provider, CandidateKey = candidate.Key, RepoId = candidate.RepoId,
                Revision = candidate.Revision, RepoFilePath = candidate.RepoFilePath,
                PinnedSourceUrl = candidate.PinnedUrl, ManagedFileName = managedFileName,
                SizeBytes = provenance.SizeBytes, LocalSha256 = provenance.ComputedSha256
            };
            if (!CandidateEvidenceStore.ValidIdentity(identity)) return null;
            rejectionCode = null;
            return identity;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Checks that the current stored license evidence is present and still names the candidate
    /// revision and, when supplied, the exact bytes that were evaluated for activation.</summary>
    internal string? CheckActivationLicenseEvidence(string candidateKey, string managedFileName,
        CandidateProofSide? evaluatedSide)
    {
        if (!ModelDiscoveryIdentity.IsSafeKey(candidateKey)
            || !ModelDownloadProvenanceManifestStore.IsSafeFileName(managedFileName))
            return "licence_evidence_changed";

        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item =>
                    item.Key == candidateKey && item.Lifecycle == "Candidate" && item.Disposition == "active");
                if (candidate is null || candidate.RepoFilePath is null
                    || candidate.RepoFilePath.Split('/')[^1] != managedFileName)
                    return "licence_evidence_changed";

                ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(
                    _modelsDirectory, managedFileName);
                if (provenance is null || provenance.LicenseMetadataStatus == ModelLicenseMetadataStatus.NotProvided)
                    return "licence_evidence_missing";
                if (CandidateLicenseEvidenceRejection(candidate, provenance) is not null)
                    return "licence_evidence_changed";

                string? normalizedSha256 = ModelDiscoveryIdentity.NormalizeSha256(provenance.ComputedSha256);
                if (provenance.Revision != candidate.Revision
                    || provenance.RepoId != candidate.RepoId
                    || provenance.RepoFilePath != candidate.RepoFilePath
                    || provenance.PinnedSourceUrl != candidate.PinnedUrl
                    || provenance.SizeBytes <= 0
                    || normalizedSha256 is null
                    || normalizedSha256 != provenance.ComputedSha256)
                    return "licence_evidence_changed";

                if (evaluatedSide is not null)
                {
                    CandidateProofIdentity identity = evaluatedSide.Identity;
                    if (identity.CandidateKey != candidate.Key
                        || identity.RepoId != candidate.RepoId
                        || identity.Revision != provenance.Revision
                        || identity.RepoFilePath != provenance.RepoFilePath
                        || identity.PinnedSourceUrl != provenance.PinnedSourceUrl
                        || identity.ManagedFileName != managedFileName
                        || identity.SizeBytes != provenance.SizeBytes
                        || identity.LocalSha256 != normalizedSha256)
                        return "licence_evidence_changed";
                }
                else
                {
                    var currentIdentity = new CandidateEvidenceIdentity
                    {
                        Provider = candidate.Provider,
                        CandidateKey = candidate.Key,
                        RepoId = candidate.RepoId,
                        Revision = candidate.Revision,
                        RepoFilePath = candidate.RepoFilePath,
                        PinnedSourceUrl = candidate.PinnedUrl,
                        ManagedFileName = managedFileName,
                        SizeBytes = provenance.SizeBytes,
                        LocalSha256 = normalizedSha256
                    };
                    CandidateEvidenceLedger ledger = _ledger.Load();
                    bool qualityChanged = ledger.Quality.Any(item => IsSameCandidateFile(item.Identity))
                        && !ledger.Quality.Any(item => SameIdentity(item.Identity, currentIdentity));
                    bool performanceChanged = ledger.Performance.Any(item => IsSameCandidateFile(item.Identity))
                        && !ledger.Performance.Any(item => SameIdentity(item.Identity, currentIdentity));
                    if (qualityChanged || performanceChanged)
                        return "licence_evidence_changed";

                    bool IsSameCandidateFile(CandidateEvidenceIdentity identity) =>
                        identity.CandidateKey == candidate.Key && identity.ManagedFileName == managedFileName;
                }

                return null;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return "licence_evidence_changed";
        }
    }

    /// <summary>Captures the current exact managed bytes and keeps them stable through the Pending CAS.</summary>
    internal async Task<CandidateEvidenceIdentityReadLease?> CaptureActivationLicenseEvidenceReadLeaseAsync(string candidateKey,
        string managedFileName, CandidateProofSide? evaluatedSide, CancellationToken cancellationToken)
    {
        if (CheckActivationLicenseEvidence(candidateKey, managedFileName, evaluatedSide) is not null) return null;

        CandidateEvidenceIdentityReadLease? current = await TryCaptureSnapshotReadLeaseAsync(
            candidateKey, managedFileName, cancellationToken).ConfigureAwait(false);
        if (current is not null && (evaluatedSide is null || SameIdentity(current.Identity, new CandidateEvidenceIdentity
            {
                Provider = evaluatedSide.Identity.Provider,
                CandidateKey = evaluatedSide.Identity.CandidateKey,
                RepoId = evaluatedSide.Identity.RepoId,
                Revision = evaluatedSide.Identity.Revision,
                RepoFilePath = evaluatedSide.Identity.RepoFilePath,
                PinnedSourceUrl = evaluatedSide.Identity.PinnedSourceUrl,
                ManagedFileName = evaluatedSide.Identity.ManagedFileName,
                SizeBytes = evaluatedSide.Identity.SizeBytes,
                LocalSha256 = evaluatedSide.Identity.LocalSha256
            })))
            return current;

        current?.Dispose();
        return null;
    }

    private static string? CandidateLicenseEvidenceRejection(
        ModelDiscoveryCandidate candidate, ModelDownloadProvenance provenance)
    {
        if (provenance.LicenseMetadataStatus == ModelLicenseMetadataStatus.NotProvided)
            return "LicenseEvidenceMissing";

        string expectedStatus = ModelLicenseReviewRules.GetMetadataStatus(
            candidate.DeclaredLicense, metadataRetrieved: true);
        string? expectedLicense = string.IsNullOrWhiteSpace(candidate.DeclaredLicense)
            ? null : candidate.DeclaredLicense;
        if (!string.Equals(provenance.LicenseMetadataStatus, expectedStatus, StringComparison.Ordinal)
            || !string.Equals(provenance.PublisherDeclaredLicense, expectedLicense, StringComparison.Ordinal))
            return "LicenseMetadataChanged";

        bool expectedReview = ModelLicenseReviewRules.RequiresReview(
            candidate.DeclaredLicense, metadataRetrieved: true);
        if (provenance.ReviewRequired != expectedReview
            || provenance.ReviewAcknowledged != expectedReview
            || provenance.ReviewAcknowledgedUtc.HasValue != expectedReview)
            return "LicenseReviewRequired";
        return null;
    }

    internal sealed record RepetitionReceiptSeal(
        string CandidateKey, string ManagedFileName, string QualityInvocationId, string QualityDigest,
        DateTime RecordedUtc, string PerformanceDigest, string ProvenanceDigest);

    // Optional observation of an actual local run. Do not use this proof for any result,
    // policy or authorization decision, and do not let an unavailable advisory fail a job.
    internal RepetitionReceiptSeal? TryCreateRepetitionSeal(string key, string file,
        CandidateEvaluationReviewedPublisherPin pin, CandidateTextQualityRunResult quality, CandidateTextPerformanceRunResult performance)
    {
        if (quality is not { Status: "Completed", Committed: true, LaunchRefusal: null,
                Evidence: { Environment: { } qualityEnv } q, Launch: { } qualityLaunch }
            || performance is not { Status: "Completed", Committed: true, LaunchRefusal: null,
                Evidence: { Environment: { } performanceEnv } p, Launch: { } performanceLaunch }
            || !TextLaunchDescriptor.IsActualLaunchFingerprint(qualityLaunch.Fingerprint)
            || qualityLaunch.Fingerprint != performanceLaunch.Fingerprint
            || qualityLaunch.Fingerprint != qualityEnv.ConfigurationFingerprint
            || !SameExecutionEnvironment(qualityEnv, performanceEnv)
            || !SameIdentity(q.Identity, p.Identity) || q.Identity.CandidateKey != key || q.Identity.ManagedFileName != file
            || !pin.Matches(q.Identity.Revision, q.Identity.LocalSha256, q.Identity.SizeBytes)
            || !CandidateLaunchScope.SamePath(qualityLaunch.ModelPath, Path.Combine(_modelsDirectory, file))
            || !CandidateLaunchScope.SamePath(performanceLaunch.ModelPath, Path.Combine(_modelsDirectory, file))
            || q.RecordVersion != 3 || p.RecordVersion != 3 || q.RecordedUtc > p.RecordedUtc
            || !CandidateEvaluationProfileCatalog.TryResolveCapability(CandidateEvaluationScope.GeneralChatCapability, out var profile)
            || !profile.MatchesQuality(q) || !profile.MatchesPerformance(p))
            return null;

        if (!Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot)) return null;
        try
        {
            if (CurrentRepetitionProvenance(q.Identity) is not string source) return null;
            return new(key, file, q.InvocationId, CandidateUtilityProofDigest.QualityCohort([q]),
                p.RecordedUtc, CandidateUtilityProofDigest.Performance(p), source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or System.Text.Json.JsonException or NotSupportedException)
        { return null; }
        finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
    }

    internal CandidateObservedRepetitions? ReadRecordedRepetitions(string jobId, RepetitionReceiptSeal seal)
    {
        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                return CandidateEvidenceStore.TryWithGate<CandidateObservedRepetitions>(() =>
                {
                    CandidateEvidenceLedger ledger = _ledger.Load();
                    CandidateQualityEvidence[] quality = ledger.Quality.Where(item => item.InvocationId == seal.QualityInvocationId)
                        .Take(2).ToArray();
                    CandidatePerformanceEvidence[] performance = ledger.Performance.Where(item => item.RecordedUtc == seal.RecordedUtc
                        && item.Identity.CandidateKey == seal.CandidateKey && item.Identity.ManagedFileName == seal.ManagedFileName)
                        .Take(2).ToArray();
                    if (quality is not [{ } q] || performance is not [{ } p] || !SameIdentity(q.Identity, p.Identity)
                        || CandidateUtilityProofDigest.QualityCohort([q]) != seal.QualityDigest
                        || CandidateUtilityProofDigest.Performance(p) != seal.PerformanceDigest
                        || CurrentRepetitionProvenance(p.Identity) != seal.ProvenanceDigest)
                        return null;
                    return SummarizeRecordedRepetitions(jobId, p);
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or System.Text.Json.JsonException or NotSupportedException)
        { return null; }
    }

    private string? CurrentRepetitionProvenance(CandidateEvidenceIdentity exact)
    {
        if (!IsManagedFilePathCurrent(exact.ManagedFileName, exact.SizeBytes)
            || !IsProvenanceSnapshotCurrent(exact, requireGeneralChatPipeline: true) || !HasVerifiedPublisherPin(exact))
            return null;
        ModelDiscoveryCandidate? candidate = _catalog.Load().Candidates.SingleOrDefault(item => item.Key == exact.CandidateKey);
        ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(_modelsDirectory, exact.ManagedFileName);
        if (candidate is null || provenance is null || provenance.FileLastWriteUtc
            != File.GetLastWriteTimeUtc(Path.Combine(_modelsDirectory, exact.ManagedFileName))) return null;
        // This is historical evidence guarded by current metadata, not a byte-at-use receipt.
        return CandidateUtilityProofDigest.Provenance(candidate, provenance);
    }

    private static CandidateObservedRepetitions? SummarizeRecordedRepetitions(string jobId, CandidatePerformanceEvidence evidence)
    {
        if (evidence is not { RecordVersion: 3, Completed: true, ExecutionStatus: "Completed",
                Cancelled: false, Truncated: false, ExternalFallbackUsed: false }
            || evidence.Samples.Count != evidence.ExpectedRepetitions || evidence.Repetitions != evidence.Samples.Count
            || evidence.Samples.Count is < 2 or > 16)
            return null;

        // The ledger already validates ordinals, native sample coherence and workload.
        // Do not infer hidden or unobserved prompt tokens from timed prompt counts.
        int zero = 0, positive = 0, capped = 0;
        bool varies = false;
        (int Cached, int Whole)? first = null;
        double minRate = double.PositiveInfinity, maxRate = 0;
        foreach (var sample in evidence.Samples)
        {
            if (sample.FinishReason == "length") capped++;
            (int Cached, int Whole)? ratio = sample.CachedPromptTokens switch
            {
                0 => (0, 1),
                > 0 and int count when sample.WholePromptTokens is > 0 and int whole => (count, whole),
                _ => null
            };
            if (ratio is { } known)
            {
                if (known.Cached == 0) zero++; else positive++;
                first ??= known;
                varies |= (long)first.Value.Cached * known.Whole != (long)known.Cached * first.Value.Whole;
            }
            double rate = 1000d * sample.GeneratedTokens / sample.DecodeMilliseconds;
            if (!double.IsFinite(rate) || rate is <= 0 or > 1_000_000_000) return null;
            minRate = Math.Min(minRate, rate);
            maxRate = Math.Max(maxRate, rate);
        }
        return new(jobId, evidence.RecordedUtc, evidence.Samples.Count, zero, positive, evidence.Samples.Count - zero - positive,
            capped, varies, evidence.Samples.Min(s => s.TimeToFirstTokenMilliseconds),
            evidence.Samples.Max(s => s.TimeToFirstTokenMilliseconds), minRate, maxRate);
    }

    internal bool IsProvenanceSnapshotCurrent(CandidateEvidenceIdentity expected, bool requireGeneralChatPipeline = false)
    {
        ArgumentNullException.ThrowIfNull(expected);
        CandidateEvidenceIdentity? current = TryCaptureProvenanceSnapshot(expected.CandidateKey, expected.ManagedFileName, out _,
            requireGeneralChatPipeline);
        return current is not null && SameIdentity(expected, current);
    }

    /// <summary>
    /// Linearizes the last Candidate/provenance validation with the act of initiating the runtime.
    /// Catalog and provenance writes use the same gate, so a metadata change cannot slip between
    /// this check and StartAsync being invoked. Runtime loading and inference happen after the gate
    /// is released.
    /// </summary>
    internal bool TryBeginEvaluation<TSession>(CandidateEvidenceIdentity expected,
        Func<Task<TSession>> startRuntime, out Task<TSession>? startTask,
        CandidateEvaluationReviewedPublisherPin? reviewedPublisherPin = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(startRuntime);
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            if (!IsProvenanceSnapshotCurrent(expected, requireGeneralChatPipeline: reviewedPublisherPin is not null)
                || (reviewedPublisherPin is not null && (!reviewedPublisherPin.Matches(expected.Revision, expected.LocalSha256, expected.SizeBytes) || !HasVerifiedPublisherPin(expected))))
            {
                startTask = null;
                return false;
            }

            startTask = startRuntime();
            return true;
        }
    }

    /// <summary>
    /// Accounts for unique v3 invocations in one exact scope. Failed/cancelled runs with known
    /// scope remain in the denominator; unknown-scope attempts, matching legacy records, or a
    /// saturated bounded ledger make the cohort incomplete rather than silently improving its rate.
    /// </summary>
    internal CandidateQualityReliabilityCohort BuildQualityReliabilityCohort(
        CandidateEvidenceIdentity identity,
        CandidateEvaluationEnvironment? environment,
        int minimumQualityPassRateBasisPoints,
        int minimumQualityRunCount,
        CandidateEvidenceLedger? knownLedger = null)
    {
        if (environment is null || !CandidateEvaluationProfileCatalog.TryResolveQualityWorkload(environment.WorkloadFingerprint,
                out CandidateEvaluationProfileDefinition profile))
            return new(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1, 0, 0, null, false, false);
        if (!CandidateEvidenceStore.ValidIdentity(identity)
            || !CandidateEvidenceStore.ValidEnvironment(environment)
            || environment.WorkloadFingerprint != profile.QualityWorkloadFingerprint
            || minimumQualityPassRateBasisPoints is < 1 or > 10000
            || minimumQualityRunCount < profile.MinimumPolicyRunCount
            || minimumQualityRunCount > CandidateEvidenceStore.MaximumRecordsPerKind
            || minimumQualityPassRateBasisPoints < profile.MinimumPolicyPassRateBasisPoints)
            return new(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
                0, 0, null, false, false);

        CandidateEvidenceLedger ledger;
        try { ledger = knownLedger ?? _ledger.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
                0, 0, null, false, false);
        }

        return BuildQualityReliabilityCohortFromLedger(identity, environment,
            minimumQualityPassRateBasisPoints, minimumQualityRunCount, profile, ledger);
    }

    private static CandidateQualityReliabilityCohort BuildQualityReliabilityCohortFromLedger(
        CandidateEvidenceIdentity identity, CandidateEvaluationEnvironment environment,
        int minimumQualityPassRateBasisPoints, int minimumQualityRunCount,
        CandidateEvaluationProfileDefinition profile, CandidateEvidenceLedger ledger)
    {
        bool SameCandidateSuite(CandidateQualityEvidence item) => SameIdentity(item.Identity, identity)
            && profile.MatchesQualitySuiteIdentity(item);

        CandidateQualityEvidence[] relevant = ledger.Quality
            .Where(item => item.RecordVersion == 3 && SameCandidateSuite(item)
                && profile.MatchesQuality(item))
            .ToArray();
        CandidateQualityEvidence[] attempts = relevant
            .Where(item => item.Environment is not null && SameEnvironment(item.Environment, environment))
            .ToArray();

        bool legacyCouldOverlap = ledger.Quality.Any(item => (item.RecordVersion is 1 or 2)
            && SameCandidateSuite(item));
        bool unscopedAttempt = relevant.Any(item => item.Environment is null);
        // The ledger is intentionally bounded. At capacity, it may have evicted an earlier failed
        // invocation from this cohort; the retained suffix is not a complete reliability sample.
        bool retentionMayHaveEvictedAttempts = CandidateEvidenceStore.QualityAccountingWasBounded(ledger);
        bool accountingComplete = !legacyCouldOverlap && !unscopedAttempt && !retentionMayHaveEvictedAttempts;

        int successful = attempts.Count(item => ReliabilitySuccess(item,
            Math.Max(minimumQualityPassRateBasisPoints, profile.MinimumPolicyPassRateBasisPoints), profile));
        int? rate = accountingComplete && attempts.Length >= minimumQualityRunCount
            ? (int)((long)successful * 10000 / attempts.Length)
            : null;
        return new(CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
            attempts.Length, successful, rate, accountingComplete,
            accountingComplete && attempts.Length >= minimumQualityRunCount,
            identity, environment, minimumQualityPassRateBasisPoints);
    }

    /// <summary>
    /// Compares a Candidate with an explicitly selected reference Candidate against exact evidence and policy.
    /// The reference is not inferred to be the installed active model; a positive result grants no route,
    /// recommendation, promotion, or state-change authority.
    /// </summary>
    internal async Task<CandidateUtilityComparisonResult> CompareCandidateToReferenceCandidateAsync(
        CandidateUtilityPolicyDefinition? policy,
        string candidateKey, string candidateManagedFileName,
        string referenceCandidateKey, string referenceManagedFileName,
        CandidateEvaluationEnvironment qualityEnvironment,
        CandidateEvaluationEnvironment performanceEnvironment,
        CancellationToken cancellationToken)
    {
        return await CompareCandidateCoreAsync(policy, candidateKey, candidateManagedFileName,
            referenceCandidateKey, referenceManagedFileName, qualityEnvironment, performanceEnvironment,
            null, cancellationToken).ConfigureAwait(false);
    }

    // The Windows managed model directory cannot distinguish case aliases. Count
    // both spellings as a collision, but only adopt an exact ordinal basename.
    private ModelDiscoveryCandidate[] ReadActiveReferenceRows(string file) =>
        _catalog.Load().Candidates.Where(item => item.Lifecycle == "Candidate"
            && item.Disposition == "active"
            && string.Equals(item.RepoFilePath.Split('/')[^1], file, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();

    private static bool HasExactActiveReferenceRow(ModelDiscoveryCandidate[] rows, string file) =>
        rows.Length == 1 && string.Equals(rows[0].RepoFilePath.Split('/')[^1], file, StringComparison.Ordinal);

    private bool IsExactActiveReferenceMapping(CandidateEvidenceIdentity incumbent)
    {
        ModelDiscoveryCandidate[] rows = ReadActiveReferenceRows(incumbent.ManagedFileName);
        return HasExactActiveReferenceRow(rows, incumbent.ManagedFileName) && rows[0].Key == incumbent.CandidateKey;
    }

    internal CandidateEvidenceIdentity? TryCaptureDecodeReferenceIdentity(string? path)
    {
        if (!IsManagedActivePath(path)) return null;
        string file = Path.GetFileName(path!);
        try
        {
            ModelDiscoveryCandidate[] matches = ReadActiveReferenceRows(file);
            return HasExactActiveReferenceRow(matches, file) ? TryCaptureProvenanceSnapshot(matches[0].Key, file) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return null; }
    }

    internal bool IsReviewedEvaluationPublisherPinCurrent(string candidateKey, string managedFileName,
        CandidateEvaluationReviewedPublisherPin pin) =>
        IsReviewedPublisherPinCurrent(candidateKey, managedFileName,
            identity => pin.Matches(identity.Revision, identity.LocalSha256, identity.SizeBytes));

    internal bool IsReviewedComparisonPublisherPinCurrent(string candidateKey, string managedFileName,
        CandidateUtilityReviewedPublisherPin pin) =>
        IsReviewedPublisherPinCurrent(candidateKey, managedFileName,
            identity => pin.Matches(identity.LocalSha256, identity.SizeBytes), requireOrdinaryPath: true);

    private bool IsReviewedPublisherPinCurrent(string candidateKey, string managedFileName,
        Func<CandidateEvidenceIdentity, bool> match, bool requireOrdinaryPath = false)
    {
        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                CandidateEvidenceIdentity? identity = TryCaptureProvenanceSnapshot(candidateKey, managedFileName);
                return identity is not null && match(identity)
                    && (requireOrdinaryPath
                        ? IsOrdinaryReviewedManagedFilePath(managedFileName, identity.SizeBytes)
                        : IsManagedFilePathCurrent(managedFileName, identity.SizeBytes))
                    && HasVerifiedPublisherPin(identity);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Compares against exactly one active managed Candidate only when the live text runtime
    /// has a current process-bound SHA proof. The active model is byte-pinned under a read lease
    /// across the comparison and runtime identity is rechecked before returning any winner.</summary>
    internal async Task<CandidateUtilityComparisonResult> CompareCandidateToActiveReferenceCandidateAsync(
        CandidateUtilityPolicyDefinition? policy,
        string candidateKey, string candidateManagedFileName,
        CandidateEvaluationEnvironment qualityEnvironment,
        CandidateEvaluationEnvironment performanceEnvironment,
        IActiveTextModelIdentitySource activeSource,
        CancellationToken cancellationToken, string? expectedDecodeReferencePath = null,
        CandidateEvidenceIdentity? expectedDecodeReference = null,
        CandidateUtilityReviewedPublisherPin? reviewedPublisherPin = null)
    {
        ArgumentNullException.ThrowIfNull(activeSource);
        if (reviewedPublisherPin is not null
            && !IsReviewedComparisonPublisherPinCurrent(candidateKey, candidateManagedFileName, reviewedPublisherPin))
            return NoUtilityWinner("comparison_reviewed_pin_changed");
        (bool healthy, string? activePath) = await activeSource.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!healthy || !IsManagedActivePath(activePath)) return NoUtilityWinner("active_runtime_identity_unavailable");

        // Advisory evidence must be tied to the exact reference whose execution scope the
        // caller resolved. A reference swap must not attach a different model to that scope.
        bool includeDecodeSpeed = reviewedPublisherPin is not null && expectedDecodeReferencePath is not null
            && PathsEqual(activePath!, expectedDecodeReferencePath);
        string activeFile = Path.GetFileName(activePath!);
        ModelDiscoveryCandidate[] candidates;
        try
        {
            candidates = ReadActiveReferenceRows(activeFile);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return NoUtilityWinner("active_candidate_catalog_unavailable");
        }
        // A filename collision among active Candidates is ambiguous even if current provenance
        // happens to validate only one row; do not let basename-based resolution choose it.
        if (candidates.Length > 1) return NoUtilityWinner("active_candidate_mapping_ambiguous");
        if (!HasExactActiveReferenceRow(candidates, activeFile))
            return NoUtilityWinner("active_candidate_mapping_missing");

        CandidateEvidenceIdentity[] mapped = candidates.Select(item => TryCaptureProvenanceSnapshot(item.Key, activeFile))
            .Where(item => item is not null).Cast<CandidateEvidenceIdentity>().ToArray();
        if (mapped.Length != 1) return NoUtilityWinner(mapped.Length == 0
            ? "active_candidate_mapping_missing" : "active_candidate_mapping_ambiguous");

        CandidateEvidenceIdentity active = mapped[0];
        includeDecodeSpeed = includeDecodeSpeed && expectedDecodeReference is not null
            && SameIdentity(active, expectedDecodeReference);
        using FileStream? lease = TryOpenManagedFileReadLease(activeFile, active.SizeBytes,
            requireOrdinaryReviewedPath: reviewedPublisherPin is not null);
        if (lease is null || !PathsEqual(activePath!, Path.Combine(_modelsDirectory, activeFile)))
            return NoUtilityWinner("active_model_file_unavailable");
        string digest;
        try
        {
            digest = Convert.ToHexString(await SHA256.HashDataAsync(lease, cancellationToken).ConfigureAwait(false))
                .ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NoUtilityWinner("active_model_file_unavailable");
        }
        if (digest != active.LocalSha256 || lease.Length != active.SizeBytes
            || !activeSource.IsSameLiveModel(activePath!, digest, healthy))
            return NoUtilityWinner("active_model_proof_stale");

        // Existing explicit-reference contract remains unchanged. This extra non-sharing read lease
        // keeps the active reference bytes stable for its entire evidence comparison.
        CandidateUtilityComparisonResult result = await CompareCandidateCoreAsync(
            policy, candidateKey, candidateManagedFileName, active.CandidateKey, active.ManagedFileName,
            qualityEnvironment, performanceEnvironment, active, cancellationToken, includeDecodeSpeed,
            reviewedPublisherPin, requireCurrentPositiveEvidence: reviewedPublisherPin is not null).ConfigureAwait(false);

        (bool finalHealthy, string? finalPath) = await activeSource.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!finalHealthy || !PathsEqual(activePath!, finalPath)
            || !activeSource.IsSameLiveModel(activePath!, digest, finalHealthy)
            || TryCaptureDecodeReferenceIdentity(activePath) is not { } currentActive
            || !SameIdentity(active, currentActive) || !IsProvenanceSnapshotCurrent(active)
            || reviewedPublisherPin is not null && !IsComparisonOrdinaryPathCurrent(activeFile, active.SizeBytes))
            return NoUtilityWinner("active_runtime_changed_during_comparison");
        if (reviewedPublisherPin is not null
            && !IsReviewedComparisonPublisherPinCurrent(candidateKey, candidateManagedFileName, reviewedPublisherPin))
            return NoUtilityWinner("comparison_reviewed_pin_changed");
        if (result.PositiveEvidenceLedger is not null && !IsCurrentPositiveComparisonEvidence(result, cancellationToken))
            return NoUtilityWinner("comparison_evidence_changed_during_comparison");
        CandidateDecodeSpeedComparison? speed = ReadCurrentComparisonDecodeSpeed(result, cancellationToken);
        // Time and ledger reads are not a path witness. Recheck both exact
        // ordinary paths after them, without weakening unreviewed compatibility.
        if (reviewedPublisherPin is not null)
        {
            if (!IsReviewedComparisonPublisherPinCurrent(candidateKey, candidateManagedFileName, reviewedPublisherPin))
                return NoUtilityWinner("comparison_reviewed_pin_changed");
            if (!IsComparisonOrdinaryPathCurrent(activeFile, active.SizeBytes))
                return NoUtilityWinner("active_runtime_changed_during_comparison");
        }
        return result with
        {
            DecodeSpeed = speed,
            // Even a measured NoWinner publishes observations of this exact
            // reference. Carry the identity only to its final read-only fence.
            VerifiedActiveReference = includeDecodeSpeed
                && (result.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin || speed is not null)
                ? CandidateProofIdentity.From(active) : null
        };
    }

    /// <summary>One read-only metadata and ledger observation after the caller's last asynchronous fence.
    /// This does not rehash either model, rerun a benchmark or change the policy disposition.</summary>
    internal CandidateDecodeSpeedComparison? ReadCurrentComparisonDecodeSpeed(
        CandidateUtilityComparisonResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (result.DecodeSpeed is not { } observation || result.DecodeSpeedLedger is not { } expected
            || !Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot))
            return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateTime now = _utcNow();
            return now.Kind == DateTimeKind.Utc && now >= observation.VerifiedUtc.UtcDateTime
                && IsCurrentDecodeSubject(expected.Challenger) && IsCurrentDecodeSubject(expected.Incumbent)
                && CaptureComparisonLedgerDigest(expected, _ledger.Load()) == expected.ScopeDigest ? observation : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        { return null; }
        finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
    }

    // Margin evidence is independent from whether advisory decode speed was
    // available. This is a bounded, non-waiting ledger observation only.
    internal bool IsCurrentPositiveComparisonEvidence(CandidateUtilityComparisonResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (result.Disposition != CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
            || result.PositiveEvidenceLedger is not { } expected
            || !Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot))
            return false;
        try
        {
            bool current = CaptureComparisonLedgerDigest(expected, _ledger.Load()) == expected.ScopeDigest;
            ct.ThrowIfCancellationRequested();
            return current;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException)
        { return false; }
        finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
    }

    private bool IsComparisonOrdinaryPathCurrent(string name, long size)
    {
        try { return IsOrdinaryReviewedManagedFilePath(name, size); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private bool IsCurrentDecodeSubject(CandidateEvidenceIdentity identity)
        => IsOrdinaryReviewedManagedFilePath(identity.ManagedFileName, identity.SizeBytes)
            && IsProvenanceSnapshotCurrent(identity) && HasVerifiedPublisherPin(identity);

    private static string? CaptureComparisonLedgerDigest(CandidateComparisonLedgerWitness witness, CandidateEvidenceLedger ledger) =>
        CaptureComparisonLedgerDigest(ledger, witness.Quality, witness.Performance,
            identity => SameIdentity(identity, witness.Challenger) || SameIdentity(identity, witness.Incumbent));

    private static string? CaptureComparisonLedgerDigest(CandidateEvidenceLedger ledger,
        CandidateProofEnvironment quality, CandidateProofEnvironment performance,
        Func<CandidateEvidenceIdentity, bool> isSubject)
    {
        if (CandidateEvidenceStore.QualityAccountingWasBounded(ledger)
            || CandidateEvidenceStore.PerformanceAccountingWasBounded(ledger)
            || !CandidateEvaluationProfileCatalog.TryResolveQualityWorkload(quality.WorkloadFingerprint,
                out CandidateEvaluationProfileDefinition profile)
            || profile.PerformanceWorkloadFingerprint != performance.WorkloadFingerprint)
            return null;

        static bool Matches(CandidateEvaluationEnvironment environment, CandidateProofEnvironment scope) =>
            environment.HardwareFingerprint == scope.HardwareFingerprint
            && environment.RuntimeFingerprint == scope.RuntimeFingerprint
            && environment.BinaryFingerprint == scope.BinaryFingerprint
            && environment.ConfigurationFingerprint == scope.ConfigurationFingerprint
            && environment.WorkloadFingerprint == scope.WorkloadFingerprint;

        // Include exactly the inputs and accounting blockers used by the initial
        // comparison. Changing another runtime/model need not withdraw this pair.
        var scoped = new CandidateEvidenceLedger
        {
            SchemaVersion = ledger.SchemaVersion,
            Quality = ledger.Quality.Where(item => isSubject(item.Identity) && profile.MatchesQualitySuiteIdentity(item)
                && ((item.RecordVersion is 1 or 2) || item.RecordVersion == 3 && profile.MatchesQuality(item)
                    && (item.Environment is null || Matches(item.Environment, quality)))).ToList(),
            Performance = ledger.Performance.Where(item => isSubject(item.Identity)
                && (item.RecordVersion == 1 && item.Capability == (profile.PerformanceCapability ?? profile.Capability)
                    || item.RecordVersion == 3 && profile.MatchesPerformance(item)
                        && Matches(item.Environment, performance))).ToList()
        };
        return CandidateUtilityProofDigest.Ledger(scoped);
    }

    /// <summary>Promotion-only proof seam. A preview remains disposition-only. This repeats the
    /// active comparison and then pins both exact model files while collecting a fresh, versioned
    /// evidence snapshot; callers must recheck it immediately before any later state commit.</summary>
    internal async Task<CandidateUtilityProofResult> CreateActiveReferenceProofAsync(
        CandidateUtilityPolicyDefinition? policy,
        string candidateKey, string candidateManagedFileName,
        CandidateEvaluationEnvironment? qualityEnvironment,
        CandidateEvaluationEnvironment? performanceEnvironment,
        IActiveTextModelIdentitySource activeSource,
        ICandidateLaunchFenceSource launchFence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (policy is null || !CandidateEvaluationProfileCatalog.TryResolve(policy,
                out CandidateEvaluationProfileDefinition profile)
            || profile.Capability != CandidateGeneralChatQualitySuite.Capability
            || profile.RouteRole != CandidateGeneralChatQualitySuite.RouteRole
            || profile.AutoProfile != CandidateGeneralChatQualitySuite.AutoProfile)
            return NoProof("unsupported_recommendation_scope");
        // Evidence from the historical fixed evaluator profile (or any non-ld1 launch) can never
        // become a recommendation proof: it was not measured under an actual AUTO launch.
        if (qualityEnvironment is null || performanceEnvironment is null
            || !CandidateLaunchScope.IsActualLaunchEvidence(qualityEnvironment.ConfigurationFingerprint,
                performanceEnvironment.ConfigurationFingerprint))
            return NoProof("evaluation_launch_profile_not_actual");

        string policySha = CandidateUtilityProofDigest.Policy(policy);
        CandidateUtilityComparisonResult preview = await CompareCandidateToActiveReferenceCandidateAsync(
            policy, candidateKey, candidateManagedFileName, qualityEnvironment, performanceEnvironment,
            activeSource, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (preview.Disposition != CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin)
            return new(preview, null);

        (bool healthy, string? activePath) = await activeSource.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!healthy || !IsManagedActivePath(activePath)) return NoProof("active_runtime_identity_unavailable");
        string activeFile = Path.GetFileName(activePath!);
        ModelDiscoveryCandidate[] mapped;
        try
        {
            mapped = ReadActiveReferenceRows(activeFile);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return NoProof("active_candidate_catalog_unavailable"); }
        if (!HasExactActiveReferenceRow(mapped, activeFile)) return NoProof("active_candidate_mapping_changed");

        using CandidateEvidenceIdentityReadLease? challengerLease = await TryCaptureSnapshotReadLeaseAsync(
            candidateKey, candidateManagedFileName, cancellationToken).ConfigureAwait(false);
        using CandidateEvidenceIdentityReadLease? incumbentLease = await TryCaptureSnapshotReadLeaseAsync(
            mapped[0].Key, activeFile, cancellationToken).ConfigureAwait(false);
        if (challengerLease is null || incumbentLease is null)
            return NoProof("candidate_or_reference_identity_unavailable");
        CandidateEvidenceIdentity challenger = challengerLease.Identity;
        CandidateEvidenceIdentity incumbent = incumbentLease.Identity;
        if (challenger.CandidateKey == incumbent.CandidateKey || challenger.LocalSha256 == incumbent.LocalSha256
            || !activeSource.IsSameLiveModel(activePath!, incumbent.LocalSha256, healthy))
            return NoProof("active_model_proof_stale");

        // Actual-launch scope: the live incumbent must be serving the exact ld1 launch the evidence was
        // measured under (fence bound to the verified process), and the challenger's planned fresh-exact
        // launch must be that same descriptor, on unchanged host hardware/runtime/dependencies.
        CandidateProofEnvironment qualityScope = CandidateProofEnvironment.From(qualityEnvironment);
        CandidateProofEnvironment performanceScope = CandidateProofEnvironment.From(performanceEnvironment);
        TextLaunchDescriptor? liveFence = launchFence.ReadVerifiedFence();
        CandidateLaunchHost? host = liveFence is null ? null
            : await launchFence.CaptureHostAsync(liveFence.Backend, cancellationToken).ConfigureAwait(false);
        CandidateLaunchScopeResult incumbentScope = CandidateLaunchScope.Check(qualityScope, performanceScope,
            liveFence, activePath, host);
        if (!incumbentScope.Admissible) return NoProof("incumbent_" + incumbentScope.Reason);
        string challengerPath = Path.GetFullPath(Path.Combine(_modelsDirectory, challenger.ManagedFileName));
        TextLaunchDescriptorResult plannedChallenger = await launchFence.PlanAsync(challengerPath, cancellationToken)
            .ConfigureAwait(false);
        CandidateLaunchScopeResult challengerScope = CandidateLaunchScope.Check(qualityScope, performanceScope,
            plannedChallenger.Descriptor, challengerPath, host);
        if (!challengerScope.Admissible)
            return NoProof("challenger_" + (plannedChallenger.Reason is { } planRefusal
                ? "launch_descriptor_" + planRefusal : challengerScope.Reason));
        string? challengerSourceSha;
        string? incumbentSourceSha;
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            challengerSourceSha = TryCaptureProofProvenanceDigest(challenger);
            incumbentSourceSha = TryCaptureProofProvenanceDigest(incumbent);
        }
        if (challengerSourceSha is null || incumbentSourceSha is null)
            return NoProof("candidate_or_reference_provenance_unavailable");

        CandidateEvidenceLedger ledger;
        try { ledger = _ledger.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return NoProof("candidate_evidence_ledger_unavailable"); }
        string ledgerSha = CandidateUtilityProofDigest.Ledger(ledger);
        CandidateQualityReliabilityCohort challengerQuality = BuildQualityReliabilityCohort(challenger,
            qualityEnvironment, policy.MinimumQualityPassRateBasisPoints!.Value,
            policy.MinimumQualityRunCount!.Value, ledger);
        CandidateQualityReliabilityCohort incumbentQuality = BuildQualityReliabilityCohort(incumbent,
            qualityEnvironment, policy.MinimumQualityPassRateBasisPoints!.Value,
            policy.MinimumQualityRunCount!.Value, ledger);
        (CandidatePerformanceEvidence? Evidence, bool Complete) challengerPerformance =
            FindComparisonPerformance(ledger, challenger, policy, performanceEnvironment);
        (CandidatePerformanceEvidence? Evidence, bool Complete) incumbentPerformance =
            FindComparisonPerformance(ledger, incumbent, policy, performanceEnvironment);
        CandidateUtilityComparisonResult comparison = CandidateUtilityComparisonEvaluator.Compare(policy,
            new CandidateUtilityComparisonSubject(challenger, challengerQuality,
                challengerPerformance.Evidence, challengerPerformance.Complete),
            new CandidateUtilityComparisonSubject(incumbent, incumbentQuality,
                incumbentPerformance.Evidence, incumbentPerformance.Complete));
        if (comparison.Disposition != CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin)
            return new(comparison, null);

        CandidateQualityEvidence[] challengerAttempts = ProofQualityAttempts(ledger, challenger,
            profile, qualityEnvironment);
        CandidateQualityEvidence[] incumbentAttempts = ProofQualityAttempts(ledger, incumbent,
            profile, qualityEnvironment);
        if (!ProofAttemptsMatchCohort(challengerAttempts, challengerQuality)
            || !ProofAttemptsMatchCohort(incumbentAttempts, incumbentQuality)
            || challengerPerformance.Evidence is null || incumbentPerformance.Evidence is null)
            return NoProof("proof_evidence_accounting_changed");

        bool RecordsExistBy(DateTime observedUtc) =>
            ProofRecordsExistBy(challengerAttempts, challengerPerformance.Evidence!, observedUtc)
            && ProofRecordsExistBy(incumbentAttempts, incumbentPerformance.Evidence!, observedUtc);
        if (!RecordsExistBy(_utcNow())) return NoProof("proof_evidence_time_inconsistent");

        var proof = new CandidateUtilityComparisonProof(1, profile.Capability, profile.RouteRole!,
            profile.AutoProfile!, policy.SchemaVersion, policySha,
            profile.QualitySuiteId, profile.QualitySuiteVersion, profile.QualitySuiteSha256,
            profile.QualityProfileId, profile.QualityProfileVersion, profile.QualityProfileSha256,
            profile.PerformanceWorkloadId, profile.PerformanceWorkloadVersion, profile.PerformanceWorkloadSha256,
            CandidateProofEnvironment.From(qualityEnvironment),
            CandidateProofEnvironment.From(performanceEnvironment), ledgerSha,
            ProofSide(challenger, challengerSourceSha, challengerAttempts, challengerPerformance.Evidence),
            ProofSide(incumbent, incumbentSourceSha, incumbentAttempts, incumbentPerformance.Evidence), string.Empty);
        proof = proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };

        (bool finalHealthy, string? finalPath) = await activeSource.ReadAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        bool evidenceAndProvenanceUnchanged;
        bool launchUnchanged;
        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                // Re-read the in-memory fence after the last await: the incumbent process must still be the
                // exact verified launch the scope check admitted.
                TextLaunchDescriptor? finalFence = launchFence.ReadVerifiedFence();
                launchUnchanged = finalFence is not null && finalFence.Fingerprint == liveFence!.Fingerprint
                    && PathsEqual(finalFence.ModelPath, liveFence.ModelPath);
                // This is the last evidence read, after the last await. The metadata gate
                // keeps catalog and manifest snapshots together; the ledger Load uses its
                // own store gate. A later promotion still needs its own transactional CAS.
                if (!RecordsExistBy(_utcNow())) return NoProof("proof_evidence_time_inconsistent");
                CandidateEvidenceLedger finalLedger = _ledger.Load();
                evidenceAndProvenanceUnchanged = CandidateUtilityProofDigest.Ledger(finalLedger) == ledgerSha
                    && IsExactActiveReferenceMapping(incumbent)
                    && TryCaptureProofProvenanceDigest(challenger) == challengerSourceSha
                    && TryCaptureProofProvenanceDigest(incumbent) == incumbentSourceSha
                    && IsProvenanceSnapshotCurrent(challenger) && IsProvenanceSnapshotCurrent(incumbent);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return NoProof("candidate_proof_final_snapshot_unavailable"); }
        if (!evidenceAndProvenanceUnchanged || !launchUnchanged
            || CandidateUtilityProofDigest.Policy(policy) != policySha
            || !finalHealthy || !PathsEqual(activePath!, finalPath)
            || !activeSource.IsSameLiveModel(activePath!, incumbent.LocalSha256, finalHealthy)
            || !IsManagedFilePathCurrent(challenger.ManagedFileName, challenger.SizeBytes)
            || !IsManagedFilePathCurrent(incumbent.ManagedFileName, incumbent.SizeBytes))
            return NoProof("proof_changed_during_comparison");
        cancellationToken.ThrowIfCancellationRequested();
        return new(comparison, proof);
    }

    /// <summary>Future transactional promotion must call this with its own current policy/runtime
    /// inputs immediately before compare-and-swap. A stale or mutated proof has no authority.</summary>
    internal async Task<bool> RecheckActiveReferenceProofAsync(CandidateUtilityComparisonProof proof,
        CandidateUtilityPolicyDefinition policy,
        CandidateEvaluationEnvironment qualityEnvironment,
        CandidateEvaluationEnvironment performanceEnvironment,
        IActiveTextModelIdentitySource activeSource, ICandidateLaunchFenceSource launchFence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (proof.ProofVersion != 1 || proof.ProofSha256 != CandidateUtilityProofDigest.Proof(proof))
            return false;
        CandidateUtilityProofResult fresh = await CreateActiveReferenceProofAsync(policy,
            proof.Challenger.Identity.CandidateKey, proof.Challenger.Identity.ManagedFileName,
            qualityEnvironment, performanceEnvironment, activeSource, launchFence, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return fresh.Proof?.ProofSha256 == proof.ProofSha256;
    }

    /// <summary>
    /// Synchronous, non-awaiting revalidation of a proof's immutable pre-activation snapshot against current
    /// policy, source provenance (catalog + manifest), exact managed-file identity and the full evidence ledger.
    /// Intended to run inside the recommendation store's gated CAS (policy -> metadata -> ledger -> store), where
    /// the gates it re-enters are already held by the calling thread.
    /// </summary>
    internal bool IsProofSnapshotCurrent(CandidateUtilityComparisonProof proof, CandidateUtilityPolicyDefinition? policy)
    {
        ArgumentNullException.ThrowIfNull(proof);
        if (policy is null || proof.ProofVersion != 1
            || !CandidateEvaluationProfileCatalog.IsCurrentGeneralChatProof(proof)
            || proof.ProofSha256 != CandidateUtilityProofDigest.Proof(proof)
            || CandidateUtilityProofDigest.Policy(policy) != proof.PolicySha256)
            return false;
        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                CandidateEvidenceLedger ledger = _ledger.Load();
                if (CandidateUtilityProofDigest.Ledger(ledger) != proof.EvidenceLedgerSha256
                    || !CandidateEvaluationProfileCatalog.TryResolve(policy, out CandidateEvaluationProfileDefinition profile))
                    return false;
                DateTime observedUtc = _utcNow();
                CandidateEvaluationEnvironment Environment(CandidateProofEnvironment scope) => new()
                {
                    HardwareFingerprint = scope.HardwareFingerprint,
                    RuntimeFingerprint = scope.RuntimeFingerprint,
                    BinaryFingerprint = scope.BinaryFingerprint,
                    ConfigurationFingerprint = scope.ConfigurationFingerprint,
                    WorkloadFingerprint = scope.WorkloadFingerprint
                };
                CandidateEvaluationEnvironment performanceEnvironment = Environment(proof.PerformanceEnvironment);
                CandidateEvaluationEnvironment qualityEnvironment = Environment(proof.QualityEnvironment);
                foreach (CandidateProofSide side in new[] { proof.Challenger, proof.Incumbent })
                {
                    var identity = new CandidateEvidenceIdentity
                    {
                        Provider = side.Identity.Provider, CandidateKey = side.Identity.CandidateKey,
                        RepoId = side.Identity.RepoId, Revision = side.Identity.Revision,
                        RepoFilePath = side.Identity.RepoFilePath, PinnedSourceUrl = side.Identity.PinnedSourceUrl,
                        ManagedFileName = side.Identity.ManagedFileName, SizeBytes = side.Identity.SizeBytes,
                        LocalSha256 = side.Identity.LocalSha256
                    };
                    var performance = FindComparisonPerformance(ledger, identity, policy, performanceEnvironment);
                    CandidateQualityEvidence[] attempts = ProofQualityAttempts(ledger, identity, profile, qualityEnvironment);
                    if (performance.Evidence is null || !performance.Complete || attempts.Length == 0
                        || !ProofRecordsExistBy(attempts, performance.Evidence, observedUtc))
                        return false;
                    if (TryCaptureProofProvenanceDigest(identity) != side.SourceProvenanceSha256
                        || !IsProvenanceSnapshotCurrent(identity)
                        || !IsManagedFilePathCurrent(identity.ManagedFileName, identity.SizeBytes))
                        return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        { return false; }
    }

    /// <summary>
    /// Tri-state: true (still current), false (a DEFINITIVE negative: metadata and manifest were read successfully
    /// and differ, or the file is gone) and null (unknown: any transient read/lock/IO failure). Callers must not
    /// withdraw authority on null.
    /// </summary>
    internal bool? IsProofSideCurrent(CandidateProofSide side)
    {
        ArgumentNullException.ThrowIfNull(side);
        var identity = new CandidateEvidenceIdentity
        {
            Provider = side.Identity.Provider, CandidateKey = side.Identity.CandidateKey, RepoId = side.Identity.RepoId,
            Revision = side.Identity.Revision, RepoFilePath = side.Identity.RepoFilePath,
            PinnedSourceUrl = side.Identity.PinnedSourceUrl, ManagedFileName = side.Identity.ManagedFileName,
            SizeBytes = side.Identity.SizeBytes, LocalSha256 = side.Identity.LocalSha256
        };
        try
        {
            lock (CandidateEvidenceMetadataGate.SyncRoot)
            {
                // File.Exists and DirectoryInfo.Exists hide access failures. Observe
                // the ordinary library and leaf before interpreting provenance loss.
                string directory = Path.GetFullPath(_modelsDirectory);
                if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(identity.ManagedFileName)
                    || identity.SizeBytes <= 0) return false;
                string path = Path.GetFullPath(Path.Combine(directory, identity.ManagedFileName));
                if (!PaRuXPathSafety.IsWithin(directory, path) || PaRuXPathSafety.SamePath(directory, path))
                    return false;
                const FileAttributes unavailableLocal = FileAttributes.Offline
                    | (FileAttributes)0x40000 | (FileAttributes)0x400000; // Recall-on-access attributes.
                var ancestors = new Stack<string>();
                for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
                    ancestors.Push(parent.FullName);
                foreach (string ancestor in ancestors)
                {
                    FileAttributes attributes = File.GetAttributes(ancestor);
                    if ((attributes & unavailableLocal) != 0) return null;
                    if ((attributes & FileAttributes.ReparsePoint) != 0
                        || (attributes & FileAttributes.Directory) == 0) return false;
                }
                FileAttributes leaf;
                try { leaf = File.GetAttributes(path); }
                catch (FileNotFoundException) { return false; } // Confirmed missing under the observed library.
                if ((leaf & unavailableLocal) != 0) return null;
                if ((leaf & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
                using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (probe.Length != identity.SizeBytes) return false;
                _ = _catalog.Load();
                _ = ModelDownloadProvenanceManifestStore.Get(directory, identity.ManagedFileName);
                return TryCaptureProofProvenanceDigest(identity) == side.SourceProvenanceSha256
                    && IsProvenanceSnapshotCurrent(identity);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private string? TryCaptureProofProvenanceDigest(CandidateEvidenceIdentity expected)
    {
        // Both catalog Save and provenance Upsert use this metadata gate. Capture the exact
        // license/integrity/download tuple together, excluding refresh/notice bookkeeping.
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            try
            {
                CandidateEvidenceIdentity? current = TryCaptureProvenanceSnapshot(
                    expected.CandidateKey, expected.ManagedFileName);
                if (current is null || !SameIdentity(current, expected)) return null;
                ModelDiscoveryCandidate[] candidates = _catalog.Load().Candidates.Where(item =>
                    item.Key == expected.CandidateKey && item.Lifecycle == "Candidate"
                    && item.Disposition == "active").ToArray();
                ModelDownloadProvenance? provenance = ModelDownloadProvenanceManifestStore.Get(
                    _modelsDirectory, expected.ManagedFileName);
                return candidates.Length == 1 && provenance is not null
                    && GeneralChatPublisherPipeline.AllowsGeneralChat(candidates[0].DeclaredPipelineTag)
                    ? CandidateUtilityProofDigest.Provenance(candidates[0], provenance)
                    : null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return null; }
        }
    }

    private static CandidateQualityEvidence[] ProofQualityAttempts(CandidateEvidenceLedger ledger,
        CandidateEvidenceIdentity identity, CandidateEvaluationProfileDefinition profile,
        CandidateEvaluationEnvironment environment) => ledger.Quality
        .Where(item => item.RecordVersion == 3 && SameIdentity(item.Identity, identity)
            && profile.MatchesQualitySuiteIdentity(item) && profile.MatchesQuality(item)
            && item.Environment is not null && SameEnvironment(item.Environment, environment))
        .ToArray();

    private static bool ProofAttemptsMatchCohort(CandidateQualityEvidence[] attempts,
        CandidateQualityReliabilityCohort cohort) => cohort.MeetsMinimumRunCount
        && QualityAttemptsAreAccountedFor(attempts, cohort);

    private static bool QualityAttemptsAreAccountedFor(CandidateQualityEvidence[] attempts,
        CandidateQualityReliabilityCohort cohort) => cohort.AccountingComplete && attempts.Length == cohort.AttemptCount
        && attempts.All(item => Guid.TryParseExact(item.InvocationId, "N", out _))
        && attempts.Select(item => item.InvocationId).Distinct(StringComparer.Ordinal).Count() == attempts.Length;

    private static bool ProofRecordsExistBy(IEnumerable<CandidateQualityEvidence> quality,
        CandidatePerformanceEvidence performance, DateTime observedUtc) =>
        observedUtc.Kind == DateTimeKind.Utc && observedUtc != default
        && performance.RecordedUtc.Kind == DateTimeKind.Utc && performance.RecordedUtc <= observedUtc
        && quality.All(item => item.RecordedUtc.Kind == DateTimeKind.Utc && item.RecordedUtc <= observedUtc);

    private static CandidateProofSide ProofSide(CandidateEvidenceIdentity identity, string sourceSha,
        CandidateQualityEvidence[] attempts, CandidatePerformanceEvidence performance) => new(
        CandidateProofIdentity.From(identity),
        sourceSha,
        attempts.Select(item => item.InvocationId).OrderBy(id => id, StringComparer.Ordinal).ToImmutableArray(),
        CandidateUtilityProofDigest.QualityCohort(attempts),
        CandidateUtilityProofDigest.Performance(performance));

    private static CandidateUtilityProofResult NoProof(string reason) => new(NoUtilityWinner(reason), null);

    private bool IsManagedActivePath(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string root = Path.GetFullPath(_modelsDirectory);
            string full = Path.GetFullPath(path);
            return PaRuXPathSafety.IsWithin(root, full) && !PaRuXPathSafety.SamePath(root, full)
                && !Path.GetRelativePath(root, full).Contains(Path.DirectorySeparatorChar)
                && ModelDownloadProvenanceManifestStore.IsSafeFileName(Path.GetFileName(full));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static bool PathsEqual(string first, string? second)
    {
        try { return second is not null && string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private async Task<CandidateUtilityComparisonResult> CompareCandidateCoreAsync(
        CandidateUtilityPolicyDefinition? policy,
        string candidateKey, string candidateManagedFileName,
        string referenceCandidateKey, string referenceManagedFileName,
        CandidateEvaluationEnvironment qualityEnvironment,
        CandidateEvaluationEnvironment performanceEnvironment,
        CandidateEvidenceIdentity? prevalidatedReference,
        CancellationToken cancellationToken, bool includeDecodeSpeed = false,
        CandidateUtilityReviewedPublisherPin? reviewedPublisherPin = null, bool requireCurrentPositiveEvidence = false)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveCapability(policy?.Capability, out CandidateEvaluationProfileDefinition profile))
            return NoUtilityWinner("unsupported_evidence_scope");
        CandidateUtilityPolicyValidation validation = CandidateUtilityPolicyValidator.Validate(policy);
        if (validation.Readiness != CandidateUtilityPolicyReadiness.WellFormed)
            return NoUtilityWinner(validation.ReasonCode);
        if (!CandidateEvidenceStore.ValidEnvironment(qualityEnvironment)
            || !CandidateEvidenceStore.ValidEnvironment(performanceEnvironment)
            || qualityEnvironment.WorkloadFingerprint != profile.QualityWorkloadFingerprint
            || performanceEnvironment.WorkloadFingerprint != profile.PerformanceWorkloadFingerprint
            || !SameExecutionEnvironment(qualityEnvironment, performanceEnvironment)
            || !MatchesPolicyEnvironment(qualityEnvironment, policy!)
            || !MatchesPolicyEnvironment(performanceEnvironment, policy!))
            return NoUtilityWinner("comparison_environment_not_exact");

        CandidateEvidenceLedger ledger;
        try { ledger = _ledger.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return NoUtilityWinner("candidate_evidence_ledger_unavailable");
        }

        using CandidateEvidenceIdentityReadLease? candidateSnapshot = await TryCaptureSnapshotReadLeaseAsync(
            candidateKey, candidateManagedFileName, cancellationToken,
            requireOrdinaryReviewedPath: reviewedPublisherPin is not null).ConfigureAwait(false);
        using CandidateEvidenceIdentityReadLease? referenceSnapshot = prevalidatedReference is null
            ? await TryCaptureSnapshotReadLeaseAsync(referenceCandidateKey, referenceManagedFileName, cancellationToken).ConfigureAwait(false)
            : null;
        CandidateEvidenceIdentity? candidate = candidateSnapshot?.Identity;
        CandidateEvidenceIdentity? reference = prevalidatedReference is null
            ? referenceSnapshot?.Identity
            : IsProvenanceSnapshotCurrent(prevalidatedReference)
                && prevalidatedReference.CandidateKey == referenceCandidateKey
                && prevalidatedReference.ManagedFileName == referenceManagedFileName
                ? prevalidatedReference : null;
        if (candidate is null || reference is null)
            return NoUtilityWinner("candidate_or_reference_identity_unavailable");
        if (reviewedPublisherPin is not null
            && !reviewedPublisherPin.Matches(candidate.LocalSha256, candidate.SizeBytes))
            return NoUtilityWinner("comparison_reviewed_pin_changed");
        if (candidate.CandidateKey == reference.CandidateKey || candidate.LocalSha256 == reference.LocalSha256)
            return NoUtilityWinner("candidate_and_reference_are_not_distinct");

        CandidateQualityReliabilityCohort candidateQuality = BuildQualityReliabilityCohort(
            candidate, qualityEnvironment, policy!.MinimumQualityPassRateBasisPoints!.Value,
            policy.MinimumQualityRunCount!.Value, ledger);
        CandidateQualityReliabilityCohort referenceQuality = BuildQualityReliabilityCohort(
            reference, qualityEnvironment, policy.MinimumQualityPassRateBasisPoints!.Value,
            policy.MinimumQualityRunCount!.Value, ledger);
        (CandidatePerformanceEvidence? Evidence, bool Complete) candidatePerformance =
            FindComparisonPerformance(ledger, candidate, policy, performanceEnvironment);
        (CandidatePerformanceEvidence? Evidence, bool Complete) referencePerformance =
            FindComparisonPerformance(ledger, reference, policy, performanceEnvironment);

        // Decode throughput is advisory and never enters policy scoring. Only the exact
        // reviewed actual-launch pair acquires a timed observation in this comparison.
        bool canObserveDecode = includeDecodeSpeed && profile.ActualLaunchScope
            && IsSingleSpeedModelFile(candidate.ManagedFileName) && IsSingleSpeedModelFile(reference.ManagedFileName)
            && TextLaunchDescriptor.IsActualLaunchFingerprint(performanceEnvironment.ConfigurationFingerprint)
            && HasCanonicalDigest(performanceEnvironment.HardwareFingerprint, EvaluationHardwareFingerprint.CurrentPrefix)
            && HasCanonicalDigest(performanceEnvironment.BinaryFingerprint, RuntimeDependencyFingerprint.Prefix)
            && (performanceEnvironment.RuntimeFingerprint.StartsWith("text-cuda:", StringComparison.Ordinal)
                || performanceEnvironment.RuntimeFingerprint.StartsWith("text-vulkan:", StringComparison.Ordinal));

        DateTime? observed = null;
        if (canObserveDecode)
        {
            DateTime time = _utcNow();
            if (time.Kind != DateTimeKind.Utc || time == default)
                return NoUtilityWinner("measurement_time_inconsistent");

            // This reviewed pair has an explicit observation instant. Clearing it on a
            // future quality run would let the historical comparator still credit the margin,
            // even though those exact runs did not yet exist at the observed time.
            static bool CannotHaveBeenObserved(CandidateQualityEvidence attempt, DateTime time) =>
                attempt.RecordedUtc.Kind != DateTimeKind.Utc || attempt.RecordedUtc > time;

            if (ProofQualityAttempts(ledger, candidate, profile, qualityEnvironment).Any(attempt => CannotHaveBeenObserved(attempt, time))
                || ProofQualityAttempts(ledger, reference, profile, qualityEnvironment).Any(attempt => CannotHaveBeenObserved(attempt, time)))
                return NoUtilityWinner("quality_evidence_incomplete_or_incomparable");
            observed = time;
        }
        CandidateUtilityComparisonResult comparison = CandidateUtilityComparisonEvaluator.Compare(policy,
            new CandidateUtilityComparisonSubject(candidate, candidateQuality,
                candidatePerformance.Evidence, candidatePerformance.Complete),
            new CandidateUtilityComparisonSubject(reference, referenceQuality,
                referencePerformance.Evidence, referencePerformance.Complete),
            observed is { } utc ? new DateTimeOffset(utc) : null);
        if (!IsProvenanceSnapshotCurrent(candidate) || !IsProvenanceSnapshotCurrent(reference))
            return NoUtilityWinner("candidate_or_reference_identity_changed_during_comparison");
        bool positiveNeedsLedger = requireCurrentPositiveEvidence && profile.ActualLaunchScope
            && comparison.Disposition == CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin;
        if (positiveNeedsLedger || comparison.DecodeSpeed is not null)
        {
            // Both result publications use the same narrow witness. The policy
            // margin cannot inherit speed's optionality when its ledger retires.
            if (!Monitor.TryEnter(CandidateEvidenceMetadataGate.SyncRoot)) return UnconfirmedLedger();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var witness = new CandidateComparisonLedgerWitness(candidate, reference,
                    CandidateProofEnvironment.From(qualityEnvironment),
                    CandidateProofEnvironment.From(performanceEnvironment), string.Empty);
                string? comparedLedger = CaptureComparisonLedgerDigest(witness, ledger);
                if (comparedLedger is null || comparedLedger != CaptureComparisonLedgerDigest(witness, _ledger.Load()))
                    return UnconfirmedLedger();
                witness = witness with { ScopeDigest = comparedLedger };
                if (positiveNeedsLedger) comparison = comparison with { PositiveEvidenceLedger = witness };
                if (comparison.DecodeSpeed is { } observation)
                {
                    if (!IsCurrentDecodeSubject(candidate) || !IsCurrentDecodeSubject(reference))
                        return comparison with { DecodeSpeed = null };
                    // A reversed clock cannot establish the advisory range even
                    // while the actual policy margin retained its ledger witness.
                    DateTime verifiedUtc = _utcNow();
                    if (verifiedUtc.Kind != DateTimeKind.Utc || verifiedUtc < observation.VerifiedUtc.UtcDateTime)
                        return comparison with { DecodeSpeed = null };
                    comparison = comparison with
                    {
                        DecodeSpeed = observation with { VerifiedUtc = new DateTimeOffset(verifiedUtc) },
                        DecodeSpeedLedger = witness
                    };
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return comparison.PositiveEvidenceLedger is null
                    ? UnconfirmedLedger() : comparison with { DecodeSpeed = null };
            }
            finally { Monitor.Exit(CandidateEvidenceMetadataGate.SyncRoot); }
        }
        CandidateUtilityComparisonResult UnconfirmedLedger() => positiveNeedsLedger
            ? NoUtilityWinner("comparison_evidence_changed_during_comparison")
            : comparison with { DecodeSpeed = null };
        return comparison;
    }

    private static (CandidatePerformanceEvidence? Evidence, bool Complete) FindComparisonPerformance(
        CandidateEvidenceLedger ledger, CandidateEvidenceIdentity identity,
        CandidateUtilityPolicyDefinition policy, CandidateEvaluationEnvironment environment)
    {
        if (!CandidateEvaluationProfileCatalog.TryResolveCapability(policy.Capability, out CandidateEvaluationProfileDefinition profile))
            return (null, false);
        bool complete = !CandidateEvidenceStore.PerformanceAccountingWasBounded(ledger)
            && !ledger.Performance.Any(item => item.RecordVersion == 1
                && SameIdentity(item.Identity, identity)
                && item.Capability == (profile.PerformanceCapability ?? profile.Capability));
        CandidatePerformanceEvidence[] matching = ledger.Performance.Where(item => item.RecordVersion == 3
            && SameIdentity(item.Identity, identity) && profile.MatchesPerformance(item)
            && SameEnvironment(item.Environment, environment)).ToArray();
        CandidatePerformanceEvidence? latest = LatestUnique(matching, item => item.RecordedUtc);
        if (latest is null)
            complete = false;
        return (latest, complete);
    }

    private static bool MatchesPolicyEnvironment(CandidateEvaluationEnvironment environment,
        CandidateUtilityPolicyDefinition policy) =>
        environment.HardwareFingerprint == policy.HardwareFingerprint
        && environment.RuntimeFingerprint == policy.RuntimeFingerprint
        && environment.BinaryFingerprint == policy.BinaryFingerprint
        && environment.ConfigurationFingerprint == policy.ConfigurationFingerprint;

    private static CandidateUtilityComparisonResult NoUtilityWinner(string reasonCode) =>
        new(CandidateUtilityComparisonDisposition.NoWinner, reasonCode);

    internal async Task<bool> TryCommitQualityAsync(CandidateQualityEvidence evidence, CancellationToken cancellationToken,
        Func<bool>? abortBeforeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        evidence.RecordedUtc = _utcNow();
        CandidateEvidenceStore.Validate(evidence);
        using CandidateEvidenceIdentityReadLease? measured = await TryCaptureSnapshotReadLeaseAsync(
            evidence.Identity.CandidateKey, evidence.Identity.ManagedFileName, cancellationToken).ConfigureAwait(false);
        if (measured is null || !SameIdentity(evidence.Identity, measured.Identity)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        if (abortBeforeCommit?.Invoke() == true) return false;

        // Follow the performance writer's lock order and keep the checked file
        // lease until the temporary ledger is accepted for atomic publication.
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _ledger.TryAddQuality(evidence, finalFence: () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsManagedFilePathCurrent(measured.Identity.ManagedFileName, measured.Identity.SizeBytes)
                    || !IsProvenanceSnapshotCurrent(measured.Identity))
                    return false;
                if (abortBeforeCommit?.Invoke() == true) return false;
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            });
        }
    }

    internal async Task<bool> TryCommitPerformanceAsync(CandidatePerformanceEvidence evidence, CancellationToken cancellationToken,
        Func<bool>? abortBeforeCommit = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        evidence.RecordedUtc = _utcNow();
        CandidateEvidenceStore.Validate(evidence);
        return await TryPublishPerformanceEvidenceAsync(evidence.Identity,
            fence => _ledger.TryAddPerformance(evidence, finalFence: fence), cancellationToken, abortBeforeCommit)
            .ConfigureAwait(false);
    }

    internal Task<bool> TryCommitColdReceiptAsync(CandidateColdReceipt receipt, CandidateColdReceiptStore store,
        CancellationToken cancellationToken, Func<bool>? abortBeforeCommit, CandidateColdPublicationGate publication) =>
        TryPublishPerformanceEvidenceAsync(receipt.Identity, fence => store.TryAdd(receipt, fence, publication),
            cancellationToken, abortBeforeCommit, requireVerifiedPublisherPin: true);

    private async Task<bool> TryPublishPerformanceEvidenceAsync(CandidateEvidenceIdentity identity,
        Func<Func<bool>, bool> publish, CancellationToken cancellationToken, Func<bool>? abortBeforeCommit,
        bool requireVerifiedPublisherPin = false)
    {
        using CandidateEvidenceIdentityReadLease? measured = await TryCaptureSnapshotReadLeaseAsync(
            identity.CandidateKey, identity.ManagedFileName, cancellationToken).ConfigureAwait(false);
        if (measured is null || !SameIdentity(identity, measured.Identity)) return false;
        cancellationToken.ThrowIfCancellationRequested();
        if (abortBeforeCommit?.Invoke() == true) return false;

        // Checked file lease, metadata gate, then the dedicated writer's gate.
        lock (CandidateEvidenceMetadataGate.SyncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return publish(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsManagedFilePathCurrent(measured.Identity.ManagedFileName, measured.Identity.SizeBytes)
                    || !IsProvenanceSnapshotCurrent(measured.Identity)
                    || (requireVerifiedPublisherPin && !HasVerifiedPublisherPin(measured.Identity)))
                    return false;
                if (abortBeforeCommit?.Invoke() == true) return false;
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            });
        }
    }

    /// <summary>No state transition is made. Only this job's exact committed pair may permit further review.</summary>
    internal async Task<string> CheckEligibilityAsync(string candidateKey, string managedFileName,
        string capability, string suiteId, int suiteVersion, string suiteSha256,
        CandidateQualityEvidence? expectedQuality, CandidatePerformanceEvidence? expectedPerformance,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CandidateEvaluationProfileCatalog.TryResolveCapability(capability, out CandidateEvaluationProfileDefinition profile)
            || expectedQuality is not { Environment: { } qualityEnvironment }
            || expectedPerformance is not { Environment: { } performanceEnvironment })
            return CandidateEligibilityOutcome.Ineligible;
        if (!CandidateEvidenceStore.ValidEnvironment(qualityEnvironment)
            || !CandidateEvidenceStore.ValidEnvironment(performanceEnvironment)
            || capability != profile.Capability
            || suiteId != profile.QualitySuiteId
            || suiteVersion != profile.QualitySuiteVersion
            || suiteSha256 != profile.QualitySuiteSha256
            || qualityEnvironment.WorkloadFingerprint != profile.QualityWorkloadFingerprint
            || performanceEnvironment.WorkloadFingerprint != profile.PerformanceWorkloadFingerprint
            || !SameExecutionEnvironment(qualityEnvironment, performanceEnvironment)
            || !SameIdentity(expectedQuality.Identity, expectedPerformance.Identity)
            || expectedQuality.Identity.CandidateKey != candidateKey
            || expectedQuality.Identity.ManagedFileName != managedFileName)
            return CandidateEligibilityOutcome.Ineligible;

        try
        {
            string qualityDigest = CandidateUtilityProofDigest.QualityCohort([expectedQuality]);
            string performanceDigest = CandidateUtilityProofDigest.Performance(expectedPerformance);
            // The one existing byte verification precedes the ledger observation.
            // Retain the checked read lease while evaluating the current pair.
            using CandidateEvidenceIdentityReadLease? measured = await TryCaptureSnapshotReadLeaseAsync(
                candidateKey, managedFileName, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (measured is null) return CandidateEligibilityOutcome.Ineligible;
            CandidateEvidenceIdentity current = measured.Identity;
            DateTime observedUtc = _utcNow();
            CandidateEvidenceLedger ledger = _ledger.Load();
            List<CandidateQualityEvidence> qualityMatches = ledger.Quality.Where(item =>
                item.RecordVersion == 3 && SameIdentity(item.Identity, current) && item.Capability == capability
                && item.SuiteId == suiteId && item.SuiteVersion == suiteVersion
                && item.SuiteSha256 == suiteSha256
                && profile.MatchesQuality(item)).ToList();
            List<CandidatePerformanceEvidence> performanceMatches = ledger.Performance.Where(item =>
                item.RecordVersion == 3 && profile.MatchesPerformance(item)
                && SameIdentity(item.Identity, current)
                && SameEnvironment(item.Environment, performanceEnvironment)).ToList();
            CandidateQualityEvidence? quality = LatestUnique(qualityMatches, item => item.RecordedUtc);
            CandidatePerformanceEvidence? performance = LatestUnique(performanceMatches, item => item.RecordedUtc);
            if (quality is null || performance is null || quality.Environment is null
                || !SameEnvironment(quality.Environment, qualityEnvironment)
                || !QualityPasses(quality, profile) || !PerformanceComplete(performance)
                || observedUtc.Kind != DateTimeKind.Utc || quality.RecordedUtc.Kind != DateTimeKind.Utc
                || performance.RecordedUtc.Kind != DateTimeKind.Utc
                || quality.RecordedUtc > performance.RecordedUtc || performance.RecordedUtc > observedUtc
                || CandidateUtilityProofDigest.QualityCohort([quality]) != qualityDigest
                || CandidateUtilityProofDigest.Performance(performance) != performanceDigest
                || !IsProvenanceSnapshotCurrent(current)
                || !IsManagedFilePathCurrent(managedFileName, current.SizeBytes))
                return CandidateEligibilityOutcome.Ineligible;
            cancellationToken.ThrowIfCancellationRequested();
            return CandidateEligibilityOutcome.EligibleForFurtherReview;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return CandidateEligibilityOutcome.Ineligible;
        }
    }

    private async Task<string?> TryHashManagedFileAsync(string fileName, long expectedSize, CancellationToken cancellationToken)
    {
        FileStream? stream = TryOpenManagedFileReadLease(fileName, expectedSize);
        if (stream is null) return null;
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length != expectedSize) return null;
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)
                    .ConfigureAwait(false)).ToLowerInvariant();
                return IsManagedFilePathCurrent(fileName, expectedSize) && stream.Length == expectedSize ? hash : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Opens a model only when the managed root, every ancestor, and the file itself are
    /// non-reparse paths. The returned read lease denies write/delete sharing on Windows and keeps
    /// the exact checked file open for callers that load a verified Candidate.</summary>
    internal FileStream? TryOpenManagedFileReadLease(string fileName, long expectedSize,
        bool requireOrdinaryReviewedPath = false)
    {
        FileStream? stream = null;
        try
        {
            if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(fileName) || expectedSize < 0) return null;
            string directory = Path.GetFullPath(_modelsDirectory);
            string path = Path.GetFullPath(Path.Combine(directory, fileName));
            bool CurrentPath() => requireOrdinaryReviewedPath
                ? IsOrdinaryReviewedManagedFilePath(fileName, expectedSize)
                : IsManagedPathCurrent(directory, path, expectedSize);
            if (!PaRuXPathSafety.IsWithin(directory, path) || PaRuXPathSafety.SamePath(directory, path)
                || !CurrentPath()) return null;
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != expectedSize || !CurrentPath())
            {
                stream.Dispose();
                return null;
            }
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            stream?.Dispose();
            return null;
        }
    }

    internal bool IsManagedFilePathCurrent(string fileName, long expectedSize)
    {
        try
        {
            if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(fileName) || expectedSize < 0) return false;
            string directory = Path.GetFullPath(_modelsDirectory);
            string path = Path.GetFullPath(Path.Combine(directory, fileName));
            return PaRuXPathSafety.IsWithin(directory, path) && !PaRuXPathSafety.SamePath(directory, path)
                && IsManagedPathCurrent(directory, path, expectedSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsManagedPathCurrent(string directory, string path, long expectedSize)
    {
        for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
            if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        var info = new FileInfo(path);
        return info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length == expectedSize;
    }

    private static bool SameIdentity(CandidateEvidenceIdentity a, CandidateEvidenceIdentity b) =>
        a.Provider == b.Provider && a.CandidateKey == b.CandidateKey && a.RepoId == b.RepoId
        && a.Revision == b.Revision && a.RepoFilePath == b.RepoFilePath
        && a.PinnedSourceUrl == b.PinnedSourceUrl && a.ManagedFileName == b.ManagedFileName
        && a.SizeBytes == b.SizeBytes && a.LocalSha256 == b.LocalSha256;

    private static bool SameEnvironment(CandidateEvaluationEnvironment a, CandidateEvaluationEnvironment b) =>
        a.HardwareFingerprint == b.HardwareFingerprint && a.RuntimeFingerprint == b.RuntimeFingerprint
        && a.BinaryFingerprint == b.BinaryFingerprint
        && a.ConfigurationFingerprint == b.ConfigurationFingerprint
        && a.WorkloadFingerprint == b.WorkloadFingerprint;

    private static bool SameExecutionEnvironment(CandidateEvaluationEnvironment a, CandidateEvaluationEnvironment b) =>
        a.HardwareFingerprint == b.HardwareFingerprint && a.RuntimeFingerprint == b.RuntimeFingerprint
        && a.BinaryFingerprint == b.BinaryFingerprint
        && a.ConfigurationFingerprint == b.ConfigurationFingerprint;

    // Persisted order is not trusted. Conflicting records with the same newest timestamp are
    // ambiguous, so eligibility fails closed instead of arbitrarily selecting either one.
    private static T? LatestUnique<T>(IReadOnlyCollection<T> records, Func<T, DateTime> getRecordedUtc)
        where T : class
    {
        if (records.Count == 0) return null;
        DateTime latestUtc = records.Max(getRecordedUtc);
        T[] latest = records.Where(item => getRecordedUtc(item) == latestUtc).ToArray();
        return latest.Length == 1 ? latest[0] : null;
    }

    private static bool QualityPasses(CandidateQualityEvidence item, CandidateEvaluationProfileDefinition profile)
    {
        if (item.RecordVersion != 3 || item.ExecutionStatus != "Completed" || !item.Completed || item.Cancelled
            || item.Truncated || item.ExternalFallbackUsed || item.Cases.Count != item.ExpectedCaseCount
            || item.InconclusiveCount != 0 || item.ErrorCount != 0
            || item.Cases.Any(result => result.FinishReason != "stop" || result.Truncated)) return false;
        if (profile.Capability != CandidateGeneralChatQualitySuite.Capability)
            return item.PassCount == item.ExpectedCaseCount && item.FailCount == 0
                && item.Cases.All(result => result.Outcome == "pass");
        Dictionary<string, CandidateQualityCaseResult> results = item.Cases.ToDictionary(result => result.CaseId,
            StringComparer.Ordinal);
        return item.PassCount >= profile.MinimumRunPassCount
            && profile.QualityCases.GroupBy(test => test.Category, StringComparer.Ordinal)
                .All(group => group.Count(test => results.TryGetValue(test.Id, out CandidateQualityCaseResult? result)
                    && result.Outcome == "pass") >= profile.MinimumPassesPerCategory)
            && profile.QualityCases.Where(test => test.Critical)
                .All(test => results.TryGetValue(test.Id, out CandidateQualityCaseResult? result)
                    && result.Outcome == "pass");
    }

    private static bool ReliabilitySuccess(CandidateQualityEvidence item, int minimumQualityPassRateBasisPoints,
        CandidateEvaluationProfileDefinition profile)
    {
        if (item.ExecutionStatus != "Completed" || !item.Completed || item.Cancelled || item.Truncated
            || item.ExternalFallbackUsed || item.ExpectedCaseCount <= 0
            || item.Cases.Count != item.ExpectedCaseCount || item.InconclusiveCount != 0 || item.ErrorCount != 0
            // A censored case cannot become an ordinary failure within an
            // otherwise passing run just because its aggregate flag was lost.
            || item.Cases.Any(result => result.Truncated || result.FinishReason == "length"))
            return false;
        long passRate = (long)item.PassCount * 10000 / item.ExpectedCaseCount;
        if (passRate < minimumQualityPassRateBasisPoints) return false;
        if (profile.Capability != CandidateGeneralChatQualitySuite.Capability)
            return item.Cases.All(result => !result.Critical || result.Outcome == "pass");

        // A wrong answer may count as an ordinary case failure, but only
        // after a natural finish. Missing, invalid and error terminals cannot
        // be reclassified as wrong answers by the aggregate case counters.
        if (item.Cases.Any(result => result.FinishReason != "stop")) return false;

        Dictionary<string, CandidateQualityCaseResult> results = item.Cases.ToDictionary(result => result.CaseId,
            StringComparer.Ordinal);
        return item.PassCount >= profile.MinimumRunPassCount
            && profile.QualityCases.GroupBy(test => test.Category, StringComparer.Ordinal)
                .All(group => group.Count(test => results.TryGetValue(test.Id, out CandidateQualityCaseResult? result)
                    && result.Outcome == "pass") >= profile.MinimumPassesPerCategory)
            && profile.QualityCases.Where(test => test.Critical)
                .All(test => results.TryGetValue(test.Id, out CandidateQualityCaseResult? result)
                    && result.Outcome == "pass");
    }

    private static bool PerformanceComplete(CandidatePerformanceEvidence item) => item.RecordVersion == 3
        && item.ExecutionStatus == "Completed" && item.Completed && !item.Cancelled
        && !item.Truncated && !item.ExternalFallbackUsed
        && item.ExpectedRepetitions == CandidateEvaluationProfileCatalog.ChatInstructionFollowingSmoke.PerformanceExpectedRepetitions
        && item.Repetitions == item.ExpectedRepetitions && item.Samples.Count == item.ExpectedRepetitions;
}
