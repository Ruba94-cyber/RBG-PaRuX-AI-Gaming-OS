using PaRuX.Contracts;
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
