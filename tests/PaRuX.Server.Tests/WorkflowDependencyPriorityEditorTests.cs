using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDependencyPriorityEditorTests
{
    [Fact]
    public void Prioritizing_a_predecessor_preserves_every_other_order_and_exact_step()
    {
        var repeatedLabels = new[] { Step(), Step(0), Step(0), Step(1, 0, 2), Step(1, 3) };
        var identity = repeatedLabels.ToArray();
        Assert.True(WorkflowStepEditor.TryPrioritizeDependency(repeatedLabels, 3, 2, repeatedLabels[3], repeatedLabels[2]));
        Assert.Equal(identity, repeatedLabels);
        Assert.Equal(new[] { 2, 1, 0 }, repeatedLabels[3].DependsOnStepIndexes);
        Assert.Equal(new[] { 1, 3 }, repeatedLabels[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, repeatedLabels[1].DependsOnStepIndexes);
        Assert.Equal(new[] { 0 }, repeatedLabels[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 1, 0 }, WorkflowStepEditor.Copy(repeatedLabels)[3].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("already-first")]
    [InlineData("replaced-source")]
    [InlineData("replaced-target")]
    [InlineData("removed-edge")]
    [InlineData("duplicate-edge")]
    [InlineData("forward-edge")]
    public void Invalid_or_retired_selection_does_not_change_any_draft_edge(string defect)
    {
        WorkflowStepTemplate source = Step();
        WorkflowStepTemplate target = Step(0, 1);
        WorkflowStepTemplate[] draft = [Step(), source, target, Step(2)];
        int predecessor = 1;
        switch (defect)
        {
            case "already-first": predecessor = 0; source = draft[0]; break;
            case "replaced-source": draft[1] = Step(); break;
            case "replaced-target": draft[2] = Step(0, 1); break;
            case "removed-edge": target.DependsOnStepIndexes.Remove(1); break;
            case "duplicate-edge": target.DependsOnStepIndexes.Add(1); break;
            case "forward-edge": draft[^1].DependsOnStepIndexes.Add(3); break;
        }
        var original = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();
        Assert.False(WorkflowStepEditor.TryPrioritizeDependency(draft, 2, predecessor, target, source));
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i], draft[i].DependsOnStepIndexes);
    }

    [Fact]
    public void Dependency_control_changes_only_the_current_local_draft()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("prioritize.Click += (_, _) =>", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("check.Checked", start, StringComparison.Ordinal)];
        Assert.Contains("!OwnsEdgeEditor()", handler);
        Assert.Contains("TryPrioritizeDependency(steps, index, dependency, step, predecessor)", handler);
        Assert.Contains("UpdatePriorityActions();", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
        Assert.Contains("Input priority (first to last): ", view);
    }

    [Fact]
    public void Adjacent_input_order_commands_edit_only_the_local_review()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("void MoveInputPriority(int direction)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string handler = view[start..view.IndexOf("check.Checked", start, StringComparison.Ordinal)];
        Assert.Contains("!OwnsEdgeEditor()", handler);
        Assert.Contains("TryMoveDependency(steps, index, dependency, direction, step, predecessor)", handler);
        Assert.Contains("UpdatePriorityActions();", handler);
        Assert.Contains("MoveInputPriority(-1)", handler);
        Assert.Contains("MoveInputPriority(1)", handler);
        Assert.DoesNotContain("Async", handler);
        Assert.DoesNotContain("WorkflowClient", handler);
    }

    [Theory]
    [InlineData(-1, 0, 2, 1, 3)]
    [InlineData(1, 2, 1, 0, 3)]
    public void Adjacent_input_order_swaps_only_the_requested_neighbor(int direction, int a, int b, int c, int d)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(0), Step(1), Step(2, 0, 1, 3), Step(3, 0, 4)];
        var exact = draft.ToArray();
        Assert.True(WorkflowStepEditor.TryMoveDependency(draft, 4, 0, direction, draft[4], draft[0]));
        Assert.Equal(exact, draft);
        Assert.Equal(new[] { a, b, c, d }, draft[4].DependsOnStepIndexes);
        Assert.Equal(new[] { 3, 0, 4 }, draft[5].DependsOnStepIndexes);
        Assert.Equal(new[] { a, b, c, d }, WorkflowStepEditor.Copy(draft)[4].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("first", -1)]
    [InlineData("last", 1)]
    [InlineData("direction", 0)]
    [InlineData("missing", 1)]
    [InlineData("source", -1)]
    [InlineData("consumer", -1)]
    [InlineData("graph", -1)]
    public void Invalid_adjacent_input_motion_leaves_the_whole_draft_unchanged(string caseName, int direction)
    {
        WorkflowStepTemplate[] draft = [Step(), Step(), Step(1, 0), Step(0, 2)];
        int predecessor = caseName == "first" ? 1 : 0;
        var source = draft[predecessor];
        var consumer = draft[2];
        if (caseName == "missing") draft[2].DependsOnStepIndexes.Remove(predecessor);
        if (caseName == "source") draft[predecessor] = Step();
        if (caseName == "consumer") draft[2] = Step(1, 0);
        if (caseName == "graph") draft[3].DependsOnStepIndexes.Add(3);
        var original = draft.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();

        Assert.False(WorkflowStepEditor.TryMoveDependency(draft, 2, predecessor, direction, consumer, source));
        for (int i = 0; i < original.Length; i++)
            Assert.Equal(original[i], draft[i].DependsOnStepIndexes);
    }

    private static WorkflowStepTemplate Step(params int[] edges) => new()
    {
        Name = "Same label", Goal = "Do not execute the fixture.", Role = "review", DependsOnStepIndexes = new(edges)
    };
}
