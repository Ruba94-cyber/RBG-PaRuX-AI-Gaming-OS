using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseVerifiedDispatchReviewTests
{
    private const string TaskId = "d360295e86784fb5aa634cdec81c79c2";
    private const string OtherTask = "791ef9489f0e453bbf19a1824a53de76";
    private static readonly Guid RunId = Guid.Parse("511e0808-fee0-4218-9000-85076ae49344");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, "Attempt", "dispatch recorded by the executor", "no dispatch recorded by the executor", "not OS effects or goal completion")]
    [InlineData(true, "Tentativo", "invio registrato dall'esecutore", "nessun invio registrato dall'esecutore", "non gli effetti o il raggiungimento dell'obiettivo")]
    public void The_complete_signed_set_yields_only_ordered_recorded_dispatch_labels(
        bool italian, string attempt, string recorded, string notRecorded, string caveat)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string json = Fixture(key);
        var set = Assert.IsType<ComputerUseRunAttestation.VerifiedActionDispatches>(
            ComputerUseRunAttestation.VerifyActionDispatches(key, TaskId, json, Stamp, RunId));
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(key, TaskId, json, Stamp, RunId));
        string report = ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(set, italian);
        string[] lines = report.Split(Environment.NewLine);
        Assert.Equal(4, lines.Length);
        Assert.Contains(caveat, lines[0]);
        Assert.Equal(attempt + " 1: " + recorded, lines[1]);
        Assert.Equal(attempt + " 2: " + notRecorded, lines[2]);
        Assert.Equal(attempt + " 3: " + recorded, lines[3]);
        Assert.DoesNotContain("private fixture", report);
        Assert.DoesNotContain(TaskId, report);
    }

    [Theory]
    [InlineData("wrong-task")]
    [InlineData("wrong-run")]
    [InlineData("missing")]
    [InlineData("changed-dispatch")]
    [InlineData("changed-summary")]
    [InlineData("partial")]
    public void Incomplete_or_mismatched_signatures_never_expose_partial_ordinal_rows(string scenario)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string task = TaskId;
        Guid run = RunId;
        JsonObject envelope = JsonNode.Parse(Fixture(key))!.AsObject();
        switch (scenario)
        {
            case "wrong-task": task = OtherTask; break;
            case "wrong-run": run = Guid.Parse("9410b183-fcca-418c-a062-94538e73fbb7"); break;
            case "missing": envelope.Remove("guiActionAttestations"); break;
            case "changed-dispatch": envelope["guiActionAttestations"]![1]!["dispatched"] = true; break;
            case "changed-summary": envelope["guiRunReceipt"]!["actionDeliveryOrdinalMask"] = 6; break;
            case "partial": envelope["guiActionAttestations"]!.AsArray().RemoveAt(1); break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        string json = envelope.ToJsonString();
        var result = ComputerUseRunAttestation.VerifyActionDispatches(key, task, json, Stamp, run);
        Assert.Null(result);
        Assert.Null(ComputerUseRunAttestation.VerifyActions(key, task, json, Stamp, run));
        Assert.Equal("Action signatures unverified.", ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(result, false));
    }

    [Fact]
    public void A_refresh_fences_the_explicit_action_review_before_verification_and_before_rendering()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); !File.Exists(path) && directory is not null;
            directory = directory.Parent)
            path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "SettingsView.xaml.cs");
        string source = File.ReadAllText(path);
        int start = source.IndexOf("long actionReviewRevision =", StringComparison.Ordinal);
        int invoke = source.IndexOf("await review.CheckAsync(", start, StringComparison.Ordinal);
        int render = source.IndexOf("actionEvidence.Text = checkedReview.State switch", invoke, StringComparison.Ordinal);
        Assert.True(start >= 0 && invoke > start && render > invoke);
        Assert.Contains("actionReviewRevision == Interlocked.Read(ref _agentTasksViewRevision)", source[start..invoke], StringComparison.Ordinal);
        Assert.Contains("if (!IsReviewCurrent() || !verifyActions.IsEnabled) return;", source[start..invoke], StringComparison.Ordinal);
        string resultGate = source[invoke..render];
        Assert.Contains("if (!IsReviewCurrent()) return;", resultGate, StringComparison.Ordinal);
        Assert.Contains("if (!OwnsReviewedCore() || checkedReview.State == CommandCenterDispatchReviewState.Retired)",
            resultGate, StringComparison.Ordinal);
        Assert.Contains("return;", resultGate[resultGate.IndexOf("if (!OwnsReviewedCore()", StringComparison.Ordinal)..],
            StringComparison.Ordinal);
    }

    private static string Fixture(ECDsa key)
    {
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "incomplete", ReasonCode = "no_valid_completion",
            Assurance = "executor-reported-not-independently-attested",
            ActionsAttempted = 3, ActionsDelivered = 2, ActionDeliveryOrdinalMask = 5, StepsTaken = 3
        };
        var signed = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(key, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(key, TaskId, signed, receipt));
        return JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt, guiRunAttestation = signed, guiActionAttestations = actions,
            summary = "private fixture"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
}
