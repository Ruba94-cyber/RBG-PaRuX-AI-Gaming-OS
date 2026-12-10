using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowMoveUndoTests
{
    [Fact]
    public void Direct_move_undo_preserves_identity_goal_edits_and_canonical_dependencies()
    {
        WorkflowStepTemplate a = new() { Name = "Source" }, b = new() { Name = "Notes" };
        WorkflowStepTemplate c = new() { Name = "Output", DependsOnStepIndexes = [0] };
        var steps = new List<WorkflowStepTemplate> { a, b, c };
        var receipt = Assert.IsType<WorkflowStepEditor.MovedStep>(WorkflowStepEditor.MoveWithUndo(steps, 1, 2, direct: true));
        Assert.Same(b, steps[2]);
        c.Goal = "Changed after move";
        Assert.True(WorkflowStepEditor.TryUndoMove(steps, receipt));
        Assert.Equal(new[] { a, b, c }, steps);
        Assert.Equal("Changed after move", c.Goal);
        Assert.Equal(new[] { 0 }, c.DependsOnStepIndexes);
        Assert.False(WorkflowStepEditor.TryUndoMove(steps, receipt));
    }

    [Fact]
    public void Adjacent_undo_preserves_a_new_dependency_to_the_same_card_when_valid()
    {
        WorkflowStepTemplate a = new(), b = new(), c = new();
        var steps = new List<WorkflowStepTemplate> { a, b, c };
        var receipt = Assert.IsType<WorkflowStepEditor.MovedStep>(WorkflowStepEditor.MoveWithUndo(steps, 0, 1, direct: false));
        c.DependsOnStepIndexes = [1];
        Assert.True(WorkflowStepEditor.TryUndoMove(steps, receipt));
        Assert.Same(a, steps[Assert.Single(c.DependsOnStepIndexes)]);
    }

    [Fact]
    public void Undo_refuses_a_new_dependency_which_requires_the_new_order()
    {
        WorkflowStepTemplate a = new(), b = new();
        var steps = new List<WorkflowStepTemplate> { a, b };
        var receipt = Assert.IsType<WorkflowStepEditor.MovedStep>(WorkflowStepEditor.MoveWithUndo(steps, 0, 1, direct: false));
        a.DependsOnStepIndexes = [0];
        Assert.False(WorkflowStepEditor.TryUndoMove(steps, receipt));
        Assert.Equal(new[] { b, a }, steps);
        Assert.Equal(new[] { 0 }, a.DependsOnStepIndexes);
    }

    [Fact]
    public void A_replaced_card_invalidates_the_receipt_even_with_identical_fields()
    {
        WorkflowStepTemplate a = new() { Name = "A" }, b = new() { Name = "B" };
        var steps = new List<WorkflowStepTemplate> { a, b };
        var receipt = Assert.IsType<WorkflowStepEditor.MovedStep>(WorkflowStepEditor.MoveWithUndo(steps, 0, 1, direct: false));
        steps[0] = new() { Name = "B" };
        Assert.False(WorkflowStepEditor.MatchesMoveDraft(steps, receipt));
        Assert.False(WorkflowStepEditor.TryUndoMove(steps, receipt));
        Assert.Same(a, steps[1]);
    }
}
