using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateDiscoverSpeedProjectionTests
{
    private static readonly DateTime Observed = new(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
    private static readonly CandidateEvidenceIdentity Exact = new()
    {
        CandidateKey = new string('a', 64), LocalSha256 = new string('b', 64),
        SizeBytes = 1024, ManagedFileName = "fixture.gguf"
    };

    private static CandidatePerformanceEvidence Report(DateTime date, string finish = "stop", double speed = 100) => new()
    {
        RecordVersion = 3, ExecutionStatus = "Completed", Completed = true,
        ExpectedRepetitions = 3, Repetitions = 3,
        WorkloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
        WorkloadVersion = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
        RecordedUtc = date,
        Samples = [new() { FinishReason = "stop" }, new() { FinishReason = "stop" }, new() { FinishReason = finish }],
        Metrics = [new() { Name = CandidatePerformanceMetric.DecodeTokensPerSecondId,
            Unit = CandidatePerformanceMetric.TokensPerSecondUnit, Value = speed }]
    };

    private static DiscoverSpeedTarget Target() => new(Exact.CandidateKey,
        new(Exact.ManagedFileName, "fixture.gguf", Exact.SizeBytes, Observed), "fixture/model",
        new string('c', 40), "fixture.gguf", "fixture", Exact.LocalSha256);

    [Fact]
    public void Latest_exact_censored_receipt_has_no_numeric_measurement_on_the_wire()
    {
        var capped = Assert.IsType<CandidateDecodeSpeedObservation>(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(Observed.AddMinutes(-2)), Report(Observed.AddMinutes(-1), "length", 99)], Exact, Observed));
        Assert.Equal("censored", capped.Status);
        Assert.Equal(Observed.AddMinutes(-1), capped.RecordedUtc);
        Assert.Null(capped.DecodeTokensPerSecond);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string payload = JsonSerializer.Serialize(new { status = capped.Status, observation = capped }, web);
        Assert.DoesNotContain("decodeTokensPerSecond", payload);
        var desktop = Assert.IsType<DiscoverSpeedRead>(JsonSerializer.Deserialize<DiscoverSpeedRead>(payload, web));
        Assert.True(ModelDiscoverPolicy.IsCensoredSpeedFor(Target(), desktop, Observed));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(Target(), desktop, Observed));
    }

    [Fact]
    public void Uncensored_latest_remains_measured_even_after_an_older_cap_hit()
    {
        var recent = Assert.IsType<CandidateDecodeSpeedObservation>(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(Observed.AddMinutes(-2), "length"), Report(Observed.AddMinutes(-1), speed: 80)], Exact, Observed));
        Assert.Equal("measured", recent.Status);
        Assert.Equal(80d, recent.DecodeTokensPerSecond);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("zero")]
    [InlineData("failed")]
    [InlineData("tie")]
    [InlineData("future")]
    [InlineData("unknown-finish")]
    public void No_exact_measurement_never_becomes_a_cap_hit_or_an_older_rate(string condition)
    {
        var older = Report(Observed.AddMinutes(-2));
        var latest = Report(condition == "future" ? Observed.AddSeconds(1) : Observed.AddMinutes(-1),
            condition == "unknown-finish" ? "other" : "length", condition == "zero" ? 0 : 100);
        if (condition == "failed") { latest.ExecutionStatus = "Failed"; latest.Completed = false; }
        if (condition == "tie") latest.RecordedUtc = older.RecordedUtc;
        IReadOnlyCollection<CandidatePerformanceEvidence> rows = condition == "missing" ? [] : [older, latest];
        Assert.Null(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(rows, Exact, Observed));
    }

    [Theory]
    [InlineData("numeric-zero")]
    [InlineData("numeric-rate")]
    [InlineData("missing-observation")]
    [InlineData("changed-pin")]
    [InlineData("changed-file")]
    [InlineData("changed-workload")]
    [InlineData("measured-without-rate")]
    public void Desktop_requires_the_exact_typed_nonnumeric_receipt(string defect)
    {
        var target = Target();
        var exact = new DiscoverSpeedObservation(target.CandidateKey, null, Observed,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion)
        {
            ManagedFileName = target.LocalFile.FileName,
            ReviewedPublisherPin = new(target.Sha256, target.LocalFile.SizeBytes)
        };
        var reply = defect switch
        {
            "numeric-zero" => new DiscoverSpeedRead("censored", exact with { DecodeTokensPerSecond = 0 }),
            "numeric-rate" => new DiscoverSpeedRead("censored", exact with { DecodeTokensPerSecond = 80 }),
            "missing-observation" => new DiscoverSpeedRead("censored"),
            "changed-pin" => new DiscoverSpeedRead("censored", exact with { ReviewedPublisherPin = new(new string('f', 64), 1024) }),
            "changed-file" => new DiscoverSpeedRead("censored", exact with { ManagedFileName = "other.gguf" }),
            "changed-workload" => new DiscoverSpeedRead("censored", exact with { WorkloadVersion = -1 }),
            _ => new DiscoverSpeedRead("measured", exact)
        };
        Assert.False(ModelDiscoverPolicy.IsCensoredSpeedFor(target, reply, Observed));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, reply, Observed));
    }
}
