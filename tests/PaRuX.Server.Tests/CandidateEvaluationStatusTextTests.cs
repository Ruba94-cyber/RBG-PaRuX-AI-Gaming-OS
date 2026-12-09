using PaRuX;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvaluationStatusTextTests
{
    [Fact]
    public void FormatsFirstVisibleTokenDecodeAndCompletionLatency()
    {
        string text = CandidateEvaluationStatusText.FormatMetrics(new CandidateEvaluationJobStatus
        {
            TimeToFirstTokenMilliseconds = 48.25,
            DecodeTokensPerSecond = 83.26,
            CompletionMilliseconds = 514.6
        });

        Assert.Equal(" · TTFT 48 ms · measured decode 83.3 tok/s · completion 515 ms", text);
    }

    [Fact]
    public void HidesUnavailableOrInvalidLatencyMeasurements()
    {
        string text = CandidateEvaluationStatusText.FormatMetrics(new CandidateEvaluationJobStatus
        {
            TimeToFirstTokenMilliseconds = double.NaN,
            DecodeTokensPerSecond = 0,
            CompletionMilliseconds = double.PositiveInfinity
        });

        Assert.Equal(string.Empty, text);
    }
    [Theory]
    [InlineData(CandidateEvaluationScope.ReasoningDiagnosticCapability, CandidateEvaluationScope.ReasoningDiagnosticSuiteId,
        CandidateEvaluationScope.ReasoningDiagnosticProfileId, "Reasoning")]
    [InlineData(CandidateEvaluationScope.CodingDiagnosticCapability, CandidateEvaluationScope.CodingDiagnosticSuiteId,
        CandidateEvaluationScope.CodingDiagnosticProfileId, "Coding")]
    public void Specialist_diagnostic_is_not_reported_as_an_auto_launch(string capability, string suite, string profile, string role)
    {
        var status = new CandidateEvaluationJobStatus
        {
            Capability = capability,
            QualitySuiteId = suite,
            QualitySuiteVersion = CandidateEvaluationScope.ReasoningDiagnosticVersion,
            QualityProfileId = profile,
            QualityProfileVersion = CandidateEvaluationScope.ReasoningDiagnosticVersion,
            EvaluationLaunchFingerprint = "ld1:fixture"
        };
        Assert.True(CandidateEvaluationStatusText.IsSpecialistDiagnostic(status));
        Assert.Contains("isolated " + role, CandidateEvaluationStatusText.FormatLaunch(status));
        Assert.Contains("isolato", CandidateEvaluationStatusText.FormatLaunch(status, italian: true));
        Assert.DoesNotContain("AUTO", CandidateEvaluationStatusText.FormatLaunch(status));

        status.Eligibility = CandidateEligibilityOutcome.EligibleForFurtherReview;
        Assert.False(CandidateEvaluationStatusText.IsSpecialistDiagnostic(status));
        Assert.Empty(CandidateEvaluationStatusText.FormatLaunch(status));
    }
}
