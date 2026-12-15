using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowInsertRunInputTests
{
    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("Plan task", 5, 4)]
    [InlineData("Plan 🛰", 5, 2)]
    [InlineData("Plan 🛰", 7, 0)]
    public void Allows_exact_insertion_or_selection_replacement(string goal, int start, int length)
    {
        Assert.True(WorkflowStepEditor.CanInsertRunInput(goal, start, length));
        string result = goal[..start] + WorkflowRunExpansion.InputPlaceholder + goal[(start + length)..];
        Assert.Equal(goal[..start] + "test user input" + goal[(start + length)..],
            WorkflowRunExpansion.ExpandGoal(result, "test user input", out int substitutions));
        Assert.Equal(1, substitutions);
    }

    [Theory]
    [InlineData("A🛰B", 2, 0)]
    [InlineData("A🛰B", 1, 1)]
    [InlineData("text", -1, 0)]
    [InlineData("text", 1, -1)]
    [InlineData("text", 5, 0)]
    [InlineData("text", 1, int.MaxValue)]
    public void Refuses_invalid_selection_or_split_surrogate(string goal, int start, int length)
    {
        Assert.False(WorkflowStepEditor.CanInsertRunInput(goal, start, length));
    }

    [Fact]
    public void Uses_exact_editor_limit_after_replacement()
    {
        string full = new('x', WorkflowRunExpansion.MaximumGoalCharacters);
        int size = WorkflowRunExpansion.InputPlaceholder.Length;
        Assert.False(WorkflowStepEditor.CanInsertRunInput(full, 0, size - 1));
        Assert.True(WorkflowStepEditor.CanInsertRunInput(full, 0, size));
    }
}
