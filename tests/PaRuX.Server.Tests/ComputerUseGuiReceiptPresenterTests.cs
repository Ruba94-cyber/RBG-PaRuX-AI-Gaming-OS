using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseGuiReceiptPresenterTests
{
    private static string Receipt(
        string outcome = "ready_for_independent_verifier",
        bool ready = true, bool guiTest = true)
    {
        return JsonSerializer.Serialize(new
        {
            response = "synthetic SECRET text / private/path",
            guiRunReceipt = new
            {
                schemaVersion = 1,
                outcome,
                assurance = "executor-reported-not-independently-attested",
                guiTestRequired = guiTest,
                finalControlReadbackVerified = guiTest,
                actionsAttempted = 5,
                actionsDelivered = 3,
                uiAssertionsPassed = 2,
                uiAssertionsFailed = 1,
                finalReadbackChecks = 2,
                finalReadbackFailures = 1,
                finalDistinctControlsVerified = guiTest ? 2 : 0,
                finalDistinctWindowsVerified = guiTest ? 1 : 0,
                readyForIndependentVerifier = ready,
                selector = "synthetic SECRET selector"
            }
        });
    }

    [Fact]
    public void Ready_receipt_is_shown_as_handoff_not_as_pass_and_never_leaks_model_text()
    {
        string? line = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt());
        Assert.NotNull(line);
        Assert.Contains("independent goal verification required", line);
        Assert.Contains("UIA 2 passed, 1 failed", line);
        Assert.Contains("distinct controls 2", line);
        Assert.Contains("delivered actions 3/5", line);
        Assert.DoesNotContain("SECRET", line, StringComparison.Ordinal);
        Assert.DoesNotContain("selector", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Only_authoritative_completed_verifier_status_can_be_shown_as_a_reported_pass()
    {
        string? pending = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), "verifying", null);
        Assert.NotNull(pending);
        Assert.Contains("independent goal verification required", pending);

        string? passed = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), "completed", "pass", boundRunSignatureVerified: true);
        Assert.NotNull(passed);
        Assert.Contains("goal verifier reports PASS", passed);

        string? failed = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), "failed", "fail");
        Assert.NotNull(failed);
        Assert.Contains("goal verification did not pass", failed);

        string? unverified = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), "completed", "unverified");
        Assert.NotNull(unverified);
        Assert.DoesNotContain("reports PASS", unverified);
    }

    [Fact]
    public void Reported_pass_is_not_attributed_to_a_receipt_without_current_signed_run_provenance()
    {
        string? line = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), "completed", "pass");
        Assert.NotNull(line);
        Assert.Contains("independent goal verification required", line);
        Assert.DoesNotContain("reports PASS", line);
    }

    [Theory]
    [InlineData("unchecked")]
    [InlineData("wrong-dispatch-signature")]
    [InlineData("malformed-action-set")]
    [InlineData("short-action-set")]
    [InlineData("legacy-null")]
    [InlineData("legacy-absent")]
    public void An_authentic_run_summary_cannot_attribute_pass_to_unverified_supplied_dispatches(string scenario)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        string taskId = Guid.NewGuid().ToString("N");
        Guid runId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested", GoalReported = true,
            ReadyForIndependentVerifier = true, ActionsAttempted = 2, ActionsDelivered = 1,
            ActionDeliveryOrdinalMask = 1, StepsTaken = 2
        };
        var run = Assert.IsType<ComputerUseReceiptAttestation>(ComputerUseRunAttestation.Sign(signer, taskId, runId, now, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(ComputerUseRunAttestation.SignActions(signer, taskId, run, receipt));
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var envelope = JsonSerializer.SerializeToNode(new
        {
            guiRunReceipt = receipt, guiRunAttestation = run, guiActionAttestations = actions
        }, wire)!.AsObject();
        switch (scenario)
        {
            case "wrong-dispatch-signature":
                envelope["guiActionAttestations"]![1]!["signature"] = actions[0].Signature;
                break;
            case "malformed-action-set":
                envelope["guiActionAttestations"] = new JsonObject();
                break;
            case "short-action-set":
                envelope["guiActionAttestations"]!.AsArray().RemoveAt(1);
                break;
            case "legacy-null":
                envelope["guiActionAttestations"] = null;
                break;
            case "legacy-absent":
                envelope.Remove("guiActionAttestations");
                break;
        }

        string bytes = envelope.ToJsonString(wire);
        var task = new AgentTaskDto
        {
            Id = taskId, Goal = "Read fixture", CreatedUtc = now.UtcDateTime, UpdatedUtc = now.UtcDateTime,
            Role = "computer-use", Status = AgentTaskStatus.Completed, VerificationStatus = "pass",
            ComputerUseRunId = runId, ResultJson = bytes
        };
        bool signedSummary = ComputerUseRunAttestation.Verify(trusted, taskId, bytes, now, out _, runId);
        Assert.True(signedSummary); // each malformed action case still carries an authentic aggregate summary
        bool legacy = scenario is "legacy-null" or "legacy-absent";
        string pending = Assert.IsType<string>(ComputerUseGuiReceiptPresenter.BuildTaskLine(task, signedSummary));
        Assert.Equal(legacy, pending.Contains("goal verifier reports PASS", StringComparison.Ordinal));

        var dispatches = ComputerUseRunAttestation.VerifyActionDispatches(trusted, taskId, bytes, now, runId);
        if (scenario == "unchecked")
        {
            Assert.NotNull(dispatches);
            Assert.Contains("goal verifier reports PASS",
                ComputerUseGuiReceiptPresenter.BuildTaskLine(task, signedSummary, dispatches));
            Assert.DoesNotContain("reports PASS", ComputerUseGuiReceiptPresenter.BuildTaskLine(
                task, signedSummary, new ComputerUseRunAttestation.VerifiedActionDispatches(2, 2)));
        }
        else
        {
            Assert.Null(dispatches);
            Assert.Equal(legacy, ComputerUseGuiReceiptPresenter.BuildTaskLine(task, signedSummary, dispatches)!
                .Contains("goal verifier reports PASS", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(AgentTaskStatus.Queued)]
    [InlineData(AgentTaskStatus.Waiting)]
    [InlineData(AgentTaskStatus.Running)]
    public void Live_task_does_not_display_a_preceding_receipt(string status)
    {
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(), status, null));
    }

    [Fact]
    public void Task_view_withholds_a_receipt_when_the_task_state_is_missing() =>
        Task_view_withholds_a_receipt_when_the_task_state_is_not_canonical(null);

    [Theory]
    [InlineData("")]
    [InlineData("Queued")]
    [InlineData("RUNNING")]
    [InlineData("completed ")]
    [InlineData("Completed")]
    [InlineData("unknown")]
    public void Task_view_withholds_a_receipt_when_the_task_state_is_not_canonical(string? status)
    {
        var task = new AgentTaskDto
        {
            Id = "fixture", Goal = "Read fixture", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            Role = "computer-use", Status = status!, ResultJson = Receipt(), VerificationStatus = "pass"
        };
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildTaskLine(task, boundRunSignatureVerified: true));
        Assert.NotNull(ComputerUseGuiReceiptPresenter.BuildLine(task.Role, task.ResultJson)); // Local receipt.
    }

    [Theory]
    [InlineData("pass", true)]
    [InlineData("PASS", false)]
    [InlineData("Pass", false)]
    [InlineData("pass ", false)]
    [InlineData(null, false)]
    public void Task_view_reports_only_the_canonical_verifier_outcome(string? verdict, bool reportedPass)
    {
        var task = new AgentTaskDto
        {
            Id = "fixture", Goal = "Read fixture", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            Role = "computer-use", Status = AgentTaskStatus.Completed, ResultJson = Receipt(), VerificationStatus = verdict
        };
        string? text = ComputerUseGuiReceiptPresenter.BuildTaskLine(task, boundRunSignatureVerified: true);
        Assert.NotNull(text);
        Assert.Equal(reportedPass, text.Contains("goal verifier reports PASS", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unverified", "GUI result unverified")]
    [InlineData("incomplete", "GUI task incomplete")]
    [InlineData("cancelled", "GUI task cancelled")]
    [InlineData("not_started", "GUI task not started")]
    public void Honest_nonpassing_outcomes_have_distinct_readable_labels(
        string status, string expected)
    {
        string? line = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(status, false));
        Assert.NotNull(line);
        Assert.Contains(expected, line);
        Assert.DoesNotContain("independent goal verification required", line);
    }

    [Fact]
    public void Ordinary_computer_use_is_not_misrepresented_as_a_gui_test()
    {
        string? line = ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(guiTest: false));
        Assert.NotNull(line);
        Assert.Contains("Computer Use reported completion", line);
        Assert.DoesNotContain("GUI evidence captured", line);
        Assert.DoesNotContain("distinct controls", line);
    }

    [Theory]
    [InlineData(AgentTaskStatus.Completed, "pass", true, true, true, "Computer Use evidence recorded; goal verifier reports PASS")]
    [InlineData(AgentTaskStatus.Completed, "pass", false, true, false, "goal verification required")]
    [InlineData(AgentTaskStatus.Completed, "pass", true, false, false, "Computer Use did not complete")]
    [InlineData(AgentTaskStatus.Completed, "unverified", true, true, false, "goal verification required")]
    [InlineData(AgentTaskStatus.Verifying, "pass", true, true, false, "goal verification required")]
    [InlineData(AgentTaskStatus.Failed, "pass", true, true, false, "Computer Use task failed; goal completion was not verified")]
    [InlineData(AgentTaskStatus.Failed, "fail", false, true, false, "Computer Use task failed; goal completion was not verified")]
    public void Ordinary_history_only_attributes_a_reported_verdict_to_current_signed_ready_completion(
        string status, string verdict, bool signatureVerified, bool ready, bool reportedPass, string expected)
    {
        string json = JsonSerializer.Serialize(new
        {
            response = "Private fixture text",
            guiRunReceipt = new ComputerUseGuiRunReceipt
            {
                SchemaVersion = 1,
                Outcome = ready ? "ready_for_independent_verifier" : "incomplete",
                ReasonCode = ready ? "handoff_only" : "goal_not_reported",
                Assurance = "executor-reported-not-independently-attested",
                ActionsAttempted = 1,
                ActionsDelivered = 1,
                ActionDeliveryOrdinalMask = 1,
                StepsTaken = 1,
                GoalReported = ready,
                ReadyForIndependentVerifier = ready
            }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string? line = ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json, status, verdict, signatureVerified);
        Assert.NotNull(line);
        Assert.Contains(expected, line);
        Assert.Equal(reportedPass, line.Contains("reports PASS", StringComparison.Ordinal));
        Assert.DoesNotContain("Private fixture", line);
        Assert.DoesNotContain("GUI evidence recorded", line);
        Assert.DoesNotContain("effects verified", line);
    }

    [Theory]
    [InlineData("coding")]
    [InlineData("planner")]
    [InlineData("browser")]
    [InlineData("")]
    public void Other_worker_roles_do_not_read_computer_use_receipts(string role)
    {
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(role, Receipt()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"guiRunReceipt":{"outcome":"ready_for_independent_verifier"}}""")]
    public void Missing_or_malformed_receipts_are_ignored(string input)
    {
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", input));
    }

    [Theory]
    [InlineData("duplicate-root")]
    [InlineData("duplicate-counter")]
    [InlineData("invalid-encoding")]
    public void Invalid_schema_evidence_never_reaches_task_history(string change)
    {
        string original = Receipt();
        string invalid = change switch
        {
            "duplicate-root" => original.Replace("\"guiRunReceipt\":", "\"guiRunReceipt\":{},\"guiRunReceipt\":"),
            "duplicate-counter" => original.Replace("\"actionsDelivered\":3", "\"actionsDelivered\":4,\"actionsDelivered\":3"),
            _ => original.Replace("\"ready_for_independent_verifier\"", "\"\\uD800\"")
        };
        Assert.NotEqual(original, invalid);
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", invalid, "completed", "pass"));
    }

    [Theory]
    [InlineData("GuiRunReceipt", false)]
    [InlineData("GuiRunAttestation", false)]
    [InlineData("GUIActionAttestations", false)]
    [InlineData("ActionsDelivered", true)]
    [InlineData("FinalDistinctControlsVerified", true)]
    [InlineData("ActionDeliveryOrdinalMask", true)]
    [InlineData("READYFORINDEPENDENTVERIFIER", true)]
    public void Known_case_aliases_block_both_the_history_line_and_ordinal_reconciliation(string alias, bool insideSummary)
    {
        JsonObject envelope = WithDispatchShape();
        JsonObject summary = envelope["guiRunReceipt"]!.AsObject();
        (insideSummary ? summary : envelope)[alias] = "conflicting fixture value";
        var set = new ComputerUseRunAttestation.VerifiedActionDispatches(5, 21);

        string json = envelope.ToJsonString();
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json, AgentTaskStatus.Completed,
            "pass", boundRunSignatureVerified: true, verifiedDispatches: set));
        Assert.False(ComputerUseGuiReceiptPresenter.MatchesDispatchSummary(json, set));
    }

    [Fact]
    public void An_alias_for_the_optional_action_set_is_not_absent_historical_evidence()
    {
        JsonObject envelope = WithDispatchShape();
        envelope["GuiActionAttestations"] = envelope["guiActionAttestations"]!.DeepClone();
        envelope.Remove("guiActionAttestations");
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", envelope.ToJsonString(),
            AgentTaskStatus.Completed, "pass", boundRunSignatureVerified: true));
    }

    [Fact]
    public void Unrelated_extensions_remain_readable_without_contributing_fields_or_output_text()
    {
        JsonObject envelope = WithDispatchShape();
        envelope["UnknownExtension"] = new JsonObject { ["GuiActionAttestations"] = "private fixture" };
        envelope["guiRunReceipt"]!.AsObject()["UnknownExtension"] = new JsonObject { ["ActionsDelivered"] = 100 };
        var set = new ComputerUseRunAttestation.VerifiedActionDispatches(5, 21);
        string json = envelope.ToJsonString();
        string line = Assert.IsType<string>(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json, AgentTaskStatus.Completed,
            "pass", boundRunSignatureVerified: true, verifiedDispatches: set));
        Assert.Contains("delivered actions 3/5", line);
        Assert.DoesNotContain("private fixture", line);
        Assert.True(ComputerUseGuiReceiptPresenter.MatchesDispatchSummary(json, set));
    }

    private static JsonObject WithDispatchShape()
    {
        var envelope = JsonNode.Parse(Receipt())!.AsObject();
        JsonObject summary = envelope["guiRunReceipt"]!.AsObject();
        summary["stepsTaken"] = 5;
        summary["actionDeliveryOrdinalMask"] = 21;
        envelope["guiActionAttestations"] = new JsonArray(new JsonObject(), new JsonObject(),
            new JsonObject(), new JsonObject(), new JsonObject());
        return envelope;
    }

    [Fact]
    public void Contradictory_ready_flag_is_not_displayed()
    {
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt(ready: false)));
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt("unverified", ready: true)));
    }

    [Fact]
    public void Untrusted_long_strings_and_forged_versions_are_refused()
    {
        string original = Receipt();
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original.Replace("\"schemaVersion\":1", "\"schemaVersion\":2")));
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original.Replace("\"actionsDelivered\":3", "\"actionsDelivered\":999")));
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", new string('x', 32769)));
    }

    [Fact]
    public void A_gui_ready_claim_without_fresh_final_control_readback_is_hidden()
    {
        string original = Receipt();
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original.Replace(
                "\"finalControlReadbackVerified\":true",
                "\"finalControlReadbackVerified\":false")));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(AgentTaskStatus.Verifying, null)]
    [InlineData(AgentTaskStatus.Completed, "pass")]
    public void Gui_ready_receipt_with_no_successful_final_readback_is_hidden(
        string? taskStatus, string? verificationStatus)
    {
        string original = Receipt();
        string contradictory = original.Replace(
            "\"finalReadbackFailures\":1", "\"finalReadbackFailures\":2");
        Assert.NotEqual(original, contradictory);

        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", contradictory, taskStatus, verificationStatus));
        Assert.NotNull(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original, taskStatus, verificationStatus));
    }

    [Theory]
    [InlineData("uiAssertionsPassed", 2)]
    [InlineData("finalReadbackChecks", 2)]
    public void Gui_ready_receipt_cannot_show_more_observations_than_action_attempts(string field, int existing)
    {
        string original = Receipt();
        string changed = original.Replace($"\"{field}\":{existing}", $"\"{field}\":6", StringComparison.Ordinal);
        Assert.NotEqual(original, changed);
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", changed, AgentTaskStatus.Completed, "pass"));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Gui_ready_history_accounts_for_successful_and_failed_assertions_together(int failed, bool visible)
    {
        string json = Receipt().Replace("\"uiAssertionsFailed\":1", $"\"uiAssertionsFailed\":{failed}");
        Assert.Equal(visible, ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json) is not null);
    }

    [Fact]
    public void An_unverified_receipt_can_explain_all_final_readbacks_failed()
    {
        string receipt = Receipt(outcome: "unverified", ready: false)
            .Replace("\"finalReadbackFailures\":1", "\"finalReadbackFailures\":2")
            .Replace("\"finalControlReadbackVerified\":true", "\"finalControlReadbackVerified\":false")
            .Replace("\"finalDistinctControlsVerified\":2", "\"finalDistinctControlsVerified\":0")
            .Replace("\"finalDistinctWindowsVerified\":1", "\"finalDistinctWindowsVerified\":0");

        string? line = ComputerUseGuiReceiptPresenter.BuildLine("computer-use", receipt);
        Assert.NotNull(line);
        Assert.Contains("GUI result unverified", line);
        Assert.Contains("final checks 2 (2 failed)", line);
    }

    [Theory]
    [InlineData(0, 0, true, 0, 0, false)]
    [InlineData(2, 2, true, 0, 0, false)]
    [InlineData(0, 0, false, 2, 1, false)]
    [InlineData(2, 2, false, 2, 1, false)]
    [InlineData(2, 2, false, 0, 0, true)]
    [InlineData(2, 1, false, 2, 1, true)]
    public void Nonready_history_does_not_display_positive_readback_without_a_successful_check(
        int checks, int failures, bool verified, int controls, int windows, bool displayed)
    {
        var root = JsonNode.Parse(Receipt(outcome: "unverified", ready: false))!.AsObject();
        var summary = root["guiRunReceipt"]!.AsObject();
        summary["finalReadbackChecks"] = checks;
        summary["finalReadbackFailures"] = failures;
        summary["finalControlReadbackVerified"] = verified;
        summary["finalDistinctControlsVerified"] = controls;
        summary["finalDistinctWindowsVerified"] = windows;

        string? text = ComputerUseGuiReceiptPresenter.BuildLine("computer-use", root.ToJsonString());
        Assert.Equal(displayed, text is not null);
        if (displayed) Assert.Contains("GUI result unverified", text);
    }

    [Fact]
    public void Unrealistic_action_or_check_counts_are_not_rendered()
    {
        string original = Receipt();
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original.Replace("\"actionsDelivered\":3", "\"actionsDelivered\":6")));
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", original.Replace("\"finalReadbackFailures\":1", "\"finalReadbackFailures\":3")));
    }
    [Theory]
    [InlineData("\"finalDistinctControlsVerified\":2", "\"finalDistinctControlsVerified\":0")]
    [InlineData("\"finalDistinctControlsVerified\":2", "\"finalDistinctControlsVerified\":9")]
    [InlineData("\"finalDistinctControlsVerified\":2", "\"finalDistinctControlsVerified\":3")]
    public void Invalid_distinct_control_counts_are_not_displayed(string oldValue, string newValue)
    {
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine(
            "computer-use", Receipt().Replace(oldValue, newValue)));
    }
    [Fact]
    public void Final_window_count_is_rendered_but_invalid_counts_are_hidden()
    {
        string v1 = Receipt();
        Assert.Contains("distinct windows 1",
            ComputerUseGuiReceiptPresenter.BuildLine("computer-use", v1)!);
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use",
            v1.Replace("\"finalDistinctWindowsVerified\":1",
                       "\"finalDistinctWindowsVerified\":0")));
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use",
            v1.Replace("\"finalDistinctWindowsVerified\":1",
                       "\"finalDistinctWindowsVerified\":3")));
    }


}
