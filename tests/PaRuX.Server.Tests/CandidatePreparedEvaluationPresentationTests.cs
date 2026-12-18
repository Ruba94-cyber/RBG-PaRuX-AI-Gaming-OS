using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePreparedEvaluationPresentationTests
{
    private static readonly DateTimeOffset Checked = new(2026, 12, 11, 20, 0, 0, TimeSpan.Zero);
    private static readonly DiscoverSpeedTarget File = new(new string('a', 64),
        new("fixture.gguf", "local-private-fixture/fixture.gguf", 420, Checked.UtcDateTime),
        "fixture/model", new string('c', 40), "fixture.gguf", "https://fixture.invalid/model", new string('b', 64));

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
    [InlineData(false, "File matched for this review: ", "Publisher revision: ")]
    [InlineData(true, "File corrispondente per questa verifica: ", "Revisione del fornitore: ")]
    public void The_review_displays_the_exact_matched_pin_but_no_local_path_or_url(
        bool italian, string fileLabel, string revisionLabel)
    {
        var policy = Policy();
        var result = Assert.IsType<CandidatePreparedEvaluation>(Match(Good(policy), policy));
        string text = CandidatePreparedEvaluationPresentation.Describe(result, italian);
        Assert.StartsWith(fileLabel + File.LocalFile.FileName + " · 420 bytes\n"
            + revisionLabel + File.Revision + "\nSHA-256: " + File.Sha256 + "\n", text);
        Assert.DoesNotContain(File.LocalFile.FilePath, text);
        Assert.DoesNotContain(File.PinnedUrl, text);
    }

    [Fact]
    public void The_existing_read_only_review_presents_selectable_evidence_only_after_matching()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.PreparedEvidence.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = System.IO.File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("IsTextSelectionEnabled = true", view);
        int owned = view.IndexOf("if (!OwnsView()) return;", StringComparison.Ordinal);
        int matched = view.IndexOf("CandidatePreparedEvaluationPresentation.Match(read, review.File, policy,", StringComparison.Ordinal);
        int presented = view.IndexOf("CandidatePreparedEvaluationPresentation.Describe(valid, StartItalian, policy)", StringComparison.Ordinal);
        Assert.True(owned >= 0 && owned < matched && matched < presented);
        Assert.DoesNotContain("Clipboard", view);
    }

    [Theory]
    [InlineData(0, 0, "not_observed", 2, 6666, "matching runs still needed: 2 (0/2 recorded).")]
    [InlineData(3, 2, "not_passing", 4, 6666, "matching runs still needed: 1 (3/4 recorded).")]
    [InlineData(3, 2, "not_passing", 3, 6666, "66.66% reaches the 66.66% minimum.")]
    [InlineData(3, 2, "not_passing", 3, 6667, "66.66% is below the 66.67% minimum.")]
    [InlineData(null, null, "unavailable", 3, 6666, "accounting unavailable; no rate confirmed.")]
    [InlineData(3, 2, "unavailable", 3, 6666, "accounting unavailable; no rate confirmed.")]
    public void The_bound_policy_explains_the_historical_numeric_gap_without_claiming_eligibility(
        int? attempts, int? passing, string stage, int minimum, int floor, string expected)
    {
        var policy = Policy();
        policy.MinimumQualityRunCount = minimum;
        policy.MinimumQualityReliabilityBasisPoints = floor;
        var read = Good(policy);
        var scoped = read with
        {
            Observation = read.Observation! with
            {
                LatestQuality = new(stage, stage == "not_passing" ? Checked.AddMinutes(-2) : null),
                QualityAttempts = attempts, QualityPassingAttempts = passing
            }
        };
        var accepted = Assert.IsType<CandidatePreparedEvaluation>(Match(scoped, policy));
        string text = CandidatePreparedEvaluationPresentation.Describe(accepted, false, policy);
        Assert.Contains("Saved quality criteria: " + expected, text);
        Assert.Contains("not a single run or evidence of current eligibility", text);
        string italian = CandidatePreparedEvaluationPresentation.Describe(accepted, true, policy);
        Assert.Contains("Criteri di qualità storici:", italian);
        if (stage == "not_passing" && attempts == minimum) Assert.Contains("66,66%", italian);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(3, 3, false)]
    [InlineData(1, 0, true)]
    [InlineData(3, 2, true)]
    [InlineData(null, null, true)]
    public void Latest_failure_cannot_belong_to_an_all_passing_or_empty_counted_cohort(
        int? attempts, int? passing, bool accepted)
    {
        var policy = Policy();
        var read = Good(policy);
        var scoped = read with
        {
            Observation = read.Observation! with
            { QualityAttempts = attempts, QualityPassingAttempts = passing }
        };
        Assert.Equal(accepted, Match(scoped, policy) is not null);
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
