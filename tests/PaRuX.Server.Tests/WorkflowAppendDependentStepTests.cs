using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowAppendDependentStepTests
{
    [Fact]
    public void Appending_a_follow_up_uses_only_the_exact_source_not_its_predecessors_or_neighbors()
    {
        var draft = new List<WorkflowStepTemplate>
        {
            new() { Goal = "Read the first source" },
            new() { Goal = "Read the second source" },
            new() { Goal = "Review the sources", Name = "Review", Role = "review", DependsOnStepIndexes = [1, 0] },
            new() { Goal = "Summarize existing review", DependsOnStepIndexes = [2, 0] },
        };
        var existing = draft.ToArray();
        Assert.Equal(4, WorkflowStepEditor.AppendDependentDraftStep(draft, 2, existing[2]));
        Assert.Equal(existing, draft.Take(4));
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Equal(new[] { 2, 0 }, draft[3].DependsOnStepIndexes);
        var added = draft[4];
        Assert.True(string.IsNullOrEmpty(added.Goal));
        Assert.True(string.IsNullOrEmpty(added.Name));
        Assert.True(string.IsNullOrEmpty(added.Role));
        Assert.Equal(new[] { 2 }, added.DependsOnStepIndexes);
        Assert.NotNull(WorkflowStepEditor.Validate("Example", draft, italian: false));
        added.Goal = "Summarize a second viewpoint";
        Assert.Null(WorkflowStepEditor.Validate("Example", draft, italian: false));
    }

    [Fact]
    public void Stale_card_with_identical_values_cannot_create_a_follow_up()
    {
        var visible = new WorkflowStepTemplate { Goal = "Review the notes" };
        var stored = new WorkflowStepTemplate { Goal = visible.Goal };
        var draft = new List<WorkflowStepTemplate> { stored };
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(draft, 0, visible));
        Assert.Same(stored, Assert.Single(draft));
    }

    [Fact]
    public void An_invalid_graph_or_full_draft_never_partially_changes()
    {
        var first = new WorkflowStepTemplate { Goal = "Read notes" };
        var malformed = new WorkflowStepTemplate { DependsOnStepIndexes = [0, 0] };
        var draft = new List<WorkflowStepTemplate> { first, malformed };
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(draft, 0, first));
        Assert.Equal(new[] { 0, 0 }, malformed.DependsOnStepIndexes);
        Assert.Equal(2, draft.Count);
        var full = Enumerable.Range(0, WorkflowStepEditor.MaximumSteps).Select(_ => new WorkflowStepTemplate()).ToList();
        Assert.Null(WorkflowStepEditor.AppendDependentDraftStep(full, 0, full[0]));
        Assert.Equal(WorkflowStepEditor.MaximumSteps, full.Count);
    }

    [Fact]
    public void Windows_follow_up_uses_visible_card_and_focuses_the_unsaved_goal_only()
    {
        const string path = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        int start = view.IndexOf("Workflows_AppendDependentStep_", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string edit = view[start..view.IndexOf("var inspectImpact", start, StringComparison.Ordinal)];
        Assert.Contains("rendered != editorRender", edit);
        Assert.Contains("ReferenceEquals(steps[index], step)", edit);
        Assert.Contains("AppendDependentDraftStep(steps, index, step)", edit);
        Assert.Contains("RenderSteps(position, focusGoal: true)", edit);
        Assert.DoesNotContain("await ", edit);
        Assert.DoesNotContain("SaveAsync", edit);
        Assert.DoesNotContain("RunAsync", edit);
    }
}
