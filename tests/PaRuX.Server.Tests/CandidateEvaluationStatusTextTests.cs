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
    [Fact]
    public void Reasoning_diagnostic_is_not_reported_as_an_auto_launch()
    {
        var status = new CandidateEvaluationJobStatus
        {
            Capability = CandidateEvaluationScope.ReasoningDiagnosticCapability,
            QualitySuiteId = CandidateEvaluationScope.ReasoningDiagnosticSuiteId,
            QualitySuiteVersion = CandidateEvaluationScope.ReasoningDiagnosticVersion,
            QualityProfileId = CandidateEvaluationScope.ReasoningDiagnosticProfileId,
            QualityProfileVersion = CandidateEvaluationScope.ReasoningDiagnosticVersion,
            EvaluationLaunchFingerprint = "ld1:fixture"
        };
        Assert.True(CandidateEvaluationStatusText.IsReasoningDiagnostic(status));
        Assert.Contains("isolated Reasoning", CandidateEvaluationStatusText.FormatLaunch(status));
        Assert.Contains("isolato", CandidateEvaluationStatusText.FormatLaunch(status, italian: true));
        Assert.DoesNotContain("AUTO", CandidateEvaluationStatusText.FormatLaunch(status));

        status.Eligibility = CandidateEligibilityOutcome.EligibleForFurtherReview;
        Assert.False(CandidateEvaluationStatusText.IsReasoningDiagnostic(status));
        Assert.Empty(CandidateEvaluationStatusText.FormatLaunch(status));
    }
}
