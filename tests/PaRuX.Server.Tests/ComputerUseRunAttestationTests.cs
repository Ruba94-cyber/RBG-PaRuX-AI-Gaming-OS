using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Services;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseRunAttestationTests
{
    private static readonly string TaskId = Guid.Parse("a4fee8d3-d0f1-4444-ba24-f85bb85d25be").ToString("N");
    private static readonly Guid RunId = Guid.Parse("42eec96b-821b-49b6-915a-ef2038ac170a");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Computer_use_review_projects_only_the_exact_signed_typed_receipt(bool withActions)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = 1, ActionsDelivered = 1, ActionDeliveryOrdinalMask = 1, StepsTaken = 1
        };
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = withActions ? ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt) : null;
        string original = JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt, guiRunAttestation = run, guiActionAttestations = actions,
            goalReported = true, stepsTaken = 1, guiTestProofRequired = false, guiTestProofSatisfied = false,
            guiFinalReadbackVerified = false, uiAssertionsPassed = 0,
            response = "Example summary", evidenceMode = "task-only", authorization = "fixture",
            executionModelKey = "sample-model", notes = new { text = "sample metadata" }
        }, Wire);

        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, original, Stamp, out _, RunId));
        var review = ComputerUseResultVerifierGate.Evaluate("computer-use", "Open example app", original, RunId);
        Assert.True(review.Allowed, review.Reason);
        Assert.True(review.HasAttestation);
        Assert.Equal(withActions ? 1 : (int?)null, review.ExpectedActionAttestations);
        if (withActions)
            Assert.Equal(1, ComputerUseRunAttestation.VerifyActions(signer, TaskId, original, Stamp, RunId));
        Assert.Equal(JsonSerializer.Serialize(receipt, Wire), review.ReviewReceiptJson);
        Assert.Contains("Example summary", original);
    }

    [Fact]
    public void Both_verifier_prompts_use_the_signed_projection_only_after_binding_and_crypto()
    {
        string? source = null;
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.Server", "Orchestration", "VerifierService.cs");
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            source = File.ReadAllText(path);
            break;
        }
        Assert.NotNull(source);
        int crypto = source.IndexOf("!_verifyComputerUseAttestation(task.Id, expected, task.ResultJson,", StringComparison.Ordinal);
        int projection = source.IndexOf("signedComputerUseReview =", crypto, StringComparison.Ordinal);
        int reject = source.IndexOf("if (receiptRefusal is not null)", StringComparison.Ordinal);
        int review = source.IndexOf("string resultText = isComputerUse", StringComparison.Ordinal);
        int ordinary = source.IndexOf("RESULT:\\n{resultText}", StringComparison.Ordinal);
        int goalV2 = source.IndexOf("BuildGoalVerificationPrompt(goalSpecification, resultText)", StringComparison.Ordinal);
        Assert.True(crypto >= 0 && crypto < projection && projection < reject && reject < review
            && review < ordinary && review < goalV2);
        Assert.Contains("? signedComputerUseReview!", source);
        Assert.Contains("current.ResultJson, task.ResultJson, StringComparison.Ordinal", source);
        Assert.Contains("isComputerUse ? null : TryExtractExecutionModelKey(task.ResultJson)", source);
        Assert.Contains("it does not independently establish operating-system effects or goal completion", source);
    }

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Local_launch_receipt_attests_only_the_shell_observation(bool returnedHandle)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle);
        Assert.False(receipt.GoalReported);
        Assert.False(receipt.ReadyForIndependentVerifier);
        Assert.Equal(0, receipt.FinalReadbackChecks);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        Assert.Equal(returnedHandle, Assert.Single(actions).Dispatched);
        string signed = ActionEnvelope(receipt, run, actions);
        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, signed, Stamp, out _, RunId));
        Assert.Equal(1, ComputerUseRunAttestation.VerifyActions(signer, TaskId, signed, Stamp, RunId));
    }

    [Fact]
    public void Local_launch_reason_does_not_attest_any_gui_observation()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var invalid = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "incomplete", ReasonCode = ComputerUseGuiRunTrace.LocalLaunchDispatchReason,
            Assurance = "executor-reported-not-independently-attested",
            ActionsAttempted = 1, ActionsDelivered = 1, ActionDeliveryOrdinalMask = 1, StepsTaken = 1,
            UiAssertionsPassed = 1
        };
        Assert.Null(ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, invalid));
    }

    [Fact]
    public void Gui_ready_summary_cannot_be_signed_without_a_successful_final_readback()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt Ready(int checks) => new()
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GuiTestRequired = true, GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = 3, ActionsDelivered = 3, ActionDeliveryOrdinalMask = 7, StepsTaken = 3,
            UiAssertionsPassed = 1, FinalReadbackChecks = checks, FinalReadbackFailures = 1,
            FinalDistinctWindowsVerified = 1, FinalDistinctControlsVerified = 1,
            FinalControlReadbackVerified = true
        };

        Assert.Null(ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, Ready(1)));
        string recovered = Envelope(signer, Ready(2));
        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, recovered, Stamp, out _, RunId));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, false, false)]
    [InlineData(2, 1, 0, 0, false, false)]
    [InlineData(1, 1, 2, 0, false, false)]
    [InlineData(1, 1, 0, 2, false, false)]
    [InlineData(1, 1, 0, 1, true, false)]
    [InlineData(1, 1, 0, 0, false, true)]
    public void Ordinary_ready_summary_without_ordinals_must_still_match_its_scope_and_counters(
        int attempts, int steps, int assertions, int checks, bool readback, bool allowed)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = attempts, StepsTaken = steps, UiAssertionsPassed = assertions,
            FinalReadbackChecks = checks, FinalControlReadbackVerified = readback
        };
        bool signed = ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt) is not null;
        long seconds = Stamp.ToUnixTimeSeconds();
        string canonical = JsonSerializer.Serialize(receipt, Wire);
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(string.Concat(
            "PaRuX.ComputerUse.WorkerOutcome.v1\n", TaskId, "\n", RunId.ToString("N"), "\n",
            seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "\n", canonical));
        string fixture = JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt,
            guiRunAttestation = new ComputerUseReceiptAttestation(1, RunId.ToString("N"), seconds,
                Convert.ToBase64String(signer.SignData(payload, HashAlgorithmName.SHA256)))
        }, Wire);

        Assert.Equal(allowed, signed);
        Assert.Equal(allowed, ComputerUseRunAttestation.Verify(signer, TaskId, fixture, Stamp, out _, RunId));
        Assert.Equal(allowed, ComputerUseGuiReceiptPresenter.BuildLine("computer-use", fixture) is not null);
    }

    [Theory]
    [InlineData(4, 2, true)]
    [InlineData(2, 4, true)]
    [InlineData(2, 2, false)]
    [InlineData(0, 2, true)]
    public void Ready_gui_evidence_refuses_contradictory_attempt_counters_or_missing_proof(
        int assertions, int checks, bool readback)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var invalid = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GuiTestRequired = true, GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = 3, ActionsDelivered = 3, StepsTaken = 3,
            UiAssertionsPassed = assertions, FinalReadbackChecks = checks, FinalReadbackFailures = 1,
            FinalDistinctWindowsVerified = 1, FinalDistinctControlsVerified = 1,
            FinalControlReadbackVerified = readback
        };
        Assert.Null(ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, invalid));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Gui_handoff_signature_requires_room_for_both_assertion_outcomes(int failed, bool allowed)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GuiTestRequired = true, GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = 3, ActionsDelivered = 3, StepsTaken = 3,
            UiAssertionsPassed = 1, UiAssertionsFailed = failed, FinalReadbackChecks = 1,
            FinalDistinctWindowsVerified = 1, FinalDistinctControlsVerified = 1,
            FinalControlReadbackVerified = true
        };

        if (!allowed)
            Assert.Null(ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        else
            Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, Envelope(signer, receipt), Stamp));
    }

    [Theory]
    [InlineData(true, 1, 1, true)]
    [InlineData(true, 0, 0, false)]
    [InlineData(true, 1, 0, false)]
    [InlineData(true, 2, 1, false)]
    [InlineData(false, 0, 0, true)]
    [InlineData(false, 1, 1, false)]
    public void Signed_summary_requires_consistent_distinct_control_and_window_counts(
        bool guiTest, int controls, int windows, bool expected)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested",
            GuiTestRequired = guiTest, GoalReported = true, ReadyForIndependentVerifier = true,
            ActionsAttempted = 1, ActionsDelivered = 1, ActionDeliveryOrdinalMask = 1, StepsTaken = 1,
            UiAssertionsPassed = 1, FinalReadbackChecks = guiTest ? 1 : 0,
            FinalDistinctControlsVerified = controls, FinalDistinctWindowsVerified = windows,
            FinalControlReadbackVerified = guiTest
        };

        // Exercise both the canonical signer and a separately generated
        // synthetic envelope, so Verify is tested even when Sign refuses.
        bool signed = ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt) is not null;
        long seconds = Stamp.ToUnixTimeSeconds();
        string canonical = JsonSerializer.Serialize(receipt, Wire);
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(string.Concat(
            "PaRuX.ComputerUse.WorkerOutcome.v1\n", TaskId, "\n", RunId.ToString("N"), "\n",
            seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "\n", canonical));
        string fixture = JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt,
            guiRunAttestation = new ComputerUseReceiptAttestation(1, RunId.ToString("N"), seconds,
                Convert.ToBase64String(signer.SignData(payload, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)))
        }, Wire);
        bool verified = ComputerUseRunAttestation.Verify(signer, TaskId, fixture, Stamp, out _, RunId);
        Assert.Equal((expected, expected), (signed, verified));
    }

    [Fact]
    public void Action_signatures_cover_all_ordinals_with_distinct_dispatch_outcomes()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        Assert.Equal(new[] { (1, true), (2, false), (3, true) },
            actions.Select(a => (a.Ordinal, a.Dispatched)).ToArray());
        string json = ActionEnvelope(receipt, run, actions);

        Assert.True(ComputerUseRunAttestation.Verify(trusted, TaskId, json, Stamp, out bool hasActionSet));
        Assert.True(hasActionSet);
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(trusted, TaskId, json, Stamp));
        string legacy = Envelope(signer, receipt);
        Assert.True(ComputerUseRunAttestation.Verify(trusted, TaskId, legacy, Stamp, out bool legacyHasActionSet));
        Assert.False(legacyHasActionSet);
        Assert.Null(ComputerUseRunAttestation.VerifyActions(trusted, TaskId, legacy, Stamp));
        Assert.Null(ComputerUseRunAttestation.VerifyActions(trusted, Guid.NewGuid().ToString("N"), json, Stamp));
    }

    [Fact]
    public void Valid_receipts_from_another_logical_attempt_do_not_verify_as_current()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        string json = ActionEnvelope(receipt, run, actions);

        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, json, Stamp, out bool present, RunId));
        Assert.True(present);
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(signer, TaskId, json, Stamp, RunId));
        Guid differentRun = Guid.NewGuid();
        Assert.False(ComputerUseRunAttestation.Verify(signer, TaskId, json, Stamp, out bool staleSet, differentRun));
        Assert.False(staleSet);
        Assert.Null(ComputerUseRunAttestation.VerifyActions(signer, TaskId, json, Stamp, differentRun));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("reordered")]
    [InlineData("dispatch")]
    [InlineData("signature")]
    [InlineData("duplicate")]
    public void Invalid_action_proofs_are_not_verified_but_do_not_overwrite_the_run_receipt(string mutation)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        string json = mutation switch
        {
            "missing" => ActionEnvelope(receipt, run, actions[..2]),
            "reordered" => ActionEnvelope(receipt, run, [actions[1], actions[0], actions[2]]),
            "dispatch" => ActionEnvelope(receipt, run, [actions[0], actions[1] with { Dispatched = true }, actions[2]]),
            "signature" => ActionEnvelope(receipt, run, [actions[0], actions[1] with { Signature = actions[0].Signature }, actions[2]]),
            "duplicate" => ActionEnvelope(receipt, run, actions).Replace("\"ordinal\":1", "\"ordinal\":1,\"Ordinal\":1",
                StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, json, Stamp));
        Assert.Null(ComputerUseRunAttestation.VerifyActions(signer, TaskId, json, Stamp));
    }

    [Fact]
    public void Action_proofs_from_the_same_run_cannot_be_reused_after_a_cancelled_resign()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt ready = ThreeAttempts(cancelled: false);
        ComputerUseGuiRunReceipt cancelled = ThreeAttempts(cancelled: true);
        var firstRun = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, ready));
        var secondRun = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, cancelled));
        var oldActions = ComputerUseRunAttestation.SignActions(signer, TaskId, firstRun, ready);
        var newActions = ComputerUseRunAttestation.SignActions(signer, TaskId, secondRun, cancelled);
        string stale = ActionEnvelope(cancelled, secondRun, oldActions);

        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, stale, Stamp));
        Assert.Null(ComputerUseRunAttestation.VerifyActions(signer, TaskId, stale, Stamp));
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(signer, TaskId,
            ActionEnvelope(cancelled, secondRun, newActions), Stamp));
    }

    [Fact]
    public void Action_provenance_requires_the_exact_authenticated_run_signature_even_at_the_same_second()
    {
        using ECDsa fixture = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var first = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(fixture, TaskId, RunId, Stamp, receipt));
        var second = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(fixture, TaskId, RunId, Stamp, receipt));
        Assert.NotEqual(first.Signature, second.Signature);
        var firstActions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(fixture, TaskId, first, receipt));
        var secondActions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(fixture, TaskId, second, receipt));

        string observed = ActionEnvelope(receipt, second, firstActions);
        Assert.True(ComputerUseRunAttestation.Verify(fixture, TaskId, observed, Stamp));
        Assert.Null(ComputerUseRunAttestation.VerifyActionDispatches(fixture, TaskId, observed, Stamp, RunId));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(fixture, TaskId, RunId, observed, Stamp, 3));
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(fixture, TaskId,
            ActionEnvelope(receipt, first, firstActions), Stamp, RunId));
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(fixture, TaskId,
            ActionEnvelope(receipt, second, secondActions), Stamp, RunId));
        Assert.True(ComputerUseRunAttestation.Verify(fixture, TaskId,
            ActionEnvelope(receipt, second, null), Stamp));
    }

    [Fact]
    public void Sign_actions_only_for_a_run_already_authenticated_by_the_same_key_and_statement()
    {
        using ECDsa fixture = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa anotherFixture = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(fixture, TaskId, RunId, Stamp, receipt));

        Assert.Null(ComputerUseRunAttestation.SignActions(anotherFixture, TaskId, run, receipt));
        Assert.Null(ComputerUseRunAttestation.SignActions(fixture, Guid.NewGuid().ToString("N"), run, receipt));
        Assert.Null(ComputerUseRunAttestation.SignActions(fixture, TaskId, run, ThreeAttempts(cancelled: true)));
        Assert.Null(ComputerUseRunAttestation.SignActions(fixture, TaskId,
            run with { Signature = Convert.ToBase64String(new byte[64]) }, receipt));
        Assert.NotNull(ComputerUseRunAttestation.SignActions(fixture, TaskId, run, receipt));
    }

    [Fact]
    public void Existing_trusted_key_must_authenticate_the_run_and_any_supplied_exact_action_set()
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using ECDsa pinned = ECDsa.Create();
        pinned.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        using ECDsa unrelated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt)!;
        string runOnly = ActionEnvelope(receipt, run, null);
        string signed = ActionEnvelope(receipt, run, actions);

        Assert.True(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId, runOnly, Stamp, null));
        Assert.True(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId, signed, Stamp, 3));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId, signed, Stamp, null));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId, runOnly, Stamp, 3));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId, signed, Stamp, 2));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, Guid.NewGuid(), signed, Stamp, 3));
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(unrelated, TaskId, RunId, signed, Stamp, 3));

        var changed = JsonNode.Parse(signed)!.AsObject();
        changed["guiActionAttestations"]!.AsArray()[0]!["signature"] =
            Convert.ToBase64String(new byte[64]);
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(pinned, TaskId, RunId,
            changed.ToJsonString(Wire), Stamp, 3));
    }

    [Theory]
    [InlineData("legacy-null", true)]
    [InlineData("legacy-absent", true)]
    [InlineData("empty", false)]
    [InlineData("wrong-type", false)]
    [InlineData("wrong-length", false)]
    public void Accepted_run_only_envelope_requires_an_actually_absent_action_set(string shape, bool admitted)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        JsonObject payload = JsonNode.Parse(ActionEnvelope(receipt, run, null))!.AsObject();
        switch (shape)
        {
            case "legacy-absent": payload.Remove("guiActionAttestations"); break;
            case "empty": payload["guiActionAttestations"] = new JsonArray(); break;
            case "wrong-type": payload["guiActionAttestations"] = new JsonObject(); break;
            case "wrong-length": payload["guiActionAttestations"] = new JsonArray(new JsonObject()); break;
        }
        string json = payload.ToJsonString(Wire);
        Assert.True(ComputerUseRunAttestation.Verify(signer, TaskId, json, Stamp));
        Assert.Equal(admitted, ComputerUseRunAttestation.VerifyAcceptedEnvelope(signer, TaskId, RunId, json, Stamp, null));
        Assert.Null(ComputerUseRunAttestation.VerifyActions(signer, TaskId, json, Stamp, RunId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Misnamed_action_field_is_never_an_absent_signed_action_set(bool presentNull)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        var payload = JsonNode.Parse(ActionEnvelope(receipt, run, actions))!.AsObject();
        var observed = payload["guiActionAttestations"]?.DeepClone();
        payload.Remove("guiActionAttestations");
        Assert.True(ComputerUseRunAttestation.VerifyAcceptedEnvelope(signer, TaskId, RunId, payload.ToJsonString(Wire), Stamp, null));

        payload["GuiActionAttestations"] = presentNull ? null : observed;
        string json = payload.ToJsonString(Wire);
        Assert.False(ComputerUseRunAttestation.VerifyAcceptedEnvelope(signer, TaskId, RunId, json, Stamp, null));
        Assert.False(ComputerUseRunAttestation.Verify(signer, TaskId, json, Stamp));
    }

    [Fact]
    public void Valid_action_signatures_do_not_override_the_separate_core_completion_gate()
    {
        DateTimeOffset observed = DateTimeOffset.UtcNow.AddMinutes(-1);
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ComputerUseGuiRunReceipt receipt = ThreeAttempts(cancelled: false);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, observed, receipt));
        var actions = ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt);
        JsonObject payload = JsonNode.Parse(ActionEnvelope(receipt, run, actions))!.AsObject();
        payload["goalReported"] = true;
        payload["guiTestProofRequired"] = false;
        payload["guiTestProofSatisfied"] = false;
        payload["guiFinalReadbackVerified"] = false;
        payload["uiAssertionsPassed"] = 0;
        payload["stepsTaken"] = 3;
        const string objective = "Open Calculator.";
        Assert.True(PaRuX.Server.Orchestration.ComputerUseResultVerifierGate
            .Evaluate("computer-use", objective, payload.ToJsonString(Wire), RunId).Allowed);
        payload["goalReported"] = false;
        string contradicted = payload.ToJsonString(Wire);
        Assert.Equal(3, ComputerUseRunAttestation.VerifyActions(signer, TaskId, contradicted, observed));
        Assert.False(PaRuX.Server.Orchestration.ComputerUseResultVerifierGate
            .Evaluate("computer-use", objective, contradicted, RunId).Allowed);
    }

    private static ComputerUseGuiRunReceipt ThreeAttempts(bool cancelled)
    {
        var trace = new ComputerUseGuiRunTrace();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        trace.RecordActionAttempt();
        trace.RecordActionAttempt();
        trace.RecordActionDelivered();
        return trace.Build(false, false, true, cancelled, false, false, 0, 3);
    }

    private static string ActionEnvelope(ComputerUseGuiRunReceipt receipt, ComputerUseReceiptAttestation run,
        ComputerUseActionAttestation[]? actions) => JsonSerializer.Serialize(new
        {
            guiRunReceipt = receipt,
            guiRunAttestation = run,
            guiActionAttestations = actions
        }, Wire);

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

    [Theory]
    [InlineData(true, 0, 0, 0, false)]
    [InlineData(true, 0, 2, 2, false)]
    [InlineData(false, 1, 0, 0, false)]
    [InlineData(false, 1, 2, 2, false)]
    [InlineData(false, 0, 2, 2, true)]
    [InlineData(false, 1, 2, 1, true)]
    [InlineData(true, 1, 2, 1, true)]
    public void Nonready_signed_readback_observation_requires_a_successful_check(
        bool verified, int targets, int checks, int failures, bool accepted)
    {
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "cancelled", ReasonCode = "execution_cancelled",
            Assurance = "executor-reported-not-independently-attested",
            GuiTestRequired = true, ActionsAttempted = 3, ActionsDelivered = 3, StepsTaken = 3,
            UiAssertionsPassed = 1, FinalReadbackChecks = checks, FinalReadbackFailures = failures,
            FinalDistinctControlsVerified = targets, FinalDistinctWindowsVerified = targets,
            FinalControlReadbackVerified = verified
        };
        Assert.Equal(accepted, ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt) is not null);

        // A legacy v1 receipt can have a valid signature over internally contradictory telemetry.
        // Generate a fixture with an ephemeral key, without invoking the current admission check.
        string payload = JsonSerializer.Serialize(receipt, Wire);
        string signedInput = FormattableString.Invariant(
            $"PaRuX.ComputerUse.WorkerOutcome.v1\n{TaskId}\n{RunId:N}\n{Stamp.ToUnixTimeSeconds()}\n{payload}");
        byte[] signature = signer.SignData(System.Text.Encoding.UTF8.GetBytes(signedInput),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var legacy = new ComputerUseReceiptAttestation(1, RunId.ToString("N"), Stamp.ToUnixTimeSeconds(),
            Convert.ToBase64String(signature));

        Assert.Equal(accepted, ComputerUseRunAttestation.VerifyAcceptedEnvelope(
            signer, TaskId, RunId, ActionEnvelope(receipt, legacy, null), Stamp, null));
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
