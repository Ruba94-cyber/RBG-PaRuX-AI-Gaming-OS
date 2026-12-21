using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePreparedEvaluationTests
{
    private static readonly CandidateEvaluationProfileDefinition Profile = CandidateEvaluationProfileCatalog.GeneralChat;
    private static readonly DateTime Now = new(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);

    private static CandidateEvidenceIdentity Identity(string? sha = null, long size = 64) => new()
    {
        CandidateKey = new('a', 64), Provider = "huggingface", RepoId = "fixture/model",
        Revision = new('c', 40), RepoFilePath = "model.gguf", ManagedFileName = "model.gguf",
        PinnedSourceUrl = "https://huggingface.co/fixture/model/resolve/" + new string('c', 40) + "/model.gguf",
        LocalSha256 = sha ?? new string('b', 64), SizeBytes = size
    };

    private static CandidateEvaluationEnvironment Scope(string workload, string hardware = "fixture-hardware") => new()
    {
        HardwareFingerprint = hardware, RuntimeFingerprint = "fixture-runtime",
        BinaryFingerprint = "fixture-binary", ConfigurationFingerprint = "fixture-config", WorkloadFingerprint = workload
    };

    private static CandidateQualityEvidence Quality(CandidateEvidenceIdentity identity, DateTime stamp, bool passed) => new()
    {
        RecordVersion = 3, InvocationId = Guid.NewGuid().ToString("N"),
        Identity = identity, RecordedUtc = stamp,
        Capability = Profile.Capability, SuiteId = Profile.QualitySuiteId, SuiteVersion = Profile.QualitySuiteVersion,
        SuiteSha256 = Profile.QualitySuiteSha256, QualityProfileId = Profile.QualityProfileId,
        QualityProfileVersion = Profile.QualityProfileVersion, QualityProfileSha256 = Profile.QualityProfileSha256,
        Environment = Scope(Profile.QualityWorkloadFingerprint),
        ExpectedCaseCount = Profile.QualityExpectedCaseCount,
        ExecutionStatus = passed ? "Completed" : "Failed", Completed = passed,
        PassCount = passed ? Profile.QualityExpectedCaseCount : 0,
        Cases = passed ? Profile.QualityCases.Select(item => new CandidateQualityCaseResult
        { CaseId = item.Id, Critical = item.Critical, Outcome = "pass", FinishReason = "stop" }).ToList() : []
    };

    private static CandidatePerformanceEvidence Performance(CandidateEvidenceIdentity identity, DateTime stamp, string state) => new()
    {
        RecordVersion = 3, Identity = identity, RecordedUtc = stamp, Capability = Profile.PerformanceCapability!,
        WorkloadId = Profile.PerformanceWorkloadId, WorkloadVersion = Profile.PerformanceWorkloadVersion,
        WorkloadSha256 = Profile.PerformanceWorkloadSha256, Environment = Scope(Profile.PerformanceWorkloadFingerprint),
        ExpectedRepetitions = Profile.PerformanceExpectedRepetitions,
        ExecutionStatus = state == "failed" ? "Failed" : "Completed", Completed = state != "failed",
        Repetitions = state == "failed" ? 0 : Profile.PerformanceExpectedRepetitions,
        Samples = state == "failed" ? [] : Enumerable.Range(1, Profile.PerformanceExpectedRepetitions)
            .Select(i => new CandidatePerformanceSample { Repetition = i, Outcome = "pass", FinishReason = state == "censored" ? "length" : "stop" }).ToList()
    };

    private static CandidatePreparedEvaluation? Project(CandidateEvidenceLedger ledger, DateTime? observation = null) =>
        CandidateEvidenceService.ProjectPreparedEvaluation(ledger, Identity(), new CandidateUtilityPolicyDefinition
        {
            Capability = Profile.Capability, MinimumQualityPassRateBasisPoints = Profile.MinimumPolicyPassRateBasisPoints,
            MinimumQualityRunCount = Profile.MinimumPolicyRunCount
        }, Profile, Scope(Profile.QualityWorkloadFingerprint), Scope(Profile.PerformanceWorkloadFingerprint), observation ?? Now);

    [Fact]
    public void Later_diagnostic_wrong_pin_or_wrong_environment_does_not_replace_exact_saved_general_chat()
    {
        var quality = Quality(Identity(), Now.AddMinutes(-8), true);
        var recentDiagnostic = Quality(Identity(), Now.AddMinutes(-1), false);
        recentDiagnostic.QualityProfileId = CandidateEvaluationScope.CodingDiagnosticProfileId;
        var correctedPin = Quality(Identity(new('c', 64)), Now.AddMinutes(-1), false);
        var wrongSized = Quality(Identity(size: 65), Now.AddMinutes(-1), false);
        var wrongEnvironment = Quality(Identity(), Now.AddMinutes(-1), false);
        wrongEnvironment.Environment = Scope(Profile.QualityWorkloadFingerprint, "other");
        var performance = Performance(Identity(), Now.AddMinutes(-7), "stop");
        var wrongPerformanceScope = Performance(Identity(), Now.AddMinutes(-1), "failed");
        wrongPerformanceScope.Environment = Scope(Profile.PerformanceWorkloadFingerprint, "other");
        CandidatePreparedEvaluation? result = Project(new()
        {
            Quality = [recentDiagnostic, correctedPin, wrongSized, wrongEnvironment, quality],
            Performance = [wrongPerformanceScope, performance]
        });
        Assert.NotNull(result);
        Assert.Equal(Identity().Revision, result.Revision);
        Assert.Equal(new CandidateUtilityReviewedPublisherPin(Identity().LocalSha256, 64), result.PublisherPin);
        Assert.Equal(Profile.QualityProfileId, result.QualityProfileId);
        Assert.Equal(Profile.QualitySuiteVersion, result.QualitySuiteVersion);
        Assert.Equal(Profile.PerformanceWorkloadVersion, result.PerformanceWorkloadVersion);
        Assert.Equal("passed", result.LatestQuality.Status);
        Assert.Equal("completed", result.LatestPerformance.Status);
        Assert.Equal(1, result.QualityAttempts);
        Assert.Equal(1, result.QualityPassingAttempts);
        Assert.Equal(new DateTimeOffset(Now), result.ObservedUtc);
        Assert.Equal(new DateTimeOffset(quality.RecordedUtc), result.LatestQuality.RecordedUtc);
        Assert.Equal(new DateTimeOffset(performance.RecordedUtc), result.LatestPerformance.RecordedUtc);
    }

    [Theory]
    [InlineData("failed", "not_completed")]
    [InlineData("censored", "censored")]
    public void A_later_matching_nonpositive_attempt_is_never_replaced_by_an_earlier_success(
        string performanceState, string expected)
    {
        var lastQuality = Quality(Identity(), Now.AddMinutes(-2), false);
        var lastPerformance = Performance(Identity(), Now.AddMinutes(-1), performanceState);
        CandidatePreparedEvaluation? result = Project(new()
        {
            Quality = [Quality(Identity(), Now.AddMinutes(-7), true), lastQuality],
            Performance = [Performance(Identity(), Now.AddMinutes(-6), "stop"), lastPerformance]
        });
        Assert.NotNull(result);
        Assert.Equal(new CandidateSavedEvaluationStage("not_passing", lastQuality.RecordedUtc), result.LatestQuality);
        Assert.Equal(new CandidateSavedEvaluationStage(expected, lastPerformance.RecordedUtc), result.LatestPerformance);
        Assert.Equal(2, result.QualityAttempts);
        Assert.Equal(1, result.QualityPassingAttempts);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("timestamp-tie")]
    [InlineData("ledger-capacity")]
    public void Ambiguous_incomplete_or_future_evidence_does_not_recertify_an_older_record(string scenario)
    {
        DateTime stamp = Now.AddMinutes(-1);
        var q = Quality(Identity(), stamp, true);
        var p = Performance(Identity(), stamp, "stop");
        var ledger = new CandidateEvidenceLedger { Quality = [q], Performance = [p] };
        if (scenario == "ledger-capacity")
        {
            ledger.Quality.AddRange(Enumerable.Range(1, CandidateEvidenceStore.MaximumRecordsPerKind - 1)
                .Select(index => Quality(Identity(size: index + 65), stamp, true)));
            ledger.Performance.AddRange(Enumerable.Range(1, CandidateEvidenceStore.MaximumRecordsPerKind - 1)
                .Select(index => Performance(Identity(size: index + 65), stamp, "stop")));
        }
        else
        {
            DateTime conflicting = scenario == "future" ? Now.AddSeconds(1) : stamp;
            ledger.Quality.Add(Quality(Identity(), conflicting, false));
            ledger.Performance.Add(Performance(Identity(), conflicting, "failed"));
        }
        CandidatePreparedEvaluation? result = Project(ledger);
        Assert.NotNull(result);
        Assert.Equal("unavailable", result.LatestQuality.Status);
        Assert.Equal("unavailable", result.LatestPerformance.Status);
        if (scenario != "timestamp-tie") Assert.Null(result.QualityAttempts);
    }

    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://127.0.0.1:21416"),
        "fixture", 7, 100, 200, "fixture-core.exe", "fixture-bootstrap.json");

    [Theory]
    [InlineData("two-observations", 2)]
    [InlineData("missing-second", 2)]
    [InlineData("changed-second-bytes", 2)]
    [InlineData("retired-during-first", 1)]
    [InlineData("different-peer-during-second", 2)]
    [InlineData("owner-cancellation", 1)]
    [InlineData("wrong-second-identity", 2)]
    [InlineData("wrong-second-policy", 2)]
    [InlineData("earlier-second-observation", 2)]
    [InlineData("future-second-observation", 2)]
    [InlineData("redirected-first", 1)]
    [InlineData("second-gaming", 2)]
    public async Task Prepared_pair_reads_exact_distinct_persisted_records_serially_without_loading_or_writing(
        string scenario, int expectedRequests)
    {
        var root = Directory.CreateTempSubdirectory("parux-prepared-pair-");
        try
        {
            string models = Directory.CreateDirectory(Path.Combine(root.FullName, "models")).FullName;
            string state = Directory.CreateDirectory(Path.Combine(root.FullName, "state")).FullName;
            var catalog = new ModelDiscoveryCatalogStore(state);
            var store = new CandidateEvidenceStore(state);
            var service = new CandidateEvidenceService(catalog, store, models, () => Now);
            CandidateUtilityPolicyDefinition policy = new()
            {
                PolicyId = "fixture.prepared-pair",
                Capability = Profile.Capability,
                QualitySuiteId = Profile.QualitySuiteId,
                QualitySuiteVersion = Profile.QualitySuiteVersion,
                QualityEvidenceProfileId = Profile.QualityProfileId,
                QualityEvidenceProfileVersion = Profile.QualityProfileVersion,
                QualityEvidenceProfileSha256 = Profile.QualityProfileSha256,
                PerformanceWorkloadId = Profile.PerformanceWorkloadId,
                PerformanceWorkloadVersion = Profile.PerformanceWorkloadVersion,
                MinimumQualityPassRateBasisPoints = 9500, MinimumQualityReliabilityBasisPoints = 9500,
                MinimumQualityRunCount = 5, QualityReliabilityEstimatorId = CandidateQualityReliabilityEstimator.FreshProcessSuitePassRateV1,
                PerformanceMetricId = CandidatePerformanceMetric.CompletionMillisecondsId,
                PerformanceMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
                HigherPerformanceMetricIsBetter = false, MinimumCompletionLatencyMarginBasisPoints = 500,
                TimeToFirstTokenMetricId = CandidatePerformanceMetric.TimeToFirstTokenMillisecondsId,
                TimeToFirstTokenMetricUnit = CandidatePerformanceMetric.MillisecondsUnit,
                MinimumTimeToFirstTokenMarginBasisPoints = 500,
                HardwareFingerprint = "hw2-sha256:" + new string('a',64),
                RuntimeFingerprint = "text-cuda:b987",
                BinaryFingerprint = "rtv2-sha256:" + new string('b',64),
                ConfigurationFingerprint = "ld1-sha256:" + new string('c',64)
            };
            var first = DiskCandidate("first", 'd');
            var second = DiskCandidate("second", 'e');
            catalog.Save(new ModelDiscoveryCatalog { LastSuccessUtc = Now, Candidates = [first, second] });
            var firstIdentity = service.TryCaptureProvenanceSnapshot(first.Key, first.RepoFilePath);
            var secondIdentity = service.TryCaptureProvenanceSnapshot(second.Key, second.RepoFilePath);
            Assert.NotNull(firstIdentity);
            Assert.NotNull(secondIdentity);
            var q = Quality(firstIdentity, Now.AddMinutes(-11), true);
            Assert.NotNull(q.Environment);
            ApplyScope(q.Environment);
            store.AddQuality(q);
            if (scenario != "missing-second")
            {
                var perf = Performance(secondIdentity, Now.AddMinutes(-19), "failed");
                Assert.NotNull(perf.Environment);
                ApplyScope(perf.Environment);
                store.AddPerformance(perf);
            }

            var target1 = Target(first);
            var target2 = Target(second);
            if (scenario == "changed-second-bytes")
            {
                File.WriteAllBytes(target2.LocalFile.FilePath, new byte[target2.LocalFile.SizeBytes]);
                File.SetLastWriteTimeUtc(target2.LocalFile.FilePath, target2.LocalFile.LastWriteTimeUtc);
            }
            var observedBefore = Snapshot();
            var reviewedPair = CandidatePreparedEvidencePair.Capture(target1, target2, Peer,
                CandidatePreparedEvaluationRead.Digest(policy))!;
            using var cancel = new CancellationTokenSource();
            var calls = new List<string>();
            bool current = true;
            bool pending = false;
            async Task<CandidatePreparedEvaluationRead> Read(
                CandidateUtilityComparisonRequest request, WorkflowQueueIdentity peer, CancellationToken token)
            {
                Assert.False(pending);
                pending = true;
                Assert.Equal(cancel.Token, token);
                Assert.Equal(Peer, peer);
                bool left = calls.Count == 0;
                var exact = left ? target1 : target2;
                Assert.Equal(exact.CandidateKey, request.CandidateKey);
                Assert.Equal(exact.LocalFile.FileName, request.ManagedFileName);
                Assert.Equal(exact.Sha256, request.ReviewedPublisherSha256);
                Assert.Equal(exact.LocalFile.SizeBytes, request.ReviewedPublisherSizeBytes);
                calls.Add(request.CandidateKey);
                await Task.Yield();
                var result = await service.ReadPreparedEvaluationAsync(request, policy, () => current, token);
                pending = false;
                if (left && scenario == "retired-during-first" || !left && scenario == "different-peer-during-second")
                    current = false;
                if (left && scenario == "owner-cancellation") cancel.Cancel();
                if (left && scenario == "redirected-first") return new("review_core_changed");
                if (!left && scenario == "second-gaming") return new("gaming");
                if (result is null) return new("unavailable");
                if (!left)
                {
                    if (scenario == "wrong-second-identity") result = result with { CandidateKey = target1.CandidateKey };
                    if (scenario == "earlier-second-observation") result = result with { ObservedUtc = Now.AddTicks(-1) };
                    if (scenario == "future-second-observation") result = result with { ObservedUtc = Now.AddTicks(1) };
                }
                return new("observed", CandidatePreparedEvaluationRead.SavedEvidenceScope,
                    !left && scenario == "wrong-second-policy" ? "another-scope" : CandidatePreparedEvaluationRead.Digest(policy), result);
            }
            var observations = await reviewedPair.ReadAsync(policy, () => current, Read, cancel.Token, new FixedClock());
            Assert.Equal(expectedRequests, calls.Count);
            if (scenario is "two-observations" or "missing-second" or "changed-second-bytes")
            {
                Assert.NotNull(observations);
                Assert.NotNull(observations.First);
                Assert.Equal(new CandidateSavedEvaluationStage("passed", Now.AddMinutes(-11)), observations.First.LatestQuality);
                if (scenario == "two-observations")
                {
                    Assert.NotNull(observations.Second);
                    Assert.Equal(new CandidateSavedEvaluationStage("not_completed", Now.AddMinutes(-19)), observations.Second.LatestPerformance);
                    Assert.Equal("not_observed", observations.Second.LatestQuality.Status);
                    Assert.NotEqual(observations.First.PublisherPin, observations.Second.PublisherPin);
                }
                else Assert.Null(observations.Second);
            }
            else Assert.Null(observations);
            Assert.Equal(observedBefore, Snapshot());

            string[] Snapshot() => Directory.EnumerateFiles(root.FullName, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => Path.GetFileName(path) + ":" + Convert.ToHexString(File.ReadAllBytes(path))).ToArray();
            void ApplyScope(CandidateEvaluationEnvironment environment)
            {
                environment.HardwareFingerprint = policy.HardwareFingerprint;
                environment.RuntimeFingerprint = policy.RuntimeFingerprint;
                environment.BinaryFingerprint = policy.BinaryFingerprint;
                environment.ConfigurationFingerprint = policy.ConfigurationFingerprint;
            }
            DiscoverSpeedTarget Target(ModelDiscoveryCandidate row)
            {
                string path = Path.Combine(models, row.RepoFilePath);
                return new(row.Key, new(row.RepoFilePath, path, row.DeclaredSizeBytes!.Value, File.GetLastWriteTimeUtc(path)),
                    row.RepoId, row.Revision, row.RepoFilePath, row.PinnedUrl, row.DeclaredSha256!);
            }
            ModelDiscoveryCandidate DiskCandidate(string name, char revisionChar)
            {
                string repo = "fixture/" + name;
                string revision = new(revisionChar, 40);
                string file = name + "-8b.Q4_K_M.gguf";
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes("synthetic weight fixture for " + name);
                string path = Path.Combine(models, file);
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, Now.AddMinutes(-60));
                string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
                string pinned = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file);
                ModelDownloadProvenanceManifestStore.Upsert(models, file, new ModelDownloadProvenance
                {
                    RepoId = repo, Revision = revision, RepoFilePath = file, PinnedSourceUrl = pinned,
                    ModelCardUrl = "https://huggingface.co/" + repo + "/tree/" + revision,
                    LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = "MIT",
                    MetadataObservedUtc = Now, ComputedSha256 = digest, ExpectedSha256 = digest, IntegrityStatus = "verified",
                    SizeBytes = bytes.Length, FileLastWriteUtc = File.GetLastWriteTimeUtc(path), CompletedUtc = Now
                });
                return new()
                {
                    Key = ModelDiscoveryIdentity.Key(repo, revision, file), RepoId = repo, Revision = revision,
                    RepoFilePath = file, PinnedUrl = pinned, DeclaredSizeBytes = bytes.Length, DeclaredSha256 = digest,
                    DeclaredPipelineTag = "text-generation", PublicUngatedVerified = true, DeclaredLicense = "MIT",
                    FirstSeenUtc = Now, LastSeenUtc = Now
                };
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("same-key")]
    [InlineData("same-name-case")]
    [InlineData("same-path")]
    [InlineData("same-digest")]
    [InlineData("over-budget")]
    [InlineData("zero-size")]
    public void Prepared_pair_refuses_aliases_or_unbounded_weight_reads(string scenario)
    {
        var first = new DiscoverSpeedTarget(new string('a', 64), new("first.gguf", "first.gguf", 32, Now),
            "fixture/first", new string('b',40), "first.gguf", "https://fixture.invalid/first", new string('c',64));
        var second = new DiscoverSpeedTarget(new string('d', 64), new("second.gguf", "second.gguf", 32, Now),
            "fixture/second", new string('e',40), "second.gguf", "https://fixture.invalid/second", new string('f',64));
        second = scenario switch
        {
            "same-key" => second with { CandidateKey = first.CandidateKey },
            "same-name-case" => second with { LocalFile = second.LocalFile with { FileName = first.LocalFile.FileName.ToUpperInvariant() } },
            "same-path" => second with { LocalFile = second.LocalFile with { FilePath = first.LocalFile.FilePath } },
            "same-digest" => second with { Sha256 = first.Sha256 },
            "over-budget" => second with { LocalFile = second.LocalFile with { SizeBytes = CandidatePreparedEvidencePair.MaximumAggregateBytes } },
            _ => second with { LocalFile = second.LocalFile with { SizeBytes = 0 } }
        };
        Assert.Null(CandidatePreparedEvidencePair.Capture(first, second, Peer, "fixture-digest"));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void No_matching_pin_and_workload_cannot_create_a_projection()
    {
        Assert.Null(Project(new()
        {
            Quality = [Quality(Identity(size: 63), Now.AddMinutes(-2), true)],
            Performance = [Performance(Identity(new('2', 64)), Now.AddMinutes(-1), "stop")]
        }));
        Assert.Null(Project(new() { Quality = [Quality(Identity(), Now.AddMinutes(-2), true)] },
            DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)));
    }
}
