using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDuplicateUndoTests
{
    [Fact]
    public void Undo_restores_dependency_order_and_keeps_unrelated_edits()
    {
        var steps = Draft();
        var original = steps.ToArray();
        var ticket = Assert.IsType<WorkflowStepEditor.DuplicatedStep>(WorkflowStepEditor.DuplicateWithUndo(steps, 1));
        Assert.Equal(2, ticket.Position);
        Assert.Equal(new[] { 3, 0, 1 }, steps[4].DependsOnStepIndexes);
        steps[1].Goal = "Revised source";
        steps[4].DependsOnStepIndexes = new() { 1, 3 };
        Assert.True(ticket.TryUndo(steps));
        Assert.Equal(original, steps.ToArray());
        Assert.Equal("Revised source", steps[1].Goal);
        Assert.Equal(new[] { 1, 2 }, steps[3].DependsOnStepIndexes);
        Assert.False(ticket.TryUndo(steps));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("goal")]
    [InlineData("role")]
    [InlineData("own-input")]
    [InlineData("new-consumer")]
    [InlineData("new-reference")]
    [InlineData("malformed-edge")]
    [InlineData("reordered")]
    public void Undo_never_drops_edited_replaced_or_referenced_copies(string mutation)
    {
        var steps = Draft();
        var ticket = Assert.IsType<WorkflowStepEditor.DuplicatedStep>(WorkflowStepEditor.DuplicateWithUndo(steps, 1));
        switch (mutation)
        {
            case "name": steps[2].Name = "Edited name"; break;
            case "goal": steps[2].Goal = "Edited goal"; break;
            case "role": steps[2].Role = "review"; break;
            case "own-input": steps[2].DependsOnStepIndexes = new() { 1 }; break;
            case "new-consumer": steps[4].DependsOnStepIndexes.Add(2); break;
            case "new-reference": steps[2] = WorkflowStepEditor.Copy(new[] { steps[2] })[0]; break;
            case "malformed-edge": steps[4].DependsOnStepIndexes.Add(4); break;
            case "reordered": (steps[0], steps[1]) = (steps[1], steps[0]); break;
        }
        var original = steps.ToArray();
        var deps = steps.Select(card => card.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(ticket.CanUndo(steps));
        Assert.False(ticket.TryUndo(steps));
        Assert.Equal(original, steps.ToArray());
        for (int i = 0; i < steps.Count; i++) Assert.Equal(deps[i], steps[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Rejected_duplication_returns_no_ticket_and_changes_nothing()
    {
        var steps = Draft();
        steps[3].DependsOnStepIndexes.Add(8);
        var original = steps.ToArray();
        Assert.Null(WorkflowStepEditor.DuplicateWithUndo(steps, 1));
        Assert.Equal(original, steps.ToArray());
        Assert.Equal(new[] { 2, 0, 1, 8 }, steps[3].DependsOnStepIndexes);
    }

    [Fact]
    public void Undo_keeps_shared_dependency_lists_unchanged_while_remapping_each_consumer()
    {
        var steps = Draft();
        steps.Add(new() { Name = "Finish" });
        var ticket = Assert.IsType<WorkflowStepEditor.DuplicatedStep>(WorkflowStepEditor.DuplicateWithUndo(steps, 1));
        List<int> shared = new() { 3, 0 };
        steps[4].DependsOnStepIndexes = steps[5].DependsOnStepIndexes = shared;
        Assert.True(ticket.TryUndo(steps));
        Assert.Equal(new[] { 3, 0 }, shared);
        Assert.Equal(new[] { 2, 0 }, steps[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0 }, steps[4].DependsOnStepIndexes);
        Assert.NotSame(steps[3].DependsOnStepIndexes, steps[4].DependsOnStepIndexes);
    }

    private static List<WorkflowStepTemplate> Draft() => new()
    {
        new() { Name = "Collect", Goal = "Collect notes" },
        new() { Name = "Summarize", Goal = "Summarize notes", Role = "documentation", DependsOnStepIndexes = new() { 0 } },
        new() { Name = "Check", Goal = "Check notes", DependsOnStepIndexes = new() { 1 } },
        new() { Name = "Review", Goal = "Review the draft", DependsOnStepIndexes = new() { 2, 0, 1 } }
    };
}
