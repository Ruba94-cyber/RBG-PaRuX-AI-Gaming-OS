using System.Collections.Generic;
using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX;

internal static class CandidateEvaluationStatusText
{
    internal static string FormatMetrics(CandidateEvaluationJobStatus status)
    {
        var metrics = new List<string>();
        if (status.TimeToFirstTokenMilliseconds is double ttft && double.IsFinite(ttft) && ttft > 0)
            metrics.Add("TTFT " + ttft.ToString("F0", CultureInfo.InvariantCulture) + " ms");
        if (status.DecodeTokensPerSecond is double decode && double.IsFinite(decode) && decode > 0)
            metrics.Add("measured decode " + decode.ToString("F1", CultureInfo.InvariantCulture) + " tok/s");
        if (status.CompletionMilliseconds is double completion && double.IsFinite(completion) && completion > 0)
            metrics.Add(status.CompletionLatencyIsLowerBound == true
                // A capped sample stopped at the answer-token bound: the true completion time is longer.
                ? "completion ≥ " + completion.ToString("F0", CultureInfo.InvariantCulture) + " ms (capped answer, lower bound)"
                : "completion " + completion.ToString("F0", CultureInfo.InvariantCulture) + " ms");
        return metrics.Count == 0 ? string.Empty : " · " + string.Join(" · ", metrics);
    }

    /// <summary>Which quality checks failed in this run (ids only), so run-to-run variance is visible.</summary>
    internal static string FormatFailedChecks(CandidateEvaluationJobStatus status) =>
        status.QualityFailedCaseIds is { Count: > 0 } ids ? " · failed checks: " + string.Join(", ", ids) : string.Empty;

    internal static bool IsSpecialistDiagnostic(CandidateEvaluationJobStatus status) =>
        CandidateEvaluationScope.IsExactSpecialistDiagnostic(status.Capability, status.QualitySuiteId,
            status.QualitySuiteVersion, status.QualityProfileId, status.QualityProfileVersion)
        && status.PerformanceWorkloadId is null && status.PerformanceWorkloadVersion is null
        && status.Eligibility is null;

    /// <summary>Plain launch scope, keeping a diagnostic separate from an AUTO qualification.</summary>
    internal static string FormatLaunch(CandidateEvaluationJobStatus status, bool italian = false)
    {
        if (CandidateEvaluationScope.IsSpecialistDiagnosticCapability(status.Capability)
            || CandidateEvaluationScope.IsSpecialistDiagnosticProfile(status.QualityProfileId)
            || CandidateEvaluationScope.IsSpecialistDiagnosticSuite(status.QualitySuiteId))
        {
            if (!IsSpecialistDiagnostic(status)) return string.Empty;
            if (!string.IsNullOrEmpty(status.EvaluationLaunchRefusal))
                return (italian ? " · avvio diagnostico rifiutato: " : " · diagnostic launch refused: ")
                    + CandidateReasonText.Explain(status.EvaluationLaunchRefusal);
            if (string.IsNullOrEmpty(status.EvaluationLaunchFingerprint)) return string.Empty;
            return status.Capability switch
            {
                CandidateEvaluationScope.CodingDiagnosticCapability =>
                    italian ? " · avvio isolato del runtime di coding" : " · isolated Coding runtime launch",
                CandidateEvaluationScope.ToolUseDiagnosticCapability =>
                    italian ? " · diagnostica strumenti isolata, senza esecuzione" : " · isolated tool diagnostic, no execution",
                _ => italian ? " · avvio isolato del runtime di ragionamento" : " · isolated Reasoning runtime launch"
            };
        }

        if (!string.IsNullOrEmpty(status.EvaluationLaunchRefusal))
            return " · not measured under the actual AUTO launch: " + CandidateReasonText.Explain(status.EvaluationLaunchRefusal);
        if (string.IsNullOrEmpty(status.EvaluationLaunchFingerprint)) return string.Empty;
        string shortId = status.EvaluationLaunchFingerprint.Length > 19
            ? status.EvaluationLaunchFingerprint[..19] : status.EvaluationLaunchFingerprint;
        return " · measured under the actual AUTO launch " + shortId
            + (string.IsNullOrEmpty(status.RequestParity) ? string.Empty : " with " + status.RequestParity);
    }
}
