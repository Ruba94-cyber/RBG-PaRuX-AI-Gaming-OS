using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class CandidatePreparedEvaluationPresentation
{
    internal static CandidatePreparedEvaluation? Match(CandidatePreparedEvaluationRead response,
        DiscoverSpeedTarget exactFile, CandidateUtilityPolicyDefinition policy, DateTimeOffset requestedUtc,
        DateTimeOffset receivedUtc)
    {
        if (response is not { Status: "observed", Scope: CandidatePreparedEvaluationRead.SavedEvidenceScope, Observation: { } item }
            || response.PolicyDigest != CandidatePreparedEvaluationRead.Digest(policy)
            || item.CandidateKey != exactFile.CandidateKey || item.ManagedFileName != exactFile.LocalFile.FileName
            || item.Revision != exactFile.Revision || item.PublisherPin is not { } pin
            || pin.Sha256 != exactFile.Sha256 || pin.SizeBytes != exactFile.LocalFile.SizeBytes
            || item.Capability != policy.Capability || item.QualitySuiteId != policy.QualitySuiteId
            || item.QualitySuiteVersion != policy.QualitySuiteVersion || item.QualityProfileId != policy.QualityEvidenceProfileId
            || item.QualityProfileVersion != policy.QualityEvidenceProfileVersion
            || item.PerformanceWorkloadId != policy.PerformanceWorkloadId
            || item.PerformanceWorkloadVersion != policy.PerformanceWorkloadVersion
            || item.ObservedUtc.Offset != TimeSpan.Zero || item.ObservedUtc < requestedUtc || item.ObservedUtc > receivedUtc
            || !ValidStage(item.LatestQuality, item.ObservedUtc, quality: true)
            || !ValidStage(item.LatestPerformance, item.ObservedUtc, quality: false)
            // The latest failed attempt belongs to the same counted cohort.
            || item.LatestQuality.Status == "not_passing" && item.QualityAttempts is int total
                && item.QualityPassingAttempts == total
            || item.LatestQuality.Status == "not_observed" && item.LatestPerformance.Status == "not_observed"
            || item.QualityAttempts.HasValue != item.QualityPassingAttempts.HasValue
            || item.QualityAttempts < 0 || item.QualityPassingAttempts < 0
            || item.QualityPassingAttempts > item.QualityAttempts
            || item.LatestQuality.Status == "passed" && item.QualityPassingAttempts is not > 0
            || item.LatestQuality.Status == "not_observed" && item.QualityAttempts != 0)
            return null;
        return item;
    }

    private static bool ValidStage(CandidateSavedEvaluationStage? stage, DateTimeOffset observation, bool quality)
    {
        if (stage is null) return false;
        bool dated = quality ? stage.Status is "passed" or "not_passing"
            : stage.Status is "completed" or "not_completed" or "censored";
        if (!dated && stage.Status is not ("unavailable" or "not_observed")) return false;
        if (stage.RecordedUtc is not { } date) return !dated;
        return stage.Status != "not_observed" && date != default
            && date.Offset == TimeSpan.Zero && date <= observation;
    }

    // The policy is the same one used by Match for this accepted receipt. This
    // reports the numerical historical quality gate only, never full eligibility.
    internal static string Describe(CandidatePreparedEvaluation item, bool italian,
        CandidateUtilityPolicyDefinition? matchedPolicy = null)
    {
        string T(string english, string it) => italian ? it : english;
        string Stage(CandidateSavedEvaluationStage stage) => (stage.Status switch
        {
            "passed" => T("passed", "superata"),
            "not_passing" => T("did not pass", "non superata"),
            "completed" => T("completed", "completate"),
            "not_completed" => T("did not complete", "non completate"),
            "censored" => T("answer limit reached; not a complete measurement", "raggiunto il limite di risposta; misura non completa"),
            "not_observed" => T("not recorded", "non registrate"),
            _ => T("unavailable", "non disponibili")
        }) + (stage.RecordedUtc is { } date ? " · " + date.ToLocalTime().ToString("g") : string.Empty);
        string attempts = item.QualityAttempts is { } total && item.QualityPassingAttempts is { } passed
            ? "\n" + T("Saved quality attempts passed: ", "Tentativi di qualità salvati e superati: ")
                + passed + "/" + total : string.Empty;
        string QualityNumbers()
        {
            if (matchedPolicy is not { MinimumQualityRunCount: >= 2 and int minimum,
                    MinimumQualityReliabilityBasisPoints: >= 1 and <= 10000 and int floor })
                return string.Empty;
            string label = "\n" + T("Saved quality criteria: ", "Criteri di qualità storici: ");
            if (item.QualityAttempts is not int count || item.QualityPassingAttempts is not int successful
                || count < 0 || successful < 0 || successful > count || item.LatestQuality.Status == "unavailable")
                return label + T("accounting unavailable; no rate confirmed.", "conteggi non disponibili; tasso non confermato.");
            if (count < minimum)
                return label + T($"matching runs still needed: {minimum - count} ({count}/{minimum} recorded).",
                    $"esecuzioni corrispondenti ancora necessarie: {minimum - count} ({count}/{minimum} registrati).");

            // Core's reliability comparison uses truncated basis points, not a rounded percentage.
            int basisPoints = (int)((long)successful * 10000 / count);
            var culture = System.Globalization.CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
            string Percentage(int value) => (value / 100m).ToString("0.00", culture) + "%";
            return label + (basisPoints < floor
                ? T($"{Percentage(basisPoints)} is below the {Percentage(floor)} minimum.",
                    $"{Percentage(basisPoints)} è sotto il minimo di {Percentage(floor)}.")
                : T($"{Percentage(basisPoints)} reaches the {Percentage(floor)} minimum.",
                    $"{Percentage(basisPoints)} raggiunge il minimo di {Percentage(floor)}."));
        }
        string bytes = item.PublisherPin.SizeBytes.ToString("D", System.Globalization.CultureInfo.InvariantCulture);
        return T("File matched for this review: ", "File corrispondente per questa verifica: ")
            + item.ManagedFileName + " · " + bytes + " bytes"
            + "\n" + T("Publisher revision: ", "Revisione del fornitore: ") + item.Revision
            + "\nSHA-256: " + item.PublisherPin.Sha256
            + "\n" + T("Latest saved quality: ", "Ultima prova di qualità salvata: ") + Stage(item.LatestQuality) + attempts + QualityNumbers()
            + "\n" + T("Latest saved performance: ", "Ultime misure prestazionali salvate: ") + Stage(item.LatestPerformance)
            + "\n" + T("Scope: ", "Ambito: ") + item.Capability + " · " + item.QualitySuiteId + " v" + item.QualitySuiteVersion
                + " · " + item.QualityProfileId + " v" + item.QualityProfileVersion
                + " · " + item.PerformanceWorkloadId + " v" + item.PerformanceWorkloadVersion
            + "\n" + T("Checked: ", "Verificato: ") + item.ObservedUtc.ToLocalTime().ToString("g")
            + "\n" + T("Separate historical stages, not a single run or evidence of current eligibility.",
                "Sono fasi storiche distinte, non un'unica esecuzione né una prova di idoneità attuale.");
    }
}
