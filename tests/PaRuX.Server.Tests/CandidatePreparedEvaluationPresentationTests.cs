using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePreparedEvaluationPresentationTests
{
    private static readonly DateTimeOffset Checked = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);
    private static readonly DiscoverSpeedTarget File = new(new string('a', 64),
        new("fixture.gguf", "fixture.gguf", 420, Checked.UtcDateTime),
        "fixture/model", "revision", "fixture.gguf", "fixture", new string('b', 64));

    private static CandidateUtilityPolicyDefinition Policy() => new()
    {
        Capability = "chat", QualitySuiteId = "quality", QualitySuiteVersion = 3,
        QualityEvidenceProfileId = "exact-profile", QualityEvidenceProfileVersion = 2,
        PerformanceWorkloadId = "fixed-workload", PerformanceWorkloadVersion = 1,
        BinaryFingerprint = "runtime-one", MinimumQualityPassRateBasisPoints = 5000
    };

    private static CandidatePreparedEvaluationRead Good(CandidateUtilityPolicyDefinition policy) =>
        new("observed", CandidatePreparedEvaluationRead.SavedEvidenceScope, CandidatePreparedEvaluationRead.Digest(policy),
            new(File.CandidateKey, File.LocalFile.FileName, File.Revision, new(File.Sha256, File.LocalFile.SizeBytes),
                policy.Capability, policy.QualitySuiteId, policy.QualitySuiteVersion, policy.QualityEvidenceProfileId,
                policy.QualityEvidenceProfileVersion, policy.PerformanceWorkloadId, policy.PerformanceWorkloadVersion,
                new("not_passing", Checked.AddMinutes(-2)), new("censored", Checked.AddMinutes(-5)), 3, 2, Checked));

    private static CandidatePreparedEvaluation? Match(CandidatePreparedEvaluationRead read, CandidateUtilityPolicyDefinition policy) =>
        CandidatePreparedEvaluationPresentation.Match(read, File, policy, Checked.AddSeconds(-1), Checked.AddSeconds(1));

    [Fact]
    public void LatestFailureAndEarlierCensorAreShownAsSeparateHistoricalStages()
    {
        var policy = Policy();
        var result = Match(Good(policy), policy);
        Assert.NotNull(result);
        string english = CandidatePreparedEvaluationPresentation.Describe(result!, false);
        string italian = CandidatePreparedEvaluationPresentation.Describe(result!, true);
        Assert.Contains("did not pass", english);
        Assert.Contains("not a complete measurement", english);
        Assert.Contains("2/3", english);
        Assert.Contains("not a single run or evidence of current eligibility", english);
        Assert.Contains("non superata", italian);
        Assert.Contains("exact-profile v2", italian);
    }

    [Theory]
    [InlineData("different-key")]
    [InlineData("different-file")]
    [InlineData("different-revision")]
    [InlineData("different-hash")]
    [InlineData("different-size")]
    [InlineData("different-suite")]
    [InlineData("different-profile")]
    [InlineData("different-workload")]
    [InlineData("different-policy-environment")]
    [InlineData("different-policy-floor")]
    [InlineData("missing-policy-digest")]
    [InlineData("different-scope")]
    [InlineData("stale-observation")]
    [InlineData("future-observation")]
    [InlineData("future-stage")]
    [InlineData("undated-result")]
    [InlineData("counts-inconsistent")]
    [InlineData("status-inconsistent")]
    [InlineData("missing-stage")]
    public void MalformedOrForeignResponseCannotDisplayEvidence(string mutation)
    {
        var policy = Policy();
        var read = Good(policy);
        var item = read.Observation!;
        read = mutation switch
        {
            "missing-policy-digest" => read with { PolicyDigest = null },
            "different-scope" => read with { Scope = "other" },
            _ => read with
            {
                Observation = mutation switch
                {
                    "different-key" => item with { CandidateKey = item.CandidateKey.ToUpperInvariant() },
                    "different-file" => item with { ManagedFileName = "Fixture.gguf" },
                    "different-revision" => item with { Revision = "other" },
                    "different-hash" => item with { PublisherPin = item.PublisherPin with { Sha256 = new string('c', 64) } },
                    "different-size" => item with { PublisherPin = item.PublisherPin with { SizeBytes = item.PublisherPin.SizeBytes + 1 } },
                    "different-suite" => item with { QualitySuiteVersion = item.QualitySuiteVersion + 1 },
                    "different-profile" => item with { QualityProfileVersion = item.QualityProfileVersion + 1 },
                    "different-workload" => item with { PerformanceWorkloadVersion = item.PerformanceWorkloadVersion + 1 },
                    "stale-observation" => item with { ObservedUtc = Checked.AddSeconds(-2) },
                    "future-observation" => item with { ObservedUtc = Checked.AddSeconds(2) },
                    "future-stage" => item with { LatestQuality = new("not_passing", Checked.AddSeconds(1)) },
                    "undated-result" => item with { LatestQuality = new("passed") },
                    "counts-inconsistent" => item with { QualityPassingAttempts = 4 },
                    "status-inconsistent" => item with { LatestPerformance = new("passed", Checked) },
                    "missing-stage" => item with { LatestPerformance = null! },
                    _ => item
                }
            }
        };
        if (mutation == "different-policy-environment") policy.BinaryFingerprint = "runtime-two";
        if (mutation == "different-policy-floor") policy.MinimumQualityPassRateBasisPoints = 6000;
        Assert.Null(Match(read, policy));
    }

    [Fact]
    public void PerformanceOnlyObservationDoesNotInventQualityEvidence()
    {
        var policy = Policy();
        var original = Good(policy);
        var read = original with
        {
            Observation = original.Observation! with
            {
                LatestQuality = new("not_observed"), QualityAttempts = 0, QualityPassingAttempts = 0
            }
        };
        Assert.NotNull(Match(read, policy));
    }
}
