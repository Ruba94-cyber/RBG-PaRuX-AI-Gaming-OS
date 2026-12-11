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

    private static WorkflowRunResult Receipt() => new()
    {
        WorkflowId = Revision,
        CreatedTaskIds = [First, Second]
    };
}
