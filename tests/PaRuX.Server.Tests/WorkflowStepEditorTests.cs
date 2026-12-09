using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStepEditorTests
{
    [Fact]
    public void Editing_a_copy_preserves_existing_version_and_every_step_field()
    {
        WorkflowStepTemplate[] previous =
        [
            new() { Name = "Plan", Goal = "Plan {{input}}", Role = null },
            new() { Name = "Review", Goal = "Review exactly.\nKeep this formatting.", Role = "ui-verification", DependsOnStepIndexes = [0] }
        ];
        var draft = WorkflowStepEditor.Copy(previous);

        Assert.Null(draft[0].Role);
        Assert.Equal(previous[1].Name, draft[1].Name);
        Assert.Equal(previous[1].Goal, draft[1].Goal);
        Assert.Equal("ui-verification", draft[1].Role);
        Assert.Equal(new[] { 0 }, draft[1].DependsOnStepIndexes);
        draft[1].Goal = "Revised goal";
        draft[1].DependsOnStepIndexes.Clear();
        Assert.Equal("Review exactly.\nKeep this formatting.", previous[1].Goal);
        Assert.Equal(new[] { 0 }, previous[1].DependsOnStepIndexes);
    }

    [Fact]
    public void Removing_a_step_never_silently_drops_dependencies_and_remaps_retained_edges()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Name = "First", Goal = "Plan" },
            new() { Name = "Unused", Goal = "Notes" },
            new() { Name = "Build", Goal = "Build", DependsOnStepIndexes = [0] },
            new() { Name = "Review", Goal = "Review", DependsOnStepIndexes = [2, 0] }
        };
        Assert.False(WorkflowStepEditor.TryRemove(draft, 0));
        Assert.False(WorkflowStepEditor.TryRemove(draft, 2));
        Assert.Equal(4, draft.Count);
        Assert.True(WorkflowStepEditor.TryRemove(draft, 1));
        Assert.Equal(new[] { "First", "Build", "Review" }, draft.Select(step => step.Name));
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Moving_independent_steps_preserves_the_exact_dependency_targets(int from, int to)
    {
        var first = new WorkflowStepTemplate { Goal = "Collect names", Role = "research" };
        var second = new WorkflowStepTemplate { Goal = "Read supplied notes", Role = "review" };
        var review = new WorkflowStepTemplate { Goal = "Summarize", DependsOnStepIndexes = [0, 1] };
        var draft = new List<WorkflowStepTemplate> { first, second, review };

        Assert.True(WorkflowStepEditor.TryMoveAdjacent(draft, from, to));
        Assert.Same(second, draft[0]);
        Assert.Same(first, draft[1]);
        Assert.Same(review, draft[2]);
        Assert.Equal(new[] { 1, 0 }, review.DependsOnStepIndexes);
        Assert.Same(first, draft[review.DependsOnStepIndexes[0]]);
        Assert.Same(second, draft[review.DependsOnStepIndexes[1]]);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(0, 2)]
    [InlineData(2, 3)]
    public void Refused_moves_leave_the_exact_draft_unchanged(int from, int to)
    {
        var first = new WorkflowStepTemplate { Goal = "Collect notes" };
        var second = new WorkflowStepTemplate { Goal = "Review notes", DependsOnStepIndexes = [0] };
        var third = new WorkflowStepTemplate { Goal = "Summarize", DependsOnStepIndexes = [0, 1] };
        var draft = new List<WorkflowStepTemplate> { first, second, third };

        Assert.False(WorkflowStepEditor.TryMoveAdjacent(draft, from, to));
        Assert.Equal(new[] { first, second, third }, draft);
        Assert.Equal(new[] { 0 }, second.DependsOnStepIndexes);
        Assert.Equal(new[] { 0, 1 }, third.DependsOnStepIndexes);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Direct_move_preserves_the_exact_version_fields_and_ordered_edges_across_multiple_slots(int from, int to)
    {
        WorkflowStepTemplate[] previous =
        [
            new() { Name = "A", Goal = "Observe A", Role = "research" },
            new() { Name = "B", Goal = "Observe B", Role = "unlisted" },
            new() { Name = "C", Goal = "Review B", DependsOnStepIndexes = [1] },
            new() { Name = "D", Goal = "Observe D", Role = "review" },
            new() { Name = "Result", Goal = "Draft", DependsOnStepIndexes = [3, 1, 0, 2] }
        ];
        var draft = WorkflowStepEditor.Copy(previous);

        Assert.True(WorkflowStepEditor.TryMoveTo(draft, from, to));
        Assert.Equal(from == 0 ? new[] { "B", "C", "D", "A", "Result" } : new[] { "D", "A", "B", "C", "Result" },
            draft.Select(step => step.Name));
        foreach (var step in draft)
        {
            var original = Assert.Single(previous, candidate => candidate.Name == step.Name);
            Assert.Equal(original.Goal, step.Goal);
            Assert.Equal(original.Role, step.Role);
            Assert.Equal(original.DependsOnStepIndexes.Select(index => previous[index].Name),
                step.DependsOnStepIndexes.Select(index => draft[index].Name));
        }
        Assert.Equal(new[] { "A", "B", "C", "D", "Result" }, previous.Select(step => step.Name));
        Assert.Equal(new[] { 3, 1, 0, 2 }, previous[4].DependsOnStepIndexes);
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Fact]
    public void Direct_move_across_a_dependent_step_is_atomic_even_when_an_initial_pair_could_swap()
    {
        var root = new WorkflowStepTemplate { Name = "Root", Goal = "Read notes" };
        var peer = new WorkflowStepTemplate { Name = "Peer", Goal = "Read metadata" };
        var child = new WorkflowStepTemplate { Name = "Child", Goal = "Review notes", DependsOnStepIndexes = [0] };
        var draft = new List<WorkflowStepTemplate> { root, peer, child };
        var edges = child.DependsOnStepIndexes;

        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 2));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 2, 0));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 0));
        Assert.False(WorkflowStepEditor.TryMoveTo(draft, 0, 3));
        Assert.Equal(new[] { root, peer, child }, draft);
        Assert.Same(edges, child.DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, edges);
    }

    [Fact]
    public void Validation_locates_the_exact_invalid_step_without_changing_the_draft()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Goal = "Valid first step" },
            new() { Goal = "", DependsOnStepIndexes = [0] }
        };
        Assert.Equal("Enter a workflow name.", WorkflowStepEditor.Validate(" ", draft, italian: false));
        Assert.Equal("Step 2: enter a goal.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].Goal = new string('x', 16_001);
        Assert.Equal("Step 2: the goal exceeds 16,000 characters.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].Goal = "Second step";
        draft[1].DependsOnStepIndexes = [1];
        Assert.Equal("Step 2: dependency 2 must point to an earlier step.", WorkflowStepEditor.Validate("Example", draft, italian: false));
        draft[1].DependsOnStepIndexes = [0];
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
        Assert.False(WorkflowStepEditor.TryRemove([new()], 0));
    }
}
