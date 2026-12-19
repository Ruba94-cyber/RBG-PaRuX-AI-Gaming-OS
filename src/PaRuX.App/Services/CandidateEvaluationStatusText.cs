using System;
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
        {
            string milliseconds = completion.ToString("F0", CultureInfo.InvariantCulture) + " ms";
            metrics.Add(status.CompletionLatencyIsLowerBound switch
            {
                true => "completion ≥ " + milliseconds + " (capped answer, lower bound)",
                false => "completion " + milliseconds,
                // Older evidence can contain timing without a recorded finish reason.
                // Keep the observation visible without presenting it as exact completion.
                null => "observed duration " + milliseconds + " (completion unconfirmed)"
            });
        }
        return metrics.Count == 0 ? string.Empty : " · " + string.Join(" · ", metrics);
    }

    /// <summary>Saved run coordinates for owner review. Never an evidence or recommendation decision.</summary>
    internal static string FormatTrace(CandidateEvaluationJobStatus status, bool italian)
    {
        if (!IsCanonicalRunId(status.JobId)) return string.Empty;
        string T(string en, string it) => italian ? it : en;
        var trace = new List<string> { T("Evaluation ID: ", "ID valutazione: ") + status.JobId };
        if (IsCanonicalRunId(status.QualityInvocationId))
            trace.Add(T("Quality run ID: ", "ID prova di qualità: ") + status.QualityInvocationId);
        if (status.StartedUtc.Kind == DateTimeKind.Utc && status.StartedUtc > DateTime.UnixEpoch)
        {
            trace.Add(T("Started: ", "Inizio: ") + FormatUtc(status.StartedUtc));
            if (status.CompletedUtc is { Kind: DateTimeKind.Utc } finished && finished >= status.StartedUtc)
            {
                if (status.Status == "Interrupted")
                    trace.Add(T("Interruption recorded: ", "Interruzione registrata: ") + FormatUtc(finished));
                else if (status.Status is "Completed" or "Failed" or "Cancelled" or "Unavailable")
                    trace.Add(T("Ended: ", "Fine: ") + FormatUtc(finished));
            }
        }
        return "\n" + string.Join(" · ", trace);

        static bool IsCanonicalRunId(string? value) =>
            Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && value == id.ToString("N");
        static string FormatUtc(DateTime stamp) => stamp.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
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
        // Core records the launch description as soon as the quality stage
        // returns. It can survive a failed, interrupted or never run performance
        // stage; it is not itself a receipt that both stages were completed.
        if (status is not { Status: "Completed", Phase: "Done", QualityStatus: "Completed",
                PerformanceStatus: "Completed", Repetitions: > 0 })
            return italian ? " · configurazione di avvio registrata; misurazioni complete non confermate"
                : " · launch configuration recorded; completed measurements are not confirmed";
        string shortId = status.EvaluationLaunchFingerprint.Length > 19
            ? status.EvaluationLaunchFingerprint[..19] : status.EvaluationLaunchFingerprint;
        return " · measured under the actual AUTO launch " + shortId
            + (string.IsNullOrEmpty(status.RequestParity) ? string.Empty : " with " + status.RequestParity);
    }
}
