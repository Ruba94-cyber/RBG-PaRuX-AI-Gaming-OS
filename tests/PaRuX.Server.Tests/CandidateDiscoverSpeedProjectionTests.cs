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
        Samples =
        [
            new() { FinishReason = "stop", GeneratedTokens = 20, DecodeMilliseconds = 20_000 / speed },
            new() { FinishReason = "stop", GeneratedTokens = 20, DecodeMilliseconds = 20_000 / speed },
            new() { FinishReason = finish, GeneratedTokens = 20, DecodeMilliseconds = 20_000 / speed }
        ],
        Metrics = [new() { Name = CandidatePerformanceMetric.DecodeTokensPerSecondId,
            Unit = CandidatePerformanceMetric.TokensPerSecondUnit, Value = speed }]
    };

    [Theory]
    [InlineData("cut-at-measurement", "stop", false)]
    [InlineData("cut-at-measurement", "length", false)]
    [InlineData("cut-behind-measurement", "stop", true)]
    [InlineData("cut-behind-measurement", "length", true)]
    [InlineData("not-saturated", "stop", true)]
    public void Exact_saved_speed_cannot_use_an_ambiguous_retention_boundary(
        string history, string finish, bool expected)
    {
        var measuredAt = Observed.AddMinutes(-2);
        CandidatePerformanceEvidence exact = Report(measuredAt, finish);
        int count = CandidateEvidenceStore.MaximumRecordsPerKind - (history == "not-saturated" ? 1 : 0);
        var ledger = new CandidateEvidenceLedger
        {
            Performance = Enumerable.Repeat(Report(Observed.AddMinutes(-1)), count - 1).Append(exact).ToList()
        };
        if (history == "cut-behind-measurement") ledger.Performance[0] = Report(measuredAt.AddTicks(-1));

        CandidateDecodeSpeedObservation? shown = CandidateEvidenceService.ProjectVerifiedDecodeSpeed([exact], Exact, Observed, ledger);

        Assert.Equal(expected, shown is not null);
        if (shown is not null)
        {
            Assert.Equal(measuredAt, shown.RecordedUtc);
            Assert.Equal(finish == "length" ? null : (double?)100d, shown.DecodeTokensPerSecond);
        }
    }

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
        Assert.Equal(Observed, capped.VerifiedUtc);
        Assert.Null(capped.DecodeTokensPerSecond);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string payload = JsonSerializer.Serialize(new { status = capped.Status, observation = capped }, web);
        Assert.DoesNotContain("decodeTokensPerSecond", payload);
        var desktop = Assert.IsType<DiscoverSpeedRead>(JsonSerializer.Deserialize<DiscoverSpeedRead>(payload, web));
        Assert.True(ModelDiscoverPolicy.IsCensoredSpeedFor(Target(), desktop, Observed.AddSeconds(-1), Observed));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(Target(), desktop, Observed.AddSeconds(-1), Observed));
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
    [InlineData(0.00000005)]
    [InlineData(-0.00000005)]
    public void Measured_display_uses_weighted_repetitions_not_tolerated_saved_drift(double drift)
    {
        var latest = Report(Observed.AddMinutes(-1), speed: 80 + drift);
        int[] tokens = [10, 20, 50];
        double[] durations = [100, 100, 800];
        for (int i = 0; i < latest.Samples.Count; i++)
        {
            latest.Samples[i].GeneratedTokens = tokens[i];
            latest.Samples[i].DecodeMilliseconds = durations[i];
        }

        var measured = Assert.IsType<CandidateDecodeSpeedObservation>(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(Observed.AddMinutes(-2)), latest], Exact, Observed));
        Assert.Equal("measured", measured.Status);
        Assert.Equal(80d, measured.DecodeTokensPerSecond);
        Assert.Equal(Observed, measured.VerifiedUtc);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(20, 0)]
    [InlineData(20, -100)]
    [InlineData(20, double.PositiveInfinity)]
    [InlineData(20, double.NaN)]
    public void Invalid_latest_sample_accounting_is_not_a_capped_or_older_rate(int tokens, double milliseconds)
    {
        var latest = Report(Observed.AddMinutes(-1), finish: "length");
        latest.Samples[1].GeneratedTokens = tokens;
        latest.Samples[1].DecodeMilliseconds = milliseconds;
        Assert.Null(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(Observed.AddMinutes(-2)), latest], Exact, Observed));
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
            VerifiedUtc = Observed,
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
        Assert.False(ModelDiscoverPolicy.IsCensoredSpeedFor(target, reply, Observed.AddSeconds(-1), Observed));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, reply, Observed.AddSeconds(-1), Observed));
    }
    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("predates-measurement")]
    [InlineData("ambiguous-clock")]
    [InlineData("clock-reversed")]
    public void Neither_measured_nor_censored_accepts_unbound_verification_time(string defect)
    {
        DiscoverSpeedTarget target = Target();
        DateTime request = Observed.AddSeconds(-5);
        var receipt = new DiscoverSpeedObservation(target.CandidateKey, 75, Observed.AddMinutes(-1),
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion)
        {
            ManagedFileName = target.LocalFile.FileName,
            ReviewedPublisherPin = new(target.Sha256, target.LocalFile.SizeBytes),
            VerifiedUtc = request
        };
        Assert.True(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new("measured", receipt), request, Observed));
        Assert.True(ModelDiscoverPolicy.IsCensoredSpeedFor(target,
            new("censored", receipt with { DecodeTokensPerSecond = null }), request, Observed));
        DateTime? observedVerification = defect switch
        {
            "missing" => null,
            "stale" => request.AddTicks(-1),
            "future" => Observed.AddTicks(1),
            "predates-measurement" => request,
            "ambiguous-clock" => DateTime.SpecifyKind(request, DateTimeKind.Unspecified),
            _ => request
        };
        DateTime received = defect == "clock-reversed" ? request.AddTicks(-1) : Observed;
        receipt = receipt with
        {
            VerifiedUtc = observedVerification,
            RecordedUtc = defect == "predates-measurement" ? request.AddTicks(1) : receipt.RecordedUtc
        };
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new("measured", receipt), request, received));
        Assert.False(ModelDiscoverPolicy.IsCensoredSpeedFor(target,
            new("censored", receipt with { DecodeTokensPerSecond = null }), request, received));
    }

    [Fact]
    public void Core_projection_refuses_an_ambiguous_clock_and_does_not_replace_the_measurement_date()
    {
        var date = Observed.AddMinutes(-2);
        Assert.Null(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(date)], Exact, DateTime.SpecifyKind(Observed, DateTimeKind.Unspecified)));
        Assert.Null(CandidateEvidenceService.ProjectVerifiedDecodeSpeed(
            [Report(DateTime.SpecifyKind(date, DateTimeKind.Unspecified))], Exact, Observed));
        var projected = Assert.IsType<CandidateDecodeSpeedObservation>(
            CandidateEvidenceService.ProjectVerifiedDecodeSpeed([Report(date)], Exact, Observed));
        Assert.Equal(date, projected.RecordedUtc);
        Assert.Equal(Observed, projected.VerifiedUtc);
    }

}
