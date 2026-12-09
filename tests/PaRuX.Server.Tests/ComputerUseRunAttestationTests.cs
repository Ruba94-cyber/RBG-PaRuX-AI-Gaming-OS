using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseRunAttestationTests
{
    private static readonly string TaskId = Guid.Parse("a4fee8d3-d0f1-4444-ba24-f85bb85d25be").ToString("N");
    private static readonly Guid RunId = Guid.Parse("42eec96b-821b-49b6-915a-ef2038ac170a");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ReturnedWorkerOutcomesRoundTripWithoutGoalAttestation()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa pinned = ECDsa.Create();
        pinned.ImportSubjectPublicKeyInfo(worker.ExportSubjectPublicKeyInfo(), out _);
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        foreach (ComputerUseGuiRunReceipt receipt in new[]
        {
            trace.Build(false, false, false, true, false, false, 0, 1),
            trace.Build(false, false, false, false, false, false, 0, 1),
            trace.Build(true, false, true, false, false, false, 0, 1),
            trace.Build(false, false, true, false, false, false, 0, 1)
        })
        {
            string json = Envelope(worker, receipt);
            Assert.True(ComputerUseRunAttestation.Verify(pinned, TaskId, json, Stamp));
            Assert.Contains("executor-reported-not-independently-attested", json);
            Assert.DoesNotContain("privateKey", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ReceiptCannotBeReboundToAnotherTaskRunOrClock()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = CancelledAfterDelivery();
        string json = Envelope(worker, receipt);
        Assert.False(ComputerUseRunAttestation.Verify(worker, Guid.NewGuid().ToString("N"), json, Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, json, Stamp.AddSeconds(-1)));
        JsonObject modified = JsonNode.Parse(json)!.AsObject();
        modified["guiRunAttestation"]!["runId"] = Guid.NewGuid().ToString("N");
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, modified.ToJsonString(Wire), Stamp));
    }

    [Fact]
    public void WrongKeyAndAlteredOrAmbiguousFieldsCannotVerify()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa unrelated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string json = Envelope(worker, CancelledAfterDelivery());
        Assert.False(ComputerUseRunAttestation.Verify(unrelated, TaskId, json, Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId,
            json.Replace("\"actionsDelivered\":1", "\"actionsDelivered\":0", StringComparison.Ordinal), Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId,
            json.Replace("\"actionsDelivered\":1", "\"ActionsDelivered\":0,\"actionsDelivered\":1", StringComparison.Ordinal), Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, "{\"guiRunAttestation\":null," + json[1..], Stamp));
    }

    [Fact]
    public void MissingMalformedOrSelfSuppliedKeyEvidenceRemainsUnverified()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, "{}", Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, "{", Stamp));
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, new string('x', 32_769), Stamp));
        JsonObject modified = JsonNode.Parse(Envelope(worker, CancelledAfterDelivery()))!.AsObject();
        modified["guiRunAttestation"]!["publicKey"] = Convert.ToBase64String(worker.ExportSubjectPublicKeyInfo());
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, modified.ToJsonString(Wire), Stamp));
    }

    [Fact]
    public void Undecodable_envelope_fields_never_escape_the_verifier()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string signed = Envelope(worker, CancelledAfterDelivery());
        string undecodable = signed.Replace(RunId.ToString("N"), "\\uD800", StringComparison.Ordinal);
        Assert.False(ComputerUseRunAttestation.Verify(worker, TaskId, undecodable, Stamp));
    }

    [Fact]
    public void NoSignatureForNotStartedOrFreeText()
    {
        using ECDsa worker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trace = new ComputerUseGuiRunTrace();
        Assert.Null(ComputerUseRunAttestation.Sign(worker, TaskId, RunId, Stamp,
            trace.Build(false, true, false, false, false, false, 0, 0)));
        Assert.Null(ComputerUseRunAttestation.Sign(worker, TaskId, RunId, Stamp,
            new ComputerUseGuiRunReceipt
            {
                SchemaVersion = 1, Outcome = "cancelled", ReasonCode = "unbounded reason not emitted by executor",
                Assurance = "executor-reported-not-independently-attested"
            }));
        Assert.Null(ComputerUseRunAttestation.Sign(worker, "task", RunId, Stamp, CancelledAfterDelivery()));
    }

    private static ComputerUseGuiRunReceipt CancelledAfterDelivery()
    {
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        return trace.Build(false, false, false, true, false, false, 0, 1);
    }

    private static string Envelope(ECDsa worker, ComputerUseGuiRunReceipt receipt)
    {
        var attestation = ComputerUseRunAttestation.Sign(worker, TaskId, RunId, Stamp, receipt);
        Assert.NotNull(attestation);
        return JsonSerializer.Serialize(new { guiRunReceipt = receipt, guiRunAttestation = attestation }, Wire);
    }
}
