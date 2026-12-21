using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDraftRangeRoleTests
{
    internal static List<WorkflowStepTemplate> Steps() =>
    [
        new() { Name = "Collect", Goal = "Collect", Role = "research" },
        new() { Name = "Check", Goal = "Check", DependsOnStepIndexes = [0] },
        new() { Name = "Draft", Goal = "Draft", Role = "review", DependsOnStepIndexes = [1, 0] },
        new() { Name = "Finish", Goal = "Finish", Role = "existing-role", DependsOnStepIndexes = [2] }
    ];

    [Fact]
    public void Exact_range_reports_and_changes_only_affected_roles_then_undoes_once()
    {
        var steps = Steps();
        var original = steps.ToArray();
        var inputs = steps.Select(row => row.DependsOnStepIndexes).ToArray();
        var preview = Assert.IsType<WorkflowStepEditor.ReviewedDraftRoleRange>(
            WorkflowStepEditor.ReviewDraftRoleRange(steps, 0, 2, "review", 7));
        Assert.Equal(new[] { new WorkflowStepEditor.DraftRoleRow(0, "research"), new(1, null) }, preview.Changes);
        Assert.Equal(new[] { "research", null, "review", "existing-role" }, steps.Select(row => row.Role));
        var undo = Assert.IsType<WorkflowStepEditor.DraftRoleUndo>(preview.TryApply(steps, true, 7));
        Assert.Equal(new[] { "review", "review", "review", "existing-role" }, steps.Select(row => row.Role));
        Assert.Null(preview.TryApply(steps, true, 7));
        Assert.Equal(original, steps);
        for (int i = 0; i < steps.Count; i++) Assert.Same(inputs[i], steps[i].DependsOnStepIndexes);
        steps[0].Goal = "A later goal edit";
        steps[2].Role = "coding"; // An unchanged row in the review is not part of undo.
        Assert.True(undo.TryUndo(steps));
        Assert.False(undo.TryUndo(steps));
        Assert.Null(preview.TryApply(steps, true, 7));
        Assert.Equal(new[] { "research", null, "coding", "existing-role" }, steps.Select(row => row.Role));
        Assert.Equal("A later goal edit", steps[0].Goal);
    }

    [Theory]
    [InlineData(-1, 1, "testing")]
    [InlineData(2, 1, "testing")]
    [InlineData(0, 4, "testing")]
    [InlineData(0, 1, "unlisted")]
    [InlineData(0, 1, "REVIEW")]
    [InlineData(1, 1, null)]
    [InlineData(0, 3, "review")]
    public void Invalid_legacy_or_noop_ranges_do_not_make_a_review(int first, int last, string? role) =>
        Assert.Null(WorkflowStepEditor.ReviewDraftRoleRange(Steps(), first, last, role, 0));

    [Theory]
    [InlineData("epoch")]
    [InlineData("retired")]
    [InlineData("replacement")]
    [InlineData("graph")]
    [InlineData("changes previously unchanged selected role")]
    public void Stale_review_leaves_every_role_unchanged(string drift)
    {
        var steps = Steps();
        var review = WorkflowStepEditor.ReviewDraftRoleRange(steps, 0, 2, "review", 7)!;
        if (drift == "replacement") steps[0] = WorkflowStepEditor.Copy(steps)[0];
        if (drift == "graph") steps[2].DependsOnStepIndexes = [0, 1];
        if (drift == "changes previously unchanged selected role") steps[2].Role = "testing";
        var roles = steps.Select(step => step.Role).ToArray();
        Assert.Null(review.TryApply(steps, drift != "retired", drift == "epoch" ? 9 : 7));
        Assert.Equal(roles, steps.Select(step => step.Role));
    }

    [Fact]
    public void Default_is_explicit_and_later_edit_to_affected_role_refuses_entire_undo()
    {
        var steps = Steps();
        var ticket = WorkflowStepEditor.ReviewDraftRoleRange(steps, 0, 2, null, 7)!.TryApply(steps, true, 7)!;
        Assert.All(steps.Take(3), row => Assert.Null(row.Role));
        steps[2].Role = "planner";
        Assert.False(ticket.TryUndo(steps));
        Assert.Null(steps[0].Role);
        Assert.Equal("planner", steps[2].Role);
    }

    [Fact]
    public void Malformed_graph_cannot_make_a_review()
    {
        var steps = Steps();
        steps[2].DependsOnStepIndexes = [0, 0];
        Assert.Null(WorkflowStepEditor.ReviewDraftRoleRange(steps, 0, 1, "review", 7));
    }
}
