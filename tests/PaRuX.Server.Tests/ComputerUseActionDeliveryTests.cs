using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseActionDeliveryTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly string TaskId = Guid.Parse("a4fee8d3-d0f1-4444-ba24-f85bb85d25be").ToString("N");
    private static readonly Guid RunId = Guid.Parse("42eec96b-821b-49b6-915a-ef2038ac170a");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Delivered_ordinals_do_not_infer_the_effect_of_an_action()
    {
        ComputerUseGuiRunReceipt receipt = ThreeAttempts();
        Assert.Equal(0b101u, receipt.ActionDeliveryOrdinalMask);
        Assert.Equal(3, receipt.ActionsAttempted);
        Assert.Equal(2, receipt.ActionsDelivered);
        Assert.Equal("handoff_only", receipt.ReasonCode);
        Assert.Equal("executor-reported-not-independently-attested", receipt.Assurance);
    }

    [Fact]
    public void Ambiguous_or_out_of_range_dispatches_never_emit_an_ordinal_claim()
    {
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        trace.RecordActionDelivered();
        trace.RecordActionAttempt();
        trace.RecordActionAttempt();
        Assert.Null(Outcome(trace, 3).ActionDeliveryOrdinalMask);

        var overflow = new ComputerUseGuiRunTrace();
        for (int i = 0; i < 16; i++) overflow.RecordActionAttempt();
        Assert.Null(Outcome(overflow, 15).ActionDeliveryOrdinalMask);
        Assert.Null(new ComputerUseGuiRunTrace().Build(false, false, false, true, false, false, 0, 0)
            .ActionDeliveryOrdinalMask);
    }

    [Fact]
    public void Same_counts_do_not_allow_substituting_a_different_signed_dispatch_order()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts();
        var attestation = ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt);
        Assert.NotNull(attestation);
        string signed = JsonSerializer.Serialize(new { guiRunReceipt = receipt, guiRunAttestation = attestation }, Wire);
        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, signed, Stamp));

        JsonObject modified = JsonNode.Parse(signed)!.AsObject();
        modified["guiRunReceipt"]!["actionDeliveryOrdinalMask"] = 0b110;
        Assert.True(ComputerUseActionDeliveryPolicy.IsConsistent(0b110, 3, 2));
        Assert.False(ComputerUseRunAttestation.Verify(signer, TaskId, modified.ToJsonString(Wire), Stamp));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("\"5\"")]
    [InlineData("7")]
    [InlineData("9")]
    [InlineData("4294967296")]
    public void Invalid_optional_ordinals_are_not_displayed_or_admitted_for_goal_verification(string raw)
    {
        JsonObject result = JsonNode.Parse(VerificationJson(ThreeAttempts()))!.AsObject();
        result["guiRunReceipt"]!["actionDeliveryOrdinalMask"] = JsonNode.Parse(raw);
        string disputed = result.ToJsonString(Wire);
        Assert.False(ComputerUseResultVerifierGate.Evaluate("computer-use", "Arrange the approved window", disputed).Allowed);
        Assert.Null(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", disputed));
    }

    [Fact]
    public void Valid_and_legacy_absent_ordinals_do_not_change_verifier_authority()
    {
        string newer = VerificationJson(ThreeAttempts());
        JsonObject legacy = JsonNode.Parse(newer)!.AsObject();
        legacy["guiRunReceipt"]!.AsObject().Remove("actionDeliveryOrdinalMask");
        foreach (string json in new[] { newer, legacy.ToJsonString(Wire) })
        {
            var decision = ComputerUseResultVerifierGate.Evaluate("computer-use", "Arrange the approved window", json);
            Assert.True(decision.Allowed);
            Assert.Contains("no PASS implied", decision.Reason);
            Assert.NotNull(ComputerUseGuiReceiptPresenter.BuildLine("computer-use", json));
        }
    }

    private static ComputerUseGuiRunReceipt Outcome(ComputerUseGuiRunTrace trace, int steps)
        => trace.Build(false, false, true, false, false, false, 0, steps);

    private static ComputerUseGuiRunReceipt ThreeAttempts()
    {
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        trace.RecordActionAttempt();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        return Outcome(trace, 3);
    }

    private static string VerificationJson(ComputerUseGuiRunReceipt receipt)
        => JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt, goalReported = true, guiTestProofRequired = false,
            guiTestProofSatisfied = false, guiFinalReadbackVerified = false,
            uiAssertionsPassed = 0, stepsTaken = 3
        }, Wire);
}
