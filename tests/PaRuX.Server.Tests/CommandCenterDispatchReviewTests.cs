using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CommandCenterDispatchReviewTests
{
    private const string TaskId = "a4fee8d3d0f14444ba24f85bb85d25be";
    private static string Displayed => EvidenceJson(attempts: 1, mask: 1, includeActions: true);
    private static readonly Guid RunId = new("42eec96b-821b-49b6-915a-ef2038ac170a");
    private static readonly DateTimeOffset Stamp = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Exact_current_review_verifies_real_in_memory_signatures_and_only_returns_redacted_ordinals()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var pinned = ECDsa.Create();
        pinned.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        var receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle: true);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, TaskId, RunId, Stamp, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, TaskId, run, receipt));
        string json = JsonSerializer.Serialize(
            new { guiRunReceipt = receipt, guiRunAttestation = run, guiActionAttestations = actions },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        AgentTaskDto task = TaskFixture(json);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        int reads = 0, checks = 0;
        var result = await review.CheckAsync(
            id =>
            {
                Assert.Equal(TaskId, id);
                reads++;
                return Observed(TaskFixture(json));
            },
            (id, attempt, signed) =>
            {
                Assert.Equal(1, reads);
                Assert.Equal(TaskId, id);
                Assert.Equal(RunId, attempt);
                Assert.Equal(json, signed);
                checks++;
                return Task.FromResult(ComputerUseRunAttestation.VerifyActionDispatches(pinned, id, signed, Stamp, attempt));
            },
            () => true);

        Assert.Equal(2, reads);
        Assert.Equal(1, checks);
        Assert.Equal(CommandCenterDispatchReviewState.Verified, result.State);
        Assert.Equal(new ComputerUseRunAttestation.VerifiedActionDispatches(1, 1), result.Dispatches);
        string output = ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(result.Dispatches, italian: false);
        Assert.Contains("Attempt 1: dispatch recorded by the executor", output);
        Assert.Contains("not OS effects or goal completion", output);
        Assert.DoesNotContain(TaskId, output);
        Assert.DoesNotContain(RunId.ToString("N"), output);
    }

    [Theory]
    [InlineData("other-id", false)]
    [InlineData("other-run", false)]
    [InlineData("running", false)]
    [InlineData("changed-verdict", false)]
    [InlineData("changed-receipt", false)]
    [InlineData("other-role", false)]
    [InlineData("missing", false)]
    [InlineData("other-run", true)]
    [InlineData("changed-receipt", true)]
    public async Task Current_evidence_must_match_both_before_and_after_verification(string mutation, bool afterCheck)
    {
        AgentTaskDto displayed = TaskFixture(Displayed);
        var review = CommandCenterDispatchReview.Capture(displayed)!;
        AgentTaskDto? drift = TaskFixture(Displayed);
        switch (mutation)
        {
            case "other-id": drift.Id = "other"; break;
            case "other-run": drift.ComputerUseRunId = Guid.Empty; break;
            case "running": drift.Status = AgentTaskStatus.Running; break;
            case "changed-verdict": drift.VerificationStatus = "fail"; break;
            case "changed-receipt": drift.ResultJson += " "; break;
            case "other-role": drift.Role = "coding"; break;
            case "missing": drift = null; break;
        }
        int reads = 0, checks = 0;
        var result = await review.CheckAsync(
            _ => Observed(++reads == 1 && afterCheck ? displayed : drift),
            (_, _, _) =>
            {
                checks++;
                return Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(1, 1));
            }, () => true);

        Assert.Equal(afterCheck ? 2 : 1, reads);
        Assert.Equal(afterCheck ? 1 : 0, checks);
        Assert.Equal(CommandCenterDispatchReviewState.Changed, result.State);
        Assert.Null(result.Dispatches);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("verify")]
    [InlineData("readback")]
    public async Task Retiring_the_owner_view_drops_late_results_and_stops_later_work(string retireAt)
    {
        var displayed = TaskFixture(Displayed);
        var review = CommandCenterDispatchReview.Capture(displayed)!;
        int reads = 0, checks = 0;
        bool active = true;
        var result = await review.CheckAsync(
            _ =>
            {
                reads++;
                if (retireAt == "read" || (retireAt == "readback" && reads == 2)) active = false;
                return Observed(displayed);
            },
            (_, _, _) =>
            {
                checks++;
                if (retireAt == "verify") active = false;
                return Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(1, 1));
            }, () => active);

        Assert.Equal(CommandCenterDispatchReviewState.Retired, result.State);
        Assert.Null(result.Dispatches);
        Assert.Equal(retireAt == "readback" ? 2 : 1, reads);
        Assert.Equal(retireAt == "read" ? 0 : 1, checks);
    }

    [Fact]
    public async Task Unavailable_final_current_task_never_relabels_a_valid_old_signature()
    {
        var task = TaskFixture(Displayed);
        var review = CommandCenterDispatchReview.Capture(task)!;
        int reads = 0;
        var result = await review.CheckAsync(
            _ => ++reads == 1 ? Observed(task)
                : throw new InvalidOperationException("private-data-canary"),
            (_, _, _) => Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(1, 1)),
            () => true);
        Assert.Equal(CommandCenterDispatchReviewState.Unavailable, result.State);
        Assert.Null(result.Dispatches);
        Assert.DoesNotContain("private-data-canary", result.ToString());
    }

    [Fact]
    public async Task Unverified_or_structurally_impossible_action_set_has_no_reportable_ordinals()
    {
        var task = TaskFixture(Displayed);
        var review = CommandCenterDispatchReview.Capture(task)!;
        foreach (ComputerUseRunAttestation.VerifiedActionDispatches? set in new ComputerUseRunAttestation.VerifiedActionDispatches?[]
                 { null, new(1, 2), new(0, 0) })
        {
            var result = await review.CheckAsync(
                _ => Observed(task), (_, _, _) => Task.FromResult(set), () => true);
            Assert.Equal(CommandCenterDispatchReviewState.Unverified, result.State);
            Assert.Null(result.Dispatches);
        }
        Assert.Null(CommandCenterDispatchReview.Capture(TaskFixture("{}")));
        Assert.Null(CommandCenterDispatchReview.Capture(TaskFixture(Displayed.Replace("guiRunAttestation", "guiRunHistorical"))));
        task.Status = AgentTaskStatus.Running;
        Assert.Null(CommandCenterDispatchReview.Capture(task));
    }

    [Theory]
    [InlineData(3, 5, true)]
    [InlineData(3, 6, false)]
    [InlineData(2, 1, false)]
    public async Task An_ordinal_review_accepts_only_the_counts_and_bits_of_its_unchanged_receipt(
        int attempts, int mask, bool expected)
    {
        // The callbacks are inert; the completed read can still receive a
        // shape-valid summary from a different check. Never surface it.
        string json = EvidenceJson(attempts: 3, mask: 5, includeActions: true);
        var task = TaskFixture(json);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        int reads = 0;
        var result = await review.CheckAsync(
            _ => { reads++; return Observed(TaskFixture(json)); },
            (_, _, _) => Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(attempts, (uint)mask)),
            () => true);
        Assert.Equal(2, reads);
        Assert.Equal(expected ? CommandCenterDispatchReviewState.Verified : CommandCenterDispatchReviewState.Unverified, result.State);
        if (!expected)
        {
            Assert.Null(result.Dispatches);
            Assert.Equal("Action signatures unverified.",
                ComputerUseGuiReceiptPresenter.BuildVerifiedDispatchReview(result.Dispatches, italian: false));
        }
    }

    [Fact]
    public void A_supplied_but_incomplete_action_set_is_not_summary_only_evidence()
    {
        string malformed = EvidenceJson(attempts: 1, mask: 1, includeActions: true).Replace(
            "\"guiActionAttestations\":[{}]", "\"guiActionAttestations\":[]", StringComparison.Ordinal);
        Assert.Null(CommandCenterDispatchReview.Capture(TaskFixture(malformed)));
        Assert.Null(CommandCenterDispatchReview.Capture(TaskFixture(Displayed.Replace(
            "guiActionAttestations", "GUIActionAttestations", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact_summary_only_review_never_reads_action_signatures_or_claims_an_effect(bool explicitNull)
    {
        string json = EvidenceJson(attempts: 1, mask: 1, includeActions: false, explicitNull: explicitNull);
        var task = TaskFixture(json);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        Assert.False(review.RequiresActionSignatures);
        Assert.DoesNotContain("reports PASS", ComputerUseGuiReceiptPresenter.BuildTaskLine(task));
        int reads = 0, summaries = 0;
        var result = await review.CheckAsync(
            id => { Assert.Equal(TaskId, id); reads++; return Observed(TaskFixture(json)); },
            (_, _, _) => throw new InvalidOperationException("No action verifier may be called."),
            () => true, verifySummary: (id, run, bytes) =>
            {
                Assert.Equal(TaskId, id);
                Assert.Equal(RunId, run);
                Assert.Equal(json, bytes);
                Assert.Equal(1, reads);
                summaries++;
                return Task.FromResult(true);
            });
        Assert.Equal(2, reads);
        Assert.Equal(1, summaries);
        Assert.Equal(CommandCenterDispatchReviewState.Verified, result.State);
        Assert.Null(result.Dispatches);
        Assert.Contains("reports PASS", review.BuildVerifiedTaskLine(result));
        Assert.Null(CommandCenterDispatchReview.Capture(task)!.BuildVerifiedTaskLine(result));
    }

    [Theory]
    [InlineData("summary-failed")]
    [InlineData("changed")]
    [InlineData("retired")]
    public async Task A_summary_that_loses_current_proof_does_not_credit_reported_pass(string scenario)
    {
        string json = EvidenceJson(attempts: 1, mask: 1, includeActions: false);
        var task = TaskFixture(json);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        int reads = 0;
        bool alive = true;
        var result = await review.CheckAsync(
            _ => Observed(++reads == 2 && scenario == "changed" ? TaskFixture(json + " ") : task),
            (_, _, _) => throw new InvalidOperationException("No action verifier may be called."),
            () => alive, verifySummary: (_, _, _) =>
            {
                if (scenario == "retired") alive = false;
                return Task.FromResult(scenario != "summary-failed");
            });
        Assert.Equal(scenario switch
        {
            "retired" => CommandCenterDispatchReviewState.Retired,
            "changed" => CommandCenterDispatchReviewState.Changed,
            _ => CommandCenterDispatchReviewState.Unverified
        }, result.State);
        Assert.Null(result.Dispatches);
        Assert.Null(review.BuildVerifiedTaskLine(result));
        Assert.Equal(scenario == "retired" ? 1 : 2, reads);
    }

    [Fact]
    public async Task Supplied_complete_action_shape_cannot_fall_back_to_the_summary_verifier()
    {
        var task = TaskFixture(Displayed);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(task));
        Assert.True(review.RequiresActionSignatures);
        int checks = 0;
        var result = await review.CheckAsync(_ => Observed(task), (_, _, _) =>
        {
            checks++;
            return Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(null);
        }, () => true, verifySummary: (_, _, _) => throw new InvalidOperationException("No summary fallback."));
        Assert.Equal(1, checks);
        Assert.Equal(CommandCenterDispatchReviewState.Unverified, result.State);
        Assert.Null(review.BuildVerifiedTaskLine(result));
    }

    [Fact]
    public void Owner_control_uses_current_Core_task_reads_and_never_dispatches_actions()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.xaml.cs"));
        int start = view.IndexOf("string? guiReceiptLine = ComputerUseGuiReceiptPresenter.BuildTaskLine(task);", StringComparison.Ordinal);
        int end = view.IndexOf("stack.Children.Add(actionEvidence);", StringComparison.Ordinal);
        Assert.True(start >= 0 && start < end);
        string action = view[start..end];
        Assert.Contains("TryReadReviewedCoreIdentity() is not { } reviewPeer", action);
        Assert.Contains("AgentOrchestratorClient.ReadReviewedComputerUseTaskAsync(reviewPeer, id, deadline.Token,", action);
        Assert.Contains("includePending: review.IndependentReviewPending", action);
        Assert.Contains("Independent goal review pending", action);
        Assert.Contains("OwnsReviewedCore,", action);
        Assert.Contains("WindowsComputerUseReceiptKey.TryVerifyAcceptedEnvelope", action);
        Assert.Contains("expectedActionCount: null", action);
        int clicked = action.IndexOf("verifyActions.Click +=", StringComparison.Ordinal);
        Assert.True(clicked >= 0);
        Assert.DoesNotContain("WindowsComputerUseReceiptKey.", action[..clicked]);
        Assert.Contains("_selectedSettingsCategory == \"Agents\"", action);
        Assert.Contains("AgentTasksList?.Children.Contains(card) == true", action);
        Assert.Contains("!OwnsReviewedCore() || checkedReview.State", action);
        Assert.DoesNotContain("AgentOrchestratorClient.Current.GetAsync", action);
        string client = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "AgentOrchestratorClient.cs"));
        int beginRead = client.IndexOf("internal static async Task<CommandCenterTaskReceipt> ReadReviewedComputerUseTaskAsync", StringComparison.Ordinal);
        Assert.True(beginRead >= 0);
        string read = client[beginRead..client.IndexOf("public Task<AgentTaskDto> CreateAsync", beginRead, StringComparison.Ordinal)];
        Assert.Contains("SendReviewedAsync<CommandCenterTaskReceipt>(peer,", read);
        Assert.Contains("method: HttpMethod.Get", read);
        Assert.Contains("+ id + \"/receipt-observation\"", read);
        Assert.Contains("CommandCenterTaskReceipt.ReadAsync(reply, id, token)", read);
        Assert.DoesNotContain("GetAsync", read);
        Assert.Equal(2, read.Split("TryReadReviewedCoreIdentity() != peer", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("EnsureRunningAsync", read);
        Assert.Contains("WindowsComputerUseReceiptKey.TryVerifyActionDispatches", action);
        Assert.Contains("if (!IsReviewCurrent()", action);
        int reset = action.IndexOf("evidenceLine.Text = initialEvidence;", StringComparison.Ordinal);
        int check = action.IndexOf("await review.CheckAsync", StringComparison.Ordinal);
        int finalFence = action.IndexOf("checkedReview.State == CommandCenterDispatchReviewState.Retired", StringComparison.Ordinal);
        int verified = action.IndexOf("review.BuildVerifiedTaskLine(checkedReview)", StringComparison.Ordinal);
        Assert.True(reset >= 0 && reset < check && check < finalFence && finalFence < verified);
        Assert.DoesNotContain("TrySign", action);
        Assert.DoesNotContain("CreateAsync", action);
    }

    private static Task<CommandCenterTaskReceipt?> Observed(AgentTaskDto? task) =>
        Task.FromResult<CommandCenterTaskReceipt?>(task is null ? null : new(
            task.Id, task.Role, task.Status, task.VerificationStatus, task.ComputerUseRunId.GetValueOrDefault(),
            ComputerUseReceiptObservation.Fingerprint(task.ResultJson) ?? string.Empty));

    private static string EvidenceJson(int attempts, uint mask, bool includeActions, bool explicitNull = false)
    {
        var body = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = "ready_for_independent_verifier", ReasonCode = "handoff_only",
            Assurance = "executor-reported-not-independently-attested", GoalReported = true,
            ReadyForIndependentVerifier = true, ActionsAttempted = attempts, StepsTaken = attempts,
            ActionsDelivered = System.Numerics.BitOperations.PopCount(mask), ActionDeliveryOrdinalMask = mask
        };
        var envelope = new Dictionary<string, object?>
        {
            ["guiRunReceipt"] = body,
            ["guiRunAttestation"] = new ComputerUseReceiptAttestation(1, RunId.ToString("N"), Stamp.ToUnixTimeSeconds(), new string('A', 88)),
            ["synthetic"] = "private-data-canary"
        };
        if (includeActions || explicitNull)
            envelope["guiActionAttestations"] = includeActions ? Enumerable.Range(0, attempts).Select(_ => new object()).ToArray() : null;
        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static AgentTaskDto TaskFixture(string json) => new()
    {
        Id = TaskId, Role = "computer-use", Goal = "Synthetic task", Status = AgentTaskStatus.Completed,
        VerificationStatus = "pass", ComputerUseRunId = RunId, ResultJson = json,
        CreatedUtc = Stamp.UtcDateTime, UpdatedUtc = Stamp.UtcDateTime
    };
}
