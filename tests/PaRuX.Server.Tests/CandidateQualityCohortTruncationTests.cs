using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateQualityCohortTruncationTests
{
    [Theory]
    [InlineData(false, false, 5)]
    [InlineData(false, true, 4)]
    [InlineData(true, true, 4)]
    public void Recorded_case_censoring_cannot_count_as_success_even_when_its_aggregate_flag_is_missing(
        bool aggregateTruncated, bool caseTruncated, int expectedSuccesses)
    {
        string directory = Path.Combine(Path.GetTempPath(), "parux-cohort-censor-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profile = CandidateEvaluationProfileCatalog.GeneralChat;
            const string repository = "sample/candidate", file = "sample.gguf";
            string revision = new('a', 40);
            var identity = new CandidateEvidenceIdentity
            {
                Provider = "huggingface", RepoId = repository, RepoFilePath = file,
                CandidateKey = ModelDiscoveryIdentity.Key(repository, revision, file), Revision = revision,
                ManagedFileName = file, PinnedSourceUrl = ModelDiscoveryIdentity.PinnedUrl(repository, revision, file),
                LocalSha256 = new string('b', 64), SizeBytes = 10
            };
            var environment = new CandidateEvaluationEnvironment
            {
                HardwareFingerprint = "fixture-host", RuntimeFingerprint = "fixture-runtime",
                BinaryFingerprint = "fixture-binary", ConfigurationFingerprint = "fixture-config",
                WorkloadFingerprint = profile.QualityWorkloadFingerprint
            };
            var store = new CandidateEvidenceStore(directory);
            for (int run = 0; run < 5; run++)
            {
                var evidence = new CandidateQualityEvidence
                {
                    RecordVersion = 3, InvocationId = Guid.NewGuid().ToString("N"), Identity = identity,
                    Capability = profile.Capability, SuiteId = profile.QualitySuiteId,
                    SuiteVersion = profile.QualitySuiteVersion, SuiteSha256 = profile.QualitySuiteSha256,
                    QualityProfileId = profile.QualityProfileId, QualityProfileVersion = profile.QualityProfileVersion,
                    QualityProfileSha256 = profile.QualityProfileSha256, Environment = environment,
                    ExecutionStatus = "Completed", Completed = true,
                    ExpectedCaseCount = profile.QualityExpectedCaseCount, PassCount = profile.QualityExpectedCaseCount,
                    Cases = profile.QualityCases.Select(item => new CandidateQualityCaseResult
                    { CaseId = item.Id, Outcome = "pass", Critical = item.Critical, FinishReason = "stop" }).ToList(),
                    RecordedUtc = new DateTime(2026, 12, 17, 15, 0, run, DateTimeKind.Utc)
                };
                if (run == 4)
                {
                    CandidateQualityCaseResult item = evidence.Cases.Single(row => row.CaseId == "if-one-line");
                    item.Outcome = "fail";
                    item.FinishReason = caseTruncated ? "length" : "stop";
                    item.Truncated = caseTruncated;
                    evidence.Truncated = aggregateTruncated;
                    evidence.PassCount--;
                    evidence.FailCount++;
                }
                store.AddQuality(evidence);
            }

            var service = new CandidateEvidenceService(new ModelDiscoveryCatalogStore(directory), store, directory);
            CandidateQualityReliabilityCohort cohort = service.BuildQualityReliabilityCohort(
                identity, environment, profile.MinimumPolicyPassRateBasisPoints, 5);
            Assert.True(cohort.AccountingComplete);
            Assert.Equal(5, cohort.AttemptCount);
            Assert.Equal(expectedSuccesses, cohort.SuccessfulRunCount);
            Assert.Equal(expectedSuccesses * 2000, cohort.ReliabilityBasisPoints);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
