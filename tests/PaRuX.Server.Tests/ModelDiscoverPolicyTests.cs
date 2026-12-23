using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoverPolicyTests
{
    [Theory]
    [InlineData("matched", true)]
    [InlineData("measured-no-winner", true)]
    [InlineData("legacy", false)]
    [InlineData("partial", false)]
    [InlineData("extra-field", false)]
    [InlineData("duplicate-field", false)]
    [InlineData("uppercase-field", false)]
    [InlineData("string", false)]
    [InlineData("overflow", false)]
    [InlineData("wrong-repetitions", false)]
    [InlineData("wrong-order", false)]
    [InlineData("zero", false)]
    [InlineData("oversized", false)]
    [InlineData("outdated-positive", false)]
    [InlineData("outdated-no-winner", false)]
    [InlineData("wrong-workload", false)]
    public void Measured_shortlist_displays_only_the_whole_dated_matched_latency_cohort(string scenario, bool displays)
    {
        DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset verified = scenario.StartsWith("outdated", StringComparison.Ordinal) ? now.AddMinutes(-11) : now;
        string candidate = new('a', 64), reference = new('b', 64);
        var selected = new CandidateUtilityComparisonRequest(candidate, "exact.gguf")
        { ReviewedPublisherSha256 = new('d', 64), ReviewedPublisherSizeBytes = 20 };
        const string valid = """{"repetitions":3,"meanTimeToFirstTokenMilliseconds":43.72,"meanCompletionMilliseconds":104}""";
        System.Text.Json.JsonElement? Parse(string? json) => json is null ? null : System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
        bool hasLeader = scenario is not ("measured-no-winner" or "outdated-no-winner");
        var challengerLatency = Parse(scenario switch
        {
            "legacy" or "partial" => null,
            "extra-field" => valid.Replace("}", ""","extra":1}""", StringComparison.Ordinal),
            "duplicate-field" => valid.Replace("}", ""","repetitions":3}""", StringComparison.Ordinal),
            "uppercase-field" => valid.Replace("repetitions", "Repetitions", StringComparison.Ordinal),
            "string" => valid.Replace("43.72", @"""43.72""", StringComparison.Ordinal),
            "overflow" => valid.Replace("104", "1e9999", StringComparison.Ordinal),
            "wrong-repetitions" => valid.Replace(":3,", ":2,", StringComparison.Ordinal),
            "wrong-order" => valid.Replace("104", "20", StringComparison.Ordinal),
            "zero" => valid.Replace("43.72", "0", StringComparison.Ordinal),
            "oversized" => valid.Replace("104", "120001", StringComparison.Ordinal),
            _ => valid
        });
        var rows = new CandidateMeasuredShortlistRow[]
        {
            new(candidate, false, 25, now.AddHours(-1), hasLeader)
            {
                ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected),
                UnmetLatencyMargin = hasLeader ? null : "completion",
                MatchedLatency = challengerLatency
            },
            new(reference, true, 20, now.AddHours(-1), false)
            { MatchedLatency = scenario == "legacy" ? null : Parse(valid.Replace("43.72", "50", StringComparison.Ordinal)) }
        };
        var recent = new CandidateMeasuredShortlistRead(hasLeader ? "ReviewOnly" : "NoWinner",
            hasLeader ? "one_meets_policy_for_review" : "no_unique_policy_qualified_leader",
            rows, verified, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            scenario == "wrong-workload" ? -1 : CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
            hasLeader ? candidate : null);
        string rendered = ModelDiscoverPolicy.MeasuredShortlistText(recent, [selected], now, false,
            out var leader, out bool admitted);
        Assert.Equal(displays, rendered.Contains("mean first token", StringComparison.Ordinal));
        Assert.Equal(displays, rendered.Contains("mean completion", StringComparison.Ordinal));
        if (scenario != "wrong-workload") Assert.Contains("25 tok/s", rendered);
        if (displays)
        {
            Assert.Contains("43.72 ms", rendered);
            Assert.Contains("mean first token: 50 ms, mean completion: 104 ms", rendered);
            Assert.Contains("not a live response-time test", rendered);
            string italian = ModelDiscoverPolicy.MeasuredShortlistText(recent, [selected], now, true);
            Assert.Contains("43,72 ms", italian);
        }
        bool reviewable = hasLeader && scenario is not ("outdated-positive" or "wrong-workload");
        Assert.Equal(reviewable ? candidate : null, leader);
        Assert.Equal(scenario is not ("outdated-positive" or "wrong-workload"), admitted);
    }

    [Theory]
    [InlineData("exact-en", true)]
    [InlineData("exact-it", true)]
    [InlineData("expired", false)]
    [InlineData("future", false)]
    [InlineData("workload", false)]
    [InlineData("wrong-pin", false)]
    [InlineData("foreign-key", false)]
    [InlineData("reversed", false)]
    [InlineData("single-entry", false)]
    [InlineData("wrong-need", false)]
    [InlineData("legacy-mixed", false)]
    [InlineData("leader-mixed", false)]
    [InlineData("duplicated-reference-only", false)]
    public void Cohort_recovery_displays_both_reviewed_file_gaps_or_neither(string shape, bool admittedResult)
    {
        DateTimeOffset now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        string first = new('a', 64), second = new('b', 64);
        var pin1 = new CandidateUtilityReviewedPublisherPin(new string('c', 64), 100);
        var pin2 = new CandidateUtilityReviewedPublisherPin(new string('d', 64), 200);
        CandidateUtilityComparisonRequest[] selection =
        [
            new(first, "one.gguf") { ReviewedPublisherSha256 = pin1.Sha256, ReviewedPublisherSizeBytes = pin1.SizeBytes },
            new(second, "two.gguf") { ReviewedPublisherSha256 = pin2.Sha256, ReviewedPublisherSizeBytes = pin2.SizeBytes }
        ];
        CandidateShortlistEvidenceGap[] gaps =
        [
            new(first, pin1, "quality_insufficient_runs", new("challenger", "fresh_quality_runs")),
            new(second, pin2, "performance_evidence_incomplete_or_incomparable", new("challenger", "completed_performance"))
        ];
        var response = new CandidateMeasuredShortlistRead("NoWinner", CandidateShortlistEvidenceGap.CohortReason,
            [], now, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, null)
        { EvidenceRecoveryItems = gaps };
        switch (shape)
        {
            case "expired": response = response with { VerifiedUtc = now.AddDays(-1) }; break;
            case "future": response = response with { VerifiedUtc = now.AddTicks(1) }; break;
            case "workload": response = response with { WorkloadVersion = -1 }; break;
            case "wrong-pin": gaps[1] = gaps[1] with { ReviewedPublisherPin = pin1 }; break;
            case "foreign-key": gaps[1] = gaps[1] with { CandidateKey = new string('1', 64) }; break;
            case "reversed": Array.Reverse(gaps); break;
            case "single-entry": response = response with { EvidenceRecoveryItems = [gaps[0]] }; break;
            case "wrong-need": gaps[1] = gaps[1] with { Recovery = new("challenger", "fresh_quality_runs") }; break;
            case "legacy-mixed": response = response with { EvidenceRecovery = gaps[0].Recovery }; break;
            case "leader-mixed": response = response with { ReviewCandidateKey = second }; break;
            case "duplicated-reference-only":
                var recovery = new CandidateComparisonEvidenceRecovery("incumbent", "fresh_quality_runs");
                gaps[0] = gaps[0] with { Recovery = recovery };
                gaps[1] = gaps[1] with { Recovery = recovery, ReasonCode = gaps[0].ReasonCode };
                break;
        }
        bool italian = shape == "exact-it";
        string text = ModelDiscoverPolicy.MeasuredShortlistText(response, selection, now, italian, out var leader, out bool admitted);
        Assert.Equal(admittedResult, admitted);
        Assert.Null(leader);
        Assert.DoesNotContain("tok/s", text);
        if (admitted)
        {
            Assert.Contains(italian ? "one.gguf: servono altre prove" : "one.gguf still needs matching", text);
            Assert.Contains(italian ? "two.gguf: manca un risultato" : "two.gguf has no complete", text);
        }
        else
        {
            Assert.DoesNotContain("one.gguf", text);
            Assert.DoesNotContain("two.gguf", text);
        }
        if (shape is "expired" or "future")
            Assert.Equal("measurement_time_inconsistent", ModelDiscoverPolicy.BindShortlistVerificationToRead(
                response, now.AddSeconds(-1), now).ReasonCode);
    }

    [Theory]
    [InlineData("exact-request-boundary", true)]
    [InlineData("exact-receipt-boundary", true)]
    [InlineData("current", true)]
    [InlineData("stale", false)]
    [InlineData("future", false)]
    [InlineData("clock-rollback", false)]
    [InlineData("non-utc-receipt", false)]
    [InlineData("non-utc-verification", false)]
    public void A_review_can_show_old_measurements_only_if_the_current_request_reverified_them(string scenario, bool publish)
    {
        var requested = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var received = requested.AddSeconds(2);
        DateTimeOffset verified = scenario switch
        {
            "exact-request-boundary" => requested,
            "exact-receipt-boundary" => received,
            "stale" => requested.AddTicks(-1),
            "future" => received.AddTicks(1),
            "non-utc-verification" => requested.AddSeconds(1).ToOffset(TimeSpan.FromHours(1)),
            _ => requested.AddSeconds(1)
        };
        if (scenario == "clock-rollback") received = requested.AddSeconds(-1);
        if (scenario == "non-utc-receipt") received = received.ToOffset(TimeSpan.FromHours(1));
        string candidate = new('a', 64), reference = new('b', 64);
        var request = new CandidateUtilityComparisonRequest(candidate, "reviewed.gguf")
        { ReviewedPublisherSha256 = new('c', 64), ReviewedPublisherSizeBytes = 50 };
        var pin = CandidateUtilityReviewedPublisherPin.FromRequest(request);
        DateTimeOffset previous = requested.AddDays(-5);
        var speed = new CandidateDecodeSpeedComparison("HigherCandidateMeasuredThroughput", 20, 10, previous, previous, verified);
        var comparison = new CandidateUtilityComparisonResponse("CandidateMeetsReferenceMargin", "candidate_meets_reference_margin",
            "general_chat", true, false, false, false, "review only", DecodeSpeed: speed) { ReviewedPublisherPin = pin };
        var shortlist = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [new(candidate, false, 20, previous, true) { ReviewedPublisherPin = pin }, new(reference, true, 10, previous, false)],
            verified, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, candidate);
        CandidateUtilityComparisonResponse shownPair = ModelDiscoverPolicy.BindPairVerificationToRead(comparison, requested, received);
        CandidateMeasuredShortlistRead shownShortlist = ModelDiscoverPolicy.BindShortlistVerificationToRead(shortlist, requested, received);
        if (publish)
        {
            Assert.Same(comparison, shownPair);
            Assert.Same(shortlist, shownShortlist);
            Assert.Contains("20 tok/s", ModelDiscoverPolicy.MeasuredShortlistText(shownShortlist, [request], received, false));
            Assert.Contains("20 tokens/s", ModelDiscoverPolicy.VerifiedPairSpeedText(shownPair.DecodeSpeed, received, false));
        }
        else
        {
            Assert.Equal(comparison with { DecodeSpeed = null }, shownPair);
            Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(shownPair.DecodeSpeed, received, false));
            Assert.Equal("NoWinner", shownShortlist.Disposition);
            Assert.Equal("measurement_time_inconsistent", shownShortlist.ReasonCode);
            Assert.Null(shownShortlist.ReviewCandidateKey);
            Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(shownShortlist, [request], received, false));
        }
    }

    [Theory]
    [InlineData("shortlist_decode_measurement_unavailable", false, "latency margins were met, but a comparable generation speed")]
    [InlineData("completion_latency_censored", false, "reached the test's answer limit")]
    [InlineData("performance_cache_conditions_differ", false, "reported different prompt reuse conditions")]
    [InlineData("performance_cache_conditions_unverified", false, "did not confirm comparable prompt reuse")]
    [InlineData("candidate_does_not_meet_reference_margin", false, "latency margins were not met")]
    [InlineData("shortlist_decode_measurement_unavailable", true, "margini di latenza sono stati raggiunti")]
    [InlineData("completion_latency_censored", true, "raggiunto il limite del test")]
    [InlineData("performance_cache_conditions_differ", true, "riuso del prompt diverso tra i modelli")]
    [InlineData("performance_cache_conditions_unverified", true, "non ha confermato un riuso confrontabile")]
    [InlineData("candidate_does_not_meet_reference_margin", true, "configurati non sono stati raggiunti")]
    [InlineData("quality_below_reliability_floor", false, "fell below the required reliability threshold")]
    [InlineData("quality_below_reliability_floor", true, "non ha raggiunto la soglia di affidabilità richiesta")]
    [InlineData("candidate_quality_below_incumbent", false, "less reliable than the comparison reference")]
    [InlineData("candidate_quality_below_incumbent", true, "meno affidabile del modello di riferimento")]
    public void No_winner_distinguishes_capped_answers_failed_margins_and_unavailable_decode(
        string reason, bool italian, string expected)
    {
        var reply = new CandidateMeasuredShortlistRead("NoWinner", reason, [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(reply, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.StartsWith(italian ? "Nessun vincitore." : "No winner.", text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("tok/s", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hardware_changed", false, "verified device profile differs")]
    [InlineData("hardware_changed", true, "profilo verificato del dispositivo")]
    [InlineData("host_attestation_unavailable", false, "could not verify the current hardware and runtime")]
    [InlineData("host_attestation_unavailable", true, "non ha potuto verificare")]
    [InlineData("runtime_changed", false, "text runtime version differs")]
    [InlineData("runtime_changed", true, "versione verificata del runtime")]
    [InlineData("runtime_dependencies_changed", false, "text runtime files differ")]
    [InlineData("launch_configuration_mismatch", false, "different launch settings")]
    public void Strict_empty_environment_refusals_explain_actual_mismatch_without_a_winner_or_authority(
        string diagnostic, bool italian, string expected)
    {
        var request = new CandidateUtilityComparisonRequest(new string('a',64), "reviewed.gguf")
        { ReviewedPublisherSha256 = new string('b',64), ReviewedPublisherSizeBytes = 512 };
        var reply = new CandidateMeasuredShortlistRead("NoWinner", "comparison_environment_not_exact", [], null, null, null, null)
        { EnvironmentDiagnostic = diagnostic };
        string report = ModelDiscoverPolicy.MeasuredShortlistText(reply, [request], DateTimeOffset.UtcNow, italian,
            out string? review, out bool admitted);
        Assert.Contains(expected, report, StringComparison.Ordinal);
        Assert.Contains(italian ? "Nessun vincitore." : "No winner.", report, StringComparison.Ordinal);
        Assert.DoesNotContain("tok/s", report, StringComparison.Ordinal);
        Assert.DoesNotContain(request.ReviewedPublisherSha256!, report, StringComparison.Ordinal);
        Assert.Null(review);
        Assert.False(admitted);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("wrong-reason")]
    [InlineData("missing-request-pin")]
    [InlineData("same-digest-challengers")]
    [InlineData("contradictory-rows")]
    [InlineData("contradictory-date")]
    [InlineData("contradictory-runtime")]
    [InlineData("conflicting-recovery")]
    [InlineData("leader")]
    public void Environment_diagnostic_cannot_admit_an_unreviewed_or_contradictory_response(string scenario)
    {
        var request = new CandidateUtilityComparisonRequest(new string('a',64), "reviewed.gguf")
        { ReviewedPublisherSha256 = new string('b',64), ReviewedPublisherSizeBytes = 512 };
        var reply = new CandidateMeasuredShortlistRead("NoWinner", "comparison_environment_not_exact", [], null, null, null, null)
        { EnvironmentDiagnostic = "hardware_changed" };
        var now = DateTimeOffset.UtcNow;
        reply = scenario switch
        {
            "unknown" => reply with { EnvironmentDiagnostic = "unknown" },
            "wrong-reason" => reply with { ReasonCode = "quality_insufficient_runs" },
            "contradictory-rows" => reply with { Items = [new(new string('c',64), true, 12, now, false)] },
            "contradictory-date" => reply with { VerifiedUtc = now },
            "contradictory-runtime" => reply with { HistoricalRuntime = System.Text.Json.JsonSerializer.SerializeToElement(new { backend = "text-cuda", build = 1 }) },
            "conflicting-recovery" => reply with { EvidenceRecovery = new("challenger", "fresh_quality_runs") },
            "leader" => reply with { Disposition = "ReviewOnly", ReviewCandidateKey = request.CandidateKey },
            _ => reply
        };
        CandidateUtilityComparisonRequest[] selection = scenario switch
        {
            "missing-request-pin" => [request with { ReviewedPublisherSha256 = null }],
            "same-digest-challengers" => [request,
                new(new string('d',64), "second.gguf") { ReviewedPublisherSha256 = request.ReviewedPublisherSha256, ReviewedPublisherSizeBytes = 512 }],
            _ => [request]
        };
        string report = ModelDiscoverPolicy.MeasuredShortlistText(reply, selection, now, false, out var leader, out bool admitted);
        Assert.Contains("Comparable verified evidence is unavailable.", report, StringComparison.Ordinal);
        Assert.DoesNotContain("verified device profile", report, StringComparison.Ordinal);
        Assert.DoesNotContain("tok/s", report, StringComparison.Ordinal);
        Assert.Null(leader);
        Assert.False(admitted);
    }

    [Theory]
    [InlineData("incumbent", false, "active reference model")]
    [InlineData("incumbent", true, "modello di riferimento attivo")]
    [InlineData("challenger", false, "reviewed.gguf")]
    [InlineData("both", false, "Both the reviewed challenger (reviewed.gguf) and the active reference model")]
    public void Evidence_recovery_never_substitutes_another_model_label(string side, bool italian, string expected)
    {
        string? text = ModelDiscoverPolicy.ComparisonEvidenceRecoveryText("quality_insufficient_runs",
            new CandidateComparisonEvidenceRecovery(side, "fresh_quality_runs"), "reviewed.gguf", italian);
        Assert.NotNull(text);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        if (side == "incumbent") Assert.DoesNotContain("reviewed.gguf", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_or_inconsistent_evidence_recovery_does_not_name_a_side()
    {
        Assert.Null(ModelDiscoverPolicy.ComparisonEvidenceRecoveryText("quality_insufficient_runs",
            new CandidateComparisonEvidenceRecovery("other", "fresh_quality_runs"), "reviewed.gguf", false));
        Assert.Null(ModelDiscoverPolicy.ComparisonEvidenceRecoveryText("quality_insufficient_runs",
            new CandidateComparisonEvidenceRecovery("both", "completed_performance"), "reviewed.gguf", false));
        Assert.Null(ModelDiscoverPolicy.ComparisonEvidenceRecoveryText("quality_insufficient_runs",
            null, "reviewed.gguf", false));
    }

    [Fact]
    public void Shortlist_recovery_names_only_an_exact_requested_challenger()
    {
        string first = new('a', 64), second = new('b', 64), foreign = new('c', 64);
        var selection = new[] { new CandidateUtilityComparisonRequest(first, "first.gguf"),
            new CandidateUtilityComparisonRequest(second, "second.gguf") };
        var reply = new CandidateMeasuredShortlistRead("NoWinner", "quality_insufficient_runs", [],
            null, null, null, null)
        {
            EvidenceRecovery = new("challenger", "fresh_quality_runs"),
            EvidenceRecoveryChallengerKey = second
        };
        string exact = ModelDiscoverPolicy.MeasuredShortlistText(reply, selection, DateTimeOffset.UtcNow, false);
        Assert.Contains("second.gguf", exact, StringComparison.Ordinal);
        Assert.DoesNotContain("first.gguf", exact, StringComparison.Ordinal);
        string invalid = ModelDiscoverPolicy.MeasuredShortlistText(
            reply with { EvidenceRecoveryChallengerKey = foreign }, selection, DateTimeOffset.UtcNow, false);
        Assert.DoesNotContain(".gguf", invalid, StringComparison.Ordinal);
        Assert.DoesNotContain("fresh-process", invalid, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("second-replaced", false)]
    [InlineData("second-unavailable", false)]
    [InlineData("same-file-new-job", false)]
    [InlineData("same-job-new-completion", false)]
    [InlineData("first-replaced", false)]
    [InlineData("unrelated", true)]
    public void Measured_shortlist_depends_on_every_exact_reviewed_target_and_latest_job(string scenario, bool remains)
    {
        var first = ShortlistReceipt("first", 'a', "job-first");
        var second = ShortlistReceipt("second", 'b', "job-second");
        var unrelated = ShortlistReceipt("unrelated", 'c', "job-unrelated");
        var live = new Dictionary<string, DiscoverMeasuredReviewReceipt>(StringComparer.Ordinal)
        {
            ["first"] = first, ["second"] = second, ["unrelated"] = unrelated
        };
        DiscoverMeasuredReviewReceipt? Read(string key) => live.GetValueOrDefault(key);
        var review = Assert.IsType<DiscoverMeasuredShortlistScope>(
            DiscoverMeasuredShortlistScope.Capture([first.Target, second.Target], Read));
        switch (scenario)
        {
            case "second-replaced": live["second"] = second with { Target = second.Target with { Sha256 = new string('f', 64) } }; break;
            case "second-unavailable": live.Remove("second"); break;
            case "same-file-new-job": live["second"] = second with { EvaluationJobId = "job-new" }; break;
            case "same-job-new-completion":
                live["second"] = second with { EvaluationCompletedUtc = second.EvaluationCompletedUtc!.Value.AddSeconds(1) }; break;
            case "first-replaced": live["first"] = first with { Target = first.Target with { Revision = new string('2', 40) } }; break;
            case "unrelated": live.Remove("unrelated"); break;
        }
        Assert.Equal(remains, review.MatchesCurrent(Read));
        live["first"] = first;
        live["second"] = second;
        Assert.Equal(remains, review.MatchesCurrent(Read));
        Assert.NotNull(DiscoverMeasuredShortlistScope.Capture([first.Target, second.Target], Read));
    }

    [Fact]
    public void An_observed_shortlist_withdrawal_cannot_reopen_manual_review_when_the_same_receipt_returns()
    {
        var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var selected = ShortlistReceipt("first", 'a', "job-first");
        var pinned = new GeneralChatCandidateReview(selected.Target, now.UtcDateTime,
            "mit", "declared", "mit", now.UtcDateTime, false, false, null);
        selected = selected with { PinnedObservation = pinned };
        DiscoverMeasuredReviewReceipt? current = selected;
        DiscoverMeasuredReviewReceipt? Read(string _) => current;
        var scope = Assert.IsType<DiscoverMeasuredShortlistScope>(
            DiscoverMeasuredShortlistScope.Capture([selected.Target], Read, allowWithoutJob: true));

        Assert.Same(pinned, scope.SelectManualReview(selected.Target.CandidateKey, now, now, Read));
        current = null;
        Assert.Null(scope.SelectManualReview(selected.Target.CandidateKey, now, now, Read));
        current = selected;
        Assert.Null(scope.SelectManualReview(selected.Target.CandidateKey, now, now, Read));
        Assert.False(scope.MatchesCurrent(_ => throw new InvalidOperationException("Retired reviews do not reread evidence.")));
    }

    [Fact]
    public void A_changed_selection_cannot_start_a_shortlist_review_or_substitute_another_receipt()
    {
        var selected = ShortlistReceipt("first", 'a', "job-first");
        var current = selected with { Target = selected.Target with { Sha256 = new string('c', 64) } };
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([selected.Target], _ => current));
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([selected.Target, selected.Target], _ => selected));
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([selected.Target], _ => null));
        Assert.Null(DiscoverMeasuredShortlistScope.Capture([selected.Target], _ => selected with { EvaluationJobId = "" }));
        Assert.NotNull(DiscoverMeasuredShortlistScope.Capture([selected.Target], _ => selected));
    }

    [Theory]
    [InlineData(false, "Exact size:", "Publisher revision:", "Repository file:")]
    [InlineData(true, "Dimensione esatta:", "Revisione del fornitore:", "Percorso nel repository:")]
    public void Shortlist_picker_shows_the_full_publisher_pin_but_no_local_path_or_url(
        bool italian, string sizeLabel, string revisionLabel, string pathLabel)
    {
        var file = ShortlistReceipt("exact", 'a', "job").Target;
        file = file with
        {
            LocalFile = file.LocalFile with { SizeBytes = 17_182_345_678, FilePath = "/fixture/private/exact.gguf" },
            PinnedUrl = "https://fixture.invalid/checkpoint",
            RepoFilePath = "quantized/nested/exact.gguf"
        };
        string actual = DiscoverMeasuredShortlistScope.DescribeSelectedFile(file, italian);
        Assert.Equal(file.RepoId + " · " + file.LocalFile.FileName + "\n" + sizeLabel + " 17182345678 bytes"
            + "\n" + pathLabel + " " + file.RepoFilePath + "\n" + revisionLabel + " " + file.Revision
            + "\nSHA-256: " + file.Sha256, actual);
        Assert.DoesNotContain(file.LocalFile.FilePath, actual);
        Assert.DoesNotContain(file.PinnedUrl, actual);
    }

    [Fact]
    public void Shortlist_picker_retires_second_details_on_filter_and_refreshes_for_the_exact_selection()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private async Task<DiscoverSpeedTarget[]?> ChooseShortlistAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private DiscoverMeasuredReviewReceipt?", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string picker = view[begin..end];
        Assert.Contains("DescribeSelectedFile(first, StartItalian)", picker);
        Assert.Contains("Filter by repository, file, full revision or SHA-256", picker);
        Assert.Contains("options.SelectedItem is ComboBoxItem { Tag: DiscoverSpeedTarget second }", picker);
        Assert.Contains("? DiscoverMeasuredShortlistScope.DescribeSelectedFile(second, StartItalian) : string.Empty;", picker);
        Assert.Contains("options.SelectedItem = choiceInvalidated ? null : noSecond;\n                ShowSecondDetails();", picker);
        Assert.Contains("if (options.SelectedItem is not null) choiceInvalidated = false;\n                ShowSecondDetails();", picker);
        Assert.DoesNotContain("ModelDownloadClient", picker);
    }

    [Fact]
    public void Shortlist_choice_filter_can_find_beyond_the_display_cap_without_substituting_files()
    {
        var first = ShortlistReceipt("first", 'a', "job-first").Target;
        var last = ShortlistReceipt("specific", 'b', "job-last").Target;
        var collision = last with
        {
            CandidateKey = "collision", LocalFile = first.LocalFile with { FileName = "FIRST.gguf" }
        };
        var inventory = Enumerable.Range(0, 52).Select(i => ShortlistReceipt("model-" + i, 'c', "job").Target)
            .Append(first).Append(last).Append(collision).ToDictionary(item => item.CandidateKey, StringComparer.Ordinal);
        IEnumerable<string> keys = inventory.Keys.Concat(["missing", "substitution", "specific"]);
        var eligible = DiscoverMeasuredShortlistScope.AdditionalChoices(first, keys,
            key => key == "substitution" ? last : inventory.GetValueOrDefault(key));
        Assert.Equal(53, eligible.Length);
        var (initial, hasMore) = DiscoverMeasuredShortlistScope.FilterChoices(eligible, "");
        Assert.Equal(50, initial.Length);
        Assert.True(hasMore);
        Assert.DoesNotContain(last, initial);
        var (filtered, filteredHasMore) = DiscoverMeasuredShortlistScope.FilterChoices(eligible, "  SPECIFIC.gguf  ");
        Assert.Same(last, Assert.Single(filtered));
        Assert.False(filteredHasMore);
        Assert.Empty(DiscoverMeasuredShortlistScope.FilterChoices(eligible, new string('a', 161)).Items);
    }

    [Theory]
    [InlineData("path", 40)]
    [InlineData("digest", 40)]
    [InlineData("revision", 40)]
    [InlineData("revision", 64)]
    public void Shortlist_filter_finds_exact_pinned_challengers_beyond_the_visible_cap(string query, int revisionLength)
    {
        var exact = ShortlistReceipt("exact", 'b', "job").Target with
        {
            Revision = new string('a', revisionLength),
            RepoFilePath = "publisher-directory/Q5/exact.gguf"
        };
        var otherRevision = ShortlistReceipt("different", 'c', "job").Target with
        {
            RepoId = "publisher/" + exact.Revision,
            RepoFilePath = "other-directory/" + exact.Sha256 + ".gguf"
        };
        var eligible = Enumerable.Range(0, 52)
            .Select(i => ShortlistReceipt("candidate-" + i, 'c', "job").Target)
            .Append(otherRevision).Append(exact).ToArray();

        Assert.DoesNotContain(exact, DiscoverMeasuredShortlistScope.FilterChoices(eligible, "").Items);
        string filter = query switch
        {
            "path" => " PUBLISHER-DIRECTORY/Q5 ",
            "digest" => exact.Sha256.ToUpperInvariant(),
            "revision" => exact.Revision.ToUpperInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(query)),
        };
        var result = DiscoverMeasuredShortlistScope.FilterChoices(eligible, filter);
        Assert.Same(exact, Assert.Single(result.Items));
        Assert.False(result.HasMore);

        // Two real pins with the same revision stay separate options, not an implicit selection.
        var sameRevision = otherRevision with { Revision = exact.Revision };
        Assert.Equal(new[] { exact, sameRevision },
            DiscoverMeasuredShortlistScope.FilterChoices([exact, sameRevision], exact.Revision).Items);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Shortlist_review_requires_distinct_files_and_distinct_publisher_bytes(bool digestAlias)
    {
        var first = ShortlistReceipt("first", 'a', "job-first");
        var second = ShortlistReceipt("second", 'b', "job-second");
        var alias = second with { Target = digestAlias
            ? second.Target with { Sha256 = first.Target.Sha256, RepoId = "another/publisher" }
            : second.Target with { LocalFile = second.Target.LocalFile with { FileName = "FIRST.gguf" } } };
        DiscoverMeasuredReviewReceipt? ReadAlias(string key) => key == "first" ? first : alias;

        Assert.Null(DiscoverMeasuredShortlistScope.Capture([first.Target, alias.Target], ReadAlias));
        Assert.Empty(DiscoverMeasuredShortlistScope.AdditionalChoices(first.Target, ["first", "second"],
            key => ReadAlias(key)?.Target));
        Assert.NotNull(DiscoverMeasuredShortlistScope.Capture([first.Target, second.Target], key => key == "first" ? first : second));
    }

    [Theory]
    [InlineData(false, "Two names for the same model cannot be compared")]
    [InlineData(true, "Due nomi per lo stesso modello non si possono confrontare")]
    public void Shortlist_explains_duplicate_model_bytes_without_claiming_speed(bool italian, string explanation)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "candidate_and_reference_are_not_distinct",
            [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.Contains(explanation, text);
        Assert.DoesNotContain(italian ? "riferimento attivo verificato" : "verified active comparison reference", text);
        Assert.DoesNotContain(italian ? "Verifica velocità misurata" : "Check measured speed", text);
        Assert.DoesNotContain("tok/s", text);
    }

    private static DiscoverMeasuredReviewReceipt ShortlistReceipt(string key, char hash, string job)
    {
        var completed = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        string name = key + ".gguf";
        return new(new(key, new(name, "models/" + name, 42, completed), "publisher/model",
            new string('1', 40), name, "", new string(hash, 64)), job, completed);
    }

    [Theory]
    [InlineData(" Completed ", "exact", true, true)]
    [InlineData("failed", "exact", true, true)]
    [InlineData("cancelled", "exact", true, true)]
    [InlineData("interrupted", "exact", true, true)]
    [InlineData("unavailable", "legacy", true, true)]
    [InlineData("running", "exact", true, false)]
    [InlineData("unknown", "exact", true, false)]
    [InlineData("failed", "different", true, false)]
    [InlineData("failed", "new-version", true, false)]
    [InlineData("failed", "partial", true, false)]
    [InlineData("failed", "exact", false, false)]
    public void Terminal_matching_workload_invalidates_only_the_affected_speed_hint(
        string status, string workload, bool sameCandidate, bool expected)
    {
        string key = new('a', 64);
        string workloadId = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId;
        int version = CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion;
        CandidateEvaluationJobStatus update = new()
        {
            CandidateKey = sameCandidate ? key : new string('b', 64),
            Status = status,
            PerformanceWorkloadId = workload == "legacy" ? null : workload == "different" ? "another-workload" : workloadId,
            PerformanceWorkloadVersion = workload is "legacy" or "partial" ? null : workload == "new-version" ? version + 1 : version
        };
        Assert.Equal(expected, ModelDiscoverPolicy.InvalidatesVerifiedSpeedHint(key, update));
    }

    [Theory]
    [InlineData(false, "does not match the publisher file")]
    [InlineData(true, "non corrisponde al file del publisher")]
    public void Trending_pin_mismatch_explains_the_reason_without_showing_speed(bool italian, string explanation)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "trending_publisher_pin_mismatch",
            [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.Contains(explanation, text);
        Assert.DoesNotContain("tok/s", text);
    }

    [Theory]
    [InlineData(false, "Refresh the Model Hub")]
    [InlineData(true, "Aggiorna il Model Hub")]
    public void Shortlist_explains_a_changed_reviewed_pin_without_showing_speed(bool italian, string explanation)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "shortlist_reviewed_pin_changed",
            [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.Contains(explanation, text);
        Assert.DoesNotContain("tok/s", text);
    }

    [Theory]
    [InlineData(false, "Choose a Standard-lane model")]
    [InlineData(true, "Scegli un modello della corsia Standard")]
    public void Shortlist_explains_custom_or_nonstandard_exclusion_without_showing_speed(bool italian, string explanation)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "shortlist_requires_standard_candidate",
            [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.Contains(explanation, text);
        Assert.DoesNotContain("tok/s", text);
    }

    [Theory]
    [InlineData(false, "inconsistent with the local clock")]
    [InlineData(true, "non sono coerenti con l’orologio")]
    public void Shortlist_explains_inconsistent_measurement_times_without_showing_speed(bool italian, string explanation)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "measurement_time_inconsistent",
            [], null, null, null, null);
        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, new string('a', 64), DateTimeOffset.UtcNow, italian);
        Assert.Contains(explanation, text);
        Assert.DoesNotContain("tok/s", text);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("tie", false)]
    [InlineData("pin-changed", false)]
    [InlineData("job-changed", false)]
    [InlineData("other-challenger-changed", false)]
    [InlineData("local-licence-changed", false)]
    [InlineData("expires-during-consent", false)]
    [InlineData("future-when-confirmed", false)]
    [InlineData("inclusive-expiration", true)]
    public void Only_the_exact_current_policy_qualified_leader_can_enter_manual_review(string scenario, bool offered)
    {
        var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        string first = new('a', 64), leader = new('b', 64), reference = new('c', 64);
        DiscoverMeasuredReviewReceipt Pinned(string key, char digest)
        {
            var receipt = ShortlistReceipt(key, digest, key);
            return receipt with { PinnedObservation = new(receipt.Target, now.UtcDateTime,
                "mit", "declared", "mit", now.UtcDateTime, false, false, null) };
        }
        var records = new Dictionary<string, DiscoverMeasuredReviewReceipt>
        {
            [first] = Pinned(first, '1'), [leader] = Pinned(leader, '2')
        };
        DiscoverMeasuredReviewReceipt? Read(string key) => records.GetValueOrDefault(key);
        var scope = Assert.IsType<DiscoverMeasuredShortlistScope>(
            DiscoverMeasuredShortlistScope.Capture([records[first].Target, records[leader].Target], Read,
                allowWithoutJob: true));

        CandidateUtilityComparisonRequest Request(string key) => new(key, records[key].Target.LocalFile.FileName)
        {
            ReviewedPublisherSha256 = records[key].Target.Sha256,
            ReviewedPublisherSizeBytes = records[key].Target.LocalFile.SizeBytes
        };
        var firstRequest = Request(first);
        var leaderRequest = Request(leader);
        var top = new CandidateMeasuredShortlistRow(leader, false, 20, now.AddMinutes(-1), true)
        {
            ReviewedPublisherPin = scenario == "pin-changed" ? new(new string('f', 64), 42)
                : CandidateUtilityReviewedPublisherPin.FromRequest(leaderRequest)
        };
        var trailing = new CandidateMeasuredShortlistRow(first, false, 11, now.AddMinutes(-1), false)
        {
            UnmetLatencyMargin = "completion",
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(firstRequest)
        };
        var incumbent = new CandidateMeasuredShortlistRow(reference, true, scenario == "tie" ? 20 : 10,
            now.AddMinutes(-1), false);
        var review = new CandidateMeasuredShortlistRead(scenario == "tie" ? "NoWinner" : "ReviewOnly",
            scenario == "tie" ? "measured_throughput_tied" : "one_meets_policy_for_review",
            scenario == "tie" ? [top, incumbent, trailing] : [top, trailing, incumbent], now,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion,
            scenario == "tie" ? null : leader);
        _ = ModelDiscoverPolicy.MeasuredShortlistText(review, [firstRequest, leaderRequest], now, false, out string? admitted);
        switch (scenario)
        {
            case "job-changed": records[leader] = records[leader] with { EvaluationJobId = "new-job" }; break;
            case "other-challenger-changed": records.Remove(first); break;
            case "local-licence-changed":
                records[leader] = records[leader] with
                {
                    PinnedObservation = records[leader].PinnedObservation! with { DeclaredLicense = "unknown" }
                };
                break;
        }

        if (scenario == "expires-during-consent")
            Assert.NotNull(scope.SelectManualReview(admitted, review.VerifiedUtc, now, Read));

        DateTimeOffset consent = scenario switch
        {
            "expires-during-consent" => now.AddMinutes(2).AddTicks(1),
            "future-when-confirmed" => now.AddTicks(-1),
            "inclusive-expiration" => now.AddMinutes(2),
            _ => now
        };
        Assert.Equal(offered ? records[leader].PinnedObservation : null,
            scope.SelectManualReview(admitted, review.VerifiedUtc, consent, Read));
    }

    [Fact]
    public void Advanced_manual_review_rejects_missing_non_utc_or_uninitialized_proof_time()
    {
        var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        Assert.False(DiscoverMeasuredShortlistScope.IsManualReviewFresh(null, now));
        Assert.False(DiscoverMeasuredShortlistScope.IsManualReviewFresh(DateTimeOffset.UnixEpoch, now));
        Assert.False(DiscoverMeasuredShortlistScope.IsManualReviewFresh(now.ToOffset(TimeSpan.FromHours(1)), now));
        Assert.False(DiscoverMeasuredShortlistScope.IsManualReviewFresh(now, now.ToOffset(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Advanced_measured_manual_review_checks_expiration_at_consent_not_after_dispatch()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        root ??= new DirectoryInfo(Directory.GetCurrentDirectory());
        Assert.True(File.Exists(Path.Combine(root.FullName, "PaRuX.sln")));
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs"));
        int entry = view.IndexOf("private async Task UseCandidateInChatAsync", StringComparison.Ordinal);
        Assert.True(entry >= 0);
        int next = view.IndexOf("private static bool TryCopyCandidatePublisherChecksum", entry, StringComparison.Ordinal);
        Assert.True(next > entry);
        string body = view[entry..next];
        Assert.Contains("ownsMeasuredComparison is null", body);
        Assert.Contains("IsManualReviewFresh(measuredVerifiedUtc, DateTimeOffset.UtcNow)", body);
        int confirmation = body.IndexOf("decision != ContentDialogResult.Primary", StringComparison.Ordinal);
        Assert.True(confirmation >= 0);
        int dispatch = body.IndexOf("UseReviewedLocalModelWithIntentAsync", confirmation, StringComparison.Ordinal);
        Assert.True(dispatch > confirmation);
        Assert.Contains("!IsCurrent() || !CanUseReviewedComparison()", body[confirmation..dispatch]);
        Assert.DoesNotContain("CanUseReviewedComparison()", body[dispatch..]);
        Assert.Contains("admittedLeader is null ? null : review.VerifiedUtc", view);
    }

    [Theory]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":12345}", true)]
    [InlineData("{\"backend\":\"text-vulkan\",\"buildNumber\":12345}", true)]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":0}", false)]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":1000000000}", false)]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":\"12345\"}", false)]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":12345,\"buildNumber\":12346}", false)]
    [InlineData("{\"backend\":\"text-cuda\",\"Backend\":\"text-vulkan\",\"buildNumber\":12345}", false)]
    [InlineData("{\"backend\":\"text-cuda\",\"buildNumber\":12345,\"path\":\"a path\"}", false)]
    [InlineData("{\"backend\":\"other-engine\",\"buildNumber\":12345}", false)]
    [InlineData("null", false)]
    public void Shortlist_displays_only_bounded_historical_runtime_and_preserves_existing_outcome(string receipt, bool show)
    {
        string challenger = new('a', 64), incumbent = new('b', 64);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        CandidateUtilityComparisonRequest[] selected = [new(challenger, "chosen.gguf")
        {
            ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 10
        }];
        var first = new CandidateMeasuredShortlistRow(challenger, false, 12, now.AddSeconds(-2), true)
        {
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[0])
        };
        var second = new CandidateMeasuredShortlistRow(incumbent, true, 10, now.AddSeconds(-1), false);
        using var doc = System.Text.Json.JsonDocument.Parse(receipt);
        var result = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [first, second], now, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, challenger)
        {
            HistoricalRuntime = doc.RootElement.Clone()
        };
        string report = ModelDiscoverPolicy.MeasuredShortlistText(result, selected, now, false, out var leader, out bool admitted);
        Assert.True(admitted);
        Assert.Equal(challenger, leader);
        Assert.Contains("12 tok/s", report);
        Assert.Equal(show, report.Contains("Runtime recorded in the text tests:", StringComparison.Ordinal));
        if (show) Assert.Contains("does not verify active runtime compatibility, offload, or Vision support", report);
        Assert.DoesNotContain("Runtime recorded", ModelDiscoverPolicy.MeasuredShortlistText(
            result with { Items = [first with { ReviewedPublisherPin = null }, second] }, selected, now, false));
        Assert.DoesNotContain("Runtime recorded", ModelDiscoverPolicy.MeasuredShortlistText(result, selected, now.AddMinutes(3), false));
    }

    [Theory]
    [InlineData("whole")]
    [InlineData("legacy")]
    [InlineData("partial")]
    [InlineData("duplicate-envelope")]
    [InlineData("wrong-length")]
    public async Task Whole_shortlist_receipt_keeps_historical_runtime_optional_and_refuses_ambiguous_envelopes(string shape)
    {
        const string known = """
        {"disposition":"ReviewOnly","reasonCode":"one_meets_policy_for_review","items":[
          {"candidateKey":"one","reference":false,"decodeTokensPerSecond":12,"measuredUtc":"2026-12-08T11:59:58Z","meetsPolicyMargin":true,
           "reviewedPublisherPin":{"sha256":"abc","sizeBytes":10}},
          {"candidateKey":"two","reference":true,"decodeTokensPerSecond":10,"measuredUtc":"2026-12-08T11:59:59Z","meetsPolicyMargin":false}],
          "verifiedUtc":"2026-12-08T12:00:00Z","workloadId":"text","workloadVersion":1,"reviewCandidateKey":"one"}
        """;
        const string runtime = ""","historicalRuntime":{"backend":"text-cuda","buildNumber":12345}""";
        string json = known;
        if (shape != "legacy")
            json = json[..^1] + runtime + (shape == "duplicate-envelope" ? runtime : string.Empty) + "}";
        using var response = new System.Net.Http.HttpResponseMessage(shape == "partial"
            ? System.Net.HttpStatusCode.PartialContent : System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
        if (shape == "wrong-length") response.Content.Headers.ContentLength = 1;
        Task<CandidateMeasuredShortlistRead> Read() => CandidateManualChatReview.ReadWholeReviewedReplyAsync<CandidateMeasuredShortlistRead>(
            response, 16 * 1024, "Core did not confirm the measured shortlist.", CancellationToken.None);
        if (shape == "whole")
            Assert.Equal(12345, (await Read()).HistoricalRuntime?.GetProperty("buildNumber").GetInt32());
        else if (shape == "legacy")
            Assert.Null((await Read()).HistoricalRuntime);
        else if (shape == "duplicate-envelope")
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(Read);
        else
            await Assert.ThrowsAsync<InvalidDataException>(Read);
    }

    [Theory]
    [InlineData(120, false, true)]
    [InlineData(121, false, false)]
    [InlineData(30, true, false)]
    public void Measured_shortlist_does_not_deliver_a_review_after_its_authority_window(
        int ageSeconds, bool alternateOffset, bool fresh)
    {
        string challenger = new('a', 64), incumbent = new('b', 64);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset verified = now.AddSeconds(-ageSeconds);
        if (alternateOffset) verified = verified.ToOffset(TimeSpan.FromHours(1));
        CandidateUtilityComparisonRequest[] selected = [new(challenger, "chosen.gguf")
        {
            ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 10
        }];
        var first = new CandidateMeasuredShortlistRow(challenger, false, 12, verified.AddSeconds(-2), true)
        {
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[0])
        };
        var second = new CandidateMeasuredShortlistRow(incumbent, true, 10, verified.AddSeconds(-1), false);
        var result = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [first, second], verified, CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, challenger);

        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, selected, now, false, out var leader, out bool admitted);
        Assert.Equal(fresh, admitted);
        Assert.Equal(fresh ? challenger : null, leader);
        Assert.Contains("Historical decode measurements", text);
        if (!fresh)
        {
            Assert.StartsWith("No winner.", text);
            Assert.Contains("Reopen the comparison", text);
            Assert.DoesNotContain("Eligible for human review", text);
        }
    }

    [Fact]
    public void Measured_shortlist_presents_only_exact_historical_results()
    {
        string challenger = new('a', 64);
        string incumbent = new('b', 64);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        CandidateUtilityComparisonRequest[] selected = [new(challenger, "chosen.gguf")
        {
            ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 10
        }];
        CandidateMeasuredShortlistRow a = new(challenger, false, 12.5, now.AddMinutes(-3), true)
        {
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[0])
        };
        CandidateMeasuredShortlistRow b = new(incumbent, true, 10, now.AddMinutes(-2), false);
        var result = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [a, b], now.AddMinutes(-1), CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, challenger);

        string text = ModelDiscoverPolicy.MeasuredShortlistText(result, selected, now, false);
        Assert.Contains("Eligible for human review only", text);
        Assert.Contains("Historical decode measurements", text);
        Assert.Contains("Comparison reference: 10 tok/s", text);
        Assert.Contains("12.5 tok/s", text);
        Assert.Contains("11:57:00Z", text);
        Assert.Contains("12,5 tok/s", ModelDiscoverPolicy.MeasuredShortlistText(result, selected, now, true));

        foreach (CandidateMeasuredShortlistRead invalid in new[]
        {
            result with { Items = [a] },
            result with { Items = [a with { ReviewedPublisherPin = null }, b] },
            result with { Items = [a with { ReviewedPublisherPin = new(new string('2', 64), 10) }, b] },
            result with { Items = [a with { ReviewedPublisherPin = new(new string('1', 64), 11) }, b] },
            result with { Items = [a, b with { ReviewedPublisherPin = a.ReviewedPublisherPin }] },
            result with { Items = [b, a] },
            result with { Items = [a with { CandidateKey = incumbent }, b] },
            result with { Items = [a with { MeasuredUtc = now }, b] },
            result with { Items = [a with { DecodeTokensPerSecond = double.PositiveInfinity }, b] },
            result with { ReviewCandidateKey = incumbent },
            result with { EvidenceRecovery = new("incumbent", "fresh_quality_runs") },
            result with { EvidenceRecoveryChallengerKey = challenger },
            result with { WorkloadVersion = -1 }
        })
        {
            string refused = ModelDiscoverPolicy.MeasuredShortlistText(invalid, selected, now, false);
            Assert.StartsWith("No winner.", refused);
            Assert.DoesNotContain("tok/s", refused);
        }
    }

    [Theory]
    [InlineData("recovery-action")]
    [InlineData("recovery-target")]
    [InlineData("no-margin-explanation")]
    [InlineData("same-bytes")]
    public void Ranked_observations_require_a_coherent_receipt(string contradiction)
    {
        string first = new('a', 64), second = new('b', 64), reference = new('c', 64);
        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        CandidateUtilityComparisonRequest[] request =
        [
            new(first, "first.gguf") { ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 50 },
            new(second, "second.gguf") { ReviewedPublisherSha256 = new('2', 64), ReviewedPublisherSizeBytes = 50 }
        ];
        CandidateMeasuredShortlistRow firstRow = new(first, false, 20, now.AddMinutes(-2), true)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(request[0]) };
        CandidateMeasuredShortlistRow secondRow = new(second, false, 15, now.AddMinutes(-2), false)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(request[1]), UnmetLatencyMargin = "completion" };
        CandidateMeasuredShortlistRow referenceRow = new(reference, true, 10, now.AddMinutes(-2), false);
        var reply = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [firstRow, secondRow, referenceRow], now.AddSeconds(-3),
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, first);
        Assert.Contains("20 tok/s", ModelDiscoverPolicy.MeasuredShortlistText(reply, request, now, false));
        switch (contradiction)
        {
            case "recovery-action":
                reply = reply with { EvidenceRecovery = new("incumbent", "fresh_quality_runs") };
                break;
            case "recovery-target":
                reply = reply with { EvidenceRecoveryChallengerKey = first };
                break;
            case "no-margin-explanation":
                reply = reply with { Items = [firstRow, secondRow with { UnmetLatencyMargin = null }, referenceRow] };
                break;
            case "same-bytes":
                request[1] = request[1] with { ReviewedPublisherSha256 = request[0].ReviewedPublisherSha256 };
                reply = reply with { Items = [firstRow, secondRow with { ReviewedPublisherPin = firstRow.ReviewedPublisherPin }, referenceRow] };
                break;
        }
        string result = ModelDiscoverPolicy.MeasuredShortlistText(reply, request, now, false);
        Assert.StartsWith("No winner.", result);
        Assert.DoesNotContain("tok/s", result);
        Assert.DoesNotContain("human review only", result);
    }

    [Theory]
    [InlineData(false, "No winner.", "There is no verified active comparison reference.",
        "Check measured speed", "Comparable verified evidence is unavailable.", "No activation, recommendation or routing change.")]
    [InlineData(true, "Nessun vincitore.", "Non c’è un riferimento attivo verificato per il confronto.",
        "Verifica velocità misurata", "Non sono disponibili prove verificate comparabili.", "Nessuna attivazione, raccomandazione o modifica dell'instradamento.")]
    public void Measured_shortlist_no_winner_explains_known_refusal_without_echoing_unknown_data(
        bool italian, string noWinner, string missingReference, string separateCheck, string genericRefusal, string noChange)
    {
        var result = new CandidateMeasuredShortlistRead("NoWinner", "active_reference_unavailable",
            [], null, null, null, null);
        string key = new('a', 64);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        string refused = ModelDiscoverPolicy.MeasuredShortlistText(result, key, now, italian);
        Assert.StartsWith(noWinner, refused);
        Assert.Contains(missingReference, refused);
        Assert.Contains(separateCheck, refused);
        Assert.EndsWith(noChange, refused);
        Assert.DoesNotContain("tok/s", refused);

        string unknown = ModelDiscoverPolicy.MeasuredShortlistText(result with { ReasonCode = "<unexpected>" }, key, now, italian);
        Assert.Equal(noWinner + " " + genericRefusal + " " + noChange, unknown);
        Assert.DoesNotContain("<unexpected>", unknown);
        string contradictory = ModelDiscoverPolicy.MeasuredShortlistText(result with { VerifiedUtc = now },
            key, now, italian);
        Assert.Equal(unknown, contradictory);
    }

    [Theory]
    [InlineData(false, 32.004, 32.003, "32.004", "32.003")]
    [InlineData(true, 32.004, 32.003, "32,004", "32,003")]
    [InlineData(false, 0.004, 0.003, "0.004", "0.003")]
    [InlineData(true, 0.004, 0.003, "0,004", "0,003")]
    [InlineData(false, 0.004, 0.004, "0.004", "0.004")]
    public void Shortlist_preserves_positive_distinct_rates_in_the_verified_reply(
        bool italian, double challengerRate, double incumbentRate, string challengerText, string incumbentText)
    {
        string challenger = new('a', 64), incumbent = new('b', 64);
        var observed = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var request = new CandidateUtilityComparisonRequest(challenger, "chosen.gguf")
        {
            ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 10
        };
        bool tie = challengerRate == incumbentRate;
        var candidate = new CandidateMeasuredShortlistRow(challenger, false, challengerRate, observed.AddMinutes(-3), true)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(request) };
        var reference = new CandidateMeasuredShortlistRow(incumbent, true, incumbentRate, observed.AddMinutes(-2), false);
        var reply = new CandidateMeasuredShortlistRead(tie ? "NoWinner" : "ReviewOnly",
            tie ? "measured_throughput_tied" : "one_meets_policy_for_review", [candidate, reference], observed.AddMinutes(-1),
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, tie ? null : challenger);
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var receipt = Assert.IsType<CandidateMeasuredShortlistRead>(System.Text.Json.JsonSerializer.Deserialize<CandidateMeasuredShortlistRead>(
            System.Text.Json.JsonSerializer.Serialize(reply, json), json));

        string text = ModelDiscoverPolicy.MeasuredShortlistText(receipt, [request], observed, italian);
        Assert.Contains("chosen.gguf: " + challengerText + " tok/s", text);
        Assert.Contains((italian ? "Modello di riferimento" : "Comparison reference") + ": " + incumbentText + " tok/s", text);
        Assert.Contains(tie ? "The measured speeds are equal."
            : italian ? "Idoneo solo alla revisione umana." : "Eligible for human review only.", text);
        Assert.Contains("11:57:00Z", text);
        Assert.Contains("11:59:00Z", text);
        Assert.Contains(italian ? "Nessuna attivazione" : "No activation", text);
    }

    [Fact]
    public void Two_challengers_require_the_exact_unique_files_and_a_single_incumbent()
    {
        string a = new('a', 64), b = new('b', 64), incumbent = new('c', 64);
        CandidateUtilityComparisonRequest[] selected =
        [
            new(a, "first.gguf") { ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 20 },
            new(b, "second.gguf") { ReviewedPublisherSha256 = new('2', 64), ReviewedPublisherSizeBytes = 20 }
        ];
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        CandidateMeasuredShortlistRow first = new(a, false, 15, now.AddMinutes(-3), true)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[0]) };
        CandidateMeasuredShortlistRow second = new(b, false, 12, now.AddMinutes(-3), false)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[1]), UnmetLatencyMargin = "completion" };
        CandidateMeasuredShortlistRow current = new(incumbent, true, 10, now.AddMinutes(-3), false);
        var review = new CandidateMeasuredShortlistRead("ReviewOnly", "one_meets_policy_for_review",
            [first, second, current], now.AddMinutes(-1), CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, a);

        string text = ModelDiscoverPolicy.MeasuredShortlistText(review, selected, now, false);
        Assert.Contains("first.gguf: 15 tok/s", text);
        Assert.Contains("second.gguf: 12 tok/s", text);
        Assert.Contains("Comparison reference: 10 tok/s", text);
        Assert.Contains("second.gguf: 12 tok/s (2026-12-08 11:57:00Z, response-completion margin not met)", text);
        Assert.Contains("margine a risposta completata non raggiunto",
            ModelDiscoverPolicy.MeasuredShortlistText(review, selected, now, true));

        foreach (CandidateMeasuredShortlistRead wrong in new[]
        {
            review with { Items = [first, second, current with { CandidateKey = b }] },
            review with { Items = [first with { ReviewedPublisherPin = second.ReviewedPublisherPin },
                second with { ReviewedPublisherPin = first.ReviewedPublisherPin }, current] },
            review with { Items = [first, second with { Reference = true }, current] },
            review with { Items = [first, second with { CandidateKey = new string('d', 64) }, current] },
            review with { Items = [first, second with { MeetsPolicyMargin = true, UnmetLatencyMargin = null }, current] },
            review with { Items = [first with { UnmetLatencyMargin = "first_token" }, second, current] },
            review with { Items = [first, second with { UnmetLatencyMargin = "unknown" }, current] },
            review with { Items = [first, second with { UnmetLatencyMargin = null }, current] },
            review with { Items = [first, second, current with { UnmetLatencyMargin = "both" }] },
            review with { Items = [first, second with { DecodeTokensPerSecond = 15 }, current] },
            review with { ReviewCandidateKey = b }
        })
            Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(wrong, selected, now, false));

        Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(review,
            [selected[0], selected[1] with { ManagedFileName = "FIRST.gguf" }], now, false));
        Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(review,
            [selected[0], selected[0]], now, false));
        Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(review with
            { Items = [first, second with { ReviewedPublisherPin = first.ReviewedPublisherPin }, current] },
            [selected[0], selected[1] with { ReviewedPublisherSha256 = selected[0].ReviewedPublisherSha256 }], now, false));
        var ambiguous = review with { Disposition = "NoWinner", ReasonCode = "multiple_policy_qualified",
            ReviewCandidateKey = null, Items = [first, second with { MeetsPolicyMargin = true, UnmetLatencyMargin = null }, current] };
        string noWinner = ModelDiscoverPolicy.MeasuredShortlistText(ambiguous, selected, now, false);
        Assert.StartsWith("No winner.", noWinner);
        Assert.Contains("second.gguf: 12 tok/s", noWinner);
        Assert.Contains("More than one challenger", noWinner);
        Assert.Contains("first.gguf: 15 tok/s (2026-12-08 11:57:00Z, configured comparison margin met)", noWinner);
        Assert.Contains("second.gguf: 12 tok/s (2026-12-08 11:57:00Z, configured comparison margin met)", noWinner);
        Assert.Contains("Comparison reference: 10 tok/s (2026-12-08 11:57:00Z)", noWinner);
        Assert.Contains("margine di confronto configurato raggiunto",
            ModelDiscoverPolicy.MeasuredShortlistText(ambiguous, selected, now, true));
    }

    [Theory]
    [InlineData("incumbent", false, "The reference model recorded the highest generation speed")]
    [InlineData("incumbent", true, "Il modello di riferimento ha registrato la velocità di generazione più alta")]
    [InlineData("latency", false, "The fastest challenger did not meet the configured latency margins")]
    [InlineData("latency", true, "Il candidato più veloce non ha rispettato i margini di latenza configurati")]
    [InlineData("partial-tie", false, "The fastest recorded speeds are tied")]
    [InlineData("partial-tie", true, "Le velocità registrate più alte sono a pari merito")]
    [InlineData("all-tied", false, "The measured speeds are equal")]
    public void Shortlist_explains_the_verified_no_winner_cohort_without_granting_review(
        string outcome, bool italian, string explanation)
    {
        string a = new('a', 64), b = new('b', 64), incumbent = new('c', 64);
        CandidateUtilityComparisonRequest[] selected =
        [
            new(a, "first.gguf") { ReviewedPublisherSha256 = new('1', 64), ReviewedPublisherSizeBytes = 20 },
            new(b, "second.gguf") { ReviewedPublisherSha256 = new('2', 64), ReviewedPublisherSizeBytes = 20 }
        ];
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        CandidateMeasuredShortlistRow first = new(a, false, 16, now.AddMinutes(-3), false)
        {
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[0]),
            UnmetLatencyMargin = "first_token"
        };
        CandidateMeasuredShortlistRow second = new(b, false, outcome is "partial-tie" or "all-tied" ? 16 : 14,
            now.AddMinutes(-3), true)
        { ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(selected[1]) };
        CandidateMeasuredShortlistRow current = new(incumbent, true,
            outcome == "incumbent" ? 18 : outcome == "all-tied" ? 16 : 12, now.AddMinutes(-3), false);
        string reason = outcome is "partial-tie" or "all-tied" ? "measured_throughput_tied"
            : "no_unique_policy_qualified_leader";
        var receipt = new CandidateMeasuredShortlistRead("NoWinner", reason,
            outcome == "incumbent" ? [current, first, second] : [first, second, current],
            now.AddMinutes(-1), CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion, null);

        string shown = ModelDiscoverPolicy.MeasuredShortlistText(receipt, selected, now, italian);
        Assert.StartsWith(italian ? "Nessun vincitore." : "No winner.", shown);
        Assert.Contains(explanation, shown);
        Assert.Contains("tok/s", shown);
        Assert.Contains(italian ? "Nessuna attivazione" : "No activation", shown);

        var wrong = receipt with
        {
            Items = receipt.Items!.Select(row => row.CandidateKey == a
                ? row with { ReviewedPublisherPin = null } : row).ToArray()
        };
        string refused = ModelDiscoverPolicy.MeasuredShortlistText(wrong, selected, now, italian);
        Assert.DoesNotContain(explanation, refused);
        Assert.DoesNotContain("tok/s", refused);
        Assert.DoesNotContain("tok/s", ModelDiscoverPolicy.MeasuredShortlistText(
            receipt with { ReviewCandidateKey = a }, selected, now, italian));
    }

    [Theory]
    [InlineData("weights/nested/draft/model.gguf", false)]
    [InlineData("weights/model-mtp.gguf", false)]
    [InlineData("weights/model-mmproj.gguf", false)]
    [InlineData("weights/model-00001-of-00002.gguf", false)]
    [InlineData("weights/drafting/model.gguf", true)]
    [InlineData("weights/model.gguf", true)]
    public void Measured_review_will_not_bind_a_current_pin_for_a_nonprimary_file(string path, bool accepted)
    {
        var (_, model, candidate) = SpeedFixture();
        var pin = model.Provenance!;
        candidate.RepoFilePath = pin.RepoFilePath = path;
        model.FileName = path.Split('/')[^1];
        Assert.Null(model.SplitSet); // A legacy inventory row can be missing split metadata.
        var review = ModelDiscoverPolicy.BindGeneralChatReview(candidate.Key, model.FileName, [candidate], [model]);
        Assert.Equal(accepted, review is not null);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("unknown time zone")]
    [InlineData("epoch time")]
    [InlineData("path")]
    public void Speed_and_shortlist_refuse_unusable_local_file_observations(string missing)
    {
        var (entry, model, candidate) = SpeedFixture();
        Assert.NotNull(ModelDiscoverPolicy.BindVerifiedSpeed(entry, [model], [candidate]));
        Assert.NotNull(ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
        if (missing == "length")
            candidate.DeclaredSizeBytes = model.Provenance!.SizeBytes = model.SizeBytes = 0;
        if (missing == "unknown time zone")
            model.Provenance!.FileLastWriteUtc = model.LastWriteTimeUtc =
                DateTime.SpecifyKind(model.LastWriteTimeUtc, DateTimeKind.Unspecified);
        if (missing == "epoch time")
            model.Provenance!.FileLastWriteUtc = model.LastWriteTimeUtc = DateTime.UnixEpoch;
        if (missing == "path") model.FilePath = " ";
        var binding = new DiscoverLocalFile(model.FileName, model.FilePath, model.SizeBytes, model.LastWriteTimeUtc);
        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry with { LocalFile = binding }, [model], [candidate]));
        Assert.Null(ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
    }

    [Theory]
    [InlineData("weights/model.gguf", "model.gguf", true)]
    [InlineData("weights/drafting/model.gguf", "model.gguf", true)]
    [InlineData("weights/draft/model.gguf", "model.gguf", false)]
    [InlineData("weights/mtp/model.gguf", "model.gguf", false)]
    [InlineData("weights/model-00001-of-00002.gguf", "model-00001-of-00002.gguf", false)]
    [InlineData("weights/model-mmproj.gguf", "model-mmproj.gguf", false)]
    [InlineData("weights/model.gguf", "another.gguf", false)]
    [InlineData("weights/model.gguf", "MODEL.gguf", false)]
    public void Individual_speed_requires_the_exact_publisher_primary_leaf(string path, string name, bool expected)
    {
        var (entry, model, candidate) = SpeedFixture();
        candidate.RepoFilePath = model.Provenance!.RepoFilePath = path;
        candidate.PinnedUrl = model.Provenance.PinnedSourceUrl = $"https://huggingface.co/{candidate.RepoId}/resolve/{candidate.Revision}/{path}";
        model.FileName = name;
        model.FilePath = "models/" + name;
        var binding = new DiscoverLocalFile(name, model.FilePath, model.SizeBytes, model.LastWriteTimeUtc);
        Assert.Equal(expected, ModelDiscoverPolicy.BindVerifiedSpeed(entry with { LocalFile = binding }, [model], [candidate]) is not null);
    }

    [Theory]
    [InlineData("individual-speed")]
    [InlineData("comparison")]
    [InlineData("general-chat-review")]
    public void An_explicit_ignore_marker_blocks_an_otherwise_active_exact_publisher_file(string surface)
    {
        var (entry, model, candidate) = SpeedFixture();
        object? Bind() => surface switch
        {
            "individual-speed" => ModelDiscoverPolicy.BindVerifiedSpeed(entry, [model], [candidate]),
            "comparison" => ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]),
            _ => ModelDiscoverPolicy.BindGeneralChatReview(candidate.Key, model.FileName, [candidate], [model])
        };

        Assert.Equal("active", candidate.Disposition);
        Assert.NotNull(Bind());
        candidate.IgnoredUtc = model.LastWriteTimeUtc.AddTicks(1);
        Assert.Null(Bind());
        candidate.IgnoredUtc = null;
        Assert.NotNull(Bind());
    }

    [Theory]
    [InlineData("feature-extraction")]
    [InlineData("sentence-similarity")]
    [InlineData("text-ranking")]
    [InlineData("Text-Generation")]
    public void A_conflicting_publisher_task_retires_the_displayed_general_chat_speed_receipt(string pipeline)
    {
        var (entry, model, candidate) = SpeedFixture();
        DiscoverSpeedTarget? Bind() => ModelDiscoverPolicy.BindVerifiedSpeed(entry, [model], [candidate]);
        candidate.DeclaredPipelineTag = "text-generation";
        var exact = Assert.IsType<DiscoverSpeedTarget>(Bind());
        var peer = new WorkflowQueueIdentity(new Uri("http://127.0.0.1:1234"), "fixture", 1, 2, 3,
            "fixture.exe", "fixture.json");
        var displayed = new DiscoverSpeedDisplayScope(exact, peer);
        Assert.True(displayed.TryRetain(exact, peer, peer));

        candidate.DeclaredPipelineTag = pipeline;
        Assert.Null(Bind());
        Assert.False(displayed.TryRetain(Bind(), peer, peer));

        // Missing optional metadata is compatible with legacy discovery, but
        // does not resurrect a receipt retired by a contradictory observation.
        candidate.DeclaredPipelineTag = null;
        Assert.Equal(exact, Bind());
        Assert.False(displayed.TryRetain(Bind(), peer, peer));
    }

    [Fact]
    public void Shortlist_binding_refuses_old_or_ambiguous_installed_provenance()
    {
        var (_, model, candidate) = SpeedFixture();
        DiscoverSpeedTarget identity = Assert.IsType<DiscoverSpeedTarget>(
            ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
        Assert.Null(ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model, model]));
        model.FilePath += ".replacement";
        Assert.NotEqual(identity, ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
        model.LastWriteTimeUtc = model.LastWriteTimeUtc.AddSeconds(1);
        Assert.Null(ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
    }

    [Theory]
    [InlineData("null-path")]
    [InlineData("empty-repository")]
    [InlineData("null-revision")]
    [InlineData("mutable-revision")]
    [InlineData("empty-source")]
    public void Shortlist_requires_a_complete_immutable_source_even_when_provenance_matches(string condition)
    {
        var (_, model, candidate) = SpeedFixture();
        var pin = model.Provenance!;
        switch (condition)
        {
            case "null-path": candidate.RepoFilePath = pin.RepoFilePath = null!; break;
            case "empty-repository": candidate.RepoId = pin.RepoId = ""; break;
            case "null-revision": candidate.Revision = pin.Revision = null!; break;
            case "mutable-revision": candidate.Revision = pin.Revision = "main"; break;
            case "empty-source": candidate.PinnedUrl = pin.PinnedSourceUrl = ""; break;
        }
        Assert.Null(ModelDiscoverPolicy.BindShortlistChallenger(candidate, model.FileName, [model]));
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("changed-digest", false)]
    [InlineData("changed-length", false)]
    [InlineData("changed-path", false)]
    [InlineData("changed-observed-time", false)]
    [InlineData("public-revoked", false)]
    [InlineData("changed-pipeline", false)]
    [InlineData("changed-architecture", false)]
    [InlineData("changed-tags", false)]
    [InlineData("reordered-tags", true)]
    [InlineData("changed-license", false)]
    [InlineData("changed-local-ack", false)]
    [InlineData("ambiguous-catalog", false)]
    [InlineData("ambiguous-inventory", false)]
    [InlineData("old-wire-missing-pin", false)]
    public void General_chat_review_requires_the_same_unique_exact_inventory_and_license(
        string change, bool accepted)
    {
        var (_, model, candidate) = SpeedFixture();
        candidate.PublicUngatedVerified = true;
        candidate.DeclaredPipelineTag = "text-generation";
        candidate.DeclaredArchitecture = "fixture-v1";
        candidate.DeclaredTags = ["chat", "gguf"];
        bool changed = false;
        GeneralChatCandidateReview? Capture() => ModelDiscoverPolicy.BindGeneralChatReview(
            candidate.Key, model.FileName,
            change == "ambiguous-catalog" && changed ? [candidate, candidate] : [candidate],
            change == "ambiguous-inventory" && changed ? [model, model] : [model]);

        var reviewed = Assert.IsType<GeneralChatCandidateReview>(Capture());
        Assert.Equal(model.FileName, reviewed.File.LocalFile.FileName);
        Assert.Equal(candidate.DeclaredSha256, reviewed.File.Sha256);
        changed = true;
        var provenance = model.Provenance!;
        switch (change)
        {
            case "changed-digest":
                candidate.DeclaredSha256 = provenance.ExpectedSha256 = provenance.ComputedSha256 = new string('d', 64);
                break;
            case "changed-length":
                candidate.DeclaredSizeBytes = provenance.SizeBytes = model.SizeBytes = 2 * model.SizeBytes;
                break;
            case "changed-path": model.FilePath += ".replacement"; break;
            case "changed-observed-time": candidate.LastSeenUtc = candidate.LastSeenUtc.AddSeconds(1); break;
            case "public-revoked": candidate.PublicUngatedVerified = false; break;
            case "changed-pipeline": candidate.DeclaredPipelineTag = "sentence-similarity"; break;
            case "changed-architecture": candidate.DeclaredArchitecture = "fixture-v2"; break;
            case "changed-tags": candidate.DeclaredTags.Add("different-lane"); break;
            case "reordered-tags": candidate.DeclaredTags.Reverse(); break;
            case "changed-license": candidate.DeclaredLicense = "a-different-license"; break;
            case "changed-local-ack": provenance.ReviewAcknowledged = !provenance.ReviewAcknowledged; break;
            case "old-wire-missing-pin": provenance.ExpectedSha256 = null; break;
        }
        Assert.Equal(accepted, GeneralChatCandidateReview.Matches(reviewed, Capture()));
        Assert.False(GeneralChatCandidateReview.Matches(null, null));
    }

    private const long GiB = 1024L * 1024 * 1024;

    private static DiscoverEntry E(string id, DiscoverTask task = DiscoverTask.Chat, DiscoverFit fit = DiscoverFit.FitsGpu,
        long size = 4 * GiB, bool curated = true, bool installed = false, bool online = false, string repo = "", string quant = "Q4_K_M") =>
        new(id, id, "desc " + id, string.IsNullOrEmpty(repo) ? "org/" + id : repo, task, curated, size, quant, "7B", 32768, fit, null, false, installed, online);

    [Theory]
    [InlineData("coding", null, "standard", DiscoverTask.Coding)]
    [InlineData("general", new[] { "image.generate" }, "standard", DiscoverTask.Image)]
    [InlineData("general", new[] { "video.generate" }, "standard", DiscoverTask.Video)]
    [InlineData("general", new[] { "vision" }, "standard", DiscoverTask.Vision)]
    [InlineData("general", new[] { "chat.reasoning" }, "standard", DiscoverTask.Reasoning)]
    [InlineData("embedding", null, "standard", DiscoverTask.Embeddings)]
    [InlineData("reranker", null, "standard", DiscoverTask.Embeddings)]
    [InlineData("abliterated", null, "standard", DiscoverTask.Uncensored)]
    [InlineData("uncensored-roleplay", null, "standard", DiscoverTask.Uncensored)]
    [InlineData("coding", new[] { "coding" }, "uncensored", DiscoverTask.Uncensored)]
    [InlineData("audio", null, "standard", DiscoverTask.Audio)]
    [InlineData("", null, null, DiscoverTask.Chat)]
    public void Classify_uses_metadata_with_unfiltered_winning(string category, string[]? caps, string? profile, DiscoverTask expected) =>
        Assert.Equal(expected, ModelDiscoverPolicy.Classify(category, caps, profile));

    [Fact]
    public void Capability_tags_beat_the_category_word() =>
        Assert.Equal(DiscoverTask.Coding, ModelDiscoverPolicy.Classify("vision", new[] { "coding" }, "standard"));

    [Theory]
    [InlineData(ModelHardwareFitTier.ExcellentFullGpu, true, DiscoverFit.RunsFast)]
    [InlineData(ModelHardwareFitTier.FullGpuLikely, true, DiscoverFit.FitsGpu)]
    [InlineData(ModelHardwareFitTier.PartialOffload, true, DiscoverFit.NeedsOffload)]
    [InlineData(ModelHardwareFitTier.PartialOffload, false, DiscoverFit.CpuOnly)]
    [InlineData(ModelHardwareFitTier.NotRecommended, true, DiscoverFit.TooBig)]
    [InlineData(ModelHardwareFitTier.Unknown, true, DiscoverFit.Unknown)]
    public void Fit_badge_follows_the_shared_estimator_tier(ModelHardwareFitTier tier, bool gpu, DiscoverFit expected) =>
        Assert.Equal(expected, ModelDiscoverPolicy.FitFromEstimate(new ModelHardwareFitEstimate { Tier = tier, PreferredGpuMemoryLimitBytes = gpu ? GiB : 0 }));

    [Fact]
    public void Missing_estimate_is_unknown_not_a_guess() =>
        Assert.Equal(DiscoverFit.Unknown, ModelDiscoverPolicy.FitFromEstimate(null));

    [Fact]
    public void Real_estimator_on_a_16GB_card_says_small_model_fast_and_huge_model_too_big()
    {
        var hw = new RuntimeManagerHardwareStatus
        {
            GpuDetected = true, VramTotalMib = 16384, RamTotalBytes = 32 * GiB, GpuInventoryAvailable = true,
            GpuAdapters = new List<GpuAdapterStatus> { new() { Index = 0, Name = "Test GPU", DedicatedVideoMemoryBytes = 16 * GiB } }
        };
        Assert.Equal(DiscoverFit.RunsFast,
            ModelDiscoverPolicy.FitFromEstimate(ModelHardwareFitEstimator.Estimate(2 * GiB, hw)));
        Assert.Equal(DiscoverFit.TooBig,
            ModelDiscoverPolicy.FitFromEstimate(ModelHardwareFitEstimator.Estimate(200 * GiB, hw)));
    }

    [Theory]
    [InlineData("amd")]
    [InlineData("intel")]
    public void Normalized_shared_memory_backend_can_offload_without_legacy_gpu_flag(string vendor)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 32 * GiB,
            GpuDetected = false,
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                Vendor = vendor, GpuPresent = true, AcceleratorEligible = true,
                SharedMemoryPrimary = true, SharedSystemMemoryLimitBytes = 8 * GiB,
                UsableSystemRamBytes = 24 * GiB
            }
        };
        var estimate = ModelHardwareFitEstimator.Estimate(12 * GiB, hardware);
        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.True(estimate.UsesSharedSystemMemory);
        Assert.Equal(DiscoverFit.NeedsOffload, ModelDiscoverPolicy.FitFromEstimate(estimate));
    }

    [Fact]
    public void Physically_detected_gpu_without_an_eligible_backend_gets_a_CPU_only_badge()
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 32 * GiB,
            GpuDetected = true, VramTotalMib = 16384,
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                Vendor = "nvidia", GpuPresent = true, AcceleratorEligible = false,
                DedicatedVideoMemoryBytes = 16 * GiB, UsableSystemRamBytes = 24 * GiB
            }
        };
        var estimate = ModelHardwareFitEstimator.Estimate(12 * GiB, hardware);
        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.Equal(DiscoverFit.CpuOnly, ModelDiscoverPolicy.FitFromEstimate(estimate));
    }

    [Theory]
    [InlineData("curated")]
    [InlineData("discovered")]
    public void Remote_candidate_does_not_inherit_same_repo_installation(string sourceKind)
    {
        var local = new ManagedModelInfo
        {
            RepoId = "fixture/Model-GGUF", FileName = "model-Q4_K_M.gguf", FilePath = "models/model-Q4_K_M.gguf",
            SizeBytes = 4 * GiB, LastBenchmarkTokensPerSecond = 500
        };
        var model = new RecommendedModel
        {
            Id = "local:model-Q4_K_M", SourceKind = sourceKind, SizeBasis = "exact_local_file",
            HuggingFaceRepoId = local.RepoId, QuantHint = "Q4_K_M", EstimatedSizeBytes = local.SizeBytes
        };

        Assert.Null(ModelDiscoverPolicy.BindInstalledFile(model, new[] { local }));
    }

    [Fact]
    public void Local_use_binds_only_the_explicit_inventory_entry_and_rechecks_it()
    {
        var local = new ManagedModelInfo
        {
            RepoId = "fixture/Model-GGUF", FileName = "model-Q4_K_M.gguf", FilePath = "models/model-Q4_K_M.gguf",
            SizeBytes = 4 * GiB, LastWriteTimeUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        var otherQuant = new ManagedModelInfo
        {
            RepoId = local.RepoId, FileName = "model-Q8_0.gguf", FilePath = "models/model-Q8_0.gguf",
            SizeBytes = 8 * GiB
        };
        var model = new RecommendedModel
        {
            Id = "local:model-Q4_K_M", SourceKind = "installed", SizeBasis = "exact_local_file",
            HuggingFaceRepoId = local.RepoId, EstimatedSizeBytes = local.SizeBytes,
            InstalledObservationWriteUtc = local.LastWriteTimeUtc
        };
        Assert.Null(ModelDiscoverPolicy.BindInstalledFile(model, new[] { otherQuant }));
        Assert.Null(ModelDiscoverPolicy.BindInstalledFile(model, new[] { local, local }));
        DiscoverLocalFile binding = Assert.IsType<DiscoverLocalFile>(
            ModelDiscoverPolicy.BindInstalledFile(model, new[] { otherQuant, local }));
        Assert.Same(local, ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, new[] { otherQuant, local }));
        Assert.Null(ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, new[] { otherQuant }));
        Assert.Null(ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, new[] { local, local }));

        local.FilePath = "other/model-Q4_K_M.gguf";
        Assert.Null(ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, new[] { local }));
        local.FilePath = binding.FilePath;
        local.LastWriteTimeUtc = binding.LastWriteTimeUtc.AddDays(1);
        Assert.Null(ModelDiscoverPolicy.ResolveBoundInstalledFile(binding, new[] { local }));
        local.SizeBytes++;
        Assert.Null(ModelDiscoverPolicy.BindInstalledFile(model, new[] { local }));
    }

    [Fact]
    public void Speed_text_distinguishes_verified_measurement_from_missing_evidence()
    {
        Assert.Contains("No verified speed", ModelDiscoverPolicy.SpeedText(null, false, false), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nessuna velocità verificata", ModelDiscoverPolicy.SpeedText(null, false, true), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ModelDiscoverPolicy.SpeedText(null, false, false), ModelDiscoverPolicy.SpeedText(double.NaN, true, false));
        Assert.Equal(ModelDiscoverPolicy.SpeedText(null, false, false), ModelDiscoverPolicy.SpeedText(50, false, false));
        Assert.Contains("measured", ModelDiscoverPolicy.SpeedText(50, true, false), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("misurati", ModelDiscoverPolicy.SpeedText(50, true, true), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("revision")]
    [InlineData("path")]
    [InlineData("url")]
    [InlineData("digest")]
    [InlineData("length")]
    [InlineData("status")]
    [InlineData("duplicate")]
    [InlineData("changed-file")]
    public void Verified_speed_request_requires_the_exact_unique_managed_publisher_pin(string mismatch)
    {
        var (entry, model, candidate) = SpeedFixture();
        Assert.NotNull(ModelDiscoverPolicy.BindVerifiedSpeed(entry, new[] { model }, new[] { candidate }));

        switch (mismatch)
        {
            case "repo": candidate.RepoId += "-other"; break;
            case "revision": candidate.Revision = new string('b', 40); break;
            case "path": candidate.RepoFilePath = "different/model.gguf"; break;
            case "url": candidate.PinnedUrl += "?download=true"; break;
            case "digest": candidate.DeclaredSha256 = new string('a', 64); break;
            case "length": candidate.DeclaredSizeBytes++; break;
            case "status": candidate.Disposition = "ignored"; break;
            case "changed-file": model.FilePath = "other/model.gguf"; break;
        }

        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry, new[] { model },
            mismatch == "duplicate" ? new[] { candidate, candidate } : new[] { candidate }));
    }

    [Fact]
    public void Verified_speed_is_not_offered_for_unverified_split_or_unrunnable_models()
    {
        var (entry, model, candidate) = SpeedFixture();
        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry with { Fit = DiscoverFit.TooBig },
            new[] { model }, new[] { candidate }));
        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry with { Task = DiscoverTask.Uncensored },
            new[] { model }, new[] { candidate }));
        model.SplitSet = new ManagedModelSplitInfo { Complete = true };
        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry, new[] { model }, new[] { candidate }));
        model.SplitSet = null;
        model.Provenance!.IntegrityStatus = "unavailable";
        Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry, new[] { model }, new[] { candidate }));
    }

    [Fact]
    public void Verified_speed_observation_must_name_this_candidate_current_workload_and_a_valid_time()
    {
        var (entry, model, candidate) = SpeedFixture();
        DiscoverSpeedTarget target = Assert.IsType<DiscoverSpeedTarget>(
            ModelDiscoverPolicy.BindVerifiedSpeed(entry, new[] { model }, new[] { candidate }));
        DateTime now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var valid = new DiscoverSpeedObservation(target.CandidateKey, 52.3, now.AddMinutes(-1),
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion)
        {
            VerifiedUtc = now,
            ManagedFileName = target.LocalFile.FileName,
            ReviewedPublisherPin = new(target.Sha256, target.LocalFile.SizeBytes)
        };
        Assert.True(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("measured", valid), now.AddSeconds(-1), now));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("measured", valid),
            now.AddSeconds(-1), DateTime.SpecifyKind(now, DateTimeKind.Unspecified)));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("unavailable", valid), now.AddSeconds(-1), now));
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("measured"), now.AddSeconds(-1), now));
        foreach (DiscoverSpeedObservation rejected in new[]
        {
            valid with { CandidateKey = new string('d', 64) },
            valid with { WorkloadVersion = valid.WorkloadVersion - 1 },
            valid with { WorkloadId = "other-workload" },
            valid with { RecordedUtc = now.AddSeconds(1) },
            valid with { RecordedUtc = DateTime.SpecifyKind(valid.RecordedUtc, DateTimeKind.Unspecified) },
            valid with { DecodeTokensPerSecond = double.PositiveInfinity },
            valid with { DecodeTokensPerSecond = 0 },
        })
            Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("measured", rejected), now.AddSeconds(-1), now));
    }

    [Theory]
    [InlineData("missing receipt")]
    [InlineData("wrong same-key hash")]
    [InlineData("wrong same-key size")]
    [InlineData("alias basename")]
    [InlineData("absolute file")]
    public void Same_candidate_speed_requires_exact_returned_bytes_and_basename(string change)
    {
        var (entry, model, candidate) = SpeedFixture();
        DiscoverSpeedTarget target = Assert.IsType<DiscoverSpeedTarget>(
            ModelDiscoverPolicy.BindVerifiedSpeed(entry, [model], [candidate]));
        DateTime now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
        var valid = new DiscoverSpeedObservation(target.CandidateKey, 52.3, now.AddMinutes(-1),
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId,
            CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion)
        {
            VerifiedUtc = now,
            ManagedFileName = target.LocalFile.FileName,
            ReviewedPublisherPin = new(target.Sha256, target.LocalFile.SizeBytes)
        };
        var changed = change switch
        {
            "missing receipt" => valid with { ManagedFileName = null, ReviewedPublisherPin = null },
            "wrong same-key hash" => valid with { ReviewedPublisherPin = new(new string('e', 64), target.LocalFile.SizeBytes) },
            "wrong same-key size" => valid with { ReviewedPublisherPin = new(target.Sha256, target.LocalFile.SizeBytes + 1) },
            "alias basename" => valid with { ManagedFileName = valid.ManagedFileName!.ToUpperInvariant() },
            "absolute file" => valid with { ManagedFileName = target.LocalFile.FilePath },
            _ => throw new InvalidOperationException()
        };
        Assert.False(ModelDiscoverPolicy.IsVerifiedSpeedFor(target, new DiscoverSpeedRead("measured", changed), now.AddSeconds(-1), now));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("no-ready-runtime", true)]
    [InlineData("does-not-fit", true)]
    [InlineData("not-installed", false)]
    [InlineData("external-source", false)]
    [InlineData("no-managed-provenance", false)]
    [InlineData("split", false)]
    [InlineData("uncensored", false)]
    [InlineData("suspicious-licence", false)]
    [InlineData("ignored", false)]
    [InlineData("ambiguous-metadata", false)]
    [InlineData("ambiguous-file", false)]
    [InlineData("changed-file", false)]
    [InlineData("changed-pin", false)]
    public void Discover_can_check_the_exact_managed_file_without_starting_or_measuring_a_model(string scenario, bool eligible)
    {
        var (entry, model, candidate) = SpeedFixture();
        DateTime now = model.LastWriteTimeUtc.AddHours(1);
        model.LastBenchmarkTokensPerSecond = null;
        model.Provenance!.LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared;
        model.Provenance.PublisherDeclaredLicense = candidate.DeclaredLicense = "apache-2.0";
        model.Provenance.MetadataObservedUtc = candidate.LastSeenUtc = now;
        candidate.PublicUngatedVerified = true;
        switch (scenario)
        {
            case "no-ready-runtime": entry = entry with { BackendStatus = "missing" }; break;
            case "does-not-fit": entry = entry with { Fit = DiscoverFit.TooBig }; break;
            case "not-installed": entry = entry with { Installed = false }; break;
            case "external-source": entry = entry with { SourceKind = "user_managed" }; break;
            case "no-managed-provenance": model.Provenance = null; break;
            case "split": model.SplitSet = new(); break;
            case "uncensored": entry = entry with { Task = DiscoverTask.Uncensored }; break;
            case "suspicious-licence": candidate.DeclaredLicense = "custom"; break;
            case "ignored": candidate.IgnoredUtc = now; break;
            case "changed-file": model.LastWriteTimeUtc = now; break;
            case "changed-pin": candidate.DeclaredSha256 = new('d', 64); break;
        }
        var review = ModelDiscoverPolicy.BindDiscoverInstalledFileCheck(entry,
            scenario == "ambiguous-file" ? [model, model] : [model],
            scenario == "ambiguous-metadata" ? [candidate, candidate] : [candidate], now);
        Assert.Equal(eligible, review is not null);
        if (review is not null)
        {
            Assert.Equal(entry.LocalFile, review.File.LocalFile);
            Assert.Equal(candidate.DeclaredSha256, review.File.Sha256);
        }
        if (scenario is "no-ready-runtime" or "does-not-fit")
            Assert.Null(ModelDiscoverPolicy.BindVerifiedSpeed(entry, [model], [candidate]));
    }

    private static (DiscoverEntry Entry, ManagedModelInfo Model, ModelDiscoveryCandidate Candidate) SpeedFixture()
    {
        string sha = new('c', 64), revision = new('a', 40);
        const string repo = "fixture/model", path = "group/model.gguf", name = "model.gguf";
        string url = $"https://huggingface.co/{repo}/resolve/{revision}/{path}";
        DateTime writeUtc = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var local = new DiscoverLocalFile(name, "models/model.gguf", 4 * GiB, writeUtc);
        return (E("local:model") with { RepoId = repo, Installed = true, SourceKind = "installed", LocalFile = local },
            new ManagedModelInfo
            {
                FileName = name, FilePath = local.FilePath, SizeBytes = local.SizeBytes, LastWriteTimeUtc = writeUtc,
                Provenance = new ModelDownloadProvenance
                {
                    RepoId = repo, Revision = revision, RepoFilePath = path, PinnedSourceUrl = url,
                    IntegrityStatus = "verified", ExpectedSha256 = sha, ComputedSha256 = sha,
                    SizeBytes = local.SizeBytes, FileLastWriteUtc = writeUtc
                }
            },
            new ModelDiscoveryCandidate
            {
                Key = new string('b', 64), RepoId = repo, Revision = revision, RepoFilePath = path,
                PinnedUrl = url, DeclaredSizeBytes = local.SizeBytes, DeclaredSha256 = sha
            });
    }

    [Theory]
    [InlineData(52.5, 48, "HigherCandidateMeasuredThroughput", "candidate recorded the higher speed", "Il candidato")]
    [InlineData(48, 52.5, "HigherReferenceMeasuredThroughput", "reference recorded the higher speed", "Il riferimento")]
    [InlineData(48, 48, "EqualMeasuredThroughput", "Equal measured speed", "Stessa velocità misurata")]
    public void Verified_pair_speed_has_both_measurement_dates_and_localized_read_only_order(double candidate,
        double reference, string order, string expectedEnglish, string expectedItalian)
    {
        DateTimeOffset now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var pair = new CandidateDecodeSpeedComparison(order, candidate, reference,
            now.AddHours(-2), now.AddHours(-1), now.AddMinutes(-11));

        string english = Assert.IsType<string>(ModelDiscoverPolicy.VerifiedPairSpeedText(pair, now, false));
        Assert.Contains(expectedEnglish, english, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("10:00", english);
        Assert.Contains("11:00", english);
        Assert.Contains("UTC", english);
        Assert.Contains("verified together", english);
        Assert.Contains("policy outcome", english);

        string italian = Assert.IsType<string>(ModelDiscoverPolicy.VerifiedPairSpeedText(pair, now, true));
        Assert.Contains(expectedItalian, italian);
        Assert.Contains("10:00", italian);
        Assert.Contains("11:00", italian);
        Assert.Contains("token/s", italian);
        Assert.Contains("verificate insieme", italian);
        Assert.Contains("esito della valutazione", italian);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("other capability", false)]
    [InlineData("missing capability", false)]
    [InlineData("other reason", false)]
    [InlineData("other interpretation", false)]
    [InlineData("different pin", false)]
    [InlineData("different disposition", false)]
    [InlineData("unexpected recovery", false)]
    [InlineData("action authority", false)]
    public void A_positive_pair_requires_one_consistent_reviewed_policy_result(string variant, bool expected)
    {
        const string capability = "general_chat";
        var request = new CandidateUtilityComparisonRequest(new string('f', 64), "reviewed.gguf")
        {
            ReviewedPublisherSha256 = new string('a', 64), ReviewedPublisherSizeBytes = 1024
        };
        var exact = new CandidateUtilityComparisonResponse("CandidateMeetsReferenceMargin",
            "candidate_meets_reference_margin", capability, true, false, false, false,
            "configured_policy_margin_met_requires_human_review")
        {
            ReviewedPublisherPin = CandidateUtilityReviewedPublisherPin.FromRequest(request)
        };
        Assert.NotNull(exact.ReviewedPublisherPin);
        var received = variant switch
        {
            "other capability" => exact with { Capability = "coding" },
            "missing capability" => exact with { Capability = null },
            "other reason" => exact with { ReasonCode = "quality_insufficient_runs" },
            "other interpretation" => exact with { Interpretation = "no_candidate_recommendation" },
            "different pin" => exact with { ReviewedPublisherPin = new(new string('b', 64), 1024) },
            "different disposition" => exact with { Disposition = "NoWinner" },
            "unexpected recovery" => exact with { EvidenceRecovery = new("challenger", "fresh_quality_runs") },
            "action authority" => exact with { RoutingChanged = true },
            _ => exact
        };
        Assert.Equal(expected, ModelDiscoverPolicy.IsPositivePairEvidence(received, request, capability));
    }

    [Fact]
    public void Verified_pair_speed_is_not_shown_without_complete_consistent_evidence()
    {
        DateTimeOffset now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var pair = new CandidateDecodeSpeedComparison("HigherCandidateMeasuredThroughput", 50, 49,
            now.AddMinutes(-2), now.AddMinutes(-1), now);
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(null, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { Order = "HigherReferenceMeasuredThroughput" }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { Order = "unknown" }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { CandidateRecordedUtc = now.AddTicks(1) }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { ReferenceRecordedUtc = default }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { VerifiedUtc = default }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { VerifiedUtc = now.AddTicks(1) }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { VerifiedUtc = now.AddMinutes(-3) }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { CandidateTokensPerSecond = double.NaN }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { ReferenceTokensPerSecond = double.PositiveInfinity }, now, false));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairSpeedText(pair with { ReferenceTokensPerSecond = 0 }, now, false));
    }

    [Theory]
    [InlineData("first_token", false, "time-to-first-token")]
    [InlineData("completion", true, "completare la risposta")]
    [InlineData("both", false, "both margins")]
    [InlineData(null, false, null)]
    [InlineData("not_a_wire_value", false, null)]
    public void PairedLatencyExplanationIsLocalizedAndRequiresAnExactCurrentMarginFailure(
        string? failure, bool italian, string? fragment)
    {
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        const string reason = "candidate_does_not_meet_reference_margin";
        var pair = new CandidateDecodeSpeedComparison("HigherCandidateMeasuredThroughput", 43, 20,
            now.AddMinutes(-2), now.AddMinutes(-1), now) { UnmetLatencyMargin = failure };
        string? text = ModelDiscoverPolicy.VerifiedPairLatencyExplanation(reason, pair, now, italian);
        if (fragment is null) Assert.Null(text);
        else Assert.Contains(fragment, text);
        Assert.Null(ModelDiscoverPolicy.VerifiedPairLatencyExplanation("candidate_quality_below_incumbent", pair, now, italian));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairLatencyExplanation(reason, null, now, italian));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairLatencyExplanation(reason,
            pair with { VerifiedUtc = now.AddTicks(1) }, now, italian));
        Assert.Null(ModelDiscoverPolicy.VerifiedPairLatencyExplanation(reason,
            pair with { Order = "HigherReferenceMeasuredThroughput" }, now, italian));
    }

    [Fact]
    public void Desktop_comparison_wire_shape_reads_optional_decode_pair_without_changing_authority()
    {
        const string noPair = """
            {"disposition":"NoWinner","reasonCode":"candidate_does_not_meet_reference_margin","requiresHumanReview":true,
             "isRecommendation":false,"promotionPerformed":false,"routingChanged":false,"interpretation":"no_candidate_recommendation"}
            """;
        const string withPair = """
            {"disposition":"NoWinner","reasonCode":"candidate_does_not_meet_reference_margin","requiresHumanReview":true,
             "isRecommendation":false,"promotionPerformed":false,"routingChanged":false,"interpretation":"no_candidate_recommendation",
             "decodeSpeed":{"order":"HigherCandidateMeasuredThroughput","candidateTokensPerSecond":50,"referenceTokensPerSecond":49,
             "candidateRecordedUtc":"2026-12-08T10:00:00Z","referenceRecordedUtc":"2026-12-08T11:00:00Z",
             "verifiedUtc":"2026-12-08T11:59:00Z"}}
            """;
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var old = Assert.IsType<CandidateUtilityComparisonResponse>(
            System.Text.Json.JsonSerializer.Deserialize<CandidateUtilityComparisonResponse>(noPair, options));
        var current = Assert.IsType<CandidateUtilityComparisonResponse>(
            System.Text.Json.JsonSerializer.Deserialize<CandidateUtilityComparisonResponse>(withPair, options));
        Assert.Null(old.DecodeSpeed);
        Assert.Equal(old, current with { DecodeSpeed = null });
        Assert.NotNull(ModelDiscoverPolicy.VerifiedPairSpeedText(current.DecodeSpeed,
            new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero), false));
    }

    [Fact]
    public void Rank_orders_by_fit_then_curated_then_size_then_title()
    {
        var ranked = ModelDiscoverPolicy.Rank(new[]
        {
            E("toobig", fit: DiscoverFit.TooBig, size: 80 * GiB),
            E("offload", fit: DiscoverFit.NeedsOffload),
            E("fast-small", fit: DiscoverFit.RunsFast, size: 2 * GiB),
            E("fast-big", fit: DiscoverFit.RunsFast, size: 8 * GiB),
            E("fast-online", fit: DiscoverFit.RunsFast, size: 8 * GiB, curated: false),
        }).Select(e => e.Id).ToArray();
        Assert.Equal(new[] { "fast-big", "fast-small", "fast-online", "offload", "toobig" }, ranked);
    }

    [Fact]
    public void Group_follows_task_order_skips_empty_groups_and_dedups_repo_quant()
    {
        var groups = ModelDiscoverPolicy.Group(new[]
        {
            E("img", DiscoverTask.Image), E("chat1"), E("code", DiscoverTask.Coding),
            E("dup-online", curated: false, repo: "org/chat1", quant: "Q4_K_M"),
        });
        Assert.Equal(new[] { DiscoverTask.Chat, DiscoverTask.Coding, DiscoverTask.Image }, groups.Select(g => g.Task).ToArray());
        Assert.Single(groups[0].Entries);
        Assert.True(groups[0].Entries[0].Curated);
        Assert.Single(ModelDiscoverPolicy.Group(new[] { E("a"), E("b", DiscoverTask.Video) }, DiscoverTask.Video));
    }

    [Theory]
    [InlineData("audio:audio.transcribe:engine:parakeet-stt", "TranscriptionFiles", "Parakeet")]
    [InlineData("audio:audio.speak:engine:kokoro-tts", "VoicePreview", "Kokoro")]
    public void Fixed_local_speech_cards_expose_distinct_read_only_settings_destinations(string id, string route, string model)
    {
        DiscoverEntry entry = E(id, DiscoverTask.Audio) with { Online = false, Installed = false };
        Assert.Equal(route, ModelDiscoverPolicy.SpeechRouteFor(entry).ToString());
        Assert.Contains(model, ModelDiscoverPolicy.SpeechSettingsActionLabel(entry, italian: false));
        Assert.Contains(model, ModelDiscoverPolicy.SpeechSettingsActionLabel(entry, italian: true));
        Assert.Equal(ModelDiscoverPolicy.CardAction.ConfigureSpeech,
            ModelDiscoverPolicy.DescribeCard(entry, null, false, null, false).Primary);

        Assert.Equal("None", ModelDiscoverPolicy.SpeechRouteFor(entry with { Online = true }).ToString());
        Assert.Equal("None", ModelDiscoverPolicy.SpeechRouteFor(entry with { Task = DiscoverTask.More }).ToString());
        Assert.Equal("None", ModelDiscoverPolicy.SpeechRouteFor(entry with { Id = id + "-alternate" }).ToString());
    }

    [Fact]
    public void Group_keeps_distinct_repo_less_audio_entries_but_dedups_real_repo_quant_duplicates()
    {
        static DiscoverEntry Audio(string id, string repo = "", string quant = "") =>
            new(id, id, "audio " + id, repo, DiscoverTask.Audio, true, 0, quant, string.Empty, 0,
                DiscoverFit.Unknown, null, false, true, false);

        var entries = new[]
        {
            Audio("audio:audio.music:engine:ace-step-1.5-turbo"),
            Audio("audio:audio.speak:engine:kokoro-tts"),
            Audio("audio:audio.transcribe:engine:parakeet-stt"),
            Audio("repo-a", "org/shared", "Q4_K_M"),
            Audio("repo-b", "org/shared", "Q4_K_M")
        };

        var audio = Assert.Single(ModelDiscoverPolicy.Group(entries, DiscoverTask.Audio));

        Assert.Equal(4, audio.Entries.Count);
        Assert.Contains(audio.Entries, e => e.Id == "audio:audio.music:engine:ace-step-1.5-turbo");
        Assert.Contains(audio.Entries, e => e.Id == "audio:audio.speak:engine:kokoro-tts");
        Assert.Contains(audio.Entries, e => e.Id == "audio:audio.transcribe:engine:parakeet-stt");
        Assert.Single(audio.Entries.Where(e => e.RepoId == "org/shared" && e.Quant == "Q4_K_M"));
    }

    [Fact]
    public void Search_matches_every_word_in_title_repo_quant_or_params()
    {
        var items = new[] { E("qwen3-coder", DiscoverTask.Coding), E("llama", quant: "Q8_0") };
        Assert.Single(ModelDiscoverPolicy.Search(items, "qwen coder"));
        Assert.Single(ModelDiscoverPolicy.Search(items, "q8_0"));
        Assert.Equal(2, ModelDiscoverPolicy.Search(items, "  ").Count);
        Assert.Empty(ModelDiscoverPolicy.Search(items, "zzz"));
    }

    private static readonly DateTime HeroNow = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static (FirstModelAdvice Advice, DiscoverEntry Entry) HeroFixture()
    {
        DiscoverEntry listed = E("rec:disc:one", curated: false, online: true) with
        { SourceKind = "discovered", LicenseStatus = "permissive" };
        FirstModelAdvice advice = new()
        {
            RecommendedId = "disc:one", DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = HeroNow.AddHours(-2),
            Candidates = new()
            {
                new()
                {
                    Rank = 100, Suitability = "FitsOnGpu", LicenseStatus = "permissive", DiskStatus = "ok",
                    Model = new()
                    {
                        Id = "disc:one", HuggingFaceRepoId = listed.RepoId, EstimatedSizeBytes = listed.SizeBytes,
                        SourceKind = "discovered", RequiredBackend = "text", SizeBasis = "exact_hf_listing",
                        PublicUngatedVerified = true, ProviderObservedUtc = HeroNow.AddHours(-2),
                        CapabilityIds = new() { ModelCapabilityIds.GeneralChat }, ChosenQuant = "Q4_K_M",
                        QuantVariants = new() { new() { Label = "Q4_K_M", TotalBytes = listed.SizeBytes } },
                        ProviderRevision = new string('a', 40),
                        ProviderFiles = new() { new() { Path = "fixture-Q4_K_M.gguf", SizeBytes = listed.SizeBytes, Sha256 = new string('b', 64) } }
                    }
                }
            }
        };
        return (advice, listed);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("installable")]
    public void Hero_follows_the_exact_fresh_core_choice_not_a_curated_or_larger_alternative(string backend)
    {
        var (advice, listed) = HeroFixture();
        advice.Candidates[0].BackendAvailability = backend;
        Assert.Same(listed, ModelDiscoverPolicy.RecommendForThisPc(advice,
            new[] { E("seed", size: 12 * GiB), E("other-online", curated: false, online: true, size: 8 * GiB), listed },
            true, HeroNow));
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("internet-unconfirmed")]
    [InlineData("cached")]
    [InlineData("stale")]
    [InlineData("old-date")]
    [InlineData("future-date")]
    [InlineData("missing-date")]
    [InlineData("no-timezone")]
    [InlineData("old-provider-date")]
    [InlineData("future-provider-date")]
    [InlineData("missing-provider-date")]
    [InlineData("provider-date-no-timezone")]
    [InlineData("no-choice")]
    [InlineData("wrong-case-id")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-entry")]
    [InlineData("wrong-entry-size")]
    [InlineData("wrong-entry-repo")]
    [InlineData("wrong-content-lane")]
    [InlineData("wrong-capability")]
    [InlineData("too-large")]
    [InlineData("unavailable")]
    [InlineData("runtime-update")]
    [InlineData("quota-exceeded")]
    [InlineData("gated")]
    [InlineData("no-positive-provider-proof")]
    [InlineData("non-permissive")]
    [InlineData("curated")]
    [InlineData("unlisted-size")]
    [InlineData("wrong-quant")]
    [InlineData("duplicate-quant-size")]
    public void Hero_refuses_ineligible_choice_without_substituting_a_seed(string issue)
    {
        var (advice, listed) = HeroFixture();
        FirstModelCandidate candidate = advice.Candidates[0];
        switch (issue)
        {
            case "offline": advice.OfflineMode = true; break;
            case "cached": advice.CatalogFreshness = "cached"; break;
            case "stale": advice.CatalogFreshness = "stale"; break;
            case "old-date": advice.DiscoveryLastSuccessUtc = HeroNow.AddHours(-24).AddTicks(-1); break;
            case "future-date": advice.DiscoveryLastSuccessUtc = HeroNow.AddTicks(1); break;
            case "missing-date": advice.DiscoveryLastSuccessUtc = null; break;
            case "no-timezone": advice.DiscoveryLastSuccessUtc = DateTime.SpecifyKind(HeroNow, DateTimeKind.Unspecified); break;
            case "old-provider-date": candidate.Model.ProviderObservedUtc = HeroNow.AddHours(-24).AddTicks(-1); break;
            case "future-provider-date": candidate.Model.ProviderObservedUtc = HeroNow.AddTicks(1); break;
            case "missing-provider-date": candidate.Model.ProviderObservedUtc = null; break;
            case "provider-date-no-timezone": candidate.Model.ProviderObservedUtc = DateTime.SpecifyKind(HeroNow, DateTimeKind.Unspecified); break;
            case "no-choice": advice.RecommendedId = null; break;
            case "wrong-case-id": advice.RecommendedId = "DISC:one"; break;
            case "duplicate-id": advice.Candidates.Add(candidate); break;
            case "wrong-entry-size": listed = listed with { SizeBytes = listed.SizeBytes + 1 }; break;
            case "wrong-entry-repo": listed = listed with { RepoId = "org/changed" }; break;
            case "wrong-content-lane": candidate.Model.ContentProfileId = ModelContentProfileIds.Uncensored; break;
            case "wrong-capability": candidate.Model.CapabilityIds = new() { ModelCapabilityIds.Reasoning }; break;
            case "too-large": candidate.Suitability = "TooLarge"; break;
            case "unavailable": candidate.BackendAvailability = "unavailable"; break;
            case "runtime-update": candidate.RuntimeRequirementState = "NeedsRuntimeUpdate"; break;
            case "quota-exceeded": candidate.DiskStatus = "quota_exceeded"; break;
            case "gated": candidate.Model.IsGated = true; break;
            case "no-positive-provider-proof": candidate.Model.PublicUngatedVerified = false; break;
            case "non-permissive": candidate.LicenseStatus = "review_required"; break;
            case "curated": candidate.Model.SourceKind = "curated"; break;
            case "unlisted-size": candidate.Model.SizeBasis = "parameter_estimate"; break;
            case "wrong-quant": candidate.Model.ChosenQuant = "Q8_0"; break;
            case "duplicate-quant-size": candidate.Model.QuantVariants.Add(candidate.Model.QuantVariants[0]); break;
        }
        var entries = new List<DiscoverEntry> { E("seed", size: 10 * GiB), listed };
        if (issue == "duplicate-entry") entries.Add(listed);
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(advice, entries, issue != "internet-unconfirmed", HeroNow));
    }

    [Theory]
    [InlineData("legacy-setup")]
    [InlineData("absent-revision")]
    [InlineData("mutable-revision")]
    [InlineData("missing-files")]
    [InlineData("partial-size")]
    [InlineData("unknown-hash")]
    [InlineData("duplicate-part")]
    public void Hero_does_not_offer_a_download_review_that_cannot_verify_the_publisher_set(string issue)
    {
        var (advice, listed) = HeroFixture();
        RecommendedModel model = advice.Candidates[0].Model;
        switch (issue)
        {
            case "legacy-setup": advice.DiscoveryFirst = false; break;
            case "absent-revision": model.ProviderRevision = null; break;
            case "mutable-revision": model.ProviderRevision = "main"; break;
            case "missing-files": model.ProviderFiles.Clear(); break;
            case "partial-size": model.ProviderFiles[0].SizeBytes--; break;
            case "unknown-hash": model.ProviderFiles[0].Sha256 = string.Empty; break;
            case "duplicate-part":
                model.ProviderFiles[0].SizeBytes /= 2;
                model.ProviderFiles.Add(model.ProviderFiles[0]);
                break;
        }

        Assert.False(ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(advice, advice, model, new DateTimeOffset(HeroNow)));
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(advice, [listed], internetConfirmedOn: true, HeroNow));
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(listed, null, true, null, false).Primary);
    }

    [Fact]
    public void Discover_review_banner_uses_the_same_recommendation_on_render_and_post_admission()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.Discover.cs"));
        Assert.Contains("ModelDiscoverPolicy.RecommendForThisPc(_firstAdvice, _discoverEntries,", view);
        Assert.Contains("DateTime.UtcNow, _storageBudget);", view);
        Assert.Contains("DiscoverEntry? pick = DiscoverHeroPick();", view);
        int scope = view.IndexOf("private void RenderDiscoverHero()", StringComparison.Ordinal);
        int confirmed = view.IndexOf("SetDiscoverInternetObservation(confirmedOn);", scope, StringComparison.Ordinal);
        int guard = view.IndexOf("if (confirmedOn != true || !ReferenceEquals(pick, DiscoverHeroPick()))",
            confirmed, StringComparison.Ordinal);
        int dispatch = view.IndexOf("await DiscoverDownloadAsync(pick, go);", guard, StringComparison.Ordinal);
        Assert.True(scope >= 0 && confirmed > scope && guard > confirmed && dispatch > guard);
        Assert.Contains("return;", view[guard..dispatch]);
    }

    [Theory]
    [InlineData(DiscoverFit.Unknown, "ready", "permissive")]
    [InlineData(DiscoverFit.TooBig, "ready", "permissive")]
    [InlineData(DiscoverFit.FitsGpu, "unavailable", "permissive")]
    [InlineData(DiscoverFit.FitsGpu, "needs_runtime_update", "permissive")]
    [InlineData(DiscoverFit.FitsGpu, "store_requires_locate", "permissive")]
    [InlineData(DiscoverFit.FitsGpu, "missing-metadata", "permissive")]
    [InlineData(DiscoverFit.FitsGpu, "ready", "gated")]
    [InlineData(DiscoverFit.FitsGpu, "ready", "review_required")]
    [InlineData(DiscoverFit.FitsGpu, "ready", "undeclared")]
    public void Hero_refuses_a_current_card_that_no_longer_supports_the_core_recommendation(
        DiscoverFit fit, string backend, string licence)
    {
        var (advice, listed) = HeroFixture();
        listed = listed with { Fit = fit, BackendStatus = backend, LicenseStatus = licence };
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { listed, E("other-fits") }, true, HeroNow));
    }

    [Theory]
    [InlineData(DiscoverFit.CpuOnly, "ready")]
    [InlineData(DiscoverFit.NeedsOffload, "installable")]
    [InlineData(DiscoverFit.FitsGpu, "ready")]
    public void Hero_allows_compatible_fit_estimates_without_requiring_equal_capacity_labels(
        DiscoverFit fit, string backend)
    {
        var (advice, listed) = HeroFixture();
        listed = listed with { Fit = fit, BackendStatus = backend };
        Assert.Same(listed, ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { listed }, true, HeroNow));
    }

    [Theory]
    [InlineData(0, DiscoverFit.TooBig, false)]
    [InlineData(-30, DiscoverFit.TooBig, false)]
    [InlineData(-31, DiscoverFit.TooBig, true)]
    [InlineData(1, DiscoverFit.TooBig, true)]
    [InlineData(0, DiscoverFit.Unknown, true)]
    [InlineData(0, DiscoverFit.CpuOnly, true)]
    [InlineData(0, DiscoverFit.FitsGpu, true)]
    public void Hero_withholds_the_highlight_only_for_a_current_known_dedicated_budget_shortfall(
        int observationOffsetSeconds, DiscoverFit checkedFit, bool visible)
    {
        var (advice, listed) = HeroFixture();
        listed = listed with
        {
            ObservedDedicatedFit = new DiscoverObservedDedicatedFit(
                checkedFit, checkedFit == DiscoverFit.FitsGpu ? 8 * GiB : 0,
                HeroNow.AddSeconds(observationOffsetSeconds))
        };

        DiscoverEntry? recommendation = ModelDiscoverPolicy.RecommendForThisPc(advice, [listed], true, HeroNow);
        if (visible) Assert.Same(listed, recommendation);
        else Assert.Null(recommendation);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(listed, null, true, null, false).Primary);
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void Hero_respects_the_real_estimator_for_a_bound_discrete_card_under_pressure(string vendor, uint vendorId)
    {
        var (advice, listed) = HeroFixture();
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            RamTotalBytes = 32 * GiB, RamAvailableBytes = GiB,
            GpuAdapters = [new() { Index = 0, Name = "Discrete GPU", VendorId = vendorId, DedicatedVideoMemoryBytes = 16 * GiB }],
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = true, AdapterName = "Discrete GPU",
                InventorySource = "dxgi", Backend = "text-vulkan", Vendor = vendor,
                DedicatedVideoMemoryBytes = 16 * GiB, DedicatedHeadroom = new(0, HeroNow)
            }
        };
        Assert.Equal(DiscoverFit.RunsFast, ModelDiscoverPolicy.FitFromEstimate(
            ModelHardwareFitEstimator.Estimate(listed.SizeBytes, hardware)));
        var observed = ModelDiscoverPolicy.ObserveDedicatedTextFit(listed.SizeBytes, hardware, HeroNow);
        Assert.NotNull(observed);
        Assert.Equal(DiscoverFit.TooBig, observed.Fit);
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(
            advice, [listed with { ObservedDedicatedFit = observed }], true, HeroNow));
    }

    [Theory]
    [InlineData(3, 10, false)]
    [InlineData(10, 3, false)]
    [InlineData(4, 4, true)]
    [InlineData(null, 10, true)]
    [InlineData(10, null, true)]
    public void Hero_does_not_offer_download_review_when_current_storage_cannot_fit(
        int? freeGiB, int? quotaGiB, bool canReview)
    {
        var (advice, listed) = HeroFixture();
        var storage = new AiStorageBudgetStatus
        {
            DestinationFreeBytes = freeGiB * GiB,
            QuotaHeadroomBytes = quotaGiB * GiB
        };

        DiscoverEntry? shown = ModelDiscoverPolicy.RecommendForThisPc(advice, [listed], true, HeroNow, storage);

        if (canReview) Assert.Same(listed, shown);
        else Assert.Null(shown);
    }

    [Fact]
    public void Unconfirmed_hardware_fit_remains_available_to_explicit_manual_review()
    {
        var (advice, listed) = HeroFixture();
        listed = listed with { Fit = DiscoverFit.Unknown };
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { listed }, true, HeroNow));
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(listed, null, true, null, false).Primary);
    }

    [Fact]
    public void Offline_installed_choice_requires_current_bound_inventory_and_no_download()
    {
        var (advice, _) = HeroFixture();
        FirstModelCandidate candidate = advice.Candidates[0];
        var installed = E("local:one", installed: true) with
        {
            SourceKind = "installed",
            LocalFile = new("chat.gguf", "model/chat.gguf", 4 * GiB, HeroNow)
        };
        advice.RecommendedId = candidate.Model.Id = installed.Id;
        advice.OfflineMode = candidate.IsInstalled = true;
        candidate.Model.SourceKind = "installed";
        candidate.Model.HuggingFaceRepoId = installed.RepoId;

        Assert.Same(installed, ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { installed }, false, HeroNow));
        var noCurrentFit = installed with { Fit = DiscoverFit.Unknown, BackendStatus = "unavailable" };
        Assert.Same(noCurrentFit, ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { noCurrentFit }, false, HeroNow));
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(advice, new[] { installed with { LocalFile = null } }, false, HeroNow));
        Assert.Null(ModelDiscoverPolicy.RecommendForThisPc(null, new[] { installed, E("seed") }, false, HeroNow));
    }

    [Theory]
    [InlineData(DiscoverFit.TooBig, DiscoverFit.RunsFast, false)]
    [InlineData(DiscoverFit.Unknown, DiscoverFit.NeedsOffload, false)]
    [InlineData(DiscoverFit.FitsGpu, DiscoverFit.RunsFast, true)]
    [InlineData(DiscoverFit.Unknown, DiscoverFit.TooBig, true)]
    public void Online_browse_uses_a_runnable_complete_variant_before_a_preferred_nonfitting_one(
        DiscoverFit preferredFit, DiscoverFit alternateFit, bool prefersQ4)
    {
        var q4 = new ModelQuantChoice { Complete = true, Quantization = "Q4_K_M", SizeBytes = 10 * GiB };
        var q3 = new ModelQuantChoice { Complete = true, Quantization = "Q3_K_M", SizeBytes = 6 * GiB };
        var incomplete = new ModelQuantChoice { IsSplit = true, PartCount = 2, SizeBytes = GiB };
        var unsized = new ModelQuantChoice { Complete = true };
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint([q3, incomplete, unsized, q4],
            size => size == q4.SizeBytes ? preferredFit : size == q3.SizeBytes ? alternateFit
                : throw new InvalidOperationException("Only complete choices with a listed size can be estimated."));
        Assert.Same(prefersQ4 ? q4 : q3, choice);
        Assert.Equal(prefersQ4 ? preferredFit : alternateFit, fit);
    }

    [Theory]
    [InlineData(0, "Q3_K_M", 6)]
    [InlineData(4, "Q4_K_M", 8)]
    public void Online_browse_does_not_estimate_a_partial_sum_from_the_real_split_planner(
        long secondPartGiB, string expectedQuant, long expectedGiB)
    {
        var choices = PaRuX.Server.ModelDownloadPlanner.BuildQuantChoices(
        [
            new("weights-Q4_K_M-00001-of-00002.gguf", 4 * GiB, null),
            new("weights-Q4_K_M-00002-of-00002.gguf", secondPartGiB * GiB, null),
            new("weights-Q3_K_M.gguf", 6 * GiB, null)
        ]);
        Assert.True(Assert.Single(choices, choice => choice.IsSplit).Complete);

        var estimates = new List<long>();
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint(choices, size =>
        {
            estimates.Add(size);
            return DiscoverFit.RunsFast;
        });

        Assert.Equal(expectedQuant, choice!.Quantization);
        Assert.Equal(expectedGiB * GiB, Assert.Single(estimates));
        Assert.Equal(DiscoverFit.RunsFast, fit);
    }

    [Theory]
    [InlineData("missing-sizes")]
    [InlineData("missing-member")]
    [InlineData("larger-than-total")]
    [InlineData("smaller-than-total")]
    [InlineData("negative")]
    [InlineData("overflow")]
    [InlineData("split-disagrees-with-part-count")]
    public void Online_browse_cannot_estimate_an_unaccounted_split_footprint(string shape)
    {
        var split = new ModelQuantChoice
        {
            IsSplit = true,
            Complete = true,
            PartCount = 2,
            FilePaths = ["weights-00001-of-00002.gguf", "weights-00002-of-00002.gguf"],
            PartSizeBytes = [4 * GiB, 4 * GiB],
            SizeBytes = 8 * GiB
        };
        switch (shape)
        {
            case "missing-sizes": split.PartSizeBytes.Clear(); break;
            case "missing-member": split.FilePaths.RemoveAt(1); break;
            case "larger-than-total": split.PartSizeBytes[1]++; break;
            case "smaller-than-total": split.PartSizeBytes[1]--; break;
            case "negative": split.PartSizeBytes[1] = -1; break;
            case "overflow": split.PartSizeBytes[1] = long.MaxValue; break;
            case "split-disagrees-with-part-count": split.IsSplit = false; break;
        }

        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint([split],
            _ => throw new InvalidOperationException("No fit estimate should be requested."));
        Assert.Null(choice);
        Assert.Equal(DiscoverFit.Unknown, fit);
    }

    [Fact]
    public void Online_browse_applies_the_shared_estimator_to_each_listed_footprint()
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuDetected = true, VramTotalMib = 16384, RamTotalBytes = 32 * GiB, GpuInventoryAvailable = true,
            GpuAdapters = [new() { Index = 0, Name = "Synthetic GPU", DedicatedVideoMemoryBytes = 16 * GiB }]
        };
        var q4 = new ModelQuantChoice { Complete = true, Quantization = "Q4_K_M", SizeBytes = 200 * GiB };
        var alternate = new ModelQuantChoice { Complete = true, Quantization = "Q3_K_M", SizeBytes = 2 * GiB };
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint([q4, alternate], size =>
            ModelDiscoverPolicy.FitFromEstimate(ModelHardwareFitEstimator.Estimate(size, hardware)));
        Assert.Same(alternate, choice);
        Assert.Equal(DiscoverFit.RunsFast, fit);
    }

    [Fact]
    public void Online_browse_does_not_invent_a_variant_without_complete_size_evidence()
    {
        var (choice, fit) = ModelDiscoverPolicy.ChooseSearchFootprint(
            [new() { Complete = true }, new() { SizeBytes = GiB }],
            _ => throw new InvalidOperationException("No fit estimate should be requested."));
        Assert.Null(choice);
        Assert.Equal(DiscoverFit.Unknown, fit);
    }

    [Fact]
    public void Online_browse_card_uses_the_same_footprint_for_its_size_fit_and_review_hint()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("foreach (ModelSearchResult result in", StringComparison.Ordinal);
        int end = view.IndexOf("return entries;", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string search = view[begin..end];
        // A disputed selected-Vulkan capacity withholds the fit; otherwise the shared estimator decides.
        Assert.Contains("ModelDiscoverPolicy.ChooseSearchFootprint(\n                    result.QuantChoices, size => capacityUnconfirmed ? DiscoverFit.Unknown : DiscoverFitFor(size))", search);
        Assert.Contains("long size = choice?.SizeBytes ?? 0;", search);
        Assert.Contains("QuantHint = choice?.Quantization", search);
        Assert.Contains("0, fit, null, false, false, true,", search);
        Assert.DoesNotContain("Download", search.Replace("result.Downloads", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Online_browse_breaks_equal_footprint_ties_by_exact_publisher_set()
    {
        var a = new ModelQuantChoice { Complete = true, SizeBytes = GiB, Directory = "a", SetName = "weight.gguf" };
        var b = new ModelQuantChoice { Complete = true, SizeBytes = GiB, Directory = "b", SetName = "weight.gguf" };
        Assert.Same(a, ModelDiscoverPolicy.ChooseSearchFootprint([b, a], _ => DiscoverFit.CpuOnly).Choice);
        Assert.Same(a, ModelDiscoverPolicy.ChooseSearchFootprint([a, b], _ => DiscoverFit.CpuOnly).Choice);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Discovered_text_weights_remain_browsable_but_are_not_vision_tier_suggestions(bool italian)
    {
        DiscoverEntry discovered = E("discovered-text", task: DiscoverTask.Vision, fit: DiscoverFit.RunsFast, curated: false)
            with { SourceKind = "discovered", HasVisionProjector = false };
        DiscoverEntry paired = E("existing-pair", task: DiscoverTask.Vision, fit: DiscoverFit.RunsFast, installed: true)
            with { SourceKind = "installed", HasVisionProjector = true };
        DiscoverEntry text = discovered with { Task = DiscoverTask.Chat };
        Assert.Same(paired, Assert.Single(ModelDiscoverPolicy.RecommendTiers([discovered, paired], DiscoverTask.Vision, italian)).Entry);
        Assert.Empty(ModelDiscoverPolicy.RecommendTiers([discovered], DiscoverTask.Vision, italian));
        Assert.Same(text, Assert.Single(ModelDiscoverPolicy.RecommendTiers([text], DiscoverTask.Chat, italian)).Entry);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(discovered, null, online: true, disk: null, italian).Primary);
    }

    [Theory]
    [InlineData(false, "startup is not verified", "speed is not verified", "headroom is not measured", "not a quality assessment", "Hardware estimate")]
    [InlineData(true, "avvio non è verificato", "velocità non verificata", "margine di memoria non è misurato", "non è una valutazione di qualità", "Stima hardware")]
    public void Tier_browse_distinguishes_size_estimates_from_measurement_and_readiness(bool italian,
        string installedText, string speedText, string memoryText, string qualityText, string estimateText)
    {
        DiscoverEntry small = E("small", fit: DiscoverFit.RunsFast, size: 2 * GiB, curated: false);
        DiscoverEntry large = E("large", fit: DiscoverFit.RunsFast, size: 8 * GiB, curated: false)
            with { SpeedMeasured = true, SpeedTokensPerSecond = 9999 };
        IReadOnlyList<DiscoverTierPick> picks = ModelDiscoverPolicy.RecommendTiers(new[]
        {
            E("local", installed: true, fit: DiscoverFit.NeedsOffload),
            small,
            E("medium", fit: DiscoverFit.RunsFast, size: 4 * GiB, curated: false),
            large,
            E("ignored-other-task", task: DiscoverTask.Vision, size: GiB)
        }, DiscoverTask.Chat, italian);

        Assert.Collection(picks,
            pick => { Assert.Equal("installed", pick.Tier); Assert.Contains(installedText, pick.Reason); },
            pick => { Assert.Same(small, pick.Entry); Assert.Contains(speedText, pick.Reason); },
            pick => { Assert.Equal("balanced", pick.Tier); Assert.Contains(memoryText, pick.Reason); },
            pick => { Assert.Same(large, pick.Entry); Assert.Contains(qualityText, pick.Reason); });
        Assert.All(picks, pick => Assert.Contains(estimateText, pick.Tradeoff));
        Assert.DoesNotContain(picks, pick => pick.Reason.Contains("9999", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ready", "Runtime compatibility is not verified", "Compatibilità del runtime non verificata")]
    [InlineData("missing-metadata", "Runtime compatibility is not verified", "Compatibilità del runtime non verificata")]
    [InlineData("installable", "Runtime setup may be needed", "Runtime da configurare")]
    [InlineData("unavailable", "Runtime reported unavailable", "Runtime segnalato non disponibile")]
    [InlineData("needs_runtime_update", "runtime update", "aggiornamento del runtime")]
    [InlineData("needs_user_action", "Runtime setup needs attention", "richiede un intervento")]
    [InlineData("store_requires_locate", "Locate the runtime", "Individua il runtime")]
    public void Tier_readiness_preserves_runtime_caveats_without_changing_browse_actions(string backend,
        string english, string italian)
    {
        DiscoverEntry entry = E("manual", online: true) with { BackendStatus = backend };
        Assert.Contains(english, ModelDiscoverPolicy.TierReadinessNote(entry, false));
        Assert.Contains(italian, ModelDiscoverPolicy.TierReadinessNote(entry, true));
        Assert.Equal(backend == "store_requires_locate"
                ? ModelDiscoverPolicy.CardAction.None : ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(entry, null, true, null, false).Primary);
    }

    [Fact]
    public void Disk_check_covers_ok_tight_short_quota_and_unknown()
    {
        Assert.Equal(DiskVerdict.Ok, ModelDiscoverPolicy.CheckDisk(4 * GiB, 0, 100 * GiB, null).Verdict);
        Assert.Equal(DiskVerdict.Tight, ModelDiscoverPolicy.CheckDisk(4 * GiB, 0, 5 * GiB, null).Verdict);
        DiscoverDiskCheck short1 = ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, 6 * GiB, null);
        Assert.Equal(DiskVerdict.NotEnoughSpace, short1.Verdict);
        Assert.Equal(4 * GiB, short1.ShortfallBytes);
        Assert.False(short1.CanStart);
        DiscoverDiskCheck quota = ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, 500 * GiB, 3 * GiB);
        Assert.Equal(DiskVerdict.QuotaExceeded, quota.Verdict);
        Assert.Equal(7 * GiB, quota.ShortfallBytes);
        Assert.Equal(DiskVerdict.Unknown, ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, null, null).Verdict);
        Assert.True(ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, null, null).CanStart);
        Assert.Equal(DiskVerdict.Unknown, ModelDiscoverPolicy.CheckDisk(0, 0, 1, 1).Verdict);
    }

    [Fact]
    public void Resume_only_needs_the_remaining_bytes()
    {
        Assert.Equal(DiskVerdict.NotEnoughSpace, ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, 2 * GiB, null).Verdict);
        DiscoverDiskCheck resumed = ModelDiscoverPolicy.CheckDisk(10 * GiB, 9 * GiB, 20 * GiB, null);
        Assert.Equal(DiskVerdict.Ok, resumed.Verdict);
        Assert.Equal(1 * GiB, resumed.RequiredBytes);
    }

    private static ModelDownloadStatus Job(string status, string file = "Qwen3-4B-Q4_K_M.gguf", long done = 1000, long total = 4000,
        string? failure = null, DateTime? updated = null) =>
        new() { Id = Guid.NewGuid().ToString("N"), Status = status, FileName = file, BytesDownloaded = done, TotalBytes = total,
            FailureClass = failure, UpdatedUtc = updated ?? DateTime.UtcNow };

    [Fact]
    public void Card_states_are_honest_and_carry_a_plain_fix()
    {
        DiscoverEntry entry = E("m");
        ModelDiscoverPolicy.CardState dl = ModelDiscoverPolicy.DescribeCard(entry, Job("downloading", done: 1000, total: 4000), true, null, false);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Pause, dl.Primary);
        Assert.Contains("25%", dl.Headline);

        ModelDiscoverPolicy.CardState paused = ModelDiscoverPolicy.DescribeCard(entry, Job("paused"), true, null, false);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Resume, paused.Primary);
        ModelDownloadStatus revoked = Job("paused");
        revoked.RequiresGgufPlanReview = true;
        ModelDiscoverPolicy.CardState retired = ModelDiscoverPolicy.DescribeCard(entry, revoked, true, null, false);
        Assert.Equal(ModelDiscoverPolicy.CardAction.None, retired.Primary);
        Assert.Contains("complete GGUF download plan", retired.Fix);

        ModelDiscoverPolicy.CardState failedDisk = ModelDiscoverPolicy.DescribeCard(entry, Job("failed", failure: "disk"), true, null, false);
        Assert.True(failedDisk.IsProblem);
        Assert.Contains("Free up space", failedDisk.Fix);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(entry, Job("failed", failure: "permanent"), true, null, false).Primary);

        Assert.Equal(ModelDiscoverPolicy.CardAction.Use,
            ModelDiscoverPolicy.DescribeCard(entry with { Installed = true }, null, true, null, false).Primary);
        ModelDiscoverPolicy.CardState offline = ModelDiscoverPolicy.DescribeCard(entry with { Online = true }, null, false, null, false);
        Assert.Equal(ModelDiscoverPolicy.CardAction.GoOnline, offline.Primary);
        Assert.Contains("Internet", offline.Fix);
        Assert.Equal(ModelDiscoverPolicy.CardAction.None,
            ModelDiscoverPolicy.DescribeCard(entry with { Fit = DiscoverFit.TooBig }, null, true, null, false).Primary);
        var noDisk = ModelDiscoverPolicy.CheckDisk(10 * GiB, 0, 1 * GiB, null);
        Assert.Equal(ModelDiscoverPolicy.CardAction.None, ModelDiscoverPolicy.DescribeCard(entry, null, true, noDisk, false).Primary);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download, ModelDiscoverPolicy.DescribeCard(entry, null, true, null, false).Primary);
    }

    [Theory]
    [InlineData(DiscoverTask.Chat, DiscoverFit.RunsFast, false, "Capacity estimate (not a live check): ")]
    [InlineData(DiscoverTask.Coding, DiscoverFit.FitsGpu, true, "Stima di capacità (non in tempo reale): ")]
    [InlineData(DiscoverTask.Reasoning, DiscoverFit.TooBig, false, "Capacity estimate (not a live check): ")]
    [InlineData(DiscoverTask.Vision, DiscoverFit.CpuOnly, true, "Stima di capacità (non in tempo reale): ")]
    [InlineData(DiscoverTask.Chat, DiscoverFit.Unknown, false, "")]
    [InlineData(DiscoverTask.Uncensored, DiscoverFit.RunsFast, false, "")]
    [InlineData(DiscoverTask.Image, DiscoverFit.FitsGpu, true, "")]
    public void Browse_labels_distinguish_standard_capacity_from_current_status(
        DiscoverTask task, DiscoverFit fit, bool italian, string prefix)
    {
        var now = new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc);
        DiscoverEntry card = E("model") with { Fit = fit, Task = task };
        string baseLabel = ModelDiscoverPolicy.FitLabel(fit, italian);
        Assert.Equal(prefix + baseLabel, ModelDiscoverPolicy.BrowseFitLabel(card, italian, now));

        var observed = card with { ObservedDedicatedFit = new DiscoverObservedDedicatedFit(DiscoverFit.FitsGpu, 0, now) };
        string fresh = ModelDiscoverPolicy.BrowseFitLabel(observed, italian, now.AddSeconds(1));
        Assert.Contains("0 GiB", fresh);
        Assert.Contains("UTC", fresh);
        Assert.DoesNotContain("not a live check", fresh);
        Assert.DoesNotContain("non in tempo reale", fresh);
        Assert.Equal(ModelDiscoverPolicy.ExpiredDedicatedFitLabel(italian),
            ModelDiscoverPolicy.BrowseFitLabel(observed, italian, now.AddSeconds(31)));
        Assert.Equal(ModelDiscoverPolicy.DescribeCard(card, null, true, null, italian).Primary,
            ModelDiscoverPolicy.DescribeCard(observed, null, true, null, italian).Primary);
    }

    [Fact]
    public void Every_fit_and_task_has_english_and_italian_words()
    {
        foreach (DiscoverFit fit in Enum.GetValues<DiscoverFit>())
        {
            Assert.NotEqual(ModelDiscoverPolicy.FitLabel(fit, false), ModelDiscoverPolicy.FitLabel(fit, true));
            Assert.NotEmpty(ModelDiscoverPolicy.FitGlyph(fit));
        }
        foreach (DiscoverTask task in Enum.GetValues<DiscoverTask>())
            Assert.NotEqual(ModelDiscoverPolicy.TaskTitle(task, false), ModelDiscoverPolicy.TaskTitle(task, true));
        foreach (string cls in new[] { "disk", "auth", "transient", "permanent", "" })
            Assert.NotEqual(ModelDiscoverPolicy.FailureFix(cls, false), ModelDiscoverPolicy.FailureFix(cls, true));
    }

    [Fact]
    public void Facts_line_skips_unknown_parts() =>
        Assert.Equal("7B · Q4_K_M · 4.0 GB · 32K context", ModelDiscoverPolicy.Facts(E("m"), false));
}
