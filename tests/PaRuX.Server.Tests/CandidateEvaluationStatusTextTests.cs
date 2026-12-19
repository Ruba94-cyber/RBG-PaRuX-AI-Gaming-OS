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
            CompletionMilliseconds = 514.6,
            CompletionLatencyIsLowerBound = false
        });

        Assert.Equal(" · TTFT 48 ms · measured decode 83.3 tok/s · completion 515 ms", text);
    }

    [Theory]
    [InlineData(true, "completion ≥ 515 ms (capped answer, lower bound)")]
    [InlineData(false, "completion 515 ms")]
    [InlineData(null, "observed duration 515 ms (completion unconfirmed)")]
    public void Only_explicit_uncapped_evidence_can_claim_exact_completion(bool? lowerBound, string expected)
    {
        var status = new CandidateEvaluationJobStatus
        {
            CompletionMilliseconds = 514.6,
            CompletionLatencyIsLowerBound = lowerBound
        };
        Assert.Equal(" · " + expected, CandidateEvaluationStatusText.FormatMetrics(status));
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
    [InlineData("Completed", "valid", "Ended: 2026-12-17 01:04:03 UTC")]
    [InlineData("Interrupted", "valid", "Interruption recorded: 2026-12-17 01:04:03 UTC")]
    [InlineData("Running", "valid", null)]
    [InlineData("Failed", "non-utc", null)]
    [InlineData("Failed", "backwards", null)]
    [InlineData("Failed", "missing", null)]
    public void Owner_trace_names_the_exact_run_and_only_admitted_terminal_dates(string state, string finish, string? terminal)
    {
        var started = new DateTime(2026, 12, 17, 1, 2, 3, DateTimeKind.Utc);
        var status = new CandidateEvaluationJobStatus
        {
            JobId = "0123456789abcdef0123456789abcdef",
            QualityInvocationId = "9abcdef0123456789abcdef012345678",
            Status = state, StartedUtc = started,
            CompletedUtc = finish switch
            {
                "non-utc" => DateTime.SpecifyKind(started.AddMinutes(2), DateTimeKind.Unspecified),
                "backwards" => started.AddSeconds(-1),
                "missing" => null,
                _ => started.AddMinutes(2)
            }
        };
        string text = CandidateEvaluationStatusText.FormatTrace(status, false);
        Assert.Contains("Evaluation ID: " + status.JobId, text);
        Assert.Contains("Quality run ID: " + status.QualityInvocationId, text);
        Assert.Contains("Started: 2026-12-17 01:02:03 UTC", text);
        if (terminal is not null) Assert.Contains(terminal, text);
        else
        {
            Assert.DoesNotContain("Ended:", text);
            Assert.DoesNotContain("Interruption recorded:", text);
        }
        Assert.Contains("ID valutazione:", CandidateEvaluationStatusText.FormatTrace(status, true));
    }

    [Fact]
    public void A_legacy_or_invalid_identifier_does_not_invent_coordinates()
    {
        var status = new CandidateEvaluationJobStatus { JobId = "legacy-name" };
        Assert.Empty(CandidateEvaluationStatusText.FormatTrace(status, false));
        status.JobId = "0123456789abcdef0123456789abcdef";
        status.QualityInvocationId = "00000000000000000000000000000000";
        Assert.DoesNotContain("Quality run ID:", CandidateEvaluationStatusText.FormatTrace(status, false));
        Assert.DoesNotContain(" UTC", CandidateEvaluationStatusText.FormatTrace(status, false));
    }

    [Fact]
    public void Existing_owner_status_consumes_trace_without_another_request()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private string FormatCandidateJobStatus(", StringComparison.Ordinal);
        int end = view.IndexOf("private string FormatCandidateProvisionalFit(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        var method = view[begin..end];
        Assert.Contains("CandidateEvaluationStatusText.FormatTrace(status, StartItalian)", method);
        Assert.Contains("CandidateEvaluationStatusText.FormatMetrics(status)", method);
        Assert.DoesNotContain("ModelDownloadClient", method);
    }

    [Theory]
    [InlineData("Running", "Performance", "Completed", null, null)]
    [InlineData("Interrupted", "Done", "Completed", null, null)]
    [InlineData("Failed", "Done", "Completed", "Failed", 1)]
    [InlineData("Cancelled", "Done", "Completed", "Completed", 3)]
    [InlineData("Completed", "Done", "Completed", "Completed", null)]
    [InlineData("Completed", "Done", "Completed", "Completed", 0)]
    [InlineData("Completed", "Done", "Failed", "Completed", 3)]
    [InlineData("Completed", "Performance", "Completed", "Completed", 3)]
    public void A_launch_description_is_not_a_completed_measurement_receipt(string state, string phase,
        string quality, string? performance, int? repetitions)
    {
        var status = new CandidateEvaluationJobStatus
        {
            Status = state, Phase = phase, QualityStatus = quality, PerformanceStatus = performance,
            Repetitions = repetitions, EvaluationLaunchFingerprint = "ld1:fixture"
        };
        Assert.Contains("completed measurements are not confirmed", CandidateEvaluationStatusText.FormatLaunch(status));
        Assert.Contains("misurazioni complete non confermate", CandidateEvaluationStatusText.FormatLaunch(status, italian: true));
        Assert.DoesNotContain("measured under", CandidateEvaluationStatusText.FormatLaunch(status));
    }

    [Fact]
    public void A_completed_matching_receipt_keeps_the_existing_launch_evidence()
    {
        var status = new CandidateEvaluationJobStatus
        {
            Status = "Completed", Phase = "Done", QualityStatus = "Completed", PerformanceStatus = "Completed",
            Repetitions = 3, EvaluationLaunchFingerprint = "ld1:fixture", RequestParity = "fixture-v1"
        };
        Assert.Contains("measured under the actual AUTO launch ld1:fixture with fixture-v1",
            CandidateEvaluationStatusText.FormatLaunch(status));
        status.EvaluationLaunchRefusal = "quality_performance_launch_mismatch";
        Assert.DoesNotContain(" · measured under", CandidateEvaluationStatusText.FormatLaunch(status));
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
