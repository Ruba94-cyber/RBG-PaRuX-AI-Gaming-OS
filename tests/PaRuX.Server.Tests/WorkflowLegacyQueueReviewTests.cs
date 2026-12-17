using System.IO;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowLegacyQueueReviewTests
{
    private const string Revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string First = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Second = "cccccccccccccccccccccccccccccccc";

    [Fact]
    public void The_exact_revision_and_one_distinct_task_per_step_can_confirm_queueing()
    {
        WorkflowRunResult receipt = Receipt();
        Assert.True(WorkflowStepEditor.ConfirmsLegacyQueue(Revision, 2, receipt));
        Assert.Equal(new[] { First, Second }, receipt.CreatedTaskIds);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-revision")]
    [InlineData("invalid-expected-revision")]
    [InlineData("uppercase-revision")]
    [InlineData("no-task-list")]
    [InlineData("too-few-tasks")]
    [InlineData("too-many-tasks")]
    [InlineData("duplicate-task")]
    [InlineData("empty-guid")]
    [InlineData("uppercase-task")]
    [InlineData("null-task")]
    [InlineData("no-expected-steps")]
    [InlineData("too-many-expected-steps")]
    public void Ambiguous_legacy_responses_never_claim_that_the_reviewed_graph_was_queued(string fault)
    {
        WorkflowRunResult? receipt = Receipt();
        string revision = Revision;
        int expected = 2;
        switch (fault)
        {
            case "missing": receipt = null; break;
            case "wrong-revision": receipt.WorkflowId = Second; break;
            case "invalid-expected-revision": receipt.WorkflowId = revision = "not-a-version"; break;
            case "uppercase-revision": receipt.WorkflowId = revision = Revision.ToUpperInvariant(); break;
            case "no-task-list": receipt.CreatedTaskIds = null!; break;
            case "too-few-tasks": receipt.CreatedTaskIds.RemoveAt(1); break;
            case "too-many-tasks": receipt.CreatedTaskIds.Add(Revision); break;
            case "duplicate-task": receipt.CreatedTaskIds[1] = First; break;
            case "empty-guid": receipt.CreatedTaskIds[1] = Guid.Empty.ToString("N"); break;
            case "uppercase-task": receipt.CreatedTaskIds[1] = Second.ToUpperInvariant(); break;
            case "null-task": receipt.CreatedTaskIds[1] = null!; break;
            case "no-expected-steps": expected = 0; break;
            case "too-many-expected-steps": expected = 65; break;
            default: throw new InvalidOperationException("Unknown test fixture.");
        }
        Assert.False(WorkflowStepEditor.ConfirmsLegacyQueue(revision, expected, receipt));
    }

    [Fact]
    public async Task Legacy_review_dispatches_the_same_core_and_frozen_body_only_once()
    {
        WorkflowQueueIdentity original = Identity();
        var pending = new TaskCompletionSource<WorkflowRunResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string input = "exact \r\n testo  ";
        var review = Assert.IsType<WorkflowLegacyQueueReview>(WorkflowLegacyQueueReview.Capture(original, Revision, input, 2));
        int dispatches = 0;
        Task<WorkflowRunResult?> Dispatch(WorkflowQueueIdentity core, WorkflowLegacyQueueReview attempt, CancellationToken ct)
        {
            Assert.Equal(original, core);
            Assert.Same(review, attempt);
            Assert.Equal(Revision, attempt.WorkflowId);
            Assert.Equal(input, attempt.Input);
            dispatches++;
            return pending.Task;
        }

        Task<bool> first = review.ConfirmOnceAsync(() => original, Dispatch, default);
        Assert.False(await review.ConfirmOnceAsync(() => original, Dispatch, default));
        pending.SetResult(Receipt());
        Assert.True(await first);
        Assert.False(await review.ConfirmOnceAsync(() => original, Dispatch, default));
        Assert.Equal(1, dispatches);
    }

    [Theory]
    [InlineData("no-core")]
    [InlineData("replacement-same-port")]
    [InlineData("restarted-process")]
    [InlineData("rotated-token")]
    [InlineData("retired")]
    public async Task Unavailable_replaced_or_retired_core_cannot_receive_a_legacy_request(string reason)
    {
        WorkflowQueueIdentity original = Identity();
        WorkflowQueueIdentity? now = reason switch
        {
            "no-core" => null,
            "replacement-same-port" => original with { ProcessId = original.ProcessId + 1 },
            "restarted-process" => original with { ProcessStartUtcTicks = original.ProcessStartUtcTicks + 1 },
            "rotated-token" => original with { OwnerToken = "changed-fixture" },
            _ => original
        };
        using var retired = new CancellationTokenSource();
        if (reason is "retired") retired.Cancel();
        var review = Assert.IsType<WorkflowLegacyQueueReview>(WorkflowLegacyQueueReview.Capture(original, Revision, "start", 2));
        int dispatches = 0;
        Task<WorkflowRunResult?> Dispatch(WorkflowQueueIdentity _, WorkflowLegacyQueueReview __, CancellationToken ___)
        {
            dispatches++;
            return Task.FromResult<WorkflowRunResult?>(Receipt());
        }
        Assert.False(await review.ConfirmOnceAsync(() => now, Dispatch, retired.Token));
        Assert.False(await review.ConfirmOnceAsync(() => original, Dispatch, default));
        Assert.Equal(0, dispatches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_matching_receipt_arriving_after_the_original_core_or_visit_retires_is_not_certified(bool retire)
    {
        WorkflowQueueIdentity original = Identity(), now = original;
        var review = Assert.IsType<WorkflowLegacyQueueReview>(WorkflowLegacyQueueReview.Capture(original, Revision, "start", 2));
        using var retired = new CancellationTokenSource();
        int dispatches = 0;
        Task<WorkflowRunResult?> Dispatch(WorkflowQueueIdentity core, WorkflowLegacyQueueReview _, CancellationToken __)
        {
            Assert.Equal(original, core);
            dispatches++;
            if (retire) retired.Cancel();
            else now = original with { ProcessStartUtcTicks = original.ProcessStartUtcTicks + 1 };
            return Task.FromResult<WorkflowRunResult?>(Receipt());
        }
        Assert.False(await review.ConfirmOnceAsync(() => now, Dispatch, retired.Token));
        Assert.False(await review.ConfirmOnceAsync(() => original, Dispatch, default));
        Assert.Equal(1, dispatches);
    }

    [Fact]
    public async Task Ambiguous_or_failed_legacy_send_cannot_be_reissued()
    {
        WorkflowQueueIdentity original = Identity();
        int dispatches = 0;
        var review = Assert.IsType<WorkflowLegacyQueueReview>(WorkflowLegacyQueueReview.Capture(original, Revision, "", 2));
        Assert.False(await review.ConfirmOnceAsync(() => original, (_, _, _) =>
        {
            dispatches++;
            return Task.FromException<WorkflowRunResult?>(new IOException("inert fixture"));
        }, default));
        Assert.False(await review.ConfirmOnceAsync(() => original, (_, _, _) =>
        {
            dispatches++;
            return Task.FromResult<WorkflowRunResult?>(Receipt());
        }, default));
        Assert.Equal(1, dispatches);
        Assert.Null(WorkflowLegacyQueueReview.Capture(original, Revision.ToUpperInvariant(), "", 2));
        Assert.Null(WorkflowLegacyQueueReview.Capture(original, Revision, new string('x', 64001), 2));
        Assert.Null(WorkflowLegacyQueueReview.Capture(original, Revision, new string((char)0xD800, 1), 2));
    }

    [Fact]
    public void Workspace_legacy_only_uses_reviewed_owner_and_existing_attested_run_endpoint()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "PaRuX.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        string session = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Services", "WorkflowQueueSession.cs"));
        Assert.Contains("ReferenceEquals(_workflowHistory, reviewedHistory)", view);
        Assert.Contains("reviewedHistory.Owns(workflow)", view);
        Assert.Contains("legacyReview = WorkflowLegacyQueueReview.Capture(reviewedHistory.Core, workflowId, reviewedInput, stepCount)", view);
        Assert.Contains("!OwnsLegacyStatus() || !ReferenceEquals(_workflowHistory, reviewedHistory)", view);
        Assert.Contains("confirmedLegacy && OwnsReviewedRunCore()", view);
        Assert.DoesNotContain("WorkflowClient.Current.RunAsync(", view);
        // Keep the recoverable queue distinct from this legacy route.
        Assert.Contains("PaRuXServerController.Current.TryCaptureWorkflowQueueSession(reviewedHistory.Core)", view);
        int start = session.IndexOf("internal static async Task<WorkflowRunResult?> SendAttestedLegacyAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string transport = session[start..session.IndexOf("internal static async Task<Receipt?> SendAttestedAsync", start,
            StringComparison.Ordinal)];
        Assert.Contains("Attest(identity, 8192)", transport);
        Assert.Contains("review.WorkflowId + \"/run\"", transport);
        Assert.Contains("new RunWorkflowRequest { Input = review.Input }", transport);
        Assert.DoesNotContain("EnsureRunning", transport);
        Assert.DoesNotContain("renew", transport);
    }

    private static WorkflowQueueIdentity Identity() =>
        new(new Uri("http://127.0.0.1:12345"), "inert-fixture", 123, 10, 11, "fixture-image", "fixture-bootstrap");

    private static WorkflowRunResult Receipt() => new()
    {
        WorkflowId = Revision,
        CreatedTaskIds = [First, Second]
    };
}
