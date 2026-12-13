using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseResultVerifierGateTests
{
    private const string GuiGoal = "Testa questa applicazione e verifica la sua interfaccia";

    private static string Fixture(bool gui = true)
    {
        int uiChecks = gui ? 1 : 0;
        int finalChecks = gui ? 1 : 0;
        return JsonSerializer.Serialize(new
        {
            response = "the model says PASS",
            goalReported = true,
            guiTestProofRequired = gui,
            guiTestProofSatisfied = gui,
            guiFinalReadbackVerified = gui,
            uiAssertionsPassed = uiChecks,
            stepsTaken = 4,
            guiRunReceipt = new
            {
                schemaVersion = 1,
                outcome = "ready_for_independent_verifier",
                reasonCode = "handoff_only",
                assurance = "executor-reported-not-independently-attested",
                guiTestRequired = gui,
                goalReported = true,
                readyForIndependentVerifier = true,
                finalControlReadbackVerified = gui,
                actionsAttempted = 4,
                actionsDelivered = 3,
                uiAssertionsPassed = uiChecks,
                uiAssertionsFailed = 0,
                finalReadbackChecks = finalChecks,
                finalReadbackFailures = 0,
                finalDistinctControlsVerified = gui ? 1 : 0,
                finalDistinctWindowsVerified = gui ? 1 : 0,
                stepsTaken = 4
            }
        });
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Gui_handoff_accounts_for_successful_and_failed_assertions_together(int failed, bool allowed)
    {
        string json = Alter(Fixture(), "uiAssertionsFailed", failed);
        Assert.Equal(allowed, ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, json).Allowed);
    }

    private static string Alter(string baseJson, string member, JsonNode? value, bool nested = true)
    {
        var json = JsonNode.Parse(baseJson)!.AsObject();
        JsonObject target = nested ? json["guiRunReceipt"]!.AsObject() : json;
        target[member] = value;
        return json.ToJsonString();
    }

    [Fact]
    public void Real_desktop_gui_test_receipt_is_only_admitted_for_independent_review()
    {
        var verdict = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, Fixture());
        Assert.True(verdict.Allowed, verdict.Reason);
        Assert.Contains("independent goal verification", verdict.Reason);
    }

    [Fact]
    public void Gui_ready_receipt_needs_at_least_one_successful_final_readback()
    {
        string failed = Alter(Fixture(), "finalReadbackFailures", 1);
        var rejected = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, failed);
        Assert.False(rejected.Allowed);
        Assert.Contains("fresh exact-control verification", rejected.Reason);

        string recovered = Alter(failed, "finalReadbackChecks", 2);
        var admitted = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, recovered);
        Assert.True(admitted.Allowed, admitted.Reason);
    }

    [Fact]
    public void Ordinary_task_without_gui_assertions_is_unaffected()
    {
        var verdict = ComputerUseResultVerifierGate.Evaluate(
            "computer-use", "Open Notepad", Fixture(gui: false));
        Assert.True(verdict.Allowed, verdict.Reason);
        Assert.False(ComputerUseGuiIntentPolicy.RequiresAssertion("Open Notepad"));
        Assert.True(ComputerUseGuiIntentPolicy.RequiresAssertion(GuiGoal));
    }

    [Fact]
    public void Model_text_cannot_forge_missing_structured_receipt()
    {
        var verdict = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal,
            """{"response":"PASS, tested UIA, everything works!"}""");
        Assert.False(verdict.Allowed);
    }

    [Fact]
    public void A_gui_task_cannot_opt_out_of_gui_proof_on_its_worker()
    {
        var verdict = ComputerUseResultVerifierGate.Evaluate(
            "computer-use", GuiGoal, Fixture(gui: false));
        Assert.False(verdict.Allowed);
        Assert.Contains("original user goal", verdict.Reason);
    }

    [Fact]
    public void A_non_gui_task_cannot_claim_gui_only_evidence()
    {
        var verdict = ComputerUseResultVerifierGate.Evaluate(
            "computer-use", "Open Notepad", Fixture(gui: true));
        Assert.False(verdict.Allowed);
    }

    [Theory]
    [InlineData("readyForIndependentVerifier", "false")]
    [InlineData("outcome", "\"passed\"")]
    [InlineData("reasonCode", "\"some-model-reason\"")]
    [InlineData("assurance", "\"signed-proof\"")]
    [InlineData("schemaVersion", "2")]
    [InlineData("uiAssertionsPassed", "0")]
    [InlineData("finalReadbackChecks", "0")]
    [InlineData("actionsDelivered", "5")]
    [InlineData("actionsAttempted", "20")]
    [InlineData("stepsTaken", "3")]
    public void Forged_inconsistent_or_too_large_receipts_are_refused(
        string field, string rawValue)
    {
        string modified = Alter(Fixture(), field, JsonNode.Parse(rawValue));
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, modified).Allowed);
    }

    [Theory]
    [InlineData("guiFinalReadbackVerified", "false")]
    [InlineData("guiTestProofRequired", "false")]
    [InlineData("guiTestProofSatisfied", "false")]
    [InlineData("uiAssertionsPassed", "0")]
    [InlineData("goalReported", "false")]
    public void Worker_root_metadata_must_agree_with_original_goal_and_receipt(
        string field, string rawValue)
    {
        string modified = Alter(Fixture(), field, JsonNode.Parse(rawValue), nested: false);
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, modified).Allowed);
    }

    [Theory]
    [InlineData(true, "goalReported")]
    [InlineData(true, "GoalReported")]
    [InlineData(false, "goalReported")]
    [InlineData(false, "GoalReported")]
    public void Duplicate_evidence_is_not_admitted_as_a_single_consistent_receipt(bool root, string name)
    {
        string json = Fixture();
        string duplicate = $"\"{name}\":false,";
        string modified = root ? "{" + duplicate + json[1..] : json.Replace(
            "\"guiRunReceipt\":{", "\"guiRunReceipt\":{" + duplicate, StringComparison.Ordinal);
        Assert.NotEqual(json, modified);
        var decision = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, modified);
        Assert.False(decision.Allowed);
        Assert.Contains("ambiguous evidence fields", decision.Reason);
    }

    [Theory]
    [InlineData("\\uD800")]
    [InlineData("\\uDC00")]
    public void Undecodable_evidence_is_refused_without_throwing(string raw)
    {
        string json = Fixture().Replace("handoff_only", raw, StringComparison.Ordinal);
        var decision = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, json);
        Assert.False(decision.Allowed);
        Assert.DoesNotContain(raw, decision.Reason);
    }

    [Fact]
    public void Missing_bad_or_unbounded_receipts_fail_before_model_is_invoked()
    {
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, null).Allowed);
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, "not-json").Allowed);
        Assert.False(ComputerUseResultVerifierGate.Evaluate(
            "computer-use", GuiGoal, new string('x', 128001)).Allowed);
    }

    [Fact]
    public void Other_roles_remain_governed_by_their_existing_independent_gates()
    {
        Assert.True(ComputerUseResultVerifierGate.Evaluate("coding", GuiGoal, "not json").Allowed);
        Assert.True(ComputerUseResultVerifierGate.Evaluate("ui-verification", GuiGoal, null).Allowed);
    }
    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("9")]
    [InlineData("-1")]
    public void Distinct_final_control_count_must_be_bounded_and_agree_with_assertions(string raw)
    {
        string modified = Alter(Fixture(), "finalDistinctControlsVerified", JsonNode.Parse(raw));
        Assert.False(ComputerUseResultVerifierGate.Evaluate(
            "computer-use", GuiGoal, modified).Allowed);
    }

    [Fact]
    public void Legacy_v1_receipt_without_additive_control_count_is_still_parseable()
    {
        var json = JsonNode.Parse(Fixture())!.AsObject();
        json["guiRunReceipt"]!.AsObject().Remove("finalDistinctControlsVerified");
        Assert.True(ComputerUseResultVerifierGate.Evaluate(
            "computer-use", GuiGoal, json.ToJsonString()).Allowed);
    }
    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("9")]
    public void Forged_final_window_count_is_rejected(string count)
    {
        string modified = Alter(Fixture(), "finalDistinctWindowsVerified", JsonNode.Parse(count));
        Assert.False(ComputerUseResultVerifierGate.Evaluate(
            "computer-use", GuiGoal, modified).Allowed);
    }


    internal static string AttestedFixture(Guid runId)
    {
        JsonObject json = JsonNode.Parse(Fixture())!.AsObject();
        json["guiRunReceipt"]!.AsObject()["actionDeliveryOrdinalMask"] = 0b1011;
        // A shape-only fixture: this is not a trusted signature.
        string shapedSignature = Convert.ToBase64String(new byte[64]);
        json["guiRunAttestation"] = new JsonObject
        {
            ["schemaVersion"] = 1, ["runId"] = runId.ToString("N"),
            ["recordedUnixSeconds"] = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            ["signature"] = shapedSignature
        };
        var actions = new JsonArray();
        for (int i = 0; i < 4; i++)
            actions.Add(new JsonObject
            {
                ["ordinal"] = i + 1, ["dispatched"] = i != 2, ["signature"] = shapedSignature
            });
        json["guiActionAttestations"] = actions;
        return json.ToJsonString();
    }

    [Fact]
    public void Additive_attestation_structure_must_bind_to_the_exact_Core_run_and_never_grants_a_PASS()
    {
        Guid current = Guid.NewGuid();
        string json = AttestedFixture(current);
        var matching = ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, json, current);
        Assert.True(matching.Allowed);
        Assert.Contains("no PASS implied", matching.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, json, Guid.NewGuid()).Allowed);
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, json).Allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Noncanonical_optional_action_field_is_not_historical_absence(bool presentNull)
    {
        Guid current = Guid.NewGuid();
        var result = JsonNode.Parse(AttestedFixture(current))!.AsObject();
        var actions = result["guiActionAttestations"]?.DeepClone();
        result.Remove("guiActionAttestations");
        Assert.True(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, result.ToJsonString(), current).Allowed);

        result["GuiActionAttestations"] = presentNull ? null : actions;
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, result.ToJsonString(), current).Allowed);
    }

    [Theory]
    [InlineData("missing-run")]
    [InlineData("future-recording")]
    [InlineData("wrong-dispatch")]
    [InlineData("wrong-ordinal")]
    [InlineData("wrong-count")]
    [InlineData("missing-mask")]
    [InlineData("bad-signature-shape")]
    [InlineData("unknown-field")]
    public void Structurally_invalid_optional_attestation_never_reaches_the_verifier(string scenario)
    {
        Guid current = Guid.NewGuid();
        var result = JsonNode.Parse(AttestedFixture(current))!.AsObject();
        var run = result["guiRunAttestation"]!.AsObject();
        var actions = result["guiActionAttestations"]!.AsArray();
        var first = actions[0]!.AsObject();
        switch (scenario)
        {
            case "missing-run": result.Remove("guiRunAttestation"); break;
            case "future-recording": run["recordedUnixSeconds"] = long.MaxValue; break;
            case "wrong-dispatch": first["dispatched"] = false; break;
            case "wrong-ordinal": first["ordinal"] = 2; break;
            case "wrong-count": actions.RemoveAt(0); break;
            case "missing-mask": result["guiRunReceipt"]!.AsObject().Remove("actionDeliveryOrdinalMask"); break;
            case "bad-signature-shape": run["signature"] = new string('!', 88); break;
            case "unknown-field": first["unknown"] = true; break;
        }
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", GuiGoal, result.ToJsonString(), current).Allowed);
    }
}
